using JustyBase.NetezzaDriver.AbortQuery;
using JustyBase.NetezzaDriver.StringPool;
using JustyBase.NetezzaDriver.TypeConvertions;
using JustyBase.NetezzaDriver.Utility;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

// Command execution, timeouts and protocol synchronization.
// Kept partial so NzConnection stays navigable; all members share one instance.

namespace JustyBase.NetezzaDriver;

public sealed partial class NzConnection
{

    private void PreExecution(NzCommand nzCommand, string query)
    {
        try
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _currentExternalSql = ExternalTableSql.Analysis.None;
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            BeginExecution();
            if (_cancelInProgress)
            {
                _cancelGate.Wait();
                _cancelGate.Release();
            }
            if (_announcedClientType == ClientTypeId.SqlOdbc && query is not null)
                query = RemoteSourceRewrite.Rewrite(query) ?? query;
            if (ApplyTransactionGate(query) is { } gatedQuery)
                query = gatedQuery;
            BeginExternalTransferStatement(query);
            nzCommand._recordsAffected = -1;
            nzCommand.NewPreparedStatement = new PreparedStatement();
            nzCommand.NewPreparedStatement.Sql = query;
            //if (State == ConnectionState.Executing)
            if (State != ConnectionState.Connecting)
            {
                // Netezza terminates a query with ReadyForQuery followed by an
                // optional run of NUL padding. Consume only padding that is
                // already buffered: some captures/appliances end at the frame
                // header, so a blocking four-byte skip would wait for the next
                // response before the next query is even sent.
                EnsureProtocolSynced(query);
            }
            byte[] writeBuffer = RentQueryBuffer(query is null ? 16 : 10 + 4 * query.Length, out bool pooledWriteBuffer);
            try
            {
                writeBuffer[0] = (byte)'P';
                if (_commandNumber != -1)
                {
                    _commandNumber += 1;
                    Core.IPack(_commandNumber, writeBuffer.AsSpan(1));
                }
                else
                {
                    writeBuffer[1] = 0xFF;//NEW
                    writeBuffer[2] = 0xFF;//NEW
                    writeBuffer[3] = 0xFF;//NEW
                    writeBuffer[4] = 0xFF;//NEW
                }

                if (_commandNumber > 100000)
                {
                    _commandNumber = 1;
                }

                int written = 5;
                if (query != null)
                {
                    written += Encoding.UTF8.GetBytes(query, writeBuffer.AsSpan(written));//NEW
                    writeBuffer[written] = 0;
                    written += 1;
                }
                _commandInFlight = true;
                _stream.Write(writeBuffer, 0, written);
                _stream.Flush();
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Buffer sent to nps: {Buffer}", NzConnectionHelpers.ClientEncoding.GetString(writeBuffer, 0, written));
            }
            finally
            {
                ReleaseQueryBuffer(writeBuffer, pooledWriteBuffer);
            }
            _state = ConnectionState.Executing;
            _commandInFlight = true;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
    }

