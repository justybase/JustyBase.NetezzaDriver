using JustyBase.NetezzaDriver;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

[Trait("Category", "Unit")]
public sealed class BulkInsertDataTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Streaming_EnforcesUtf8LimitAndHandlesSignedExtremes(bool oversized)
    {
        async IAsyncEnumerable<object?[]> Rows()
        {
            await Task.Yield();
            string value = new(oversized ? '中' : 'x', 16000);
            yield return [long.MinValue, int.MinValue, value, value];
        }

        using var lifetime = new CancellationTokenSource();
        await using var source = Rows().GetAsyncEnumerator(lifetime.Token);
        Assert.True(await source.MoveNextAsync());
        var data = BulkInsertData.CreateStreaming([20, 11, 16000, 16000], source, lifetime, null);
        using var stream = new MemoryStream();
        if (oversized)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => data.WriteRowsAsync(stream, 4096));
            Assert.Equal(0, stream.Length);
        }
        else
        {
            await data.WriteRowsAsync(stream, 4096);
            Assert.StartsWith("-9223372036854775808\t-2147483648\t", ReadDataPayload(stream.ToArray()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Streaming_RequiresWidthsAndHonorsDisabledTransfersBeforeEnumeration()
    {
        static async IAsyncEnumerable<object?[]> Empty()
        {
            await Task.Yield();
            yield break;
        }

        await using var server = TestSupport.NzReplayServer.Start(TestSupport.NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        foreach (bool enabled in new[] { false, true })
        {
            using var connection = new NzConnection($"Host=127.0.0.1;Port={server.Port};Database=JUST_DATA;User=replay;Password=replay;ExternalTableTransfers={enabled}");
            await connection.OpenAsync();
            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            int queries = server.Queries.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.WriteToServerAsync(Empty()));
            bulk.StreamingColumnWidths.Add(10);
            if (enabled)
            {
                Assert.Equal(0, await bulk.WriteToServerAsync(Empty()));
                bulk.StreamingColumnWidths.Add(0);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bulk.WriteToServerAsync(Empty()));
            }
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.WriteToServerAsync(Empty()));
            Assert.Equal(queries, server.Queries.Count);
        }
    }

    [Fact]
    public async Task Streaming_EncodesOnceAcrossTinyBlocks()
    {
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1, "test\t\\\n😀"];
            await Task.Yield();
            yield return [2, null];
        }

        using var lifetime = new CancellationTokenSource();
        await using var source = Rows().GetAsyncEnumerator(lifetime.Token);
        Assert.True(await source.MoveNextAsync());
        var data = BulkInsertData.CreateStreaming([3, 10], source, lifetime, null);
        using var stream = new MemoryStream();
        await data.WriteRowsAsync(stream, 3);
        Assert.Equal(2, data.RowCount);
        var frames = ReadFrames(stream.ToArray());
        Assert.All(frames.DataLengths, n => Assert.InRange(n, 1, 3));
        Assert.Equal("1\ttest\\\t\\\\\\\n😀\n2\t\\N\n", Encoding.UTF8.GetString(frames.Payload));
        await Assert.ThrowsAsync<InvalidOperationException>(() => data.WriteRowsAsync(stream, 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Streaming_FailureAfterDataNeverSendsDone(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        async IAsyncEnumerable<object?[]> Rows()
        {
            yield return ["abc"];
            await Task.Yield();
            if (cancel)
                stop.Cancel();
            yield return ["too wide"];
        }
        using var lifetime = new CancellationTokenSource();
        await using var source = Rows().GetAsyncEnumerator(lifetime.Token);
        Assert.True(await source.MoveNextAsync());
        var data = BulkInsertData.CreateStreaming([3], source, lifetime, null);
        using var stream = new MemoryStream();
        var error = await Record.ExceptionAsync(() => data.WriteRowsAsync(stream, 4, stop.Token));
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<ArgumentException>(error);
        Assert.Equal(12, stream.Length);
        Assert.Equal(Core.EXTAB_SOCK_DATA, BinaryPrimitives.ReadInt32BigEndian(stream.ToArray()));
    }

    [Fact]
    public void RendersNullsEscapesUnicodeAndSupportedValues()
    {
        var rows = new[]
        {
            new object?[]
            {
                42,
                "a\tb\nc\\d\r",
                null,
                "zażółć 😀",
                new DateOnly(2026, 11, 22),
                new TimeOnly(13, 14, 15),
                "\\N"
            }
        };

        var data = BulkInsertData.Create(rows[0].Length, rows);

        Assert.NotNull(data);
        Assert.Contains("c0 nvarchar(2)", data.ColumnDefinitions, StringComparison.Ordinal);
        Assert.Contains("c2 nvarchar(1)", data.ColumnDefinitions, StringComparison.Ordinal);
        Assert.Contains("c5 nvarchar(15)", data.ColumnDefinitions, StringComparison.Ordinal);

        using var stream = new MemoryStream();
        data.WriteRows(stream, 64);
        Assert.Equal(
            "42\ta\\\tb\\\nc\\\\d\\\r\t\\N\tzażółć 😀\t2026-11-22\t13:14:15.000000\t\\\\N\n",
            ReadDataPayload(stream.ToArray()));
    }

    [Fact]
    public void FormatsNumbersUsingInvariantCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            object?[][] rows = [[12.5m, 1.25d, true]];

            var data = BulkInsertData.Create(3, rows);

            Assert.NotNull(data);
            using var stream = new MemoryStream();
            data.WriteRows(stream, 1024);
            Assert.Equal("12.5\t1.25\tTRUE\n", ReadDataPayload(stream.ToArray()));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void FallsBackForBinaryNonFiniteAndUnsupportedControlValues()
    {
        Assert.Null(BulkInsertData.Create(1, [[new byte[] { 1, 2 }]]));
        Assert.Null(BulkInsertData.Create(1, [[double.NaN]]));
        Assert.Null(BulkInsertData.Create(1, [["contains\0nul"]]));
        Assert.Null(BulkInsertData.Create(1, [["invalid\ud800"]]));
    }

    [Fact]
    public void SelectsVarcharForValuesAboveNVarCharLimitAndRejectsOversizedRows()
    {
        var largeText = new string('x', BulkInsertData.MaxNVarCharCharacters + 1);
        var data = BulkInsertData.Create(1, [[largeText]]);

        Assert.NotNull(data);
        Assert.Equal($"c0 varchar({largeText.Length})", data.ColumnDefinitions);
        Assert.Null(BulkInsertData.Create(1, [[new string('x', BulkInsertData.MaxVarcharBytes + 1)]]));
    }

    [Fact]
    public void StreamsMultipleDataFramesAndTerminatesWithDone()
    {
        var data = BulkInsertData.Create(1, [[new string('a', 13)], [new string('b', 9)]])!;
        using var stream = new MemoryStream();

        data.WriteRows(stream, 5);

        var frames = ReadFrames(stream.ToArray());
        Assert.Equal(5, frames.DataLengths.Count);
        Assert.All(frames.DataLengths, length => Assert.InRange(length, 1, 5));
        Assert.Equal("aaaaaaaaaaaaa\nbbbbbbbbb\n", Encoding.UTF8.GetString(frames.Payload));
        Assert.Equal(Core.EXTAB_SOCK_DONE, frames.Done);
    }

    [Fact]
    public async Task AsyncWriterUsesTheSameExternalTableFrames()
    {
        var data = BulkInsertData.Create(2, [[1, "async"], [2, "zażółć"]])!;
        using var stream = new MemoryStream();

        await data.WriteRowsAsync(stream, 8, TestContext.Current.CancellationToken);

        var frames = ReadFrames(stream.ToArray());
        Assert.Equal("1\tasync\n2\tzażółć\n", Encoding.UTF8.GetString(frames.Payload));
        Assert.Equal(Core.EXTAB_SOCK_DONE, frames.Done);
    }

    [Fact]
    public void RejectsRowsWithDifferentColumnCounts()
    {
        object?[][] rows = [[1, 2], [3]];

        Assert.Throws<ArgumentException>(() => BulkInsertData.Create(2, rows));
    }

    [Fact]
    public void BulkInsertConnectionStringOptionDefaultsOnAndCanBeDisabled()
    {
        var defaultConnection = new NzConnection("User=test;Password=p;Host=localhost;Database=db");
        Assert.True(defaultConnection.BulkInsertEnabled);

        var builder = new NzConnectionStringBuilder
        {
            UserName = "test",
            Password = "p",
            Host = "localhost",
            Database = "db",
            BulkInsert = false
        };
        var disabledConnection = new NzConnection(builder.ConnectionString);

        Assert.False(disabledConnection.BulkInsertEnabled);
        Assert.Contains("BulkInsert=False", disabledConnection.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("BulkInsert=False", disabledConnection.SafeConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void TargetTypedCreateFormatsBooleanDateAndNumericValues()
    {
        object?[][] rows =
        [
            [true, new DateTime(2026, 1, 2, 3, 4, 5), 1.5e-3, "abc"],
            [false, new DateOnly(2026, 1, 2), 1e-300, "zażółć"],
        ];
        var data = BulkInsertData.Create(
            4,
            rows,
            ["BOOLEAN", "DATE", "NUMERIC(38,38)", "NVARCHAR(10)"],
            [Encoding.UTF8, Encoding.UTF8, Encoding.UTF8, Encoding.UTF8]);

        Assert.NotNull(data);
        Assert.Equal("c0 BOOLEAN, c1 DATE, c2 NUMERIC(38,38), c3 NVARCHAR(10)", data.ColumnDefinitions);
        using var stream = new MemoryStream();
        data.WriteRows(stream, 4096);
        string payload = ReadDataPayload(stream.ToArray());
        Assert.StartsWith("1\t2026-01-02\t0.0015\tabc\n0\t2026-01-02\t0.", payload, StringComparison.Ordinal);
        Assert.Contains("\tzażółć\n", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("E", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void SentRowsTracksBufferedRowsWritten()
    {
        var data = BulkInsertData.Create(1, [[1], [2]])!;
        Assert.Equal(0, data.SentRows);
        using var stream = new MemoryStream();
        data.WriteRows(stream, 1024);
        Assert.Equal(2, data.SentRows);
        Assert.Equal(2, data.RowCount);
    }

    private static string ReadDataPayload(byte[] bytes)
        => Encoding.UTF8.GetString(ReadFrames(bytes).Payload);

    private static (byte[] Payload, List<int> DataLengths, int Done) ReadFrames(byte[] bytes)
    {
        var payload = new MemoryStream();
        var lengths = new List<int>();
        int offset = 0;
        while (offset + 4 <= bytes.Length)
        {
            int type = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4));
            offset += 4;
            if (type == Core.EXTAB_SOCK_DONE)
                return (payload.ToArray(), lengths, type);

            Assert.Equal(Core.EXTAB_SOCK_DATA, type);
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4));
            offset += 4;
            Assert.InRange(length, 0, bytes.Length - offset);
            lengths.Add(length);
            payload.Write(bytes, offset, length);
            offset += length;
        }

        throw new Xunit.Sdk.XunitException("External-table stream did not contain a DONE frame.");
    }
}
