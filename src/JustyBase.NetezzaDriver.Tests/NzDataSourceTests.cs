using JustyBase.NetezzaDriver.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;
using System.Data.Common;

namespace JustyBase.NetezzaDriver.Tests;

[Trait("Category", "Unit")]
public sealed class NzDataSourceTests
{
    private static string ConnectionString(int port, string extra = "")
        => $"Host=127.0.0.1;Port={port};Database=JUST_DATA;User=replay;Password=replay;Timeout=5{extra}";

    private static async Task<NzReplayServer> StartServerAsync(NzReplayOptions? options = null)
        => NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);

    [Fact]
    public async Task OpenConnectionAsync_RunsQueriesOnReplayServer()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var dataSource = new NzDataSource(ConnectionString(server.Port));

        await using DbConnection connection = await dataSource.OpenConnectionAsync();
        Assert.IsType<NzConnection>(connection);
        Assert.IsType<NzConnection>(dataSource.CreateConnection());
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = fixture.Query;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        int rows = 0;
        while (await reader.ReadAsync())
            rows++;
        Assert.Equal(fixture.ExpectedRows, rows);
    }

    [Fact]
    public async Task OpenConnection_RunsQueriesOnReplayServer()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        await using var dataSource = new NzDataSource(ConnectionString(server.Port));

        using DbConnection connection = dataSource.OpenConnection();
        Assert.IsType<NzConnection>(connection);
        using DbCommand command = connection.CreateCommand();
        command.CommandText = fixture.Query;
        using DbDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
    }

    [Fact]
    public void Pooling_DefaultsToEnabled_WhenConnectionStringOmitsKey()
    {
        using var dataSource = new NzDataSource(
            "Host=127.0.0.1;Database=JUST_DATA;User=replay;Password=replay");
        var builder = new NzConnectionStringBuilder(dataSource.ConnectionString);
        Assert.True(builder.Pooling);
        using var connection = dataSource.CreateConnection();
        Assert.True(((NzConnection)connection).PoolingEnabled);
    }

    [Fact]
    public void Pooling_ExplicitFalse_IsHonored()
    {
        using var dataSource = new NzDataSource(
            "Host=127.0.0.1;Database=JUST_DATA;User=replay;Password=replay;Pooling=false");
        var builder = new NzConnectionStringBuilder(dataSource.ConnectionString);
        Assert.False(builder.Pooling);
        using var connection = dataSource.CreateConnection();
        Assert.False(((NzConnection)connection).PoolingEnabled);
    }

    [Fact]
    public async Task Pooling_DataSourcesShareTransparentPoolSessions()
    {
        NzConnection.ClearAllPools();
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        string connectionString = ConnectionString(server.Port);

        await using var first = new NzDataSource(connectionString);
        int queriesAfterFirstClose;
        await using (DbConnection connection = await first.OpenConnectionAsync())
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = fixture.Query;
            await using DbDataReader reader = await command.ExecuteReaderAsync();
            int rows = 0;
            while (await reader.ReadAsync())
                rows++;
            Assert.Equal(fixture.ExpectedRows, rows);
            await connection.CloseAsync();
            queriesAfterFirstClose = server.Queries.Count;
        }

        await using var second = new NzDataSource(connectionString);
        await using (DbConnection connection = await second.OpenConnectionAsync())
        {
            // Rent validation is a single SELECT 1 on the reused session; no handshake.
            Assert.Equal(queriesAfterFirstClose + 1, server.Queries.Count);
            Assert.Equal("SELECT 1", server.Queries[^1]);
            await connection.CloseAsync();
        }

        NzConnection.ClearAllPools();
    }

    [Fact]
    public async Task CreateCommand_IsBoundToNewUnopenedConnection()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Trim().Equals("SELECT 1", StringComparison.OrdinalIgnoreCase)
                ? BackendTestMessages.Success("SELECT 1")
                : null,
        };
        await using var server = await StartServerAsync(options);
        await using var dataSource = new NzDataSource(ConnectionString(server.Port));

        await using DbCommand command = dataSource.CreateCommand("SELECT 1");
        var connection = Assert.IsType<NzConnection>(command.Connection);
        Assert.Equal("SELECT 1", command.CommandText);
        Assert.Equal(ConnectionState.Closed, connection.State);

        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
        Assert.Contains("SELECT 1", server.Queries);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task CreateBatch_IsBoundToNewConnection_AndExecutes()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Contains("SELECT 1", StringComparison.Ordinal)
                ? BackendTestMessages.Success("SELECT 1")
                : null,
        };
        await using var server = await StartServerAsync(options);
        await using var dataSource = new NzDataSource(ConnectionString(server.Port));

        await using DbBatch batch = dataSource.CreateBatch();
        var connection = Assert.IsType<NzConnection>(batch.Connection);
        await connection.OpenAsync();
        batch.BatchCommands.Add(new NzBatchCommand("SELECT 1"));
        await batch.ExecuteNonQueryAsync();
        Assert.Contains("SELECT 1", server.Queries);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Builder_IsSnapshotted_AndLoggerFactoryIsPropagated()
    {
        var loggerFactory = new RecordingLoggerFactory();
        var builder = new NzConnectionStringBuilder
        {
            Host = "original-host",
            Database = "JUST_DATA",
            UserName = "replay",
            Password = "replay",
            LoggerFactory = loggerFactory,
        };
        await using var dataSource = new NzDataSource(builder);
        builder.Host = "changed-host";

        using var connection = dataSource.CreateConnection();
        Assert.Equal("original-host", connection.DataSource);
        Assert.True(loggerFactory.Created > 0);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Dispose_BlocksFurtherConnections_ButLeavesOpenConnectionsUsable()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        var dataSource = new NzDataSource(ConnectionString(server.Port));
        using var connection = dataSource.OpenConnection();

        dataSource.Dispose();

        Assert.Throws<ObjectDisposedException>(() => dataSource.CreateConnection());
        Assert.Throws<ObjectDisposedException>(() => dataSource.CreateCommand("SELECT 1"));
        Assert.Throws<ObjectDisposedException>(() => dataSource.CreateBatch());
        Assert.Equal(ConnectionState.Open, connection.State);

        using (var command = connection.CreateCommand())
        {
            command.CommandText = fixture.Query;
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DisposeAsync_BlocksFurtherConnections()
    {
        var dataSource = new NzDataSource(
            "Host=127.0.0.1;Database=JUST_DATA;User=replay;Password=replay");
        await dataSource.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => dataSource.CreateConnection());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await dataSource.OpenConnectionAsync());
    }

    [Fact]
    public async Task Constructor_ValidatesConnectionStringImmediately()
    {
        Assert.Throws<ArgumentNullException>(() => new NzDataSource((string)null!));
        Assert.Throws<ArgumentException>(() => new NzDataSource("   "));
        Assert.Throws<ArgumentNullException>(() => new NzDataSource((NzConnectionStringBuilder)null!));

        var invalidPort = Assert.Throws<NetezzaException>(() =>
            new NzDataSource("Host=h;Database=d;User=u;Password=p;Port=not-a-port"));
        Assert.DoesNotContain("not-a-port", invalidPort.Message, StringComparison.Ordinal);

        Assert.Throws<NetezzaException>(() =>
            new NzDataSource("Host=h;Database=d;Password=p"));
        Assert.Throws<NetezzaException>(() =>
            new NzDataSource("Host=h;Database=d;User=u;Password=p;UnknownOption=1"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Factory_CreateDataSource_ReturnsNzDataSource()
    {
        const string connectionString = "Host=h;Database=d;User=u;Password=p";
        NzFactory.Register();

        var fromInstance = NzFactory.Instance.CreateDataSource(connectionString);
        Assert.IsType<NzDataSource>(fromInstance);
        Assert.True(new NzConnectionStringBuilder(fromInstance.ConnectionString).Pooling);

        var factory = DbProviderFactories.GetFactory(NzFactory.InvariantName);
        var fromRegistered = factory.CreateDataSource(connectionString);
        Assert.IsType<NzDataSource>(fromRegistered);
        Assert.Equal(fromInstance.ConnectionString, fromRegistered.ConnectionString);
        await Task.CompletedTask;
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        internal int Created { get; private set; }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            Created++;
            return NullLogger.Instance;
        }

        public void Dispose()
        {
        }
    }
}
