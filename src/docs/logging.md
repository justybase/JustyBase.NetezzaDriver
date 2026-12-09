# Logging

The driver uses `Microsoft.Extensions.Logging.Abstractions`. Logging is opt-in:
when no `ILoggerFactory` is supplied, the driver does not log. Add a provider
package such as `Microsoft.Extensions.Logging.Console` to your application if
you want the example below to write output.

## Enabling logging

Pass a factory to an `NzConnection` constructor:

```csharp
using Microsoft.Extensions.Logging;

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddConsole();
    builder.SetMinimumLevel(LogLevel.Information);
});

await using var connection = new NzConnection(
    "Host=host;Database=db;User=user;Password=pass",
    loggerFactory: loggerFactory);
```

`NzConnectionStringBuilder.LoggerFactory` is a convenience property for code
that configures a builder. It is **not** serialized into `ConnectionString`;
pass it to the constructor separately:

```csharp
var builder = new NzConnectionStringBuilder
{
    Host = "host",
    Database = "db",
    UserName = "user",
    Password = "pass",
    LoggerFactory = loggerFactory,
};

await using var connection = new NzConnection(
    builder.ConnectionString,
    loggerFactory: builder.LoggerFactory);
```

`NzConnectionPool` does not currently propagate `LoggerFactory` to its physical
connections. Use direct `NzConnection` instances when you need driver logs.

## Categories and levels

The driver creates loggers for these categories:

| Category | Typical content |
|---|---|
| `JustyBase.NetezzaDriver.NzConnection` | Protocol traffic, command/reader diagnostics, cancel/drain warnings, external-table and bulk-copy progress |
| `JustyBase.NetezzaDriver.Handshake` | Startup/TLS handshake diagnostics |

The driver does not define `EventId` values, `ActivitySource` activities,
`Meter` instruments or log scopes. Filter by category and level through the
standard `Microsoft.Extensions.Logging` configuration.

| Level | What it may contain |
|---|---|
| `Debug` | Raw protocol buffers, SQL text, row values, field values, orphaned-data drains, bulk-copy transfer details |
| `Information` | Connection/handshake progress, database name, external-table format/block size, bulk-copy row counts, file-transfer progress |
| `Warning` | Cancel-request failures, drain failures that require reconnect, handshake/authentication warnings, external-table/unload errors |
| `Error` | TLS certificate validation failures; other errors surface through the normal exception path, and the driver does not add a separate error log for every failure |

Example `appsettings.json` filter:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "JustyBase.NetezzaDriver": "Information"
    }
  }
}
```

## Security warning

`Debug` logging is diagnostic, not production-safe. It can include:

- SQL text, including values rendered from `NzParameter`;
- result values and column data;
- raw protocol payloads;
- external-table and bulk-copy transfer details.

`NzConnectionStringBuilder.SafeConnectionString` / `ToSafeString()` only redacts
the password inside a connection string. It does **not** redact SQL text or
result payloads. Do not enable `Debug` in production or route it to shared logs
without a redaction policy. See [Security](../../SECURITY.md) for the full model.
