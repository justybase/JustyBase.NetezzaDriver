namespace JustyBase.NetezzaDriver;

/// <summary>The kind of a server log file received during an external-table transfer.</summary>
public enum NzBulkCopyLogKind
{
    /// <summary>The load log (<c>.nzlog</c>), including the bad-records list.</summary>
    Log = 1,
    /// <summary>The rejected-records file (<c>.nzbad</c>).</summary>
    Bad = 2,
    /// <summary>The statistics file (<c>.nzstats</c>).</summary>
    Stats = 3,
}

/// <summary>One bad record parsed from the server load log (<c>.nzlog</c>) of a bulk copy.</summary>
/// <param name="Kind">The kind of log file the record came from.</param>
/// <param name="RowNumber">The 1-based input row number from the log line, when parsed.</param>
/// <param name="ColumnOrdinal">The 1-based column ordinal from the log line, when parsed.</param>
/// <param name="ColumnName">The destination column name for <paramref name="ColumnOrdinal"/>, when column names were given.</param>
/// <param name="ColumnType">The declared type text from the log line, when present.</param>
/// <param name="Message">The server diagnostic for the record. It may quote the rejected field value.</param>
public sealed record NzBulkCopyWarning(
    NzBulkCopyLogKind Kind,
    long? RowNumber,
    int? ColumnOrdinal,
    string? ColumnName,
    string? ColumnType,
    string Message);

/// <summary>Metadata of one server log file received during a bulk copy. The raw
/// rejected-record contents are not retained; only counts and sizes are reported.</summary>
/// <param name="Kind">The kind of log file.</param>
/// <param name="FileName">The server-supplied file name without the driver-appended extension.</param>
/// <param name="BytesReceived">The payload size received from the server.</param>
/// <param name="LineCount">The number of complete lines seen before any truncation.</param>
/// <param name="Truncated">Whether capture stopped before the end of the payload (size cap reached).</param>
public sealed record NzBulkCopyLog(
    NzBulkCopyLogKind Kind,
    string FileName,
    long BytesReceived,
    long LineCount,
    bool Truncated);

/// <summary>The result of a bulk-copy operation, including the server load-log diagnostics.</summary>
/// <param name="DestinationTable">The destination table as given to <see cref="NzBulkCopy.DestinationTableName"/>.</param>
/// <param name="RowsSent">The number of rows sent to the server.</param>
/// <param name="RowsInserted">The number of rows inserted (the server-reported affected count, or rows sent when none is reported).</param>
/// <param name="Warnings">Parsed bad-record warnings, capped by <see cref="NzBulkCopy.MaxCapturedWarnings"/>.</param>
/// <param name="WarningCount">The total number of bad records parsed from the load log, including ones not retained.</param>
/// <param name="Logs">Metadata of the server log files received during the operation.</param>
public sealed record NzBulkCopyResult(
    string DestinationTable,
    long RowsSent,
    long RowsInserted,
    IReadOnlyList<NzBulkCopyWarning> Warnings,
    long WarningCount,
    IReadOnlyList<NzBulkCopyLog> Logs)
{
    /// <summary>Rows sent but not inserted (<c>RowsSent - RowsInserted</c>).</summary>
    public long Rejected => RowsSent - RowsInserted;

    /// <summary>Whether any captured warning or log file was truncated by a capture cap.</summary>
    public bool LogsTruncated => WarningCount > Warnings.Count || Logs.Any(static log => log.Truncated);
}

/// <summary>Arguments of the <see cref="NzBulkCopy.RowsCopied"/> event, raised every time the
/// number of rows specified by <see cref="NzBulkCopy.NotifyAfter"/> has been processed.
/// Receipt of the event does not imply that the rows were committed.</summary>
public sealed class NzRowsCopiedEventArgs : EventArgs
{
    /// <summary>Creates the event arguments with the given cumulative rows-copied count.</summary>
    public NzRowsCopiedEventArgs(long rowsCopied) => RowsCopied = rowsCopied;

    /// <summary>The cumulative number of rows processed by the current bulk-copy operation.</summary>
    public long RowsCopied { get; }

    /// <summary>Set to <see langword="true"/> in the handler to abort the bulk-copy operation.
    /// Aborting a streaming or in-flight transfer faults the connection, which must be reopened.</summary>
    public bool Abort { get; set; }
}
