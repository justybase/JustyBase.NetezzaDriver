using JustyBase.NetezzaDriver.TestSupport;
using System.Data;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Replays a byte-exact recorded server response through the real driver over
/// loopback, with no database. Validates that the fixture is usable and that the
/// client parses the recorded result set correctly.
/// </summary>
[Collection("Timing")]
[Trait("Category", "Unit")]
public sealed class NzReplayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopen_InvalidatesPreviousReaderAndDeadline(bool lazy)
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);
        connection.UseLazyColumnDecoding = lazy;
        using var command = connection.CreateCommand(fixture.Query);
        command.CommandTimeout = 1;
        using var old = command.ExecuteReader();
        long staleExecution = connection.ExecutionId;
        Assert.True(old.Read());
        connection.Close();
        connection.Open();
        using var next = connection.CreateCommand(fixture.Query);
        await using var reader = await next.ExecuteReaderAsync();
        connection.MarkCommandTimedOut(staleExecution);
        Assert.True(old.IsClosed);
        Assert.False(old.Read());
        Assert.False(await old.ReadAsync());
        Assert.False(old.NextResult());
        Assert.False(await old.NextResultAsync());
        Assert.Throws<InvalidOperationException>(() => old.GetValue(0));
        Assert.Throws<InvalidOperationException>(() => old.GetInt32(0));
        await Task.Delay(1200);
        Assert.True(await reader.ReadAsync());
        var values = new object[reader.FieldCount + 1];
        Assert.Equal(reader.FieldCount, reader.GetValues(values));
        Assert.Null(values[^1]);
        for (int i = 0; i < reader.FieldCount; i++)
            Assert.Equal(reader.GetValue(i), values[i]);
        Assert.Equal(1, reader.GetValues(new object[1]));
        int count = 1;
        while (await reader.ReadAsync())
            count++;
        Assert.Equal(fixture.ExpectedRows, count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CloseConnection_ClosesOnlyOriginalSession(bool useAsync, bool consume)
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        const CommandBehavior behavior = CommandBehavior.CloseConnection | CommandBehavior.SingleRow;
        var reader = useAsync ? await command.ExecuteReaderAsync(behavior) : command.ExecuteReader(behavior);
        Assert.True(useAsync ? await reader.ReadAsync() : reader.Read());
        if (consume)
            Assert.False(useAsync ? await reader.ReadAsync() : reader.Read());

        if (useAsync)
            await reader.CloseAsync();
        else
            reader.Close();
        Assert.Equal(ConnectionState.Closed, connection.State);

        connection.Open();
        await reader.DisposeAsync();
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task StaleReader_CannotReleaseNextReadersOperation()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        using var first = command.ExecuteReader();
        first.Close();
        await using var current = await command.ExecuteReaderAsync();
        await first.DisposeAsync();
        using var other = connection.CreateCommand("SELECT 1");
        Assert.Throws<InvalidOperationException>(() => other.ExecuteNonQuery());
        Assert.True(await current.ReadAsync());
        await current.CloseAsync();
        using var next = other.ExecuteReader();
        Assert.True(next.Read());
    }

    [Fact]
    public async Task CloseConnection_DoesNotDrainOrCloseReopenedSession()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        using var oldReader = command.ExecuteReader(CommandBehavior.CloseConnection);
        connection.Close();
        connection.Open();
        using var other = connection.CreateCommand(fixture.Query);
        using var current = other.ExecuteReader();
        oldReader.Close();
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.True(current.Read());
    }

    [Fact]
    public async Task Replay_DimDate_ReadsExpectedRowsAndColumns()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        using var command = connection.CreateCommand(fixture.Query);
        using var reader = command.ExecuteReader();

        Assert.Equal(fixture.ExpectedColumns, reader.FieldCount);

        int rows = 0;
        while (reader.Read())
        {
            rows++;
        }

        Assert.Equal(fixture.ExpectedRows, rows);
    }

    [Fact]
    public async Task Replay_Fact200k_AsyncRead_ReturnsExpectedRows()
    {
        var fixture = NzReplayFixture.LoadShipped("fact200k.nzreplay.gz");
        await using var server = StartServer(fixture);
        await using var connection = OpenConnection(server.Port);

        await using var command = connection.CreateCommand(fixture.Query);
        await using var reader = await command.ExecuteReaderAsync();

        int rows = 0;
        while (await reader.ReadAsync())
        {
            rows++;
        }

        Assert.Equal(fixture.ExpectedRows, rows);
    }

    [Fact]
    public async Task Replay_Fact200k_AsyncSingleRow_ReturnsFirstRowOnly()
    {
        var fixture = NzReplayFixture.LoadShipped("fact200k.nzreplay.gz");
        await using var server = StartServer(fixture);
        await using var connection = OpenConnection(server.Port);

        await using var command = connection.CreateCommand(fixture.Query);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow);

        Assert.True(await reader.ReadAsync());
        Assert.False(await reader.ReadAsync());

        // Connection still in sync for a normal query.
        await using var again = connection.CreateCommand(fixture.Query);
        await using var againReader = await again.ExecuteReaderAsync();
        int rows = 0;
        while (await againReader.ReadAsync())
        {
            rows++;
        }
        Assert.Equal(fixture.ExpectedRows, rows);
    }

    [Fact]
    public async Task Replay_Fact200k_ReusesRepeatedStrings()
    {
        var fixture = NzReplayFixture.LoadShipped("fact200k.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        using var command = connection.CreateCommand(fixture.Query);
        using var reader = command.ExecuteReader();

        var seen = new Dictionary<int, Dictionary<string, string>>();
        int shared = 0;
        while (reader.Read())
        {
            for (int column = 0; column < reader.FieldCount; column++)
            {
                if (reader.GetFieldType(column) != typeof(string))
                {
                    continue;
                }
                if (!seen.TryGetValue(column, out var values))
                {
                    values = new Dictionary<string, string>(StringComparer.Ordinal);
                    seen[column] = values;
                }
                string value = reader.GetString(column);
                if (values.TryGetValue(value, out var previous))
                {
                    Assert.Same(previous, value);
                    shared++;
                }
                else
                {
                    values[value] = value;
                }
            }
        }

        Assert.True(shared > 0, "fact200k should contain repeated string values");
    }

    [Fact]
    public async Task Replay_Events50k_SharesRepeatedStatusValues()
    {
        var fixture = NzReplayFixture.LoadShipped("events50k.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        using var command = connection.CreateCommand(fixture.Query);
        using var reader = command.ExecuteReader();

        var status = new Dictionary<string, string>(StringComparer.Ordinal);
        int shared = 0;
        int rows = 0;
        while (reader.Read())
        {
            rows++;
            string value = reader.GetString(6);
            if (status.TryGetValue(value, out var previous))
            {
                Assert.Same(previous, value);
                shared++;
            }
            else
            {
                status[value] = value;
            }
        }

        Assert.Equal(fixture.ExpectedRows, rows);
        Assert.True(status.Count > 1, "STATUS should have multiple distinct values");
        Assert.True(shared > 40_000, "EVENTS_50K should repeat STATUS strings");
    }

    [Fact]
    public async Task Replay_RepeatedQueries_OnSingleConnection_StayInSync()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        for (int iteration = 0; iteration < 3; iteration++)
        {
            using var command = connection.CreateCommand(fixture.Query);
            using var reader = command.ExecuteReader();

            int rows = 0;
            while (reader.Read())
            {
                rows++;
            }

            Assert.Equal(fixture.ExpectedRows, rows);
        }
    }

    [Fact]
    public async Task Replay_CloseAndReopen_ProtocolReadsFailCleanlyAndConnectionIsReusable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        await using var connection = OpenConnection(server.Port);

        await connection.CloseAsync();
        using (var command = connection.CreateCommand(fixture.Query))
        {
            Assert.Throws<NetezzaException>(() => connection.ReadNextResponseByte());
            await Assert.ThrowsAsync<NetezzaException>(async () =>
            {
                await connection.ReadNextResponseByteAsync();
            });
            Assert.Throws<NetezzaException>(() => connection.DoNextStep(command));
            await Assert.ThrowsAsync<NetezzaException>(async () =>
            {
                await connection.DoNextStepAsync(command);
            });
        }

        connection.Open();
        using var reopenedCommand = connection.CreateCommand(fixture.Query);
        using var reader = reopenedCommand.ExecuteReader();
        int rows = 0;
        while (reader.Read())
        {
            rows++;
        }

        Assert.Equal(fixture.ExpectedRows, rows);
    }

    [Fact]
    public async Task Replay_DimDate_LazyDecoding_MatchesEagerDecoding()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);

        using var eagerConnection = OpenConnection(server.Port);
        var eager = ReadAll(eagerConnection, fixture.Query, lazy: false);

        using var lazyConnection = OpenConnection(server.Port);
        var lazy = ReadAll(lazyConnection, fixture.Query, lazy: true);

        Assert.Equal(fixture.ExpectedRows, eager.Count);
        Assert.Equal(eager.Count, lazy.Count);
        for (int row = 0; row < eager.Count; row++)
        {
            Assert.Equal(eager[row].Length, lazy[row].Length);
            for (int col = 0; col < eager[row].Length; col++)
            {
                Assert.Equal(eager[row][col], lazy[row][col]);
            }
        }
    }

    private static List<object?[]> ReadAll(NzConnection connection, string query, bool lazy)
    {
        connection.UseLazyColumnDecoding = lazy;
        using var command = connection.CreateCommand(query);
        using var reader = command.ExecuteReader();

        int fields = reader.FieldCount;
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var values = new object?[fields];
            for (int i = 0; i < fields; i++)
            {
                values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(values);
        }
        return rows;
    }

    [Fact]
    public async Task LargeCommandText_DoesNotGrowRetainedTmpBuffer()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        int initialCapacity = connection.TmpBufferCapacity;
        string largeQuery = "SELECT 1 /* " + new string('x', 256 * 1024) + " */";

        using (var command = connection.CreateCommand(largeQuery))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
            }
        }

        // The 256 KB command must not be pinned as the retained scratch buffer.
        Assert.True(connection.TmpBufferCapacity <= NzConnection.TmpBufferRetainCap);
        Assert.True(initialCapacity <= NzConnection.TmpBufferRetainCap);
    }

    [Fact]
    public async Task Replay_EarlyDispose_AfterOneRow_ConnectionReusable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        connection.DiscardedRows = 0;
        using (var command = connection.CreateCommand(fixture.Query))
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            // Dispose without consuming the rest: must drain via discard path.
        }

        Assert.True(connection.DiscardedRows > 0);

        // Connection must be immediately reusable with correct results.
        using (var command2 = connection.CreateCommand(fixture.Query))
        using (var reader2 = command2.ExecuteReader())
        {
            int rows = 0;
            while (reader2.Read())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
        }
    }

    [Fact]
    public async Task Replay_EarlyDispose_AfterTenRows_ConnectionReusable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        using (var command = connection.CreateCommand(fixture.Query))
        using (var reader = command.ExecuteReader())
        {
            for (int i = 0; i < 10; i++)
                Assert.True(reader.Read());
        }

        using (var command2 = connection.CreateCommand(fixture.Query))
        using (var reader2 = command2.ExecuteReader())
        {
            int rows = 0;
            while (reader2.Read())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
        }
    }

    [Fact]
    public async Task Replay_SingleRow_ReturnsFirstRow_AndConnectionReusable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        object? firstViaFullRead;
        using (var full = connection.CreateCommand(fixture.Query))
        using (var r = full.ExecuteReader())
        {
            Assert.True(r.Read());
            firstViaFullRead = r.GetValue(0);
        }

        using (var single = connection.CreateCommand(fixture.Query))
        using (var r = single.ExecuteReader(System.Data.CommandBehavior.SingleRow))
        {
            Assert.True(r.Read());
            Assert.Equal(firstViaFullRead, r.GetValue(0));
            // Second read must report no more rows without decoding the tail.
            Assert.False(r.Read());
        }

        // ExecuteScalar (which uses SingleRow internally) over the same fixture.
        using (var scalarCmd = connection.CreateCommand(fixture.Query))
        {
            var scalar = scalarCmd.ExecuteScalar();
            Assert.Equal(firstViaFullRead, scalar);
        }

        // Connection still in sync for the next query.
        using (var again = connection.CreateCommand(fixture.Query))
        using (var r = again.ExecuteReader())
        {
            int rows = 0;
            while (r.Read())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
        }
    }

    [Fact]
    public async Task Replay_EarlyDisposeAsync_AfterOneRow_ConnectionReusable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);

        await using (var command = connection.CreateCommand(fixture.Query))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
        }

        await using (var command2 = connection.CreateCommand(fixture.Query))
        await using (var reader2 = await command2.ExecuteReaderAsync())
        {
            int rows = 0;
            while (await reader2.ReadAsync())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
        }
    }

    [Fact]
    public async Task Maintenance_CancelledToken_LosesNothing()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 4,
        });
        try
        {
            // Three genuinely idle physical connections (held at once so the
            // pool cannot reuse a single one).
            var leases = new List<PooledNzConnection>();
            for (int i = 0; i < 3; i++)
                leases.Add(await pool.RentAsync());
            Assert.Equal(3, pool.TotalConnections);
            foreach (var lease in leases)
                await lease.DisposeAsync();
            Assert.Equal(3, pool.IdleCount);

            // Alternate cancelled and live maintenance passes: no pass may
            // lose a connection — every counted slot stays owned.
            for (int i = 0; i < 50; i++)
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => pool.RunMaintenanceForTestsAsync(cancelled.Token));
                Assert.Equal(3, pool.TotalConnections);
                Assert.Equal(3, pool.IdleCount);

                await pool.RunMaintenanceForTestsAsync();
                Assert.Equal(pool.IdleCount + pool.ActiveCount, pool.TotalConnections);
                Assert.Equal(3, pool.TotalConnections);
                Assert.Equal(3, pool.IdleCount);
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Fact]
    public async Task Rent_OpenCompletesAfterDispose_DoesNotRegister_NoLeak()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 4,
        });

        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        NzConnection? created = null;
        pool.BeforeRegisterActiveForTests = async conn =>
        {
            created = conn;
            opened.SetResult(true);
            await release.Task;
        };

        // Rent opens a connection, then stalls just before registering.
        var rent = pool.RentAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(created);

        // Teardown completes while the rent is stalled (no active entry yet).
        await pool.DisposeAsync();
        Assert.Equal(0, pool.ActiveCount);

        release.SetResult(true);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rent);

        // The late Open must not leave a registered connection or count slot.
        Assert.Equal(System.Data.ConnectionState.Closed, created.State);
        Assert.Equal(0, pool.TotalConnections);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.IdleCount);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightReturn_AfterEarlierReturnCycle()
    {
        // Regression: the drain barrier used to be a one-shot TCS completed by
        // the first return cycle, so a later in-flight return (and the 0→Return
        // race) were not awaited. This reproduces the exact sequence.
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 2,
        });

        // 1. First full rent/return cycle completes (old one-shot barrier
        //    would already be consumed here).
        var lease1 = await pool.RentAsync();
        await lease1.DisposeAsync();
        Assert.Equal(1, pool.TotalConnections);

        // 2. Rent again (reuses the idle physical connection).
        var lease2 = await pool.RentAsync();

        // 3. Begin the second return and stall it before cleanup.
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.BeforeReturnCleanupForTests = _ =>
        {
            entered.TrySetResult(true);
            return release.Task;
        };
        var ret = Task.Run(() => lease2.DisposeAsync().AsTask());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 4. Teardown starts.
        var dispose = Task.Run(async () => await pool.DisposeAsync());
        bool disposeWaited;
        try
        {
            // 5. Must not complete while Return #2 is in flight.
            var early = await Task.WhenAny(dispose, Task.Delay(400));
            disposeWaited = !ReferenceEquals(early, dispose);
        }
        finally
        {
            // Always release so a regression fails fast instead of hanging.
            release.TrySetResult(true);
        }

        Assert.True(disposeWaited, "DisposeAsync completed while a ReturnAsync was still in flight.");

        // 6. Release, then teardown completes.
        await ret;
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        // 7. Nothing left behind.
        Assert.Equal(1, pool.DisposeCoreRunCount);
        Assert.Equal(0, pool.TotalConnections);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.IdleCount);
    }

    [Fact]
    public async Task MaintenanceRefill_CancelAfterOpen_DisposesAndReleases()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 4,
        });
        try
        {
            int before = pool.TotalConnections;
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NzConnection? created = null;
            using var cts = new CancellationTokenSource();
            pool.BeforeParkIdleForTests = async conn =>
            {
                created = conn;
                opened.SetResult(true);
                // Block until the test cancels: the cancellation lands after
                // a successful Open but before the idle enqueue.
                await Task.Delay(Timeout.Infinite, cts.Token);
            };

            var park = pool.TryCreateAndParkIdleAsync(cts.Token);
            Assert.True(await opened.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.NotNull(created);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => park);

            // Ownership rule: disposed connection, reservation released.
            Assert.Equal(System.Data.ConnectionState.Closed, created.State);
            Assert.Equal(before, pool.TotalConnections);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Fact]
    public async Task PoolLifecycle_Stress_RentReturnMaintenanceCancelDispose()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        var pool = new NzConnectionPool(new NzConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            Port = server.Port,
            MaxPoolSize = 4,
            ConnectionValidationInterval = 0,
            ConnectionIdleTimeout = 1,
        });
        var stop = new ManualResetEventSlim(false);

        // Teardown-aborted operations are correct product behavior (teardown
        // reaps sockets out from under in-flight work) and must be tolerated
        // — but only once teardown actually started. Anything else rethrows
        // so genuine failures still fail the test. Protocol teardown races
        // must surface a typed connection error rather than NullReferenceException.
        static bool IsTeardownAbort(NzConnectionPool pool, Exception ex)
            => pool.IsDisposed && ex is NetezzaException or InterfaceException or IOException;

        async Task Worker(int id)
        {
            // Fully async I/O on purpose: the pool lifecycle (not socket
            // reads) is under test, and synchronous blocking reads in the
            // same process as the replay server starve low-core runners.
            var rnd = new Random(id * 7919 + 13);
            while (!stop.IsSet)
            {
                PooledNzConnection? lease;
                try
                {
                    using var opCts = new CancellationTokenSource();
                    if (rnd.Next(10) == 0)
                        opCts.Cancel();
                    lease = await pool.RentAsync(opCts.Token);
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex) when (IsTeardownAbort(pool, ex))
                {
                    return;
                }

                try
                {
                    await using var cmd = lease.Connection.CreateCommand(fixture.Query);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    int want = rnd.Next(1, 5);
                    int n = 0;
                    while (n < want && await reader.ReadAsync())
                    {
                        _ = reader.GetValue(0);
                        n++;
                    }
                }
                catch (Exception ex) when (IsTeardownAbort(pool, ex))
                {
                    // In-flight query aborted by concurrent teardown: the
                    // lease is still returned below.
                }
                finally
                {
                    // Must never throw (not even ODE): ReturnAsync is safe
                    // against a concurrently disposed pool by design.
                    await lease.DisposeAsync();
                }
            }
        }

        async Task Maintainer()
        {
            var rnd = new Random(1234);
            while (!stop.IsSet)
            {
                try
                {
                    using var mcts = new CancellationTokenSource();
                    if (rnd.Next(3) == 0)
                        mcts.Cancel();
                    await pool.RunMaintenanceForTestsAsync(mcts.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                await Task.Delay(5);
            }
        }

        var workers = Enumerable.Range(0, 6).Select(i => Task.Run(() => Worker(i))).ToArray();
        var maints = Enumerable.Range(0, 2).Select(_ => Task.Run(Maintainer)).ToArray();

        await Task.Delay(TimeSpan.FromSeconds(2));
        // Tear down while workers/maintainers are still in flight.
        var disposers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await pool.DisposeAsync();
        })).ToArray();
        // Bounded joins: a lifecycle regression must fail fast here instead
        // of hanging the runner indefinitely.
        var joinTimeout = TimeSpan.FromSeconds(90);
        await Task.WhenAll(disposers).WaitAsync(joinTimeout);
        stop.Set();
        await Task.WhenAll(workers).WaitAsync(joinTimeout);
        await Task.WhenAll(maints).WaitAsync(joinTimeout);

        Assert.Equal(0, pool.TotalConnections);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.IdleCount);
        Assert.Equal(1, pool.DisposeCoreRunCount);
    }

    /// <summary>
    /// Allocation regression gate: a full synchronous decode-only read of the
    /// dimdate fixture (3652 x 19, no GetValue calls) must stay within budget.
    /// The connection and command are created before the measurement window
    /// and a warm-up pass primes JIT and pools, so only the row loop (decode +
    /// reader bookkeeping) is counted. Measured per-thread; the replay server
    /// runs on other threads and does not pollute the counter.
    /// </summary>
    [Fact]
    public async Task Replay_DimDateSyncRead_AllocationsStayWithinBudget()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = StartServer(fixture);
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);

        int ReadAll()
        {
            using var reader = command.ExecuteReader();
            int rows = 0;
            while (reader.Read())
            {
                rows++;
            }
            return rows;
        }

        Assert.Equal(fixture.ExpectedRows, ReadAll()); // warm-up: JIT, pools, caches
        GC.Collect();
        GC.WaitForPendingFinalizers();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int rows = ReadAll();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(fixture.ExpectedRows, rows);
        // Baseline: ~18 KiB of row-loop allocations on net10.0/Windows for
        // 3652 x 19 rows. Budget = 64 KiB keeps >3x headroom for runtime/TFM
        // variance while still catching a per-row allocation regression
        // (one extra 16-byte allocation per row would add ~58 KiB here).
        const long BudgetBytes = 64 * 1024;
        Assert.True(allocated <= BudgetBytes,
            $"dimdate sync row loop allocated {allocated} bytes (budget {BudgetBytes})");
    }

    private static NzReplayServer StartServer(NzReplayFixture fixture) => NzReplayServer.Start(fixture);

    private static NzConnection OpenConnection(int port)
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
        };
        connection.Open();
        return connection;
    }
}
