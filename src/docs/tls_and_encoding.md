# TLS and text encoding

The driver implements the shared `sslmode` vocabulary used by the other
JustyBase drivers: `disable`, `prefer` (default), `require`, `verify-ca` and
`verify-full`. The Java driver additionally accepts `allow`; that value is not
implemented here.

## TLS modes

| `SslMode` | Start plaintext | Require TLS | Validate chain | Validate host name |
|---|:---:|:---:|:---:|:---:|
| `disable` | yes | no | no | no |
| `prefer` (default) | yes | if the server asks | yes | yes |
| `require` | no | yes | no | no |
| `verify-ca` | no | yes | yes | no |
| `verify-full` | no | yes | yes | yes |

`prefer` starts unencrypted and upgrades when the backend requests a secured
session. `require` is encrypted but, like the other drivers, does not validate
the certificate by default. Production deployments should use `verify-full`
with a CA bundle.

```csharp
using var connection = new NzConnection(
    "Host=nps.example.com;Database=ANALYTICS;User=etl;Password=secret;" +
    "SslMode=verify-full;SslCertFilePath=/etc/pki/netezza-ca.pem");
```

## CA bundle, not a client certificate

`SslCertFilePath` (legacy spelling `SslCerFilePath`) points to a **PEM bundle of
trusted CA certificates**. It is not a client certificate and no client
certificate is sent during the handshake. This matches the
`sslCerFilePath` option in the Rust and Node drivers.

When a bundle is supplied, the driver builds an `X509Chain` with
`CustomRootTrust` and only the configured roots are trusted. System trust
stores are not silently mixed in. The leaf certificate must also carry the
server-authentication EKU (`1.3.6.1.5.5.7.3.1`).

## `RejectUnauthorized`

`RejectUnauthorized` can override validation for the permissive modes:

| Mode | `RejectUnauthorized=false` | `RejectUnauthorized=true` |
|---|---|---|
| `disable` | no TLS | no TLS |
| `prefer` | accept any certificate | validate chain and host |
| `require` | accept any certificate (default) | validate chain and host |
| `verify-ca` | rejected | chain only |
| `verify-full` | rejected | chain and host |

Rejecting the override for `verify-*` is intentional: a connection string must
not silently downgrade an explicitly strict policy.

## Protocol details

- TLS 1.2 and TLS 1.3 are enabled.
- The connection is upgraded in place after the Netezza version negotiation and
  the SSL request packet.
- Host-name validation uses the host from the connection string. For
  `verify-full`, connect with the certificate's DNS name rather than an IP
  alias. When the dialed address is not the name the certificate carries —
  a loopback SSH tunnel, a proxy, a port forward — set `SslTargetHost` to
  the certificate's host name instead: it is the name presented for TLS
  server-name indication and matched against the certificate, while TCP
  still dials `Host`. Without `SslTargetHost` the dialed `Host` is used, as
  before. An IP-literal target sends no SNI (per the TLS specification) but
  is still matched against IP SANs on the certificate. `SslTargetHost` does
  not change the Kerberos service principal, which always uses `Host`.

```csharp
using var tunnelled = new NzConnection(
    "Host=127.0.0.1;Port=5648;Database=ANALYTICS;User=etl;Password=secret;" +
    "SslMode=verify-full;SslCertFilePath=/etc/pki/netezza-ca.pem;" +
    "SslTargetHost=nps.example.com");
```
- Legacy `SecurityLevel` values remain supported; `SecurityLevel` and
  `SslMode` are mutually exclusive in one connection string.
- On Linux the driver offers its own cipher-suite list (TLS 1.3 and
  ECDHE/DHE suites first, then the static RSA suites NPS 7.2 needs,
  including `TLS_RSA_WITH_AES_256_CBC_SHA256`) instead of depending on the
  host OpenSSL configuration, which on some hosts cannot reach NPS 7.2.
  Windows and macOS use the OS defaults. If the platform refuses the
  policy, the OS default list is kept and a warning is logged.
- Certificate failures name the cause in the thrown exception: a host-name
  mismatch lists the DNS names and IP addresses on the certificate, an
  untrusted chain points at `SslCertFilePath`, and expiry is reported only
  when the certificate is actually expired. A negotiation failure with no
  shared protocol/cipher is reported as such, distinct from a rejected
  certificate.

## Forward secrecy (`RequireForwardSecrecy`)

NPS 7.2 negotiates static RSA key exchange: its TLS sessions have **no
forward secrecy**, so anyone who records a session and later obtains the
server RSA key can decrypt it. With `RequireForwardSecrecy=true` the driver
refuses such a session after the handshake and *before* sending any user
name, password or token, and refuses cleartext fallbacks too (with an
unsecured-only security level it fails before connecting). NPS 11.2
(ECDHE) passes. With the default `false`, the driver logs one warning per
such connection. Note that `RequireForwardSecrecy=true` upgrades a
`prefer`/`PreferredUnsecured` request to ask the server for TLS.

## DBOS `CHAR` / `VARCHAR` encoding

DBOS result rows carry text as bytes without an in-band encoding marker. The
driver exposes an explicit per-connection setting:

| `CharVarcharEncoding` | Encoding |
|---|---|
| `latin1` (default) | ISO-8859-1 |
| `latin9` | ISO-8859-15 (Latin-9: euro sign and seven further code points differ from Latin-1) |
| `utf8` | UTF-8 |

Aliases: `latin`, `latin-1`, `iso-8859-1`, `latin-9`, `iso-8859-15`, `utf8`, `utf-8`.

```csharp
using var connection = new NzConnection(
    "Host=...;Database=...;User=...;Password=...;CharVarcharEncoding=utf8");
```

The setting applies only to DBOS `CHAR`, `VARCHAR` and the related
`VARFIXEDCHAR` columns. `NCHAR`/`NVARCHAR` and the text protocol path remain
UTF-8. `JSON`/`JSONB`/`JSONPATH` values are exempt: NPS 11.2 declares no
encoding for them (Latin-9 when every character fits, otherwise UTF-8), so
they are decoded as UTF-8 when the bytes are valid UTF-8 and as Latin-9
otherwise, regardless of this setting. Choose the value that matches the
database encoding; Latin-1 is the historical default for parity with the
other drivers.

## Offline verification

The unit suite contains an in-process TLS server with a generated private CA.
It verifies that `require` accepts a self-signed server, `verify-ca` trusts only
the configured CA and ignores the host name, `verify-full` accepts a matching
host and rejects a mismatch — including the tunnel case, where the dialed
host differs from `SslTargetHost` — and an untrusted certificate is refused.

These tests exercise the real `SslStream` handshake without an appliance. A live
appliance is still required to validate production certificates, intermediate
chains and DBOS fixtures for non-ASCII data.
