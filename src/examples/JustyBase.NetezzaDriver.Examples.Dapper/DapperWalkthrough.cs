using Dapper;
using JustyBase.NetezzaDriver;

namespace JustyBase.NetezzaDriver.Examples;

/// <summary>
/// A small end-to-end Dapper walkthrough: DDL/insert via <c>Execute</c>,
/// strongly typed <c>Query</c> mapping, anonymous and dynamic parameters,
/// <c>IN</c> list expansion, aggregates and transactions.
/// </summary>
internal static class DapperWalkthrough
{
    private const string TableName = "DAPPER_DEMO_CUSTOMERS";

    public static async Task RunAsync()
    {
        await using var connection = await ConnectionSettings.OpenAsync();
        Console.WriteLine(
            $"Connected to {ConnectionSettings.Host}:{ConnectionSettings.Port}/" +
            $"{ConnectionSettings.Database} as {ConnectionSettings.User}.");

        // Dapper only needs a normal ADO.NET connection. The driver renders
        // @name/:name placeholders as escaped SQL literals, so Dapper's
        // parameter objects work without a custom type handler.
        await connection.ExecuteAsync(
            $"""
            CREATE TEMP TABLE {TableName} (
                ID INTEGER,
                NAME VARCHAR(100),
                BALANCE NUMERIC(12,2),
                CREATED_AT TIMESTAMP
            )
            """);

        var seed = new[]
        {
            new { Id = 1, Name = "Alice", Balance = 1250.50m, CreatedAt = new DateTime(2024, 1, 15, 9, 30, 0) },
            new { Id = 2, Name = "Bob", Balance = 640.00m, CreatedAt = new DateTime(2024, 2, 2, 14, 5, 0) },
            new { Id = 3, Name = "Charlie", Balance = 2100.75m, CreatedAt = new DateTime(2024, 3, 21, 8, 0, 0) },
            new { Id = 4, Name = "Dana", Balance = 95.25m, CreatedAt = new DateTime(2024, 4, 4, 18, 45, 0) },
        };

        int inserted = await connection.ExecuteAsync(
            $"""
            INSERT INTO {TableName} (ID, NAME, BALANCE, CREATED_AT)
            VALUES (@Id, @Name, @Balance, @CreatedAt)
            """,
            seed);
        Console.WriteLine($"Inserted {inserted} rows.");

        // Dapper's default type map is case-insensitive; aliases keep the
        // mapping obvious even when the server folds unquoted names to upper
        // case.
        var customers = (await connection.QueryAsync<Customer>(
            $"""
            SELECT ID AS Id, NAME AS Name, BALANCE AS Balance, CREATED_AT AS CreatedAt
            FROM {TableName}
            WHERE BALANCE >= @MinBalance
            ORDER BY ID
            """,
            new { MinBalance = 500m })).ToList();
        Console.WriteLine($"Balances >= 500 ({customers.Count} rows):");
        foreach (var customer in customers)
        {
            Console.WriteLine($"  {customer.Id}: {customer.Name} = {customer.Balance:F2}");
        }

        var alice = await connection.QueryFirstOrDefaultAsync<Customer>(
            $"""
            SELECT ID AS Id, NAME AS Name, BALANCE AS Balance, CREATED_AT AS CreatedAt
            FROM {TableName}
            WHERE ID = @Id
            """,
            new { Id = 1 });
        Console.WriteLine($"QueryFirstOrDefault(Id=1): {alice?.Name ?? "(not found)"}");

        // DynamicParameters is useful when the filter set is built at runtime.
        var filters = new DynamicParameters();
        filters.Add("MinBalance", 1000m);
        var highValue = (await connection.QueryAsync<Customer>(
            $"""
            SELECT ID AS Id, NAME AS Name, BALANCE AS Balance, CREATED_AT AS CreatedAt
            FROM {TableName}
            WHERE BALANCE >= @MinBalance
            ORDER BY BALANCE DESC
            """,
            filters)).ToList();
        Console.WriteLine($"DynamicParameters rows: {highValue.Count}.");

        // Dapper expands the list into (@Ids1, @Ids2); the driver substitutes
        // each generated placeholder independently.
        var ids = new[] { 1, 3 };
        var selected = (await connection.QueryAsync<Customer>(
            $"""
            SELECT ID AS Id, NAME AS Name, BALANCE AS Balance, CREATED_AT AS CreatedAt
            FROM {TableName}
            WHERE ID IN @Ids
            ORDER BY ID
            """,
            new { Ids = ids })).ToList();
        Console.WriteLine($"IN @Ids rows: {selected.Count}.");

        var total = await connection.ExecuteScalarAsync<decimal>(
            $"SELECT SUM(BALANCE) FROM {TableName}");
        Console.WriteLine($"Total balance: {total:F2}.");

        int updated = await connection.ExecuteAsync(
            $"UPDATE {TableName} SET BALANCE = BALANCE + @Delta WHERE ID = @Id",
            new { Delta = 100m, Id = 2 });
        Console.WriteLine($"Updated {updated} row(s).");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            try
            {
                await connection.ExecuteAsync(
                    $"UPDATE {TableName} SET BALANCE = BALANCE * 2 WHERE ID = @Id",
                    new { Id = 1 },
                    transaction);
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }
        Console.WriteLine("Committed a transaction through Dapper.");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await connection.ExecuteAsync(
                $"DELETE FROM {TableName} WHERE ID = @Id",
                new { Id = 2 },
                transaction);
            await transaction.RollbackAsync();
        }

        long kept = await connection.ExecuteScalarAsync<long>(
            $"SELECT COUNT(*) FROM {TableName} WHERE ID = @Id",
            new { Id = 2 });
        Console.WriteLine($"After rollback, row 2 still present: {kept == 1}.");

        // Session-scoped temp table: closing the connection drops it.
        Console.WriteLine("Dapper walkthrough completed.");
    }

    public sealed class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public decimal Balance { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}

internal static class ConnectionSettings
{
    public static string Host { get; } = Required("NZ_DEV_HOST");
    public static string Database { get; } = Required("NZ_DEV_DB");
    public static string User { get; } = Required("NZ_DEV_USER");
    public static string Password { get; } = Required("NZ_DEV_PASSWORD");
    public static int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("NZ_DEV_PORT"), out int port)
        ? port
        : 5480;

    public static async Task<NzConnection> OpenAsync()
    {
        var connection = new NzConnection(User, Password, Host, Database, Port);
        await connection.OpenAsync();
        return connection;
    }

    private static string Required(string name)
    {
        return Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"{name} environment variable is not set.");
    }
}
