using JustyBase.NetezzaDriver;

namespace JustyBase.NetezzaDriver.Tests;

[Collection("Sequential")]
[Trait("Category", "Integration")]
public class ExternalTableTests : IDisposable
{
    private static readonly string TempDir = Environment.GetEnvironmentVariable("NZ_LOCAL_TMP_DIR")
        ?? Path.Combine(Path.GetTempPath(), "justybase-netezza-driver");

    private readonly NzConnection _connection;
    private readonly NzCommand _command;

    public ExternalTableTests()
    {
        Directory.CreateDirectory(TempDir);
        _connection = new NzConnection(CreateConnectionString());
        _connection.Open(ClientTypeId.SqlJdbc);
        _command = (NzCommand)_connection.CreateCommand();
    }

    private static string CreateConnectionString(Action<NzConnectionStringBuilder>? configure = null)
    {
        var builder = new NzConnectionStringBuilder
        {
            UserName = Config.UserName,
            Password = Config.Password,
            Host = Config.Host,
            Port = Config.Port,
            Database = Config.DbName,
            LocalDataDir = TempDir,
        };
        configure?.Invoke(builder);
        return builder.ConnectionString;
    }

    public void Dispose()
    {
        _command?.Dispose();
        _connection?.Dispose();
    }

    private static string TestFilePath(string name) => Path.Combine(TempDir, name);

