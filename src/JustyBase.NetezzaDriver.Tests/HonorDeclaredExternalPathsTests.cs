using JustyBase.NetezzaDriver.TestSupport;
using System.Buffers.Binary;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Opt-in compatibility mode for external-table files:
/// HonorDeclaredExternalPaths=true honors literal paths and LOGDIR declared in
/// the current statement while keeping the statement/direction gate and all
/// file validation safeguards. The default false behavior is unchanged.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HonorDeclaredExternalPathsTests
{
    private const int StartupQueries = 7;

    // ----- default mode stays strict -----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultMode_LoadRefusalsRemainUnchanged(bool withLocalDataDir)
    {
        string root = NewTempDir();
        string outside = NewTempDir();
        try
        {
            string file = Path.Combine(outside, "outside.dat");
            File.WriteAllText(file, "OUTSIDE-SECRET-DATA");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' USING (REMOTESOURCE 'jdbc')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("outside.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(file)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: withLocalDataDir ? root : null);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains(
                withLocalDataDir ? "outside the configured LocalDataDir" : "LocalDataDir is not configured",
                error.Message,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OUTSIDE-SECRET-DATA",
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
            using var followUp = connection.CreateCommand("SELECT 1");
            var reuseError = Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
            Assert.Contains("reconnect is required", reuseError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    // ----- data transfers honor literal SQL paths outside LocalDataDir -----

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HonorTrue_LoadOutsideLocalDataDirOrWithoutIt_IsAllowed(
        bool withUnrelatedLocalDataDir,
        bool asyncCommand)
    {
        string root = NewTempDir();
        string sourceDir = NewTempDir();
        try
        {
            string file = Path.Combine(sourceDir, "load_outside.dat");
            byte[] content = Encoding.UTF8.GetBytes("HONOR-LOAD-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(file, content);
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc' DELIMITER '|')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("load_outside.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(
                        BackendTestMessages.ExternalTableLoadRequest(file, blockSize: 4096),
                        BackendTestMessages.Success("INSERT 0 1"))
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: withUnrelatedLocalDataDir ? root : null,
                honorDeclaredExternalPaths: true);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            byte[] expected = ExpectedLoadTransfer(content);
            byte[] captured = await capture.WaitForSequenceAsync(expected);
            Assert.True(captured.Length >= expected.Length);
            if (withUnrelatedLocalDataDir)
                Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(sourceDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HonorTrue_UnloadOutsideLocalDataDirOrWithoutIt_IsAllowed(
        bool withUnrelatedLocalDataDir,
        bool asyncCommand)
    {
        string root = NewTempDir();
        string targetDir = NewTempDir();
        try
        {
            string file = Path.Combine(targetDir, "unload_outside.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                "USING (REMOTESOURCE 'jdbc') AS SELECT 1";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableUnloadRequest(file),
                BackendTestMessages.ExternalTableUnloadData(
                    Encoding.UTF8.GetBytes("hello "),
                    Encoding.UTF8.GetBytes("world")),
                BackendTestMessages.Success("CREATE EXTERNAL TABLE"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("unload_outside.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: withUnrelatedLocalDataDir ? root : null,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.True(File.Exists(file));
            Assert.Equal("hello world", File.ReadAllText(file));
            if (withUnrelatedLocalDataDir)
                Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(targetDir, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_LoadPathNotDeclaredInStatement_IsStillRefused()
    {
        string root = NewTempDir();
        try
        {
            string declared = Path.Combine(root, "declared.dat");
            string other = Path.Combine(root, "other.dat");
            File.WriteAllText(declared, "DECLARED");
            File.WriteAllText(other, "OTHER-SECRET-DATA");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{declared}' USING (REMOTESOURCE 'jdbc')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("declared.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(other)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("which the current statement did not name", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OTHER-SECRET-DATA",
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_UnloadPathNotDeclaredInStatement_IsStillRefused()
    {
        string root = NewTempDir();
        try
        {
            string declared = Path.Combine(root, "declared.dat");
            string other = Path.Combine(root, "other.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{declared}' USING (REMOTESOURCE 'jdbc') AS SELECT 1";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("declared.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableUnloadRequest(other)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("which the current statement did not name as an unload target", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- LOGDIR: destination and matching -----

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HonorTrue_LogWritesToDeclaredLogDirNotLocalDataDir(
        bool withLocalDataDir,
        bool asyncCommand)
    {
        string root = NewTempDir();
        string logDir = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{logDir}')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    logDir,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("log-data\n")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: withLocalDataDir ? root : null,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            string written = Path.Combine(logDir, "job.nzlog");
            Assert.True(File.Exists(written));
            Assert.Equal("log-data\n", File.ReadAllText(written));
            if (withLocalDataDir)
                Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_DifferentStatementsOnOneConnection_UseTheirOwnLogDirs()
    {
        string root = NewTempDir();
        string firstLogDir = NewTempDir();
        string secondLogDir = NewTempDir();
        try
        {
            string firstSql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{Path.Combine(root, "first_source.dat")}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{firstLogDir}')";
            string secondSql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{Path.Combine(root, "second_source.dat")}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{secondLogDir}')";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) =>
                    query.Contains("first_source.dat", StringComparison.Ordinal)
                        ? BackendTestMessages.Concat(
                            BackendTestMessages.ExternalTableFileTransferLog(
                                firstLogDir,
                                "first_job",
                                1,
                                Encoding.UTF8.GetBytes("first")),
                            BackendTestMessages.Success("INSERT 0 1"))
                        : query.Contains("second_source.dat", StringComparison.Ordinal)
                            ? BackendTestMessages.Concat(
                                BackendTestMessages.ExternalTableFileTransferLog(
                                    secondLogDir,
                                    "second_job",
                                    1,
                                    Encoding.UTF8.GetBytes("second")),
                                BackendTestMessages.Success("INSERT 0 1"))
                            : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: root,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using (var first = connection.CreateCommand(firstSql))
                first.ExecuteNonQuery();
            using (var second = connection.CreateCommand(secondSql))
                second.ExecuteNonQuery();

            Assert.Equal("first", File.ReadAllText(Path.Combine(firstLogDir, "first_job.nzlog")));
            Assert.Equal("second", File.ReadAllText(Path.Combine(secondLogDir, "second_job.nzlog")));
            Assert.False(File.Exists(Path.Combine(firstLogDir, "second_job.nzlog")));
            Assert.False(File.Exists(Path.Combine(secondLogDir, "first_job.nzlog")));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(firstLogDir, recursive: true);
            Directory.Delete(secondLogDir, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_SelectsMatchingDeclaredLogDirAmongSeveral()
    {
        string root = NewTempDir();
        string firstLogDir = NewTempDir();
        string secondLogDir = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{firstLogDir}' LOGDIR '{secondLogDir}')";
            string serverLogDir = secondLogDir + Path.DirectorySeparatorChar;
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    serverLogDir,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("second-dir")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            command.ExecuteNonQuery();

            Assert.Equal("second-dir", File.ReadAllText(Path.Combine(secondLogDir, "job.nzlog")));
            Assert.Empty(Directory.GetFileSystemEntries(firstLogDir));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(firstLogDir, recursive: true);
            Directory.Delete(secondLogDir, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_LogDirMismatch_IsRefusedAndFaultsConnection()
    {
        string root = NewTempDir();
        string declaredLogDir = NewTempDir();
        string otherLogDir = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{declaredLogDir}')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    otherLogDir,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("evil")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("did not declare in LOGDIR", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(declaredLogDir));
            Assert.Empty(Directory.GetFileSystemEntries(otherLogDir));
            using var followUp = connection.CreateCommand("SELECT 1");
            var reuseError = Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
            Assert.Contains("reconnect is required", reuseError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(declaredLogDir, recursive: true);
            Directory.Delete(otherLogDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HonorTrue_LogWithoutDeclaredLogDir_IsIgnoredWithoutWritingOrFaulting(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc')";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("data")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) =>
                    query.Contains("source.dat", StringComparison.Ordinal) ? response
                    : query.Contains("SELECT 1", StringComparison.Ordinal) ? BackendTestMessages.Success("SELECT 1")
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: root,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            if (asyncCommand)
                await followUp.ExecuteNonQueryAsync();
            else
                followUp.ExecuteNonQuery();
            Assert.Contains(server.Queries, query => query.Contains("SELECT 1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- kill switch still has priority -----

    [Theory]
    [InlineData("l")]
    [InlineData("u")]
    [InlineData("e")]
    public async Task HonorTrue_KillSwitchStillRefusesEveryTransfer(string kind)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "probe.dat");
            string sql = kind switch
            {
                "l" =>
                    $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                    $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')",
                "u" =>
                    $"CREATE EXTERNAL TABLE '{file}' " +
                    $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1",
                "e" =>
                    $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                    $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')",
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            byte[] transfer = TransferFrame(kind, file, root);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("probe.dat", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: root,
                honorDeclaredExternalPaths: true,
                externalTableTransfers: false);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("transfers are disabled (ExternalTableTransfers=false)", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- log validation and limits remain in force -----

    [Theory]
    [InlineData("../escape", 1)]
    [InlineData("sub/file", 1)]
    [InlineData("sub\\file", 1)]
    [InlineData("name:stream", 1)]
    [InlineData("job", 0)]
    [InlineData("job", 4)]
    public async Task HonorTrue_InvalidLogNameOrType_IsStillRefused(string logName, int logType)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] log = BackendTestMessages.ExternalTableFileTransferLog(
                root,
                logName,
                logType,
                Encoding.UTF8.GetBytes("data"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.True(
                error.Message.Contains("invalid external-table log file name", StringComparison.Ordinal)
                || error.Message.Contains("unknown external-table log type", StringComparison.Ordinal),
                error.Message);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_RepeatedLogTransfer_IsStillRefused()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] log = BackendTestMessages.ExternalTableFileTransferLog(
                root,
                "job",
                1,
                Encoding.UTF8.GetBytes("data"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(log, log)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("repeated the log file transfer", error.Message, StringComparison.Ordinal);
            Assert.Single(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_MoreThanThreeLogFiles_IsStillRefused()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] Log(string name, int type) => BackendTestMessages.ExternalTableFileTransferLog(
                root,
                name,
                type,
                Encoding.UTF8.GetBytes(name));
            byte[] response = BackendTestMessages.Concat(
                Log("one", 1), Log("two", 2), Log("three", 3), Log("four", 1),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("maximum of 3", error.Message, StringComparison.Ordinal);
            Assert.Equal(3, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HonorTrue_ExistingLogsArePreservedAcrossStatements()
    {
        string root = NewTempDir();
        try
        {
            string existing = Path.Combine(root, "job.nzlog");
            File.WriteAllText(existing, "original");
            string firstSql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{Path.Combine(root, "first.dat")}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            string secondSql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{Path.Combine(root, "second.dat")}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] Log(string payload) => BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes(payload)),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) =>
                    query.Contains("first.dat", StringComparison.Ordinal) ? Log("first-new")
                    : query.Contains("second.dat", StringComparison.Ordinal) ? Log("second-new")
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using (var first = connection.CreateCommand(firstSql))
                first.ExecuteNonQuery();
            using (var second = connection.CreateCommand(secondSql))
                second.ExecuteNonQuery();

            Assert.Equal("original", File.ReadAllText(existing));
            Assert.Equal("first-new", File.ReadAllText(existing + ".2"));
            Assert.Equal("second-new", File.ReadAllText(existing + ".3"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- device paths and absent directories -----

    [Fact]
    public async Task HonorTrue_DevicePath_IsStillRefused()
    {
        string root = NewTempDir();
        try
        {
            const string devicePath = @"\\?\C:\Windows\win.ini";
            string sql =
                $"CREATE EXTERNAL TABLE '{devicePath}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("CREATE EXTERNAL TABLE", StringComparison.OrdinalIgnoreCase)
                    ? BackendTestMessages.ExternalTableUnloadRequest(devicePath)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("device paths are not allowed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("load")]
    [InlineData("unload")]
    [InlineData("log")]
    public async Task HonorTrue_MissingDirectory_IsReportedClearlyAndNotCreated(string scenario)
    {
        string root = NewTempDir();
        try
        {
            string missing = Path.Combine(root, "missing");
            string file = Path.Combine(missing, "target.dat");
            string sql;
            byte[] response;
            switch (scenario)
            {
                case "load":
                    sql =
                        $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                        $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
                    response = BackendTestMessages.ExternalTableLoadRequest(file);
                    break;
                case "unload":
                    sql =
                        $"CREATE EXTERNAL TABLE '{file}' " +
                        $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
                    response = BackendTestMessages.ExternalTableUnloadRequest(file);
                    break;
                case "log":
                    sql =
                        $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{Path.Combine(root, "source.dat")}' " +
                        $"USING (REMOTESOURCE 'jdbc' LOGDIR '{missing}')";
                    response = BackendTestMessages.Concat(
                        BackendTestMessages.ExternalTableFileTransferLog(
                            missing,
                            "job",
                            1,
                            Encoding.UTF8.GetBytes("data")),
                        BackendTestMessages.Success("INSERT 0 1"));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }

            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    || query.Contains("source.dat", StringComparison.Ordinal)
                        ? response
                        : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                honorDeclaredExternalPaths: true);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("does not exist", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("does not create directories", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(missing));
            using var followUp = connection.CreateCommand("SELECT 1");
            Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- pool key separation -----

    [Fact]
    public async Task HonorTrueAndDefault_DoNotShareTransparentPoolSessions()
    {
        await using var server = Start();
        string secureConnectionString = BuildConnectionString(server.Port, pooling: true);
        string compatibilityConnectionString = BuildConnectionString(
            server.Port,
            honorDeclaredExternalPaths: true,
            pooling: true);

        using (var compatibility = new NzConnection(compatibilityConnectionString))
            compatibility.Open();
        using (var secure = new NzConnection(secureConnectionString))
            secure.Open();

        Assert.True(
            server.Queries.Count >= StartupQueries * 2,
            $"Expected separate startup sequences for distinct pool keys, observed {server.Queries.Count} queries.");

        using var secureCleanup = new NzConnection(secureConnectionString);
        NzConnection.ClearPool(secureCleanup);
        using var compatibilityCleanup = new NzConnection(compatibilityConnectionString);
        NzConnection.ClearPool(compatibilityCleanup);
    }

    // ----- helpers -----

    private static NzReplayServer Start(NzReplayOptions? options = null)
        => NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);

    private static NzConnection CreateConnection(
        int port,
        string? localDataDir = null,
        bool honorDeclaredExternalPaths = false,
        bool externalTableTransfers = true,
        bool pooling = false)
    {
        return new NzConnection(
            BuildConnectionString(
                port,
                localDataDir,
                honorDeclaredExternalPaths,
                externalTableTransfers,
                pooling))
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
    }

    private static string BuildConnectionString(
        int port,
        string? localDataDir = null,
        bool honorDeclaredExternalPaths = false,
        bool externalTableTransfers = true,
        bool pooling = false)
    {
        var builder = new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            SecurityLevel = SecurityLevelCode.OnlyUnsecuredSession,
            Pooling = pooling,
            ExternalTableTransfers = externalTableTransfers,
            HonorDeclaredExternalPaths = honorDeclaredExternalPaths,
        };
        if (localDataDir is not null)
            builder.LocalDataDir = localDataDir;
        return builder.ConnectionString;
    }

    private static byte[] TransferFrame(string kind, string file, string logDir)
        => kind switch
        {
            "u" => BackendTestMessages.ExternalTableUnloadRequest(file),
            "l" => BackendTestMessages.ExternalTableLoadRequest(file),
            "e" => BackendTestMessages.ExternalTableFileTransferLog(
                logDir,
                "job",
                1,
                Encoding.UTF8.GetBytes("evil")),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    private static byte[] ExpectedLoadTransfer(byte[] payload, int blockSize = 4096)
    {
        using var expected = new MemoryStream();
        Span<byte> int32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(int32, 1);
        expected.Write(int32);

        int offset = 0;
        while (offset < payload.Length)
        {
            int chunkLength = Math.Min(blockSize, payload.Length - offset);
            BinaryPrimitives.WriteInt32BigEndian(int32, Core.EXTAB_SOCK_DATA);
            expected.Write(int32);
            BinaryPrimitives.WriteInt32BigEndian(int32, chunkLength);
            expected.Write(int32);
            expected.Write(payload, offset, chunkLength);
            offset += chunkLength;
        }

        BinaryPrimitives.WriteInt32BigEndian(int32, Core.EXTAB_SOCK_DONE);
        expected.Write(int32);
        return expected.ToArray();
    }

    private static string NewTempDir()
    {
        string dir = Path.Combine(
            Path.GetTempPath(),
            "nz-honor-paths-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class ClientByteCapture
    {
        private readonly object _gate = new();
        private readonly List<byte> _bytes = [];

        public void OnData(byte[] chunk)
        {
            lock (_gate)
            {
                _bytes.AddRange(chunk);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _bytes.Clear();
            }
        }

        public byte[] Snapshot()
        {
            lock (_gate)
            {
                return _bytes.ToArray();
            }
        }

        public async Task<byte[]> WaitForSequenceAsync(byte[] sequence, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                byte[] snapshot = Snapshot();
                if (snapshot.AsSpan().IndexOf(sequence) >= 0)
                    return snapshot;

                if (Environment.TickCount64 >= deadline)
                {
                    throw new Xunit.Sdk.XunitException(
                        $"Timed out waiting for {sequence.Length} client transfer bytes; " +
                        $"captured {snapshot.Length} bytes: {Convert.ToHexString(snapshot)}");
                }

                await Task.Delay(15);
            }
        }
    }
}
