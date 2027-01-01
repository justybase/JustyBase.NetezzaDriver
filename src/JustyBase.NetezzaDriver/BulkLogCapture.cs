using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Bounded in-memory capture of the server log payloads (<c>.nzlog</c>/<c>.nzbad</c>/<c>.nzstats</c>)
/// received during one bulk-copy statement. Chunks are decoded incrementally, split into
/// lines across chunk boundaries and, for the load log, parsed into bad-record warnings.
/// Capture stops retaining anything once the configured byte or warning caps are reached,
/// but the caller keeps draining the protocol payload, so memory stays bounded no matter
/// how large the server log is. Raw rejected-record lines are never retained.
/// </summary>
internal sealed class BulkLogCapture
{
    private const int MaxLineChars = 16_384;

    // One bad-record line of the .nzlog "Found bad records" section, for example:
    //   1: 2(1) [1, ] expected field delimiter or end of record, "2"[X]
    //   2: 5(87) [3, NUMERIC(18,4)] month greater than 12, "2024-13-45"[]
    private static readonly Regex BadRecordRegex = new(
        @"^\s*\d+:\s+(\d+)\(\d+\)\s+\[(\d+),\s*([^\]]*)\]\s*(.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private readonly int _maxWarnings;
    private readonly long _maxBytes;
    private readonly IReadOnlyList<string>? _columnNames;
    private readonly List<NzBulkCopyWarning> _warnings = [];
    private readonly List<FileState> _files = [];
    private long _totalBytes;

    internal BulkLogCapture(int maxWarnings, long maxBytes, IReadOnlyList<string>? columnNames)
    {
        _maxWarnings = maxWarnings;
        _maxBytes = maxBytes;
        _columnNames = columnNames;
    }

    internal sealed class FileState
    {
        internal required string FileName { get; init; }
        internal required NzBulkCopyLogKind Kind { get; init; }
        internal long BytesReceived { get; set; }
        internal long LineCount { get; set; }
        internal long BadRecords { get; set; }
        internal bool Truncated { get; set; }
        internal bool ParsingStopped { get; set; }
        internal Decoder Decoder { get; } = NzConnectionHelpers.ClientEncoding.GetDecoder();
        internal StringBuilder Line { get; } = new();
        internal bool DiscardRestOfLine { get; set; }
    }

    internal IReadOnlyList<NzBulkCopyWarning> Warnings => _warnings;
    internal long WarningCount { get; private set; }

    internal FileState BeginFile(string fileName, int logType)
    {
        var state = new FileState
        {
            FileName = fileName,
            Kind = (NzBulkCopyLogKind)logType,
        };
        _files.Add(state);
        return state;
    }

    internal void Append(FileState state, ReadOnlySpan<byte> data)
    {
        state.BytesReceived += data.Length;
        _totalBytes += data.Length;
        if (state.ParsingStopped)
            return;
        if (_totalBytes > _maxBytes)
        {
            state.Truncated = true;
            state.ParsingStopped = true;
            return;
        }

        int maxChars = NzConnectionHelpers.ClientEncoding.GetMaxCharCount(data.Length) + 4;
        char[] chars = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = state.Decoder.GetChars(data, chars, flush: false);
            AppendChars(state, chars.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    internal void CompleteFile(FileState state)
    {
        if (state.ParsingStopped)
            return;

        int maxChars = NzConnectionHelpers.ClientEncoding.GetMaxCharCount(0) + 4;
        char[] chars = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = state.Decoder.GetChars([], chars, flush: true);
            if (written > 0)
                AppendChars(state, chars.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }

        if (state.Line.Length > 0 || state.DiscardRestOfLine)
            EndLine(state);
    }

    private void AppendChars(FileState state, ReadOnlySpan<char> chars)
    {
        foreach (char c in chars)
        {
            if (c == '\n')
            {
                EndLine(state);
                continue;
            }
            if (state.DiscardRestOfLine)
                continue;
            if (state.Line.Length >= MaxLineChars)
            {
                state.DiscardRestOfLine = true;
                state.Truncated = true;
                continue;
            }
            state.Line.Append(c);
        }
    }

    private void EndLine(FileState state)
    {
        state.LineCount++;
        bool discarded = state.DiscardRestOfLine;
        string line = state.Line.ToString().TrimEnd('\r');
        state.Line.Clear();
        state.DiscardRestOfLine = false;
        if (discarded || line.Length == 0 || state.Kind != NzBulkCopyLogKind.Log)
            return;

        if (TryParseBadRecord(line, out long row, out int columnOrdinal, out string? columnType, out string reason))
        {
            state.BadRecords++;
            WarningCount++;
            if (_warnings.Count < _maxWarnings)
            {
                string? columnName = _columnNames is not null
                    && columnOrdinal >= 1 && columnOrdinal <= _columnNames.Count
                    ? _columnNames[columnOrdinal - 1]
                    : null;
                _warnings.Add(new NzBulkCopyWarning(
                    state.Kind, row, columnOrdinal, columnName, columnType, reason));
            }
            else
            {
                state.Truncated = true;
            }
        }
    }

    private static bool TryParseBadRecord(
        string line, out long rowNumber, out int columnOrdinal, out string? columnType, out string reason)
    {
        rowNumber = 0;
        columnOrdinal = 0;
        columnType = null;
        reason = string.Empty;
        Match match;
        try
        {
            match = BadRecordRegex.Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        if (!match.Success)
            return false;
        if (!long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out rowNumber)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out columnOrdinal))
            return false;
        string declared = match.Groups[3].Value.Trim();
        columnType = declared.Length == 0 ? null : declared;
        reason = match.Groups[4].Value.Trim();
        return true;
    }

    internal BulkLogCaptureSnapshot Snapshot() => new(
        [.. _warnings],
        WarningCount,
        _files.Select(static f => new NzBulkCopyLog(f.Kind, f.FileName, f.BytesReceived, f.LineCount, f.Truncated)).ToArray());

    internal sealed record BulkLogCaptureSnapshot(
        IReadOnlyList<NzBulkCopyWarning> Warnings,
        long WarningCount,
        IReadOnlyList<NzBulkCopyLog> Logs);
}
