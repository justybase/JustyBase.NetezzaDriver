namespace JustyBase.NetezzaDriver.Tests;

[Collection("Sequential")]
[Trait("Category", "Integration")]
public sealed class CancellationAndTransactionLiveTests
{
    // Deliberately slow; mirrors CommandTimeoutTest/AsyncTests. On the lab
    // appliance it needs more than the 2-second deadline used below.
    private const string HeavySql =
    """
        SELECT F1.PRODUCTKEY, COUNT(DISTINCT (F1.PRODUCTKEY / F2.PRODUCTKEY))
        FROM
        ( SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY LIMIT 30000) F1,
        ( SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY LIMIT 30000) F2
        GROUP BY 1
        LIMIT 500
    """;

    [Fact]
    public async Task AsyncTransaction_CommitRollbackAndDispose_OnLiveServer()
    {
        await using var connection = Open();

        await using (var transaction = (NzTransaction)await connection.BeginTransactionAsync())
        {
            await using var command = connection.CreateCommand(
                "SELECT COUNT(*) FROM JUST_DATA..FACTPRODUCTINVENTORY");
            Assert.NotNull(await command.ExecuteScalarAsync());
            await transaction.CommitAsync();
        }

        await using (var transaction = (NzTransaction)await connection.BeginTransactionAsync())
        {
            await transaction.RollbackAsync();
        }

        await using (var transaction = (NzTransaction)await connection.BeginTransactionAsync())
        {
            // DisposeAsync without an explicit completion must roll back.
        }

        await using var check = connection.CreateCommand("SELECT 42");
        Assert.Equal(42, Convert.ToInt32(await check.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task CallerCancellation_DrainsAndKeepsLiveConnectionUsable()
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand(HeavySql);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(cancellation.Token);
            while (await reader.ReadAsync(cancellation.Token))
            {
            }
        });

        await using var followUp = connection.CreateCommand("SELECT 42");
        Assert.Equal(42, Convert.ToInt32(await followUp.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task CommandTimeout_DuringLiveRead_ThrowsAndKeepsConnectionUsable()
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand(HeavySql);
        command.CommandTimeout = 2;

        var error = await Assert.ThrowsAsync<NetezzaException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }
        });
        Assert.Contains("timeout", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var followUp = connection.CreateCommand("SELECT 42");
        Assert.Equal(42, Convert.ToInt32(await followUp.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task SecondReader_OnLiveConnection_FailsWithClearError()
    {
        await using var connection = Open();
        await using var first = connection.CreateCommand(
            "SELECT * FROM JUST_DATA..FACTPRODUCTINVENTORY LIMIT 10000");
        await using var reader = await first.ExecuteReaderAsync();

        await using var second = connection.CreateCommand("SELECT 1");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await second.ExecuteReaderAsync());
        Assert.Contains("active operation", error.Message, StringComparison.OrdinalIgnoreCase);

        await reader.DisposeAsync();

        await using var followUp = connection.CreateCommand("SELECT 42");
        Assert.Equal(42, Convert.ToInt32(await followUp.ExecuteScalarAsync()));
    }

    private static NzConnection Open()
    {
        var connection = new NzConnection(
            Config.UserName,
            Config.Password,
            Config.Host,
            Config.DbName,
            Config.Port)
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
        };
        connection.Open();
        return connection;
    }
}
