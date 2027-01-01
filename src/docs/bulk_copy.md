# Bulk inserts (`NzBulkCopy`)

`NzBulkCopy` inserts rows through Netezza's external-table transfer protocol:
it generates `INSERT INTO <table> (...) SELECT c0, c1, ... FROM EXTERNAL '<marker>' (...) USING (...)`
and streams the encoded rows over the existing connection as `DATA` frames followed
by `DONE`. No local file, staging table or second connection is created.

Bulk copy is **explicit**. The driver does not detect repeated `ExecuteNonQuery`
calls and does not rewrite multi-statement SQL. Call `CreateBulkCopy()` and
`WriteToServer(...)` to opt in.

## Basic usage

```csharp
var bulk = connection.CreateBulkCopy();
bulk.DestinationTableName = "ADMIN.TARGET";
bulk.ColumnNames.Add("ID");
bulk.ColumnNames.Add("NAME");
bulk.ColumnNames.Add("CREATED");

object?[][] rows =
[
    [1, "one", new DateOnly(2026, 11, 22)],
    [2, "zażółć 😀", new DateOnly(2026, 11, 23)]
];

int inserted = bulk.WriteToServer(rows);                 // sync
int insertedAsync = await bulk.WriteToServerAsync(rows); // async
```

`DestinationTableName` accepts a schema-qualified name. Identifiers are quoted
when they are not simple identifiers; already-quoted identifiers are preserved.
`ColumnNames` is optional: when empty, values are assigned in the table's
physical column order. Every row must have the same number of values, and the
count must match `ColumnNames` when that list is set.

## Overloads