    private async Task PreExecutionAsync(NzCommand nzCommand, string query, CancellationToken cancellationToken = default)
    {
        try
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _currentExternalSql = ExternalTableSql.Analysis.None;
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            BeginExecution();
            if (_cancelInProgress)
            {
                await _cancelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                _cancelGate.Release();
            }
            if (_announcedClientType == ClientTypeId.SqlOdbc && query is not null)
                query = RemoteSourceRewrite.Rewrite(query) ?? query;
            if (ApplyTransactionGate(query) is { } gatedQuery)
                query = gatedQuery;
            BeginExternalTransferStatement(query);
            nzCommand._recordsAffected = -1;
            nzCommand.NewPreparedStatement = new PreparedStatement();
            nzCommand.NewPreparedStatement.Sql = query;
            if (State != ConnectionState.Connecting)
            {
                // See PreExecution: ReadyForQuery may or may not be followed by
                // NUL padding. Drain only what is already available.
                await EnsureProtocolSyncedAsync(query, cancellationToken).ConfigureAwait(false);
            }
            byte[] writeBuffer = RentQueryBuffer(query is null ? 16 : 10 + 4 * query.Length, out bool pooledWriteBuffer);
            try
            {
                writeBuffer[0] = (byte)'P';
                if (_commandNumber != -1)
                {
                    _commandNumber += 1;
                    Core.IPack(_commandNumber, writeBuffer.AsSpan(1));
                }
                else
                {
                    writeBuffer[1] = 0xFF;
                    writeBuffer[2] = 0xFF;
                    writeBuffer[3] = 0xFF;
                    writeBuffer[4] = 0xFF;
                }

                if (_commandNumber > 100000)
                {
                    _commandNumber = 1;
                }

                int written = 5;
                if (query != null)
                {
                    written += Encoding.UTF8.GetBytes(query, writeBuffer.AsSpan(written));
                    writeBuffer[written] = 0;
                    written += 1;
                }
                _commandInFlight = true;
                await _stream.WriteAsync(writeBuffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Buffer sent to nps: {Buffer}", NzConnectionHelpers.ClientEncoding.GetString(writeBuffer, 0, written));
            }
            finally
            {
                ReleaseQueryBuffer(writeBuffer, pooledWriteBuffer);
            }
            _state = ConnectionState.Executing;
            _commandInFlight = true;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
    }

    private byte[] Read(int length, byte[]? buffer = null)
    {
        ValidateProtocolLength(length, "bufferRead");
        if (buffer is not null && buffer.Length < length)
        {
            _protocolFaulted = true;
            throw new NetezzaException(
                $"Backend protocol read requested {length} bytes but the supplied buffer has {buffer.Length} bytes. " +
                "The connection is no longer safe to reuse; reconnect is required.");
        }

        byte[] buf = buffer ?? new byte[length];
        _readBuffer!.ReadExactly(buf.AsSpan(0, length));
        return buf;
    }

    private async ValueTask<byte[]> ReadAsync(int length, byte[]? buffer = null, CancellationToken cancellationToken = default)
    {
        ValidateProtocolLength(length, "bufferRead");
        if (buffer is not null && buffer.Length < length)
        {
            _protocolFaulted = true;
            throw new NetezzaException(
                $"Backend protocol read requested {length} bytes but the supplied buffer has {buffer.Length} bytes. " +
                "The connection is no longer safe to reuse; reconnect is required.");
        }

        byte[] buf = buffer ?? new byte[length];
        await _readBuffer!.ReadExactlyAsync(buf.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        return buf;
    }
    private void WriteSpan(ReadOnlySpan<byte> buf)
    {
        _stream.Write(buf);
    }

    private ValueTask WriteSpanAsync(ReadOnlyMemory<byte> buf, CancellationToken cancellationToken = default)
    {
        return _stream.WriteAsync(buf, cancellationToken);
    }

    private void Flush()
    {
        _stream.Flush();
    }

    private Task FlushAsync(CancellationToken cancellationToken = default)
    {
        return _stream.FlushAsync(cancellationToken);
    }

    private async ValueTask SkipBytesAsync(int count, CancellationToken cancellationToken = default)
    {
        while (count > 0)
        {
            int chunkSize = Math.Min(count, _readBuffer!.Capacity);
            await _readBuffer.EnsureAsync(chunkSize, cancellationToken).ConfigureAwait(false);
            _readBuffer.Skip(chunkSize);
            count -= chunkSize;
        }
    }

    /// <summary>Represents the method that handles the <see cref="NoticeReceived"/> event.</summary>
    public delegate void NzNoticeEventHandler(object sender, NzNoticeEventArgs e);
    /// <summary>Occurs when the server sends a notice message during command execution.</summary>
    public event NzNoticeEventHandler? NoticeReceived;

    private void OnNoticeReceived(string notice, NzCommand nzCommand)
    {
        if (notice.StartsWith("NOTICE:", StringComparison.Ordinal))
        {
            notice = notice["NOTICE:".Length..];
        }
        notice = notice.Trim().TrimEnd('\x00');
        if (notice.Contains("COMMIT ignored", StringComparison.OrdinalIgnoreCase))
            _commitIgnoredNotice = true;
        nzCommand.AddNotice(notice);
        NoticeReceived?.Invoke(this, new NzNoticeEventArgs(notice));
    }

    private NetezzaException CreateCurrentException()
    {
        MarkTransactionAbortedIfNeeded();
        return _backendException ?? new NetezzaException(_error ?? "Netezza backend returned an unspecified error.");
    }

    private TimeSpan _defaultCommandTimeout = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Gets or sets the default timeout inherited by commands created through
    /// this connection. Assigning it also updates <see cref="CommandTimeout"/>.
    /// </summary>
    public TimeSpan DefaultCommandTimeout
    {
        get => _defaultCommandTimeout;
        set
        {
            _defaultCommandTimeout = value;
            CommandTimeout = value;
        }
    }
    /// <summary>
    /// Gets or sets the command timeout applied to executions on this
    /// connection. Commands that set their own <see cref="NzCommand.CommandTimeout"/>
    /// take precedence. <see cref="Timeout.InfiniteTimeSpan"/> disables it.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Gets whether external-table transfers are enabled for <see cref="NzBulkCopy"/>.
    /// When false, either because <c>BulkInsert=false</c> or because the
    /// <c>ExternalTableTransfers=false</c> kill switch is set, bulk-copy operations
    /// use row-by-row INSERT statements for buffered inputs. Streaming inputs require both options.
    /// </summary>
    public bool BulkInsertEnabled => _bulkInsertEnabled && _externalTableTransfers;

    private NzMetadata? _metadata;
    /// <summary>Gets the catalog introspection API bound to this connection.</summary>
    public NzMetadata Meta => _metadata ??= new NzMetadata(this);

    /// <inheritdoc/>
    [AllowNull]
    public override string ConnectionString
    {
        get => CreateConnectionStringBuilder(_password).ConnectionString;
        set
        {
            if (State != ConnectionState.Closed)
            {
                throw new InvalidOperationException(
                    "The ConnectionString property cannot be set while the connection is open.");
            }

            ApplyConnectionString(value ?? string.Empty);
        }
    }

    private void ApplyConnectionString(string connectionString)
    {
        var parameters = ParseConnectionString(connectionString);
        ApplyIdentity(parameters, databaseOverride: null);

        _sslMode = null;
        _securityLevel = SecurityLevelCode.PreferredUnsecured;
        _sslCerFilePath = null;
        _sslTargetHost = null;
        _rejectUnauthorized = true;
        _verifyHostname = false;
        _charVarcharEncoding = CharEncoding.Latin1;
        _charVarcharEncodingImpl = Encoding.Latin1;
        ApplyTransportOptions(parameters, SecurityLevelCode.PreferredUnsecured, fallbackCertificatePath: null);
    }

    /// <summary>Gets the connection string with the password redacted; safe to write to logs.</summary>
    public string SafeConnectionString =>
        CreateConnectionStringBuilder(NzConnectionStringBuilder.RedactedPassword).SafeConnectionString;

    private NzConnectionStringBuilder CreateConnectionStringBuilder(string password)
    {
        var builder = new NzConnectionStringBuilder
        {
            Host = _host,
            Database = _database,
            UserName = _user,
            Password = password,
            Port = _port,
            Timeout = (int)ConnectionTimeoutDuration.TotalSeconds,
            LoggerFactory = _loggerFactory,
            BulkInsert = _bulkInsertEnabled,
            ExternalTableTransfers = _externalTableTransfers,
            HonorDeclaredExternalPaths = _honorDeclaredExternalPaths,
            SendClientOsUser = _sendClientOsUser,
            TcpKeepAlive = _tcpKeepAlive,
            TcpKeepAliveIdle = _tcpKeepAliveIdleSeconds,
            TcpKeepAliveInterval = _tcpKeepAliveIntervalSeconds,
            TcpKeepAliveCount = _tcpKeepAliveCount,
            Pooling = _poolingEnabled,
            PoolTimeout = _poolTimeoutSeconds,
            RequireForwardSecrecy = _requireForwardSecrecy,
            UnloadOverwrite = _unloadOverwrite,
            UnloadTimestamp = _unloadTimestamp,
            Kerberos = _kerberosEnabled,
            KerberosUsername = _kerberosUsername,
            KerberosDomain = _kerberosDomain,
        };

        if (_kerberosPassword.Length > 0)
            builder.KerberosPassword = _kerberosPassword;

        if (!string.IsNullOrWhiteSpace(_localDataDir))
            builder.LocalDataDir = _localDataDir;

        foreach (var (name, value) in _sessionSettings)
            builder[$"Session.{name}"] = value;

        if (_sslMode is { } sslMode)
        {
            builder.SslMode = sslMode;
        }
        else if (_securityLevel != SecurityLevelCode.PreferredUnsecured)
        {
            builder.SecurityLevel = _securityLevel;
        }

        if (!string.IsNullOrWhiteSpace(_sslCerFilePath))
        {
            builder.SslCertFilePath = _sslCerFilePath;
        }

        if (!string.IsNullOrWhiteSpace(_sslTargetHost))
        {
            builder.SslTargetHost = _sslTargetHost;
        }

        bool modeDefaultReject = _sslMode != SslMode.Require;
        if (_rejectUnauthorized != modeDefaultReject)
        {
            builder.RejectUnauthorized = _rejectUnauthorized;
        }

        if (_charVarcharEncoding != CharEncoding.Latin1)
        {
            builder.CharVarcharEncoding = _charVarcharEncoding;
        }

        return builder;
    }

    /// <inheritdoc/>
    public override string Database => _database;

    /// <inheritdoc/>
    public override string DataSource => _host;

    private string _serverVersion = "";
    /// <inheritdoc/>
    public override string ServerVersion => _serverVersion;

    private ConnectionState _state = ConnectionState.Closed;
    /// <inheritdoc/>
    public override ConnectionState State => _state;

    internal void SetState(ConnectionState state)
    {
        _state = state;
    }

    private DbosTupleDesc _tupdesc = null!;

    private static T ConvertField<T>(Func<T> converter, int fieldOrdinal, string dataTypeName)
    {
        try
        {
            return converter();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException or ArgumentException or InvalidCastException)
        {
            throw new InvalidCastException($"Failed to convert column {fieldOrdinal + 1} as {dataTypeName}.", ex);
        }
    }

    private void BeginExecution()
    {
        // Pair the generation change and error reset with the timer callback.
        // If a previous cancel already passed its generation check, let it
        // finish on the separate socket before sending the next statement.
        lock (_operationSync)
        {
            Interlocked.Increment(ref _executionId);
            _error = null;
            _backendException = null;
        }
        ReleaseLazyOversize();
        _lazyRowActive = false;
    }

    internal void MarkCommandTimedOut(long executionId)
    {
        lock (_operationSync)
        {
            if (ExecutionId != executionId)
                return;
            Volatile.Write(ref _error, "Command timeout");
            _backendException = null;
        }
    }

    internal void LogCancelFailure(Exception error)
        => _logger?.LogWarning(error, "Cancel request failed after a command timeout.");

    /// <summary>
    /// Called when a caller-supplied <see cref="CancellationToken"/> cancels an
    /// async operation. Sends a cancel request and drains the response up to
    /// ReadyForQuery so the connection is not left in the middle of a frame.
    /// The original <see cref="OperationCanceledException"/> is rethrown by the
    /// caller after this method returns.
    /// </summary>
    internal async Task HandleUserCancellationAsync(NzCommand nzCommand)
    {
        if (!_commandInFlight)
        {
            _error = null;
            _backendException = null;
            return;
        }

        try
        {
            await CancelQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            LogCancelFailure(error);
            _protocolFaulted = true;
            _commandInFlight = false;
            return;
        }

        if (_messageInProgress)
        {
            // The token fired while a frame was only partially consumed; the
            // remaining payload cannot be skipped safely. Reconnect instead of
            // misinterpreting payload bytes as the next message type.
            _protocolFaulted = true;
            _commandInFlight = false;
            return;
        }

        if (!await DrainCancelledResponseAsync(nzCommand).ConfigureAwait(false))
        {
            _protocolFaulted = true;
            _commandInFlight = false;
        }

        _error = null;
        _backendException = null;
    }

    /// <summary>Drains the response after a command-deadline timer already sent the cancel request.</summary>
    internal Task HandleReaderTimeoutAsync(NzCommand nzCommand)
        => HandleCommandTimeoutAsync(nzCommand, cancelAlreadyRequested: true);


    /// <summary>Executes <paramref name="query"/> with <paramref name="nzCommand"/> setup and returns whether a result was produced.</summary>
    public bool Execute(NzCommand nzCommand, string query)
    {
        PreExecution(nzCommand, query);
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);

        using var timeoutScope = new CommandTimeoutScope(
            this,
            nzCommand.EffectiveCommandTimeout,
            useCancellationToken: false,
            callerToken: CancellationToken.None);
        try
        {
            while (DoNextStep(nzCommand)) ;
        }
        catch (NetezzaException) when (timeoutScope.TimedOut)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        }

        timeoutScope.Stop();
        if (timeoutScope.TimedOut)
        {
            throw new NetezzaException("Command timeout");
        }

        if (_error != null)
        {
            throw CreateCurrentException();
        }

        return true;
    }

