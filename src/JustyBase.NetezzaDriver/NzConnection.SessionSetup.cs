using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Data;

namespace JustyBase.NetezzaDriver;

public sealed partial class NzConnection
{
    private void OpenCore(ClientTypeId clientVersionId, bool useBufferedStream, bool setSocketBufferSizes)
    {
        if (PrepareOpen(clientVersionId, useBufferedStream, setSocketBufferSizes) is { } poolKey)
        {
            if (TryRentValidatedSync(poolKey))
                return;
        }

        _state = ConnectionState.Connecting;
        _stream = Initialize(_host, _port, useBufferedStream, setSocketBufferSizes);
        var handshake = CreateHandshake(clientVersionId);
        Stream? response;
        try
        {
            response = handshake.Startup(_database, _securityLevel, _user, _password, null);
        }
        finally
        {
            _lastKerberosAuthCode = handshake.LastKerberosAuthCode;
        }

        AcceptHandshake(handshake, response);
        CompleteOpen(ConnSendQuery());
    }

    private async Task OpenCoreAsync(ClientTypeId clientVersionId, bool useBufferedStream, bool setSocketBufferSizes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PrepareOpen(clientVersionId, useBufferedStream, setSocketBufferSizes) is { } poolKey)
        {
            if (await TryRentValidatedAsync(poolKey, cancellationToken).ConfigureAwait(false))
                return;
        }

