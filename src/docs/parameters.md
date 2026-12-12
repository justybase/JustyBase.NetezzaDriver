# Parameterized Queries

`JustyBase.NetezzaDriver` supports both **named** (`:name`, `@name`) and
**positional** (`?`) parameter placeholders.

## How it works

Parameters are **rendered inline** into the SQL text before execution. The
driver parses the SQL, replaces placeholders with properly escaped SQL literal
representations, and sends the final SQL to the server. There is no binary Bind
message — this matches the approach used by the Python `nzpy_extended` driver.

Because values become part of the statement text, parameters protect value
quoting but are **not** a substitute for validating dynamic SQL identifiers.
See [Security](../../SECURITY.md) for the SQL-construction rules.

## Named parameters

```csharp
using var cmd = conn.CreateCommand(
    "SELECT id, name FROM users WHERE age > :minAge AND city = :city");
cmd.Parameters.AddWithValue(":minAge", 18);
cmd.Parameters.AddWithValue(":city", "New York");

using var reader = cmd.ExecuteReader();
while (reader.Read())
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
```

Both `:name` and `@name` prefixes are supported:

```csharp
cmd.Parameters.AddWithValue(":id", 42);          // colon prefix
cmd.Parameters.AddWithValue("@name", "Alice");   // @ prefix
```

## Positional parameters

Use `?` placeholders and mark each parameter with `IsPositional = true`:

```csharp
using var cmd = conn.CreateCommand("SELECT * FROM users WHERE status = ? AND age > ?");
cmd.Parameters.Add(new NzParameter { Value = "active", IsPositional = true });
cmd.Parameters.Add(new NzParameter { Value = 18, IsPositional = true });

using var reader = cmd.ExecuteReader();
```

**Important:** all positional parameters must have `IsPositional = true`. Named
parameters must have `IsPositional = false` (the default). Mixing named and
positional parameters in a single command throws
`InvalidOperationException`.

## C# to SQL type mapping

| C# value | SQL literal | Notes |
|---|---|---|
| `null` / `DBNull` | `NULL` | |
| `bool` | `TRUE` / `FALSE` | |
| `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong` | invariant numeric text | |
| `float`, `double` | invariant `G` text | Finite values only: `NaN`, `Infinity` and `-Infinity` are emitted unquoted and are not valid Netezza numeric literals. |
| `decimal` | invariant numeric text | |
| `string` | `'escaped'` | Single quotes are doubled (`'` → `''`); other characters are sent verbatim. |
| `char` | `'c'` | A single quote is doubled. |
| `DateTime` | `'yyyy-MM-dd HH:mm:ss.ffffff'` | Invariant culture, six fractional digits. |
| `DateTimeOffset` | `'yyyy-MM-dd HH:mm:ss.ffffff'` | Only a zero offset binds (as its UTC date-time). A non-zero offset throws `NotSupportedException` because Netezza `TIMESTAMP` has no time zone; bind `dto.UtcDateTime` instead. |
| `DateOnly` | `'yyyy-MM-dd'` | Invariant culture. |
| `TimeOnly` | `'HH:mm:ss[.fffffff]'` | The fractional part is kept, with trailing zeros trimmed; omitted for whole seconds. |
| `TimeSpan` | `'[-][d.]hh:mm:ss[.fffffff]'` | The sign, whole days and fractional seconds are all preserved. |
| `BigInteger` | invariant integer text (unquoted) | Exact at any width. |
| `SqlDecimal` (`System.Data.SqlTypes`) | invariant numeric text (unquoted) | Exact `NUMERIC(38)` values; `SqlDecimal.Null` binds as `NULL`. |
| enum | its underlying numeric value | Invariant culture; the member name is never sent. |
| `byte[]` | `x'hex'` | Lower-case hexadecimal. |
| `Guid` | `'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx'` | `D` format. |
| any other object | — | Throws `NotSupportedException`. Convert the value explicitly first. |

String values are enclosed in single quotes and embedded single quotes are
doubled. Other characters, including backslashes, are not rewritten.
Rendering is always invariant-culture and uses one code path for command
parameters, `NzBulkCopy`'s row-by-row fallback inserts and catalog literals,
so the same value renders identically everywhere and under any thread culture.

## Using the ADO.NET standard API

```csharp
using var cmd = conn.CreateCommand("SELECT :val::INTEGER");
var p = cmd.CreateParameter();
p.ParameterName = ":val";
p.Value = 7;
cmd.Parameters.Add(p);
using var reader = cmd.ExecuteReader();
```

The `::INTEGER` cast is not treated as a parameter placeholder.

## Parameter lifetime

Each execution rebuilds the SQL with the current parameter values. Executing a
command does **not** clear its `Parameters` collection: running the same command
again reuses the same values. Call `cmd.Parameters.Clear()` (or replace the
values) before reusing a command for a different statement or a different set of
bindings.

`cmd.Prepare()` performs the client-side work up front (there is no
server-side prepare on this protocol): it parses and caches the parameter
template, and refuses an empty `CommandText`, an unterminated string literal,
quoted identifier, dollar-quoted string or block comment, a parameter value
with no SQL literal, and a missing or closed connection. Parameter values may
still be changed after `Prepare()`; they are re-rendered at execution.

## SQL parsing details

The `NzParameterHelper` parser is a state machine that skips these regions before
looking for placeholders:

- string literals (`'single quoted'`)
- dollar-quoted strings (`$$...$$` and `$tag$...$tag$`)
- quoted identifiers (`"quoted"`, `"escaped""quote"`)
- line comments (`--`)
- block comments (`/* */`)
- PostgreSQL-style `::` casts

Only `:name`, `@name` and `?` outside those regions are replaced. In
particular, a colon inside a string literal, a comment, a dollar-quoted body or
a `::` cast is left untouched.
