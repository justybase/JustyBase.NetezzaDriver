# Runnable examples

Two console projects demonstrate the driver against a live Netezza appliance:

| Project | Purpose |
|---|---|
| `JustyBase.NetezzaDriver.Examples` | Menu-driven tour: queries, parameters, transactions, pooling, metadata, streaming/cancellation, timeouts, diagnostics |
| `JustyBase.NetezzaDriver.Examples.Dapper` | Dapper integration walkthrough (typed queries, dynamic parameters, list expansion, transactions) |

Both projects target `net10.0` and use a `ProjectReference`, so no package
restore of the driver is needed.

## Configuration

Set the same variables as the integration tests:

```powershell
$env:NZ_DEV_HOST = "netezza.example"
$env:NZ_DEV_PORT = "5480"          # optional, defaults to 5480
$env:NZ_DEV_DB = "JUST_DATA"
$env:NZ_DEV_USER = "demo_user"
$env:NZ_DEV_PASSWORD = "..."
```

The examples fail fast when the first connection is opened without a required
variable. Use a disposable lab or a dedicated demo account: the examples create
session-scoped temporary tables and write rows to them.

## Core examples

```powershell
dotnet run --project src\examples\JustyBase.NetezzaDriver.Examples -c Release
```

The menu offers:

1. Basic query (sync + async)
2. Parameterized queries
3. Transactions (commit / rollback)
4. Connection pooling
5. Metadata / catalog introspection
6. Async operations, streaming and cancellation
7. Timeout and query cancel
8. Error handling and server diagnostics

`a` runs all examples; `q` quits.

## Dapper example

```powershell
dotnet run --project src\examples\JustyBase.NetezzaDriver.Examples.Dapper -c Release
```

The walkthrough creates a temporary `DAPPER_DEMO_CUSTOMERS` table, inserts rows
through a Dapper multi-execute call, maps a strongly typed result, exercises anonymous and
`DynamicParameters` filters and `IN` expansion, and commits/rolls back
transactions. See the [Dapper example README](JustyBase.NetezzaDriver.Examples.Dapper/README.md)
for the supported surface and limitations.

## Safety

- Do not point the examples at production data. They write to temporary tables,
  but the account still needs DDL/DML permissions.
- Never commit real credentials; use environment variables or a local secret
  store.
- Command timeouts, cancellation and one-operation-at-a-time behaviour are
  covered in [Timeout and cancel](../docs/timeout_and_cancel.md).
