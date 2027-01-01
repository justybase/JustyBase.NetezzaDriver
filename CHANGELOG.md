# Changelog

All notable changes to `JustyBase.NetezzaDriver` are documented here.

## Unreleased

### Security

- Transparent pool keys now include the OS identity and `KRB5CCNAME`, so two
  ambient Kerberos/OS identities in one process never share a pooled session.
- Server-supplied external-table log file names containing control characters
  are refused before capture or file creation.

### Changed

- Target-typed buffered bulk encoding reuses one 64 KB row buffer instead of
  allocating a `MemoryStream` per row, reducing allocations for `MaxErrors`
  loads.
- README documents the bulk result/warning/notification API and `MaxErrors`.
- The publish workflow now runs format, unit tests and ApiCompat against the
  shipped baseline before pushing to NuGet.
- Added tests for pool identity, control-character log names, replay bulk log
  capture/refusal, target-typed value formatting, column subset/reordering and
  additional target types.

## 2.3.0

### Added

- Bulk-copy load-log diagnostics. The `WriteToServerWithResult` /
  `WriteToServerWithResultAsync` overloads (and streaming counterparts) capture
  the server `.nzlog`/`.nzbad`/`.nzstats` payloads (bounded, in memory) and
  parse bad records from the load log into an `NzBulkCopyResult` with rows
  sent/inserted, `NzBulkCopyWarning`s and per-file log metadata; a failed load
  attaches the same warnings and the actual sent-row count to the thrown
  `NetezzaException`. Legacy `WriteToServer`/`WriteToServerAsync` overloads
  returning `int` keep the previous drain-only behavior (no capture/parsing)
  unless `MaxErrors` is set.
- `NzBulkCopy.MaxErrors`: when set, the transfer uses the target column types,
  formats values for the target type (`BOOLEAN` as `1`/`0`, `DateTime` for `DATE`
  as date-only, positional floating-point text for `NUMERIC`/`DECIMAL`), and
  sends `MAXERRORS MaxErrors + 1`, so up to that many bad rows are skipped and
  reported instead of failing the whole statement; streaming values are no
  longer rejected client-side for exceeding `StreamingColumnWidths` in this
  mode. Default (unset) keeps the previous behavior exactly.
- `NzBulkCopy.NotifyAfter` and the `RowsCopied` event (`NzRowsCopiedEventArgs`
  with `RowsCopied` and `Abort`), following the other ADO.NET bulk-copy APIs.
  A callback exception faults and closes the in-flight connection before the
  original exception is rethrown.
- `NzBulkCopy.BulkCopyTimeout`, `MaxCapturedWarnings` and `MaxCapturedLogBytes`
  to bound capture memory; exceeding a cap truncates capture, never the load.
- A structured warning is logged (without log content) whenever a
  capture-enabled bulk load receives server log payloads.

### Fixed

- `RowsSent` on a failed buffered bulk copy now reports the rows actually sent
  (not the full input batch when the server failed before requesting data).
- Empty streaming sources with `MaxErrors` return an empty result without
  catalog lookups.
- `MaxErrors = int.MaxValue` no longer overflows the generated `MAXERRORS`
  value.
- Quoted destination names with surrounding whitespace resolve target columns
  correctly in `MaxErrors` mode.
- Bulk log parsing uses a source-generated regex (`GeneratedRegex`) instead of
  `RegexOptions.Compiled`, keeping NativeAOT compatibility.

## 2.2.2

### Added

- `CancellationToken` overloads for every `NzConnection.Meta` catalog helper.
  Each new overload takes the original arguments in the same order plus a
  trailing `CancellationToken`; the original signatures are unchanged, so the
  addition is binary-compatible. Cancellation is threaded through the
  underlying command/reader and through composite calls (`SearchObjectsAsync`,
  DDL reconstruction and the batch DDL helpers, where cancellation is rethrown
  instead of being reported as a per-object `Error`).

## 2.2.1

### Security

