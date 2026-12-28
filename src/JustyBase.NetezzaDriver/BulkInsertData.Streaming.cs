using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace JustyBase.NetezzaDriver;

internal sealed partial class BulkInsertData
{
    private StreamingSource? _streaming;
    internal bool IsStreaming => _streaming is not null;

    internal static BulkInsertData CreateStreaming(int[] widths, IAsyncEnumerator<object?[]> source,
        CancellationTokenSource lifetime, IProgress<int>? progress)
    {
        var definitions = new StringBuilder();
        long total = 0;
        for (int i = 0; i < widths.Length; i++)
        {
            total += widths[i];
            if (widths[i] is < 1 or > MaxNVarCharCharacters || total > MaxVarcharBytes)
                throw new ArgumentOutOfRangeException(nameof(widths), "Invalid streaming column or total row width.");
            if (i > 0)
                definitions.Append(", ");
            definitions.Append(CultureInfo.InvariantCulture, $"c{i} nvarchar({widths[i]})");
        }
        return new BulkInsertData([], widths.Length, definitions.ToString())
        {
            _streaming = new StreamingSource(widths, source, lifetime, progress)
        };
    }

    private sealed class StreamingSource(int[] widths, IAsyncEnumerator<object?[]> source,
        CancellationTokenSource lifetime, IProgress<int>? progress)
    {
        private bool _started;
        internal int Sent { get; private set; }

        internal async Task WriteAsync(Stream stream, int chunkSize, CancellationToken token)
        {
            if (_started)
                throw new InvalidOperationException("Cannot replay a streamed source.");
            _started = true;
            using var registration = token.Register(static state => ((CancellationTokenSource)state!).Cancel(), lifetime);
            var buffer = new byte[chunkSize];
            var encoded = new byte[MaxVarcharBytes];
            var line = new StringBuilder(MaxVarcharBytes);
            int used = 0, rows = 0;

            // The caller already advanced to the first row to handle an empty source.
            do
            {
                token.ThrowIfCancellationRequested();
                int length = EncodeRow(source.Current, checked(++rows), line, encoded);
                int offset = 0;
                while (offset < length)
                {
                    int count = Math.Min(length - offset, buffer.Length - used);
                    encoded.AsSpan(offset, count).CopyTo(buffer.AsSpan(used));
                    used += count;
                    offset += count;
                    if (used == buffer.Length)
                    {
                        await WriteChunkAsync(stream, buffer, token).ConfigureAwait(false);
                        Report(offset == length ? rows : rows - 1);
                        used = 0;
                    }
                }
            } while (await source.MoveNextAsync().ConfigureAwait(false));

            if (used > 0)
                await WriteChunkAsync(stream, buffer.AsMemory(0, used), token).ConfigureAwait(false);
            Report(rows);
            token.ThrowIfCancellationRequested();
            byte[] done = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(done, Core.EXTAB_SOCK_DONE);
            await stream.WriteAsync(done, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        private void Report(int sent)
        {
            if (sent == Sent)
                return;
            Sent = sent;
            progress?.Report(sent);
        }

        private int EncodeRow(object?[] row, int number, StringBuilder line, byte[] encoded)
        {
            if (row is null || row.Length != widths.Length)
                throw new ArgumentException($"Wrong column count in source row {number}.", nameof(row));
            line.Clear();
            Span<char> digits = stackalloc char[20];
            for (int i = 0; i < widths.Length; i++)
            {
                // Format integral identifiers directly into the reusable line.
                if (row[i] is int or long)
                {
                    long id = row[i] is int value ? value : (long)row[i]!;
                    if (!id.TryFormat(digits, out int length, provider: CultureInfo.InvariantCulture) || length > widths[i])
                        throw InvalidValue(number, i);
                    line.Append(digits[..length]);
                }
                else
                {
                    if (!TryFormatValue(row[i], out string? text) ||
                        (text is not null && (text.Length > widths[i] || !CanEscape(text))))
                        throw InvalidValue(number, i);
                    if (text is null)
                        line.Append(NullField);
                    else
                        AppendEscaped(line, text);
                }
                line.Append(i == widths.Length - 1 ? '\n' : '\t');
            }
            // A valid line fits one preallocated chunk, including surrogate pairs.
            if (line.Length > MaxVarcharBytes)
                throw new ArgumentException($"Source row {number} exceeds the transfer limit.", nameof(row));
            int written = 0;
            foreach (var chunk in line.GetChunks())
            {
                if (!StrictUtf8.TryGetBytes(chunk.Span, encoded.AsSpan(written), out int bytes))
                    throw new ArgumentException($"Source row {number} exceeds the UTF-8 transfer limit.", nameof(row));
                written += bytes;
            }
            return written;
        }

        private static ArgumentException InvalidValue(int rowNumber, int index)
            => new($"Invalid value or width at row {rowNumber}, column {index + 1}.");
    }
}
