# Timeout and Cancel

There are two independent timeouts:

| Setting | Scope | Default |
|---|---|---:|
| `Timeout` in the connection string | Opening the TCP/TLS connection | `15` s |
| `NzConnection.DefaultCommandTimeout` | Commands created by the connection | `60` s |
| `NzCommand.CommandTimeout` | One command, in seconds | Inherits the connection default |

`Timeout=0` or an invalid value in the connection string falls back to the
15-second connect default. A command timeout of `0` or
`Timeout.InfiniteTimeSpan` disables the command deadline.

## Per-command timeout

Each `NzCommand` supports a `CommandTimeout` property (in seconds). If the query does not complete within the timeout, the driver cancels the query and throws `NetezzaException` with a timeout message. The deadline covers the whole result stream, not only the first response byte; a streaming reader that is still open at the deadline is cancelled as well.

```csharp
using var cmd = conn.CreateCommand("SELECT * FROM heavy_query");
cmd.CommandTimeout = 10; // seconds
try
{
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
        Process(reader);
}
catch (NetezzaException ex) when (ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Query timed out after 10 seconds");
}
```

## Per-connection default timeout

Set a default timeout for all commands created from a connection:

```csharp
connection.DefaultCommandTimeout = TimeSpan.FromSeconds(30);

// Commands inherit the connection's default
using var cmd1 = conn.CreateCommand("SELECT 1");
Console.WriteLine(cmd1.CommandTimeout); // 30

// Per-command override still works
cmd1.CommandTimeout = 5;
```

If `DefaultCommandTimeout` is not set explicitly, the default is 60 seconds. A
command timeout of `0` means "no timeout". The connection-string `Timeout`
option is unrelated: it controls how long `Open`/`OpenAsync` may take.

## CancellationToken

All async methods accept `CancellationToken` for cooperative cancellation:

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
await using var reader = await cmd.ExecuteReaderAsync(cts.Token);
while (await reader.ReadAsync(cts.Token))
{
    // process
}
```

When a caller token cancels an async operation, the driver sends a cancel
request and drains the backend response up to `ReadyForQuery` before rethrowing
`OperationCanceledException`. This keeps the connection usable for the next
command instead of leaving a half-read protocol frame behind.

## Connection-level cancel

To cancel a running query without disposing the connection:

```csharp
connection.CancelQuery();
// or, without blocking the calling thread:
await connection.CancelQueryAsync();
```

This sends a cancel request to the Netezza server. Cancel requests are
serialized per connection, so a slow cancel on one connection does not delay
cancels on other connections. The connection remains open and can be used for
subsequent queries.

## One operation at a time

An `NzConnection` (like any ADO.NET connection) is not thread-safe. A command
owns the connection from the moment it is sent until its reader is closed or
reaches the end of the result stream. Starting another command while a reader
is still open throws `InvalidOperationException` with a clear message instead
of interleaving two protocol responses.

## How timeout works

1. A per-command deadline is started when the command is sent
2. On expiry, the driver sends a cancel request to the server
3. The async read token is cancelled so a blocked read returns promptly
4. The driver drains the cancelled response up to `ReadyForQuery`
5. `NetezzaException` is thrown to the caller
6. The connection remains usable (not closed)

The same deadline implementation is used by synchronous and asynchronous
commands, and by streaming readers for their whole lifetime.

## Best practices

- For interactive applications, use `CancellationToken` from the UI layer
- For batch processing, set `CommandTimeout` to a reasonable value for your workload
- A command timeout of `0` means "no timeout" (wait indefinitely); the
  connection-string `Timeout` still bounds only the open operation
- Timeouts that are too short can cause false positives on slow queries
- Timeouts that are too long can leave connections blocked
- Handle timeout failures as `NetezzaException`
