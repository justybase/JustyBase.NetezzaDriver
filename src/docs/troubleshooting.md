# Troubleshooting and FAQ

## The connection opens, but every command times out

`Timeout` in the connection string controls only `Open`/`OpenAsync`. Command
execution is bounded by `NzConnection.DefaultCommandTimeout` (60 seconds by
default) or `NzCommand.CommandTimeout`. Set one of those explicitly:

```csharp
connection.DefaultCommandTimeout = TimeSpan.FromMinutes(5);
// or
command.CommandTimeout = 300; // seconds; 0 disables the deadline
```

A command timeout surfaces as `NetezzaException("Command timeout")`. Starting a
second command while a reader is still open produces
`InvalidOperationException` instead.

## TLS fails with a certificate or host-name error

Check the policy first:

- `SslMode=require` encrypts but does not validate the server certificate.
- `verify-ca` validates the chain; `verify-full` also validates the host name.
- `SslCertFilePath` is a **PEM CA bundle**, not a client certificate.
- A custom CA must be trusted for server authentication; the leaf certificate
  must carry the server-authentication EKU.
- `RejectUnauthorized=false` is accepted only for `disable`, `prefer` and
  `require`; it cannot weaken `verify-ca` or `verify-full`.

For a private lab, confirm that the host name in the certificate matches the
`Host` you use, or switch to `verify-ca` while testing. See
[TLS and text encoding](tls_and_encoding.md).

## Text looks garbled (mojibake)

DBOS `CHAR`/`VARCHAR` values use `CharVarcharEncoding`, which defaults to
`latin1`. If the database stores those columns as UTF-8, set
`CharVarcharEncoding=utf8` in the connection string or builder.
`NCHAR`/`NVARCHAR` and the text protocol path are always UTF-8.

## CHAR comparisons stopped matching after upgrading

Since 1.12.4, DBOS `CHAR` values preserve the server's blank padding verbatim.
Compare against padded values, or trim explicitly:

```csharp
var value = reader.GetString(0).TrimEnd(' ');
```

or use `TRIM(column)` in SQL. See [Data types](data_types.md).

## `InvalidCastException` when reading a value

- A database `NULL` read through a non-nullable getter throws. Check
  `reader.IsDBNull(ordinal)` first.
- A `UUID` column is returned as `string`; `GetGuid` throws for it. Use
  `GetString` and parse.
- `NUMERIC` with declared precision 29–38 is returned as exact `string`, not
  `decimal`.
- If a value is outside `System.Decimal` range and the column precision was not
  known at metadata time, the driver throws with a hint to cast the column to
  `NUMERIC(38,s)`.

## `The connection already has an active operation (...)`

`NzConnection` is not thread-safe and allows one operation at a time. A command
owns the connection until its reader is closed or fully consumed. Close the
active reader, dispose the previous command, or use a separate connection (or a
pool) for concurrent work. See [Timeout and cancel](timeout_and_cancel.md).

## `Connection protocol out of sync ... Reconnect required`

The driver detected that the backend response could not be safely drained or
that a frame was only partially consumed. This can happen when a cancellation
token fires in the middle of a protocol frame, when a drain times out, or when a
connection is reused after a failed operation. The session is marked faulted;
close and reopen the connection instead of retrying on it.

## `Missing value for SQL parameter` / `provided but not used`

The SQL parser only recognizes `:name`, `@name` and `?` outside string literals,
dollar-quoted strings, quoted identifiers, comments and `::` casts. Common
causes:

- the parameter name does not match the placeholder (matching is
  case-insensitive, but the prefix must be consistent);
- the placeholder is inside a literal or comment and is intentionally ignored;
- a named and a positional parameter are mixed in one command;
- the command is reused with a different statement but the old
  `Parameters` collection was not updated (`cmd.Parameters.Clear()`).

See [Parameters](parameters.md).

## Nested transaction or isolation-level error

Netezza transactions are `READ COMMITTED` only. `BeginTransaction` with another
isolation level throws `NotSupportedException`; a second `BeginTransaction` on
the same connection throws `InvalidOperationException`. Commit or roll back the
active transaction first. `ChangeDatabase` is also rejected while a transaction
is active.

## Bulk copy used row-by-row inserts

`NzBulkCopy` uses the external-table path only for two or more rows whose values
can be represented safely. It falls back to row-by-row inserts for:

- `byte[]` and other binary/LOB values;
- `float`/`double` `NaN`, `Infinity` or `-Infinity`;
- characters below `0x20` other than tab, CR and LF;
- invalid UTF-16;
- one-row batches.

`BulkInsert=false` forces the fallback for every write. This is expected
behaviour, not an error. See [Bulk inserts](bulk_copy.md).

## Catalog metadata calls fail or return nothing

`NzConnection.Meta` is async-only (each method has a `CancellationToken`
overload) and runs commands on the connection, so it follows the
one-operation rule. Some
catalog views are version-dependent; methods such as `GetQueryHistoryAsync`,
`GetOrganizeColumnsAsync`, `GetTableKeysAsync`, `GetTableCommentAsync` and
`GetTableOwnerAsync` return an empty result or `null` when the view is absent
(`42P01`). See [Metadata API](metadata_api.md).

## `Pooling=true` does not pool my connections

`Pooling=true` enables transparent pooling for `NzConnection`; without it (the
default for a bare connection string) each `Open()` creates a fresh physical
session. Check that the keyword is spelled `Pooling=true` and that it is still
present in the connection string used to open the connection (a builder-created
`NzConnectionStringBuilder` defaults to pooling unless `Pooling=false` is set).
If you need min-size maintenance or explicit `RentAsync`/`DisposeAsync`
lifetimes, use `NzConnectionPool`; see [Connection pooling](pooling.md) and
[Connection options](connection_options.md#pooling).

## Dapper `QueryMultiple` fails

`QueryMultiple` is supported through `NzDataReader.NextResult()`, including
multiple statements in one command. Make sure the SQL uses a separator supported
by Netezza and that each statement actually returns a result set. The Dapper
example project focuses on single-result queries; see its README for the tested
surface.

## How do I enable driver logs?

Pass an `ILoggerFactory` to `NzConnection`. `Debug` logs include SQL text, row
values and raw protocol payloads, so treat them as sensitive. See
[Logging](logging.md).
