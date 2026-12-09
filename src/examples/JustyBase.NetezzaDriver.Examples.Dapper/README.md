# Dapper integration example

This console project shows [Dapper](https://github.com/DapperLib/Dapper) 2.1.100
working through `JustyBase.NetezzaDriver` without a custom Dapper extension or
type handler. Dapper sees an ordinary ADO.NET provider; the driver renders
Dapper's `@name`/`:name` placeholders as escaped SQL literals before sending
the statement.

## Run

Set the same connection variables as the main examples project, then run:

```powershell
$env:NZ_DEV_HOST = "netezza.example"
$env:NZ_DEV_PORT = "5480"          # optional, defaults to 5480
$env:NZ_DEV_DB = "JUST_DATA"
$env:NZ_DEV_USER = "dapper_demo"
$env:NZ_DEV_PASSWORD = "..."

dotnet run --project src\examples\JustyBase.NetezzaDriver.Examples.Dapper -c Release
```

The walkthrough creates a session-scoped temporary table, inserts rows with a
Dapper multi-execute call (one command per row, not a server-side batch), maps a strongly typed result, exercises anonymous and
`DynamicParameters` filters, `IN` list expansion, aggregates, updates and
commit/rollback transactions. The temp table disappears when the connection
closes.

## What works

- `Query<T>`, `QueryAsync<T>`, `QueryFirstOrDefault(Async)` and POCO mapping.
- Anonymous parameter objects, `DynamicParameters` and Dapper's list expansion
  (`WHERE ID IN @Ids`).
- `Execute`, `ExecuteAsync`, `ExecuteScalar`/`ExecuteScalarAsync`.
- Transactions created via `NzConnection.BeginTransaction(Async)` and passed to
  Dapper's `transaction:` argument.

## Limitations

- Parameters are rendered into the SQL text as escaped literals, not sent as
  server-side bind variables. This is the driver's normal parameter model; do
  not build SQL by concatenating user input yourself.
- Only input parameters are supported. `ParameterDirection.Output`,
  `ReturnValue` and stored-procedure parameter conventions are not available.
- Dapper's `QueryMultiple` works through `NzDataReader.NextResult()`, including
  multiple statements in one command. The walkthrough focuses on single-result
  queries; multi-mapping within one result set is also fine.
- `CommandType.StoredProcedure` is not a Netezza concept; use text commands.
- Dapper.Contrib's identity/insert conventions are not demonstrated here;
  prefer explicit SQL for predictable behavior.
