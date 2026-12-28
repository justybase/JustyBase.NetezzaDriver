using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Jobs;
using System.Runtime.CompilerServices;

namespace JustyBase.NetezzaDriver.Benchmarks;

/// <summary>
/// Client-side cost of a streaming bulk insert with no server involved:
/// formatting and escaping each source row, UTF-8 encoding it and packing the
/// result into DATA frames written to <see cref="Stream.Null"/>. Allocations
/// include the asynchronous row source (one <c>object?[]</c> and one string
/// per row), matching the README example and the live verification profile.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class StreamingBulkBench
{
    public enum RowShape
    {
        IntText,
        Escaped,
        Nulls,
    }

    public readonly record struct StreamScenario(
        string Name, int Rows, int[] Widths, int BlockSize, RowShape Shape)
    {
        public override string ToString() => Name;
    }

    public IEnumerable<StreamScenario> Scenarios
    {
        get
        {
            // Names end in _<rows>x<columns>[_<block>]; eng/replay-trends.py
            // parses the rows and columns for rows/s and bytes/row. Keep each
            // name under 20 characters: BenchmarkDotNet truncates longer
            // parameter values in its Parameters field.
            yield return new StreamScenario(
                "IntTxt_100000x2_1M", 100_000, [10, 32], 1024 * 1024, RowShape.IntText);
            yield return new StreamScenario(
                "IntTxt_100000x2_64K", 100_000, [10, 32], 64 * 1024, RowShape.IntText);
            yield return new StreamScenario(
                "Escaped_100000x2_1M", 100_000, [10, 64], 1024 * 1024, RowShape.Escaped);
            yield return new StreamScenario(
                "Nulls_100000x3_1M", 100_000, [10, 8, 8], 1024 * 1024, RowShape.Nulls);
        }
    }

    [ParamsSource(nameof(Scenarios))]
    public StreamScenario Scenario { get; set; }

    private CancellationTokenSource _lifetime = null!;

    [GlobalSetup]
    public void Setup() => _lifetime = new CancellationTokenSource();

    [GlobalCleanup]
    public void Cleanup() => _lifetime.Dispose();

    [Benchmark]
    public async Task<int> Stream_WriteAsync()
    {
        await using var source = Rows(Scenario, _lifetime.Token).GetAsyncEnumerator(_lifetime.Token);
        if (!await source.MoveNextAsync().ConfigureAwait(false))
            throw new InvalidOperationException("The benchmark source is empty.");
        var data = BulkInsertData.CreateStreaming(Scenario.Widths, source, _lifetime, null);
        await data.WriteRowsAsync(Stream.Null, Scenario.BlockSize, _lifetime.Token).ConfigureAwait(false);
        return data.RowCount;
    }

    private static async IAsyncEnumerable<object?[]> Rows(
        StreamScenario scenario,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (int id = 0; id < scenario.Rows; id++)
        {
            if ((id & 16383) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            yield return CreateRow(scenario.Shape, id);
        }
    }

    private static object?[] CreateRow(RowShape shape, int id) => shape switch
    {
        RowShape.IntText => [id, $"row-{id}"],
        RowShape.Escaped => [id, $"zażółć\\\t😀-{id}"],
        RowShape.Nulls => [id, id % 3 == 0 ? null : "item", id % 5 == 0],
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };
}
