using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Writes rows to a Netezza table using the external-table import protocol.
/// </summary>
/// <remarks>
/// Rows are supplied in destination-column order. Set <see cref="ColumnNames"/>
/// to target a subset or a specific column order. Values that cannot be
/// represented safely by the text import format are inserted row by row.
/// </remarks>
public sealed class NzBulkCopy
{
    private readonly NzConnection _connection;
    private readonly List<string> _columnNames = [];

    internal NzBulkCopy(NzConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>
    /// Gets or sets the destination table. A schema-qualified name is allowed.
    /// </summary>
    public string DestinationTableName { get; set; } = string.Empty;

    /// <summary>
    /// Optional target column names, in the same order as each source row.
    /// When empty, values are assigned in the table's physical column order.
    /// </summary>
    public IList<string> ColumnNames => _columnNames;

    /// <summary>Maximum formatted UTF-16 lengths for the streaming overload,
    /// one per source column, in destination order (1 to 16000).</summary>
    public IList<int> StreamingColumnWidths { get; } = new List<int>();

    /// <summary>Optional cumulative count of complete rows sent to the server.
    /// A progress notification does not imply a commit.</summary>
    public IProgress<int>? StreamingProgress { get; set; }

    private int _notifyAfter;
    private int? _maxErrors;
    private int _bulkCopyTimeout;
    private int _maxCapturedWarnings = 1000;
    private long _maxCapturedLogBytes = 1 << 20;
    private long _lastNotifiedRows;

    /// <summary>The number of rows to process before a <see cref="RowsCopied"/> event is raised.
    /// The default (0) disables notifications, matching the convention of the other ADO.NET bulk-copy APIs.</summary>
    public int NotifyAfter
    {
        get => _notifyAfter;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _notifyAfter = value;
        }
    }

    /// <summary>Raised every time the number of rows specified by <see cref="NotifyAfter"/> has been
    /// processed. Receipt of the event does not imply that any rows were committed. Setting
    /// <see cref="NzRowsCopiedEventArgs.Abort"/> aborts the operation; aborting an in-flight
    /// transfer faults the connection, which must be reopened.</summary>
    public event EventHandler<NzRowsCopiedEventArgs>? RowsCopied;

