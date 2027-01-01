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

// External-table export/import and unload file transfer.

namespace JustyBase.NetezzaDriver;

public sealed partial class NzConnection
{

    // Statement-level expectations for the answer currently being read. Set
    // by PreExecution[Async] from the SQL actually sent and cleared when the
    // answer completes, so a transfer message in the answer to any other
    // statement (including the driver's own statements while opening) is
    // refused instead of touching the local file system.
    private ExternalTableSql.Analysis _currentExternalSql = ExternalTableSql.Analysis.None;

    private const int MaxServerFileNameBytes = 32 * 1024;
    private const int MaxLogTransfersPerStatement = 3;

    private readonly HashSet<int> _usedLoadPathIndexes = [];
    private readonly HashSet<int> _usedUnloadPathIndexes = [];
    private readonly HashSet<string> _usedLogTransfers = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private int _logTransferCount;

    // Starts a new statement's transfer authorization window. Any unload
    // stream left over from the previous statement is closed and the file it
    // created (when it was never filled) is removed before permissions reset.
    internal void BeginExternalTransferStatement(string? query)
    {
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        ResetExternalTransferState();
        _currentExternalSql = ExternalTableSql.Analyze(query);
    }

    // Called when the answer reaches ReadyForQuery: a pending unload stream
    // that was opened but never received data is closed and its empty file is
    // deleted, and transfer permissions are cleared.
    internal void EndExternalTransferStatement()
    {
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        ResetExternalTransferState();
        _currentExternalSql = ExternalTableSql.Analysis.None;
    }

    internal void ResetExternalTransferStateForSession()
    {
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        ResetExternalTransferState();
    }

    private void ResetExternalTransferState()
    {
        _usedLoadPathIndexes.Clear();
        _usedUnloadPathIndexes.Clear();
        _usedLogTransfers.Clear();
        _logTransferCount = 0;
    }

    private void ReleasePendingUnloadTransfer(bool cleanupCreatedFile)
    {
        FileStream? stream = _nextRelatedFileStream;
        _nextRelatedFileStream = null!;
        if (stream is not null)
        {
            try { stream.Dispose(); } catch { /* best effort on a dying/aborted stream */ }
        }

        if (cleanupCreatedFile)
            CleanupCreatedUnloadFile();
    }

    // Windows device paths (\\.\...) are not file-system entries. The only
    // device path the driver accepts is a real named pipe (\\.\pipe\NAME) for
    // a transfer on Windows. Everything else under \\.\, \\?\, //./ or //?/
    // is refused: a server must never choose a device, an alternate data
    // stream, or a path that another operating system treats as relative.
    internal static bool IsDevicePath(string path)
        => path.StartsWith(@"\\.\", StringComparison.Ordinal)
           || path.StartsWith(@"\\?\", StringComparison.Ordinal)
           || path.StartsWith("//./", StringComparison.Ordinal)
           || path.StartsWith("//?/", StringComparison.Ordinal);

    // A named pipe is the one device path an EXTERNAL load may legitimately
    // use (REMOTESOURCE 'dotnet'). It is accepted only on Windows and only
    // with a single, simple pipe name: no separators, no drive/stream colon
    // and no ".." that another platform could step through.
    internal static bool IsNamedPipePath(string path)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (!path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;

        ReadOnlySpan<char> rest = path.AsSpan(4);
        int separator = rest.IndexOfAny('\\', '/');
        if (separator <= 0)
            return false;
        if (!rest[..separator].Equals("pipe", StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> name = rest[(separator + 1)..];
        if (name.IsEmpty)
            return false;
        if (name.IndexOfAny('\\', '/', ':') >= 0)
            return false;
        if (name.IndexOf("..", StringComparison.Ordinal) >= 0)
            return false;

        return true;
    }

    // Resolves an external-table local path. Named pipes are handed to
    // FileStream untouched (probing them with FileInfo consumes the server's
    // only listening instance). A device path is refused outright. By
    // default every other path needs LocalDataDir and must stay inside it;
    // with HonorDeclaredExternalPaths the literal path gate from the sent
    // statement is the only path authorization and LocalDataDir does not
    // confine the file.
    internal string ResolveLocalFilePath(string fileName)
    {
        if (IsNamedPipePath(fileName))
            return fileName;

        if (IsDevicePath(fileName))
        {
            throw new NetezzaException(
                $"Refusing external-table file '{fileName}': device paths are not allowed. " +
                "Only a Windows named pipe (\\\\.\\pipe\\NAME) is accepted.");
        }

        if (_honorDeclaredExternalPaths)
            return Path.GetFullPath(fileName);

        if (string.IsNullOrWhiteSpace(_localDataDir))
        {
            throw new NetezzaException(
                $"Refusing external-table file '{fileName}': LocalDataDir is not configured. " +
                "Set LocalDataDir to the directory external-table files may be read from and written to, " +
                "or set ExternalTableTransfers=false when the application does not use external tables.");
        }

        string full = Path.GetFullPath(fileName);
        string root = Path.GetFullPath(_localDataDir);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison) && !string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), comparison))
        {
            throw new NetezzaException(
                $"External table file '{fileName}' is outside the configured LocalDataDir '{_localDataDir}'; refusing to open it.");
        }

        EnsureNoLinkedAncestor(full, root);
        return full;
    }

