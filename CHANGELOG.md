# Changelog

All notable changes to `JustyBase.NetezzaDriver` are documented here.

## Unreleased

### Added

- `SendClientOsUser` connection option (default `true`, the historical
  behaviour). Set it to `false` to stop disclosing the local operating-system
  account to the appliance; the session then shows an empty
  `_V_SESSION.CLIENT_OS_USERNAME` and everything else behaves identically.
- `NzConnection.CancelQueryAsync()` for cancellation without blocking the
  calling thread.
- `NzTransaction` now overrides `CommitAsync`, `RollbackAsync` and
  `DisposeAsync`; async callers no longer fall back to synchronous SQL.

### Changed

- **Consumer-visible:** DBOS `CHAR` values are no longer trimmed. The server's
  blank padding is part of the value and is now returned verbatim, matching the
  Python and Java drivers. Code that compares `CHAR` values against unpadded
  literals should trim explicitly (`GetString(i).TrimEnd(' ')` or `TRIM` in
  SQL).
- Cancellation is serialized per connection instead of across the whole
  process, uses `ConnectAsync` for the cancel socket, and no longer faults when
  called before `Open()`.
- A caller `CancellationToken` that cancels an async command now sends a cancel
  request and drains the response up to `ReadyForQuery`, leaving the connection
  reusable.
- `CommandTimeout` is enforced by one deadline mechanism for sync and async
  commands and covers streaming readers for their whole lifetime.
- Starting a second command while a reader still owns the connection throws a
  clear `InvalidOperationException` instead of interleaving protocol responses.

### Documentation

- Array-typed and JSON/JSONB columns are now documented as not decoded
  element-wise; they surface as their raw payload text (no behaviour change).
- Added a Dapper integration example covering typed queries, anonymous and
  dynamic parameters, `IN` expansion, aggregates and transactions.

### Fixed

- `CancelQuery()` before `Open()` no longer dereferences an uninitialized
  backend key.
- Wire-protocol and catalog numeric parsing now always uses the invariant
  culture. Values previously parsed under the process culture could be
  misread on comma-decimal locales.
- `NzConnection.ConnectionString` and `SafeConnectionString` now round-trip
  `SendClientOsUser=False`; previously the key was omitted and re-parsed as
  the default `True`, silently re-enabling the disclosure.
- `TIMETZ` with a stored zero zone rendered as `-00`. Netezza normalises
  `-00` to `+00` (`'12:34:56-00'::TIMETZ = '12:34:56+00'::TIMETZ` is true),
  so a zero zone now renders as `+00`. Every other offset was already
  correct.

### Internal

- Quality gates hardened: the shipped driver builds with
  `AnalysisLevel=latest-recommended`, `TreatWarningsAsErrors` and code style
  enforced in-build; BannedApiAnalyzers forbids blocking waits
  (`Task.Result`/`Wait`, `Thread.Sleep`) in the driver.
- XML API documentation is now generated and shipped inside the package
  (every public member documented; overrides use `<inheritdoc/>`).
- The `Unit` test suite now also runs on `net8.0`/`net9.0`; the Examples
  project joined the solution so CI format/build gates cover it.
- CI gained a NativeAOT smoke job (publishes and runs
  `tools/JustyBase.NetezzaDriver.AotSmoke`) and an ApiCompat gate against
  the shipped 1.12.3 package.
- Test-depth pass: coverage gates raised (60% overall line / 75% protocol
  primitives / 50% branch, published to Codecov), test collections now run
  in parallel (live-appliance classes remain serialized in the `Sequential`
  collection), a deterministic allocation regression gate covers the
  synchronous decode path, and a nightly workflow adds an extended fuzz
  campaign, gated live-integration runs, an experimental mutation run and a
  replay-benchmark baseline capture.

### Tests

- `DateTypesTests` and `WireReplayTests` now pin `+00` for a zero zone.
- `ClientOsUserDisclosureTests` pin both disclosure paths: the version-4
  handshake field must be empty when `SendClientOsUser=false`, and the
  client-info statement must omit the `OS Username:` marker.
- `DapperCompatibilityTests` exercise Dapper's typed mapping, anonymous and
  dynamic parameters, `IN` expansion, execute and scalar paths against the
  replay fixture.
- `CancellationAndConcurrencyTests` cover caller cancellation drain, sync and
  async command timeouts, the single-operation guard and cancel before open.
- `TransactionReplayTests` cover `CommitAsync`/`RollbackAsync`/`DisposeAsync`
  and reject commands bound to completed or foreign transactions.

## 1.12.3

### Changed

- `GetColumnSchema()` caches the immutable `DbColumn` collection per current
  result set; repeated calls no longer rebuild the metadata graph.
- `NzDataReader` implements `IDbColumnSchemaGenerator`, so
  `DbDataReaderExtensions.GetColumnSchema` returns provider-native
  `NzDbColumn` objects instead of rebuilding `DataRowDbColumn` wrappers.
- `ReadAsync()` parses row messages that are already in the application read
  buffer synchronously instead of running the async state-machine chain per
  row. Only complete `RowStandard`/`DataRow` messages take this path; control
  messages, result-set boundaries and buffer refills remain asynchronous.

### Fixed

- `GetSchemaTable()` and `GetColumnSchema()` invalidate their caches when
  `NextResult()` advances to another result set.
- Custom CA validation now requires the server-authentication EKU on the leaf
  certificate instead of accepting any certificate signed by a trusted root.
- `NzMetadata.GetTableSizesAsync()` accepts the exact NUMERIC text that the
  reader returns for `skew` values wider than `System.Decimal`, and parses it
  with the invariant culture.

## 1.12.2

### Added

- Cross-driver `SslMode` values: `disable`, `prefer` (default), `require`,
  `verify-ca` and `verify-full`, with a PEM CA bundle and explicit host-name
  validation.
- `CharVarcharEncoding=latin1|utf8` for DBOS `CHAR`/`VARCHAR` decoding.
  National character types and the text protocol path remain UTF-8.
- Deterministic `NUMERIC` typing: declared precision up to 28 returns
  `decimal`; 29–38 returns the exact server text as `string`.
- Offline TLS handshake tests with a generated private CA, and connection
  option/round-trip tests.

### Changed

- `SslCertFilePath` / `SslCerFilePath` is now a **CA bundle**, not a client
  certificate, matching the Rust, Node and Java drivers.
- `SslMode=require` encrypts without validating the certificate by default;
  `verify-ca` validates the chain and `verify-full` validates chain and host.
- `RejectUnauthorized=false` is rejected for `verify-ca` and `verify-full`.
- `SslMode` and the legacy `SecurityLevel` are mutually exclusive in one
  connection string.
- Transactions support `ReadCommitted` (and `Unspecified` mapped to it).
  Other isolation levels and nested transactions throw.
- `FieldCount` is `0` for non-query results such as DDL; it is no longer `-1`.
- `Timeout=0` in a connection string falls back to the 15-second connect
  default instead of meaning an invalid/zero timeout.
- `NzConnection` is split into protocol, execution, external-table, result and
  buffer partial classes. No behaviour change in this refactor.

### Fixed

- `NUMERIC` values wider than `System.Decimal` are no longer silently rounded.
- TLS no longer requires or misuses a client certificate.
- Pooled connections receive the configured TLS and DBOS encoding options.

## 1.12.0

### Added

- `NzBulkCopy` external-table bulk inserts through the existing connection,
  with a row-by-row fallback for unsupported values.
- `BulkInsert` connection option.

## Earlier releases

See the commit history and release notes on GitHub:
<https://github.com/justybase/JustyBase.NetezzaDriver/commits/master>
