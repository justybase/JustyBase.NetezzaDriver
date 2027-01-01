namespace JustyBase.NetezzaDriver.Tests;

[Trait("Category", "Unit")]
public sealed class NzBulkCopyOptionsTests
{
    private static NzBulkCopy NewBulkCopy() => new NzConnection().CreateBulkCopy();

    [Fact]
    public void BulkCopyDiagnosticsDefaults()
    {
        var bulk = NewBulkCopy();

        Assert.Equal(0, bulk.NotifyAfter);
        Assert.Null(bulk.MaxErrors);
        Assert.Equal(0, bulk.BulkCopyTimeout);
        Assert.Equal(1000, bulk.MaxCapturedWarnings);
        Assert.Equal(1 << 20, bulk.MaxCapturedLogBytes);
    }

    [Theory]
    [InlineData(-1)]
    public void NotifyAfterRejectsNegative(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBulkCopy().NotifyAfter = value);

    [Theory]
    [InlineData(-1)]
    public void MaxErrorsRejectsNegative(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBulkCopy().MaxErrors = value);

    [Theory]
    [InlineData(-1)]
    public void BulkCopyTimeoutRejectsNegative(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBulkCopy().BulkCopyTimeout = value);

    [Theory]
    [InlineData(-1)]
    public void MaxCapturedWarningsRejectsNegative(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBulkCopy().MaxCapturedWarnings = value);

    [Theory]
    [InlineData(-1L)]
    public void MaxCapturedLogBytesRejectsNegative(long value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBulkCopy().MaxCapturedLogBytes = value);

    [Fact]
    public void RowsCopiedEventArgsCarryCountAndAbort()
    {
        var args = new NzRowsCopiedEventArgs(42);

        Assert.Equal(42, args.RowsCopied);
        Assert.False(args.Abort);
        args.Abort = true;
        Assert.True(args.Abort);
    }

    [Fact]
    public void ResultComputesRejectedAndTruncation()
    {
        var warning = new NzBulkCopyWarning(NzBulkCopyLogKind.Log, 2, 1, "ID", null, "broken");
        var result = new NzBulkCopyResult(
            "T", RowsSent: 10, RowsInserted: 8, Warnings: [warning], WarningCount: 2,
            Logs: [new NzBulkCopyLog(NzBulkCopyLogKind.Log, "job", 100, 50, Truncated: false)]);

        Assert.Equal(2, result.Rejected);
        Assert.True(result.LogsTruncated);
    }

    [Fact]
    public void ExceptionDiagnosticsDefaultToEmpty()
    {
        var error = new NetezzaException("boom");

        Assert.Empty(error.Warnings);
        Assert.Null(error.RowsSent);
    }

    [Fact]
    public void UsingClauseOmitsMaxErrorsByDefaultAndAddsPlusOneWhenSet()
    {
        Assert.DoesNotContain("MAXERRORS", BulkInsertData.BuildUsingClause(null), StringComparison.Ordinal);
        Assert.EndsWith("MAXERRORS 1", BulkInsertData.BuildUsingClause(0), StringComparison.Ordinal);
        Assert.EndsWith("MAXERRORS 11", BulkInsertData.BuildUsingClause(10), StringComparison.Ordinal);
        Assert.Contains("ENCODING 'UTF8'", BulkInsertData.BuildUsingClause(10), StringComparison.Ordinal);
        Assert.Contains("ENCODING 'internal'", BulkInsertData.BuildUsingClause(10, useInternalEncoding: true), StringComparison.Ordinal);
        Assert.EndsWith("MAXERRORS 11", BulkInsertData.BuildUsingClause(10, useInternalEncoding: true), StringComparison.Ordinal);
        Assert.EndsWith("MAXERRORS 2147483648", BulkInsertData.BuildUsingClause(int.MaxValue), StringComparison.Ordinal);
    }
}
