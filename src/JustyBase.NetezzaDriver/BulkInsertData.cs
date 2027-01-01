using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Encoded rows for one Netezza external-table import.
/// </summary>
internal sealed partial class BulkInsertData
{
    internal const int MaxNVarCharCharacters = 16_000;
    internal const int MaxVarcharBytes = 64_000;

    internal const string UsingClause =
        "REMOTESOURCE 'jdbc' DELIMITER '\t' ESCAPECHAR '\\' NULLVALUE '\\N' ENCODING 'UTF8'";

    // NPS fails the statement when the bad-row count REACHES MAXERRORS and
    // MAXERRORS 0 means no limit, so an allowed count of n is sent as n+1.
    // A null allowance sends no MAXERRORS option (the server default applies).
    // With target-typed external columns, ENCODING 'UTF8' is rejected for
    // CHAR/VARCHAR definitions, so the clause switches to 'internal' and the
    // writer encodes each column in its own encoding instead.
    internal static string BuildUsingClause(int? maxErrors, bool useInternalEncoding = false)
    {
        string clause = useInternalEncoding
            ? UsingClause.Replace("ENCODING 'UTF8'", "ENCODING 'internal'", StringComparison.Ordinal)
            : UsingClause;
        return maxErrors.HasValue
            ? clause + " MAXERRORS " + ((long)maxErrors.Value + 1).ToString(CultureInfo.InvariantCulture)
            : clause;
    }

    private static readonly byte[] NullFieldBytes = Encoding.ASCII.GetBytes(NullField);

