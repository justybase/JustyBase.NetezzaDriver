using JustyBase.NetezzaDriver.TestSupport;
using System.Buffers.Binary;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// End-to-end protocol tests for the external-table transfer gate: a server
/// may request a local file transfer only for a statement that names an
/// EXTERNAL table with REMOTESOURCE and only with a matching literal path,
/// with LocalDataDir configured (or a validated Windows named pipe). Every
/// refusal faults the connection so it is not pooled or reused.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ExternalTransferSecurityTests
{
    private const int StartupQueries = 7;

    // ----- refusals during Open (server-controlled answer to internal query) -----

    [Theory]
    [InlineData("u", false)]
    [InlineData("l", false)]
    [InlineData("U", false)]
    [InlineData("e", false)]
    [InlineData("u", true)]
    [InlineData("e", true)]
    public async Task ServerTransferDuringOpen_IsRefused(string kind, bool asyncOpen)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "probe.dat");
            string logDir = root;
            byte[] transfer = TransferFrame(kind, file, logDir);
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.StartsWith("select version", StringComparison.OrdinalIgnoreCase)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            if (asyncOpen)
            {
                var error = await Assert.ThrowsAsync<NetezzaException>(
                    () => connection.OpenAsync());
                Assert.Contains(
                    "Refusing a server-requested external-table file transfer",
                    error.Message,
                    StringComparison.Ordinal);
            }
            else
            {
                var error = Assert.Throws<NetezzaException>(() => connection.Open());
                Assert.Contains(
                    "Refusing a server-requested external-table file transfer",
                    error.Message,
                    StringComparison.Ordinal);
            }

            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- refusals on ordinary statements -----

    [Theory]
    [InlineData("u", false)]
    [InlineData("l", false)]
    [InlineData("U", false)]
    [InlineData("e", false)]
    [InlineData("u", true)]
    [InlineData("l", true)]
    [InlineData("U", true)]
    [InlineData("e", true)]
    public async Task TransferOnUnrelatedStatement_IsRefusedAndFaultsConnection(string kind, bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string marker = "/* SECURITY_PROBE_" + Guid.NewGuid().ToString("N") + " */";
            string file = Path.Combine(root, "probe.dat");
            byte[] transfer = TransferFrame(kind, file, root);
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains(marker, StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand("SELECT 1 " + marker);
            NetezzaException error;
            if (asyncCommand)
            {
                error = await Assert.ThrowsAsync<NetezzaException>(
                    () => command.ExecuteNonQueryAsync());
            }
            else
            {
                error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());
            }

            Assert.Contains(
                "Refusing a server-requested external-table file transfer",
                error.Message,
                StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));

            using var followUp = connection.CreateCommand("SELECT 1");
            var reuseError = Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
            Assert.Contains("reconnect is required", reuseError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("l")]
    [InlineData("u")]
    [InlineData("U")]
    [InlineData("e")]
    public async Task KillSwitch_RefusesEveryTransferForAnOtherwiseAllowedStatement(string kind)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] transfer = TransferFrame(kind, file, root);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: root,
                externalTableTransfers: false);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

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

    [Fact]
    public async Task RefusedTransfer_IsNotReturnedToThePool()
    {
        string root = NewTempDir();
        NzConnection.ClearAllPools();
        try
        {
            string file = Path.Combine(root, "probe.dat");
            byte[] transfer = TransferFrame("l", file, root);
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("POOL_PROBE", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            string connectionString = BuildConnectionString(
                server.Port,
                localDataDir: root,
                pooling: true);

            using (var first = new NzConnection(connectionString))
            {
                first.Open();
                using var command = first.CreateCommand("SELECT 1 /* POOL_PROBE */");
                Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());
            }

            Assert.Equal(StartupQueries + 1, server.Queries.Count);

            using (var second = new NzConnection(connectionString))
            {
                second.Open();
            }

            Assert.Equal(StartupQueries * 2 + 1, server.Queries.Count);
        }
        finally
        {
            NzConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NamedPipeWithoutLocalDataDir_IsAcceptedOnWindowsOnly()
    {
        using var connection = new NzConnection(
            "Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p");
        const string pipePath = @"\\.\pipe\JDE_ext_tests";
        if (OperatingSystem.IsWindows())
            Assert.Equal(pipePath, connection.ResolveLocalFilePath(pipePath));
        else
            Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(pipePath));
    }

    [Theory]
    [InlineData("l")]
    [InlineData("e")]
    public async Task StatementWithoutRemoteSource_IsRefused(string kind)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql;
            if (kind == "l")
            {
                File.WriteAllText(file, "LOCAL-SECRET-DATA");
                sql = $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}'";
            }
            else
            {
                sql =
                    $"CREATE EXTERNAL TABLE '{file}' USING (LOGDIR '{root}') AS SELECT 1";
            }

            byte[] transfer = TransferFrame(kind, file, root);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains(
                "did not name an EXTERNAL table with REMOTESOURCE",
                error.Message,
                StringComparison.Ordinal);
            if (kind == "l")
                Assert.Equal("LOCAL-SECRET-DATA", File.ReadAllText(file));
            Assert.Empty(Directory.GetFiles(root, "*.nzlog"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TransferWithPathInCommentOnly_IsRefused()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            File.WriteAllText(file, "LOCAL-SECRET-DATA");
            string sql =
                $"SELECT * FROM EXTERNAL 'other.dat' -- REMOTESOURCE 'jdbc' '{file}'\n" +
                "USING (DELIMITER '|')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("other.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(file)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains(
                "did not name an EXTERNAL table with REMOTESOURCE",
                error.Message,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "LOCAL-SECRET-DATA",
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- path, LocalDataDir and log validation -----

    [Fact]
    public async Task LoadPathNotNamedByStatement_IsRefusedBeforeOpening()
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
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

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
    public async Task LoadPathOutsideLocalDataDir_IsRefusedEvenWhenNamedByStatement()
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
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("outside the configured LocalDataDir", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OUTSIDE-SECRET-DATA",
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task LoadWithoutLocalDataDir_IsRefusedEvenForNamedPath()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            File.WriteAllText(file, "LOCAL-SECRET-DATA");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' USING (REMOTESOURCE 'jdbc')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(file)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("LocalDataDir is not configured", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "LOCAL-SECRET-DATA",
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"\\.\C:\Windows\win.ini")]
    [InlineData(@"\\?\C:\Windows\win.ini")]
    [InlineData("//./C:/Windows/win.ini")]
    [InlineData("//?/C:/Windows/win.ini")]
    public async Task UnloadDevicePath_IsRefusedEvenWhenNamedByStatement(string devicePath)
    {
        string root = NewTempDir();
        try
        {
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
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("device paths are not allowed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnloadDataWithoutRequest_IsRefused()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] data = BackendTestMessages.ExternalTableUnloadData(Encoding.UTF8.GetBytes("evil"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? data
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains(
                "unload data block arrived without a matching unload request",
                error.Message,
                StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LogDirectoryMismatch_IsRefusedAndFaultsConnection()
    {
        string root = NewTempDir();
        string serverDir = "C:\\server\\declared";
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{serverDir}')";
            byte[] log = BackendTestMessages.ExternalTableFileTransferLog(
                "C:\\server\\other",
                "job",
                1,
                Encoding.UTF8.GetBytes("logdata"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("did not declare in LOGDIR", error.Message, StringComparison.Ordinal);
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
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..\\evil")]
    [InlineData("../evil")]
    [InlineData("sub/evil")]
    [InlineData("sub\\evil")]
    [InlineData("..")]
    [InlineData("a..b")]
    [InlineData("name:stream")]
    [InlineData("bad\nname")]
    [InlineData("bad\rname")]
    [InlineData("bad\tname")]
    [InlineData("bad\u0001name")]
    public async Task InvalidLogFileName_IsRefused(string logName)
    {
        string root = NewTempDir();
        string declaredDir = "C:\\logs";
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{declaredDir}')";
            byte[] log = BackendTestMessages.ExternalTableFileTransferLog(
                declaredDir,
                logName,
                1,
                Encoding.UTF8.GetBytes("logdata"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("invalid external-table log file name", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(-1)]
    public async Task InvalidLogType_IsRefused(int logType)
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
                logType,
                Encoding.UTF8.GetBytes("logdata"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("unknown external-table log type", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LogWithoutLocalDataDir_IsRefused()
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
                Encoding.UTF8.GetBytes("logdata"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("LocalDataDir is not configured", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- positive transfers: matching statement and path -----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingLoad_StreamsFileToServer(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "load_probe.dat");
            byte[] content = Encoding.UTF8.GetBytes("L-FILE-CONTENT-ONLY-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(file, content);
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc' DELIMITER '|')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("load_probe.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(
                        BackendTestMessages.ExternalTableLoadRequest(file, blockSize: 4096),
                        BackendTestMessages.Success("INSERT 0 1"))
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            byte[] expected = ExpectedLoadTransfer(content);
            byte[] captured = await capture.WaitForSequenceAsync(expected);
            Assert.Contains("load_probe.dat", server.Queries[^1], StringComparison.Ordinal);
            Assert.True(captured.Length >= expected.Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoDistinctLoadPathsInOneStatement_AreBothStreamed(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string firstFile = Path.Combine(root, "first.csv");
            string secondFile = Path.Combine(root, "second.csv");
            byte[] firstContent = Encoding.UTF8.GetBytes("FIRST-CONTENT-" + Guid.NewGuid().ToString("N"));
            byte[] secondContent = Encoding.UTF8.GetBytes("SECOND-CONTENT-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(firstFile, firstContent);
            File.WriteAllBytes(secondFile, secondContent);
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{firstFile}' USING (REMOTESOURCE 'jdbc') " +
                $"UNION ALL SELECT * FROM EXTERNAL '{secondFile}' USING (REMOTESOURCE 'jdbc')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) =>
                    query.Contains("first.csv", StringComparison.Ordinal)
                        && query.Contains("second.csv", StringComparison.Ordinal)
                        ? BackendTestMessages.Concat(
                            BackendTestMessages.ExternalTableLoadRequest(firstFile, blockSize: 4096),
                            BackendTestMessages.ExternalTableLoadRequest(secondFile, blockSize: 4096),
                            BackendTestMessages.Success("INSERT 0 2"))
                        : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            byte[] captured = await capture.WaitForSequenceAsync(ExpectedLoadTransfer(secondContent));
            Assert.Contains("FIRST-CONTENT-", Encoding.UTF8.GetString(captured), StringComparison.Ordinal);
            Assert.Contains("SECOND-CONTENT-", Encoding.UTF8.GetString(captured), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadRequestForMissingFile_FailsAndFaultsConnection(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "missing_load.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc' DELIMITER '|')";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("missing_load.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(file, blockSize: 4096)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("Error opening file", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            var reuseError = Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
            Assert.Contains("reconnect is required", reuseError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, 4, 0)]
    [InlineData(false, 4, 8)]
    [InlineData(true, 4, 10)]
    [InlineData(true, 4096, 5000)]
    public async Task LoadStreamsFileInBlocksMatchingTheRequestedBlockSize(
        bool asyncCommand, int blockSize, int fileSize)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "blocks.dat");
            byte[] content = new byte[fileSize];
            for (int index = 0; index < content.Length; index++)
                content[index] = (byte)(index * 31);
            File.WriteAllBytes(file, content);
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc' DELIMITER '|')";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("blocks.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(
                        BackendTestMessages.ExternalTableLoadRequest(file, blockSize: blockSize),
                        BackendTestMessages.Success("INSERT 0 1"))
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            byte[] expected = ExpectedLoadTransfer(content, blockSize);
            byte[] captured = await capture.WaitForSequenceAsync(expected);
            Assert.True(captured.Length >= expected.Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OverlongLogFileName_IsRefused()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            string overlongName = new('a', 33 * 1024);
            byte[] log = BackendTestMessages.ExternalTableFileTransferLog(
                root,
                overlongName,
                1,
                Encoding.UTF8.GetBytes("data"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("longer than 32768 bytes", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnloadErrorDuringTransfer_CleansUpCreatedFileAndFaultsConnection(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "failed_unload.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableUnloadRequest(file),
                BackendTestMessages.ExternalTableUnloadError("synthetic unload failure", "TARGET"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("failed_unload.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("Unload error: synthetic unload failure", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(file));
            Assert.Empty(Directory.GetFileSystemEntries(root));
            using var followUp = connection.CreateCommand("SELECT 1");
            var reuseError = Assert.Throws<NetezzaException>(() => followUp.ExecuteNonQuery());
            Assert.Contains("reconnect is required", reuseError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingUnload_WritesFileInsideLocalDataDir(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "unload_probe.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableUnloadRequest(file),
                BackendTestMessages.ExternalTableUnloadData(
                    Encoding.UTF8.GetBytes("hello "),
                    Encoding.UTF8.GetBytes("world")),
                BackendTestMessages.Success("CREATE EXTERNAL TABLE"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("unload_probe.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.True(File.Exists(file));
            Assert.Equal("hello world", File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingLogTransfer_WritesInsideLocalDataDirNotServerLogDir(bool asyncCommand)
    {
        string root = NewTempDir();
        string serverDir = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{serverDir}')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    serverDir,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("line-one\n"),
                    Encoding.UTF8.GetBytes("line-two\n")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            string localLog = Path.Combine(root, "job.nzlog");
            Assert.True(File.Exists(localLog));
            Assert.Equal("line-one\nline-two\n", File.ReadAllText(localLog));
            Assert.False(File.Exists(Path.Combine(serverDir, "job.nzlog")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(serverDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(1, ".nzlog")]
    [InlineData(2, ".nzbad")]
    [InlineData(3, ".nzstats")]
    public async Task LogTypes_MapToExpectedExtensions(int logType, string extension)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "job",
                    logType,
                    Encoding.UTF8.GetBytes("data")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            command.ExecuteNonQuery();

            string localLog = Path.Combine(root, "job" + extension);
            Assert.True(File.Exists(localLog));
            Assert.Equal("data", File.ReadAllText(localLog));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportAllowsBothLogAndBadFilesForOneStatement(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"CREATE TABLE TARGET AS SELECT * FROM EXTERNAL '{file}' (ID INT) " +
                $"USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR '{root}' MAXERRORS 10)";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "import_job",
                    1,
                    Encoding.UTF8.GetBytes("log-data")),
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "import_job",
                    2,
                    Encoding.UTF8.GetBytes("bad-data")),
                BackendTestMessages.Success("CREATE TABLE"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.Equal("log-data", File.ReadAllText(Path.Combine(root, "import_job.nzlog")));
            Assert.Equal("bad-data", File.ReadAllText(Path.Combine(root, "import_job.nzbad")));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogTransferForExportStatement_IsAcceptedWhenLogDirDeclared(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("data")),
                BackendTestMessages.Success("CREATE EXTERNAL TABLE"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.Equal("data", File.ReadAllText(Path.Combine(root, "job.nzlog")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExistingLogFile_IsPreservedAndFreshSuffixIsUsed()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string existing = Path.Combine(root, "job.nzlog");
            File.WriteAllText(existing, "original");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    root,
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("new")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? log
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            command.ExecuteNonQuery();

            Assert.Equal("original", File.ReadAllText(existing));
            Assert.Equal("new", File.ReadAllText(existing + ".2"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogTransferWithoutDeclaredLogDir_IsIgnoredWithoutWritingOrFaulting(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc')";
            byte[] log = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    "C:\\server\\opposite\\dir",
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("data")),
                BackendTestMessages.Success("INSERT 0 1"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) =>
                    query.Contains("source.dat", StringComparison.Ordinal) ? log
                    : query.Contains("SELECT 1", StringComparison.Ordinal) ? BackendTestMessages.Success("SELECT 1")
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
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
            Assert.Contains(server.Queries, q => q.Contains("SELECT 1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaderErrorAfterUnloadRequest_CleansUpFileAndHandle(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' USING (REMOTESOURCE 'jdbc') AS SELECT 1";
            byte[] request = BackendTestMessages.ExternalTableUnloadRequest(file);
            byte[] twice = BackendTestMessages.Concat(request, request);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? twice
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(async () => await command.ExecuteReaderAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteReader());

            Assert.Contains("already open", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(file));
            Assert.Empty(Directory.GetFileSystemEntries(root));
            // The handle must already be closed even though the connection
            // has not been closed.
            File.WriteAllText(file, "probe");
            File.Delete(file);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MalformedCreateExternalTableJoinUsing_DoesNotAuthorizeTransfer()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE t AS SELECT a FROM x JOIN y " +
                $"USING (REMOTESOURCE 'jdbc' DATAOBJECT('{file.Replace("'", "''", StringComparison.Ordinal)}'))";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("CREATE EXTERNAL TABLE t", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableUnloadRequest(file)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("did not name an EXTERNAL table with REMOTESOURCE", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- direction, replay and cleanup of accepted transfers -----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnloadStatement_RefusesLoadFromTheSamePath(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            const string secret = "LOCAL-TOP-SECRET-DATA";
            File.WriteAllText(file, secret);
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(file, blockSize: 4096)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("as a load source", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                secret,
                Encoding.UTF8.GetString(capture.Snapshot()),
                StringComparison.Ordinal);
            Assert.Equal(secret, File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadStatement_RefusesUnloadToTheSamePath(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "source.dat");
            const string content = "LOCAL-SOURCE-DATA";
            File.WriteAllText(file, content);
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc')";
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableUnloadRequest(file)
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("as an unload target", error.Message, StringComparison.Ordinal);
            Assert.Equal(content, File.ReadAllText(file));
            Assert.Single(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameLoadPathRequestedTwice_IsRefused(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "load_probe.dat");
            File.WriteAllText(file, "LOAD-DATA");
            string sql =
                $"INSERT INTO TARGET SELECT * FROM EXTERNAL '{file}' " +
                "USING (REMOTESOURCE 'jdbc')";
            byte[] request = BackendTestMessages.ExternalTableLoadRequest(file, blockSize: 4096);
            byte[] twice = BackendTestMessages.Concat(request, request);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("load_probe.dat", StringComparison.Ordinal)
                    ? twice
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = asyncCommand
                ? await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync())
                : Assert.Throws<NetezzaException>(() => command.ExecuteNonQuery());

            Assert.Contains("already transferred the load source", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnloadOpenedButNeverFilled_LeavesNoFileAndReleasesHandle(bool asyncCommand)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] response = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableUnloadRequest(file),
                BackendTestMessages.Success("CREATE EXTERNAL TABLE"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            if (asyncCommand)
                await command.ExecuteNonQueryAsync();
            else
                command.ExecuteNonQuery();

            Assert.False(File.Exists(file));
            Assert.Empty(Directory.GetFileSystemEntries(root));
            // The handle must already be closed: creating the same path again
            // (and removing it) must work while the connection is still open.
            File.WriteAllText(file, "probe");
            File.Delete(file);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("open-twice")]
    [InlineData("complete-then-repeat")]
    public async Task RepeatedUnloadForSamePath_IsRefusedAndCleansUp(string scenario)
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "target.dat");
            string sql =
                $"CREATE EXTERNAL TABLE '{file}' " +
                $"USING (REMOTESOURCE 'jdbc' LOGDIR '{root}') AS SELECT 1";
            byte[] first = BackendTestMessages.ExternalTableUnloadRequest(file);
            byte[] second = scenario == "open-twice"
                ? BackendTestMessages.ExternalTableUnloadRequest(file)
                : BackendTestMessages.Concat(
                    BackendTestMessages.ExternalTableUnloadData(Encoding.UTF8.GetBytes("data")),
                    BackendTestMessages.ExternalTableUnloadRequest(file));
            byte[] response = BackendTestMessages.Concat(first, second);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("target.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            using var command = connection.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<NetezzaException>(() => command.ExecuteNonQueryAsync());

            Assert.Contains("already", error.Message, StringComparison.Ordinal);
            if (scenario == "open-twice")
            {
                Assert.False(File.Exists(file));
                Assert.Empty(Directory.GetFileSystemEntries(root));
            }
            else
            {
                // The first unload completed before the server repeated the
                // request, so its file stays; a second write never happened.
                Assert.Equal("data", File.ReadAllText(file));
                Assert.Single(Directory.GetFileSystemEntries(root));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepeatedLogFileRequest_IsRefused()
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
            byte[] response = BackendTestMessages.Concat(log, log);
            var options = new NzReplayOptions
            {
                ResponseOverride = (query, _) => query.Contains("source.dat", StringComparison.Ordinal)
                    ? response
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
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
    public async Task MoreThanThreeLogFilesForOneStatement_IsRefused()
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
            using var connection = CreateConnection(server.Port, localDataDir: root);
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

    // ----- bulk copy -----

    [Fact]
    public async Task BulkCopy_StreamsRowsOnlyForTheMarkerNamedInSql()
    {
        string root = NewTempDir();
        try
        {
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) =>
                {
                    int markerStart = sql.IndexOf("NZ_BULK_", StringComparison.Ordinal);
                    if (markerStart < 0)
                        return null;
                    int markerEnd = markerStart + "NZ_BULK_".Length;
                    while (markerEnd < sql.Length && char.IsLetterOrDigit(sql[markerEnd]))
                        markerEnd++;
                    string marker = sql[markerStart..markerEnd];
                    return BackendTestMessages.Concat(
                        BackendTestMessages.ExternalTableLoadRequest(marker, blockSize: 4096),
                        BackendTestMessages.Success("INSERT 0 2"));
                },
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            int inserted = await bulk.WriteToServerAsync([[1, "a"], [2, "b"]]);

            Assert.Equal(2, inserted);
            string bulkSql = server.Queries[^1];
            Assert.Contains("FROM EXTERNAL 'NZ_BULK_", bulkSql, StringComparison.Ordinal);
            Assert.Contains("REMOTESOURCE", bulkSql, StringComparison.Ordinal);

            byte[] expected = ExpectedLoadTransfer(Encoding.UTF8.GetBytes("1\ta\n2\tb\n"));
            await capture.WaitForSequenceAsync(expected);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BulkCopy_RefusesLoadPathThatIsNotTheMarker()
    {
        string root = NewTempDir();
        try
        {
            string secret = Path.Combine(root, "secret.dat");
            File.WriteAllText(secret, "BULK-SECRET-DATA");
            var capture = new ClientByteCapture();
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("NZ_BULK_", StringComparison.Ordinal)
                    ? BackendTestMessages.ExternalTableLoadRequest(secret)
                    : null,
                OnClientData = capture.OnData,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();
            capture.Clear();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            var error = await Assert.ThrowsAsync<NetezzaException>(
                () => bulk.WriteToServerAsync([[1, "a"], [2, "b"]]));

            Assert.Contains("which the current statement did not name", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "BULK-SECRET-DATA",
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
    public async Task BulkCopy_RefusesUnloadRequest()
    {
        string root = NewTempDir();
        try
        {
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) =>
                {
                    int markerStart = sql.IndexOf("NZ_BULK_", StringComparison.Ordinal);
                    if (markerStart < 0)
                        return null;
                    int markerEnd = markerStart + "NZ_BULK_".Length;
                    while (markerEnd < sql.Length && char.IsLetterOrDigit(sql[markerEnd]))
                        markerEnd++;
                    string marker = sql[markerStart..markerEnd];
                    return BackendTestMessages.ExternalTableUnloadRequest(marker);
                },
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            var error = await Assert.ThrowsAsync<NetezzaException>(
                () => bulk.WriteToServerAsync([[1, "a"], [2, "b"]]));

            Assert.Contains("a bulk copy does not unload to a local file", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BulkCopy_DrainsLogTransferWithoutWritingAFile()
    {
        string root = NewTempDir();
        try
        {
            byte[] transfer = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    "C:\\server\\logs",
                    "job",
                    1,
                    Encoding.UTF8.GetBytes("logdata")),
                BackendTestMessages.Success("INSERT 0 2"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("NZ_BULK_", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            int inserted = await bulk.WriteToServerAsync([[1, "a"], [2, "b"]]);

            Assert.Equal(2, inserted);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BulkCopy_WithResultCapturesLogTransferWithoutWritingAFile()
    {
        string root = NewTempDir();
        try
        {
            byte[] transfer = BackendTestMessages.Concat(
                BackendTestMessages.ExternalTableFileTransferLog(
                    "C:\\server\\logs",
                    "job",
                    1,
                    Encoding.UTF8.GetBytes(
                        "Found bad records\n1: 2(1) [1, ] expected field delimiter, \"2\"[X]\n")),
                BackendTestMessages.Success("INSERT 0 2"));
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("NZ_BULK_", StringComparison.Ordinal)
                    ? transfer
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(server.Port, localDataDir: root);
            connection.Open();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            var result = await bulk.WriteToServerWithResultAsync([[1, "a"], [2, "b"]]);

            Assert.Equal(2, result.RowsSent);
            Assert.Equal(2, result.RowsInserted);
            Assert.Equal(1, result.WarningCount);
            var warning = Assert.Single(result.Warnings);
            Assert.Equal(2, warning.RowNumber);
            Assert.Equal(1, warning.ColumnOrdinal);
            var log = Assert.Single(result.Logs);
            Assert.Equal(NzBulkCopyLogKind.Log, log.Kind);
            Assert.Equal("job", log.FileName);
            Assert.Equal(2, log.LineCount);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BulkCopy_WithResultRejectsInvalidAndRepeatedLogTransfers()
    {
        string root = NewTempDir();
        try
        {
            byte[] invalid = BackendTestMessages.ExternalTableFileTransferLog(
                "C:\\server\\logs", "bad\nname", 1, Encoding.UTF8.GetBytes("logdata"));
            var invalidOptions = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("NZ_BULK_", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(invalid, BackendTestMessages.Success("INSERT 0 2"))
                    : null,
            };
            await using (var server = Start(invalidOptions))
            {
                using var connection = CreateConnection(server.Port, localDataDir: root);
                connection.Open();
                var bulk = connection.CreateBulkCopy();
                bulk.DestinationTableName = "TARGET";
                var error = await Assert.ThrowsAsync<NetezzaException>(
                    () => bulk.WriteToServerWithResultAsync([[1, "a"], [2, "b"]]));
                Assert.Contains("invalid external-table log file name", error.Message, StringComparison.Ordinal);
                Assert.Empty(Directory.GetFileSystemEntries(root));
            }

            byte[] repeated = BackendTestMessages.ExternalTableFileTransferLog(
                "C:\\server\\logs", "job", 1, Encoding.UTF8.GetBytes("logdata"));
            var repeatedOptions = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("NZ_BULK_", StringComparison.Ordinal)
                    ? BackendTestMessages.Concat(repeated, repeated, BackendTestMessages.Success("INSERT 0 2"))
                    : null,
            };
            await using (var server = Start(repeatedOptions))
            {
                using var connection = CreateConnection(server.Port, localDataDir: root);
                connection.Open();
                var bulk = connection.CreateBulkCopy();
                bulk.DestinationTableName = "TARGET";
                var error = await Assert.ThrowsAsync<NetezzaException>(
                    () => bulk.WriteToServerWithResultAsync([[1, "a"], [2, "b"]]));
                Assert.Contains("repeated the log file transfer", error.Message, StringComparison.Ordinal);
                Assert.Empty(Directory.GetFileSystemEntries(root));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BulkCopyKillSwitch_FallsBackToRowByRowInsert()
    {
        string root = NewTempDir();
        try
        {
            var options = new NzReplayOptions
            {
                ResponseOverride = (sql, _) => sql.Contains("INSERT INTO TARGET", StringComparison.Ordinal)
                    ? BackendTestMessages.Success("INSERT 0 1")
                    : null,
            };

            await using var server = Start(options);
            using var connection = CreateConnection(
                server.Port,
                localDataDir: root,
                externalTableTransfers: false);
            connection.Open();

            var bulk = connection.CreateBulkCopy();
            bulk.DestinationTableName = "TARGET";
            int inserted = await bulk.WriteToServerAsync([[1, "a"], [2, "b"]]);

            Assert.Equal(2, inserted);
            string[] inserts = server.Queries
                .Skip(StartupQueries)
                .ToArray();
            Assert.Equal(2, inserts.Length);
            Assert.All(inserts, sql =>
            {
                Assert.Contains("INSERT INTO TARGET VALUES", sql, StringComparison.Ordinal);
                Assert.DoesNotContain("EXTERNAL", sql, StringComparison.OrdinalIgnoreCase);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ----- helpers -----

    private static NzReplayServer Start(NzReplayOptions? options = null)
        => NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);

    private static NzConnection CreateConnection(
        int port,
        string? localDataDir = null,
        bool externalTableTransfers = true,
        bool pooling = false)
    {
        var connection = new NzConnection(
            BuildConnectionString(port, localDataDir, externalTableTransfers, pooling))
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
        return connection;
    }

    private static string BuildConnectionString(
        int port,
        string? localDataDir = null,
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
        };
        if (localDataDir is not null)
            builder.LocalDataDir = localDataDir;
        return builder.ConnectionString;
    }

    private static byte[] TransferFrame(string kind, string file, string logDir)
        => kind switch
        {
            "u" => BackendTestMessages.ExternalTableUnloadRequest(file),
            "U" => BackendTestMessages.ExternalTableUnloadData(Encoding.UTF8.GetBytes("evil")),
            "l" => BackendTestMessages.ExternalTableLoadRequest(file),
            "e" => BackendTestMessages.ExternalTableFileTransferLog(
                logDir,
                "job",
                1,
                Encoding.UTF8.GetBytes("evil")),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown transfer kind."),
        };

    private static byte[] ExpectedLoadTransfer(byte[] payload, int blockSize = 4096)
    {
        using var expected = new MemoryStream();
        Span<byte> int32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(int32, 1); // client version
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
            "nz-ext-security-tests-" + Guid.NewGuid().ToString("N"));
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
