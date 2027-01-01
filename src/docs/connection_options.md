# Connection options

`NzConnection` accepts a standard ADO.NET connection string. Keyword matching
is case-insensitive, and common cross-driver aliases are accepted. Check the
other driver for its complete vocabulary; for example, Java also accepts
`sslmode=allow`, which this driver does not implement.

## Required options

| Canonical key | Aliases | Description |
|---|---|---|
| `Host` | `Server` | Appliance host name or IP address. |
| `User` | `Username` | User name. |
| `Password` | `Pwd` | Password. Standard double-quote quoting and the legacy `{...}` form are both accepted. |

## Optional options

| Canonical key | Default | Description |
|---|---:|---|
| `Database` | none | Initial database. It may also be supplied to the constructor overload; most servers require one for normal use. |
| `Port` | `5480` | SQL port. |
| `Timeout` | `15` s | **Connect** timeout. `0` keeps the 15-second default; a negative or non-numeric value is rejected. This is not the command timeout. |
| `BulkInsert` | `true` | Enables the external-table path used by `NzBulkCopy`. `false` forces row-by-row inserts. The external path is used only when `ExternalTableTransfers` is also `true`. |
| `ExternalTableTransfers` | `true` | Kill switch for server-requested external-table file transfers (loads, unloads and log files). `false` refuses every transfer message and forces `NzBulkCopy` to row-by-row inserts. See [External-table local files](#external-table-local-files). |
| `HonorDeclaredExternalPaths` | `false` | Opt-in compatibility mode for ordinary external-table transfers. `true` honors literal paths declared in the current SQL without requiring `LocalDataDir` or confining files to it, and writes log files to the matching declared `LOGDIR`. `false` keeps the secure 1.15 behavior. See [External-table local files](#external-table-local-files). |
| `SslMode` | `prefer` | TLS policy: `disable`, `prefer`, `require`, `verify-ca`, `verify-full`. |
| `SslCertFilePath` | none | PEM bundle of trusted CA certificates. This is **not** a client certificate. Aliases: `SslCerFilePath`, `Ssl_Cert`, `SslCert`. |
| `SslTargetHost` | none (the dialed `Host`) | Host name used for TLS server-name indication and matched against the server certificate when the host name is verified, instead of the dialed `Host`. For connections that dial a different address than the certificate names — an SSH tunnel on loopback, a proxy, a port forward. It changes nothing else: TCP dialing and the Kerberos service principal still use `Host`. Aliases: `Ssl_Target_Host`, `TlsTargetHost`, `Tls_Target_Host`. |
| `RejectUnauthorized` | `true`, except `require` where it defaults to `false` | Overrides certificate validation for `disable`, `prefer` and `require`. It cannot weaken `verify-ca` or `verify-full`. |
| `RequireForwardSecrecy` | `false` | Refuses TLS sessions negotiated with static RSA key exchange (no forward secrecy — NPS 7.2's mode) before any credential is sent, and refuses cleartext fallbacks as well. When false, such a session logs one warning per connection. |
| `CharVarcharEncoding` | `latin1` | Encoding of DBOS `CHAR`/`VARCHAR` values: `latin1`, `latin9` (ISO-8859-15) or `utf8`. |
| `SendClientOsUser` | `true` | Whether the local OS account is disclosed to the appliance (it surfaces as `_V_SESSION.CLIENT_OS_USERNAME`). Set `false` where the account name must not leave the machine. |
| `SecurityLevel` | none | Legacy TLS spelling. It is mutually exclusive with `SslMode`. |
| `TcpKeepAlive` | `true` | TCP keepalive probes on the session socket. |
| `TcpKeepAliveIdle` (`TcpKeepaliveIdle`) | `60` s | Silence before the first keepalive probe. |
| `TcpKeepAliveInterval` (`TcpKeepaliveInterval`) | `15` s | Seconds between keepalive probes. |
| `TcpKeepAliveCount` (`TcpKeepaliveCount`) | `4` | Unanswered probes tolerated before the OS drops the connection. The count is parsed and round-trips; runtimes that expose no socket option for it keep the OS default for later probes. |

## Strict validation

Connection strings are validated when the `NzConnection` is constructed,
before any network I/O:

- an **unknown key** is rejected (the message names the key — never its
  value — and suggests the closest known key for near-misses such as
  `SecurtyLevel`);
- a known key with a **malformed or out-of-range value** is rejected
  (`Port` must be 1–65535, timeouts and pool sizes must be non-negative,
  booleans must parse), instead of silently falling back to a default;
- **conflicting aliases** (`User` vs `Username`, `Host` vs `Server`,
  `Password` vs `Pwd`) with different values are rejected; equal values are
  accepted. `SslMode` and `SecurityLevel` remain mutually exclusive.

Custom keys can no longer be stashed on a connection string passed to
`NzConnection` (the builder remains a plain `DbConnectionStringBuilder` for
that purpose, but unknown keys then fail validation at connection creation).

## Authentication and Kerberos

Password authentication (the appliance's cleartext/MD5/SHA-256 exchanges)
works as before and remains the default. Kerberos is supported for the
server's KRB5 sendauth (code 2) and GSS (code 7) offers, built on the BCL
`NegotiateAuthentication` (SSPI on Windows, GSSAPI on Linux/macOS — no
native client library to install):

| Key | Default | Description |
|---|---:|---|
| `Kerberos` | `false` | Strict mode: mutual authentication is required. A password fallback, an `AUTH_OK` without a Kerberos exchange, or a GSS exchange ending without a verified AP-REP is refused. |
| `KerberosUsername` | none | Explicit principal for unattended use. Setting it (or `Kerberos=true`) also announces the ODBC client type. |
| `KerberosPassword` | none | Password for `KerberosUsername`. Never included in `SafeConnectionString`. |
| `KerberosDomain` | none | Realm/domain when the user name does not imply it. |

With neither key set, an offered Kerberos exchange uses the **ambient**
credentials — the OS ticket cache (`kinit`) on Linux/macOS, the logged-on
user's LSA credentials on Windows — and a GSS exchange ending without an
AP-REP only logs a warning. The exchange runs with synchronous I/O even
under `OpenAsync` (one-time login cost).

Kerberos needs the appliance **FQDN** as `Host` (the service principal is
`netezza/<fqdn>`; an IP literal cannot match a KDC entry and the failure
message says so). `connection.LastKerberosAuthCode` records which code the
server offered (2 or 7). Because Kerberos sessions announce the ODBC
client type, the driver rewrites `REMOTESOURCE 'jdbc'`/`'dotnet'` to
`'odbc'` in outgoing SQL for such sessions (only the option value, only in
statements containing `EXTERNAL`; literals/comments untouched) — including
the internal statement used by `NzBulkCopy`.

With `Kerberos=true` (or an explicit `KerberosUsername`) the `Password` key
becomes optional.

`SslMode` and `SecurityLevel` cannot appear in the same connection string. That
is rejected instead of silently picking one policy.

Accepted aliases: `SslMode` / `Ssl_Mode`, `SecurityLevel` / `Security_Level`,
`SslTargetHost` / `Ssl_Target_Host` / `TlsTargetHost` / `Tls_Target_Host`,
`RejectUnauthorized` / `Reject_Unauthorized`, `CharVarcharEncoding` /
`CharVarCharEncoding` / `Char_Varchar_Encoding` / `CharVarEncoding`, and
`SendClientOsUser` / `Send_Client_Os_User` / `ClientOsUser` /
`Client_Os_User`.

`SslTargetHost` is currently recognized by this .NET driver only. The other
JustyBase drivers reject unknown keys, so a connection string using it is
not portable to them yet.

## Pooling

Two mechanisms exist. Transparent pooling is opt-in per connection string:
with `Pooling=true`, `NzConnection.Open()` rents a validated session from a
process-wide pool keyed by the full connection string (including
`Session.*` settings) and physical-open parameters, and `Close()` returns
it. Sessions are validated with `SELECT 1` on rent; failures are discarded
and replaced. A session is closed physically — never pooled — when a
statement may have changed it (fail-closed classification: `SET`, `RESET`,
`CALL`, temp objects, `ALTER SESSION`, any unrecognised verb), when its
transaction is aborted, when it is protocol-faulted, when a cancel is in
flight, or when it is closed mid-statement. An open transaction is rolled
back before a clean session is returned. After such a call (for example a
procedure invoked from a query), set `connection.MarkSessionDirty()` to
force the physical close. `NzConnection.ClearPool(connection)` closes the
idle sessions for one connection string; `ClearAllPools()` closes all of
them. After `Close()`, `Database`/`DataSource` keep their values.

The transparent-pool key includes the full connection string, the physical
open parameters, the OS identity and `KRB5CCNAME`; two OS/Kerberos identities
in one process never share a pooled session.

Borrowers waiting for capacity on a full transparent pool, synchronous
`Open()` and asynchronous `OpenAsync()` alike, share one FIFO queue: a returned
session wakes the waiter at the head and is handed to it before any new
physical session is opened, even at `MaxPoolSize`. Cancellation or
`PoolTimeout` removes only the waiter that gave up; a cancelled waiter never
consumes a session. A reader opened with `CommandBehavior.CloseConnection`
closes its connection when the reader is closed or disposed, which returns a
healthy session to the pool. Dispose every reader even after reading all rows:
the session stays reserved until then, and disposing an older reader does not
release a lease held by a newer command.

The explicit `NzConnectionPool` adds min-size maintenance, checkout
validation intervals and background eviction. Its physical connections
never join the transparent pool (the `Pooling` key is stripped from its
template), and the same dirty-session rejection applies on return.

| Canonical key | Default | Description |
|---|---:|---|
| `Pooling` | off when absent | `true` enables transparent pooling for `NzConnection`. (The builder's shaping default is `true`, so a builder-produced string pools unless set to `false`.) |
| `MinPoolSize` | `0` | Minimum idle connections maintained by `NzConnectionPool` (transparent pool: unused). |
| `MaxPoolSize` | `10` | Maximum open sessions of one pool. |
| `PoolTimeout` | `15` s | How long a transparent-pool `Open()` waits for a free session before failing. |
| `ConnectionIdleTimeout` | `30` s | Idle time after which a pooled session is closed (explicit pool: eviction; transparent pool: pruned on rent/return). |
| `ConnectionLifetime` | `0` (unlimited) | Maximum age of a pooled session. |
| `ConnectionValidationInterval` | `30` s | Explicit pool: validate with `SELECT 1` when idle at least this long (`0` = every checkout). Transparent pool always validates on rent. |

## Session settings (`Session.<name>`)

Per-session settings can be baked into the connection string and are applied
right after login (and therefore form part of the transparent-pool key):

```
Session.time_zone=Europe/Warsaw;Session.client_application_name=etl-nightly;Session.query_timeout=300
```

Supported names: `time_zone`, `client_application_name`,
`client_workstation_name`, `client_user_id`, `client_accounting_string`,
`priority`, `query_timeout`, `inlist_threshold`, `show_deleted_records`,
`serializable`, `max_query_restarts`, `enable_hashjoin`, `enable_mergejoin`,
`enable_nestloop`, `enable_seqscan`, `enable_jit_stats`, `enable_jit_join`,
`enable_factrel_planner`, `factrel_size_threshold`. An unknown name is
rejected at construction. Values are sent as string literals
(`SET <name> = '<value>'`); a value cannot contain `;` unless quoted in the
connection string.

## External-table local files

| Canonical key | Default | Description |
|---|---:|---|
| `ExternalTableTransfers` | `true` | Kill switch for server-requested external-table transfers. When `false`, every load (`l`), unload (`u`/`U`) and log (`e`) transfer message is refused, and `NzBulkCopy` uses row-by-row inserts (`BulkInsertEnabled` becomes `false`). `HonorDeclaredExternalPaths=true` is a separate opt-in destination mode and cannot override this kill switch. |
| `LocalDataDir` | none | In the default mode (`HonorDeclaredExternalPaths=false`), directory that ordinary external-table load sources, unload targets and log files must be under. Required for those transfers (exceptions: in-memory `NzBulkCopy` rows and a validated Windows named pipe). Paths escaping it are refused before opening. With it set, server load logs (`.nzlog`/`.nzbad`/`.nzstats`) are written inside it instead of the server's log directory. With `HonorDeclaredExternalPaths=true`, it is not required and does not confine data files or redirect log files. |
| `HonorDeclaredExternalPaths` | `false` | Opt-in compatibility mode: honor literal load/unload paths declared in the current external-table statement without `LocalDataDir`, and write log files into the matching `LOGDIR` declared by that statement. The statement/direction/exact-match gate and all file validation remain. Weakens file confinement; use only for trusted servers / migration compatibility. |
| `UnloadOverwrite` | `false` | Allow an unload to replace an existing local target file. Default: the statement fails naming the file and the file is untouched. |
| `UnloadTimestamp` | `false` | On a taken unload name, write `NAME.YYYYMMDD-HHMMSS` (then `.2`/`.3`) with a warning instead of failing. `UnloadOverwrite` wins when both are set. |

A server-requested transfer is accepted only for the statement the driver has
just sent, and only when all of the following hold:

- the statement, parsed as SQL (string literals, quoted identifiers,
  dollar-quoted strings, line comments and nested block comments are ignored
  for keyword purposes), contains an actual external-table construct with
  `REMOTESOURCE` inside that construct's `USING (...)` option list:
  `CREATE EXTERNAL TABLE [name] '...' ... USING (...) AS ...`,
  `CREATE EXTERNAL TABLE name [(cols) | SAMEAS table] USING (...)`,
  `FROM EXTERNAL [name] '...' ... USING (...)` or
  `CREATE TABLE ... AS SELECT ... FROM EXTERNAL '...' ... USING (...)`. The
  target, optional column list/`SAMEAS` clause and `USING (...)` must follow
  the external-table grammar directly; unrelated tokens or clauses in
  between do not count. `EXTERNAL`/`REMOTESOURCE` column names,
  `WHERE EXTERNAL = '...'`, or a `DATAOBJECT(...)` call elsewhere in the
  statement do not count;
- the direction is bound to the construct: `FROM EXTERNAL '...'` authorizes
  only a load source (the file may be sent to the server), and
  `CREATE EXTERNAL TABLE '...'` only an unload target (the file may be written
  locally). Each declared path can be used at most once per statement;
- the server-named path equals a literal path in that construct:
  `CREATE EXTERNAL TABLE '...'`, `FROM EXTERNAL '...'` or a `DATAOBJECT('...')`
  option inside its `USING (...)` (`NzBulkCopy` instead names its generated
  `NZ_BULK_<guid>` marker). The comparison is raw or after full-path
  normalisation - case-insensitive on Windows, ordinal elsewhere. A statement
  that references an external source only by a bare name authorizes no path
  and fails closed;
- in the default mode (`HonorDeclaredExternalPaths=false`), for ordinary files
  `LocalDataDir` is configured and the target is inside it. The target file
  and directories between it and the `LocalDataDir` root must not be symbolic
  links or reparse points (the configured root itself is the operator's
  responsibility);
- the path is not a device path. The sole exception is a Windows named pipe
  of the exact form `\\.\pipe\NAME` with a single simple name (no separators,
  drive/stream colon or `..`), which needs no `LocalDataDir`. Other prefixes
  such as `\\.\C:\...`, `\\?\...`, `//./...` and `//?/...` are refused.

### Default mode (`HonorDeclaredExternalPaths=false`)

This is the secure default and keeps the 1.15.1 behavior unchanged. Log files
follow the same statement gate for both import/load (`FROM EXTERNAL`) and
export/unload (`CREATE EXTERNAL TABLE ... AS`) constructs. A log file is
always written inside `LocalDataDir`, never at the server's directory. The
active construct must declare `LOGDIR` in its `USING (...)` options and the
server-named log directory must match it. A server log transfer for a
statement without `LOGDIR` is drained and ignored: no file is written, and
the connection is not faulted. When `LOGDIR` is declared, the server-supplied
log name must be one simple file name (no path separators, drive/stream
colon, `..` or NUL), the log type must be `1` (`.nzlog`), `2` (`.nzbad`) or
`3` (`.nzstats`), the same `(name, type)` can be transferred only once per
statement, and at most three log files are accepted for one statement.
Server-supplied file names are length-bounded.

### Opt-in compatibility mode (`HonorDeclaredExternalPaths=true`)

This mode honors the literal external-table paths and `LOGDIR` declared in the
SQL statement without weakening the 1.15 statement/direction/exact-match gate.
It deliberately weakens file confinement compared with the default mode, so
enable it only for trusted servers and 1.14.x migration compatibility.

- Load sources (`FROM EXTERNAL` / `DATAOBJECT('...')`) and unload targets
  (`CREATE EXTERNAL TABLE '...'` / `DATAOBJECT('...')`) are opened at the
  literal path declared in the current statement even when `LocalDataDir` is
  not configured or the path lies outside it. `LocalDataDir` neither
  confines these files nor is required. A path the current statement did not
  declare (or a wrong-direction or repeated path) is still refused.
- Server log files are written to the matching `LOGDIR` declared by the
  current statement, never to `LocalDataDir` (even when `LocalDataDir` is
  also set). The server-named log directory must still equal a declared
  `LOGDIR`; when one statement declares several, the matching declared entry
  is used. Different statements on one connection may declare different
  `LOGDIR`s. A statement without `LOGDIR` still drains and ignores log
  payloads without writing a file or faulting the connection.
- Log name validation, types `1`/`2`/`3` and their `.nzlog`/`.nzbad`/`.nzstats`
  extensions, the maximum of three log files per statement, unique
  `(name, type)` pairs, no-overwrite `.2`/`.3` suffixes, device-path refusal
  (except the simple Windows named pipe for data transfers) and
  target-link/reparse-point checks remain in force. The `LocalDataDir`
  ancestor-link scan applies only in confined mode because there is no
  configured root in this mode.
- The driver never creates directories automatically. If a load/unload
  target parent directory or a declared `LOGDIR` does not exist, the transfer
  fails with a clear error and faults the connection.
- `ExternalTableTransfers=false` takes precedence over this option and still
  refuses every transfer. `NzBulkCopy` semantics are unchanged.

`NzBulkCopy` is the in-memory exception: its rows stream from memory under the
generated marker and need no `LocalDataDir`; a server unload request during a
bulk copy is refused, and server log payloads are drained without creating
files in both modes.

A refused server-requested transfer raises `NetezzaException` and faults the
session (`reconnect is required`): the connection is not returned to a pool.
Close it and reconnect instead of retrying on the same connection.

Symbolic links and reparse points are refused for unload targets, load
sources and log files in all modes. Load `.nzlog`/`.nzbad`/`.nzstats` files
are never overwritten: a taken name gets a `.2`/`.3` suffix with a warning.
When an unload fails, or an unload request opens a target that is never
filled before the statement completes (or the connection closes), the stream
is closed and a target file created exclusively by that statement is removed
again (overwrite-mode targets, pre-existing files and log files are never
removed).

## Examples

```csharp
// Minimal
new NzConnection("Host=nps.example.com;Database=ANALYTICS;User=etl;Password=secret");

// Cross-driver TLS and DBOS encoding
new NzConnection(
    "Host=nps.example.com;Database=ANALYTICS;User=etl;Password=secret;" +
    "SslMode=verify-full;SslCertFilePath=/etc/pki/netezza-ca.pem;" +
    "CharVarcharEncoding=utf8");

// Through a loopback SSH tunnel: dial 127.0.0.1, but verify the certificate
// against the appliance's real host name.
new NzConnection(
    "Host=127.0.0.1;Port=5648;Database=ANALYTICS;User=etl;Password=secret;" +
    "SslMode=verify-full;SslCertFilePath=/etc/pki/netezza-ca.pem;" +
    "SslTargetHost=nps.example.com");

// Builder
var builder = new NzConnectionStringBuilder
{
    Host = "nps.example.com",
    Database = "ANALYTICS",
    UserName = "etl",
    Password = "secret",
    SslMode = SslMode.VerifyFull,
    SslCertFilePath = "/etc/pki/netezza-ca.pem",
    CharVarcharEncoding = CharEncoding.Utf8,
};

using var connection = new NzConnection(builder.ConnectionString);

// Opt-in compatibility for SQL-declared external-table paths and LOGDIR
// (weakens file confinement; use only with trusted servers).
new NzConnection(
    "Host=nps.example.com;Database=ANALYTICS;User=etl;Password=secret;" +
    "HonorDeclaredExternalPaths=true");
```

## Runtime precedence

Connection-string values override constructor defaults. For example, a
constructor `sslCerFilePath` remains in effect only when the connection string
does not specify `SslCertFilePath`. The explicit `database` argument of the
`(connectionString, database, commandTimeoutSec, ...)` overload takes
precedence over the connection-string `Database`.

`ConnectionString` can be assigned while the connection is closed and throws
`InvalidOperationException` while it is open. `NzConnectionStringBuilder`
round-trips every supported option; `SafeConnectionString` replaces the
password with `********` for logs and diagnostics.

## Logging

`NzConnection` constructors accept an optional `ILoggerFactory`.
`NzConnectionStringBuilder.LoggerFactory` is a builder-only property: it is not
serialized into `ConnectionString`, so pass it to the constructor separately
when you build the connection from a string. See [logging.md](logging.md) for
categories, levels and the debug-payload warning.

## Command timeout is separate

`Timeout` in a connection string controls **opening a connection**. Command
timeouts are configured on the connection or on each command:

```csharp
connection.DefaultCommandTimeout = TimeSpan.FromSeconds(30);
using var command = connection.CreateCommand("SELECT ...");
command.CommandTimeout = 10; // seconds; 0 means no command timeout
```

See [timeout_and_cancel.md](timeout_and_cancel.md) for details.