    /// <summary>The maximum number of server-rejected rows a load may skip. When set, the value is
    /// sent to the server as <c>MAXERRORS MaxErrors + 1</c> (NPS fails the statement when the bad-row
    /// count reaches MAXERRORS). Null (the default) sends no MAXERRORS option, so the server default
    /// applies, as before this property existed.</summary>
    public int? MaxErrors
    {
        get => _maxErrors;
        set
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegative(value.Value);
            _maxErrors = value;
        }
    }

    /// <summary>Timeout in seconds for one bulk operation. Zero (the default) inherits the
    /// connection/command timeout; a positive value overrides it for this bulk copy only.</summary>
    public int BulkCopyTimeout
    {
        get => _bulkCopyTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _bulkCopyTimeout = value;
        }
    }

    /// <summary>Maximum number of parsed bad-record warnings retained from the server load log.
    /// Additional bad records are still counted in <see cref="NzBulkCopyResult.WarningCount"/>.</summary>
    public int MaxCapturedWarnings
    {
        get => _maxCapturedWarnings;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxCapturedWarnings = value;
        }
    }

    /// <summary>Maximum number of server log bytes captured per bulk operation. Payload beyond the
    /// cap is drained without decoding and reported as truncated in the result metadata.</summary>
    public long MaxCapturedLogBytes
    {
        get => _maxCapturedLogBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxCapturedLogBytes = value;
        }
    }

    private void ResetNotifyState() => _lastNotifiedRows = 0;

    // Returns true when a handler requested abort.
    private bool RaiseRowsCopied(long rowsCopied)
    {
        int after = _notifyAfter;
        var handler = RowsCopied;
        if (after <= 0 || handler is null)
            return false;
        bool abort = false;
        while (rowsCopied >= _lastNotifiedRows + after)
        {
            _lastNotifiedRows += after;
            var args = new NzRowsCopiedEventArgs(_lastNotifiedRows);
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                throw new BulkCopyCallbackException(ex);
            }
            if (args.Abort)
            {
                abort = true;
                break;
            }
            after = _notifyAfter;
            if (after <= 0)
                break;
        }
        return abort;
    }

    private BulkLogCapture CreateCapture() => new(
        MaxCapturedWarnings,
        MaxCapturedLogBytes,
        _columnNames.Count > 0 ? [.. _columnNames] : null);

    private void ApplyBulkTimeout(NzCommand command)
    {
        if (_bulkCopyTimeout > 0)
            command.CommandTimeout = _bulkCopyTimeout;
    }

    private static void AttachDiagnostics(NetezzaException error, BulkLogCapture? capture, long rowsSent)
    {
        if (capture is not null)
            error.SetBulkDiagnostics(capture.Snapshot().Warnings, rowsSent);
    }

    private static void RethrowCallbackFailure(BulkCopyCallbackException ex)
    {
        ExceptionDispatchInfo.Capture(ex.InnerException ?? ex).Throw();
    }

    private NzBulkCopyResult BuildResult(BulkLogCapture? capture, long rowsSent, long rowsInserted)
    {
        var snapshot = capture?.Snapshot();
        var warnings = snapshot?.Warnings ?? [];
        if (MaxErrors.HasValue && rowsSent - rowsInserted > MaxErrors.Value)
        {
            var error = new NetezzaException(
                $"Bulk copy to {DestinationTableName} rejected {rowsSent - rowsInserted} rows, exceeding MaxErrors={MaxErrors.Value}.",
                "22000");
            error.SetBulkDiagnostics(warnings, rowsSent);
            throw error;
        }
        return new NzBulkCopyResult(
            DestinationTableName,
            rowsSent,
            rowsInserted,
            warnings,
            snapshot?.WarningCount ?? 0,
            snapshot?.Logs ?? []);
    }

    private NzBulkCopyResult EmptyResult() => new(DestinationTableName, 0, 0, [], 0, []);

    /// <summary>
    /// Streams a single external-table INSERT using the declared column widths and returns
    /// the number of rows inserted. An error during transfer closes the connection.
    /// No rows are retried.
    /// </summary>
    public async Task<int> WriteToServerAsync(
        IAsyncEnumerable<object?[]> rows,
        CancellationToken cancellationToken = default)
        => checked((int)(await WriteToServerStreamingResultAsync(rows, captureLogs: false, cancellationToken).ConfigureAwait(false)).RowsInserted);

    /// <summary>
    /// Streams a single external-table INSERT using the declared column widths and returns
    /// the full result, including any server load-log warnings. An error during transfer
    /// closes the connection. No rows are retried.
    /// </summary>
    public Task<NzBulkCopyResult> WriteToServerStreamingWithResultAsync(
        IAsyncEnumerable<object?[]> rows,
        CancellationToken cancellationToken = default)
        => WriteToServerStreamingResultAsync(rows, captureLogs: true, cancellationToken);

    private async Task<NzBulkCopyResult> WriteToServerStreamingResultAsync(
        IAsyncEnumerable<object?[]> rows,
        bool captureLogs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStreamingSetup();
        ResetNotifyState();
        int[] widths = StreamingColumnWidths.ToArray();
        if (widths.Length == 0 || (_columnNames.Count != 0 && _columnNames.Count != widths.Length))
            throw new InvalidOperationException("Set StreamingColumnWidths for each source column.");
        BulkInsertData.ValidateStreamingWidths(widths);
        string target = BuildInsertTarget(widths.Length);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var source = rows.GetAsyncEnumerator(lifetime.Token);
        if (!await source.MoveNextAsync().ConfigureAwait(false))
            return EmptyResult();
        cancellationToken.ThrowIfCancellationRequested();
        string[]? targetTypes = null;
        Encoding[]? encodings = null;
        if (MaxErrors.HasValue)
        {
            var resolved = await ResolveTargetColumnsAsync(widths.Length, cancellationToken).ConfigureAwait(false);
            targetTypes = resolved.Types;
            encodings = resolved.Encodings;
        }
        var data = BulkInsertData.CreateStreaming(widths, source, lifetime, StreamingProgress, RaiseRowsCopied, targetTypes, encodings);
        return await ExecuteStreamingResultAsync(target, data, captureLogs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams the remaining rows of a <see cref="DbDataReader"/> through a single
    /// external-table INSERT without buffering the rows. Column widths come from
    /// <see cref="StreamingColumnWidths"/> when it is set; otherwise they are
    /// derived from the reader's column schema before the first row is read.
    /// The reader must belong to a different connection than this bulk copy. It
    /// stays owned by the caller and is not closed by this method.
    /// An error during transfer closes the destination connection. No rows are retried.
    /// </summary>
    public async Task<int> WriteToServerStreamingAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
        => checked((int)(await WriteToServerStreamingResultAsync(reader, captureLogs: false, cancellationToken).ConfigureAwait(false)).RowsInserted);

    /// <summary>
    /// Streams the remaining rows of a <see cref="DbDataReader"/> through a single
    /// external-table INSERT without buffering the rows and returns the full result,
    /// including any server load-log warnings. See <see cref="WriteToServerStreamingAsync(DbDataReader, CancellationToken)"/>.
    /// </summary>
    public Task<NzBulkCopyResult> WriteToServerStreamingWithResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
        => WriteToServerStreamingResultAsync(reader, captureLogs: true, cancellationToken);

    private async Task<NzBulkCopyResult> WriteToServerStreamingResultAsync(
        DbDataReader reader,
        bool captureLogs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStreamingSetup();
        ResetNotifyState();
        if (reader.IsClosed)
            throw new InvalidOperationException("The source data reader is closed.");
        if (reader is NzDataReader { OwningConnection: { } sourceConnection }
            && ReferenceEquals(sourceConnection, _connection))
        {
            throw new InvalidOperationException(
                "The source reader uses the destination connection. Open the source reader on a separate " +
                "connection or use the buffered WriteToServerAsync(DbDataReader) overload.");
        }
        int columnCount = reader.FieldCount;
        if (columnCount == 0)
            throw new InvalidOperationException("The source data reader has no columns.");
        if (_columnNames.Count != 0 && _columnNames.Count != columnCount)
        {
            throw new InvalidOperationException(
                $"ColumnNames contains {_columnNames.Count} columns, but the source reader has {columnCount} fields.");
        }

        int[] widths;
        if (StreamingColumnWidths.Count > 0)
        {
            if (StreamingColumnWidths.Count != columnCount)
            {
                throw new InvalidOperationException(
                    $"StreamingColumnWidths contains {StreamingColumnWidths.Count} entries, but the source reader has {columnCount} fields.");
            }
            widths = StreamingColumnWidths.ToArray();
        }
        else
        {
            widths = BulkCopySchemaWidths.Derive(reader);
        }

        BulkInsertData.ValidateStreamingWidths(widths);
        string target = BuildInsertTarget(columnCount);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var source = new DbDataReaderRowSource(reader, lifetime.Token);
        if (!await source.MoveNextAsync().ConfigureAwait(false))
            return EmptyResult();
        cancellationToken.ThrowIfCancellationRequested();
        string[]? targetTypes = null;
        Encoding[]? encodings = null;
        if (MaxErrors.HasValue)
        {
            var resolved = await ResolveTargetColumnsAsync(columnCount, cancellationToken).ConfigureAwait(false);
            targetTypes = resolved.Types;
            encodings = resolved.Encodings;
        }
        var data = BulkInsertData.CreateStreaming(widths, source, lifetime, StreamingProgress, RaiseRowsCopied, targetTypes, encodings);
        return await ExecuteStreamingResultAsync(target, data, captureLogs, cancellationToken).ConfigureAwait(false);
    }

    private void ValidateStreamingSetup()
    {
        ValidateConnectionAndDestination();
        if (!_connection.BulkInsertEnabled)
            throw new InvalidOperationException("Streaming requires BulkInsert and ExternalTableTransfers.");
    }

    private async Task<NzBulkCopyResult> ExecuteStreamingResultAsync(
        string target,
        BulkInsertData data,
        bool captureLogs,
        CancellationToken cancellationToken)
    {
        var capture = captureLogs || MaxErrors.HasValue ? CreateCapture() : null;
        data.LogCapture = capture;
        await using var command = (NzCommand)_connection.CreateCommand();
        ApplyBulkTimeout(command);
        long inserted;
        try
        {
            int affected = await command.ExecuteBulkCopyAsync(BuildBulkInsertSql(target, data), data, cancellationToken)
                .ConfigureAwait(false);
            if (data.RowCount == 0)
                throw new NetezzaException("Server completed the statement without requesting the bulk data.");
            inserted = affected >= 0 ? affected : data.RowCount;
        }
        catch (NetezzaException ex)
        {
            AttachDiagnostics(ex, capture, data.SentRows);
            throw;
        }
        return BuildResult(capture, data.SentRows, inserted);
    }

    private sealed class DbDataReaderRowSource(DbDataReader reader, CancellationToken cancellationToken)
        : IAsyncEnumerator<object?[]>
    {
        // Reused for every row: the streaming encoder consumes the row before
        // the next MoveNextAsync call.
        private readonly object?[] _row = new object?[reader.FieldCount];

        public object?[] Current => _row;

        public async ValueTask<bool> MoveNextAsync()
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return false;
            for (int i = 0; i < _row.Length; i++)
            {
                object value = reader.GetValue(i);
                _row[i] = value is DBNull ? null : value;
            }
            return true;
        }

        public ValueTask DisposeAsync() => default;
    }

    /// <summary>
    /// Writes a collection of positional rows and returns the number of rows
    /// inserted. Each row must contain the same number of values.
    /// </summary>
    public int WriteToServer(IEnumerable<object?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var materialized = rows.ToList();
        return checked((int)WriteMaterializedResult(materialized, captureLogs: false).RowsInserted);
    }

    /// <summary>Writes a collection of positional rows and returns the full result, including any
    /// server load-log warnings. Each row must contain the same number of values.</summary>
    public NzBulkCopyResult WriteToServerWithResult(IEnumerable<object?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var materialized = rows.ToList();
        return WriteMaterializedResult(materialized, captureLogs: true);
    }

    /// <summary>
    /// Writes all rows from a <see cref="DataTable"/> in source-column order.
    /// </summary>
    public int WriteToServer(DataTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return WriteToServer(ReadDataTable(table));
    }

    /// <summary>Writes all rows from a <see cref="DataTable"/> in source-column order and returns
    /// the full result, including any server load-log warnings.</summary>
    public NzBulkCopyResult WriteToServerWithResult(DataTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return WriteToServerWithResult(ReadDataTable(table));
    }

    /// <summary>
    /// Writes all remaining rows from a data reader in field order.
    /// </summary>
    public int WriteToServer(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var rows = new List<object?[]>();
        while (reader.Read())
            rows.Add(ReadCurrentRow(reader));
        return checked((int)WriteMaterializedResult(rows, captureLogs: false).RowsInserted);
    }

    /// <summary>Writes all remaining rows from a data reader in field order and returns the full
    /// result, including any server load-log warnings.</summary>
    public NzBulkCopyResult WriteToServerWithResult(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var rows = new List<object?[]>();
        while (reader.Read())
            rows.Add(ReadCurrentRow(reader));
        return WriteMaterializedResult(rows, captureLogs: true);
    }

    /// <summary>
    /// Asynchronously writes positional rows and returns the number inserted.
    /// Enumeration is performed before the network operation begins.
    /// </summary>
    public async Task<int> WriteToServerAsync(
        IEnumerable<object?[]> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        cancellationToken.ThrowIfCancellationRequested();
        return checked((int)(await WriteMaterializedResultAsync(rows.ToList(), captureLogs: false, cancellationToken).ConfigureAwait(false)).RowsInserted);
    }

    /// <summary>Asynchronously writes positional rows and returns the full result, including any
    /// server load-log warnings. Enumeration is performed before the network operation begins.</summary>
    public Task<NzBulkCopyResult> WriteToServerWithResultAsync(
        IEnumerable<object?[]> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        cancellationToken.ThrowIfCancellationRequested();
        return WriteMaterializedResultAsync(rows.ToList(), captureLogs: true, cancellationToken);
    }

    /// <summary>
    /// Asynchronously writes all rows from a <see cref="DataTable"/>.
    /// </summary>
    public async Task<int> WriteToServerAsync(
        DataTable table,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        cancellationToken.ThrowIfCancellationRequested();
        return checked((int)(await WriteMaterializedResultAsync(ReadDataTable(table).ToList(), captureLogs: false, cancellationToken).ConfigureAwait(false)).RowsInserted);
    }

    /// <summary>Asynchronously writes all rows from a <see cref="DataTable"/> and returns the full
    /// result, including any server load-log warnings.</summary>
    public Task<NzBulkCopyResult> WriteToServerWithResultAsync(
        DataTable table,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        cancellationToken.ThrowIfCancellationRequested();
        return WriteMaterializedResultAsync(ReadDataTable(table).ToList(), captureLogs: true, cancellationToken);
    }

    /// <summary>
    /// Asynchronously reads and writes all remaining rows from a data reader.
    /// </summary>
    public async Task<int> WriteToServerAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(ReadCurrentRow(reader));
        }
        return checked((int)(await WriteMaterializedResultAsync(rows, captureLogs: false, cancellationToken).ConfigureAwait(false)).RowsInserted);
    }

    /// <summary>Asynchronously reads and writes all remaining rows from a data reader and returns
    /// the full result, including any server load-log warnings.</summary>
    public async Task<NzBulkCopyResult> WriteToServerWithResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(ReadCurrentRow(reader));
        }
        return await WriteMaterializedResultAsync(rows, captureLogs: true, cancellationToken).ConfigureAwait(false);
    }

    private NzBulkCopyResult WriteMaterializedResult(List<object?[]> rows, bool captureLogs)
    {
        ValidateConnectionAndDestination();
        ResetNotifyState();
        int columnCount = ValidateRows(rows);
        if (rows.Count == 0)
            return EmptyResult();

        var sqlTarget = BuildInsertTarget(columnCount);
        string[]? targetTypes = null;
        Encoding[]? encodings = null;
        if (MaxErrors.HasValue && _connection.BulkInsertEnabled && rows.Count >= 2)
        {
            var resolved = ResolveTargetColumns(columnCount);
            targetTypes = resolved.Types;
            encodings = resolved.Encodings;
        }
        var data = _connection.BulkInsertEnabled && rows.Count >= 2
            ? BulkInsertData.Create(columnCount, rows, targetTypes, encodings)
            : null;

        using var command = (NzCommand)_connection.CreateCommand();
        ApplyBulkTimeout(command);
        if (data is not null)
        {
            var capture = captureLogs || MaxErrors.HasValue ? CreateCapture() : null;
            data.LogCapture = capture;
            data.RowsCopiedNotify = RaiseRowsCopied;
            long inserted;
            try
            {
                string sql = BuildBulkInsertSql(sqlTarget, data);
                int affected = command.ExecuteBulkCopy(sql, data);
                inserted = affected >= 0 ? affected : rows.Count;
            }
            catch (NetezzaException ex)
            {
                AttachDiagnostics(ex, capture, data.SentRows);
                throw;
            }
            return BuildResult(capture, data.SentRows, inserted);
        }

        long total = 0;
        foreach (var row in rows)
        {
            command.CommandText = BuildRowInsertSql(sqlTarget, row);
            int affected = command.ExecuteNonQuery();
            total += affected > 0 ? affected : 1;
            try
            {
                if (RaiseRowsCopied(total))
                    throw new BulkCopyAbortedException();
            }
            catch (BulkCopyCallbackException ex)
            {
                RethrowCallbackFailure(ex);
            }
        }
        return BuildResult(null, rows.Count, total);
    }

    private async Task<NzBulkCopyResult> WriteMaterializedResultAsync(
        List<object?[]> rows,
        bool captureLogs,
        CancellationToken cancellationToken)
    {
        ValidateConnectionAndDestination();
        ResetNotifyState();
        cancellationToken.ThrowIfCancellationRequested();
        int columnCount = ValidateRows(rows);
        if (rows.Count == 0)
            return EmptyResult();

        var sqlTarget = BuildInsertTarget(columnCount);
        string[]? targetTypes = null;
        Encoding[]? encodings = null;
        if (MaxErrors.HasValue && _connection.BulkInsertEnabled && rows.Count >= 2)
        {
            var resolved = await ResolveTargetColumnsAsync(columnCount, cancellationToken).ConfigureAwait(false);
            targetTypes = resolved.Types;
            encodings = resolved.Encodings;
        }
        var data = _connection.BulkInsertEnabled && rows.Count >= 2
            ? BulkInsertData.Create(columnCount, rows, targetTypes, encodings)
            : null;

        await using var command = (NzCommand)_connection.CreateCommand();
        ApplyBulkTimeout(command);
        if (data is not null)
        {
            var capture = captureLogs || MaxErrors.HasValue ? CreateCapture() : null;
            data.LogCapture = capture;
            data.RowsCopiedNotify = RaiseRowsCopied;
            long inserted;
            try
            {
                string sql = BuildBulkInsertSql(sqlTarget, data);
                int affected = await command.ExecuteBulkCopyAsync(sql, data, cancellationToken).ConfigureAwait(false);
                inserted = affected >= 0 ? affected : rows.Count;
            }
            catch (NetezzaException ex)
            {
                AttachDiagnostics(ex, capture, data.SentRows);
                throw;
            }
            return BuildResult(capture, data.SentRows, inserted);
        }

        long total = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            command.CommandText = BuildRowInsertSql(sqlTarget, row);
            int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            total += affected > 0 ? affected : 1;
            try
            {
                if (RaiseRowsCopied(total))
                    throw new BulkCopyAbortedException();
            }
            catch (BulkCopyCallbackException ex)
            {
                RethrowCallbackFailure(ex);
            }
        }
        return BuildResult(null, rows.Count, total);
    }

    private void ValidateConnectionAndDestination()
    {
        if (_connection.State != ConnectionState.Open)
            throw new InvalidOperationException("The Netezza connection must be open before writing rows.");
        if (string.IsNullOrWhiteSpace(DestinationTableName))
            throw new InvalidOperationException("DestinationTableName must be set before writing rows.");
        _ = FormatIdentifierPath(DestinationTableName, allowQualified: true);
    }

    private int ValidateRows(List<object?[]> rows)
    {
        if (rows.Count == 0)
            return 0;
        if (rows[0] is null || rows[0].Length == 0)
            throw new ArgumentException("Source rows must contain at least one value.", nameof(rows));

        int columnCount = rows[0].Length;
        if (_columnNames.Count > 0 && _columnNames.Count != columnCount)
            throw new InvalidOperationException(
                $"ColumnNames contains {_columnNames.Count} columns, but source rows contain {columnCount} values.");

        for (int index = 0; index < rows.Count; index++)
        {
            if (rows[index] is null || rows[index].Length != columnCount)
                throw new ArgumentException(
                    $"Source row {index} has a different number of values than the first row.",
                    nameof(rows));
        }
        return columnCount;
    }

    // With MaxErrors set, the external definitions must carry the target types:
    // only then do conversion/width failures become loader bad records counted
    // by MAXERRORS and reported in .nzlog, instead of failing the INSERT
    // statement at its CAST. Target types come from the system catalog.
    private sealed record TargetColumnTypes(string[] Types, Encoding[] Encodings);

    private (string? Schema, string Table) SplitDestination()
    {
        var parts = new List<string>();
        int index = 0;
        while (index < DestinationTableName.Length)
        {
            while (index < DestinationTableName.Length && char.IsWhiteSpace(DestinationTableName[index]))
                index++;
            if (index >= DestinationTableName.Length)
                throw new ArgumentException("Invalid SQL identifier path.", nameof(DestinationTableName));

            if (DestinationTableName[index] == '"')
            {
                index++;
                var part = new StringBuilder();
                bool closed = false;
                while (index < DestinationTableName.Length)
                {
                    char c = DestinationTableName[index++];
                    if (c != '"')
                    {
                        part.Append(c);
                        continue;
                    }
                    if (index < DestinationTableName.Length && DestinationTableName[index] == '"')
                    {
                        part.Append('"');
                        index++;
                        continue;
                    }
                    closed = true;
                    break;
                }
                if (!closed)
                    throw new ArgumentException("Unterminated quoted SQL identifier.", nameof(DestinationTableName));
                while (index < DestinationTableName.Length && char.IsWhiteSpace(DestinationTableName[index]))
                    index++;
                parts.Add(part.ToString());
            }
            else
            {
                int start = index;
                while (index < DestinationTableName.Length && DestinationTableName[index] != '.')
                    index++;
                string unquoted = DestinationTableName[start..index].Trim();
                if (unquoted.Length == 0 || unquoted.Contains('"'))
                    throw new ArgumentException("Invalid SQL identifier.", nameof(DestinationTableName));
                parts.Add(unquoted.ToUpperInvariant());
            }

            if (index == DestinationTableName.Length)
                break;
            if (DestinationTableName[index] != '.')
                throw new ArgumentException("Invalid SQL identifier path.", nameof(DestinationTableName));
            index++;
            if (index == DestinationTableName.Length)
                throw new ArgumentException("Invalid SQL identifier path.", nameof(DestinationTableName));
        }
        return parts.Count switch
        {
            1 => (null, parts[0]),
            2 => (parts[0], parts[1]),
            _ => throw new InvalidOperationException(
                "MaxErrors type resolution supports a [schema.]table destination in the current database."),
        };
    }

    private static string NormalizeRequestedColumn(string name)
    {
        string trimmed = name.Trim();
        return trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"')
            ? trimmed[1..^1].Replace("\"\"", "\"")
            : trimmed.ToUpperInvariant();
    }

    private TargetColumnTypes MapTargetTypes(List<(string Name, string Type)> catalog, int columnCount)
    {
        if (catalog.Count == 0)
            throw new InvalidOperationException(
                $"MaxErrors requires the target column types, but table {DestinationTableName} was not found in the catalog.");
        string[] types;
        if (_columnNames.Count > 0)
        {
            types = new string[_columnNames.Count];
            for (int i = 0; i < _columnNames.Count; i++)
            {
                string wanted = NormalizeRequestedColumn(_columnNames[i]);
                var found = catalog.FirstOrDefault(c =>
                    string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (found == default)
                    throw new InvalidOperationException(
                        $"MaxErrors requires the target column types, but column {_columnNames[i]} was not found on {DestinationTableName}.");
                types[i] = found.Type;
            }
        }
        else
        {
            if (catalog.Count < columnCount)
                throw new InvalidOperationException(
                    $"MaxErrors requires the target column types, but {DestinationTableName} has only {catalog.Count} catalog columns for {columnCount} source columns.");
            types = catalog.Take(columnCount).Select(c => c.Type).ToArray();
        }
        return new TargetColumnTypes(types, types.Select(EncodingForTargetType).ToArray());
    }

    private Encoding EncodingForTargetType(string formatType)
    {
        string t = formatType.Trim().ToLowerInvariant();
        if (t.StartsWith("national", StringComparison.Ordinal)
            || t.StartsWith("nchar", StringComparison.Ordinal)
            || t.StartsWith("nvarchar", StringComparison.Ordinal)
            || t.StartsWith("json", StringComparison.Ordinal))
            return NzOptionParser.ToEncoding(CharEncoding.Utf8);
        if (t.Contains("char", StringComparison.Ordinal))
            return NzOptionParser.ToEncoding(_connection.CharVarcharEncoding);
        return NzOptionParser.ToEncoding(CharEncoding.Utf8);
    }

    private List<(string Name, string Type)> QueryTargetColumns(string schema, string table)
    {
        var sql = $"SELECT attname, format_type FROM _v_relation_column WHERE name = {NzParameter.ValueToSqlLiteral(table)} AND schema = {NzParameter.ValueToSqlLiteral(schema)} ORDER BY attnum";
        using var command = _connection.CreateCommand(sql);
        using var reader = command.ExecuteReader();
        var columns = new List<(string, string)>();
        while (reader.Read())
            columns.Add((reader.GetString(0), reader.GetString(1)));
        return columns;
    }

    private async Task<List<(string Name, string Type)>> QueryTargetColumnsAsync(
        string schema, string table, CancellationToken cancellationToken)
    {
        var sql = $"SELECT attname, format_type FROM _v_relation_column WHERE name = {NzParameter.ValueToSqlLiteral(table)} AND schema = {NzParameter.ValueToSqlLiteral(schema)} ORDER BY attnum";
        await using var command = _connection.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var columns = new List<(string, string)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            columns.Add((reader.GetString(0), reader.GetString(1)));
        return columns;
    }

    private string QueryCurrentSchema()
    {
        using var command = _connection.CreateCommand("SELECT CURRENT_SCHEMA");
        return command.ExecuteScalar()?.ToString()
            ?? throw new InvalidOperationException("MaxErrors type resolution could not determine the current schema.");
    }

    private async Task<string> QueryCurrentSchemaAsync(CancellationToken cancellationToken)
    {
        await using var command = _connection.CreateCommand("SELECT CURRENT_SCHEMA");
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value?.ToString()
            ?? throw new InvalidOperationException("MaxErrors type resolution could not determine the current schema.");
    }

    private TargetColumnTypes ResolveTargetColumns(int columnCount)
    {
        var (schema, table) = SplitDestination();
        schema ??= QueryCurrentSchema();
        return MapTargetTypes(QueryTargetColumns(schema, table), columnCount);
    }

    private async Task<TargetColumnTypes> ResolveTargetColumnsAsync(
        int columnCount, CancellationToken cancellationToken)
    {
        var (schema, table) = SplitDestination();
        schema ??= await QueryCurrentSchemaAsync(cancellationToken).ConfigureAwait(false);
        var catalog = await QueryTargetColumnsAsync(schema, table, cancellationToken).ConfigureAwait(false);
        return MapTargetTypes(catalog, columnCount);
    }

    private string BuildInsertTarget(int columnCount)
    {
        string tableName = FormatIdentifierPath(DestinationTableName, allowQualified: true);
        if (_columnNames.Count == 0)
            return $"INSERT INTO {tableName}";

        var columns = new string[columnCount];
        for (int i = 0; i < columnCount; i++)
            columns[i] = FormatIdentifierPath(_columnNames[i], allowQualified: false);
        return $"INSERT INTO {tableName} ({string.Join(", ", columns)})";
    }

    private string BuildBulkInsertSql(string insertTarget, BulkInsertData data)
    {
        var select = new StringBuilder(data.ColumnCount * 8);
        for (int i = 0; i < data.ColumnCount; i++)
        {
            if (i > 0)
                select.Append(", ");
            select.Append('c').Append(i);
        }

        string marker = "NZ_BULK_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        return $"{insertTarget} SELECT {select} FROM EXTERNAL '{marker}' ({data.ColumnDefinitions}) USING ({BulkInsertData.BuildUsingClause(MaxErrors, MaxErrors.HasValue)})";
    }

    private static string BuildRowInsertSql(string insertTarget, object?[] row)
    {
        var values = new string[row.Length];
        for (int i = 0; i < row.Length; i++)
            values[i] = NzParameter.ValueToSqlLiteral(row[i]);
        return $"{insertTarget} VALUES ({string.Join(", ", values)})";
    }

    private static string FormatIdentifierPath(string value, bool allowQualified)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("An SQL identifier cannot be empty.", nameof(value));

        var parts = new List<(string Value, bool WasQuoted)>();
        int index = 0;
        while (index < value.Length)
        {
            while (index < value.Length && char.IsWhiteSpace(value[index]))
                index++;
            if (index >= value.Length)
                throw new ArgumentException("Invalid SQL identifier path.", nameof(value));

            bool quoted = value[index] == '"';
            var part = new StringBuilder();
            if (quoted)
            {
                index++;
                bool closed = false;
                while (index < value.Length)
                {
                    char c = value[index++];
                    if (c != '"')
                    {
                        part.Append(c);
                        continue;
                    }
                    if (index < value.Length && value[index] == '"')
                    {
                        part.Append('"');
                        index++;
                        continue;
                    }
                    closed = true;
                    break;
                }
                if (!closed)
                    throw new ArgumentException("Unterminated quoted SQL identifier.", nameof(value));
                while (index < value.Length && char.IsWhiteSpace(value[index]))
                    index++;
                if (part.Length == 0)
                    throw new ArgumentException("An SQL identifier cannot be empty.", nameof(value));
            }
            else
            {
                int start = index;
                while (index < value.Length && value[index] != '.')
                    index++;
                string unquoted = value[start..index].Trim();
                if (unquoted.Length == 0 || unquoted.Contains('"'))
                    throw new ArgumentException("Invalid SQL identifier.", nameof(value));
                part.Append(unquoted);
            }

            parts.Add((part.ToString(), quoted));
            if (index == value.Length)
                break;
            if (value[index] != '.')
                throw new ArgumentException("Invalid SQL identifier path.", nameof(value));
            if (!allowQualified)
                throw new ArgumentException("ColumnNames entries must be single identifiers.", nameof(value));
            index++;
            if (index == value.Length)
                throw new ArgumentException("Invalid SQL identifier path.", nameof(value));
        }

        return string.Join('.', parts.Select(part =>
        {
            if (!part.WasQuoted && IsSimpleIdentifier(part.Value))
                return part.Value;
            return "\"" + part.Value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }));
    }

    private static bool IsSimpleIdentifier(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_'))
            return false;
        for (int i = 1; i < value.Length; i++)
        {
            if (!(char.IsLetterOrDigit(value[i]) || value[i] is '_' or '$'))
                return false;
        }
        return true;
    }

    private static IEnumerable<object?[]> ReadDataTable(DataTable table)
    {
        foreach (DataRow source in table.Rows)
        {
            if (source.RowState == DataRowState.Deleted)
                continue;
            var row = new object?[table.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                object value = source[i];
                row[i] = value is DBNull ? null : value;
            }
            yield return row;
        }
    }

    private static object?[] ReadCurrentRow(IDataRecord reader)
    {
        var row = new object?[reader.FieldCount];
        for (int i = 0; i < row.Length; i++)
        {
            object value = reader.GetValue(i);
            row[i] = value is DBNull ? null : value;
        }
        return row;
    }
}
