using JustyBase.NetezzaDriver.TestSupport;
using System.Data;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Phase 3/4 session semantics: aborted-transaction tracking (25P02/40000/
/// 08007), SQL BEGIN/COMMIT tracking, pool-hygiene classification,
/// transparent pooling, Session.* settings, explicit-pool dirty-session
/// disposal, and external-file safety.
/// </summary>
[Collection("Timing")]
[Trait("Category", "Unit")]
public sealed class SessionStateAndPoolingTests
{
    // ---------- aborted transaction ----------

    private static NzReplayOptions TxOptions()
        => new()
        {
            ResponseOverride = (sql, _) =>
            {
                string trimmed = sql.Trim().ToLowerInvariant();
                return trimmed switch
                {
                    "begin" => BackendTestMessages.Success("BEGIN"),
                    "commit" => BackendTestMessages.Success("COMMIT"),
                    "rollback" => BackendTestMessages.Success("ROLLBACK"),
                    _ when sql.Contains("FAIL_ME", StringComparison.Ordinal)
                        => BackendTestMessages.ErrorThenReady("synthetic failure", sqlState: "42S02"),
                    _ => BackendTestMessages.Success("SELECT 1"),
                };
            },
        };

    [Fact]
    public async Task AbortedTransaction_RefusesStatementsLocally_ThenCommitRollsBackWith40000()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), TxOptions());
        using var connection = OpenReplay(server.Port);
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);

        using (var failing = connection.CreateCommand("SELECT /* FAIL_ME */ 1"))
            Assert.Throws<NetezzaException>(() => failing.ExecuteNonQuery());
        Assert.True(connection.TransactionAborted);
        Assert.True(connection.InTransaction);

        int queriesBefore = server.Queries.Count;
        using (var refused = connection.CreateCommand("SELECT 1"))
        {
            var error = Assert.Throws<NetezzaException>(() => refused.ExecuteNonQuery());
            Assert.Equal("25P02", error.SqlState);
        }
        Assert.Equal(queriesBefore, server.Queries.Count);

        var commitError = Assert.Throws<NetezzaException>(() => transaction.Commit());
        Assert.Equal("40000", commitError.SqlState);
        Assert.False(connection.InTransaction);
        Assert.False(connection.TransactionAborted);
        Assert.Equal("rollback", server.Queries[^1].Trim().ToLowerInvariant());
    }

    [Fact]
    public async Task AbortedTransaction_SqlCommitText_RollsBackAndThrows40000()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), TxOptions());
        using var connection = OpenReplay(server.Port);
        using var transaction = connection.BeginTransaction();

        using (var failing = connection.CreateCommand("SELECT /* FAIL_ME */ 1"))
            Assert.Throws<NetezzaException>(() => failing.ExecuteNonQuery());

        using var commit = connection.CreateCommand("COMMIT");
        var error = Assert.Throws<NetezzaException>(() => commit.ExecuteNonQuery());
        Assert.Equal("40000", error.SqlState);
        Assert.False(connection.InTransaction);
        Assert.Equal("rollback", server.Queries[^1].Trim().ToLowerInvariant());
    }

    [Fact]
    public async Task CommitAnsweredWithRollbackTag_Throws40000()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().ToLowerInvariant() switch
            {
                "begin" => BackendTestMessages.Success("BEGIN"),
                "commit" => BackendTestMessages.Success("ROLLBACK"),
                _ => BackendTestMessages.Success("SELECT 1"),
            },
        };

        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);
        using var connection = OpenReplay(server.Port);
        using var transaction = connection.BeginTransaction();

        var error = Assert.Throws<NetezzaException>(() => transaction.Commit());
        Assert.Equal("40000", error.SqlState);
        Assert.False(connection.InTransaction);
    }

    [Fact]
    public async Task CommitAnsweredWithCommitIgnoredNotice_Throws40000()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().ToLowerInvariant() switch
            {
                "begin" => BackendTestMessages.Success("BEGIN"),
                "commit" => BackendTestMessages.NoticeThenSuccess("transaction is aborted, COMMIT ignored", tag: "COMMIT"),
                _ => BackendTestMessages.Success("SELECT 1"),
            },
        };

        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);
        using var connection = OpenReplay(server.Port);
        using var transaction = connection.BeginTransaction();

        var error = Assert.Throws<NetezzaException>(() => transaction.Commit());
        Assert.Equal("40000", error.SqlState);
        Assert.False(connection.InTransaction);
    }

    [Fact]
    public async Task CommitLostMidRoundTrip_Throws08007OutcomeUnknown()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().ToLowerInvariant() switch
            {
                "begin" => BackendTestMessages.Success("BEGIN"),
                // CommandComplete without ReadyForQuery, then the server
                // closes the socket: the COMMIT outcome is unknowable.
                "commit" => BackendTestMessages.CommandComplete("COMMIT"),
                _ => BackendTestMessages.Success("SELECT 1"),
            },
            CloseAfterResponse = (sql, _) => sql.Trim().ToLowerInvariant() == "commit",
        };

        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);
        using var connection = OpenReplay(server.Port);
        using var transaction = connection.BeginTransaction();

        var error = Assert.Throws<NetezzaException>(() => transaction.Commit());
        Assert.Equal("08007", error.SqlState);
        Assert.Contains("outcome unknown", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqlBeginAndCommitText_TrackInTransaction()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), TxOptions());
        using var connection = OpenReplay(server.Port);

        using (var begin = connection.CreateCommand("BEGIN"))
            begin.ExecuteNonQuery();
        Assert.True(connection.InTransaction);

        using (var commit = connection.CreateCommand("COMMIT"))
            commit.ExecuteNonQuery();
        Assert.False(connection.InTransaction);
    }

    // ---------- pool hygiene classification ----------

    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", true)]
    [InlineData("INSERT INTO t VALUES (1); UPDATE t SET a = 1", true)]
    [InlineData("CREATE TABLE t (i int)", true)]
    [InlineData("ALTER TABLE t ADD COLUMN c int", true)]
    [InlineData("SELECT '; SET x = 1' /* DROP TABLE t */", true)]
    [InlineData("SET time_zone = 'UTC'", false)]
    [InlineData("RESET ALL", false)]
    [InlineData("CALL my_proc()", false)]
    [InlineData("CREATE TEMP TABLE t (i int)", false)]
    [InlineData("CREATE GLOBAL TABLE t (i int)", false)]
    [InlineData("ALTER SESSION SET x = 1", false)]
    [InlineData("SELECT * INTO TEMP t FROM s", false)]
    [InlineData("SELECT 1; SET x = 1", false)]
    [InlineData("", false)]
    public void StatementKeepsSessionClean_ClassifiesStatements(string sql, bool expected)
    {
        Assert.Equal(expected, NzConnection.StatementKeepsSessionClean(sql));
    }

    // ---------- Session.* settings ----------

    [Fact]
    public void SessionSettings_UnknownNameIsRejected()
    {
        var error = Assert.Throws<NetezzaException>(() => new NzConnection(
            "Host=h;Database=d;User=u;Password=p;Session.bogus_setting=1"));
        Assert.Contains("Session.bogus_setting", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SessionSettings_ParsedAndRoundTripped()
    {
        using var connection = new NzConnection(
            "Host=h;Database=d;User=u;Password=p;Session.time_zone=Europe/Warsaw;Session.query_timeout=300");
        Assert.Contains(connection.ConfiguredSessionSettings,
            kv => kv.Key == "time_zone" && kv.Value == "Europe/Warsaw");
        Assert.Contains("Session.time_zone=Europe/Warsaw", connection.ConnectionString, StringComparison.Ordinal);

        using var reparsed = new NzConnection(connection.ConnectionString);
        Assert.Contains(reparsed.ConfiguredSessionSettings,
            kv => kv.Key == "query_timeout" && kv.Value == "300");
    }

    [Fact]
    public async Task SessionSettings_AreAppliedAfterLogin()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Contains("SET query_timeout", StringComparison.Ordinal)
                ? BackendTestMessages.Success("SET")
                : null,
        };

        await using var serverTask = StartReplayWithOptions(options);
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Port={serverTask.Port};Database=JUST_DATA;User=replay;Password=replay;Session.query_timeout=300",
            SecurityLevelCode.OnlyUnsecuredSession);
        {
            connection.Open();
            Assert.Contains(serverTask.Queries,
                sql => sql.Contains("SET query_timeout = '300'", StringComparison.Ordinal));
        }
    }

    // ---------- transparent pooling ----------

    private static string PooledConnectionString(int port, int maxPoolSize = 2, int poolTimeout = 15)
        => $"Host=127.0.0.1;Port={port};Database=JUST_DATA;User=replay;Password=replay;" +
           $"Pooling=true;MaxPoolSize={maxPoolSize};PoolTimeout={poolTimeout};Timeout=5";

    [Fact]
    public async Task TransparentPool_TimeoutRemovesHeadAndNextBorrowerCanOpen()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 1);
        using var owner = new NzConnection(cs);
        owner.Open();
        using var timedOut = new NzConnection(cs);
        var error = await Assert.ThrowsAsync<NetezzaException>(() => timedOut.OpenAsync());
        Assert.Contains("pool timeout", error.Message, StringComparison.OrdinalIgnoreCase);
        using var next = new NzConnection(cs);
        Task waiting = next.OpenAsync();
        Assert.False(waiting.IsCompleted);
        owner.Close();
        await waiting;
        Assert.Equal(ConnectionState.Open, next.State);
        next.Close();
        NzConnection.ClearPool(owner);
    }

    [Fact]
    public async Task TransparentPool_SkipsCancelledWaiterAndPreservesOrder()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 5);
        using var owner = new NzConnection(cs);
        owner.Open();
        using var first = new NzConnection(cs);
        using var cancelled = new NzConnection(cs);
        using var last = new NzConnection(cs);
        using var stop = new CancellationTokenSource();
        var a = first.OpenAsync();
        var b = cancelled.OpenAsync(stop.Token);
        var c = last.OpenAsync();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        NzConnection.ClearPool(owner);
        owner.Close();
        await a;
        Assert.False(c.IsCompleted);
        await first.CloseAsync();
        await c;
        Assert.Equal(ConnectionState.Open, last.State);
        last.Close();
        NzConnection.ClearPool(last);
    }

    [Fact]
    public async Task TransparentPool_CloseConnection_ReleasesSingleSlotToWaiters()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 5);
        using var first = new NzConnection(cs);
        first.Open();
        using var cmd = first.CreateCommand(fixture.Query);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.CloseConnection);
        Assert.True(await reader.ReadAsync());

        async Task RentAsync()
        {
            await using var next = new NzConnection(cs);
            await next.OpenAsync();
            Assert.Equal(ConnectionState.Open, next.State);
            using var query = next.CreateCommand(fixture.Query);
            await using var result = await query.ExecuteReaderAsync();
            Assert.True(await result.ReadAsync());
        }

        var waiters = Task.WhenAll(RentAsync(), RentAsync(), Task.Run(() =>
        {
            using var next = new NzConnection(cs);
            next.Open();
            Assert.Equal(System.Data.ConnectionState.Open, next.State);
        }));
        Assert.False(waiters.IsCompleted);
        await reader.DisposeAsync();
        await waiters;
        Assert.Equal(System.Data.ConnectionState.Closed, first.State);
        NzConnection.ClearAllPools();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransparentPool_TruncatedResult_DiscardsSessionAndRestoresCapacity(bool useAsync)
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        var truncated = fixture.Segments[^1][..(fixture.Segments[^1].Length / 2)];
        await using var server = NzReplayServer.Start(fixture, new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql == fixture.Query ? truncated : null,
            CloseAfterResponse = (sql, _) => sql == fixture.Query,
        });
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 3);
        using var first = new NzConnection(cs);
        await first.OpenAsync();
        using var cmd = first.CreateCommand(fixture.Query);
        await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.CloseConnection))
        {
            Assert.True(useAsync ? await reader.ReadAsync() : reader.Read());
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                while (useAsync ? await reader.ReadAsync() : reader.Read()) { }
            });
        }
        Assert.Equal(ConnectionState.Closed, first.State);
        int start = server.Queries.Count;
        using var next = new NzConnection(cs);
        await next.OpenAsync();
        Assert.Contains(server.Queries.Skip(start),
            sql => sql.StartsWith("set nz_encoding", StringComparison.OrdinalIgnoreCase));
        next.Close();
        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task TransparentPool_ReusesCleanSessionWithoutNewHandshake()
    {
        NzConnection.ClearAllPools();
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        string cs = PooledConnectionString(server.Port);

        int queriesAfterFirstOpen;
        using (var first = new NzConnection(cs))
        {
            first.Open();
            using var cmd = first.CreateCommand(fixture.Query);
            using var reader = cmd.ExecuteReader();
            int rows = 0;
            while (reader.Read())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
            first.Close();
            queriesAfterFirstOpen = server.Queries.Count;
        }

        using (var second = new NzConnection(cs))
        {
            second.Open();
            // Rent validation is exactly one SELECT 1; no new handshake or
            // session-setup statements were sent.
            Assert.Equal(queriesAfterFirstOpen + 1, server.Queries.Count);
            Assert.Equal("SELECT 1", server.Queries[^1]);
            using var cmd = second.CreateCommand(fixture.Query);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            second.Close();
        }

        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task TransparentPool_DirtySessionIsClosedNotReused()
    {
        NzConnection.ClearAllPools();
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().StartsWith("SET", StringComparison.OrdinalIgnoreCase)
                ? BackendTestMessages.Success("SET")
                : null,
        };
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);
        string cs = PooledConnectionString(server.Port);

        using (var first = new NzConnection(cs))
        {
            first.Open();
            using var cmd = first.CreateCommand("SET time_zone = 'UTC'");
            cmd.ExecuteNonQuery();
            first.Close();
        }

        int queriesBefore = server.Queries.Count;
        using (var second = new NzConnection(cs))
        {
            second.Open();
            // A fresh physical session: full startup sequence runs again.
            Assert.Contains(server.Queries.Skip(queriesBefore),
                sql => sql.StartsWith("set nz_encoding", StringComparison.OrdinalIgnoreCase));
        }

        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task TransparentPool_TimeoutWhenExhausted()
    {
        NzConnection.ClearAllPools();
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 1);

        using var first = new NzConnection(cs);
        first.Open();
        try
        {
            using var second = new NzConnection(cs);
            var error = Assert.Throws<NetezzaException>(() => second.Open());
            Assert.Contains("pool timeout", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            first.Close();
        }

        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task ExplicitPool_DirtySessionIsDisposedNotReused()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().StartsWith("SET", StringComparison.OrdinalIgnoreCase)
                ? BackendTestMessages.Success("SET")
                : null,
        };
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 2,
        });
        try
        {
            var lease = await pool.RentAsync();
            using (var cmd = lease.Connection.CreateCommand("SET time_zone = 'UTC'"))
                cmd.ExecuteNonQuery();
            await lease.DisposeAsync();

            Assert.Equal(0, pool.IdleCount);
            Assert.Equal(0, pool.TotalConnections);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Fact]
    public async Task TransparentPool_SnapshotReportsTotalIdleAndWaiters()
    {
        NzConnection.ClearAllPools();
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        string cs = PooledConnectionString(server.Port, maxPoolSize: 1, poolTimeout: 5);
        using var owner = new NzConnection(cs);
        owner.Open();
        var snapshot = NzConnection.GetTransparentPoolSnapshot(owner);
        Assert.Equal(1, snapshot.Total);
        Assert.Equal(0, snapshot.Idle);
        Assert.Equal(0, snapshot.Waiters);

        using var waiting = new NzConnection(cs);
        Task openTask = waiting.OpenAsync();
        await WaitUntilAsync(() => NzConnection.GetTransparentPoolSnapshot(owner).Waiters == 1);
        snapshot = NzConnection.GetTransparentPoolSnapshot(owner);
        Assert.Equal(1, snapshot.Total);
        Assert.Equal(0, snapshot.Idle);
        Assert.Equal(1, snapshot.Waiters);

        owner.Close();
        await openTask;
        snapshot = NzConnection.GetTransparentPoolSnapshot(owner);
        Assert.Equal(1, snapshot.Total);
        Assert.Equal(0, snapshot.Idle);
        Assert.Equal(0, snapshot.Waiters);

        waiting.Close();
        snapshot = NzConnection.GetTransparentPoolSnapshot(owner);
        Assert.Equal(1, snapshot.Total);
        Assert.Equal(1, snapshot.Idle);
        Assert.Equal(0, snapshot.Waiters);
        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task ExplicitPool_PendingRentersCountsWaiters()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 1,
        });
        try
        {
            var lease = await pool.RentAsync();
            Assert.Equal(0, pool.PendingRenters);

            Task<PooledNzConnection> pending = pool.RentAsync();
            await WaitUntilAsync(() => pool.PendingRenters == 1);
            Assert.Equal(1, pool.PendingRenters);

            await lease.DisposeAsync();
            var second = await pending;
            Assert.Equal(0, pool.PendingRenters);
            await second.DisposeAsync();
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not reached within 5 seconds.");
            await Task.Delay(10);
        }
    }

    // ---------- cancel on idle session ----------

    [Fact]
    public async Task CancelQuery_OnIdleConnection_SendsNothing()
    {
        await using var server = NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"));
        using var connection = OpenReplay(server.Port);
        int queriesBefore = server.Queries.Count;

        connection.CancelQuery();

        Assert.Equal(queriesBefore, server.Queries.Count);
    }

    // ---------- external file safety ----------

    [Fact]
    public void ExternalFileSafety_ExistingUnloadTargetIsPreservedByDefault()
    {
        string dir = NewTempDir();
        try
        {
            string target = Path.Combine(dir, "out.dat");
            File.WriteAllText(target, "original");

            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={dir}");
            var error = Assert.Throws<NetezzaException>(() => connection.OpenUnloadFile(target, useAsync: false));
            Assert.Contains("already exists", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("original", File.ReadAllText(target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExternalFileSafety_TimestampModeWritesFreshNameAndCleanupRemovesIt()
    {
        string dir = NewTempDir();
        try
        {
            string target = Path.Combine(dir, "out.dat");
            File.WriteAllText(target, "original");

            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={dir};UnloadTimestamp=true");
            string created;
            using (var stream = connection.OpenUnloadFile(target, useAsync: false))
            {
                created = stream.Name;
                Assert.NotEqual(target, stream.Name);
                Assert.StartsWith(target + ".", stream.Name, StringComparison.Ordinal);
                Assert.Equal("original", File.ReadAllText(target));
            }

            Assert.True(File.Exists(created));

            using var second = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={dir};UnloadTimestamp=true");
            string created2;
            using (var stream2 = second.OpenUnloadFile(created, useAsync: false))
            {
                created2 = stream2.Name;
                Assert.NotEqual(created, created2);
                Assert.True(File.Exists(created2));
            }

            // The cleanup removes only the file the failed statement created.
            second.CleanupCreatedUnloadFile();
            Assert.False(File.Exists(created2));
            Assert.True(File.Exists(created));
            Assert.Equal("original", File.ReadAllText(target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExternalFileSafety_LocalDataDirConfinesPaths()
    {
        string dir = NewTempDir();
        string outside = NewTempDir();
        try
        {
            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={dir}");
            string inside = Path.Combine(dir, "ok.dat");
            Assert.Equal(Path.GetFullPath(inside), connection.ResolveLocalFilePath(inside));

            string escaped = Path.Combine(outside, "evil.dat");
            Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(escaped));
            Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(
                Path.Combine(dir, "..", "escape.dat")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void ExternalFileSafety_OverwriteTruncatesAndCleanupKeepsIt()
    {
        string dir = NewTempDir();
        try
        {
            string target = Path.Combine(dir, "out.dat");
            File.WriteAllText(target, "original-content");

            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={dir};UnloadOverwrite=true");
            using (var stream = connection.OpenUnloadFile(target, useAsync: false))
            {
                Assert.Equal(target, stream.Name);
                Assert.Equal(0, stream.Length);
            }

            connection.CleanupCreatedUnloadFile();
            Assert.True(File.Exists(target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- helpers ----------

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nz-session-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static NzReplayServer StartReplayWithOptions(NzReplayOptions options)
        => NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);

    private static NzConnection OpenReplay(int port)
    {
        var connection = new NzConnection(
            "replay",
            "replay",
            "127.0.0.1",
            "JUST_DATA",
            port,
            SecurityLevelCode.OnlyUnsecuredSession)
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
        connection.Open();
        return connection;
    }
}
