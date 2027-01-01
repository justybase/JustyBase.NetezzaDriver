[![JustyBase Netezza ADO.NET driver](https://raw.githubusercontent.com/justybase/JustyBase.NetezzaDriver/master/images/netezza-driver-badge.png)](https://www.nuget.org/packages/JustyBase.NetezzaDriver)

[![NuGet version](https://img.shields.io/nuget/v/JustyBase.NetezzaDriver)](https://www.nuget.org/packages/JustyBase.NetezzaDriver)
[![NuGet downloads](https://img.shields.io/nuget/dt/JustyBase.NetezzaDriver)](https://www.nuget.org/packages/JustyBase.NetezzaDriver)
[![CI](https://github.com/justybase/JustyBase.NetezzaDriver/actions/workflows/ci.yml/badge.svg)](https://github.com/justybase/JustyBase.NetezzaDriver/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/LICENSE)
[![.NET 8 | 9 | 10 | 11](https://img.shields.io/badge/.NET-8.0%20%7C%209.0%20%7C%2010.0%20%7C%2011.0-512BD4)](https://dotnet.microsoft.com/)

A **pure managed ADO.NET driver** for IBM Netezza Performance Server (NPS).
No ODBC bridge, no native client library, and no platform-specific runtime
dependency — just a .NET assembly that speaks the Netezza wire protocol.

The implementation follows the behaviour of [nzpy](https://github.com/IBM/nzpy)
and the wire-protocol conventions established by
[Npgsql](https://github.com/npgsql/npgsql), with additional Netezza-specific
metadata, diagnostics and performance work.

**Jump to:** [Installation](#installation) · [Quick start](#quick-start) ·
[Features](#feature-overview) · [Connection configuration](#connection-configuration) ·
[Documentation](#documentation)

---

## Installation

```bash
dotnet add package JustyBase.NetezzaDriver
```

Or with the Package Manager:

```powershell
Install-Package JustyBase.NetezzaDriver
```

## Quick start

### Synchronous

```csharp
using JustyBase.NetezzaDriver;

using var connection = new NzConnection("user", "password", "host", "database");
connection.Open();

using var command = connection.CreateCommand("SELECT 'Hello from Netezza' AS msg");
using var reader = command.ExecuteReader();

while (reader.Read())
{
    Console.WriteLine(reader.GetString(0));
}
```

### Asynchronous

```csharp
using JustyBase.NetezzaDriver;

await using var connection = new NzConnection("user", "password", "host", "database");
await connection.OpenAsync();

await using var command = connection.CreateCommand("SELECT 'Hello async' AS msg");
await using var reader = await command.ExecuteReaderAsync();

while (await reader.ReadAsync())
{
    Console.WriteLine(reader.GetString(0));
}
```

## Why this driver

- **100% managed code** — works on Windows, Linux and macOS without installing
  an IBM client.
- **Familiar ADO.NET surface** — `DbConnection`, `DbCommand`, `DbDataReader`,
  `DbTransaction` and `DbParameter`.
- **Sync and async** — execution paths accept `CancellationToken` for cooperative cancellation.
- **Built for large result sets** — streaming readers, mapped row enumeration,
  bounded allocation and optional lazy column decoding.
- **Production features included** — connection pooling, TLS, command timeouts,
  query cancellation, catalog introspection and structured server diagnostics.
- **AOT-friendly** — the package is marked `IsAotCompatible`.

## Supported frameworks

| Package target | Status |
|---|---|
| .NET 8 | Supported |
| .NET 9 | Supported |
| .NET 10 | Supported |
| .NET 11 | Supported |

## Feature overview

| Capability | Supported | Notes |
|---|:---:|---|
| Synchronous ADO.NET | ✅ | `Open`, `ExecuteReader`, `ExecuteScalar`, `ExecuteNonQuery` |
| Asynchronous ADO.NET | ✅ | `OpenAsync`, `ExecuteReaderAsync`, `ReadAsync`, cancellation tokens |
| Named parameters | ✅ | `:name` and `@name` |
| Positional parameters | ✅ | `?` |
| Connection pooling | ✅ | Transparent (`Pooling=true`), `NzDataSource : DbDataSource` and explicit `NzConnectionPool`; dirty-session rejection, validation, lifetime |
| Transactions | ✅ | `Serializable` (actual NPS mode), aborted-state tracking (`25P02`/`40000`/`08007`), no nesting |
| Column metadata | ✅ | Standard schema plus `ProviderType`, `TypeModifier`, declared type |
| Catalog introspection | ✅ | Schemas, tables, columns, views, procedures, keys, sizes, sessions |
| Standard `GetSchema` collections | ✅ | `MetaDataCollections`, `Restrictions`, `DataSourceInformation`, `Databases`, `Tables`, `Columns`, keys, … |
| `DbBatch` / `DbDataAdapter` | ✅ | One round trip per batch; per-command `RecordsAffected` |
| Exact `NUMERIC(38)` reading | ✅ | `GetSqlDecimal` / `GetBigInteger` — no silent rounding |
| Command timeout | ✅ | Per connection and per command, covering the reader lifetime |
| Query cancellation | ✅ | `CancelQuery`, `CancelQueryAsync` and `CancellationToken` |
| TLS / certificate validation | ✅ | `sslmode=disable/prefer/require/verify-ca/verify-full` |
| Binary text encoding | ✅ | `CharVarcharEncoding=latin1/latin9/utf8` for DBOS `CHAR`/`VARCHAR` |
| Streaming rows | ✅ | Reader and mapped async enumeration |
| Bulk copy | ✅ | `NzBulkCopy` uses the external-table protocol with row-by-row fallback, streaming and optional load-log diagnostics |
| Structured server errors | ✅ | SQLSTATE, severity, detail, hint, raw response |
| AOT compatibility | ✅ | `IsAotCompatible=true` |
| Netezza data types | ✅ | Numeric, text, temporal, interval, bytea and more |

## Connection configuration

```csharp
// Direct constructor
new NzConnection("user", "password", "host", "database");
new NzConnection("user", "password", "host", "database", port: 5480);

// TLS with the cross-driver sslmode spelling
new NzConnection(
    "Host=host;Database=db;User=user;Password=pass;" +
    "SslMode=verify-full;SslCertFilePath=C:\\certs\\netezza-ca.pem");

// Connection string builder
var builder = new NzConnectionStringBuilder
{
    Host = "host",
    Database = "db",
    UserName = "user",
    Password = "pass",
    Port = 5480,
    BulkInsert = true,   // NzBulkCopy external-table transfer (default)
    HonorDeclaredExternalPaths = false, // opt-in compatibility mode; keep false for confinement
    SslMode = SslMode.VerifyFull,
    SslCertFilePath = @"C:\certs\netezza-ca.pem",
    CharVarcharEncoding = CharEncoding.Latin1,
};

using var connection = new NzConnection(builder.ConnectionString);
connection.Open();
```

Pooling comes in two forms. With `Pooling=true` in the connection string,
`NzConnection` pools transparently: `Close()` returns a clean session to a
process-wide pool and the next `Open()` reuses it (validated with
`SELECT 1`, bounded by `MaxPoolSize`/`PoolTimeout`, idle sessions pruned by
`ConnectionIdleTimeout`/`ConnectionLifetime`; `NzConnection.ClearPool(conn)`
and `ClearAllPools()` close idle sessions). A session a statement may have
changed (SET, temp objects, unknown verbs), one left in an aborted
transaction, or one closed mid-statement is closed physically instead of
being pooled. Without `Pooling=true` (the default for a bare connection
string), every `Open()` is a fresh physical session. The explicit
`NzConnectionPool` object remains available with min-size maintenance,
checkout validation and lifetime rules; the two mechanisms compose because
the explicit pool strips the `Pooling` key from its physical connections.

Connection strings are validated strictly at construction: unknown keys,
malformed or out-of-range values for known keys, and conflicting alias
values (`User` vs `Username`, differing) are rejected before any network
I/O, with messages that name the key but never echo its value. See
[`src/docs/connection_options.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/connection_options.md)
for the full option list, including `TcpKeepAlive*` tuning.

## Known limitations and ecosystem

The driver deliberately focuses on the ADO.NET core. It does **not** include:

- an EF Core provider, DI registration helpers or health checks;
- server-side prepared statements or a binary Bind protocol — parameters are
  rendered as escaped SQL literals before execution (`Prepare()` validates
  and caches the client-side template only);
- element-wise decoding for array and JSON/JSONB columns — they surface as
  raw payload text (JSON-family text is decoded UTF-8/Latin-9 automatically);
  cast or extract values in SQL;
- automatic width inference for `IAsyncEnumerable` streaming bulk copy — set
  `StreamingColumnWidths` before passing an asynchronous row source;
  `WriteToServerStreamingAsync(DbDataReader)` derives widths from a bounded
  reader schema instead;

A connection allows one active operation. Starting a second command while a
reader owns the connection throws `InvalidOperationException` instead of
interleaving protocol responses. Cancellation requests use a separate plaintext
socket even for TLS sessions; see [SECURITY.md](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/SECURITY.md).

Pass `CommandBehavior.CloseConnection` to `ExecuteReader` or `ExecuteReaderAsync`
when the reader should close its connection. Dispose the reader even if you
consume every row. The connection stays reserved until the reader is closed
or disposed. With pooling enabled, this returns a healthy session to the pool.
Synchronous and asynchronous callers waiting for capacity share a FIFO queue.
Closing the connection invalidates its active reader and statement deadline.

## Parameterized queries

Both named and positional parameters are supported. Parameters are rendered as
escaped SQL literals before execution.

```csharp
// Named parameters
await using var command = connection.CreateCommand(
    "SELECT id, name FROM users WHERE age > :minAge AND city = :city");

command.Parameters.AddWithValue(":minAge", 18);
command.Parameters.AddWithValue(":city", "New York");

await using var reader = await command.ExecuteReaderAsync();

// Positional parameters
await using var command2 = connection.CreateCommand(
    "SELECT count(*) FROM users WHERE status = ?");

command2.Parameters.Add(new NzParameter { Value = "active", IsPositional = true });
var count = await command2.ExecuteScalarAsync();
```

### Parameter type mapping

| .NET value | SQL literal |
|---|---|
| `null` / `DBNull` | `NULL` |
| `bool` | `TRUE` / `FALSE` |
| `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong` | numeric literal |
| `float`, `double`, `decimal` | numeric literal |
| `string` | escaped string literal |
| `char` | escaped single character |
| `DateTime` | `'yyyy-MM-dd HH:mm:ss.ffffff'` |
| `DateTimeOffset` | `'yyyy-MM-dd HH:mm:ss.ffffff'` (zero offset only; other offsets throw — bind `UtcDateTime`) |
| `DateOnly` | `'yyyy-MM-dd'` |
| `TimeOnly` | `'HH:mm:ss[.fffffff]'` (fraction kept) |
| `TimeSpan` | `'[-][d.]hh:mm:ss[.fffffff]'` (sign, days and fraction kept) |
| `BigInteger`, `SqlDecimal` | exact unquoted numeric text |
| enum | its underlying numeric value |
| `byte[]` | `x'hex'` |
| `Guid` | `'guid'` |

Any other value type throws `NotSupportedException`; convert it explicitly
before binding. Rendering is always invariant-culture.

See [`src/docs/parameters.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/parameters.md) for the full reference.

### Result type mapping

`NUMERIC` columns whose declared precision is at most 28 are returned as
`decimal` and `GetFieldType` reports `typeof(decimal)`. Precision 29–38 is
returned as the server's exact decimal text (`string`), because `System.Decimal`
has only 29 significant digits and silently rounds wider values. The CLR type is
chosen from the declared precision, never from an individual row value. Read
wide values exactly with `GetSqlDecimal` / `GetFieldValue<SqlDecimal>` (up to
38 digits) or `GetBigInteger`; `GetDecimal` on a precision 29–38 value throws
with SQLSTATE `22003` rather than rounding.

`CHAR`/`VARCHAR` values on the binary (DBOS) path are decoded as Latin-1 by
default, matching the Rust, Node and Python drivers. Set
`CharVarcharEncoding=latin9` for ISO-8859-15 (euro sign and additional
letters), or `CharVarcharEncoding=utf8` for databases that store those columns
as UTF-8. `NCHAR`/`NVARCHAR` and the text result path always use UTF-8.

## Bulk inserts

Use `NzBulkCopy` to insert positional rows using Netezza's external-table
transfer protocol. For two or more supported rows it sends one
`INSERT … SELECT … FROM EXTERNAL` statement and streams the payload over the
existing connection; it does not create a local file or a second connection.

```csharp
var bulk = connection.CreateBulkCopy();
bulk.DestinationTableName = "ADMIN.TARGET";
bulk.ColumnNames.Add("ID");
bulk.ColumnNames.Add("NAME");
bulk.ColumnNames.Add("CREATED");

int inserted = await bulk.WriteToServerAsync(new object?[][]
{
    new object?[] { 1, "one", new DateOnly(2026, 11, 22) },
    new object?[] { 2, "zażółć 😀", new DateOnly(2026, 11, 23) }
});
```

`WriteToServer` also accepts a `DataTable` or `IDataReader`; the async API
accepts a `DataTable`, positional rows or a `DbDataReader`. If `ColumnNames` is
empty, source values are assigned in the table's column order. Supported
values include strings, numbers, booleans, `DateOnly`, `TimeOnly`, `DateTime`,
`TimeSpan` and `Guid`; `null`/`DBNull` are preserved. Values that cannot be
represented safely by the text import format (for example, `byte[]`, non-finite
floating-point values or unsupported control characters) use row-by-row
`INSERT` fallback. One-row writes also use the fallback.

These overloads buffer rows in memory before transfer so the driver can infer
external-column widths and determine whether fallback is required before
starting the statement. Two streaming overloads avoid buffering:
`WriteToServerAsync(IAsyncEnumerable<object?[]>)` (explicit widths) and
`WriteToServerStreamingAsync(DbDataReader)` (explicit widths or a bounded
reader schema, source reader on a separate connection); neither has row-by-row
fallback. External-table bulk copy is enabled by default. To
force row-by-row inserts, set `BulkInsert = false` in
`NzConnectionStringBuilder` (or `BulkInsert=False` in the connection string).
Setting `ExternalTableTransfers=false` refuses every server-requested
external-table transfer and likewise forces the row-by-row fallback.

### Streaming bulk inserts

Use the `IAsyncEnumerable<object?[]>` overload for a single-pass source. Set
one NVARCHAR width per column in source order. The example assumes a target
with an integer ID and an NVARCHAR name.

```csharp
static async IAsyncEnumerable<object?[]> Rows()
{
    for (int id = 0; id < 1_000_000; id++)
    {
        if ((id & 16383) == 0) await Task.Yield();
        yield return [id, $"item-{id}"];
    }
}

var copy = connection.CreateBulkCopy();
copy.DestinationTableName = "ADMIN.TARGET";
copy.ColumnNames.Add("ID");
copy.ColumnNames.Add("NAME");
copy.StreamingColumnWidths.Add(11);
copy.StreamingColumnWidths.Add(100);
copy.StreamingProgress = new Progress<int>(sent => Console.WriteLine(sent));
int inserted = await copy.WriteToServerAsync(Rows(), cancellationToken);
```

Widths apply to formatted values in UTF-16 code units (1–16,000 each,
64,000 total). The escaped row including separators and newline must fit
64,000 UTF-8 bytes. The driver buffers one encoded row and a transfer
block of up to 1 MiB. The source must honor cancellation and should not
issue commands on the destination connection.

Both `BulkInsert` and `ExternalTableTransfers` must be enabled. An empty
source sends no SQL. Each nonempty stream uses one external-table INSERT.
An unsupported value, source failure or cancellation during DATA transfer
invalidates and closes the session without retry. Progress counts rows sent.
Check the returned count and transaction outcome before treating rows as
committed. If the connection fails after the final block, verify the target
before retrying.

For a `DbDataReader` on a separate connection, `WriteToServerStreamingAsync`
streams its remaining rows through one external-table `INSERT`. When
`StreamingColumnWidths` is empty, widths are derived from the reader schema
before the first row is read (bounded character columns, numeric precision,
and fixed-width CLR types); unbounded text, binary and unsupported types fail
before reading with a message pointing to `StreamingColumnWidths` or the
buffered overload. The reader is not closed by the bulk copy, and an
`NzDataReader` on the destination connection is rejected up front.

```csharp
using var sourceCommand = sourceConnection.CreateCommand("SELECT ID, NAME FROM ADMIN.SOURCE_TABLE");
await using var sourceReader = await sourceCommand.ExecuteReaderAsync(cancellationToken);
var copy = targetConnection.CreateBulkCopy();
copy.DestinationTableName = "ADMIN.TARGET";
int inserted = await copy.WriteToServerStreamingAsync(sourceReader, cancellationToken);
```

See [`src/docs/bulk_copy.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/bulk_copy.md#streaming-from-a-dbdatareader)
for the derivation table and validation rules.

### Results, warnings and notifications

The `WriteToServerWithResult` / `WriteToServerWithResultAsync` overloads (and
their streaming counterparts) return an `NzBulkCopyResult` with rows sent and
inserted, rejected count, parsed bad-record warnings from the server `.nzlog`
and metadata of the received `.nzlog`/`.nzbad`/`.nzstats` files. The legacy
`int`-returning overloads keep the previous drain-only behavior unless
`MaxErrors` is set. Capture is bounded by `MaxCapturedWarnings` (default 1000)
and `MaxCapturedLogBytes` (default 1 MiB); raw rejected-record contents are
never retained.

```csharp
var bulk = connection.CreateBulkCopy();
bulk.DestinationTableName = "ADMIN.TARGET";
bulk.ColumnNames.Add("ID");
bulk.ColumnNames.Add("NAME");
bulk.MaxErrors = 10; // skip up to 10 bad rows instead of failing the load
bulk.NotifyAfter = 100_000;
bulk.RowsCopied += (_, e) => Console.WriteLine($"rows: {e.RowsCopied}");

var result = await bulk.WriteToServerWithResultAsync(rows, cancellationToken);
Console.WriteLine($"{result.RowsInserted}/{result.RowsSent} rows, {result.Rejected} rejected");
foreach (var warning in result.Warnings)
    Console.WriteLine($"row {warning.RowNumber}, column {warning.ColumnName}: {warning.Message}");
```

`MaxErrors` reads the target column types from the catalog, formats values for
the target type (`BOOLEAN` as `1`/`0`, `DateTime` for `DATE` as date-only,
positional floating-point text for `NUMERIC`/`DECIMAL`) and sends
`MAXERRORS MaxErrors + 1`. `NotifyAfter` + `RowsCopied` follow the other
ADO.NET bulk-copy APIs, with `Abort` to stop an in-flight transfer (the
connection is then faulted and must be reopened). `BulkCopyTimeout` overrides
the command timeout for one bulk operation. A failed load exposes the same
warnings and actual `RowsSent` through `NetezzaException`.

### Ordinary external-table SQL

Ordinary external-table SQL (not `NzBulkCopy`) additionally requires
`LocalDataDir` by default and a literal path in the statement; server log
files are written inside `LocalDataDir`. For migration from 1.14.x where
literal SQL paths and `LOGDIR` must be honored, set
`HonorDeclaredExternalPaths=true` in the connection string or
`NzConnectionStringBuilder`. It allows load/unload files outside
`LocalDataDir` and writes logs to the matching declared `LOGDIR`, while the
statement/direction/exact-match gate, log validation, device-path/link checks
and `ExternalTableTransfers=false` kill switch remain in force. This opt-in
weakens file confinement — use it only with trusted servers. See
`HonorDeclaredExternalPaths`, `LocalDataDir` and `ExternalTableTransfers` in
[`src/docs/connection_options.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/connection_options.md#external-table-local-files).
The bulk statement is atomic at the statement level; fallback inserts follow
the connection's normal transaction/autocommit behavior.

Bulk copy is **explicit**: the driver does not detect multiple `ExecuteNonQuery`
calls or rewrite multi-statement `CommandText`. Use `NzBulkCopy` to opt in.

See [`src/docs/bulk_copy.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/bulk_copy.md) for the full API and behavior reference.

## Streaming large result sets

`ExecuteRowsAsync` maps rows while the reader is active, so large results can be
processed without materialising them first.

```csharp
await using var command = connection.CreateCommand(
    "SELECT ID, NAME FROM MY_TABLE");

await foreach (var item in command.ExecuteRowsAsync(
    reader => new Item(reader.GetInt64(0), reader.GetString(1)),
    cancellationToken))
{
    await ProcessAsync(item, cancellationToken);
}
```

The mapper is synchronous; the returned `IAsyncEnumerable<T>` streams rows and
passes cancellation through to database reads. Disposing the enumeration closes
the reader.

## Connection pooling

For a `DbDataSource`-style entry point use `NzDataSource`. Connections created
through it use the transparent pool shared by connection string; `Pooling=true`
is applied when the string does not mention `Pooling`, and an explicit
`Pooling=false` is honored. Disposing the data source stops new connections
but does not close sessions in the shared pool (`ClearPool`/`ClearAllPools`
remain explicit operations).

```csharp
await using var dataSource = new NzDataSource(
    "Host=host;Database=db;User=user;Password=pass;MaxPoolSize=10");

await using var connection = await dataSource.OpenConnectionAsync();
await using var command = connection.CreateCommand("SELECT 1");
Console.WriteLine(await command.ExecuteScalarAsync());
```

`NzConnectionPool` provides a thread-safe pool with validation and background
maintenance.

```csharp
var pool = new NzConnectionPool(
    host: "host",
    database: "db",
    user: "user",
    password: "pass",
    port: 5480,
    minPoolSize: 1,
    maxPoolSize: 10,
    connectionIdleTimeoutSeconds: 30);

await using var pooled = await pool.RentAsync();
await using var command = pooled.Connection.CreateCommand("SELECT 1");
var result = await command.ExecuteScalarAsync();
```

| Option | Default | Description |
|---|---:|---|
| `minPoolSize` | `0` | Minimum number of idle connections |
| `maxPoolSize` | `10` | Maximum concurrent connections |
| `connectionIdleTimeoutSeconds` | `30` | Close idle connections after this period |
| `connectionLifetimeSeconds` | `0` | Maximum connection age (`0` = unlimited) |

The pool validates connections, rolls back open transactions when a connection
is returned, and runs maintenance in the background. `NzConnectionPool` is
independent of the transparent `Pooling=true` mode; its physical connections
strip the `Pooling` key, so the two mechanisms do not double-pool. See
[`src/docs/pooling.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/pooling.md) for details.

## Catalog introspection

`NzConnection.Meta` exposes the Netezza system catalog.

```csharp
var meta = connection.Meta;

var schemas   = await meta.GetSchemasAsync();
var tables    = await meta.GetTablesAsync("ADMIN");
var columns   = await meta.GetColumnsAsync("DIMDATE", "ADMIN");
var views     = await meta.GetViewsAsync();
var procedures = await meta.GetProceduresAsync();
var distKey   = await meta.GetDistributionKeyAsync("DIMDATE", "ADMIN");
var sizes     = await meta.GetTableSizesAsync();
var sessions  = await meta.GetSessionsAsync();
var objects   = await meta.SearchObjectsAsync("DIM%");
var tableDdl  = await meta.GetTableDdlAsync("DIMDATE", "ADMIN");
```

Additional methods cover the current database and schema, sequences, users,
groups, query history, organize keys, table keys, comments and ownership. DDL
helpers reconstruct SQL for tables, views, procedures, external tables and
synonyms. See [`src/docs/metadata_api.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/metadata_api.md) for the
full API.

## Column metadata

`NzDataReader` exposes standard ADO.NET schema information and extended
Netezza metadata.

```csharp
var schema = reader.GetColumnSchema();          // ReadOnlyCollection<DbColumn>
int oid = reader.GetProviderType(0);            // e.g. 23 = INTEGER
string declared = reader.GetDeclaredTypeName(0); // e.g. "VARCHAR(32)"
```

Each `NzDbColumn` includes `ProviderType`, `TypeModifier` and
`DeclaredTypeName`. The returned collection and column objects are immutable
and cached for the current result set, so repeated schema queries do not
rebuild the metadata graph. `NzDataReader` implements
`IDbColumnSchemaGenerator`, so the standard `DbDataReaderExtensions` path
returns the same native objects instead of `DataRowDbColumn` wrappers.

## Timeouts and cancellation

```csharp
// Connection-wide default
connection.DefaultCommandTimeout = TimeSpan.FromSeconds(30);

// Per-command override
command.CommandTimeout = 10;

// Token-based cancellation
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
await using var reader = await command.ExecuteReaderAsync(cts.Token);

// Connection-level cancellation
connection.CancelQuery();
await connection.CancelQueryAsync();
```

Timeouts are absolute and leave the session reusable when the protocol can be
resynchronised; a cancellation that hits a partially consumed frame marks the
connection faulted and requires a reconnect. See
[`src/docs/timeout_and_cancel.md`](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/timeout_and_cancel.md)
for details.

## TLS and security

The driver implements the shared `sslmode` vocabulary:
`disable`, `prefer` (default), `require`, `verify-ca` and `verify-full`.
Certificate validation is **strict by default**. The Java driver also accepts
`allow`; this driver does not implement it.

| `SslMode` | Handshake | Server certificate |
|---|---|---|
| `disable` | plaintext only; fails if the server requires TLS | not checked |
| `prefer` (default) | plaintext, upgraded if the server requires TLS | chain and host |
| `require` | TLS required | not checked |
| `verify-ca` | TLS required | chain only (host name may differ) |
| `verify-full` | TLS required | chain and host |

```csharp
var connection = new NzConnection(
    "Host=host;Database=db;User=user;Password=pass;" +
    "SslMode=verify-full;SslCertFilePath=C:\\certs\\netezza-ca.pem");

connection.Open();
```

Use `verify-full` to verify the server identity. Starting in 2.2.1, the driver
checks the target name directly against the certificate even when a custom
CA bundle is configured. Use a DNS name or IP address listed in the certificate.
Windows users with a custom CA bundle should upgrade to 2.2.1 or later.

`SslCertFilePath` is a PEM bundle of trusted CA certificates, matching the
`sslCerFilePath` option in the other drivers. `RejectUnauthorized=false` is
available for private labs, but combining it with `verify-ca` or `verify-full`
is rejected instead of silently weakening the requested policy. The legacy
`SecurityLevel=PreferredUnsecured|OnlyUnsecuredSession|PreferredSecuredSession|OnlySecuredSession`
spelling and constructor enum remain available; `SslMode` and `SecurityLevel`
cannot be combined in one connection string.

`SslTargetHost` overrides the name presented for TLS server-name indication
and matched against the server certificate, instead of the dialed `Host`.
Use it when the connection dials a different address than the certificate
names — for example a loopback SSH tunnel to a server whose certificate
names its real host (`Host=127.0.0.1;SslMode=verify-full;SslTargetHost=nz.prod.example`
verifies the certificate against `nz.prod.example` while TCP still connects
through the tunnel). Without it, the default is `Host`.

## ADO.NET coverage

| Type | Implementation |
|---|---|
| `DbConnection` | `NzConnection` |
| `DbCommand` | `NzCommand` |
| `DbDataReader` | `NzDataReader` |
| `DbParameter` / `DbParameterCollection` | Named and positional parameters |
| `DbTransaction` | `NzTransaction` |
| `DbProviderFactory` | `NzFactory.Instance` (plus `NzFactory.Register()`) |
| `DbBatch` / `DbBatchCommand` | `NzBatch` / `NzBatchCommand` via `connection.CreateBatch()` |
| `DbDataAdapter` | `NzDataAdapter` |
| `DbConnectionStringBuilder` | `NzConnectionStringBuilder` |
| `DbDataSource` | `NzDataSource` |
| `IsolationLevel` | Always `Serializable` (the level NPS actually runs); `Serializable`, `ReadCommitted` and `Unspecified` requests are accepted, nested transactions throw |
| `ChangeDatabase` | `SET CATALOG`; rejected during an active transaction |

### Provider factory and connection strings

`NzFactory` implements `DbProviderFactory`, so the driver can be resolved
through the standard ADO.NET factory model:

```csharp
DbProviderFactories.RegisterFactory(
    "JustyBase.NetezzaDriver", NzFactory.Instance);

DbConnection connection = NzFactory.Instance.CreateConnection()!;
connection.ConnectionString =
    "Host=host;Database=db;User=user;Password=pass";
connection.Open();

DbDataSource dataSource = NzFactory.Instance.CreateDataSource(
    "Host=host;Database=db;User=user;Password=pass");
await using var pooled = await dataSource.OpenConnectionAsync();
```

`NzConnectionStringBuilder` derives from `DbConnectionStringBuilder`.
Passwords containing semicolons round-trip through standard quoting
(`Password="p;ass"`) and the legacy `Password={p;ass}` form is still accepted.
The standard indexer, `TryGetValue`, `Remove` and `ConnectionString` members
are available.

`CommandTimeout` is per command: setting it on one command does not change the
connection default or another command. `ConnectionString` may be assigned while
the connection is closed; assigning it while open throws
`InvalidOperationException`.

### NULL handling

Since v1.4.0, reading a `NULL` value through a non-nullable typed getter throws
`InvalidCastException`. Check `reader.IsDBNull(i)` or request a nullable type.

## Performance

The benchmark project compares synchronous and asynchronous readers on large
result sets.

```bash
dotnet run -c Release -f net10.0 \
  --project ./src/JustyBase.NetezzaDriver.Benchmarks \
  -- --filter *AsyncReaderBench*
```

Earlier optimization passes, including rejected experiments and allocation
details, are recorded in
[PERFORMANCE.md](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/PERFORMANCE.md).

Sample results (Windows 11, .NET 10):

| Scenario | Sync mean | Sync allocated | Async mean | Async allocated | Time ratio |
|---|---:|---:|---:|---:|---:|
| Large mixed, 500k rows | 1.011 s | 49.66 MB | 1.006 s | 52.27 MB | 0.99x |
| Numeric scalars, 300k rows | 2.158 s | 29.76 MB | 2.164 s | 31.13 MB | 1.00x |
| Temporal/null values, 300k rows | 1.831 s | 28.84 MB | 1.867 s | 30.12 MB | 1.02x |
| Textual, 250k rows | 1.465 s | 29.33 MB | 1.514 s | 29.45 MB | 1.03x |

Async stays within roughly 1–3% of sync wall-clock time and 0–5% of sync allocations in these scenarios.

## Server diagnostics

`NetezzaException` exposes structured backend information:

- `Message` — primary server message
- `SqlState`, `Severity`, `Detail`, `Hint` — structured fields when available.
  NPS sends no SQLSTATE on the wire, so when the backend supplies none the
  driver synthesises one from the error text (for example `22012` for
  "Divide by 0", `57014` for a cancelled/timed-out statement); the message
  text itself is preserved verbatim. A backend-supplied code always wins.
- `RawResponse` — complete decoded backend payload
- `Diagnostics` — all protocol fields, including fields unknown to this driver

`command.Notices` contains notices from the most recent execution; the
connection-wide `NoticeReceived` event remains available.

## Testing

```bash
# Offline unit tests
dotnet test ./src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj \
  --filter "Category=Unit"

# Integration tests (live Netezza required)
dotnet test ./src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj \
  --filter "Category=Integration"
```

Live tests read their configuration from:

- `NZ_DEV_HOST`
- `NZ_DEV_PORT` (default `5480`)
- `NZ_DEV_DB` (or `NZ_DEV_DATABASE`)
- `NZ_DEV_USER`
- `NZ_DEV_PASSWORD`

No real credentials are embedded. Live tests fail fast when the variables are
missing. The only fallback values are the explicit disposable-lab defaults
(`127.0.0.1`, `JUST_DATA`, `admin`/`password`) behind
`NZ_DEV_ALLOW_LAB_DEFAULTS=1`; do not use that switch in CI. See
[CONTRIBUTING.md](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/CONTRIBUTING.md)
for the test categories and benchmark commands.

The unit suite includes byte-exact replays of the shared golden wire corpus
(`src/JustyBase.NetezzaDriver.TestSupport/Fixtures/Wire`), fault injection for
errors, notices, command timeouts and truncated responses, and seeded
property/fuzz tests. Set `NZ_FUZZ_ITERATIONS` to run longer fuzz campaigns
locally; the per-push CI run uses the default 250 iterations and the nightly
workflow runs 100,000.

Quality gates mirror the Rust driver's CI:

```bash
dotnet format ./src/JustyBase.NetezzaDriver.slnx --verify-no-changes
dotnet test ./src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj \
  -c Release -f net10.0 --filter "Category=Unit" \
  --collect:"XPlat Code Coverage" --results-directory TestResults/coverage
pwsh ./eng/check-coverage.ps1 -ResultsDirectory TestResults/coverage
```

The coverage script enforces three gates: 75% line coverage for the offline
protocol primitives (decoders, reader and parameter formatting), a ratcheting
60% line floor for the whole driver, and 50% branch coverage. Bulk copy,
external tables and catalog DDL need a live appliance and are covered by the
conformance profile rather than by offline line coverage.

## Cross-driver conformance

A shared conformance corpus runs the same cases against the C#, Rust, Node and
Python drivers. It provisions its own `CONFORMANCE` schema on a live appliance.
The `run-all.ps1` wrapper lives in the sibling `conformance` checkout, so the
command below assumes that the driver repositories share a parent directory (or
that you have a workspace checkout of all drivers).

```powershell
../conformance/run-all.ps1 -Profile smoke -Bootstrap
```

The C# runner is available at
`tools/JustyBase.NetezzaDriver.Conformance` and produces a case matrix, known
divergences and JUnit XML. Handshake failures can be exercised without an
appliance; the vendored case file lives in `eng/conformance/cases`:

```powershell
dotnet run --project tools\JustyBase.NetezzaDriver.Conformance -- \
  --profile handshake --offline --cases-dir eng\conformance\cases
```

## Documentation

- [Connection options](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/connection_options.md)
- [TLS and text encoding](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/tls_and_encoding.md)
- [Data types and CLR mapping](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/data_types.md)
- [Parameters](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/parameters.md)
- [Connection pooling](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/pooling.md)
- [Bulk inserts](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/bulk_copy.md)
- [Metadata API](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/metadata_api.md)
- [Timeouts and cancellation](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/timeout_and_cancel.md)
- [Logging](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/logging.md)
- [Migration guide](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/migration.md)
- [Troubleshooting](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/docs/troubleshooting.md)
- [Runnable examples](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/examples/README.md)
- [Dapper integration example](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/src/examples/JustyBase.NetezzaDriver.Examples.Dapper/README.md)
- [Contributing](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/CONTRIBUTING.md)
- [Security policy](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/SECURITY.md)
- [Changelog](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/CHANGELOG.md)

## Contributing

Issues and pull requests are welcome. Please include the driver version, .NET
version, server version and a minimal reproducer when reporting a problem.

Before opening a pull request:

```bash
dotnet build ./src/JustyBase.NetezzaDriver.slnx -c Release
dotnet format ./src/JustyBase.NetezzaDriver.slnx --verify-no-changes
dotnet test ./src/JustyBase.NetezzaDriver.Tests/JustyBase.NetezzaDriver.Tests.csproj \
  -c Release --filter "Category=Unit"
dotnet run --project ./tools/JustyBase.NetezzaDriver.Conformance \
  -c Release -- --profile handshake --offline --cases-dir eng/conformance/cases
```

## License

Copyright 2025–2026 Krzysztof Duśko  
Copyright 2019–2020 IBM, Inc.

Licensed under the [Apache License, Version 2.0](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/LICENSE).

Third-party notices, including the MIT licence for portions adapted from
SmartWire, are in [THIRD-PARTY-NOTICES](https://github.com/justybase/JustyBase.NetezzaDriver/blob/master/THIRD-PARTY-NOTICES).

## Contact

- Bug reports and feature requests:
  [GitHub Issues](https://github.com/justybase/JustyBase.NetezzaDriver/issues)
- NuGet package:
  [JustyBase.NetezzaDriver](https://www.nuget.org/packages/JustyBase.NetezzaDriver)
