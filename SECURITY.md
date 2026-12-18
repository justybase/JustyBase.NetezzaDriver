# Security policy

## Supported versions

| Version | Supported |
|---|---|
| 2.0.x | Yes |
| < 2.0 | No |

## Reporting a vulnerability

Please do **not** open a public issue for a suspected vulnerability. Use
GitHub's private vulnerability reporting on the repository:

<https://github.com/justybase/JustyBase.NetezzaDriver/security/advisories/new>

Include the driver version, .NET version, a minimal reproducer, and the
connection options involved (`SslMode`, `SslCertFilePath`,
`RejectUnauthorized`). We will acknowledge the report and coordinate a fix and
disclosure.

## Security model

### TLS

- `SslMode=prefer` is the default and validates the chain and host name when
  the server upgrades the session.
- `SslMode=require` is encrypted but does not validate the certificate by
  default; use `verify-ca` or `verify-full` for production.
- `SslCertFilePath` is a PEM **CA bundle**, not a client certificate. No client
  certificate is sent. Custom-CA validation requires the server-authentication
  EKU on the leaf certificate.
- `RejectUnauthorized=false` is accepted only for `disable`, `prefer` and
  `require`. It cannot weaken `verify-ca` or `verify-full`.
- TLS 1.2 and TLS 1.3 are enabled. Older protocol versions are not offered.

See [src/docs/tls_and_encoding.md](src/docs/tls_and_encoding.md) for the full
matrix.

### Cancel requests

`CancelQuery()` and `CancelQueryAsync()` open a separate TCP connection to the
same host and port and send the backend process id and secret key. That cancel
socket is **plaintext even when the main session uses TLS**: the cancel
protocol does not carry a TLS handshake, and the server identifies the target
session by pid + secret key. The key is not the account password, but it is
session-sensitive; restrict who can reach the SQL port and treat cancel
diagnostics as sensitive.

### Credentials

- Connection strings contain a password in clear text by design. Do not log
  them. Use `NzConnectionStringBuilder.SafeConnectionString` or
  `ToSafeString()` to redact the password before writing diagnostics.
- The driver does not write passwords or result values to logs at information
  level. Debug logging can include SQL text, rendered parameter values, protocol
  payloads and result values, and must be treated as sensitive. See
  [src/docs/logging.md](src/docs/logging.md).
- `SendClientOsUser` defaults to `true`: the driver discloses the local
  operating-system account in the client-info statement, where the server
  records it as `_V_SESSION.CLIENT_OS_USERNAME`. Set `SendClientOsUser=false`
  when the account name must not leave the machine.
- Prefer a secret store or environment variables over checked-in connection
  strings.

### SQL construction

Parameters are rendered inline as escaped SQL literals, matching the Python
`nzpy_extended` driver. The parser skips string literals, dollar-quoted strings
(`$$...$$` and `$tag$...$tag$`), quoted identifiers, line comments, block
comments and `::` casts. This prevents placeholder substitution inside those
regions, but it is not a substitute for validating dynamic SQL:

- Never concatenate untrusted identifiers into SQL. Identifiers cannot be
  parameterized; validate them against an allow-list.
- Use parameters for values, not string interpolation.
- Treat `CommandText` and server error text as sensitive.

### Bulk copy and external tables

External-table transfers are server-driven protocol messages: the server can
ask the client to read a local file into a load, write unload data to a local
file, and send related log/bad/stats files. The driver therefore treats a
transfer as authorized only when the statement it just sent names an
`EXTERNAL` table with `REMOTESOURCE`, and the server-named path equals a
literal path from that statement (or, for `NzBulkCopy`, its generated
in-memory marker). Transfers in the answer to any other statement — including
the driver's own statements issued while opening a connection — are refused.

Ordinary local files additionally require `LocalDataDir` and must stay inside
it; the target and intermediate directories below that root must not be links
or reparse points. Windows device paths are refused except a simple named
pipe (`\\.\pipe\NAME`, Windows only). By default server log files are written
inside `LocalDataDir` under a validated simple name, never at the server's
directory, and never overwrite an existing log. `ExternalTableTransfers=false`
disables every transfer and forces `NzBulkCopy` to row-by-row inserts. A
refused transfer faults the session: close the connection and reconnect rather
than reusing it through a pool.

`HonorDeclaredExternalPaths` defaults to `false` and keeps the behavior
above. Setting it to `true` deliberately weakens file confinement for
migration compatibility: literal external-table load/unload paths declared in
SQL are honored without `LocalDataDir` (and may lie outside it), and server
log files are written to the matching `LOGDIR` declared in the current
statement instead of `LocalDataDir`. The statement/direction/exact-match gate,
device-path and target-link checks, log name/type/limit validation,
`ExternalTableTransfers=false` priority, fault-on-refusal behavior and
`NzBulkCopy` semantics remain in force, and directories are never created
automatically. Enable this option only for trusted servers and trusted SQL /
1.14.x migration compatibility; do not use it to compensate for untrusted
input or an untrusted appliance.

Residual risks remain by design: the check is path-based rather than
handle-based, so a local attacker who can swap entries inside a writable
`LocalDataDir` between validation and open (symlink TOCTOU) is outside this
model. Keep `LocalDataDir` private to the application account.

`NzBulkCopy` uses the external-table protocol with `REMOTESOURCE 'jdbc'` and a
UTF-8 text format. Values containing unsupported control characters fall back
to row-by-row inserts. Review the target table and column list before loading
untrusted data.

## Dependency and release hygiene

- The package has no native dependencies.
- CI runs formatting, build and multi-TFM unit tests on Linux and Windows,
  coverage and offline conformance on Linux, a NativeAOT smoke publish/run, an
  ApiCompat gate against the last shipped package, and a pack smoke check.
- Publish workflows use NuGet trusted publishing (`nuget/login`) rather than a
  long-lived API key in the repository.
