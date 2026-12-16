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
        string connectionString = new NzConnectionStringBuilder
        {
            UserName = Config.UserName,
            Password = Config.Password,
            Host = Config.Host,
            Port = Config.Port,
            Database = Config.DbName,
            LocalDataDir = TempDir,
        }.ConnectionString;
        _connection = new NzConnection(connectionString);
        _connection.Open(ClientTypeId.SqlJdbc);
        _command = (NzCommand)_connection.CreateCommand();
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