    // The driver never creates external-table directories, including in the
    // opt-in mode that honors literal SQL paths. Fail with the missing
    // directory named instead of a generic file-open error.
    private static void EnsureParentDirectoryExists(string fullPath, string description)
    {
        if (IsNamedPipePath(fullPath))
            return;

        string? directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            return;

        if (!Directory.Exists(directory))
        {
            throw new NetezzaException(
                $"The directory '{directory}' for {description} '{fullPath}' does not exist or is not a directory. " +
                "The driver does not create directories automatically.");
        }
    }

    // A file directly inside LocalDataDir is fine, but a directory between the
    // root and the file must not be a link/reparse point: a server-chosen name
    // inside a linked directory would escape the configured tree.
    private static void EnsureNoLinkedAncestor(string fullPath, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        string? directory = Path.GetDirectoryName(fullPath);

        for (int depth = 0; depth < 256 && !string.IsNullOrEmpty(directory); depth++)
        {
            string normalizedDirectory = Path.TrimEndingDirectorySeparator(directory);
            if (string.Equals(normalizedDirectory, normalizedRoot, comparison))
                return;

            if (IsLinkOrReparsePoint(normalizedDirectory))
            {
                throw new NetezzaException(
                    $"Refusing external-table file '{fullPath}': '{normalizedDirectory}' is a symbolic link or reparse point.");
            }

            string? parent = Path.GetDirectoryName(normalizedDirectory);
            if (parent is null || string.Equals(parent, normalizedDirectory, comparison))
                return;
            directory = parent;
        }
    }

    internal static bool IsLinkOrReparsePoint(string path)
    {
        if (IsNamedPipePath(path))
            return false;

        if (IsDevicePath(path))
            return true;

        try
        {
            FileSystemInfo info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            if (info.LinkTarget is not null)
                return true;
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            // Fail closed: an uninspectable path is treated as unsafe.
            return true;
        }
    }

    // True when the statement currently being read may legitimately produce
    // file transfers: external-table transfers are enabled and either a bulk
    // copy is streaming from memory or the statement names an EXTERNAL table
    // with REMOTESOURCE.
    private bool ExternalTransferPermitted()
        => _externalTableTransfers
           && (_pendingBulkData is not null || _currentExternalSql.AllowsTransfer);

    private string DescribeRefusedTransfer()
        => !_externalTableTransfers
            ? "external-table transfers are disabled (ExternalTableTransfers=false)"
            : "the current statement did not name an EXTERNAL table with REMOTESOURCE";

    // A refused transfer cannot be drained safely (the payload is
    // server-controlled data), so the session is faulted and must reconnect.
    private NetezzaException RefuseExternalTransfer(string detail)
    {
        _protocolFaulted = true;
        string guidance = _honorDeclaredExternalPaths
            ? "Transfers are only accepted for statements that name an EXTERNAL table with REMOTESOURCE " +
              "in the matching direction. Set ExternalTableTransfers=false if the application does not use external tables."
            : "External-table files require LocalDataDir, and transfers are only accepted for statements " +
              "that name an EXTERNAL table with REMOTESOURCE in the matching direction. Set " +
              "ExternalTableTransfers=false if the application does not use external tables.";
        return new NetezzaException(
            $"Refusing a server-requested external-table file transfer: {detail}. " +
            "The connection is no longer safe to reuse; reconnect is required. " +
            guidance);
    }

    private void EnsureLoadPathAllowed(string serverPath)
    {
        int declared = _currentExternalSql.MatchLoadPathIndex(serverPath);
        if (declared < 0)
        {
            throw RefuseExternalTransfer(
                $"the server named '{serverPath}', which the current statement did not name as a load source");
        }

        if (!_usedLoadPathIndexes.Add(declared))
        {
            throw RefuseExternalTransfer(
                $"the current statement already transferred the load source '{serverPath}'");
        }
    }

    private void EnsureUnloadPathAllowed(string serverPath)
    {
        if (_pendingBulkData is not null)
        {
            throw RefuseExternalTransfer("a bulk copy does not unload to a local file");
        }

        int declared = _currentExternalSql.MatchUnloadPathIndex(serverPath);
        if (declared < 0)
        {
            throw RefuseExternalTransfer(
                $"the server named '{serverPath}', which the current statement did not name as an unload target");
        }

        if (_nextRelatedFileStream is not null)
        {
            throw RefuseExternalTransfer(
                "an unload target is already open for this statement");
        }

        if (!_usedUnloadPathIndexes.Add(declared))
        {
            throw RefuseExternalTransfer(
                $"the current statement already unloaded to '{serverPath}'");
        }
    }

