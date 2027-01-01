# Timeout and Cancel

Timeout handling has two independent scopes: opening the connection and the
deadline for commands.

| Setting | Scope | Default |
|---|---|---:|
| `Timeout` in the connection string | Opening the TCP/TLS connection | `15` s |
| `NzConnection.DefaultCommandTimeout` | Commands created by the connection | `60` s |
| `NzCommand.CommandTimeout` | One command, in seconds | Inherits the connection default |

`Timeout=0` keeps the 15-second connect default; an invalid value is rejected
at construction. A command timeout of `0`, or
`DefaultCommandTimeout = Timeout.InfiniteTimeSpan`, disables the command
deadline.

## Per-command timeout

Each `NzCommand` supports a `CommandTimeout` property (in seconds). If the query
does not complete within the timeout, the driver cancels the query and throws
`NetezzaException` with a timeout message. The deadline covers the whole result
stream, not only the first response byte; a streaming reader that is still open
at the deadline is cancelled as well.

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

The execution paths accept `CancellationToken` for cooperative cancellation:
`OpenAsync`, `ExecuteReaderAsync`, `ExecuteScalarAsync`, `ExecuteNonQueryAsync`,
`ExecuteRowsAsync` and its enumeration, `ReadAsync`, transaction
`CommitAsync`/`RollbackAsync`, and `NzConnectionPool.RentAsync`.
`NzTransaction.DisposeAsync()` is asynchronous but takes no token. The catalog
helpers on `NzConnection.Meta` accept a token through their trailing
`CancellationToken` overloads.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
await using var reader = await cmd.ExecuteReaderAsync(cts.Token);
while (await reader.ReadAsync(cts.Token))
{
    // process
}
```

When a caller token cancels an async operation, the driver sends a cancel
request and tries to drain the backend response up to `ReadyForQuery` before
rethrowing `OperationCanceledException`. That keeps the connection usable for
the next command instead of leaving a half-read protocol frame behind.

Draining is only possible when the cancellation hits a safe point. If the token
fires while a protocol frame is partially consumed, or the drain times out or
fails, the driver marks the connection as faulted. It does not reinterpret the
remaining payload as a new message; reopen the connection instead of reusing it.

## Connection-level cancel

To cancel a running query without disposing the connection:

```csharp
connection.CancelQuery();
// or, without blocking the calling thread:
await connection.CancelQueryAsync();
```

This sends a cancel request to the Netezza server on a separate connection.
Cancel requests are serialized per connection, so a slow cancel on one
connection does not delay cancels on other connections. The connection remains
usable when the cancelled response is drained successfully; if the protocol
cannot be resynchronised, reconnect before issuing another command.

Cancel hardening details:

- The cancel socket dials the **connected endpoint of the session socket**,
  not a fresh DNS lookup of the host name.
- One 5-second deadline covers the dial, the write and reading the cancel
  socket until the server closes it, so a late cancel cannot leak into the
  next statement on the session.
- No cancel is sent for an idle session or after the complete answer has
  been received (`ReadyForQuery` processed): a cancel arriving after the
  end of a statement could abort an open transaction on the idle session.
- While a cancelled response is drained, a lost cancel is sent once more
  at half the drain deadline; the connection is only given up at the full
  deadline.
- A timeout/cancel surfacing through a reader or command carries SQLSTATE
  `57014` on the sync paths (`NetezzaException.SqlState`); async caller-token
  cancellation still surfaces as `OperationCanceledException` after the
  drain, as ADO.NET prescribes.

## One operation at a time

An `NzConnection` (like any ADO.NET connection) is not thread-safe. A command
owns the connection from the moment it is sent until its reader is closed or
reaches the end of the result stream. Starting another command while a reader is
still open throws `InvalidOperationException`:

```text
The connection already has an active operation (...).
NzConnection does not support concurrent commands on one connection;
close the active reader or wait for the running command to finish.
```

## How timeout works

1. A per-command deadline is started when the command is sent.
2. On expiry, the driver sends a cancel request to the server.
3. The read token is cancelled so a blocked read returns promptly.
4. The driver drains the cancelled response up to `ReadyForQuery`.
5. `NetezzaException` with `Command timeout` is thrown to the caller.
6. The connection remains usable **only if** the drain succeeded. Otherwise it
   is marked faulted and the next operation requires a reconnect.

The same deadline implementation is used by synchronous and asynchronous
commands, and by streaming readers for their whole lifetime.

## Errors you may see

| Failure | Surface |
|---|---|
| Command deadline expired | `NetezzaException("Command timeout")` |
| Caller token cancelled | `OperationCanceledException` after the cancel/drain attempt |
| Drain failed or protocol frame was partial | `NetezzaException` mentioning out-of-sync protocol or reconnect |
| Second command on a busy connection | `InvalidOperationException` with the active-operation message |

## Best practices

- For interactive applications, use `CancellationToken` from the UI layer.
- For batch processing, set `CommandTimeout` to a reasonable value for your workload.
- A command timeout of `0` means "no timeout" (wait indefinitely); the
  connection-string `Timeout` still bounds only the open operation.
- Timeouts that are too short can cause false positives on slow queries.
- Timeouts that are too long can leave connections blocked.
- Handle timeout failures as `NetezzaException` and cancellation as
  `OperationCanceledException`.
- If the driver reports that the protocol is out of sync, reopen the connection
  rather than retrying on the same session.
