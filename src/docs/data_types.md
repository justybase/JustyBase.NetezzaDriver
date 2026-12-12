# Data types and CLR mapping

The reader maps Netezza values to stable CLR types. `GetFieldType(ordinal)` is
determined by the column metadata, not by the value in the current row, so a
column never changes type between rows.

## NUMERIC

`NUMERIC`/`DECIMAL` mapping uses the declared precision:

| Declared precision | CLR type | Notes |
|---:|---|---|
| `<= 28` | `decimal` | Exact `System.Decimal` value. |
| `29..38` | `string` | Exact server text, no silent rounding. |

A value outside `System.Decimal` range on a column whose precision was not
known at metadata time throws `InvalidCastException` with a hint to cast the
column to `NUMERIC(38,s)`. Use `GetString` for exact wide values, or
`GetFieldValue<string>` when the metadata advertises a string.

Wide values can also be read exactly as richer numeric types:

- `reader.GetSqlDecimal(ordinal)` / `GetFieldValue<SqlDecimal>(ordinal)` —
  exact at up to 38 significant digits (a SQL `NULL` yields
  `SqlDecimal.Null` from `GetSqlDecimal`).
- `reader.GetBigInteger(ordinal)` / `GetFieldValue<BigInteger>(ordinal)` —
  for integral values with no fraction.

`GetDecimal` on a precision 29–38 value throws `NetezzaException` with
SQLSTATE `22003` instead of returning a silently rounded `decimal`. Text that
is not a number read through these accessors fails with SQLSTATE `22P02`;
more than 38 significant digits fails with `22003`. `SqlDecimal` and
`BigInteger` parameter values bind exactly (see [parameters.md](parameters.md)).

## Text

| Netezza type | CLR type | Notes |
|---|---|---|
| `CHAR`, `VARCHAR` | `string` | DBOS decoding uses `CharVarcharEncoding`; DBOS `CHAR` blank padding is part of the value and is preserved verbatim. With `CharVarcharEncoding=utf8`, invalid UTF‑8 bytes fail the statement with SQLSTATE `22021` naming the column (the rest of the answer is drained, so the connection and any open transaction stay usable) — a wrong value is never returned as U+FFFD, `NULL` or empty. |
| `NCHAR`, `NVARCHAR` | `string` | Always UTF-8. |
| `TEXT`, `NAME`, `CSTRING`, JSON/geometry | `string` | UTF-8 on the text protocol path. |
| `VARBINARY`, `BYTEA` | `byte[]` | Binary copy of the value. |
| `INTERVAL` | `string` | Not a `TimeSpan`: months cannot be represented exactly. |

## Numeric and temporal scalars

| Netezza type | CLR type | Notes |
|---|---|---|
| `BOOLEAN` | `bool` | |
| `BYTEINT` | `short` | |
| `SMALLINT` | `short` | |
| `INTEGER` | `int` | |
| `BIGINT` | `long` | |
| `REAL` | `float` | |
| `DOUBLE PRECISION` | `double` | |
| `DATE` | `DateTime` (midnight) | |
| `TIME` | `TimeSpan` | |
| `TIMETZ` | `string` | Rendered with its zone offset (for example `12:34:56+00`); the offset is part of the value, so it is not returned as a `TimeSpan`. |
| `TIMESTAMP` | `DateTime` | |
| `TIMESTAMPTZ` | `DateTime` | |
| `UUID` | `string` | `GetGuid` throws `InvalidCastException` because the value is a string. Use `GetString` and parse it. |

Array-typed columns (`BOOL[]`, `INT2[]`/`INT4[]`/`INT8[]`, `TEXT[]`/`CHAR[]`/`VARCHAR[]`, `NUMERIC[]`, `NAME[]`, `cstring[]`), `int2vector` and `JSON`/`JSONB` are **not decoded element-wise**: they surface as the raw payload text. Cast them server-side (or extract elements in SQL) when you need typed values.

## NULL handling

A database `NULL` is returned by `GetValue` as `DBNull.Value`. Reading it
through a non-nullable typed getter such as `GetInt32` throws
`InvalidCastException`; check `IsDBNull(ordinal)` first.

## Choosing accessors

- `GetValue` boxes value types.
- `GetFieldValue<T>` and the typed getters (`GetInt64`, `GetString`, ...) avoid
  boxing on the matching type.
- `GetFieldType` and `GetDataTypeName` read metadata and can be called before
  the first `Read()`.
- `GetDataTypeName(ordinal)` returns the **CLR type name**
  (`GetFieldType(ordinal).Name`), not the SQL type declared by the server. For
  the declared SQL type use `GetDeclaredTypeName(ordinal)` or
  `((NzDbColumn)reader.GetColumnSchema()[ordinal]).DeclaredTypeName`.
- Named lookup uses `GetOrdinal(name)` once, then index access in the row loop.