| Method | Source |
|---|---|
| `WriteToServer(IEnumerable<object?[]>)` | positional rows |
| `WriteToServer(DataTable)` | all non-deleted rows in column order |
| `WriteToServer(IDataReader)` | all remaining rows in field order |
| `WriteToServerAsync(IEnumerable<object?[]>, CancellationToken)` | positional rows |
| `WriteToServerAsync(DataTable, CancellationToken)` | all rows in column order |
| `WriteToServerAsync(DbDataReader, CancellationToken)` | all remaining rows asynchronously |
| `WriteToServerAsync(IAsyncEnumerable<object?[]>, CancellationToken)` | single-pass asynchronous rows, streamed (see below) |
| `WriteToServerStreamingAsync(DbDataReader, CancellationToken)` | remaining reader rows, streamed without buffering (see below) |
| `WriteToServerWithResult(...)` / `WriteToServerWithResultAsync(...)` | same sources; returns an `NzBulkCopyResult` (see [Result, warnings and notifications](#result-warnings-and-notifications)) |
| `WriteToServerStreamingWithResultAsync(...)` | streaming sources; returns an `NzBulkCopyResult` |

The return value of the `WriteToServer` overloads is the number of rows inserted. The collection, `DataTable`
and `IDataReader` overloads enumerate source rows before the statement starts,
because the driver must infer external-column widths and decide whether
fallback is needed before sending anything. The `IAsyncEnumerable<object?>`
overload streams rows and requires explicit widths;
`WriteToServerStreamingAsync(DbDataReader, CancellationToken)` streams reader
rows using explicit widths or widths derived from the reader schema; see
[Streaming bulk inserts](#streaming-bulk-inserts).

## Streaming bulk inserts

`WriteToServerAsync(IAsyncEnumerable<object?[]>, CancellationToken)` streams
a single-pass source through one external-table `INSERT` without buffering
rows or inferring column widths:

```csharp
static async IAsyncEnumerable<object?[]> Rows()
{
    for (int id = 0; id < 1_000_000; id++)
    {
        if ((id & 16383) == 0) await Task.Yield();
        yield return [id, $"item-{id}"];
    }
}

var bulk = connection.CreateBulkCopy();
bulk.DestinationTableName = "ADMIN.TARGET";
bulk.ColumnNames.Add("ID");
bulk.ColumnNames.Add("NAME");
bulk.StreamingColumnWidths.Add(11);
bulk.StreamingColumnWidths.Add(100);
int inserted = await bulk.WriteToServerAsync(Rows(), cancellationToken);
```

- Set one width in `StreamingColumnWidths` per source column, in source order
  (destination order when `ColumnNames` is set). A width is the maximum
  formatted value length in UTF-16 code units: 1 to 16,000 per column and at
  most 64,000 in total. `ColumnNames` is optional; when set, its count must
  match the widths count.
- Values are rendered with the same rules as
  [Value rendering](#value-rendering). An integral `int` or `long` is
  formatted directly; any value wider than its declared column throws
  `ArgumentException` (the row number is reported in the message as 1-based).
- `StreamingProgress` is an optional `IProgress<int>` that receives the
  cumulative count of complete rows sent to the transport. A notification does
  not imply a commit.
- Both `BulkInsert` and `ExternalTableTransfers` must be enabled; otherwise
  `WriteToServerAsync` throws `InvalidOperationException` before requesting any
  row. Widths and the `ColumnNames` count are validated before the first row is
  requested. An empty source sends no SQL and returns `0`.
- Each nonempty stream uses exactly one external-table `INSERT` with the same
  `REMOTESOURCE 'jdbc'`, tab delimiter, backslash escape, `\N` null marker and
  `ENCODING 'UTF8'` clause as the buffered path.
- The escaped row, including separators and newline, must fit 64,000 UTF-8
  bytes (surrogate pairs count as one character per `nvarchar` width unit but
  as four UTF-8 bytes). The driver buffers one encoded row and a transfer block
  of up to 1 MiB. The source receives the linked cancellation token through
  `GetAsyncEnumerator`, must honor it and must not issue commands on the
  destination connection.
- Streaming never falls back to row-by-row `INSERT`. A source failure, an
  unsupported value, a value wider than its column or a cancellation during
  `DATA` transfer throws and invalidates and closes the session without sending
  `DONE` and without retry. If the connection fails after the final block,
  verify the target before retrying. The returned count is the server's
  affected-row count, or the number of rows sent when the server reports none;
  a server that completes the statement without requesting bulk data throws
  `NetezzaException`. Check the returned count and the transaction outcome
  before treating rows as committed.

### Streaming from a `DbDataReader`

`WriteToServerStreamingAsync(DbDataReader, CancellationToken)` streams the
remaining rows of a data reader through one external-table `INSERT` without
buffering them:

```csharp
await using var sourceConnection = new NzConnection(sourceConnectionString);
await using var targetConnection = new NzConnection(targetConnectionString);
await sourceConnection.OpenAsync(cancellationToken);
await targetConnection.OpenAsync(cancellationToken);

await using var sourceCommand = sourceConnection.CreateCommand(
    "SELECT ID, NAME, CREATED FROM ADMIN.SOURCE_TABLE");
await using var sourceReader = await sourceCommand.ExecuteReaderAsync(cancellationToken);

var bulk = targetConnection.CreateBulkCopy();
bulk.DestinationTableName = "ADMIN.TARGET";
int inserted = await bulk.WriteToServerStreamingAsync(sourceReader, cancellationToken);
```

- The source reader must belong to a **different connection** than the bulk
  copy. A connection allows one active operation, so an `NzDataReader` opened on
  the destination connection is rejected with `InvalidOperationException`
  before any row is read; for other `DbDataReader` implementations this rule is
  the caller's responsibility. When both connections come from the same pool,
  `MaxPoolSize` must allow both sessions at once.
- The reader stays owned by the caller: the bulk copy neither closes nor
  disposes it, including after an error. Use the existing buffered
  `WriteToServerAsync(DbDataReader, CancellationToken)` overload when source
  and target must share one connection or row-by-row fallback is required.
- When `StreamingColumnWidths` is set it must contain exactly `FieldCount`
  entries and the declared widths are used as-is. Otherwise the widths are
  derived from the reader schema before the first row is read:

  | Source type | Derived width (formatted UTF-16 length) |
  |---|---|
  | `string` (CHAR/VARCHAR/NCHAR/NVARCHAR/TEXT) | declared character length (`DbColumn.ColumnSize`) |
  | `bool` | 5 |
  | `byte`, `sbyte` | 4 |
  | `short` | 6 |
  | `ushort` | 5 |
  | `int` | 11 |
  | `uint` | 10 |
  | `long`, `ulong` | 20 |
  | `decimal`, NUMERIC | precision + 1 for the sign + 1 for the decimal point when scale > 0 (40 when precision is unavailable) |
  | `float`, `double` | 32 |
  | `DateTime` (DATE, TIMESTAMP, TIMESTAMPTZ) | 26 |
  | `DateOnly` | 10 |
  | `TimeOnly`, `TimeSpan` (TIME) | 15 |
  | `Guid` | 36 |
  | `char` | 1 |

  The schema is read through `DbColumn` (`ColumnSize`, `NumericPrecision`,
  `NumericScale`, `DataType`) when the reader implements
  `IDbColumnSchemaGenerator`; otherwise the field types from `GetFieldType`
  are used for the fixed-width types.
- Width derivation fails before the first `ReadAsync` with
  `InvalidOperationException` when a string column has no bounded declared
  length or its declared length exceeds 16,000, when a text-surfaced type has
  no trustworthy bounded length (INTERVAL, TIMETZ, JSON/JSONB, arrays), when
  the CLR type is unsupported (`byte[]`, `object`), or when the derived total
  exceeds 64,000. The message names the column and suggests setting
  `StreamingColumnWidths` explicitly, casting the column to a bounded character
  type, or using the buffered overload. A closed reader, an empty column list,
  and a `ColumnNames` count that differs from `FieldCount` are also rejected
  before reading.
- Validation happens before the first row is requested: `BulkInsert` and
  `ExternalTableTransfers` must be enabled, `StreamingColumnWidths` and
  `ColumnNames` must match the reader, and the same-connection guard runs
  before `ReadAsync`. An empty reader sends no SQL and returns `0`.
- Values are rendered with the same rules and limits as the
  `IAsyncEnumerable` overload. A value wider than its column, an unsupported
  value, a source failure or cancellation during `DATA` transfer throws and
  invalidates and closes the destination session without sending `DONE` and
  without retry; the source reader is left untouched. Returned count,
  `StreamingProgress` and transaction outcome follow the same rules as the
  other streaming overload.

## Value rendering

Values are converted to the external-table text format using invariant culture:

| .NET value | Rendered as |
|---|---|
| `null` / `DBNull` | `\N` (external `NULLVALUE`) |
| `bool` | `TRUE` / `FALSE` |
| integers, `decimal`, `float`, `double` | invariant numeric text (finite values only) |
| `string`, `char` | UTF-8 text; `\`, tab, CR and LF are backslash-escaped |
| `DateOnly` | `yyyy-MM-dd` |
| `TimeOnly`, `DateTime`, `TimeSpan` | `HH:mm:ss.ffffff`, `yyyy-MM-dd HH:mm:ss.ffffff`, `hh:mm:ss.ffffff` |
| `Guid` | `D` format |

The external table uses `REMOTESOURCE 'jdbc'`, `DELIMITER '\t'`,
`ESCAPECHAR '\'`, `NULLVALUE '\N'` and `ENCODING 'UTF8'`. Text columns are
typed `nvarchar(n)` up to 16,000 characters per value and `varchar(n)` above
that; total rendered row width is limited to 64,000 bytes.

## Result, warnings and notifications

The `...WithResult` overloads return an `NzBulkCopyResult` instead of a bare count:
`RowsSent`, `RowsInserted`, `Rejected` (`RowsSent - RowsInserted`), the parsed
bad-record `Warnings` (with `WarningCount` counting all of them, including ones
past the capture cap) and per-file `Logs` metadata (kind: `.nzlog` / `.nzbad` /
`.nzstats`, server file name, bytes, lines, truncation). Raw rejected-record
contents are never retained. A failed load throws `NetezzaException` carrying
the same `Warnings` and `RowsSent` (the actual rows sent at the point of failure).
The legacy `WriteToServer(...)` / `WriteToServerAsync(...)` overloads returning
`int` keep the previous drain-only behavior (no capture, no parsing, no warning)
unless `MaxErrors` is set; the `...WithResult` overloads always capture.

Capture is bounded: `MaxCapturedWarnings` (default 1000) and
`MaxCapturedLogBytes` (default 1 MiB per operation) cap what is kept in memory;
payload past a cap is drained without decoding and reported as truncated. A
structured `ILogger` warning (counts and sizes only, never log content) is
written whenever a capture-enabled load receives server log payloads.

`MaxErrors` (default: unset) opts into partial loads. When set, the driver reads
the target column types from the catalog, sends them as the external definitions
with `ENCODING 'internal'` (each column encoded per its type: UTF-8 for
national/JSON text, the connection's `CharVarcharEncoding` for `CHAR`/`VARCHAR`),
and appends `MAXERRORS MaxErrors + 1` - NPS fails the statement when the bad-row
count reaches MAXERRORS, so up to `MaxErrors` bad rows are skipped and reported
as warnings. Values are formatted for the target type: `BOOLEAN` values as `1`/`0`,
`DateTime` for a `DATE` column as `yyyy-MM-dd`, and floating-point values for
`NUMERIC`/`DECIMAL` columns without an exponent. Without `MaxErrors`, definitions
and encoding are exactly as before. Values that cannot be encoded in a target
column encoding use the row-by-row fallback in the buffered path (fail-fast
there, as before).

`NotifyAfter` (default 0 = off) and the `RowsCopied` event follow the other
ADO.NET bulk-copy APIs: the event fires every time the cumulative processed-row
count crosses a multiple of `NotifyAfter`, with `NzRowsCopiedEventArgs.RowsCopied`
and a settable `Abort`. Aborting an in-flight streaming/buffered transfer stops
it and faults the connection (reopen it). `StreamingProgress` remains available.
`BulkCopyTimeout` (seconds, 0 = inherit) overrides the command timeout for one
bulk operation.

## External-table path and fallback

- **Two or more rows** with supported values use one external-table transfer.
- **One row** always uses a regular row-by-row `INSERT`.
- If any value cannot be represented safely (for example `byte[]`, non-finite
  floating-point values, unsupported control characters or invalid UTF-16),
  the whole batch uses row-by-row inserts instead. That decision is made before
  the statement is sent.
- `BulkInsert = false` in `NzConnectionStringBuilder` (or `BulkInsert=False` in
  the connection string) forces the row-by-row path for all `WriteToServer`
  calls on that connection. The option defaults to `true` and is included in
  `ConnectionString` / `SafeConnectionString`.
- `ExternalTableTransfers = false` is the security kill switch for all
  server-requested external-table transfers. It also makes `BulkInsertEnabled`
  false, so `NzBulkCopy` uses the same row-by-row fallback. See
  `LocalDataDir`, `HonorDeclaredExternalPaths` and `ExternalTableTransfers` in
  [connection_options.md](connection_options.md#external-table-local-files).
- `HonorDeclaredExternalPaths = true` is an opt-in compatibility mode for
  ordinary external-table SQL (literal load/unload paths and declared
  `LOGDIR` destinations). It does not change `NzBulkCopy`: rows still stream
  from memory under the generated marker, no local file is opened, and server
  log payloads during a capture-enabled bulk transfer are captured (bounded)
  in memory instead of written to files; the legacy `int` overloads drain them
  as before unless `MaxErrors` is set. The `ExternalTableTransfers = false`
  kill switch still takes precedence.

The generated statement names a one-off marker such as `NZ_BULK_<guid>` in
`FROM EXTERNAL '<marker>'`. A load transfer is accepted only when the server
echoes that marker; the rows then stream from memory, so bulk copy needs no
`LocalDataDir` and opens no local file. A server unload request during a bulk
copy is refused and faults the connection, and server log payloads are captured
in memory for capture-enabled transfers (bounded; see
[Result, warnings and notifications](#result-warnings-and-notifications))
without creating files.

The external-table transfer is a single server statement, so a load failure is
atomic at the statement level. Row-by-row fallback follows the connection's
normal transaction and autocommit behavior. Command timeout and cancellation
tokens apply to both paths.

## Limitations

- Binary/LOB values are not part of the text import format and use fallback.
- Values containing characters below `0x20` other than tab, CR and LF use fallback.
- The collection, `DataTable`, `IDataReader` and buffered
  `WriteToServerAsync(DbDataReader)` overloads buffer rows in memory before
  transfer; this is intentional so column widths and fallback eligibility can
  be determined up front. The streaming overloads do not buffer rows, have no
  row-by-row fallback and only send values the text format can represent: the
  `IAsyncEnumerable<object?>` overload requires explicit
  `StreamingColumnWidths`; `WriteToServerStreamingAsync(DbDataReader)` uses
  explicit widths or a bounded reader schema. Columns wider than 16,000
  characters need the buffered overload.
- Server log payloads (`.nzlog` / `.nzbad` / `.nzstats`) are captured in memory
  (bounded by `MaxCapturedWarnings` / `MaxCapturedLogBytes`) during a
  capture-enabled bulk transfer instead of being written to files; raw
  rejected-record contents are not retained. See
  [Result, warnings and notifications](#result-warnings-and-notifications).