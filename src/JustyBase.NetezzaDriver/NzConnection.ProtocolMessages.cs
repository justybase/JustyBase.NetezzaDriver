using Microsoft.Extensions.Logging;
using System.Text;

namespace JustyBase.NetezzaDriver;

public sealed partial class NzConnection
{
    private bool IntepretReturnedByte(NzCommand nzCommand, bool discardRows = false)
    {
        _shouldReadByte = true;
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            _logger.LogDebug(
                "Backend response: ResponseType={ResponseType} ResponseCode=0x{ResponseCode:X2} Row={Row}",
                ProtocolResponseType,
                _lastResponse,
                _currentProtocolRowNumber);
        ReadProtocolInt32("frameHeaderValue");

        if (_lastResponse == (byte)BackendMessageCode.CommandComplete)
        {
            // portal query command, no tuples returned
            int length = ReadProtocolLength("commandCompletePayloadLength");
            var data = ReadMessagePayload(length);
            HandleCommandComplete(data, length, nzCommand);
            //returnet data informs about command type (SELECT/SET VARIABLE/...)
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Data}", Encoding.UTF8.GetString(data, 0, length));
        }
        else if (_lastResponse == (byte)BackendMessageCode.ReadyForQuery)
        {
            _commandInFlight = false;
            _answerComplete = true;
            _messageInProgress = false;
            EndExternalTransferStatement();
            return false;
        }
        else if (_lastResponse == (byte)'L')
        {
            _messageInProgress = false;
            return false;
        }
        else if (_lastResponse == (byte)'0')
        {
            //return true;
        }
        else if (_lastResponse == (byte)'A')
        {
            //return true;
        }
        else if (_lastResponse == (byte)'P')//80
        {
            int length = ReadProtocolLength("preparedPayloadLength");
            var data = ReadMessagePayload(length);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Data}", Encoding.UTF8.GetString(data, 0, length));
            //doContinue = true;
        }
        else if (_lastResponse == (byte)BackendMessageCode.ErrorResponse)
        {
            int length = ReadProtocolLength("errorPayloadLength");
            var data = ReadMessagePayload(length);
            _backendException = new NetezzaException(BackendDiagnosticResponseParser.Parse(data.AsSpan(0, length)));
            _error = _backendException.Message;
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {_error}", _error);
            //doContinue = true;
        }
        //this STARTS (after 'P') single rowset
        else if (_lastResponse == (byte)BackendMessageCode.RowDescription)
        {
            int length = ReadProtocolLength("rowDescriptionPayloadLength");
            nzCommand.NewPreparedStatement ??= new PreparedStatement();
            var data = ReadMessagePayload(length);
            HandleRowDescription(data, nzCommand);
            // We've got row_desc that allows us to identify what we're going to get back from this statement.
            //nzCommand.NewPreparedStatement.input_funcs = nzCommand.NewPreparedStatement!.Description!.GetFuncArray;
        }
        else if (_lastResponse == (byte)BackendMessageCode.DataRow)//read rows in schema/system queries - hot path
        {
            if (discardRows)
            {
                SkipDataRowPayload();
            }
            else
            {
                int length = ReadProtocolLength("dataRowPayloadLength");
                var data = ReadMessagePayload(length);
                HandleDataRow(data, nzCommand);
            }
        }
        else if (_lastResponse == (byte)BackendMessageCode.RowDescriptionStandard)// metadata for standard query, occurs after BackendMessageCode.RowDescription
        {
            int length = ReadProtocolLength("rowDescriptionStandardPayloadLength");
            _tupdesc = new DbosTupleDesc();
            var data = ReadMessagePayload(length);
            ResGetDbosColumnDescriptions(data.AsSpan(0, length));
            //doContinue = true;
        }
        else if (_lastResponse == (byte)BackendMessageCode.RowStandard)//!!!!!!, main hot path - read rows
        {
            if (discardRows)
                SkipRowStandardPayload();
            else
                ResReadDbosTuple(nzCommand);
            //Thread.Sleep(50);
            //doContinue = true;
        }
        else if (_lastResponse is (byte)'u' or (byte)'U' or (byte)'l' or (byte)'x')
        {
            try
            {
                if (_lastResponse != (byte)'x' && !ExternalTransferPermitted())
                    throw RefuseExternalTransfer(DescribeRefusedTransfer());
                HandleExternalTableProtocolMessage();
            }
            catch
            {
                // A transfer message is only half-consumed when its handler
                // throws (refusal, local file error, bad frame): the rest of
                // the server payload cannot be skipped, so never pool it.
                _protocolFaulted = true;
                throw;
            }
        }
        else if (_lastResponse == (byte)'e')
        {
            try
            {
                if (!ExternalTransferPermitted())
                    throw RefuseExternalTransfer(DescribeRefusedTransfer());
                int length = ReadProtocolLength("fileTransfer.logDirectoryLength", allowZero: false);
                int logDirectoryPayloadLength = ValidateProtocolLengthAfterOverhead(
                    length,
                    1,
                    "fileTransfer.logDirectoryLength",
                    "fileTransfer.logDirectoryPayloadLength");
                string logDir = Encoding.UTF8.GetString(Read(logDirectoryPayloadLength));

                _readBuffer!.ReadByte();
                // ignore one byte as it is null character at the end of the string
                string filename = Encoding.UTF8.GetString(ReadNullTerminatedFileName());
                int logType = _readBuffer.ReadInt32BigEndian();
                if (_pendingBulkData is not null)
                {
                    // Bulk copy logs are captured (bounded) instead of written to a file.
                    if (_pendingBulkData.LogCapture is { } capture)
                        CaptureFileTransferPayload(capture, filename, logType);
                    else
                        DrainFileTransferPayload();
                }
                else if (!_currentExternalSql.HasDeclaredLogDirectory)
                {
                    // No LOGDIR was declared by the user: drain and ignore the
                    // server's log file without writing anything locally and
                    // without faulting the connection.
                    _logger?.LogWarning(
                        "Ignoring server log file transfer for '{LogDir}': the statement did not declare LOGDIR",
                        logDir);
                    DrainFileTransferPayload();
                }
                else
                {
                    string declaredLogDir = AuthorizeLogTransfer(logDir, filename, logType);
                    if (!GetFileFromBE(filename, logType, declaredLogDir))
                    {
                        _logger?.LogDebug("Error in writing file received from BE");
                    }
                }
            }
            catch
            {
                _protocolFaulted = true;
                throw;
            }
            //doContinue = true;
        }
        else if (_lastResponse == (byte)BackendMessageCode.NoticeResponse)
        {
            int length = ReadProtocolLength("noticePayloadLength");
            var data = ReadMessagePayload(length);
            string notice = BackendDiagnosticResponseParser.Parse(data.AsSpan(0, length)).Message;
            OnNoticeReceived(notice, nzCommand);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Notice}", notice);
        }
        else if (_lastResponse == (byte)'I')
        {
            int length = ReadProtocolLength("emptyQueryPayloadLength");
            var data = ReadMessagePayload(length);
            string notice = Encoding.UTF8.GetString(data[0..length]);
            OnNoticeReceived(notice, nzCommand);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Notice}", notice);
            nzCommand.AddRow([]);
        }

        _messageInProgress = false;
        return true;
    }

    private async ValueTask<bool> IntepretReturnedByteAsync(NzCommand nzCommand, bool discardRows = false, CancellationToken cancellationToken = default)
    {
        _shouldReadByte = true;
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
            _logger.LogDebug(
                "Backend response: ResponseType={ResponseType} ResponseCode=0x{ResponseCode:X2} Row={Row}",
                ProtocolResponseType,
                _lastResponse,
                _currentProtocolRowNumber);
        await ReadProtocolInt32Async("frameHeaderValue", cancellationToken)
            .ConfigureAwait(false);

        if (_lastResponse == (byte)BackendMessageCode.CommandComplete)
        {
            int length = await ReadProtocolLengthAsync(
                "commandCompletePayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            HandleCommandComplete(data, length, nzCommand);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Data}", Encoding.UTF8.GetString(data, 0, length));
        }
        else if (_lastResponse == (byte)BackendMessageCode.ReadyForQuery)
        {
            _commandInFlight = false;
            _answerComplete = true;
            _messageInProgress = false;
            EndExternalTransferStatement();
            return false;
        }
        else if (_lastResponse == (byte)'L')
        {
            _messageInProgress = false;
            return false;
        }
        else if (_lastResponse == (byte)'0')
        {
        }
        else if (_lastResponse == (byte)'A')
        {
        }
        else if (_lastResponse == (byte)'P')
        {
            int length = await ReadProtocolLengthAsync(
                "preparedPayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Data}", Encoding.UTF8.GetString(data, 0, length));
        }
        else if (_lastResponse == (byte)BackendMessageCode.ErrorResponse)
        {
            int length = await ReadProtocolLengthAsync(
                "errorPayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            _backendException = new NetezzaException(BackendDiagnosticResponseParser.Parse(data.AsSpan(0, length)));
            _error = _backendException.Message;
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {_error}", _error);
        }
        else if (_lastResponse == (byte)BackendMessageCode.RowDescription)
        {
            int length = await ReadProtocolLengthAsync(
                "rowDescriptionPayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            nzCommand.NewPreparedStatement ??= new PreparedStatement();
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            HandleRowDescription(data, nzCommand);
        }
        else if (_lastResponse == (byte)BackendMessageCode.DataRow)
        {
            if (discardRows)
            {
                await SkipDataRowPayloadAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                int length = await ReadProtocolLengthAsync(
                    "dataRowPayloadLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
                HandleDataRow(data, nzCommand);
            }
        }
        else if (_lastResponse == (byte)BackendMessageCode.RowDescriptionStandard)
        {
            int length = await ReadProtocolLengthAsync(
                "rowDescriptionStandardPayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            _tupdesc = new DbosTupleDesc();
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            ResGetDbosColumnDescriptions(data.AsSpan(0, length));
        }
        else if (_lastResponse == (byte)BackendMessageCode.RowStandard)
        {
            if (discardRows)
                await SkipRowStandardPayloadAsync(cancellationToken).ConfigureAwait(false);
            else
                await ResReadDbosTupleAsync(nzCommand, cancellationToken).ConfigureAwait(false);
        }
        else if (_lastResponse is (byte)'u' or (byte)'U' or (byte)'l' or (byte)'x')
        {
            try
            {
                if (_lastResponse != (byte)'x' && !ExternalTransferPermitted())
                    throw RefuseExternalTransfer(DescribeRefusedTransfer());
                await HandleExternalTableProtocolMessageAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // See the synchronous branch: the payload cannot be safely
                // skipped, so the connection must not be pooled.
                _protocolFaulted = true;
                throw;
            }
        }
        else if (_lastResponse == (byte)'e')
        {
            try
            {
                if (!ExternalTransferPermitted())
                    throw RefuseExternalTransfer(DescribeRefusedTransfer());
                int length = await ReadProtocolLengthAsync(
                    "fileTransfer.logDirectoryLength",
                    allowZero: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                int logDirectoryPayloadLength = ValidateProtocolLengthAfterOverhead(
                    length,
                    1,
                    "fileTransfer.logDirectoryLength",
                    "fileTransfer.logDirectoryPayloadLength");
                var logDirBytes = await ReadAsync(
                    logDirectoryPayloadLength,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                string logDir = Encoding.UTF8.GetString(logDirBytes);

                _ = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                string filename = Encoding.UTF8.GetString(
                    await ReadNullTerminatedFileNameAsync(cancellationToken).ConfigureAwait(false));
                int logType = await ReadInt32Async(cancellationToken).ConfigureAwait(false);
                if (_pendingBulkData is not null)
                {
                    // Bulk copy logs are captured (bounded) instead of written to a file.
                    if (_pendingBulkData.LogCapture is { } capture)
                        await CaptureFileTransferPayloadAsync(capture, filename, logType, cancellationToken).ConfigureAwait(false);
                    else
                        await DrainFileTransferPayloadAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (!_currentExternalSql.HasDeclaredLogDirectory)
                {
                    // No LOGDIR was declared by the user: drain and ignore the
                    // server's log file without writing anything locally and
                    // without faulting the connection.
                    _logger?.LogWarning(
                        "Ignoring server log file transfer for '{LogDir}': the statement did not declare LOGDIR",
                        logDir);
                    await DrainFileTransferPayloadAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    string declaredLogDir = AuthorizeLogTransfer(logDir, filename, logType);
                    if (!await GetFileFromBEAsync(filename, logType, declaredLogDir, cancellationToken).ConfigureAwait(false))
                    {
                        _logger?.LogDebug("Error in writing file received from BE");
                    }
                }
            }
            catch
            {
                _protocolFaulted = true;
                throw;
            }
        }
        else if (_lastResponse == (byte)BackendMessageCode.NoticeResponse)
        {
            int length = await ReadProtocolLengthAsync(
                "noticePayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            string notice = BackendDiagnosticResponseParser.Parse(data.AsSpan(0, length)).Message;
            OnNoticeReceived(notice, nzCommand);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Notice}", notice);
        }
        else if (_lastResponse == (byte)'I')
        {
            int length = await ReadProtocolLengthAsync(
                "emptyQueryPayloadLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            string notice = Encoding.UTF8.GetString(data, 0, length);
            OnNoticeReceived(notice, nzCommand);
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Response received from backend: {Notice}", notice);
            nzCommand.AddRow([]);
        }

        _messageInProgress = false;
        return true;
    }
}