        _state = ConnectionState.Connecting;
        _stream = await InitializeAsync(_host, _port, useBufferedStream, setSocketBufferSizes, cancellationToken).ConfigureAwait(false);
        var handshake = CreateHandshake(clientVersionId);
        Stream? response;
        try
        {
            response = await handshake.StartupAsync(_database, _securityLevel, _user, _password, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lastKerberosAuthCode = handshake.LastKerberosAuthCode;
        }

        AcceptHandshake(handshake, response);
        CompleteOpen(await ConnSendQueryAsync(cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    private string? PrepareOpen(ClientTypeId clientVersionId, bool useBufferedStream, bool setSocketBufferSizes)
    {
        Volatile.Write(ref _protocolReadUnavailable, 1);
        if (_tmp_buffer.Length == 0)
        {
            _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
        }

        return _poolingEnabled ? BuildPoolKey(clientVersionId, useBufferedStream, setSocketBufferSizes) : null;
    }

    private Handshake CreateHandshake(ClientTypeId clientVersionId)
    {
        _announcedClientType = EffectiveClientType(clientVersionId);
        return new Handshake(
            _socket,
            _stream,
            _host,
            _sslCerFilePath,
            _loggerFactory,
            _rejectUnauthorized,
            _verifyHostname,
            _sslTargetHost)
        {
            NPSCLIENT_TYPE_PYTHON = _announcedClientType,
            SendClientOsUser = _sendClientOsUser,
            RequireForwardSecrecy = _requireForwardSecrecy,
            KerberosStrict = _kerberosEnabled,
            KerberosUsername = _kerberosUsername.Length > 0 ? _kerberosUsername : null,
            KerberosPassword = _kerberosPassword.Length > 0 ? _kerberosPassword : null,
            KerberosDomain = _kerberosDomain.Length > 0 ? _kerberosDomain : null,
        };
    }

    private void AcceptHandshake(Handshake handshake, Stream? response)
    {
        _backendKeyData = handshake.BackendKeyData;
        Interlocked.Increment(ref _sessionGeneration);

        if (response is not null)
        {
            _stream = response;
            _readBuffer?.Dispose();
            _readBuffer = new NzReadBuffer(_stream, ReadBufferSize);
            Volatile.Write(ref _protocolReadUnavailable, 0);
            _protocolFaulted = false;
            _messageInProgress = false;
            _protocolRowNumber = 0;
            _currentProtocolRowNumber = 0;
        }
        else
        {
            throw new NetezzaException("Error in handshake");
        }

        _nzCommand = (NzCommand)CreateCommand();
    }

    private void CompleteOpen(bool initialized)
    {
        if (!initialized)
        {
            _logger?.LogWarning("Error sending initial setup queries");
        }
        _commandNumber = 0;

        InTransaction = false;
        ResetSessionStateTracking();
        _state = ConnectionState.Open;
        CreatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Sends initial connection queries to setup database session
    /// </summary>
    private bool ConnSendQuery(string dateStyle = "ISO")
    {
        if (!Execute(_nzCommand, "set nz_encoding to 'utf8'"))
            return false;

        // Set the Datestyle to the format the driver expects
        string query = dateStyle switch
        {
            "MDY" => "set DateStyle to 'US'",
            "DMY" => "set DateStyle to 'EUROPEAN'",
            _ => "set DateStyle to 'ISO'"
        };

        if (!Execute(_nzCommand, query))
            return false;

        _nzCommand.CommandText = BuildClientInfoQuery(SendClientOsUser);
        using var rdr = _nzCommand.ExecuteReader();

        while (rdr.Read())
        {
            var row = new object[5];
            rdr.GetValues(row);
            _serverVersion = (row[0] as string) ?? "no version info";
            _logger?.LogDebug("Version info: {Row0}, {Row1}, {Row2}, {Row3}, {Row4}",
                row[0], row[1], row[2], row[3], row[4]);
        }


        if (!Execute(_nzCommand, $"SET CLIENT_VERSION = '{NzConnectionHelpers.NZPY_CLIENT_VERSION}'"))
            return false;

        foreach (var (name, value) in _sessionSettings)
        {
            if (!Execute(_nzCommand, $"SET {name} = {NzParameter.ValueToSqlLiteral(value)}"))
                return false;
            _logger?.LogDebug("Applied session setting {SessionSetting}={SessionValue}", name, value);
        }


        _nzCommand.CommandText = @"select ascii(' ') as space, encoding as ccsid from _v_database where objid = current_db";
        using var rdr2 = _nzCommand.ExecuteReader();
        while (rdr2.Read())
        {
            var row = new object[2];
            rdr2.GetValues(row);
            _logger?.LogDebug("Space: {Row0}, CCSID: {Row1}", row[0], row[1]);
        }

        _nzCommand.CommandText = @"select feature from _v_odbc_feature where spec_level = '3.5'";
        using var rdr3 = _nzCommand.ExecuteReader();
        while (rdr3.Read())
        {
            var row = new object[1];
            rdr3.GetValues(row);
            _logger?.LogDebug("Feature: {Row0}", row[0]);
        }
        _nzCommand.CommandText = "select identifier_case, current_catalog, current_user";

        using var rdr4 = _nzCommand.ExecuteReader();
        while (rdr4.Read())
        {
            var row = new object[3];
            rdr4.GetValues(row);
            _logger?.LogDebug("Case: {Row0}, Catalog: {Row1}, User: {Row2}", row[0], row[1], row[2]);
        }

        return true;
    }

    private async Task<bool> ConnSendQueryAsync(string dateStyle = "ISO", CancellationToken cancellationToken = default)
    {
        if (!await ExecuteAsync(_nzCommand, "set nz_encoding to 'utf8'", cancellationToken).ConfigureAwait(false))
            return false;

        string query = dateStyle switch
        {
            "MDY" => "set DateStyle to 'US'",
            "DMY" => "set DateStyle to 'EUROPEAN'",
            _ => "set DateStyle to 'ISO'"
        };

        if (!await ExecuteAsync(_nzCommand, query, cancellationToken).ConfigureAwait(false))
            return false;

        _nzCommand.CommandText = BuildClientInfoQuery(SendClientOsUser);
        await using var rdr = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[5];
            rdr.GetValues(row);
            _serverVersion = (row[0] as string) ?? "no version info";
            _logger?.LogDebug("Version info: {Row0}, {Row1}, {Row2}, {Row3}, {Row4}",
                row[0], row[1], row[2], row[3], row[4]);
        }

        if (!await ExecuteAsync(_nzCommand, $"SET CLIENT_VERSION = '{NzConnectionHelpers.NZPY_CLIENT_VERSION}'", cancellationToken).ConfigureAwait(false))
            return false;

        foreach (var (name, value) in _sessionSettings)
        {
            if (!await ExecuteAsync(_nzCommand, $"SET {name} = {NzParameter.ValueToSqlLiteral(value)}", cancellationToken).ConfigureAwait(false))
                return false;
            _logger?.LogDebug("Applied session setting {SessionSetting}={SessionValue}", name, value);
        }

        _nzCommand.CommandText = @"select ascii(' ') as space, encoding as ccsid from _v_database where objid = current_db";
        await using var rdr2 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr2.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[2];
            rdr2.GetValues(row);
            _logger?.LogDebug("Space: {Row0}, CCSID: {Row1}", row[0], row[1]);
        }

        _nzCommand.CommandText = @"select feature from _v_odbc_feature where spec_level = '3.5'";
        await using var rdr3 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr3.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[1];
            rdr3.GetValues(row);
            _logger?.LogDebug("Feature: {Row0}", row[0]);
        }

        _nzCommand.CommandText = "select identifier_case, current_catalog, current_user";
        await using var rdr4 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr4.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[3];
            rdr4.GetValues(row);
            _logger?.LogDebug("Case: {Row0}, Catalog: {Row1}, User: {Row2}", row[0], row[1], row[2]);
        }

        return true;
    }
}
