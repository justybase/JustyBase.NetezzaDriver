# Migration guide

This guide covers moving to `JustyBase.NetezzaDriver` from another Netezza
driver and upgrading across the 1.12.x line. It is not a complete API reference;
see the other documents in `src/docs` for details.

## From ODBC or another ADO.NET driver

### Connection strings

The driver accepts the standard ADO.NET keywords and common cross-driver
aliases:

| Concept | Keys |
|---|---|
| Host | `Host`, `Server` |
| User | `User`, `Username` |
| Password | `Password`, `Pwd` |
| Database | `Database` |
| Port | `Port` (default `5480`) |
| Connect timeout | `Timeout` (seconds, default `15`) |
| TLS policy | `SslMode`, or the legacy `SecurityLevel` |
| CA bundle | `SslCertFilePath` |
| DBOS text encoding | `CharVarcharEncoding=latin1|utf8` |
| OS-user disclosure | `SendClientOsUser` (default `true`) |

`Timeout` bounds only `Open`/`OpenAsync`. Command timeouts are configured with
`NzConnection.DefaultCommandTimeout` or `NzCommand.CommandTimeout`.

`SslMode` and `SecurityLevel` are mutually exclusive. Prefer `SslMode`; the
values are `disable`, `prefer` (default), `require`, `verify-ca` and
`verify-full`. See [TLS and text encoding](tls_and_encoding.md).

### Parameters

Parameters are rendered as escaped SQL literals; there is no server-side Bind
or prepared-statement protocol. Named (`:name`, `@name`) and positional (`?`)
placeholders are supported, but positional parameters must be marked with
`IsPositional = true`, and the two styles cannot be mixed in one command.

If your old code relied on server-side parameter binding for very large values
or for repeated execution plans, review the generated SQL and the
`CommandTimeout` for those statements. See [Parameters](parameters.md).

### Result values

- `NUMERIC`/`DECIMAL` with declared precision up to 28 is returned as
  `decimal`; precision 29–38 is returned as exact server text (`string`).
- `CHAR` values from the binary DBOS path preserve the server's blank padding
  verbatim. If your old driver trimmed trailing spaces, use
  `GetString(i).TrimEnd(' ')` or `TRIM` in SQL for equivalent comparisons.
- `NCHAR`/`NVARCHAR` and the text protocol path are always UTF-8. DBOS
  `CHAR`/`VARCHAR` use `CharVarcharEncoding` (Latin-1 by default).
- `TIMETZ` is returned as a string with its offset, not as a `TimeSpan`.
- `UUID` is returned as a string; `GetGuid` throws for that column type.

See [Data types](data_types.md).

### Transactions

Only `ReadCommitted` (and `Unspecified`, mapped to it) is supported. Nested
transactions and other isolation levels throw. Use
`BeginTransaction`/`BeginTransactionAsync`, then `Commit`/`CommitAsync` or
`Rollback`/`RollbackAsync`. A connection runs one command at a time; close a
reader before starting another command.

### Bulk copy

`NzBulkCopy` is opt-in. It uses the external-table protocol for two or more
supported rows, falls back to row-by-row inserts for unsupported values, and
buffers source rows in memory before transfer. `BulkInsert=false` forces the
row-by-row path. See [Bulk inserts](bulk_copy.md).

## Upgrading within 1.12.x

### 1.12.2

- `SslCertFilePath` is now a PEM **CA bundle**, not a client certificate. Code
  that supplied a client certificate must be changed; the driver does not send
  client certificates.
- `SslMode=require` encrypts but does not validate the certificate by default.
  Use `verify-ca` or `verify-full` where validation is required.
- `SslMode` and `SecurityLevel` cannot be combined in one connection string.
- `Timeout=0` in a connection string now falls back to 15 seconds instead of
  producing an invalid/zero connect timeout.
- `FieldCount` is `0` for non-query results such as DDL.
- Only `ReadCommitted` transactions are supported; nested transactions and other
  isolation levels throw.
- `NUMERIC` values wider than `System.Decimal` are no longer silently rounded;
  they are returned as exact text.

### 1.12.3

- `GetColumnSchema()` caches its immutable collection per result set, and the
  cache is invalidated by `NextResult()`.
- Custom CA validation requires the server-authentication EKU on the leaf
  certificate.
- `GetTableSizesAsync()` handles exact `NUMERIC` skew text with invariant
  parsing.

### 1.12.4

- **CHAR padding:** DBOS `CHAR` values are returned verbatim, including the
  server's trailing blank padding. Update comparisons that assumed trimming.
- **Cancellation:** a caller `CancellationToken` now sends a cancel request and
  drains the response to `ReadyForQuery`. If a frame was partially consumed or
  the drain fails, the connection is marked faulted and must be reopened.
- **Timeouts:** `CommandTimeout` is one deadline for sync and async commands and
  covers the streaming reader's whole lifetime.
- **Concurrency:** starting a second command while a reader owns the connection
  throws `InvalidOperationException` with a clear message.
- **Transactions:** `NzTransaction` overrides `CommitAsync`, `RollbackAsync`
  and `DisposeAsync`; async callers no longer fall back to synchronous SQL.
- **Privacy:** `SendClientOsUser` defaults to `true` (historical behaviour). Set
  it to `false` to omit the local OS account from `_V_SESSION`.
- **Cancellation API:** `CancelQueryAsync()` is available for non-blocking
  cancellation; `CancelQuery()` before `Open()` is a safe no-op.
- **TIMETZ:** a stored zero zone renders as `+00`, not `-00`.

## Migration checklist

1. Replace client-certificate TLS configuration with `SslMode` plus
   `SslCertFilePath` pointing at a CA bundle.
2. Decide whether the local OS account may be disclosed; set
   `SendClientOsUser=false` if not.
3. Search for `CHAR` comparisons and add explicit trimming where the old
   behaviour was assumed.
4. Review `NUMERIC(29..38)` columns: they are strings, not `decimal`.
5. Ensure each connection runs one command at a time; do not share a connection
   between concurrent tasks.
6. Replace blocking waits on async transaction methods with
   `CommitAsync`/`RollbackAsync`.
7. Review command timeouts: the deadline now covers the reader lifetime, not
   just the first response.
8. If you enable debug logging, treat SQL text and result values as sensitive.
9. Re-run integration tests, especially TLS, CHAR/VARCHAR encoding, NUMERIC,
   cancellation and transaction paths.