- Fixed TLS hostname verification on Windows with `SslMode=VerifyFull` and
  `SslCertFilePath`. The driver now checks the target host directly against
  the server certificate on all platforms when hostname verification is enabled.
  Upgrade to 2.2.1 or later. Thanks to @Zaneris for reporting this issue.
  [GHSA-96hm-wrxx-6rmm](https://github.com/justybase/JustyBase.NetezzaDriver/security/advisories/GHSA-96hm-wrxx-6rmm)

## 2.2.0

### Added

- `NzDataSource : DbDataSource` over the transparent pool. It creates
  `NzConnection` instances from a connection string or builder snapshot, adds
  `Pooling=true` when the key is absent, honors an explicit `Pooling=false`,
  preserves the builder's `LoggerFactory` and binds `CreateCommand`/`CreateBatch`
  to new unopened connections. Disposing a data source blocks new connections
  but does not close idle sessions in the shared pool
  (`NzConnection.ClearPool`/`ClearAllPools` remain explicit).
  `NzFactory.CreateDataSource` returns an `NzDataSource`.
- `NzBulkCopy.WriteToServerStreamingAsync(DbDataReader, CancellationToken)`
  streams the remaining rows of a reader on a separate connection through one
  external-table `INSERT` without buffering. Widths come from
  `StreamingColumnWidths` when set, otherwise they are derived from the reader
  schema before the first row is read; unbounded text, binary and unsupported
  types fail before reading with guidance to set widths or use the buffered
  overload. A reader on the destination connection is rejected up front and
  the reader stays owned by the caller. Existing overloads are unchanged.
- Pool soak diagnostics in the benchmark project (`--pool-soak`): JSONL samples
  plus a summary of pool total/idle/waiters, checkout/operation latency
  percentiles, GC heap, working set, private memory and handles for transparent
  or explicit pools and steady or mixed workloads. The manual `pool-soak`
  workflow runs it on a self-hosted `netezza` runner.

## 2.1.0

### Added

- Added bounded streaming bulk insert for asynchronous row sources with
  explicit column widths and optional progress reporting.
- Pool waiters share a FIFO queue and wake on available capacity.
- A reader or command deadline from a prior execution cannot take over a
  reopened session. Row decoding and GetValues avoid redundant loop checks.

### Fixed

- Closing or disposing a reader honors `CommandBehavior.CloseConnection`.
  Disposing a previous reader cannot release the current command's lease.
- Waiting pool borrowers can reuse returned sessions at maximum capacity.
  Successful validation restores the open state. Truncated responses
  invalidate the session, and cancellation no longer drains the same
  response twice.

## 2.0.0

### Added

- `HonorDeclaredExternalPaths` connection option (default `false`) on
  `NzConnectionStringBuilder`, in `ConnectionString`/`SafeConnectionString`
  and in the transparent-pool key. The option is strictly opt-in; the default
  preserves the 1.15.1 hardening and error messages.
- With `HonorDeclaredExternalPaths=true`, external-table load and unload
  transfers honor the literal path declared in the current `EXTERNAL`
  statement without requiring or confining to `LocalDataDir`. The
  statement/direction/exact-match/single-use gate from 1.15 remains.
- With `HonorDeclaredExternalPaths=true`, server log files are written to the
  matching `LOGDIR` declared in the current statement (selecting the matching
  entry when several are declared), never to `LocalDataDir`; different
  statements on one connection write to their own declared directories. A
  statement without `LOGDIR` still drains and ignores log payloads without
  writing or faulting.
- Log name/type validation, the three-log limit, unique `(name, type)` pairs,
  no-overwrite `.2`/`.3` suffixes, device-path refusal and target
  link/reparse-point checks remain in force in both modes. Missing target
  directories are reported clearly and never created automatically.
- `ExternalTableTransfers=false` still takes precedence over the new option;
  `NzBulkCopy` behavior is unchanged.

### Security

- `HonorDeclaredExternalPaths=true` deliberately weakens file confinement and
  allows transfers to literal paths/`LOGDIR`s declared in SQL. Use it only
  with trusted servers and for 1.14.x migration compatibility; keep the
  default `false` otherwise. See `SECURITY.md`.

### Tests

- Coverage for the default refusals, opt-in load/unload outside
  `LocalDataDir`, declared `LOGDIR` destination selection across instructions
  and multiple declarations, `LocalDataDir` precedence, missing/log validation
  and collision safeguards, kill-switch priority, option round-tripping and
  pool-key separation.

## 1.15.1

### Fixed

- Stricter external-table statement parsing: `CREATE EXTERNAL TABLE` and
  `FROM EXTERNAL` constructs must follow the external-table grammar directly
  (qualified/quoted identifier targets, optional column list or `SAMEAS`
  table, then `USING (...)` with `REMOTESOURCE`). Arbitrary clauses between
  the target and `USING` no longer authorize a transfer, while modern
  identifier-target `DATAOBJECT(...)` syntax keeps working.
- Load/unload transfers are bound to the construct direction and each declared
  path can be used at most once per statement. Server-supplied file names are
  length-bounded, and log transfers additionally require a matching declared
  `LOGDIR`, a known log type, unique `(name, type)` pairs and at most three
  log files per statement.
- A server log transfer for a statement without `LOGDIR` is drained and
  ignored: nothing is written locally and the connection is not faulted.
- Pending unload streams and files created exclusively by the statement are
  closed and removed when a reader fails or is cancelled, when the next
  statement starts, and when the connection closes.
- Nested block comments are handled consistently by parameter scanning, SQL
  rewriting and the external-table statement classifier.

## 1.15.0

### Fixed

- **Security:** external-table file transfers are now gated on the statement
  the client actually sent. A server-requested load, unload or log transfer
  is accepted only when that statement names an `EXTERNAL` table with
  `REMOTESOURCE` and the server-named path equals a literal path from the
  statement (or the generated `NZ_BULK_<guid>` marker for `NzBulkCopy`).
  Transfers arriving in the answer to any other statement — including the
  driver's own statements during `Open` — are refused before the named file
  is touched, raise `NetezzaException`, and fault the connection so it is not
  returned to a pool and must be reconnected.
- Ordinary local files now always require `LocalDataDir` and must stay inside
  it, including loads and log files. Windows device paths are refused —
  including `\\.\C:\...`, `\\?\...`, `//./...` and `//?/...` forms that
  previously escaped confinement — except a simple Windows named pipe
  (`\\.\pipe\NAME`). Link/reparse checks cover the target and directories
  below the `LocalDataDir` root.
- Server log transfers are confined to `LocalDataDir`: the server's log
  directory is never used as a destination, must match a declared `LOGDIR`
  when one is present, and the supplied name must be a simple file name with
  log type 1 (`.nzlog`), 2 (`.nzbad`) or 3 (`.nzstats`).

### Added

- `ExternalTableTransfers` connection option (default `true`; on
  `NzConnectionStringBuilder`, in `ConnectionString`/`SafeConnectionString`
  and in the transparent-pool key). Setting it to `false` refuses every
  server-requested transfer and makes `BulkInsertEnabled` false, so
  `NzBulkCopy` falls back to row-by-row inserts. There is no legacy bypass.

### Changed

- **Consumer-visible (breaking):** applications that use ordinary
  external-table files must set `LocalDataDir` and name the file as a literal
  path in the `EXTERNAL` statement (or `DATAOBJECT('...')`). A bare external
  source name authorizes no server-named path and fails closed. `NzBulkCopy`
  in-memory transfers are unchanged except under the new kill switch.
- Regression coverage: statement classification, path/pipe confinement and
  replay-server protocol tests refused/accepted `l`/`u`/`U`/`e` transfers,
  including transfers injected into the answer to the driver's `Open`
  queries, pool non-return after refusal, and matching positive
  load/unload/log and bulk-copy flows.

## 1.14.2

### Changed

- README presentation, which is also the NuGet package page: raw HTML was
  replaced with Markdown and absolute image URLs from an allowed NuGet host,
  Installation and Quick start moved to the top, jump links were added, the
  relative `SECURITY.md` link was fixed, and the pooling and
  `CharVarcharEncoding=latin9` notes were corrected. The duplicate H1 was
  removed because NuGet already shows the package title.

### Fixed

- Troubleshooting guide: corrected the stale statement that `Pooling=true`
  does not enable pooling.

## 1.14.1

### Added

- `THIRD-PARTY-NOTICES` file containing the MIT licence notice for code
  adapted from SmartWire (`KerberosAuth.cs`, `RemoteSourceRewrite.cs`,
  `ErrorRules.cs`). It is shipped in the repository and included in the
  NuGet package.

## 1.14.0

### Added

- `SslTargetHost` connection option (aliases `Ssl_Target_Host`,
  `TlsTargetHost`, `Tls_Target_Host`): the host name presented for TLS
  server-name indication and matched against the server certificate when the
  host name is verified, instead of the dialed `Host`. This makes
  `verify-full` work through a loopback SSH tunnel or another forwarder
  whose address the certificate does not name (`Host=127.0.0.1` dials the
  tunnel; `SslTargetHost` names the appliance). TCP dialing and the
  Kerberos service principal still use `Host`. The option round-trips
  through `NzConnection.ConnectionString` and `SafeConnectionString` (and
  therefore distinguishes transparent pool entries), and is exposed on
  `NzConnectionStringBuilder`. Currently recognized by this .NET driver
  only; connection strings using it are rejected as an unknown key by the
  other JustyBase drivers for now.

## 1.13.1

### Fixed

- Named-pipe `EXTERNAL` loads (`REMOTESOURCE 'dotnet'`) work again. The
  1.13.0 `LocalDataDir`/reparse-point safety probe ran `FileInfo` on
  `\\.\pipe\...` device paths; that opens a pipe-instance handle, consumes
  the server's only listening instance, and makes the real data-file open
  fail with "All pipe instances are busy" (`Error opening file` during
  imports). Device paths now bypass the file-system containment and
  link/reparse checks (they are not file-system entries).

### Tests

- Regression coverage for named-pipe paths: device paths are recognized,
  `LocalDataDir` leaves them untouched, and the reparse probe no longer
  consumes the only pipe instance.
- Live integration tests aligned with the 1.13.0 contracts: TLS certificate
  failures surface as `NetezzaException` wrapping `AuthenticationException`,
  unsupported bulk-copy values are rejected, aborted transactions refuse
  statements with `25P02` until `ROLLBACK`, and pooling stays opt-in for the
  credential and plain connection-string constructors.

## 1.13.0

Inspired by the SmartWire pure .NET driver's ADO.NET surface and
session-semantics hardening; phases 1–4 of the resulting roadmap
(provider completeness, transaction/pool session hygiene, and protocol
hardening).

### Added

- `DbBatch`/`DbBatchCommand` (`NzBatch`, via `connection.CreateBatch()` or
  the factory): all commands execute as one combined SQL text in a single
  round trip, each with its own parameters; after `ExecuteNonQuery`/
  `ExecuteScalar` each command's `RecordsAffected` holds its own count
  (-1 when the statement carries none, after an error, and after
  `ExecuteReader`).
- `NzDataAdapter` and factory support (`CreateDataAdapter`, plus
  `CreateBatch`/`CreateBatchCommand` and `CanCreateBatch`/
  `CanCreateDataAdapter`), and `NzFactory.Register()` to register the
  singleton under `JustyBase.NetezzaDriver` (idempotent).
- Standard `DbConnection.GetSchema()` collections on top of the system
  catalog: `MetaDataCollections`, `Restrictions`,
  `DataSourceInformation`, `Databases`, `Schemas`, `Tables`, `Views`,
  `Columns`, `Procedures`, `Synonyms`, `Sequences`, and key collections
  (`PrimaryKeys`, `UniqueKeys`, `ForeignKeys`, `ReferencingKeys`), with
  documented restrictions. The typed `connection.Meta` API is unchanged.
- Exact `NUMERIC(38)` reader access: `GetSqlDecimal`,
  `GetBigInteger`, `GetFieldValue<SqlDecimal>`/`GetFieldValue<BigInteger>`
  (NULL reads as `SqlDecimal.Null` from `GetSqlDecimal`).
- `CharVarcharEncoding=latin9` (ISO-8859-15) option; the Latin-1 default
  is unchanged.
- `TcpKeepAlive`, `TcpKeepAliveIdle` (60 s), `TcpKeepAliveInterval`
  (15 s) and `TcpKeepAliveCount` (4) connection options, applied per
  socket option with OS-default fallback and a warning where the
  platform refuses a value.
- Synthesised SQLSTATEs: NPS sends none on the wire, so `NetezzaException.SqlState`
  now maps known error texts to codes (backend-supplied codes win,
  message text unchanged), including `57014` for command timeouts.
- `Prepare()` now validates on the client (empty text, unterminated
  literal/identifier/dollar-quote/comment, unbindable parameter values,
  closed connection) and caches the parsed template.
- **Transparent pooling**: with `Pooling=true`, `NzConnection` pools
  sessions process-wide (validated with `SELECT 1` on rent, bounded by
  `MaxPoolSize`/`PoolTimeout`, pruned by idle timeout/lifetime;
  `NzConnection.ClearPool(...)`/`ClearAllPools()` close idle sessions).
  Sessions a statement may have changed are closed physically instead of
  pooled — in the transparent pool and in `NzConnectionPool` alike.
  `MarkSessionDirty()` forces that close for changes the driver cannot see.
- `Session.<name>` connection-string settings from the shared allowlist
  (`time_zone`, `client_application_name`, `query_timeout`, …), applied
  after login and part of the transparent-pool key; unknown names are
  rejected at construction.
- Aborted-transaction tracking: after a failed statement in a transaction,
  further statements (except `ROLLBACK`) are refused locally with SQLSTATE
  `25P02`; COMMIT of an aborted transaction sends `ROLLBACK` and throws
  `40000`, as do a COMMIT answered with the ROLLBACK tag or the
  "COMMIT ignored" notice; losing the connection during COMMIT throws
  `08007` (outcome unknown). SQL-text `BEGIN`/`COMMIT`/`ROLLBACK` now
  track `InTransaction` like the API. `TransactionAborted` exposes the state.
- `RequireForwardSecrecy` option: refuses non-forward-secret TLS sessions
  and cleartext fallbacks before authentication. On Linux the driver offers
  its own cipher-suite list (including the static-RSA suite NPS 7.2 needs)
  instead of depending on the host OpenSSL configuration. Certificate
  failures now name the cause (SAN names/addresses, untrusted chain hint,
  expiry) and are distinguished from no-shared-cipher negotiation failures.
- Kerberos authentication (sendauth code 2 and GSS code 7) via BCL
  `NegotiateAuthentication`, adapted from SmartWire's MIT-licensed
  KerberosAuth: ambient ticket-cache/SSPI credentials by default, explicit
  principal via `KerberosUsername`/`KerberosPassword`/`KerberosDomain`, and
  strict mutual authentication with `Kerberos=true` (password fallback and
  unverified AUTH_OK refused). Kerberos sessions announce the ODBC client
  type so NPS runs sendauth with a verifiable AP-REP, and
  `REMOTESOURCE 'jdbc'`/`'dotnet'` is rewritten to `'odbc'` for them.
  `LastKerberosAuthCode` records the offered code. Host must be the
  appliance FQDN (an IP literal cannot match the `netezza/<fqdn>` SPN).
- External-table local-file safety: `LocalDataDir` confines local file I/O,
  symlinks/reparse points are refused, unload targets are exclusive-create
  by default (`UnloadOverwrite`/`UnloadTimestamp` to override), load
  `.nzlog`/`.nzbad`/`.nzstats` files are never overwritten, and a file
  created by a failed unload is removed again.

### Changed

- **Consumer-visible (breaking):** connection strings are validated
  strictly — unknown keys, malformed/out-of-range values for known keys
  (previously `Port=abc` silently became 5480), and conflicting alias
  values are rejected at construction. Error messages name the key and
  the allowed shape, never the supplied value. `Timeout=0` still keeps
  the 15 s default.
- **Consumer-visible (breaking):** parameter rendering is exact and
  single-path. `TimeOnly` keeps its fraction, `TimeSpan` keeps sign,
  days and fraction, `DateTimeOffset` binds only at zero offset (else
  `NotSupportedException`), `BigInteger`/`SqlDecimal` bind exactly
  unquoted, enums bind as their underlying number, and unsupported value
  types now throw `NotSupportedException` instead of being sent as a
  culture-sensitive `ToString()` string literal. Rendering no longer
  depends on the thread culture on any path (commands, bulk-copy
  fallback inserts, catalog literals).
- **Consumer-visible:** `GetDecimal`/`GetFieldValue<decimal>` on a
  precision 29–38 `NUMERIC` value throw `NetezzaException` with SQLSTATE
  `22003` instead of `InvalidCastException` (the exact text remains
  available via `GetString` or the new exact accessors).
- The session now announces `SET CLIENT_VERSION = 'Release 12.0.5.0'`
  (was `11.1.0.0`), so NPS 11.2 releases JSON/JSONB/JSONPATH values to
  this client; those types decode as UTF-8 when valid, Latin-9 otherwise,
  independent of `CharVarcharEncoding`.
- **Consumer-visible (breaking):** transactions always report
  `IsolationLevel.Serializable` (the level NPS actually runs).
  `BeginTransaction(IsolationLevel.Serializable)` is now accepted;
  `ReadCommitted`/`Unspecified` requests map onto it. Previously the
  driver reported `ReadCommitted` and rejected `Serializable`.
- **Consumer-visible (breaking):** with `Pooling=true`, `Close()` returns
  the session to the transparent pool instead of closing it (including
  when the string came from the parameterless builder, whose shaping
  default has always been `Pooling=true`). Set `Pooling=false` for a
  fresh physical session per `Open()`.
- **Consumer-visible (breaking):** an unload whose target file already
  exists now fails the statement and leaves the file untouched (previously
  it was silently overwritten, possibly leaving a stale tail), and load
  log files are written under a fresh `.2`/`.3` name instead of replacing
  the previous log. See `UnloadOverwrite`/`UnloadTimestamp`.
- **Consumer-visible (breaking):** `CharVarcharEncoding=utf8` decoding is
  strict: invalid UTF‑8 bytes fail with SQLSTATE `22021` (naming the
  column) instead of decoding with U+FFFD replacements. The connection
  stays usable; an open transaction is not aborted by the decode failure.
- Cancel hardening: the cancel socket dials the session's connected
  endpoint (no second DNS lookup), reads to EOF under one 5 s deadline, is
  never sent for idle or already-complete answers, and is resent once if
  the backend has not ended the statement by half the drain deadline.
  Command timeouts carry SQLSTATE `57014`.

### Documentation

- Kerberos authentication documented in `src/docs/connection_options.md`
  (options, strictness semantics, FQDN requirement, ODBC announcement and
  REMOTESOURCE rewriting).

### Tests

- New unit coverage for parameter-literal exactness, strict
  connection-string validation, Latin-9/JSON decoding, TCP keepalive
  options, SQLSTATE synthesis, `Prepare()` validation, `DbBatch`
  (replay-wire), factory registration, `NzDataAdapter`, `GetSchema`
  restrictions against the replay server, and exact `NUMERIC(38)`
  accessors (including a crafted wide-text row).
- New unit coverage for aborted-transaction semantics (25P02/40000/08007
  via replay fault injection), SQL-text transaction tracking, pool-hygiene
  statement classification, transparent pool reuse/dirty rejection/timeout,
  explicit-pool dirty disposal, `Session.*` validation/application, idle
  cancel suppression, and external-file safety (confinement, exclusive
  create, timestamped names, failed-unload cleanup).

## 1.12.4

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
