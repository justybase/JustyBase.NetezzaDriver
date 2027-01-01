using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

[Trait("Category", "Unit")]
public sealed class BulkLogCaptureTests
{
    private const string LogText =
        "Load started at: 01-Jan-27\n" +
        "\n" +
        "Found bad records\n" +
        "1: 2(1) [1, ] expected field delimiter or end of record, \"2\"[X]\n" +
        "2: 5(87) [3, NUMERIC(18,4)] month greater than 12, \"2024-13-45\"[]\n" +
        "3: 7(10) [2, NVARCHAR(20)] invalid é sequence, \"xé\"[é]\n" +
        "Statistics\n";

    private static BulkLogCapture.BulkLogCaptureSnapshot CaptureInSlices(
        string text, int maxWarnings = 1000, long maxBytes = 1 << 20, int sliceBytes = 7)
    {
        var capture = new BulkLogCapture(maxWarnings, maxBytes, ["ID", "VAL", "AMOUNT"]);
        var state = capture.BeginFile("job.ADMIN.TEST", 1);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        for (int offset = 0; offset < bytes.Length; offset += sliceBytes)
        {
            int count = Math.Min(sliceBytes, bytes.Length - offset);
            capture.Append(state, bytes.AsSpan(offset, count));
        }
        capture.CompleteFile(state);
        return capture.Snapshot();
    }

    [Fact]
    public void ParsesBadRecordsAcrossChunkBoundaries()
    {
        var snapshot = CaptureInSlices(LogText);

        Assert.Equal(3, snapshot.WarningCount);
        Assert.Equal(3, snapshot.Warnings.Count);
        Assert.Equal(7, snapshot.Logs[0].LineCount);
        Assert.False(snapshot.Logs[0].Truncated);
        Assert.Equal(NzBulkCopyLogKind.Log, snapshot.Logs[0].Kind);

        var first = snapshot.Warnings[0];
        Assert.Equal(2, first.RowNumber);
        Assert.Equal(1, first.ColumnOrdinal);
        Assert.Equal("ID", first.ColumnName);
        Assert.Null(first.ColumnType);
        Assert.Contains("expected field delimiter", first.Message, StringComparison.Ordinal);

        var second = snapshot.Warnings[1];
        Assert.Equal(5, second.RowNumber);
        Assert.Equal(3, second.ColumnOrdinal);
        Assert.Equal("AMOUNT", second.ColumnName);
        Assert.Equal("NUMERIC(18,4)", second.ColumnType);

        var third = snapshot.Warnings[2];
        Assert.Equal("VAL", third.ColumnName);
        Assert.Contains("é", third.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsesFinalLineWithoutTrailingNewline()
    {
        var snapshot = CaptureInSlices("1: 2(1) [1, ] broken, \"x\"[]");

        Assert.Equal(1, snapshot.WarningCount);
        Assert.Equal(1, snapshot.Logs[0].LineCount);
    }

    [Fact]
    public void WarningCapRetainsFirstWarningsAndCountsAll()
    {
        var snapshot = CaptureInSlices(LogText, maxWarnings: 1);

        Assert.Single(snapshot.Warnings);
        Assert.Equal(3, snapshot.WarningCount);
        Assert.True(snapshot.Logs[0].Truncated);
    }

    [Fact]
    public void ByteCapStopsParsingAndMarksTruncated()
    {
        var snapshot = CaptureInSlices(LogText, maxBytes: 10);

        Assert.Empty(snapshot.Warnings);
        Assert.Equal(0, snapshot.WarningCount);
        Assert.True(snapshot.Logs[0].Truncated);
        Assert.True(snapshot.Logs[0].BytesReceived > 10);
    }

    [Fact]
    public void BadAndStatsFilesAreCountedButNotParsed()
    {
        var capture = new BulkLogCapture(1000, 1 << 20, null);
        foreach (var (type, text) in new[]
        {
            (2, "2XBad\n3|Good\n"),
            (3, "Rows/Second : 3.0\n"),
        })
        {
            var state = capture.BeginFile("job", type);
            capture.Append(state, Encoding.UTF8.GetBytes(text));
            capture.CompleteFile(state);
        }

        var snapshot = capture.Snapshot();
        Assert.Equal(0, snapshot.WarningCount);
        Assert.Equal(2, snapshot.Logs.Count);
        Assert.Equal(NzBulkCopyLogKind.Bad, snapshot.Logs[0].Kind);
        Assert.Equal(2, snapshot.Logs[0].LineCount);
        Assert.Equal(NzBulkCopyLogKind.Stats, snapshot.Logs[1].Kind);
    }

    [Fact]
    public void OverlongLineIsDiscardedAndFollowingLineStillParses()
    {
        string overlong = "1: 9(1) [1, ] " + new string('x', 20_000) + ", \"y\"[]\n";
        string valid = "2: 10(1) [2, INT] broken, \"z\"[]\n";

        var snapshot = CaptureInSlices(overlong + valid, sliceBytes: 1024);

        Assert.Equal(1, snapshot.WarningCount);
        Assert.Equal(10, snapshot.Warnings[0].RowNumber);
        Assert.True(snapshot.Logs[0].Truncated);
        Assert.Equal(2, snapshot.Logs[0].LineCount);
    }
}