    // The single-byte encodings replace unrepresentable characters with '?'
    // instead of throwing, so representability is proven by a round trip.
    internal static bool CanEncodeRoundTrip(string text, Encoding encoding)
    {
        try
        {
            return encoding.GetString(encoding.GetBytes(text)) == text;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Server log capture for this transfer, when bulk diagnostics are collected.</summary>
    internal BulkLogCapture? LogCapture { get; set; }

    /// <summary>Cumulative rows-copied callback; returns true when the operation must abort.</summary>
    internal Func<long, bool>? RowsCopiedNotify { get; set; }

    private const string NullField = "\\N";
    private const int MaxTransferChunkBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly List<byte[]> _rows;

    private BulkInsertData(List<byte[]> rows, int columnCount, string columnDefinitions)
    {
        _rows = rows;
        ColumnCount = columnCount;
        ColumnDefinitions = columnDefinitions;
    }

    internal int RowCount => _streaming?.Sent ?? _rows.Count;
    private int _bufferedSent;
    internal int SentRows => _streaming?.Sent ?? _bufferedSent;
    internal int ColumnCount { get; }
    internal string ColumnDefinitions { get; }

    /// <summary>
    /// Creates an external-table text transfer, or returns null if a value
    /// cannot be represented without changing its meaning.
    /// </summary>
    internal static BulkInsertData? Create(
        int columnCount,
        IReadOnlyList<object?[]> rows,
        IReadOnlyList<string>? targetTypes = null,
        IReadOnlyList<Encoding>? columnEncodings = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (columnCount < 1 || rows.Count == 0)
            return null;
        if ((targetTypes is null) != (columnEncodings is null)
            || (targetTypes is not null && targetTypes.Count != columnCount)
            || (columnEncodings is not null && columnEncodings.Count != columnCount))
            throw new ArgumentException("Target types and column encodings must both be null or match the column count.");

        var maxCharacters = new int[columnCount];
        var maxBytes = new int[columnCount];
        var renderedRows = new List<string?[]>(rows.Count);

        foreach (var row in rows)
        {
            if (row.Length != columnCount)
                throw new ArgumentException("All source rows must have the same number of columns.", nameof(rows));

            var rendered = new string?[columnCount];
            long rowBytes = Math.Max(0, columnCount - 1) + 1; // delimiters and newline
            for (int column = 0; column < columnCount; column++)
            {
                if (!TryFormatValue(row[column], out var text, targetTypes?[column]))
                    return null;

                if (text is null)
                {
                    rowBytes += NullField.Length;
                    if (rowBytes > MaxVarcharBytes)
                        return null;
                    rendered[column] = null;
                    continue;
                }

                if (!CanEscape(text))
                    return null;

                if (columnEncodings is not null)
                {
                    var escapedBuilder = new StringBuilder(text.Length + 4);
                    AppendEscaped(escapedBuilder, text);
                    string escaped = escapedBuilder.ToString();
                    Encoding encoding = columnEncodings[column];
                    if (!CanEncodeRoundTrip(escaped, encoding))
                        return null;
                    rowBytes += encoding.GetByteCount(escaped);
                    if (rowBytes > MaxVarcharBytes)
                        return null;
                    rendered[column] = escaped;
                    continue;
                }

                int bytes;
                try
                {
                    bytes = StrictUtf8.GetByteCount(text);
                }
                catch (EncoderFallbackException)
                {
                    return null;
                }
                maxCharacters[column] = Math.Max(maxCharacters[column], text.Length);
                maxBytes[column] = Math.Max(maxBytes[column], bytes);
                rowBytes += EscapedUtf8ByteCount(text);
                if (rowBytes > MaxVarcharBytes)
                    return null;

                rendered[column] = text;
            }

            renderedRows.Add(rendered);
        }

        string definitions;
        if (targetTypes is not null)
        {
            var definitionBuilder = new StringBuilder(columnCount * 24);
            for (int column = 0; column < columnCount; column++)
            {
                if (column > 0)
                    definitionBuilder.Append(", ");
                definitionBuilder.Append('c').Append(column).Append(' ').Append(targetTypes[column]);
            }
            definitions = definitionBuilder.ToString();
        }
        else
        {
            var definitionBuilder = new StringBuilder(columnCount * 24);
            long maximumRowBytes = 0;
            for (int column = 0; column < columnCount; column++)
            {
                int characters = Math.Max(1, maxCharacters[column]);
                int bytes = Math.Max(1, maxBytes[column]);
                string type;
                if (characters <= MaxNVarCharCharacters)
                {
                    type = $"nvarchar({characters})";
                    maximumRowBytes += bytes;
                }
                else if (bytes <= MaxVarcharBytes)
                {
                    type = $"varchar({bytes})";
                    maximumRowBytes += bytes;
                }
                else
                {
                    return null;
                }

                if (maximumRowBytes > MaxVarcharBytes)
                    return null;
                if (column > 0)
                    definitionBuilder.Append(", ");
                definitionBuilder.Append('c').Append(column).Append(' ').Append(type);
            }
            definitions = definitionBuilder.ToString();
        }

        var encodedRows = new List<byte[]>(renderedRows.Count);
        byte[]? rowBuffer = columnEncodings is not null ? new byte[MaxVarcharBytes] : null;
        foreach (var row in renderedRows)
        {
            if (columnEncodings is not null)
            {
                // Field texts are already escaped; encode each column in its own
                // encoding into one reusable row buffer, then retain the exact row.
                int used = 0;
                for (int column = 0; column < row.Length; column++)
                {
                    if (column > 0)
                        rowBuffer![used++] = (byte)'\t';
                    if (row[column] is null)
                    {
                        if (used + NullFieldBytes.Length > rowBuffer!.Length)
                            return null;
                        NullFieldBytes.CopyTo(rowBuffer.AsSpan(used));
                        used += NullFieldBytes.Length;
                    }
                    else
                    {
                        byte[] fieldBytes = columnEncodings[column].GetBytes(row[column]!);
                        if (used + fieldBytes.Length > rowBuffer!.Length)
                            return null;
                        fieldBytes.CopyTo(rowBuffer.AsSpan(used));
                        used += fieldBytes.Length;
                    }
                }
                if (used >= rowBuffer!.Length)
                    return null;
                rowBuffer[used++] = (byte)'\n';
                encodedRows.Add(rowBuffer.AsSpan(0, used).ToArray());
                continue;
            }

            var line = new StringBuilder();
            for (int column = 0; column < row.Length; column++)
            {
                if (column > 0)
                    line.Append('\t');

                if (row[column] is null)
                    line.Append(NullField);
                else
                    AppendEscaped(line, row[column]!);
            }
            line.Append('\n');
            encodedRows.Add(StrictUtf8.GetBytes(line.ToString()));
        }

        return new BulkInsertData(encodedRows, columnCount, definitions);
    }

    /// <summary>
    /// Streams the encoded rows using the external-table DATA/DONE protocol.
    /// Chunks are capped at 1 MiB even if the server advertises a larger block.
    /// </summary>
    internal void WriteRows(Stream stream, int blockSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        int chunkSize = EffectiveChunkSize(blockSize);
        byte[] buffer = new byte[chunkSize];
        int used = 0;
        long rowsCompleted = 0;

        foreach (var row in _rows)
        {
            int offset = 0;
            while (offset < row.Length)
            {
                int count = Math.Min(chunkSize - used, row.Length - offset);
                row.AsSpan(offset, count).CopyTo(buffer.AsSpan(used));
                used += count;
                offset += count;

                if (used == chunkSize)
                {
                    WriteChunk(stream, buffer.AsSpan(0, used));
                    used = 0;
                }
            }
            _bufferedSent = (int)++rowsCompleted;
            if (RowsCopiedNotify?.Invoke(rowsCompleted) == true)
                throw new BulkCopyAbortedException();
        }

        if (used > 0)
            WriteChunk(stream, buffer.AsSpan(0, used));

        Span<byte> done = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(done, Core.EXTAB_SOCK_DONE);
        stream.Write(done);
        stream.Flush();
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="WriteRows"/>.
    /// </summary>
    internal async Task WriteRowsAsync(
        Stream stream,
        int blockSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (_streaming is not null)
        {
            await _streaming.WriteAsync(stream, EffectiveChunkSize(blockSize), cancellationToken).ConfigureAwait(false);
            return;
        }
        int chunkSize = EffectiveChunkSize(blockSize);
        byte[] buffer = new byte[chunkSize];
        int used = 0;
        long rowsCompleted = 0;

        foreach (var row in _rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = 0;
            while (offset < row.Length)
            {
                int count = Math.Min(chunkSize - used, row.Length - offset);
                row.AsSpan(offset, count).CopyTo(buffer.AsSpan(used));
                used += count;
                offset += count;

                if (used == chunkSize)
                {
                    await WriteChunkAsync(stream, buffer.AsMemory(0, used), cancellationToken)
                        .ConfigureAwait(false);
                    used = 0;
                }
            }
            _bufferedSent = (int)++rowsCompleted;
            if (RowsCopiedNotify?.Invoke(rowsCompleted) == true)
                throw new BulkCopyAbortedException();
        }

        if (used > 0)
            await WriteChunkAsync(stream, buffer.AsMemory(0, used), cancellationToken).ConfigureAwait(false);

        byte[] done = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(done, Core.EXTAB_SOCK_DONE);
        await stream.WriteAsync(done, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int EffectiveChunkSize(int blockSize)
        => Math.Clamp(blockSize, 1, MaxTransferChunkBytes);

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> bytes)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, Core.EXTAB_SOCK_DATA);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], bytes.Length);
        stream.Write(header);
        stream.Write(bytes);
        stream.Flush();
    }

