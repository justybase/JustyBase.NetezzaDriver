# Connection Pooling

`NzConnectionPool` provides a thread-safe, semaphore-based connection pool for reusing Netezza connections.

For transparent per-connection pooling with `Pooling=true`, see the
[Pooling section of the connection options](connection_options.md#pooling).
`NzConnectionPool`, described below, is the explicit pool with min-size
maintenance and checkout validation intervals.

## `DbDataSource` (`NzDataSource`)

`NzDataSource` derives from `System.Data.Common.DbDataSource` and creates
`NzConnection` instances from one connection string. It does not own a
separate pool: connections use the transparent, process-wide pool shared by
connection string. `Pooling=true` is added when the connection string has no
`Pooling` key; an explicit `Pooling=false` is honored. `CreateCommand` and
`CreateBatch` return objects bound to a new, unopened connection
(`command.Connection` / `batch.Connection`). The builder constructor
snapshots the builder, including `LoggerFactory` (the explicit
`NzConnectionPool` does not propagate the logger factory).

```csharp
await using var dataSource = new NzDataSource(
    "Host=host;Database=db;User=user;Password=pass;MaxPoolSize=10");

await using var connection = await dataSource.OpenConnectionAsync();
```

Disposing the data source only blocks new `CreateConnection`, `CreateCommand`,
`CreateBatch`, `OpenConnection` and `OpenConnectionAsync` calls; connections
already handed out keep working, and idle sessions in the shared transparent
pool are not closed. Call `NzConnection.ClearPool` / `ClearAllPools` when idle
sessions should be closed. `NzFactory.CreateDataSource(connectionString)`
(and the registered `DbProviderFactory.CreateDataSource`) returns an
`NzDataSource`.

## Transparent pooling and reader lifecycle

Transparent pooling (`Pooling=true`) has no min-size maintenance; it rents and
returns physical sessions per `NzConnection`. Synchronous and asynchronous
`Open`/`OpenAsync` callers waiting for capacity share a single FIFO queue. A
returned session wakes the head waiter and is handed to it even when the pool
is at `MaxPoolSize`; cancellation or `PoolTimeout` removes only the waiter that
gave up. The pool key includes the OS identity and `KRB5CCNAME` in addition to
the connection string, so different ambient Kerberos identities in one process
never share a session. See [connection_options.md](connection_options.md#pooling).

A reader keeps the connection reserved until it is closed or disposed, even
after the last row was read. Dispose it in every path. A reader opened with
`CommandBehavior.CloseConnection` closes its connection when the reader is
closed or disposed, returning a healthy session to the pool. Disposing an
older reader cannot release a lease held by a newer command, and closing the
connection invalidates its active reader and statement deadline so a deadline
from a previous execution cannot take over a reopened session.

## Features

- Configurable minimum and maximum pool size
- Connection idle timeout (connections idle longer than this are closed)
- Connection max lifetime (connections older than this are replaced)
- Background maintenance timer that cleans idle connections every 30 seconds
- Connection validation via `SELECT 1` on checkout when the configured idle
  interval has elapsed
- Automatic rollback of open transactions when connections are returned

## Basic usage

```csharp
var pool = new NzConnectionPool(
    host: "netezza-host",
    database: "mydb",
    user: "admin",
    password: "password",
    port: 5480,
    minPoolSize: 1,
    maxPoolSize: 10,
    connectionIdleTimeoutSeconds: 30
);

// Rent a connection
await using var pooled = await pool.RentAsync();
await using var cmd = pooled.Connection.CreateCommand("SELECT 1");
var result = await cmd.ExecuteScalarAsync();
Console.WriteLine(result);

// Connection is automatically returned to pool when DisposeAsync completes
```

## Using await using for auto-return

```csharp
await using (var c = await pool.RentAsync())
{
    await using var cmd = c.Connection.CreateCommand("SELECT count(*) FROM users");
    Console.WriteLine(await cmd.ExecuteScalarAsync());
}
// c.DisposeAsync() returns the connection to the pool
```

## Configuration via NzConnectionStringBuilder

```csharp
var builder = new NzConnectionStringBuilder
{
    Host = "netezza-host",
    Database = "mydb",
    UserName = "admin",
    Password = "password",
    Port = 5480,
    // NzConnectionPool always pools; these keys configure its sizing.
    MinPoolSize = 2,
    MaxPoolSize = 20,
    ConnectionIdleTimeout = 60,
    ConnectionLifetime = 300,
    ConnectionValidationInterval = 60
};

var pool = new NzConnectionPool(builder);
```

## Pool parameters

The direct constructor
`NzConnectionPool(host, database, user, password, port, minPoolSize,
maxPoolSize, connectionIdleTimeoutSeconds, connectionLifetimeSeconds)` accepts
these parameters:

| Parameter | Default | Description |
|-----------|---------|-------------|
| `minPoolSize` | `0` | Minimum number of connections to maintain in the pool |
| `maxPoolSize` | `10` | Maximum number of connections allowed in the pool |
| `connectionIdleTimeoutSeconds` | `30` | Seconds before an idle connection is closed |
| `connectionLifetimeSeconds` | `0` | Max lifetime in seconds (0 = unlimited) |

The direct constructor always uses the default 30-second validation interval.
To configure validation, use `NzConnectionPool(NzConnectionStringBuilder)`:

| Builder property | Default | Description |
|------------------|---------|-------------|
| `MinPoolSize` | `0` | Minimum number of connections to maintain in the pool |
| `MaxPoolSize` | `10` | Maximum number of connections allowed in the pool |
| `ConnectionIdleTimeout` | `30` | Seconds before an idle connection is closed |
| `ConnectionLifetime` | `0` | Max lifetime in seconds (0 = unlimited) |
| `ConnectionValidationInterval` | `30` | Probe idle connections after this many idle seconds; 0 validates every checkout |

`ConnectionValidationInterval` has no equivalent parameter on the direct
constructor. The builder path also copies connection-level options (TLS,
encoding, timeout, bulk insert and OS-user disclosure) to every physical
connection.

## Diagnostics

The pool does not currently propagate `NzConnectionStringBuilder.LoggerFactory`
to physical connections. If you need driver logs, create and instrument
`NzConnection` instances directly. See [logging.md](logging.md).

Properties available at runtime:

| Property | Description |
|----------|-------------|
| `ActiveCount` | Number of connections currently rented out |
| `IdleCount` | Number of connections available in the pool |
| `MaxPoolSize` | Maximum pool capacity |

## Pool lifecycle

```csharp
// Create
var pool = new NzConnectionPool(...);

// Use
await using var c = await pool.RentAsync();
// ... use connection ...
await c.DisposeAsync();  // returns to pool

// Clear all idle connections
await pool.ClearAsync();

// Dispose entire pool (closes all idle + active connections)
await pool.DisposeAsync();
```

## Rollback on return

When a connection is returned to the pool, if it has an open transaction (`InTransaction == true`), the pool automatically executes `ROLLBACK` before returning the connection to the idle queue. If the rollback fails, the connection is closed and a new one will be created on the next `RentAsync`.

## Thread safety

`NzConnectionPool` is fully thread-safe:
- `RentAsync` uses a `SemaphoreSlim` to limit concurrent connections
- `_idle` uses `ConcurrentQueue<IdleConnection>`
- `_active` uses `ConcurrentDictionary<NzConnection, byte>` (keyed by the
  physical connection instance, because replay/test connections can share a
  server pid of `-1`)
- All counters use `Interlocked` operations

## Performance notes

- Pool validation uses an asynchronous `SELECT 1` probe when a connection is checked. The default interval is `30` seconds: a connection that has been idle for less than 30 seconds is checked out without a probe. Set `ConnectionValidationInterval = 0` to validate on every checkout; disconnected connections may then be discovered on the next command.
- The maintenance timer runs every 30 seconds on a thread-pool thread.