    // Opens the unload target safely: exclusive-create by default (an
    // existing file fails the statement untouched), UnloadTimestamp writes
    // NAME.YYYYMMDD-HHMMSS(.2/.3) instead, UnloadOverwrite truncates after
    // the link check. Links/reparse points are refused in every mode.
    // Files created here are remembered in _createdUnloadFile so a failed
    // unload can remove exactly the file this statement created.
    internal FileStream OpenUnloadFile(string requestedPath, bool useAsync)
    {
        string full = ResolveLocalFilePath(requestedPath);
        if (_honorDeclaredExternalPaths)
            EnsureParentDirectoryExists(full, "external-table unload target");
        if (IsLinkOrReparsePoint(full))
        {
            throw new NetezzaException(
                $"Refusing to open unload file '{full}': symbolic link or reparse point.");
        }

        FileStream Create(string path, FileMode mode)
            => useAsync
                ? new FileStream(path, mode, FileAccess.Write, FileShare.None, 4096, useAsync: true)
                : new FileStream(path, mode, FileAccess.Write);

        if (File.Exists(full))
        {
            if (_unloadOverwrite)
            {
                var existing = Create(full, FileMode.OpenOrCreate);
                existing.SetLength(0);
                _createdUnloadFile = null;
                return existing;
            }

            if (!_unloadTimestamp)
            {
                throw new NetezzaException(
                    $"Unload file '{full}' already exists and was left untouched. " +
                    "Set UnloadOverwrite=true to replace it or UnloadTimestamp=true to write a timestamped name.");
            }
        }

        string? timestampBase = null;
        int timestampSuffix = 2;
        string candidate = full;
        while (true)
        {
            try
            {
                var created = Create(candidate, FileMode.CreateNew);
                _createdUnloadFile = candidate;
                if (!string.Equals(candidate, full, StringComparison.Ordinal))
                {
                    _logger?.LogWarning(
                        "Unload file '{RequestedPath}' already exists; writing the unload to '{ActualPath}' instead.",
                        full, candidate);
                }

                return created;
            }
            catch (IOException ex)
            {
                if (!File.Exists(candidate))
                    throw new NetezzaException("Error while opening unload file", ex);

                if (File.Exists(full) && _unloadTimestamp)
                {
                    candidate = timestampBase is null
                        ? (timestampBase = full + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))
                        : timestampBase + "." + (timestampSuffix++).ToString(CultureInfo.InvariantCulture);
                    continue;
                }

                throw new NetezzaException($"Unload file '{candidate}' already exists and was left untouched.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new NetezzaException("Error while opening unload file", ex);
            }
        }
    }

    private string ResolveLoadFilePath(string fileName)
    {
        string full = ResolveLocalFilePath(fileName);
        if (_honorDeclaredExternalPaths)
            EnsureParentDirectoryExists(full, "external-table load source");
        if (IsLinkOrReparsePoint(full))
        {
            throw new NetezzaException(
                $"Refusing to open external table load file '{full}': symbolic link or reparse point.");
        }

        return full;
    }

