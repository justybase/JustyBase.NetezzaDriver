using JustyBase.NetezzaDriver;
using System.Data;

namespace JustyBase.NetezzaDriver.Tests;

[Collection("Sequential")]
[Trait("Category", "Integration")]
public sealed class BulkCopyLiveTests
{
    [Fact(Timeout = 60000)]
    public async Task StreamingBulk_InterruptAfterFirstBlockClosesSession()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progress = new RowProgress();
        async IAsyncEnumerable<object?[]> Rows()
        {
            string text = new('x', 500);
            for (int i = 0; i < 10_000; i++)
            {
                if (progress.Rows > 0)
                    stop.Cancel();
                yield return [text];
            }
            await Task.Yield();
        }
        await using var connection = NewConnection();
        await connection.OpenAsync(stop.Token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_STREAM_STOP (TXT NVARCHAR(500))");
        await cmd.ExecuteNonQueryAsync(stop.Token);
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "CS_STREAM_STOP";
        copy.StreamingColumnWidths.Add(500);
        copy.StreamingProgress = progress;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy.WriteToServerAsync(Rows(), stop.Token));
        Assert.InRange(progress.Rows, 1, 9999);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact(Timeout = 60000)]
    public async Task StreamingBulk_UsesDeclaredWidthsAndReportsRows()
    {
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1, "zażółć 😀"];
            await Task.Yield();
            yield return [2, null];
            yield return [3, "a\tb\nc\\d"];
        }

        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_STREAM_TEST (ID INT, TXT NVARCHAR(80))");
        await cmd.ExecuteNonQueryAsync(token);
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "CS_STREAM_TEST";
        copy.StreamingColumnWidths.Add(10);
        copy.StreamingColumnWidths.Add(80);
        var progress = new RowProgress();
        copy.StreamingProgress = progress;
        Assert.Equal(3, await copy.WriteToServerAsync(Rows(), token));
        Assert.Equal(3, progress.Rows);
        cmd.CommandText = "SELECT TXT FROM CS_STREAM_TEST ORDER BY ID";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("zażółć 😀", reader.GetString(0));
        Assert.True(await reader.ReadAsync(token));
        Assert.True(reader.IsDBNull(0));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("a\tb\nc\\d", reader.GetString(0));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task StreamingBulk_FromDbDataReader_UsesSchemaWidths()
    {
        var token = TestContext.Current.CancellationToken;
        await using var target = NewConnection();
        await target.OpenAsync(token);
        await using var source = NewConnection();
        await source.OpenAsync(token);

        using (var createSource = source.CreateCommand(
            "CREATE TEMP TABLE CS_SOURCE_ROWS (ID INT, TXT NVARCHAR(80), AMOUNT NUMERIC(10,2), CREATED TIMESTAMP, BDAY DATE, ACTIVE BOOLEAN)"))
        {
            await createSource.ExecuteNonQueryAsync(token);
        }
        object?[][] rows =
        [
            [1, "one", 12.50m, new DateTime(2026, 11, 22, 13, 14, 15), new DateOnly(2026, 11, 22), true],
            [2, "two\tlines\nand\\slash", null, null, null, false],
            [3, "zażółć 😀", -0.01m, new DateTime(2024, 2, 29, 23, 59, 59), new DateOnly(2024, 2, 29), null]
        ];
        var sourceBulk = source.CreateBulkCopy();
        sourceBulk.DestinationTableName = "CS_SOURCE_ROWS";
        Assert.Equal(rows.Length, await sourceBulk.WriteToServerAsync(rows, token));

        using (var createTarget = target.CreateCommand(
            "CREATE TEMP TABLE CS_STREAM_READER (ID INT, TXT NVARCHAR(80), AMOUNT NUMERIC(10,2), CREATED TIMESTAMP, BDAY DATE, ACTIVE BOOLEAN)"))
        {
            await createTarget.ExecuteNonQueryAsync(token);
        }

        using var select = source.CreateCommand(
            "SELECT ID, TXT, AMOUNT, CREATED, BDAY, ACTIVE FROM CS_SOURCE_ROWS ORDER BY ID");
        await using var reader = await select.ExecuteReaderAsync(token);
        var copy = target.CreateBulkCopy();
        copy.DestinationTableName = "CS_STREAM_READER";
        var progress = new RowProgress();
        copy.StreamingProgress = progress;

        int inserted = await copy.WriteToServerStreamingAsync(reader, token);

        Assert.Equal(rows.Length, inserted);
        Assert.Equal(rows.Length, progress.Rows);
        // The bulk copy does not close the source connection; the reader simply reached the end.
        Assert.Equal(ConnectionState.Open, source.State);
        using (var sourceCheck = source.CreateCommand("SELECT 42"))
            Assert.Equal(42, await sourceCheck.ExecuteScalarAsync(token));

        await using var verify = target.CreateCommand(
            "SELECT ID, TXT, AMOUNT, CREATED, BDAY, ACTIVE FROM CS_STREAM_READER ORDER BY ID");
        await using var result = await verify.ExecuteReaderAsync(token);
        Assert.True(await result.ReadAsync(token));
        Assert.Equal(1, result.GetInt32(0));
        Assert.Equal("one", result.GetString(1));
        Assert.Equal(12.50m, result.GetDecimal(2));
        Assert.Equal(new DateTime(2026, 11, 22, 13, 14, 15), result.GetDateTime(3));
        Assert.Equal(new DateTime(2026, 11, 22), result.GetDateTime(4));
        Assert.True(result.GetBoolean(5));

        Assert.True(await result.ReadAsync(token));
        Assert.Equal(2, result.GetInt32(0));
        Assert.Equal("two\tlines\nand\\slash", result.GetString(1));
        Assert.True(await result.IsDBNullAsync(2, token));
        Assert.True(await result.IsDBNullAsync(3, token));
        Assert.True(await result.IsDBNullAsync(4, token));
        Assert.False(result.GetBoolean(5));

        Assert.True(await result.ReadAsync(token));
        Assert.Equal(3, result.GetInt32(0));
        Assert.Equal("zażółć 😀", result.GetString(1));
        Assert.Equal(-0.01m, result.GetDecimal(2));
        Assert.Equal(new DateTime(2024, 2, 29, 23, 59, 59), result.GetDateTime(3));
        Assert.Equal(new DateTime(2024, 2, 29), result.GetDateTime(4));
        Assert.True(await result.IsDBNullAsync(5, token));
        Assert.False(await result.ReadAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task StreamingBulk_FromDbDataReader_BadRowClosesTargetAndKeepsSourceReaderOpen()
    {
        var token = TestContext.Current.CancellationToken;
        await using var target = NewConnection();
        await target.OpenAsync(token);
        await using var source = NewConnection();
        await source.OpenAsync(token);

        using (var createSource = source.CreateCommand("CREATE TEMP TABLE CS_SOURCE_BAD (TXT NVARCHAR(20))"))
        {
            await createSource.ExecuteNonQueryAsync(token);
        }
        var sourceBulk = source.CreateBulkCopy();
        sourceBulk.DestinationTableName = "CS_SOURCE_BAD";
        Assert.Equal(2, await sourceBulk.WriteToServerAsync([["abc"], ["too-wide-value"]], token));

        using (var createTarget = target.CreateCommand("CREATE TEMP TABLE CS_STREAM_BAD_READER (TXT NVARCHAR(20))"))
        {
            await createTarget.ExecuteNonQueryAsync(token);
        }

        using var select = source.CreateCommand("SELECT TXT FROM CS_SOURCE_BAD");
        await using var reader = await select.ExecuteReaderAsync(token);
        var copy = target.CreateBulkCopy();
        copy.DestinationTableName = "CS_STREAM_BAD_READER";
        copy.StreamingColumnWidths.Add(5);

        await Assert.ThrowsAsync<ArgumentException>(() => copy.WriteToServerStreamingAsync(reader, token));
        Assert.Equal(ConnectionState.Closed, target.State);
        Assert.False(reader.IsClosed);

        await target.OpenAsync(token);
        using var check = target.CreateCommand("SELECT 42");
        Assert.Equal(42, await check.ExecuteScalarAsync(token));
    }

    private sealed class RowProgress : IProgress<int>
    {
        internal int Rows { get; private set; }
        public void Report(int value) => Rows = value;
    }

    [Fact(Timeout = 60000)]
    public async Task StreamingBulk_BadRowDisconnectsAndPreservesSourceError()
    {
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1];
            await Task.Yield();
            yield return ["oversized"];
        }
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_STREAM_BAD (ID INT)");
        await cmd.ExecuteNonQueryAsync(token);
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "CS_STREAM_BAD";
        copy.StreamingColumnWidths.Add(3);
        await Assert.ThrowsAsync<ArgumentException>(() => copy.WriteToServerAsync(Rows(), token));
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(token);
        cmd.CommandText = "SELECT 42";
        Assert.Equal(42, await cmd.ExecuteScalarAsync(token));
    }

    [Fact(Timeout = 60000)]
    public async Task BulkCopyTransfersTypedUnicodeAndNullValues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_COPY_TYPES (ID INT, NAME NVARCHAR(100), AMOUNT NUMERIC(18,2), CREATED DATE, ACTIVE BOOLEAN)");
        await command.ExecuteNonQueryAsync(cancellationToken);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_COPY_TYPES";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("NAME");
        bulk.ColumnNames.Add("AMOUNT");
        bulk.ColumnNames.Add("CREATED");
        bulk.ColumnNames.Add("ACTIVE");

        object?[][] rows =
        [
            [1, "one", 12.50m, new DateOnly(2026, 11, 22), true],
            [2, "two\tlines\nand\\slash", null, null, false],
            [3, "zażółć 😀", -0.01m, new DateOnly(2024, 2, 29), null]
        ];

        int inserted = await bulk.WriteToServerAsync(rows, cancellationToken);

        Assert.Equal(rows.Length, inserted);
        await using var select = connection.CreateCommand(
            "SELECT ID, NAME, AMOUNT, CREATED, ACTIVE FROM CS_BULK_COPY_TYPES ORDER BY ID");
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("one", reader.GetString(1));
        Assert.Equal(12.50m, reader.GetDecimal(2));
        Assert.Equal(new DateTime(2026, 11, 22), reader.GetDateTime(3));
        Assert.True(reader.GetBoolean(4));

        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal("two\tlines\nand\\slash", reader.GetString(1));
        Assert.True(await reader.IsDBNullAsync(2, cancellationToken));
        Assert.True(await reader.IsDBNullAsync(3, cancellationToken));
        Assert.False(reader.GetBoolean(4));

        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal("zażółć 😀", reader.GetString(1));
        Assert.Equal(-0.01m, reader.GetDecimal(2));
        Assert.True(await reader.IsDBNullAsync(4, cancellationToken));
        Assert.False(await reader.ReadAsync(cancellationToken));
    }

    [Fact(Timeout = 60000)]
    public async Task BulkCopyHandlesLargeRowsAndRejectsUnsupportedValues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_COPY_LARGE (ID INT, TXT VARCHAR(100))");
        await command.ExecuteNonQueryAsync(cancellationToken);

        var rows = Enumerable.Range(0, 12_000)
            .Select(i => new object?[] { i, $"row-{i}" })
            .ToArray();
        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_COPY_LARGE";
        int inserted = await bulk.WriteToServerAsync(rows, cancellationToken);
        Assert.Equal(rows.Length, inserted);

        await using (var count = connection.CreateCommand("SELECT COUNT(*) FROM CS_BULK_COPY_LARGE"))
        {
            Assert.Equal(rows.Length, Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)));
        }

        await using (var createFallback = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_COPY_FALLBACK (ID INT, TXT VARCHAR(50))"))
        {
            await createFallback.ExecuteNonQueryAsync(cancellationToken);
        }

        // 1.13.0 breaking change (documented): unsupported value types are
        // rejected with a clear error instead of a culture-sensitive ToString()
        // literal. The row-by-row fallback with supported values is covered by
        // BulkInsertFalseUsesTheRowByRowFallback.
        var fallback = connection.CreateBulkCopy();
        fallback.DestinationTableName = "CS_BULK_COPY_FALLBACK";
        NotSupportedException unsupported = Assert.Throws<NotSupportedException>(() =>
            fallback.WriteToServer([[1, new FallbackText("first")]]));
        Assert.Contains("cannot be converted to a SQL literal", unsupported.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task BulkInsertFalseUsesTheRowByRowFallback()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = new NzConnectionStringBuilder
        {
            Host = Config.Host,
            Port = Config.Port,
            Database = Config.DbName,
            UserName = Config.UserName,
            Password = Config.Password,
            BulkInsert = false
        };
        await using var connection = new NzConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var create = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_COPY_DISABLED (ID INT, TXT VARCHAR(30))");
        await create.ExecuteNonQueryAsync(cancellationToken);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_COPY_DISABLED";
        var sourceTable = new DataTable();
        sourceTable.Columns.Add("ID", typeof(int));
        sourceTable.Columns.Add("TXT", typeof(string));
        sourceTable.Rows.Add(1, "first");
        sourceTable.Rows.Add(2, "second");
        using var sourceReader = sourceTable.CreateDataReader();
        int inserted = bulk.WriteToServer(sourceReader);
        int insertedFromTable = bulk.WriteToServer(sourceTable);

        Assert.Equal(2, inserted);
        Assert.Equal(2, insertedFromTable);
        await using var countCommand = connection.CreateCommand("SELECT COUNT(*) FROM CS_BULK_COPY_DISABLED");
        await using var count = await countCommand.ExecuteReaderAsync(cancellationToken);
        Assert.True(await count.ReadAsync(cancellationToken));
        Assert.Equal(4L, count.GetInt64(0));
    }

    [Fact(Timeout = 120000)]
    public async Task BulkCopyWithMaxErrors_PartialSuccessReturnsWarnings()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_MAXERR (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MAXERR";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 10;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, "ok"],
            [2, "way-too-long"],
            [3, "yes"],
            [4, "also-too-long-value"],
        }, token);

        Assert.Equal(4, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(2, result.Rejected);
        Assert.Equal(2, result.WarningCount);
        Assert.Equal(2, result.Warnings.Count);
        Assert.Equal([2, 4], result.Warnings.Select(w => w.RowNumber).ToArray());
        Assert.All(result.Warnings, w => Assert.Equal("VAL", w.ColumnName));
        Assert.Contains(result.Logs, l => l.Kind == NzBulkCopyLogKind.Log);
        Assert.Contains(result.Logs, l => l.Kind == NzBulkCopyLogKind.Bad);
        Assert.False(result.LogsTruncated);

        Assert.Equal([1, 3], await ReadIdsAsync(connection, "CS_BULK_MAXERR", token));
    }

    [Fact(Timeout = 120000)]
    public async Task BulkCopyWithZeroMaxErrors_BadRowThrowsWithWarningsAttached()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_NO_MAXERR (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_NO_MAXERR";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 0;

        var error = await Assert.ThrowsAsync<NetezzaException>(() => bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, "ok"],
            [2, "way-too-long"],
            [3, "yes"],
        }, token));

        Assert.Equal(3, error.RowsSent);
        Assert.NotEmpty(error.Warnings);
        Assert.Equal(2, error.Warnings[0].RowNumber);
        Assert.Equal("VAL", error.Warnings[0].ColumnName);
        Assert.Equal([], await ReadIdsAsync(connection, "CS_BULK_NO_MAXERR", token));
    }

    [Fact(Timeout = 120000)]
    public async Task StreamingBulkWithMaxErrors_PartialSuccessReturnsWarnings()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1];
            await Task.Yield();
            yield return ["abc"];
            yield return [3];
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_STREAM_MAXERR (ID INT)");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_STREAM_MAXERR";
        bulk.ColumnNames.Add("ID");
        bulk.StreamingColumnWidths.Add(10);
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerStreamingWithResultAsync(Rows(), token);

        Assert.Equal(3, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(1, result.Rejected);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal(2, result.Warnings[0].RowNumber);
        Assert.Equal("ID", result.Warnings[0].ColumnName);
        Assert.Equal([1, 3], await ReadIdsAsync(connection, "CS_BULK_STREAM_MAXERR", token));
    }

    [Fact(Timeout = 120000)]
    public async Task RowsCopiedEvent_FiresAtNotifyAfterThresholds()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_NOTIFY (ID INT, TXT NVARCHAR(20))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_NOTIFY";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("TXT");
        bulk.NotifyAfter = 100;
        var notified = new List<long>();
        bulk.RowsCopied += (_, e) => notified.Add(e.RowsCopied);

        var rows = Enumerable.Range(0, 250).Select(i => new object?[] { i, $"row-{i}" }).ToArray();
        var result = await bulk.WriteToServerWithResultAsync(rows, token);

        Assert.Equal(250, result.RowsInserted);
        Assert.Equal([100L, 200L], notified);
    }

    [Fact(Timeout = 120000)]
    public async Task RowsCopiedAbort_StopsStreamingBulkAndClosesConnection()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            for (int i = 0; i < 1000; i++)
            {
                yield return [i];
            }
            await Task.Yield();
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_ABORT (ID INT)");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_ABORT";
        bulk.StreamingColumnWidths.Add(10);
        bulk.NotifyAfter = 1;
        var notified = new List<long>();
        bulk.RowsCopied += (_, e) =>
        {
            notified.Add(e.RowsCopied);
            e.Abort = true;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => bulk.WriteToServerAsync(Rows(), token));
        Assert.Equal([1L], notified);
        Assert.Equal(ConnectionState.Closed, connection.State);

        await connection.OpenAsync(token);
        cmd.CommandText = "SELECT 42";
        Assert.Equal(42, await cmd.ExecuteScalarAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task CapturedWarningsCap_TruncatesListButCountsAllBadRows()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_CAP (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_CAP";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 100;
        bulk.MaxCapturedWarnings = 2;

        var rows = new List<object?[]> { new object?[] { 0, "ok" }, new object?[] { 1, "ok" } };
        for (int i = 0; i < 10; i++)
            rows.Add([100 + i, "way-too-long-value"]);

        var result = await bulk.WriteToServerWithResultAsync(rows, token);

        Assert.Equal(12, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(10, result.Rejected);
        Assert.Equal(10, result.WarningCount);
        Assert.Equal(2, result.Warnings.Count);
        Assert.True(result.LogsTruncated);
    }

    [Fact(Timeout = 120000)]
    public async Task CapturedLogBytesCap_TruncatesLogsButLoadSucceeds()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_BYTECAP (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_BYTECAP";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 100;
        bulk.MaxCapturedLogBytes = 64;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, "ok"],
            [2, "way-too-long-value"],
            [3, "yes"],
        }, token);

        Assert.Equal(3, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Contains(result.Logs, l => l.Truncated);
        Assert.True(result.LogsTruncated);
        Assert.Equal([1, 3], await ReadIdsAsync(connection, "CS_BULK_BYTECAP", token));
    }

    [Fact(Timeout = 180000)]
    public async Task ManyBadRows_CompletesWithCappedCapture()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_MANY_BAD (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MANY_BAD";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 5000;
        bulk.MaxCapturedWarnings = 5;
        bulk.BulkCopyTimeout = 120;

        var rows = new List<object?[]>();
        for (int i = 0; i < 10; i++)
            rows.Add([i, "ok"]);
        for (int i = 0; i < 2000; i++)
            rows.Add([1000 + i, "way-too-long-value"]);

        var result = await bulk.WriteToServerWithResultAsync(rows, token);

        Assert.Equal(2010, result.RowsSent);
        Assert.Equal(10, result.RowsInserted);
        Assert.Equal(2000, result.Rejected);
        Assert.Equal(2000, result.WarningCount);
        Assert.Equal(5, result.Warnings.Count);
        Assert.True(result.LogsTruncated);
        Assert.Equal(10, (await ReadIdsAsync(connection, "CS_BULK_MANY_BAD", token)).Count);
    }

    [Fact(Timeout = 120000)]
    public async Task BulkCopyResult_FromDataTableReportsCounts()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_DT_RESULT (ID INT, TXT NVARCHAR(20))");
        await cmd.ExecuteNonQueryAsync(token);

        var table = new DataTable();
        table.Columns.Add("ID", typeof(int));
        table.Columns.Add("TXT", typeof(string));
        table.Rows.Add(1, "one");
        table.Rows.Add(2, "two");

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_DT_RESULT";
        bulk.BulkCopyTimeout = 30;

        var result = await bulk.WriteToServerWithResultAsync(table, token);

        Assert.Equal("CS_BULK_DT_RESULT", result.DestinationTable);
        Assert.Equal(2, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(0, result.WarningCount);
        Assert.Equal([1, 2], await ReadIdsAsync(connection, "CS_BULK_DT_RESULT", token));
    }

    [Fact(Timeout = 120000)]
    public async Task MaxErrors_TargetTypedValuesLoad_BooleanDateNumericAndEncoding()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_MAXERR_TYPES (ID INT, FLAG BOOLEAN, D DATE, AMOUNT NUMERIC(18,4), NAME VARCHAR(10), CODE NVARCHAR(10))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MAXERR_TYPES";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("FLAG");
        bulk.ColumnNames.Add("D");
        bulk.ColumnNames.Add("AMOUNT");
        bulk.ColumnNames.Add("NAME");
        bulk.ColumnNames.Add("CODE");
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, true, new DateTime(2026, 1, 2, 3, 4, 5), 1.5e-3, "abc", "zażółć"],
            ["bad-id", false, new DateOnly(2026, 1, 2), 1.5m, "ok", "ok"],
            [2, false, new DateTime(2026, 1, 2), 99.99m, "too-long-name", "ok"],
        }, token);

        Assert.Equal(3, result.RowsSent);
        Assert.Equal(1, result.RowsInserted);
        Assert.Equal(2, result.Rejected);
        Assert.Equal(2, result.WarningCount);
        Assert.Equal([2, 3], result.Warnings.Select(w => w.RowNumber).ToArray());

        cmd.CommandText = "SELECT ID, FLAG, D, AMOUNT, NAME, CODE FROM CS_BULK_MAXERR_TYPES";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(reader.GetBoolean(1));
        Assert.Equal(new DateTime(2026, 1, 2), reader.GetDateTime(2));
        Assert.Equal(0.0015m, reader.GetDecimal(3));
        Assert.Equal("abc", reader.GetString(4));
        Assert.Equal("zażółć", reader.GetString(5));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task StreamingBulkWithMaxErrors_TargetTypedBooleanAndDateValuesLoad()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1, true, new DateTime(2026, 1, 2, 3, 4, 5)];
            await Task.Yield();
            yield return ["bad-id", false, new DateOnly(2026, 1, 2)];
            yield return [2, false, new DateOnly(2026, 1, 2)];
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_STREAM_TYPES (ID INT, FLAG BOOLEAN, D DATE)");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_STREAM_TYPES";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("FLAG");
        bulk.ColumnNames.Add("D");
        bulk.StreamingColumnWidths.Add(10);
        bulk.StreamingColumnWidths.Add(5);
        bulk.StreamingColumnWidths.Add(25);
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerStreamingWithResultAsync(Rows(), token);

        Assert.Equal(3, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(1, result.Rejected);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal(2, result.Warnings[0].RowNumber);

        cmd.CommandText = "SELECT ID, FLAG, D FROM CS_BULK_STREAM_TYPES ORDER BY ID";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(reader.GetBoolean(1));
        Assert.Equal(new DateTime(2026, 1, 2), reader.GetDateTime(2));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(2, reader.GetInt32(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task StreamingBulkWithMaxErrors_SkipsTooWideValuesInsteadOfClientRejecting()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return ["ok"];
            await Task.Yield();
            yield return ["way-too-long"];
            yield return ["yes"];
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_STREAM_WIDTH (VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_STREAM_WIDTH";
        bulk.ColumnNames.Add("VAL");
        bulk.StreamingColumnWidths.Add(5);
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerStreamingWithResultAsync(Rows(), token);

        Assert.Equal(3, result.RowsSent);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(1, result.Rejected);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal(2, result.Warnings[0].RowNumber);
        cmd.CommandText = "SELECT VAL FROM CS_BULK_STREAM_WIDTH ORDER BY VAL";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("ok", reader.GetString(0));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("yes", reader.GetString(0));
        Assert.False(await reader.ReadAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsCopiedHandlerException_FaultsConnectionAndRethrowsOriginal(bool streaming)
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1, "a"];
            await Task.Yield();
            yield return [2, "b"];
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_CALLBACK_ERR (ID INT, TXT NVARCHAR(20))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_CALLBACK_ERR";
        if (streaming)
        {
            bulk.StreamingColumnWidths.Add(10);
            bulk.StreamingColumnWidths.Add(20);
        }
        else
        {
            bulk.ColumnNames.Add("ID");
            bulk.ColumnNames.Add("TXT");
        }
        bulk.NotifyAfter = 1;
        bulk.RowsCopied += (_, _) => throw new InvalidOperationException("handler boom");

        if (streaming)
            await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.WriteToServerAsync(Rows(), token));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => bulk.WriteToServerWithResultAsync(new object?[][] { [1, "a"], [2, "b"] }, token));

        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(token);
        cmd.CommandText = "SELECT 42";
        Assert.Equal(42, await cmd.ExecuteScalarAsync(token));
    }

    [Fact]
    public void RowsCopiedHandlerException_SyncBufferedFaultsConnectionAndRethrowsOriginal()
    {
        using var connection = NewConnection();
        connection.Open();
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_CALLBACK_SYNC (ID INT)");
        cmd.ExecuteNonQuery();
        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_CALLBACK_SYNC";
        bulk.ColumnNames.Add("ID");
        bulk.NotifyAfter = 1;
        bulk.RowsCopied += (_, _) => throw new InvalidOperationException("sync handler boom");

        Assert.Throws<InvalidOperationException>(() =>
            bulk.WriteToServerWithResult(new object?[][] { [1], [2] }));
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact(Timeout = 60000)]
    public async Task StreamingProgressException_FaultsConnectionAndRethrowsOriginal()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> Rows()
        {
            yield return [1];
            await Task.Yield();
            yield return [2];
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE CS_BULK_PROGRESS_ERR (ID INT)");
        await cmd.ExecuteNonQueryAsync(token);
        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_PROGRESS_ERR";
        bulk.StreamingColumnWidths.Add(10);
        bulk.StreamingProgress = new ThrowingProgress();

        await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.WriteToServerAsync(Rows(), token));
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public void BufferedFailure_RowsSentReflectsOnlyRowsActuallySent()
    {
        using var connection = NewConnection();
        connection.Open();
        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MISSING_TABLE_FOR_ROWSENT";

        var error = Assert.Throws<NetezzaException>(() => bulk.WriteToServerWithResult(new object?[][]
        {
            [1], [2], [3],
        }));

        Assert.Equal(0, error.RowsSent);
    }

    [Fact(Timeout = 60000)]
    public async Task EmptyStreamWithMaxErrors_ReturnsEmptyResultWithoutCatalogLookup()
    {
        var token = TestContext.Current.CancellationToken;
        static async IAsyncEnumerable<object?[]> EmptyRows()
        {
            await Task.Yield();
            yield break;
        }

        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MISSING_EMPTY_TABLE";
        bulk.StreamingColumnWidths.Add(10);
        bulk.MaxErrors = 1;

        var result = await bulk.WriteToServerStreamingWithResultAsync(EmptyRows(), token);

        Assert.Equal(0, result.RowsSent);
        Assert.Equal(0, result.RowsInserted);
        Assert.Empty(result.Warnings);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact(Timeout = 120000)]
    public async Task MaxErrors_QuotedDestinationWithSurroundingWhitespaceResolvesCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand("CREATE TEMP TABLE \"CS_BULK_QUOTED_SPACE\" (ID INT, VAL VARCHAR(5))");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = " ADMIN . \"CS_BULK_QUOTED_SPACE\" ";
        bulk.ColumnNames.Add("ID");
        bulk.ColumnNames.Add("VAL");
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, "ok"],
            [2, "too-long"],
        }, token);

        Assert.Equal(2, result.RowsSent);
        Assert.Equal(1, result.RowsInserted);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal(2, result.Warnings[0].RowNumber);
    }

    [Fact(Timeout = 120000)]
    public async Task MaxErrors_ColumnSubsetAndReorderedMappingUseTargetTypes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_MAXERR_MAP (ID INT, NAME VARCHAR(5), EXTRA INT)");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MAXERR_MAP";
        bulk.ColumnNames.Add("NAME");
        bulk.ColumnNames.Add("ID");
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            ["abc", 1],
            ["too-long", 2],
        }, token);

        Assert.Equal(2, result.RowsSent);
        Assert.Equal(1, result.RowsInserted);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal("NAME", result.Warnings[0].ColumnName);
        cmd.CommandText = "SELECT ID, NAME, EXTRA FROM CS_BULK_MAXERR_MAP";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("abc", reader.GetString(1));
        Assert.True(await reader.IsDBNullAsync(2, token));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact(Timeout = 120000)]
    public async Task MaxErrors_TargetTypedAdditionalTypesLoad()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = NewConnection();
        await connection.OpenAsync(token);
        using var cmd = connection.CreateCommand(
            "CREATE TEMP TABLE CS_BULK_MAXERR_TYPES2 (ID INT, C CHAR(5), N NCHAR(5), T TIME, TS TIMESTAMP, R REAL, D DOUBLE PRECISION, J JSONB)");
        await cmd.ExecuteNonQueryAsync(token);

        var bulk = connection.CreateBulkCopy();
        bulk.DestinationTableName = "CS_BULK_MAXERR_TYPES2";
        foreach (var name in new[] { "ID", "C", "N", "T", "TS", "R", "D", "J" })
            bulk.ColumnNames.Add(name);
        bulk.MaxErrors = 5;

        var result = await bulk.WriteToServerWithResultAsync(new object?[][]
        {
            [1, "abc", "żółć", new TimeOnly(12, 34, 56), new DateTime(2026, 1, 2, 3, 4, 5), 1.5f, 2.5d, "{\"a\":1}"],
            ["bad-id", "abc", "żółć", new TimeOnly(1, 2, 3), new DateTime(2026, 1, 2), 1f, 1d, "{}"],
        }, token);

        Assert.Equal(2, result.RowsSent);
        Assert.Equal(1, result.RowsInserted);
        Assert.Equal(1, result.WarningCount);
        cmd.CommandText = "SELECT ID, C, N, T, TS, R, D, J FROM CS_BULK_MAXERR_TYPES2";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("abc", reader.GetString(1).TrimEnd());
        Assert.Equal("żółć", reader.GetString(2).TrimEnd());
        Assert.Equal(new TimeSpan(12, 34, 56), reader.GetValue(3));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), reader.GetDateTime(4));
        Assert.Equal(1.5f, reader.GetFloat(5));
        Assert.Equal(2.5d, reader.GetDouble(6));
        Assert.Contains("a", reader.GetString(7), StringComparison.Ordinal);
        Assert.False(await reader.ReadAsync(token));
    }

    private static async Task<List<int>> ReadIdsAsync(NzConnection connection, string table, CancellationToken token)
    {
        var ids = new List<int>();
        using var cmd = connection.CreateCommand($"SELECT ID FROM {table} ORDER BY ID");
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            ids.Add(reader.GetInt32(0));
        return ids;
    }

    private static NzConnection NewConnection(NzConnectionStringBuilder? builder = null)
    {
        builder ??= new NzConnectionStringBuilder
        {
            Host = Config.Host,
            Port = Config.Port,
            Database = Config.DbName,
            UserName = Config.UserName,
            Password = Config.Password,
        };
        return new NzConnection(builder.ConnectionString);
    }

    private sealed record FallbackText(string Value)
    {
        public override string ToString() => Value;
    }

    private sealed class ThrowingProgress : IProgress<int>
    {
        public void Report(int value) => throw new InvalidOperationException("progress boom");
    }
}
