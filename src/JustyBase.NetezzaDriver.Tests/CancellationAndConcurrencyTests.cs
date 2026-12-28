using JustyBase.NetezzaDriver.TestSupport;
using System.Data;
using System.Diagnostics;

namespace JustyBase.NetezzaDriver.Tests;

[Collection("Timing")]
[Trait("Category", "Unit")]
public sealed class CancellationAndConcurrencyTests
{
    private static NzConnection OpenConnection(int port, TimeSpan? commandTimeout = null)
    {
        var connection = new NzConnection(
            "replay",
            "replay",
            "127.0.0.1",
            "JUST_DATA",
            port,
            SecurityLevelCode.OnlyUnsecuredSession)
        {
            CommandTimeout = commandTimeout ?? Timeout.InfiniteTimeSpan,
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
        connection.Open();
        return connection;
    }

    [Fact]
    public async Task CancelQuery_BeforeOpen_IsANoOp()
    {
        await using var connection = new NzConnection("replay", "replay", "127.0.0.1", "JUST_DATA");

        connection.CancelQuery();
        await connection.CancelQueryAsync();
    }

    [Fact]
    public async Task SecondReader_OnTheSameConnection_FailsWithClearError()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var connection = OpenConnection(server.Port);

        await using var firstCommand = connection.CreateCommand(fixture.Query);
        await using var firstReader = await firstCommand.ExecuteReaderAsync();

        await using var secondCommand = connection.CreateCommand(fixture.Query);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await secondCommand.ExecuteReaderAsync());
        Assert.Contains("active operation", error.Message, StringComparison.OrdinalIgnoreCase);

        await firstReader.DisposeAsync();