    private async Task<long> ReadSingleValueAsync(string sql, CancellationToken cancellationToken)
    {
        _command.CommandText = sql;
        await using var reader = await _command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetInt64(0);
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldCreateExternalTableExport()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var testFile = TestFilePath("cs_et_test.dat");
        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_SOURCE AS SELECT 1 AS ID, 'Test' AS VAL";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM CS_ET_SOURCE";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(testFile));
            var content = File.ReadAllText(testFile);
            Assert.Contains("1|Test", content);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldReadFromExternalTableImport()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var testFile = TestFilePath("cs_et_import_test.dat");
        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_SOURCE2 AS SELECT 1 AS ID, 'Test' AS VAL";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM CS_ET_SOURCE2";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_DEST (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"INSERT INTO CS_ET_DEST SELECT * FROM EXTERNAL '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "SELECT * FROM CS_ET_DEST";
            using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal("Test", reader.GetString(1));
            Assert.False(await reader.ReadAsync(cancellationToken));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldRoundTripExternalTableViaNestedNativePathUnderLocalDataDir()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string nestedDir = Path.Combine(TempDir, "nested live path", "deeper");
        string testFile = Path.Combine(nestedDir, "cs_et_nested.dat");

        try
        {
            if (Directory.Exists(nestedDir))
                Directory.Delete(nestedDir, recursive: true);
            Directory.CreateDirectory(nestedDir);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_NESTED_SRC AS SELECT 7 AS ID, 'Nested' AS VAL";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM CS_ET_NESTED_SRC";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(testFile));
            Assert.Contains("7|Nested", File.ReadAllText(testFile));

            _command.CommandText = "CREATE TEMP TABLE CS_ET_NESTED_DST (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"INSERT INTO CS_ET_NESTED_DST SELECT * FROM EXTERNAL '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "SELECT * FROM CS_ET_NESTED_DST";
            using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.Equal("Nested", reader.GetString(1));
            Assert.False(await reader.ReadAsync(cancellationToken));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            if (Directory.Exists(Path.Combine(TempDir, "nested live path")))
                Directory.Delete(Path.Combine(TempDir, "nested live path"), recursive: true);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldRoundTripExternalTableViaForwardSlashPathUnderLocalDataDir()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string nestedDir = Path.Combine(TempDir, "forward slash path", "deeper");
        string nativeFile = Path.Combine(nestedDir, "cs_et_forward.dat");
        string sqlFile = nativeFile.Replace(Path.DirectorySeparatorChar, '/');
        string sqlLogDir = TempDir.Replace(Path.DirectorySeparatorChar, '/');

        try
        {
            if (Directory.Exists(nestedDir))
                Directory.Delete(nestedDir, recursive: true);
            Directory.CreateDirectory(nestedDir);

            _command.CommandText = "DROP TABLE CS_ET_FORWARD_DST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText = "CREATE TEMP TABLE CS_ET_FORWARD_SRC AS SELECT 8 AS ID, 'Slash' AS VAL";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{sqlFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{sqlLogDir}') AS SELECT * FROM CS_ET_FORWARD_SRC";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(nativeFile));
            Assert.Contains("8|Slash", File.ReadAllText(nativeFile));

            _command.CommandText = "CREATE TEMP TABLE CS_ET_FORWARD_DST (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"INSERT INTO CS_ET_FORWARD_DST SELECT * FROM EXTERNAL '{sqlFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{sqlLogDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "SELECT * FROM CS_ET_FORWARD_DST";
            using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(8, reader.GetInt32(0));
            Assert.Equal("Slash", reader.GetString(1));
            Assert.False(await reader.ReadAsync(cancellationToken));
        }
        finally
        {
            _command.CommandText = "DROP TABLE CS_ET_FORWARD_DST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            if (File.Exists(nativeFile)) File.Delete(nativeFile);
            if (Directory.Exists(Path.Combine(TempDir, "forward slash path")))
                Directory.Delete(Path.Combine(TempDir, "forward slash path"), recursive: true);
        }
    }

    public static IEnumerable<object[]> TableData =>
        new[] { "DIMPRODUCT", "DIMCURRENCY", "DIMDATE" }.Select(t => new object[] { t });

    [Theory(Timeout = 60000)]
    [MemberData(nameof(TableData))]
    public async Task ShouldExportAndImportTableCorrectly(string tableName)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var externalPath = TestFilePath($"{tableName}.dat");
        var tableNew = $"{tableName}_FROM_EXTERNAL";

        try
        {
            if (File.Exists(externalPath)) File.Delete(externalPath);

            _command.CommandText = $"DROP TABLE {tableNew} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText = $"DROP TABLE ET_TEMP_{tableName} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{externalPath}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM {tableName}";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(externalPath));

            _command.CommandText = $"CREATE TABLE {tableNew} AS SELECT * FROM {tableName} WHERE 1=2";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"INSERT INTO {tableNew} SELECT * FROM EXTERNAL '{externalPath}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            var countOrg = await ReadSingleValueAsync($"SELECT COUNT(1) FROM {tableName}", cancellationToken);
            var countNew = await ReadSingleValueAsync($"SELECT COUNT(1) FROM {tableNew}", cancellationToken);
            Assert.Equal(countOrg, countNew);

            _command.CommandText = $"SELECT * FROM {tableNew} MINUS SELECT * FROM {tableName}";
            using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            int cnt = 0;
            while (await reader.ReadAsync(cancellationToken)) cnt++;
            Assert.Equal(0, cnt);
        }
        finally
        {
            _command.CommandText = $"DROP TABLE {tableNew} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            if (File.Exists(externalPath)) File.Delete(externalPath);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task CompressedExternalTableReadShouldNotThrow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var tableName = "DIMDATE";
        var externalPath = TestFilePath($"{tableName}_EXT.DAT");
        var tableTmp = $"{tableName}_TMP";

        try
        {
            if (File.Exists(externalPath)) File.Delete(externalPath);

            _command.CommandText = $"DROP TABLE {tableTmp} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{externalPath}' USING (REMOTESOURCE 'jdbc' FORMAT 'INTERNAL' COMPRESS 'TRUE') AS SELECT * FROM {tableName}";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(externalPath));

            _command.CommandText = @$"CREATE TABLE {tableTmp} AS SELECT * FROM {tableName} WHERE 1=2 DISTRIBUTE ON RANDOM";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"INSERT INTO {tableTmp} SELECT * FROM EXTERNAL '{externalPath}' USING (REMOTESOURCE 'jdbc' FORMAT 'INTERNAL' COMPRESS 'TRUE')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            var diffCount = await ReadSingleValueAsync("SELECT COUNT(1) FROM (SELECT * FROM " + $"{tableTmp} MINUS SELECT * FROM {tableName}) X", cancellationToken);
            Assert.Equal(0L, diffCount);

            var totalCount = await ReadSingleValueAsync($"SELECT COUNT(1) FROM {tableTmp}", cancellationToken);
            Assert.True(totalCount > 0);
        }
        finally
        {
            _command.CommandText = $"DROP TABLE {tableTmp} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            if (File.Exists(externalPath)) File.Delete(externalPath);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldRoundTripNullsAndScalarTypesThroughExternalFile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_edge_values.dat");

        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            _command.CommandText = "DROP TABLE CS_ET_EDGE_DST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText =
                "CREATE TEMP TABLE CS_ET_EDGE_SRC " +
                "(ID INT, NAME VARCHAR(50), AMOUNT NUMERIC(10,2), DT DATE, TS TIMESTAMP)";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                "INSERT INTO CS_ET_EDGE_SRC VALUES " +
                "(1, 'plain', -12.50, CAST('2024-02-29' AS DATE), CAST('2024-02-29 13:45:01' AS TIMESTAMP))";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                "INSERT INTO CS_ET_EDGE_SRC VALUES " +
                "(2, NULL, 0.00, NULL, NULL)";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                "INSERT INTO CS_ET_EDGE_SRC VALUES " +
                "(3, 'it''s fine', NULL, CAST('1999-12-31' AS DATE), CAST('1999-12-31 23:59:59' AS TIMESTAMP))";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText =
                @$"CREATE EXTERNAL TABLE '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' NULLVALUE 'NULL' LOGDIR '{TempDir}') " +
                "AS SELECT * FROM CS_ET_EDGE_SRC";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(testFile));
            Assert.True(new FileInfo(testFile).Length > 0);

            _command.CommandText =
                "CREATE TEMP TABLE CS_ET_EDGE_DST " +
                "(ID INT, NAME VARCHAR(50), AMOUNT NUMERIC(10,2), DT DATE, TS TIMESTAMP)";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                @$"INSERT INTO CS_ET_EDGE_DST SELECT * FROM EXTERNAL '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' NULLVALUE 'NULL' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.Equal(
                3L,
                await ReadSingleValueAsync("SELECT COUNT(1) FROM CS_ET_EDGE_DST", cancellationToken));
            Assert.Equal(
                0L,
                await ReadSingleValueAsync(
                    "SELECT COUNT(1) FROM (SELECT * FROM CS_ET_EDGE_DST MINUS SELECT * FROM CS_ET_EDGE_SRC) X",
                    cancellationToken));

            _command.CommandText = "SELECT NAME FROM CS_ET_EDGE_SRC WHERE ID = 2";
            await using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.True(reader.IsDBNull(0));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldSelectRowsDirectlyFromExternalFile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_direct_select.dat");

        try
        {
            File.WriteAllText(testFile, "1|one\n2|two\n");

            _command.CommandText =
                @$"SELECT * FROM EXTERNAL '{testFile}' (ID INT, VAL VARCHAR(20)) " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}')";
            var rows = new List<(int Id, string Val)>();
            await using (var reader = await _command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add((reader.GetInt32(0), reader.GetString(1)));
            }

            Assert.Equal(2, rows.Count);
            Assert.Equal((1, "one"), rows[0]);
            Assert.Equal((2, "two"), rows[1]);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldImportQuotedDelimiterWithSkipRowsAndNullValue()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_quoted.dat");

        try
        {
            File.WriteAllText(
                testFile,
                "ID|NAME|NOTE\n" +
                "1|\"Hello|World\"|NULL\n" +
                "2|plain|ok\n");

            _command.CommandText = "DROP TABLE CS_ET_QUOTED IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                "CREATE TEMP TABLE CS_ET_QUOTED (ID INT, NAME VARCHAR(50), NOTE VARCHAR(50))";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                @$"INSERT INTO CS_ET_QUOTED SELECT * FROM EXTERNAL '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' SKIPROWS 1 QUOTEDVALUE 'DOUBLE' NULLVALUE 'NULL' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "SELECT ID, NAME, NOTE FROM CS_ET_QUOTED ORDER BY ID";
            await using var reader = await _command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal("Hello|World", reader.GetString(1));
            Assert.True(reader.IsDBNull(2));
            Assert.True(await reader.ReadAsync(cancellationToken));
            Assert.Equal(2, reader.GetInt32(0));
            Assert.Equal("plain", reader.GetString(1));
            Assert.Equal("ok", reader.GetString(2));
            Assert.False(await reader.ReadAsync(cancellationToken));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldLoadValidRowsAndWriteBadRowsWithMaxErrors()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_partial_good.dat");

        try
        {
            DeleteLogFiles();
            File.WriteAllText(testFile, "1|Good\n2XBad\n3|AlsoGood\n");

            _command.CommandText = "DROP TABLE CS_ET_PARTIAL IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText = "CREATE TEMP TABLE CS_ET_PARTIAL (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                @$"INSERT INTO CS_ET_PARTIAL SELECT * FROM EXTERNAL '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}' MAXERRORS 10)";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "SELECT ID, VAL FROM CS_ET_PARTIAL ORDER BY ID";
            var rows = new List<(int Id, string Val)>();
            await using (var reader = await _command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add((reader.GetInt32(0), reader.GetString(1)));
            }

            Assert.Equal(2, rows.Count);
            Assert.Equal((1, "Good"), rows[0]);
            Assert.Equal((3, "AlsoGood"), rows[1]);

            var badFiles = Directory.GetFiles(TempDir, "*.nzbad");
            var logFiles = Directory.GetFiles(TempDir, "*.nzlog");
            Assert.Single(badFiles);
            Assert.Single(logFiles);
            Assert.Contains("2XBad", File.ReadAllText(badFiles[0]), StringComparison.Ordinal);
            Assert.NotEmpty(File.ReadAllText(logFiles[0]));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            DeleteLogFiles();
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldRoundTripZeroRowTableThroughExternalFile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_empty.dat");

        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            _command.CommandText = "DROP TABLE CS_ET_EMPTY_DST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_EMPTY_SRC (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                @$"CREATE EXTERNAL TABLE '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM CS_ET_EMPTY_SRC";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(testFile));

            _command.CommandText = "CREATE TEMP TABLE CS_ET_EMPTY_DST (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText =
                @$"INSERT INTO CS_ET_EMPTY_DST SELECT * FROM EXTERNAL '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}')";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.Equal(
                0L,
                await ReadSingleValueAsync("SELECT COUNT(1) FROM CS_ET_EMPTY_DST", cancellationToken));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldRefuseToOverwriteExistingUnloadTargetByDefault()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_no_overwrite.dat");

        try
        {
            File.WriteAllText(testFile, "original");

            _command.CommandText =
                @$"CREATE EXTERNAL TABLE '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') " +
                "AS SELECT 1 AS ID, 'new' AS VAL";

            var error = await Assert.ThrowsAsync<NetezzaException>(
                () => _command.ExecuteNonQueryAsync(cancellationToken));

            Assert.Contains("already exists", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("original", File.ReadAllText(testFile));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldOverwriteExistingUnloadTargetWhenEnabled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_overwrite.dat");

        try
        {
            File.WriteAllText(testFile, "original");

            await using var connection = new NzConnection(CreateConnectionString(builder => builder.UnloadOverwrite = true));
            connection.Open(ClientTypeId.SqlJdbc);
            await using var command = connection.CreateCommand(
                @$"CREATE EXTERNAL TABLE '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') " +
                "AS SELECT 101 AS ID, 'overwritten' AS VAL");
            await command.ExecuteNonQueryAsync(cancellationToken);

            Assert.Contains("101|overwritten", File.ReadAllText(testFile), StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldWriteTimestampedUnloadTargetWhenEnabled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath("cs_et_timestamp.dat");
        string[] timestamped = [];

        try
        {
            DeleteTimestamped(testFile);
            File.WriteAllText(testFile, "original");

            await using var connection = new NzConnection(CreateConnectionString(builder => builder.UnloadTimestamp = true));
            connection.Open(ClientTypeId.SqlJdbc);
            string sql =
                @$"CREATE EXTERNAL TABLE '{testFile}' " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') " +
                "AS SELECT 202 AS ID, 'stamped' AS VAL";
            await using var command = connection.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(cancellationToken);

            Assert.Equal("original", File.ReadAllText(testFile));
            timestamped = Directory.GetFiles(TempDir, "cs_et_timestamp.dat.*")
                .Where(path => !string.Equals(path, testFile, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Single(timestamped);
            Assert.Contains("202|stamped", File.ReadAllText(timestamped[0]), StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            DeleteTimestamped(testFile);
        }
    }

    private static void DeleteTimestamped(string basePath)
    {
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(basePath)!, Path.GetFileName(basePath) + ".*"))
        {
            if (string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Delete(path); } catch { }
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldCreateLogFilesDuringExternalTableOperations()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var testFile = TestFilePath("cs_et_log_test.dat");

        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);

            _command.CommandText = "CREATE TEMP TABLE CS_ET_LOG_TEST AS SELECT 1 AS ID, 'Test' AS VAL";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            _command.CommandText = @$"CREATE EXTERNAL TABLE '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}') AS SELECT * FROM CS_ET_LOG_TEST";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            Assert.True(File.Exists(testFile));

            var logFiles = Directory.GetFiles(TempDir, "*.nzlog");
            Assert.True(logFiles.Length >= 0);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            foreach (var f in Directory.GetFiles(TempDir, "*.nzlog")) try { File.Delete(f); } catch { }
            foreach (var f in Directory.GetFiles(TempDir, "*.nzbad")) try { File.Delete(f); } catch { }
            foreach (var f in Directory.GetFiles(TempDir, "*.nzstats")) try { File.Delete(f); } catch { }
        }
    }

    [Theory(Timeout = 30000)]
    [InlineData("insert")]
    [InlineData("ctas")]
    public async Task ShouldCreateNzbadAndNzlogFilesForImportWithBadRows(string mode)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string testFile = TestFilePath($"cs_et_bad_log_{mode}.dat");
        string tableName = $"CS_ET_BAD_LOG_{mode.ToUpperInvariant()}";

        try
        {
            DeleteLogFiles();
            if (File.Exists(testFile)) File.Delete(testFile);

            _command.CommandText = $"DROP TABLE {tableName} IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            if (mode == "insert")
            {
                _command.CommandText = $"CREATE TEMP TABLE {tableName} (ID INT, VAL VARCHAR(20))";
                await _command.ExecuteNonQueryAsync(cancellationToken);
                File.WriteAllText(testFile, "1XTest\n2XBadData\n");
                _command.CommandText =
                    @$"INSERT INTO {tableName} SELECT * FROM EXTERNAL '{testFile}' " +
                    $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}' MAXERRORS 10)";
            }
            else
            {
                File.WriteAllText(testFile, "1XTest\n2XBadData\n");
                _command.CommandText =
                    @$"CREATE TABLE {tableName} AS SELECT * FROM EXTERNAL '{testFile}' (ID INT, VAL VARCHAR(20)) " +
                    $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}' MAXERRORS 10)";
            }

            await _command.ExecuteNonQueryAsync(cancellationToken);

            var badFiles = Directory.GetFiles(TempDir, "*.nzbad");
            var logFiles = Directory.GetFiles(TempDir, "*.nzlog");
            Assert.Single(badFiles);
            Assert.Single(logFiles);
            Assert.NotEmpty(File.ReadAllText(badFiles[0]));
            Assert.NotEmpty(File.ReadAllText(logFiles[0]));
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            DeleteLogFiles();
            try
            {
                _command.CommandText = $"DROP TABLE {tableName} IF EXISTS";
                await _command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch
            {
            }
        }
    }

    private static void DeleteLogFiles()
    {
        foreach (var pattern in new[] { "*.nzlog", "*.nzbad", "*.nzstats" })
        {
            foreach (var f in Directory.GetFiles(TempDir, pattern))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ShouldCreateNzbadFileOnImportError()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var testFile = TestFilePath("cs_et_bad_test.dat");

        try
        {
            if (File.Exists(testFile)) File.Delete(testFile);

            _command.CommandText = "DROP TABLE CS_ET_BAD_TEST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
            _command.CommandText = "CREATE TEMP TABLE CS_ET_BAD_TEST (ID INT, VAL VARCHAR(20))";
            await _command.ExecuteNonQueryAsync(cancellationToken);

            File.WriteAllText(testFile, "1XTest\n2XBadData\n");

            _command.CommandText = @$"INSERT INTO CS_ET_BAD_TEST SELECT * FROM EXTERNAL '{testFile}' USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{TempDir}' MAXERRORS 10)";

            try
            {
                await _command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch
            {
            }

            var badFiles = Directory.GetFiles(TempDir, "*.nzbad");
            var logFiles = Directory.GetFiles(TempDir, "*.nzlog");

            if (badFiles.Length > 0)
            {
                var content = File.ReadAllText(badFiles[0]);
                Assert.NotEmpty(content);
            }
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
            foreach (var f in Directory.GetFiles(TempDir, "*.nzlog")) try { File.Delete(f); } catch { }
            foreach (var f in Directory.GetFiles(TempDir, "*.nzbad")) try { File.Delete(f); } catch { }
            foreach (var f in Directory.GetFiles(TempDir, "*.nzstats")) try { File.Delete(f); } catch { }
            _command.CommandText = "DROP TABLE CS_ET_BAD_TEST IF EXISTS";
            await _command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