    internal void CleanupCreatedUnloadFile()
    {
        string? path = _createdUnloadFile;
        _createdUnloadFile = null;
        if (path is null)
            return;

        try
        {
            if (File.Exists(path) && !IsLinkOrReparsePoint(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to remove unload file '{UnloadPath}' created by the failed statement.", path);
        }
    }

    private void InitializeUnloadFileStream(string fileName)
    {
        try
        {
            _nextRelatedFileStream = OpenUnloadFile(fileName, useAsync: false);
            _logger?.LogDebug("Successfully opened file: {Filename}", _createdUnloadFile ?? fileName);
            byte[] buf = [0, 0, 0, 0];
            WriteSpan(buf);
            Flush();
        }
        catch (IOException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (ArgumentException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (NotSupportedException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            throw;
        }
    }

    private async Task InitializeUnloadFileStreamAsync(string fileName, CancellationToken cancellationToken)
    {
        try
        {
            _nextRelatedFileStream = OpenUnloadFile(fileName, useAsync: true);
            _logger?.LogDebug("Successfully opened file: {Filename}", _createdUnloadFile ?? fileName);
            byte[] buf = [0, 0, 0, 0];
            await WriteSpanAsync(buf, cancellationToken).ConfigureAwait(false);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (ArgumentException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch (NotSupportedException ex)
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            _logger?.LogWarning(ex, "Error while opening file");
            throw new NetezzaException("Error while opening unload file", ex);
        }
        catch
        {
            ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
            throw;
        }
    }

    private void HandleExternalTableProtocolMessage()
    {
        switch (_lastResponse)
        {
            case (byte)'u':
                _readBuffer!.Skip(10);
                _readBuffer.Skip(16);
                int length = ReadProtocolLength("externalTable.fileNameLength");
                if (length > MaxServerFileNameBytes)
                {
                    throw RefuseExternalTransfer(
                        $"the server named an overlong unload target ({length} bytes)");
                }
                var fileNameBytes = Read(length);
                string fileName = Encoding.UTF8.GetString(fileNameBytes, 0, length);
                EnsureUnloadPathAllowed(fileName);
                InitializeUnloadFileStream(fileName);
                return;

            case (byte)'U':
                if (_nextRelatedFileStream is null)
                {
                    throw RefuseExternalTransfer(
                        "an unload data block arrived without a matching unload request");
                }
                ReceiveAndWriteDataToExternal(_nextRelatedFileStream);
                return;

            case (byte)'l':
                XferTable();
                return;

            case (byte)'x':
                _readBuffer!.Skip(4);
                ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
                _logger?.LogWarning("Error operation cancel");
                return;
        }
    }

    private async Task HandleExternalTableProtocolMessageAsync(CancellationToken cancellationToken)
    {
        switch (_lastResponse)
        {
            case (byte)'u':
                await SkipBytesAsync(10, cancellationToken).ConfigureAwait(false);
                await SkipBytesAsync(16, cancellationToken).ConfigureAwait(false);
                int length = await ReadProtocolLengthAsync(
                    "externalTable.fileNameLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (length > MaxServerFileNameBytes)
                {
                    throw RefuseExternalTransfer(
                        $"the server named an overlong unload target ({length} bytes)");
                }
                var fileNameBytes = await ReadAsync(length, cancellationToken: cancellationToken).ConfigureAwait(false);
                string fileName = Encoding.UTF8.GetString(fileNameBytes, 0, length);
                EnsureUnloadPathAllowed(fileName);
                await InitializeUnloadFileStreamAsync(fileName, cancellationToken).ConfigureAwait(false);
                return;

            case (byte)'U':
                if (_nextRelatedFileStream is null)
                {
                    throw RefuseExternalTransfer(
                        "an unload data block arrived without a matching unload request");
                }
                await ReceiveAndWriteDataToExternalAsync(_nextRelatedFileStream, cancellationToken).ConfigureAwait(false);
                return;

            case (byte)'l':
                await XferTableAsync(cancellationToken).ConfigureAwait(false);
                return;

            case (byte)'x':
                await SkipBytesAsync(4, cancellationToken).ConfigureAwait(false);
                ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
                _logger?.LogWarning("Error operation cancel");
                return;
        }
    }

    private void XferTable()
    {
        ReadProtocolInt32("externalTable.frameHeaderValue");
        int clientVersion = 1;

        string filename = NzConnectionHelpers.ClientEncoding.GetString(ReadNullTerminatedFileName());
        EnsureLoadPathAllowed(filename);

        int hostVersion = _readBuffer!.ReadInt32BigEndian();
        PGUtil.WriteInt32(_stream, clientVersion);

        Flush();

        int format = _readBuffer.ReadInt32BigEndian();
        int blockSize = ReadProtocolLength("externalTable.blockSize", allowZero: false);
        _logger?.LogInformation("Format={Format} Block size={BlockSize} Host version={HostVersion}", format, blockSize, hostVersion);

        if (_pendingBulkData is { } bulkData)
        {
            bulkData.WriteRows(_stream, blockSize);
            _logger?.LogInformation("Streamed {RowCount} bulk-insert rows from memory", bulkData.RowCount);
            return;
        }

        int effectiveBlockSize = Math.Max(blockSize, 1);
        try
        {
            using var filehandle = new FileStream(ResolveLoadFilePath(filename), FileMode.Open, FileAccess.Read, FileShare.Read, Math.Max(effectiveBlockSize, 4096), useAsync: false);

            if (_logger?.IsEnabled(LogLevel.Information) == true)
            {
                _logger?.LogInformation("Successfully opened External file to read: {Filename}", filename);
            }

            byte[] bytesBuffer = ArrayPool<byte>.Shared.Rent(effectiveBlockSize);
            try
            {
                while (true)
                {
                    int bytesReaded = filehandle.Read(bytesBuffer, 0, effectiveBlockSize);
                    if (bytesReaded == 0)
                    {
                        break;
                    }

                    Span<byte> dataBytes = bytesBuffer.AsSpan();
                    dataBytes = dataBytes[..bytesReaded];

                    if (blockSize < dataBytes.Length)
                    {
                        int diff = dataBytes.Length - blockSize;

                        PGUtil.WriteInt32(_stream, Core.EXTAB_SOCK_DATA);
                        PGUtil.WriteInt32(_stream, blockSize);
                        WriteSpan(dataBytes[..blockSize]);
                        Flush();

                        PGUtil.WriteInt32(_stream, Core.EXTAB_SOCK_DATA);
                        PGUtil.WriteInt32(_stream, diff);
                        WriteSpan(dataBytes[blockSize..]);
                        Flush();
                    }
                    else
                    {
                        PGUtil.WriteInt32(_stream, Core.EXTAB_SOCK_DATA);
                        PGUtil.WriteInt32(_stream, dataBytes.Length);
                        WriteSpan(dataBytes);
                        Flush();
                    }
                    if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    {
                        _logger?.LogDebug("No. of bytes sent to BE: {BytesSent}", dataBytes.Length);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytesBuffer);
            }

            PGUtil.WriteInt32(_stream, Core.EXTAB_SOCK_DONE);
            Flush();
            _logger?.LogInformation("sent EXTAB_SOCK_DONE to reader");
        }
        catch (IOException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (ArgumentException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (NotSupportedException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
    }

    private async Task XferTableAsync(CancellationToken cancellationToken = default)
    {
        await ReadProtocolInt32Async(
            "externalTable.frameHeaderValue",
            cancellationToken).ConfigureAwait(false);
        int clientVersion = 1;

        string filename = NzConnectionHelpers.ClientEncoding.GetString(
            await ReadNullTerminatedFileNameAsync(cancellationToken).ConfigureAwait(false));
        EnsureLoadPathAllowed(filename);

        int hostVersion = await ReadInt32Async(cancellationToken).ConfigureAwait(false);
        await PGUtil.WriteInt32Async(_stream, clientVersion, cancellationToken).ConfigureAwait(false);
        await FlushAsync(cancellationToken).ConfigureAwait(false);

        int format = await ReadInt32Async(cancellationToken).ConfigureAwait(false);
        int blockSize = await ReadProtocolLengthAsync(
            "externalTable.blockSize",
            allowZero: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        _logger?.LogInformation("Format={Format} Block size={BlockSize} Host version={HostVersion}", format, blockSize, hostVersion);

        if (_pendingBulkData is { } bulkData)
        {
            await bulkData.WriteRowsAsync(_stream, blockSize, cancellationToken).ConfigureAwait(false);
            _logger?.LogInformation("Streamed {RowCount} bulk-insert rows from memory", bulkData.RowCount);
            return;
        }

        int effectiveBlockSize = Math.Max(blockSize, 1);
        try
        {
            await using var filehandle = new FileStream(ResolveLoadFilePath(filename), FileMode.Open, FileAccess.Read, FileShare.Read, Math.Max(effectiveBlockSize, 4096), useAsync: true);

            if (_logger?.IsEnabled(LogLevel.Information) == true)
            {
                _logger?.LogInformation("Successfully opened External file to read: {Filename}", filename);
            }

            byte[] bytesBuffer = ArrayPool<byte>.Shared.Rent(effectiveBlockSize);
            try
            {
                while (true)
                {
                    int bytesReaded = await filehandle.ReadAsync(bytesBuffer.AsMemory(0, effectiveBlockSize), cancellationToken).ConfigureAwait(false);
                    if (bytesReaded == 0)
                    {
                        break;
                    }

                    ReadOnlyMemory<byte> dataBytes = bytesBuffer.AsMemory(0, bytesReaded);
                    await PGUtil.WriteInt32Async(_stream, Core.EXTAB_SOCK_DATA, cancellationToken).ConfigureAwait(false);
                    await PGUtil.WriteInt32Async(_stream, dataBytes.Length, cancellationToken).ConfigureAwait(false);
                    await WriteSpanAsync(dataBytes, cancellationToken).ConfigureAwait(false);
                    await FlushAsync(cancellationToken).ConfigureAwait(false);

                    if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    {
                        _logger?.LogDebug("No. of bytes sent to BE: {BytesSent}", dataBytes.Length);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytesBuffer);
            }

            await PGUtil.WriteInt32Async(_stream, Core.EXTAB_SOCK_DONE, cancellationToken).ConfigureAwait(false);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
            _logger?.LogInformation("sent EXTAB_SOCK_DONE to reader");
        }
        catch (IOException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (ArgumentException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
        catch (NotSupportedException ex)
        {
            _logger?.LogWarning(ex, "Error opening file");
            throw new NetezzaException("Error opening file", ex);
        }
    }

    private void DrainFileTransferPayload()
    {
        while (true)
        {
            int length = ReadProtocolLength("fileTransfer.chunkLength");
            if (length == 0)
                return;
            _ = ReadMessagePayload(length);
        }
    }

    private async Task DrainFileTransferPayloadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            int length = await ReadProtocolLengthAsync(
                "fileTransfer.chunkLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (length == 0)
                return;
            _ = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
        }
    }

    // Bulk-copy log capture: the payload arrives on the wire for the generated
    // marker statement (which declares no LOGDIR), so the file-oriented
    // authorization does not apply. The same name/type/count validation does:
    // a server-supplied name is never used as a path, and capture is bounded.
    private BulkLogCapture.FileState BeginBulkLogCapture(
        BulkLogCapture capture, string filename, int logType)
    {
        ValidateLogFileName(filename);
        if (logType is not (1 or 2 or 3))
            throw RefuseExternalTransfer($"unknown external-table log type {logType}");
        if (_logTransferCount >= MaxLogTransfersPerStatement)
        {
            throw RefuseExternalTransfer(
                $"the current statement already received the maximum of {MaxLogTransfersPerStatement} log file transfers");
        }

        string key = logType.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + filename;
        if (!_usedLogTransfers.Add(key))
        {
            throw RefuseExternalTransfer(
                $"the server repeated the log file transfer '{filename}' (type {logType})");
        }

        _logTransferCount++;
        return capture.BeginFile(filename, logType);
    }

    private void CaptureFileTransferPayload(BulkLogCapture capture, string filename, int logType)
    {
        var state = BeginBulkLogCapture(capture, filename, logType);
        while (true)
        {
            int length = ReadProtocolLength("fileTransfer.chunkLength");
            if (length == 0)
                break;
            var data = ReadMessagePayload(length);
            // The pooled buffer may be longer than the payload; only the first
            // `length` bytes are valid (and only until the next payload read).
            capture.Append(state, data.AsSpan(0, length));
        }
        capture.CompleteFile(state);
        LogBulkLogReceived(state);
    }

    private async Task CaptureFileTransferPayloadAsync(
        BulkLogCapture capture, string filename, int logType, CancellationToken cancellationToken)
    {
        var state = BeginBulkLogCapture(capture, filename, logType);
        while (true)
        {
            int length = await ReadProtocolLengthAsync(
                "fileTransfer.chunkLength",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (length == 0)
                break;
            var data = await ReadMessagePayloadAsync(length, cancellationToken).ConfigureAwait(false);
            // The pooled buffer may be longer than the payload; only the first
            // `length` bytes are valid (and only until the next payload read).
            capture.Append(state, data.AsSpan(0, length));
        }
        capture.CompleteFile(state);
        LogBulkLogReceived(state);
    }

    private void LogBulkLogReceived(BulkLogCapture.FileState state)
    {
        // Counts and sizes only: log lines can quote rejected field values.
        _logger?.LogWarning(
            "Bulk copy received server log file {FileName} (kind {Kind}): {Bytes} bytes, {Lines} lines, {BadRecords} bad records, Truncated={Truncated}",
            state.FileName, state.Kind.ToString(), state.BytesReceived, state.LineCount, state.BadRecords, state.Truncated);
    }

    // Opens a server-supplied log/bad/stats file. By default the file always
    // lands inside LocalDataDir. With HonorDeclaredExternalPaths enabled it
    // lands in the matching LOGDIR declared by the current statement instead
    // (the server's LOGDIR value is only used for the exact-match check, never
    // as a write target). The name must be a simple file name, and a taken
    // name gets a fresh ".2"/".3" suffix so a log is never overwritten.
    private FileStream? OpenRelatedLogFile(
        string filename,
        int logType,
        bool useAsync,
        string declaredLogDirectory,
        out string fullpath)
    {
        string extension = logType switch
        {
            1 => ".nzlog",
            2 => ".nzbad",
            3 => ".nzstats",
            _ => throw RefuseExternalTransfer(
                $"unknown external-table log type {logType}"),
        };

        ValidateLogFileName(filename);

        if (_honorDeclaredExternalPaths)
        {
            if (string.IsNullOrWhiteSpace(declaredLogDirectory) || IsDevicePath(declaredLogDirectory))
            {
                throw new NetezzaException(
                    $"External-table log directory '{declaredLogDirectory}' is not a usable local directory path.");
            }

            string logRoot;
            try
            {
                logRoot = Path.GetFullPath(declaredLogDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
            {
                throw new NetezzaException(
                    $"External-table log directory '{declaredLogDirectory}' is not a valid local directory path.", ex);
            }

            if (!Directory.Exists(logRoot))
            {
                throw new NetezzaException(
                    $"External-table log directory '{declaredLogDirectory}' does not exist or is not a directory. " +
                    "The driver does not create directories automatically.");
            }

            fullpath = Path.GetFullPath(Path.Combine(logRoot, filename + extension));
            fullpath = ResolveLocalFilePath(fullpath);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_localDataDir))
            {
                throw RefuseExternalTransfer(
                    "LocalDataDir is not configured");
            }

            fullpath = Path.GetFullPath(Path.Combine(_localDataDir, filename) + extension);
            fullpath = ResolveLocalFilePath(fullpath);
        }

        if (IsLinkOrReparsePoint(fullpath))
        {
            throw new NetezzaException(
                $"Refusing to open external table log file '{fullpath}': symbolic link or reparse point.");
        }

        string candidate = fullpath;
        int suffix = 2;
        while (File.Exists(candidate))
            candidate = fullpath + "." + (suffix++).ToString(CultureInfo.InvariantCulture);

        if (!string.Equals(candidate, fullpath, StringComparison.Ordinal))
        {
            _logger?.LogWarning(
                "External table log file '{RequestedPath}' already exists; writing to '{ActualPath}' instead.",
                fullpath, candidate);
        }

        fullpath = candidate;
        return useAsync
            ? new FileStream(fullpath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true)
            : new FileStream(fullpath, FileMode.CreateNew, FileAccess.Write);
    }

    private byte[] ReadNullTerminatedFileName()
    {
        var bytes = new List<byte>(64);
        while (true)
        {
            int value = _readBuffer!.ReadByte();
            if (value == 0)
                return bytes.ToArray();
            if (bytes.Count >= MaxServerFileNameBytes)
            {
                throw RefuseExternalTransfer(
                    $"the server supplied a file name longer than {MaxServerFileNameBytes} bytes");
            }
            bytes.Add((byte)value);
        }
    }

    private async Task<byte[]> ReadNullTerminatedFileNameAsync(CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(64);
        while (true)
        {
            int value = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            if (value == 0)
                return bytes.ToArray();
            if (bytes.Count >= MaxServerFileNameBytes)
            {
                throw RefuseExternalTransfer(
                    $"the server supplied a file name longer than {MaxServerFileNameBytes} bytes");
            }
            bytes.Add((byte)value);
        }
    }

    private string AuthorizeLogTransfer(string logDir, string filename, int logType)
    {
        if (!_currentExternalSql.TryGetDeclaredLogDirectory(logDir, out string declaredLogDirectory))
        {
            throw RefuseExternalTransfer(
                $"the server named log directory '{logDir}', which the current statement did not declare in LOGDIR");
        }

        ValidateLogFileName(filename);
        if (logType is not (1 or 2 or 3))
        {
            throw RefuseExternalTransfer(
                $"unknown external-table log type {logType}");
        }

        if (_logTransferCount >= MaxLogTransfersPerStatement)
        {
            throw RefuseExternalTransfer(
                $"the current statement already received the maximum of {MaxLogTransfersPerStatement} log file transfers");
        }

        string key = logType.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + filename;
        if (!_usedLogTransfers.Add(key))
        {
            throw RefuseExternalTransfer(
                $"the server repeated the log file transfer '{filename}' (type {logType})");
        }

        _logTransferCount++;
        return declaredLogDirectory;
    }

    // A log name comes from the server: it must be one plain file name, with
    // no directory separators, drive/stream colon, control characters or
    // parent-directory segments. The extension is appended by the driver.
    private void ValidateLogFileName(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename)
            || filename is "." or ".."
            || filename.IndexOfAny(['\\', '/', ':', '\0']) >= 0
            || filename.Any(char.IsControl)
            || filename.Contains("..", StringComparison.Ordinal))
        {
            throw RefuseExternalTransfer(
                "the server supplied an invalid external-table log file name");
        }
    }

    private bool GetFileFromBE(string filename, int logType, string declaredLogDirectory)
    {
        bool status = true;

        FileStream? fh = OpenRelatedLogFile(
            filename,
            logType,
            useAsync: false,
            declaredLogDirectory,
            out string fullpath);
        if (fh is null)
        {
            throw new InvalidOperationException("External table transfer file was not opened.");
        }

        using (StreamWriter writer = new StreamWriter(fh, Encoding.UTF8))
        {
            while (true)
            {
                int numBytes = ReadProtocolLength("fileTransfer.chunkLength");

                if (numBytes == 0)  // zeros means EOF, no more data
                {
                    break;
                }
                var data = ReadMessagePayload(numBytes);
                if (status)
                {
                    int maxCharCount = NzConnectionHelpers.ClientEncoding.GetMaxCharCount(numBytes);
                    char[] tmpChars = ArrayPool<char>.Shared.Rent(maxCharCount);
                    try
                    {
                        int charsWritten = NzConnectionHelpers.ClientEncoding.GetChars(data, 0, numBytes, tmpChars, 0);
                        writer.Write(tmpChars, 0, charsWritten);
                        writer.Flush();
                        _logger?.LogInformation("Successfully written data into file: {FullPath}", fullpath);
                    }
                    catch (IOException ex)
                    {
                        _logger?.LogWarning(ex, "Error in writing data to file");
                        status = false;
                    }
                    catch (ArgumentException ex)
                    {
                        _logger?.LogWarning(ex, "Error in writing data to file");
                        status = false;
                    }
                    finally
                    {
                        ArrayPool<char>.Shared.Return(tmpChars);
                    }
                }
            }
        }

        return status;
    }

    private async Task<bool> GetFileFromBEAsync(
        string filename,
        int logType,
        string declaredLogDirectory,
        CancellationToken cancellationToken = default)
    {
        bool status = true;

        FileStream? fh = OpenRelatedLogFile(
            filename,
            logType,
            useAsync: true,
            declaredLogDirectory,
            out string fullpath);
        if (fh is null)
        {
            throw new InvalidOperationException("External table transfer file was not opened.");
        }

        await using (fh.ConfigureAwait(false))
        {
            using StreamWriter writer = new StreamWriter(fh, Encoding.UTF8);
            while (true)
            {
                int numBytes = await ReadProtocolLengthAsync(
                    "fileTransfer.chunkLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (numBytes == 0)
                {
                    break;
                }
                var data = await ReadMessagePayloadAsync(numBytes, cancellationToken).ConfigureAwait(false);
                if (status)
                {
                    try
                    {
                        int maxCharCount = NzConnectionHelpers.ClientEncoding.GetMaxCharCount(numBytes);
                        char[] tmpChars = ArrayPool<char>.Shared.Rent(maxCharCount);
                        try
                        {
                            int charsWritten = NzConnectionHelpers.ClientEncoding.GetChars(data, 0, numBytes, tmpChars, 0);
                            await writer.WriteAsync(tmpChars, 0, charsWritten).ConfigureAwait(false);
                            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                            _logger?.LogInformation("Successfully written data into file: {FullPath}", fullpath);
                        }
                        finally
                        {
                            ArrayPool<char>.Shared.Return(tmpChars);
                        }
                    }
                    catch (IOException ex)
                    {
                        _logger?.LogWarning(ex, "Error in writing data to file");
                        status = false;
                    }
                    catch (ArgumentException ex)
                    {
                        _logger?.LogWarning(ex, "Error in writing data to file");
                        status = false;
                    }
                }
            }
        }

        return status;
    }


    private void ReceiveAndWriteDataToExternal(FileStream fh)
    {
        try
        {
            ReceiveAndWriteDataToExternalCore(fh);
            _createdUnloadFile = null;
        }
        catch
        {
            try { fh.Close(); } catch { /* best effort before cleanup */ }
            CleanupCreatedUnloadFile();
            throw;
        }
        finally
        {
            _nextRelatedFileStream = null!;
        }
    }

    private void ReceiveAndWriteDataToExternalCore(FileStream fh)
    {
        if (fh is null)
        {
            throw new NetezzaException("Unload file stream is not initialized.");
        }

        ReadProtocolInt32("externalTable.receiveFrameHeaderValue");

        while (true)
        {
            // Get EXTAB_SOCK Status
            int status;
            try
            {
                status = _readBuffer!.ReadInt32BigEndian();
            }
            catch (IOException ex)
            {
                _logger?.LogWarning(ex, "Error while retrieving status, closing unload file");
                fh.Close();
                throw new NetezzaException("Error while retrieving unload status", ex);
            }

            if (status == Core.EXTAB_SOCK_DATA)
            {
                // get number of bytes in block
                int numBytes = ReadProtocolLength("externalTable.chunkLength");
                byte[] bytes = ArrayPool<byte>.Shared.Rent(numBytes);
                try
                {
                    bytes = Read(numBytes, bytes);
                    fh.Write(bytes, 0, numBytes);
                    fh.Flush();
                    _logger?.LogInformation("Successfully written data into file");
                }
                catch (IOException ex)
                {
                    _logger?.LogWarning(ex, "Error in writing data to file");
                    throw new NetezzaException("Error in writing data to unload file", ex);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
                continue;
            }

            if (status == Core.EXTAB_SOCK_DONE)
            {
                fh.Close();
                _logger?.LogInformation("unload - done receiving data");
                break;
            }

            if (status == Core.EXTAB_SOCK_ERROR)
            {
                //int len = HUnpack(_read(2));
                short len = ReadProtocolInt16Length("externalTable.errorMessageLength");

                string errorMsg = NzConnectionHelpers.ClientEncoding.GetString(Read(len));
                //len = HUnpack(_read(2));
                len = ReadProtocolInt16Length("externalTable.errorObjectLength");
                string errorObject = NzConnectionHelpers.ClientEncoding.GetString(Read(len));

                _logger?.LogWarning("unload - ErrorMsg: {ErrorMsg}", errorMsg);
                _logger?.LogWarning("unload - ErrorObj: {ErrorObject}", errorObject);

                fh.Close();
                _logger?.LogDebug("unload - done receiving data");
                throw new NetezzaException($"Unload error: {errorMsg}. Object: {errorObject}");
            }
            else
            {
                fh.Close();
                throw new NetezzaException($"Unknown unload status code: {status}");
            }
        }
    }

    private async Task ReceiveAndWriteDataToExternalAsync(FileStream fh, CancellationToken cancellationToken = default)
    {
        try
        {
            await ReceiveAndWriteDataToExternalCoreAsync(fh, cancellationToken).ConfigureAwait(false);
            _createdUnloadFile = null;
        }
        catch
        {
            try { await fh.DisposeAsync().ConfigureAwait(false); } catch { /* best effort before cleanup */ }
            CleanupCreatedUnloadFile();
            throw;
        }
        finally
        {
            _nextRelatedFileStream = null!;
        }
    }

    private async Task ReceiveAndWriteDataToExternalCoreAsync(FileStream fh, CancellationToken cancellationToken = default)
    {
        if (fh is null)
        {
            throw new NetezzaException("Unload file stream is not initialized.");
        }

        await ReadProtocolInt32Async(
            "externalTable.receiveFrameHeaderValue",
            cancellationToken).ConfigureAwait(false);

        while (true)
        {
            int status;
            try
            {
                status = await ReadInt32Async(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                _logger?.LogWarning(ex, "Error while retrieving status, closing unload file");
                await fh.DisposeAsync().ConfigureAwait(false);
                throw new NetezzaException("Error while retrieving unload status", ex);
            }

            if (status == Core.EXTAB_SOCK_DATA)
            {
                int numBytes = await ReadProtocolLengthAsync(
                    "externalTable.chunkLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                try
                {
                    byte[] bytes = ArrayPool<byte>.Shared.Rent(numBytes);
                    try
                    {
                        await _readBuffer!.ReadExactlyAsync(bytes.AsMemory(0, numBytes), cancellationToken).ConfigureAwait(false);
                        await fh.WriteAsync(bytes.AsMemory(0, numBytes), cancellationToken).ConfigureAwait(false);
                        await fh.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(bytes);
                    }
                    _logger?.LogInformation("Successfully written data into file");
                }
                catch (IOException ex)
                {
                    _logger?.LogWarning(ex, "Error in writing data to file");
                    throw new NetezzaException("Error in writing data to unload file", ex);
                }
                continue;
            }

            if (status == Core.EXTAB_SOCK_DONE)
            {
                await fh.DisposeAsync().ConfigureAwait(false);
                _logger?.LogInformation("unload - done receiving data");
                break;
            }

            if (status == Core.EXTAB_SOCK_ERROR)
            {
                short len = await ReadProtocolInt16LengthAsync(
                    "externalTable.errorMessageLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                string errorMsg = NzConnectionHelpers.ClientEncoding.GetString(await ReadAsync(len, cancellationToken: cancellationToken).ConfigureAwait(false));
                len = await ReadProtocolInt16LengthAsync(
                    "externalTable.errorObjectLength",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                string errorObject = NzConnectionHelpers.ClientEncoding.GetString(await ReadAsync(len, cancellationToken: cancellationToken).ConfigureAwait(false));

                _logger?.LogWarning("unload - ErrorMsg: {ErrorMsg}", errorMsg);
                _logger?.LogWarning("unload - ErrorObj: {ErrorObject}", errorObject);

                await fh.DisposeAsync().ConfigureAwait(false);
                _logger?.LogDebug("unload - done receiving data");
                throw new NetezzaException($"Unload error: {errorMsg}. Object: {errorObject}");
            }
            else
            {
                await fh.DisposeAsync().ConfigureAwait(false);
                throw new NetezzaException($"Unknown unload status code: {status}");
            }
        }
    }

}