    private static async Task WriteChunkAsync(
        Stream stream,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, Core.EXTAB_SOCK_DATA);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), bytes.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryFormatValue(object? value, out string? text, string? targetType = null)
    {
        if (value is null or DBNull)
        {
            text = null;
            return true;
        }

        string normalizedType = NormalizeTargetType(targetType);
        switch (value)
        {
            case string s:
                text = s;
                return true;
            case char c:
                text = c.ToString();
                return true;
            case bool b:
                // Target-typed external BOOLEAN columns use the default BOOLSTYLE 1_0.
                text = IsBooleanTarget(normalizedType)
                    ? (b ? "1" : "0")
                    : (b ? "TRUE" : "FALSE");
                return true;
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal:
                text = Convert.ToString(value, CultureInfo.InvariantCulture);
                return true;
            case float f when float.IsFinite(f):
                {
                    string raw = f.ToString("R", CultureInfo.InvariantCulture);
                    text = IsNumericTarget(normalizedType) ? MakePositional(raw) : raw;
                    return true;
                }
            case double d when double.IsFinite(d):
                {
                    string raw = d.ToString("R", CultureInfo.InvariantCulture);
                    text = IsNumericTarget(normalizedType) ? MakePositional(raw) : raw;
                    return true;
                }
            case DateOnly date:
                text = IsTimestampTarget(normalizedType)
                    ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 00:00:00.000000"
                    : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case TimeOnly time:
                text = time.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
                return true;
            case DateTime timestamp:
                if (IsDateTarget(normalizedType))
                    text = timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                else if (IsTimeTarget(normalizedType))
                    text = timestamp.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
                else
                    text = timestamp.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
                return true;
            case TimeSpan timeSpan when timeSpan >= TimeSpan.Zero && timeSpan < TimeSpan.FromDays(1):
                text = timeSpan.ToString(@"hh\:mm\:ss\.ffffff", CultureInfo.InvariantCulture);
                return true;
            case Guid guid:
                text = guid.ToString("D");
                return true;
            default:
                text = null;
                return false;
        }
    }

    private static string NormalizeTargetType(string? targetType) =>
        string.IsNullOrWhiteSpace(targetType) ? string.Empty : targetType.Trim().ToUpperInvariant();

    private static bool IsBooleanTarget(string targetType) =>
        targetType.StartsWith("BOOL", StringComparison.Ordinal);

    private static bool IsDateTarget(string targetType) =>
        string.Equals(targetType, "DATE", StringComparison.Ordinal);

    private static bool IsTimeTarget(string targetType) =>
        string.Equals(targetType, "TIME", StringComparison.Ordinal);

    private static bool IsTimestampTarget(string targetType) =>
        targetType.StartsWith("TIMESTAMP", StringComparison.Ordinal);

    private static bool IsNumericTarget(string targetType) =>
        targetType.StartsWith("NUMERIC", StringComparison.Ordinal)
        || targetType.StartsWith("DECIMAL", StringComparison.Ordinal);

    // External-table NUMERIC/DECIMAL parsers refuse an exponent (1E-07), so
    // target-typed numeric columns receive the positional spelling instead.
    private static string MakePositional(string numericText)
    {
        int exponentIndex = numericText.IndexOfAny(['E', 'e']);
        if (exponentIndex < 0)
            return numericText;

        string mantissa = numericText[..exponentIndex];
        int exponent = int.Parse(numericText[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        bool negative = mantissa.StartsWith('-');
        if (negative)
            mantissa = mantissa[1..];
        int dot = mantissa.IndexOf('.');
        string digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        int point = (dot < 0 ? mantissa.Length : dot) + exponent;
        string body;
        if (point <= 0)
            body = "0." + new string('0', -point) + digits;
        else if (point >= digits.Length)
            body = digits + new string('0', point - digits.Length);
        else
            body = digits[..point] + "." + digits[point..];
        return (negative ? "-" : "") + body;
    }

    private static bool CanEscape(string text)
    {
        foreach (char c in text)
        {
            if (c < 0x20 && c is not ('\t' or '\n' or '\r'))
                return false;
        }
        return true;
    }

    private static int EscapedUtf8ByteCount(string text)
    {
        int bytes = StrictUtf8.GetByteCount(text);
        foreach (char c in text)
        {
            if (c is '\\' or '\t' or '\n' or '\r')
                bytes++;
        }
        return bytes;
    }

    private static void AppendEscaped(StringBuilder output, string text)
    {
        foreach (char c in text)
        {
            if (c is '\\' or '\t' or '\n' or '\r')
                output.Append('\\');
            output.Append(c);
        }
    }
}

/// <summary>Raised when a <c>RowsCopied</c> event handler sets <c>Abort</c> during a bulk transfer.</summary>
internal sealed class BulkCopyAbortedException : OperationCanceledException
{
    internal BulkCopyAbortedException()
        : base("Bulk copy aborted by the RowsCopied event handler.") { }
}

/// <summary>Wraps an exception thrown by a bulk-copy callback (RowsCopied or
/// StreamingProgress) so the connection can fault and close the in-flight
/// transfer before the original exception is rethrown to the caller.</summary>
internal sealed class BulkCopyCallbackException : Exception
{
    internal BulkCopyCallbackException(Exception innerException)
        : base("Bulk copy callback failed.", innerException) { }
}