        await using var followUp = await secondCommand.ExecuteReaderAsync();
        Assert.True(await followUp.ReadAsync());
    }

    [Fact]
    public async Task ReaderAtEndOfStream_ReleasesTheConnectionWithoutDispose()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var connection = OpenConnection(server.Port);

        await using var firstCommand = connection.CreateCommand(fixture.Query);
        await using var firstReader = await firstCommand.ExecuteReaderAsync();
        while (await firstReader.ReadAsync())
        {
        }

        // The first reader is not disposed yet, but it has reached
        // ReadyForQuery, so it no longer owns the wire.
        await using var secondCommand = connection.CreateCommand(fixture.Query);
        await using var secondReader = await secondCommand.ExecuteReaderAsync();
        Assert.True(await secondReader.ReadAsync());
    }

    [Fact]
    public async Task ErrorAfterRows_CloseDoesNotWaitForAnotherReady()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        byte[] response = [.. fixture.Segments[^1][..^9], .. BackendTestMessages.ErrorThenReady("late error")];
        await using var server = NzReplayServer.Start(fixture, new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql == fixture.Query ? response : null,
        });
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        var reader = await command.ExecuteReaderAsync();
        var error = await Assert.ThrowsAsync<NetezzaException>(async () =>
        {
            while (await reader.ReadAsync()) { }
        });
        Assert.Contains("late error", error.Message, StringComparison.Ordinal);
        Assert.True(connection.AnswerComplete);
        await reader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        using var next = connection.CreateCommand("SELECT 1");
        await using var result = await next.ExecuteReaderAsync();
        Assert.True(await result.ReadAsync());
    }

    [Fact]
    public async Task CancelRetry_CannotCancelFollowingExecution()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        int cancels = 0;
        await using var server = NzReplayServer.Start(fixture, new NzReplayOptions
        {
            DelayBeforeResponse = (sql, _) => sql == fixture.Query ? TimeSpan.FromMilliseconds(2000) : TimeSpan.Zero,
            OnCancel = () => Interlocked.Increment(ref cancels),
        });
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        using var stop = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteReaderAsync(stop.Token));
        Assert.Equal(1, Volatile.Read(ref cancels));
        using var next = connection.CreateCommand("SELECT 1");
        await using var reader = await next.ExecuteReaderAsync();
        await Task.Delay(1200);
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, Volatile.Read(ref cancels));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAfterRows_DrainsReadyOnceAndAllowsReuse(bool timeout)
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        Assert.Equal((byte)'Z', fixture.Segments[^1][^9]);
        await using var server = NzReplayServer.Start(fixture, new NzReplayOptions
        {
            DelayBeforeReady = (sql, _) => sql == fixture.Query
                ? TimeSpan.FromMilliseconds(timeout ? 4000 : 1500)
                : TimeSpan.Zero,
        });
        using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        if (timeout)
            command.CommandTimeout = 1;
        await using var reader = await command.ExecuteReaderAsync();
        for (int i = 0; i < fixture.ExpectedRows; i++)
            Assert.True(await reader.ReadAsync());
        using var cancellation = new CancellationTokenSource();
        if (!timeout)
            cancellation.CancelAfter(100);
        var read = reader.ReadAsync(cancellation.Token);
        if (timeout)
        {
            var error = await Assert.ThrowsAsync<NetezzaException>(() => read);
            Assert.Contains("timeout", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(reader.IsClosed);
        await reader.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using var followUp = connection.CreateCommand("SELECT 1");
        await using var result = await followUp.ExecuteReaderAsync();
        Assert.True(await result.ReadAsync());
    }

    [Fact]
    public async Task CallerCancellation_DrainsResponse_AndConnectionRemainsUsable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        var options = new NzReplayOptions
        {
            DelayBeforeResponse = (sql, _) => sql.Contains("DIMDATE", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromMilliseconds(2000)
                : TimeSpan.Zero,
        };

        await using var server = NzReplayServer.Start(fixture, options);
        await using var connection = OpenConnection(server.Port);
        await using var command = connection.CreateCommand(fixture.Query);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(cancellation.Token);
            while (await reader.ReadAsync(cancellation.Token))
            {
            }
        });

        await using var followUp = connection.CreateCommand("SELECT 1");
        await using var followUpReader = await followUp.ExecuteReaderAsync();
        Assert.True(await followUpReader.ReadAsync());
    }

    [Fact]
    public async Task CommandTimeout_DuringAsyncRead_ThrowsTimeout_AndConnectionRemainsUsable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        var options = new NzReplayOptions
        {
            // Wide margin over the 1 s timeout: the timer callback must fire
            // before the delayed response even on a loaded CI runner.
            DelayBeforeResponse = (sql, _) => sql.Contains("DIMDATE", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromMilliseconds(4000)
                : TimeSpan.Zero,
        };

        await using var server = NzReplayServer.Start(fixture, options);
        await using var connection = OpenConnection(server.Port);
        await using var command = connection.CreateCommand(fixture.Query);
        command.CommandTimeout = 1;

        var stopwatch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<NetezzaException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }
        });
        stopwatch.Stop();

        Assert.Contains("timeout", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(800), $"elapsed {stopwatch.Elapsed}");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"elapsed {stopwatch.Elapsed}");

        await using var followUp = connection.CreateCommand("SELECT 1");
        await using var followUpReader = await followUp.ExecuteReaderAsync();
        Assert.True(await followUpReader.ReadAsync());
    }

    [Fact]
    public async Task CommandTimeout_DuringSyncRead_ThrowsTimeout_AndConnectionRemainsUsable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        var options = new NzReplayOptions
        {
            // Wide margin over the 1 s timeout: the timer callback must fire
            // before the delayed response even on a loaded CI runner.
            DelayBeforeResponse = (sql, _) => sql.Contains("DIMDATE", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromMilliseconds(4000)
                : TimeSpan.Zero,
        };

        await using var server = NzReplayServer.Start(fixture, options);
        await using var connection = OpenConnection(server.Port);
        using var command = connection.CreateCommand(fixture.Query);
        command.CommandTimeout = 1;

        var stopwatch = Stopwatch.StartNew();
        var error = Assert.Throws<NetezzaException>(() =>
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
            }
        });
        stopwatch.Stop();

        Assert.Contains("timeout", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(800), $"elapsed {stopwatch.Elapsed}");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"elapsed {stopwatch.Elapsed}");

        using var followUp = connection.CreateCommand("SELECT 1");
        using var followUpReader = followUp.ExecuteReader();
        Assert.True(followUpReader.Read());
    }

    [Fact]
    public async Task ExecuteNonQuery_WhileReaderIsOpen_FailsWithClearError()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var connection = OpenConnection(server.Port);

        await using var readerCommand = connection.CreateCommand(fixture.Query);
        await using var reader = await readerCommand.ExecuteReaderAsync();

        await using var other = connection.CreateCommand("SELECT 1");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await other.ExecuteNonQueryAsync());
        Assert.Contains("active operation", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