    /// <summary>Executes <paramref name="query"/> asynchronously and returns whether a result was produced.</summary>
    public async Task<bool> ExecuteAsync(NzCommand nzCommand, string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await PreExecutionAsync(nzCommand, query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await HandleUserCancellationAsync(nzCommand).ConfigureAwait(false);
            throw;
        }

        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);

        using var timeoutScope = new CommandTimeoutScope(
            this,
            nzCommand.EffectiveCommandTimeout,
            useCancellationToken: true,
            callerToken: cancellationToken);
        try
        {
            while (await DoNextStepAsync(nzCommand, timeoutScope.Token).ConfigureAwait(false)) ;
            timeoutScope.Stop();

            if (_error != null)
            {
                throw CreateCurrentException();
            }

            return true;
        }
        catch (OperationCanceledException) when (timeoutScope?.TimedOut == true && !cancellationToken.IsCancellationRequested)
        {
            await HandleCommandTimeoutAsync(nzCommand, cancelAlreadyRequested: true).ConfigureAwait(false);
            throw new NetezzaException("Command timeout");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await HandleUserCancellationAsync(nzCommand).ConfigureAwait(false);
            throw;
        }
        catch (NetezzaException) when (timeoutScope?.TimedOut == true)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        }
    }

    /// <summary>
    /// Cancels a timed-out command and drains the response the backend sends
    /// for the cancel request (usually ErrorResponse + ReadyForQuery). Without
    /// the drain, the next command mistakes those frames for its own response.
    /// </summary>
    private async Task HandleCommandTimeoutAsync(NzCommand nzCommand, bool cancelAlreadyRequested)
    {
        if (!cancelAlreadyRequested)
        {
            try
            {
                await CancelQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cancelError)
            {
                LogCancelFailure(cancelError);
                _protocolFaulted = true;
                _commandInFlight = false;
                _error = "Command timeout";
                _backendException = null;
                return;
            }
        }

        if (_messageInProgress)
        {
            _protocolFaulted = true;
            _commandInFlight = false;
            _error = "Command timeout";
            _backendException = null;
            return;
        }

        if (!await DrainCancelledResponseAsync(nzCommand).ConfigureAwait(false))
        {
            _protocolFaulted = true;
            _commandInFlight = false;
        }

        _error = "Command timeout";
        _backendException = null;
    }

    /// <summary>
    /// Consumes the response left behind by <see cref="CancelQuery"/> up to
    /// ReadyForQuery. Rows are discarded without decoding. Returns false when
    /// the stream could not be resynchronized (the connection must reconnect).
    /// </summary>
    private async Task<bool> DrainCancelledResponseAsync(NzCommand nzCommand, bool allowCancelRetry = true)
    {
        using var drainSource = new CancellationTokenSource(ProtocolSyncTimeoutMs);
        // A cancel can be lost (sent before the statement started on the
        // backend, or ignored). If the backend has not ended the statement
        // by half the drain deadline, send the cancel request once more;
        // the connection is only given up at the full deadline. Decode-error
        // drains pass allowCancelRetry: false — the statement must run to
        // its natural end, not be cancelled.
        if (allowCancelRetry)
            _ = DrainRetryAsync(ExecutionId, drainSource.Token);
        try
        {
            while (true)
            {
                if (_shouldReadByte)
                {
                    await ReadNextResponseByteAsync(drainSource.Token).ConfigureAwait(false);
                }

                var more = await IntepretReturnedByteAsync(
                    nzCommand,
                    discardRows: true,
                    cancellationToken: drainSource.Token).ConfigureAwait(false);
                if (!more)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("Timed out while draining the cancelled response; reconnect is required.");
            return false;
        }
        catch (Exception error) when (IsProtocolTeardownException(error))
        {
            _logger?.LogWarning(error, "Connection closed while draining the cancelled response.");
            return false;
        }
        catch (Exception error)
        {
            _logger?.LogWarning(error, "Malformed response while draining the cancelled command.");
            return false;
        }
        finally
        {
            // Disposing a CTS alone does not stop Task.Delay.
            drainSource.Cancel();
        }
    }

    private async Task DrainRetryAsync(long executionId, CancellationToken drainToken)
    {
        try
        {
            await Task.Delay(ProtocolSyncTimeoutMs / 2, drainToken).ConfigureAwait(false);
            await CancelExecutionAsync(executionId, drainToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Drain finished or reached its deadline.
        }
        catch (Exception ex)
        {
            LogCancelFailure(ex);
        }
    }

    /// <summary>Executes <paramref name="query"/> and returns a streaming reader over its result set.</summary>
    public NzDataReader ExecuteReader(NzCommand nzCommand, string query)
    {
        PreExecution(nzCommand, query);
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);

        var timeoutScope = new CommandTimeoutScope(
            this,
            nzCommand.EffectiveCommandTimeout,
            useCancellationToken: false,
            callerToken: CancellationToken.None);
        bool returnedReader = false;
        try
        {
            var rdr = new NzDataReader(nzCommand);
            rdr.AttachTimeoutScope(timeoutScope);
            timeoutScope = null!;

            if (rdr.TimedOut)
            {
                rdr.Dispose();
                throw new NetezzaException("Command timeout");
            }

            if (_error != null)
            {
                rdr.Dispose();
                throw CreateCurrentException();
            }

            returnedReader = true;
            return rdr;
        }
        catch (NetezzaException) when (timeoutScope is not null && timeoutScope.TimedOut)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            timeoutScope?.Dispose();
            if (!returnedReader)
                ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        }
    }

    /// <summary>Executes <paramref name="query"/> asynchronously and returns a streaming reader over its result set.</summary>
    public async Task<NzDataReader> ExecuteReaderAsync(NzCommand nzCommand, string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await PreExecutionAsync(nzCommand, query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await HandleUserCancellationAsync(nzCommand).ConfigureAwait(false);
            throw;
        }

        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);

        var timeoutScope = new CommandTimeoutScope(
            this,
            nzCommand.EffectiveCommandTimeout,
            useCancellationToken: true,
            callerToken: cancellationToken);
        bool returnedReader = false;
        try
        {
            var rdr = await NzDataReader.CreateAsync(nzCommand, timeoutScope.Token).ConfigureAwait(false);
            rdr.AttachTimeoutScope(timeoutScope);
            timeoutScope = null!;

            if (rdr.TimedOut)
            {
                await rdr.DisposeAsync().ConfigureAwait(false);
                throw new NetezzaException("Command timeout");
            }

            if (_error != null)
            {
                await rdr.DisposeAsync().ConfigureAwait(false);
                throw CreateCurrentException();
            }

            returnedReader = true;
            return rdr;
        }
        catch (OperationCanceledException) when (timeoutScope?.TimedOut == true && !cancellationToken.IsCancellationRequested)
        {
            await HandleCommandTimeoutAsync(nzCommand, cancelAlreadyRequested: true).ConfigureAwait(false);
            throw new NetezzaException("Command timeout");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await HandleUserCancellationAsync(nzCommand).ConfigureAwait(false);
            throw;
        }
        catch (NetezzaException) when (timeoutScope?.TimedOut == true)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            timeoutScope?.Dispose();
            if (!returnedReader)
                ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        }
    }

    private int _lastResponse = -1;

    private FileStream _nextRelatedFileStream = null!;
    private BulkInsertData? _pendingBulkData;

    /// <summary>
    /// Peeks at the next buffered row message when its type byte has not been
    /// consumed yet. Returns <c>false</c> when no type byte is buffered (or the
    /// previous step already consumed it), so callers can fall back to the
    /// normal asynchronous path. Only <c>RowStandard</c> and <c>DataRow</c>
    /// frames are sized here; their consumption is the only thing this fast
    /// path needs.
    /// </summary>
    internal bool TryPeekBufferedMessage(out byte messageType, out bool complete)
    {
        messageType = 0;
        complete = false;

        var buffer = _readBuffer;
        if (buffer is null || !_shouldReadByte)
            return false;

        return TryPeekRowMessageFrame(buffer, out messageType, out complete);
    }

    /// <summary>
    /// Sizes the frame of a buffered <c>RowStandard</c> or <c>DataRow</c>
    /// message. Any other type reports <c>complete = false</c> so the caller
    /// falls back to the regular parser.
    /// </summary>
    internal static bool TryPeekRowMessageFrame(NzReadBuffer buffer, out byte messageType, out bool complete)
    {
        messageType = 0;
        complete = false;

        int available = buffer.BytesBuffered;
        if (available < 1)
            return false;

        messageType = buffer.PeekByte(0);

        if (messageType == (byte)BackendMessageCode.DataRow)
        {
            // type(1) + sequence(4) + length(4) + payload(length)
            if (available < 9)
                return true;

            uint payloadLength = buffer.PeekUInt32BigEndian(5);
            if (payloadLength > int.MaxValue - 9)
                return true;

            complete = available >= 9 + (int)payloadLength;
            return true;
        }

        if (messageType == (byte)BackendMessageCode.RowStandard)
        {
            // RowStandard carries two lengths: rowLength at offset 5 and the
            // DBOS payload length at offset 9. ResReadDbosTuple consumes only
            // the payload, and rowLength is not validated against it, so size
            // the frame from the payload word and the 13-byte header.
            if (available < 13)
                return true;

            uint payloadLength = buffer.PeekUInt32BigEndian(9);
            if (payloadLength > int.MaxValue - 13)
                return true;

            complete = available >= 13 + (int)payloadLength;
            return true;
        }

        return true;
    }

    internal bool NewRowReceived()
    {
        return _lastResponse == (byte)BackendMessageCode.RowStandard || _lastResponse == (byte)BackendMessageCode.DataRow;
    }
    internal bool NewRowDescriptionReceived()
    {
        return _lastResponse == (byte)BackendMessageCode.RowDescription;
    }
    internal bool NewRowDescriptionStandardReceived()
    {
        return _lastResponse == (byte)BackendMessageCode.RowDescriptionStandard;
    }

    internal bool IsCommandComplete()
    {
        return _lastResponse == (byte)BackendMessageCode.CommandComplete;
    }

    internal bool DoNextStep(NzCommand nzCommand)
    {
        try
        {
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            if (_shouldReadByte)
            {
                ReadNextResponseByte();
            }
            var res = IntepretReturnedByte(nzCommand);
            if (_error != null)
            {
                while (res && _shouldReadByte)
                {
                    ReadNextResponseByte();
                    res = IntepretReturnedByte(nzCommand);
                }
                throw CreateCurrentException();
            }
            return res;
        }
        catch (NetezzaException ex) when (ex.SqlState == "22021")
        {
            // Strict UTF-8 decode failure: drain the rest of the answer
            // (discarding rows) so the connection stays in sync and usable,
            // then surface the decode error. The server statement itself
            // did not fail, so no transaction abort is recorded.
            DrainAnswerDiscardingRows(nzCommand);
            throw;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or SocketException or IOException { InnerException: SocketException })
        {
            _protocolFaulted = true;
            throw;
        }
    }

    private void DrainAnswerDiscardingRows(NzCommand nzCommand)
    {
        try
        {
            while (true)
            {
                if (_shouldReadByte)
                {
                    ReadNextResponseByte();
                }

                bool more = IntepretReturnedByte(nzCommand, discardRows: true);
                if (!more || _error is not null)
                    break;
            }
        }
        catch (Exception)
        {
            _protocolFaulted = true;
        }
    }

    internal async ValueTask<bool> DoNextStepAsync(NzCommand nzCommand, CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            if (_shouldReadByte)
            {
                await ReadNextResponseByteAsync(cancellationToken).ConfigureAwait(false);
            }

            var res = await IntepretReturnedByteAsync(nzCommand, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (_error != null)
            {
                while (res && _shouldReadByte)
                {
                    await ReadNextResponseByteAsync(cancellationToken).ConfigureAwait(false);
                    res = await IntepretReturnedByteAsync(nzCommand, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                throw CreateCurrentException();
            }
            return res;
        }
        catch (NetezzaException ex) when (ex.SqlState == "22021")
        {
            if (!await DrainCancelledResponseAsync(nzCommand, allowCancelRetry: false).ConfigureAwait(false))
                _protocolFaulted = true;
            throw;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or SocketException or IOException { InnerException: SocketException })
        {
            _protocolFaulted = true;
            throw;
        }
    }

    /// <summary>
    /// Drain path for rows the caller will never consume (early close,
    /// <c>SingleRow</c> tail). Framing, length validation, and non-row state
    /// machines are identical to <see cref="DoNextStep"/>; only
    /// <c>RowStandard</c>/<c>DataRow</c> payloads are skipped without decode.
    /// </summary>
    internal bool DoNextStepDiscardingRows(NzCommand nzCommand)
    {
        try
        {
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            if (_shouldReadByte)
            {
                ReadNextResponseByte();
            }
            var res = IntepretReturnedByte(nzCommand, discardRows: true);
            if (_error != null)
            {
                while (res && _shouldReadByte)
                {
                    ReadNextResponseByte();
                    res = IntepretReturnedByte(nzCommand, discardRows: true);
                }
                throw CreateCurrentException();
            }
            return res;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or SocketException or IOException { InnerException: SocketException })
        {
            _protocolFaulted = true;
            throw;
        }
    }

    internal async ValueTask<bool> DoNextStepDiscardingRowsAsync(NzCommand nzCommand, CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfProtocolFaulted();
            ThrowIfProtocolReadUnavailable();
            if (_shouldReadByte)
            {
                await ReadNextResponseByteAsync(cancellationToken).ConfigureAwait(false);
            }

            var res = await IntepretReturnedByteAsync(nzCommand, discardRows: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (_error != null)
            {
                while (res && _shouldReadByte)
                {
                    await ReadNextResponseByteAsync(cancellationToken).ConfigureAwait(false);
                    res = await IntepretReturnedByteAsync(nzCommand, discardRows: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                throw CreateCurrentException();
            }
            return res;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or SocketException or IOException { InnerException: SocketException })
        {
            _protocolFaulted = true;
            throw;
        }
    }

    internal void ReadNextResponseByte()
    {
        try
        {
            ThrowIfProtocolReadUnavailable();
            _lastResponse = _readBuffer!.ReadByteOrEof();
            _shouldReadByte = false;
            _messageInProgress = true;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
    }

    private async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken = default)
    {
        await _readBuffer!.EnsureAsync(1, cancellationToken).ConfigureAwait(false);
        return _readBuffer.ReadByte();
    }

    private async ValueTask<int> ReadInt32Async(CancellationToken cancellationToken = default)
    {
        await _readBuffer!.EnsureAsync(4, cancellationToken).ConfigureAwait(false);
        return _readBuffer.ReadInt32BigEndian();
    }

    private async ValueTask<short> ReadInt16Async(CancellationToken cancellationToken = default)
    {
        await _readBuffer!.EnsureAsync(2, cancellationToken).ConfigureAwait(false);
        return _readBuffer.ReadInt16BigEndian();
    }

    internal long ProtocolReadOffset => _readBuffer?.ConsumedBytes ?? -1;

    private string ProtocolResponseType => (uint)_lastResponse <= byte.MaxValue
        ? $"{(char)_lastResponse} (0x{_lastResponse:X2})"
        : $"0x{_lastResponse:X}";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateProtocolLength(
        int length,
        string field,
        bool allowZero = true,
        long? offset = null)
    {
        // Fast path: numeric checks only. No string interpolation, no context,
        // no exception object on success.
        if ((uint)length <= (uint)ProtocolLengthValidator.MaxPayloadLength)
        {
            if (allowZero || length != 0)
            {
                if (length >= 0)
                    return length;
            }
        }

        return ValidateProtocolLengthSlow(length, field, allowZero, offset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ValidateProtocolLengthSlow(
        int length,
        string field,
        bool allowZero,
        long? offset)
    {
        var context =
            $"response={ProtocolResponseType}, row={_currentProtocolRowNumber}, offset={offset ?? ProtocolReadOffset}";
        try
        {
            return ProtocolLengthValidator.Validate(length, field, allowZero, context);
        }
        catch (NetezzaException)
        {
            _protocolFaulted = true;
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateProtocolLengthAfterOverhead(
        int frameLength,
        int overhead,
        string frameField,
        string payloadField,
        bool payloadAllowZero = true)
    {
        // Fast path: pure arithmetic + range checks, no strings/logging.
        if ((uint)overhead <= (uint)frameLength)
        {
            int payloadLength = frameLength - overhead;
            if ((uint)payloadLength <= (uint)ProtocolLengthValidator.MaxPayloadLength)
            {
                if (payloadAllowZero || payloadLength != 0)
                {
                    if (frameLength > 0 && payloadLength >= 0)
                        return ValidateProtocolLengthAfterOverheadFastLog(
                            frameLength, overhead, frameField, payloadField,
                            payloadLength);
                }
            }
        }

        return ValidateProtocolLengthAfterOverheadSlow(
            frameLength, overhead, frameField, payloadField, payloadAllowZero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateProtocolLengthAfterOverheadFastLog(
        int frameLength,
        int overhead,
        string frameField,
        string payloadField,
        int payloadLength)
    {
        // Debug logging only when enabled; otherwise zero additional work.
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            LogDerivedLengthSlow(frameField, payloadField, frameLength, overhead, payloadLength);
        return payloadLength;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogDerivedLengthSlow(
        string frameField,
        string payloadField,
        int frameLength,
        int overhead,
        int payloadLength)
    {
        _logger?.LogDebug(
            "Backend protocol derived length: ResponseType={ResponseType} FrameField={FrameField} " +
            "PayloadField={PayloadField} FrameLength={FrameLength} Overhead={Overhead} " +
            "PayloadLength={PayloadLength} Offset={Offset} Row={Row}",
            ProtocolResponseType,
            frameField,
            payloadField,
            frameLength,
            overhead,
            payloadLength,
            ProtocolReadOffset,
            _currentProtocolRowNumber);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ValidateProtocolLengthAfterOverheadSlow(
        int frameLength,
        int overhead,
        string frameField,
        string payloadField,
        bool payloadAllowZero)
    {
        var context =
            $"response={ProtocolResponseType}, row={_currentProtocolRowNumber}, offset={ProtocolReadOffset}";
        try
        {
            int payloadLength = ProtocolLengthValidator.ValidateAfterOverhead(
                frameLength,
                overhead,
                frameField,
                payloadField,
                payloadAllowZero,
                context);

            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                LogDerivedLengthSlow(frameField, payloadField, frameLength, overhead, payloadLength);

            return payloadLength;
        }
        catch (NetezzaException)
        {
            _protocolFaulted = true;
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogProtocolLength(
        string field,
        string rawHex,
        int value,
        long offset)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) != true)
            return;
        LogProtocolLengthSlow(field, rawHex, value, offset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogProtocolLengthSlow(
        string field,
        string rawHex,
        int value,
        long offset)
    {
        _logger?.LogDebug(
            "Backend protocol length: ResponseType={ResponseType} ResponseCode=0x{ResponseCode:X2} Field={Field} Value={Value} Raw={RawBytes} Offset={Offset} Row={Row}",
            ProtocolResponseType,
            _lastResponse,
            field,
            value,
            rawHex,
            offset,
            _currentProtocolRowNumber);
    }

    private int ReadProtocolInt32(string field)
    {
        long offset = ProtocolReadOffset;
        var value = _readBuffer!.ReadInt32BigEndian(out uint raw);
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            LogProtocolLength(field, raw.ToString("X8", CultureInfo.InvariantCulture), value, offset);
        return value;
    }

    private int ReadProtocolLength(string field, bool allowZero = true)
    {
        var value = ReadProtocolInt32(field);
        return ValidateProtocolLength(value, field, allowZero);
    }

    private short ReadProtocolInt16Length(string field, bool allowZero = true)
    {
        long offset = ProtocolReadOffset;
        var value = _readBuffer!.ReadInt16BigEndian(out ushort raw);
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            LogProtocolLength(field, raw.ToString("X4", CultureInfo.InvariantCulture), value, offset);
        return checked((short)ValidateProtocolLength(value, field, allowZero));
    }

    private async ValueTask<int> ReadProtocolInt32Async(
        string field,
        CancellationToken cancellationToken = default)
    {
        long offset = ProtocolReadOffset;
        await _readBuffer!.EnsureAsync(sizeof(int), cancellationToken).ConfigureAwait(false);
        var value = _readBuffer.ReadInt32BigEndian(out uint raw);
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            LogProtocolLength(field, raw.ToString("X8", CultureInfo.InvariantCulture), value, offset);
        return value;
    }

    private async ValueTask<int> ReadProtocolLengthAsync(
        string field,
        bool allowZero = true,
        CancellationToken cancellationToken = default)
    {
        var value = await ReadProtocolInt32Async(field, cancellationToken).ConfigureAwait(false);
        return ValidateProtocolLength(value, field, allowZero);
    }

    private async ValueTask<short> ReadProtocolInt16LengthAsync(
        string field,
        bool allowZero = true,
        CancellationToken cancellationToken = default)
    {
        long offset = ProtocolReadOffset;
        await _readBuffer!.EnsureAsync(sizeof(short), cancellationToken).ConfigureAwait(false);
        var value = _readBuffer.ReadInt16BigEndian(out ushort raw);
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            LogProtocolLength(field, raw.ToString("X4", CultureInfo.InvariantCulture), value, offset);
        return checked((short)ValidateProtocolLength(value, field, allowZero));
    }

    private void ThrowIfProtocolFaulted()
    {
        if (_protocolFaulted)
        {
            throw new NetezzaException(
                "The connection encountered a backend protocol error and cannot be reused; reconnect is required.");
        }
    }

    /// <summary>
    /// Reads are unavailable while closed or while teardown is releasing the
    /// protocol resources. This state is separate from <see cref="_disposed"/>
    /// because a connection can be opened again after <see cref="Close"/>.
    /// </summary>
    private bool IsProtocolReadUnavailable
        => Volatile.Read(ref _protocolReadUnavailable) != 0 || _disposed;

    private bool IsProtocolTeardownException(Exception exception)
        => IsProtocolReadUnavailable
            && exception is not NetezzaException
            && exception is not OperationCanceledException;

    private static NetezzaException CreateConnectionClosedException(Exception? innerException = null)
        => innerException is null
            ? new NetezzaException("Connection is closed.")
            : new NetezzaException("Connection was closed during a protocol operation.", innerException);

    private void ThrowIfProtocolReadUnavailable()
    {
        if (IsProtocolReadUnavailable)
        {
            throw CreateConnectionClosedException();
        }
    }

    internal async ValueTask ReadNextResponseByteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfProtocolReadUnavailable();
            _lastResponse = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            _shouldReadByte = false;
            _messageInProgress = true;
        }
        catch (Exception ex) when (IsProtocolTeardownException(ex))
        {
            throw CreateConnectionClosedException(ex);
        }
    }
    private bool _shouldReadByte = true;
    private volatile bool _messageInProgress;

}
