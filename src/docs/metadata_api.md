# Catalog Introspection (Metadata API)

The `NzConnection.Meta` property provides async access to Netezza system catalog
views — databases, schemas, tables, columns, views, procedures, functions,
sequences, keys, distribution/organize keys, storage stats, sessions, query
history and reconstructed DDL.

All queries run against the **current connection's database**. Connect to the
`SYSTEM` database for system-wide objects.

The metadata API is **async-only**. Every method also has an overload taking
a trailing `CancellationToken`; the original signatures are unchanged. Every
call executes on the connection, so it also follows the one-operation rule:
do not run metadata queries concurrently with another command or an open
reader on the same connection.

## Quick start

```csharp
var meta = conn.Meta;

// Schemas & databases
var schemas = await meta.GetSchemasAsync();
var databases = await meta.GetDatabasesAsync(); // NzDatabaseInfo records

// Tables
var tables = await meta.GetTablesAsync("ADMIN");

// Columns of a specific table
var columns = await meta.GetColumnsAsync("DIMDATE", "ADMIN");

// Views
var views = await meta.GetViewsAsync();

// Stored procedures
var procedures = await meta.GetProceduresAsync();

// Distribution key
var distKey = await meta.GetDistributionKeyAsync("DIMDATE", "ADMIN");

// Table sizes
var sizes = await meta.GetTableSizesAsync();

// Active sessions
var sessions = await meta.GetSessionsAsync();

// Search across tables, views, procedures
var results = await meta.SearchObjectsAsync("DIM%");

// Reconstructed DDL
var tableDdl = await meta.GetTableDdlAsync("DIMDATE", "ADMIN");
```

## Method reference

### Databases, schemas, sessions and history

| Method | Returns | Notes |
|---|---|---|
| `GetSchemasAsync()` | `IReadOnlyList<string>` | All schemas in the current database. |
| `GetDatabasesAsync()` | `IReadOnlyList<NzDatabaseInfo>` | Database name, owner and default schema. |
| `GetCurrentDatabaseAsync()` | `string?` | `current_catalog` for this session. |
| `GetCurrentSchemaAsync()` | `string?` | `current_schema` for this session. |
| `GetSessionsAsync()` | `IReadOnlyList<NzSessionInfo>` | Active sessions, newest connection first. `ClientOsUser` is empty when `SendClientOsUser=false`. |
| `GetQueryHistoryAsync(limit = 100, username = null)` | `IReadOnlyList<NzQueryHistoryInfo>` | Reads `_v_qryhist`; negative `limit` throws. Returns an empty list when the view is unavailable (`42P01`). |
| `GetUsersAsync()` | `IReadOnlyList<NzUserInfo>` | Catalog users. |
| `GetGroupsAsync()` | `IReadOnlyList<NzGroupInfo>` | Catalog groups. |

### Tables, columns, keys and storage

| Method | Returns | Notes |
|---|---|---|
| `GetTablesAsync(schema = null, pattern = null)` | `IReadOnlyList<NzTableInfo>` | Excludes `SYSTEM_TABLE` and the `DEFINITION_SCHEMA`, `INZA`, `NZ_QUERY_HISTORY` schemas. `pattern` is a SQL `LIKE` pattern. |
| `GetColumnsAsync(table, schema = null)` | `IReadOnlyList<NzColumnInfo>` | Name, ordinal, declared type, nullability, object id and description. `DefaultValue` is `null` on this path; use `GetDetailedColumnsAsync` for defaults. |
| `GetDetailedColumnsAsync(table, schema = null)` | `IReadOnlyList<NzDetailedColumnInfo>` | Adds `DefaultValue` and `Description`. Throws when an unqualified table name resolves to several schemas. |
| `GetDistributionKeyAsync(table, schema = null)` | `IReadOnlyList<string>` | Ordered distribution columns; an empty list means `DISTRIBUTE ON RANDOM`. |
| `GetAllDistributionKeysAsync(schema = null)` | `IReadOnlyList<NzDistKeyInfo>` | One row per distribution column across all tables. |
| `GetOrganizeColumnsAsync(table, schema = null)` | `IReadOnlyList<string>` | Ordered organize columns; empty when the table has no organize key or the catalog view is unavailable. |
| `GetOrganizeKeysAsync(schema = null)` | `IReadOnlyList<NzOrganizeKeyInfo>` | One row per organize column across all tables. |
| `GetTableKeysAsync(table, schema = null)` | `IReadOnlyList<NzTableKeyInfo>` | Groups catalog rows into primary-key, foreign-key and unique constraints. Empty when the catalog view is unavailable. |
| `GetTableCommentAsync(table, schema = null)` | `string?` | Table comment, or `null` when absent/unavailable. |
| `GetTableOwnerAsync(table, schema = null)` | `string?` | Table owner, or `null` when absent/unavailable. |
| `GetTableSizesAsync(schema = null)` | `IReadOnlyList<NzTableSizeInfo>` | Used/allocated bytes, size in MB and skew, largest first. |

### Views, procedures, functions, synonyms and objects

| Method | Returns | Notes |
|---|---|---|
| `GetViewsAsync(schema = null)` | `IReadOnlyList<NzViewInfo>` | Schema, name, owner, object id and stored definition. |
| `GetProceduresAsync(schema = null)` | `IReadOnlyList<NzProcedureInfo>` | Signature, return type, built-in flag, source, execute-as-owner, arguments and description. |
| `GetFunctionsAsync(schema = null)` | `IReadOnlyList<NzFunctionInfo>` | Signature, return type, implementation environment and whether it is a fluid function. |
| `GetSynonymsAsync(schema = null)` | `IReadOnlyList<NzSynonymInfo>` | Synonym target name/database/schema and description. |
| `GetConstraintsAsync(schema = null)` | `IReadOnlyList<NzConstraintInfo>` | Raw constraint rows (`p` primary key, `f` foreign key, `u` unique). |
| `GetSequencesAsync(schema = null)` | `IReadOnlyList<NzSequenceInfo>` | Sequences with owner and object id. |
| `GetObjectDetailsAsync(schema = null)` | `IReadOnlyList<NzObjectDetailInfo>` | All non-system object types with description and creation date. |
| `SearchObjectsAsync(pattern, schema = null)` | `IReadOnlyList<NzObjectInfo>` | Searches tables (`%pattern%` via `LIKE`), views and procedures (case-insensitive contains). Returns `TABLE`, `VIEW` or `PROCEDURE`. |
| `SearchObjectsDetailedAsync(pattern, schema = null)` | `IReadOnlyList<NzObjectDetailInfo>` | Case-insensitive search across all object types, with descriptions and creation dates. |

### DDL reconstruction

| Method | Returns | Notes |
|---|---|---|
| `GetTableDdlAsync(table, schema = null, database = null)` | `string` | Rebuilds `CREATE TABLE`, distribution/organize clauses, keys and comments. Throws when the object is missing or ambiguous. |
| `GetViewDdlAsync(view, schema = null, database = null)` | `string` | Rebuilds `CREATE OR REPLACE VIEW` plus column/table comments. Throws when the definition is missing. |
| `GetProcedureDdlAsync(procedure, schema = null, database = null)` | `string` | Rebuilds the procedure body, return type, execute-as mode and comment. Pass a signature when the name has overloads. |
| `GetExternalTableDdlAsync(table, schema = null, database = null)` | `string` | Rebuilds the external-table `USING` options and `LAYOUT` zones. Throws for unsupported zone metadata. |
| `GetSynonymDdlAsync(synonym, schema = null, database = null)` | `string` | Rebuilds `CREATE SYNONYM` and its comment. |
| `GetTablesDdlAsync(schema = null, pattern = null, tables = null)` | `IReadOnlyList<NzDdlBatchResult>` | Batch table DDL. Per-object failures are returned in `Error` instead of aborting the batch. |
| `GetViewsDdlAsync(schema = null, pattern = null, views = null)` | `IReadOnlyList<NzDdlBatchResult>` | Batch view DDL with per-object errors. |
| `GetProceduresDdlAsync(schema = null, pattern = null, procedures = null)` | `IReadOnlyList<NzDdlBatchResult>` | Batch procedure DDL with per-object errors. |

`schema`, `table` and similar arguments accept unquoted or quoted identifiers.
A qualified `schema.table` or `database.schema.table` name is split before
catalog lookup; already-quoted identifiers are preserved. When the schema is
omitted and the object exists in several schemas, the method throws
`ArgumentException` rather than guessing.

## Record types

Core records (`NzMetadataRecords.cs`):

```csharp
public sealed record NzTableInfo(string Schema, string TableName, string? Owner,
    string? ObjType, long? ObjId, long? RowCount);

public sealed record NzColumnInfo(string ColumnName, int Ordinal, string DataType,
    bool IsNullable, long? ObjId, string? Description = null,
    string? DefaultValue = null);

public sealed record NzViewInfo(string Schema, string ViewName, string? Owner,
    long? ObjId, string? Definition);

public sealed record NzProcedureInfo(string Schema, string ProcName, string? Owner,
    long? ObjId, string? Signature, string? Returns, bool? IsBuiltin,
    string? Source, bool? ExecutedAsOwner = null, string? Arguments = null,
    string? Description = null);

public sealed record NzTableSizeInfo(string Schema, string TableName,
    long? UsedBytes, long? AllocatedBytes, long? SizeMb, double? Skew);

public sealed record NzSessionInfo(long SessionId, string? Username,
    string? Database, DateTime? ConnectTime, string? Priority, string? Status,
    string? ClientType, string? ClientOsUser);

public sealed record NzObjectInfo(string Schema, string Name, string Type,
    string? Owner, long? ObjId);

public sealed record NzDatabaseInfo(string DatabaseName, string? Owner,
    string? DefaultSchema);

public sealed record NzFunctionInfo(string Schema, string FunctionName,
    string? Owner, long? ObjId, string? Signature, string? Returns,
    string? Language, bool? IsFluid);

public sealed record NzSynonymInfo(string Schema, string SynonymName,
    string? RefObjectName, string? RefDatabase, string? RefSchema,
    string? Description);

public sealed record NzConstraintInfo(string Schema, string TableName,
    string ConstraintName, char ConstraintType, string ColumnName,
    string? PkDatabase, string? PkSchema, string? PkTable, string? PkColumn,
    string? UpdateType, string? DeleteType);

public sealed record NzDistKeyInfo(string Schema, string TableName,
    string ColumnName, int DistAttNum);

public sealed record NzOrganizeKeyInfo(string Schema, string TableName,
    string ColumnName, int AttNum);

public sealed record NzObjectDetailInfo(string Schema, string ObjectName,
    string ObjectType, string? Owner, long? ObjId, string? Description,
    DateTime? CreatedDate);
```

Extended and DDL records (`NzMetadata.Extended.cs`):

```csharp
public sealed record NzSequenceInfo(string Schema, string Name, string? Owner,
    long? ObjId);

public sealed record NzUserInfo(string Name, long? ObjId);

public sealed record NzGroupInfo(string Name, long? ObjId);

public sealed record NzQueryHistoryInfo(long? SessionId, string? Username,
    string? Database, string? QueryText, string? SubmitTime, string? StartTime,
    long? ResultRows);

public sealed record NzDetailedColumnInfo(string Schema, string Name, int Ordinal,
    string TypeName, bool NotNull, string? DefaultValue, string? Description);

public sealed record NzTableKeyInfo(string Name, string KeyType, char TypeChar,
    IReadOnlyList<string> Columns, string? PkDatabase, string? PkSchema,
    string? PkRelation, IReadOnlyList<string> PkColumns, string UpdateType,
    string DeleteType);

public sealed record NzDdlBatchResult(string Schema, string Name, string Ddl,
    string? Error);
```

## Examples

### List tables with row counts

```csharp
var tables = await meta.GetTablesAsync("ADMIN");
foreach (var t in tables.Take(10))
    Console.WriteLine($"{t.Schema}.{t.TableName}  ({t.RowCount} rows)");
```

### Get column details for a table

```csharp
var columns = await meta.GetDetailedColumnsAsync("DIMDATE", "ADMIN");
foreach (var c in columns)
    Console.WriteLine($"  {c.Name,-30} {c.TypeName,-20} nullable={!c.NotNull} default={c.DefaultValue}");
```

### Search for objects matching a pattern

```csharp
var results = await meta.SearchObjectsDetailedAsync("SALES");
foreach (var r in results)
    Console.WriteLine($"{r.ObjectType}: {r.Schema}.{r.ObjectName}");
```

### Get distribution key

```csharp
var distKey = await meta.GetDistributionKeyAsync("FACT_SALES", "ADMIN");
Console.WriteLine(distKey.Count == 0 ? "RANDOM" : string.Join(", ", distKey));
```

### Reconstruct table DDL

```csharp
var ddl = await meta.GetTableDdlAsync("DIMDATE", "ADMIN");
Console.WriteLine(ddl);
```

## Standard `GetSchema()` collections

For tools that speak the plain ADO.NET contract, `NzConnection` also
implements `DbConnection.GetSchema()` over the same catalog:
`MetaDataCollections`, `Restrictions`, `DataSourceInformation`,
`Databases`, `Schemas`, `Tables`, `Views`, `Columns`, `Procedures`,
`Synonyms`, `Sequences`, `PrimaryKeys`, `UniqueKeys`, `ForeignKeys` and
`ReferencingKeys`. Restrictions follow each collection's row in the
`Restrictions` collection (for example `Tables` takes
`[database, schema, table_name, table_type]`; `Columns` and the key
collections take `[database, schema, relation]` with exact schema/relation
names). A `database` restriction naming another database yields an empty
table — catalog views cover the current database only. The three standard
collections work on a closed connection; catalog collections require an
open one. A failed catalog read throws; it never returns a partial table.

```csharp
DataTable tables = connection.GetSchema("Tables", [null, "ADMIN", "SALES%"]);
DataTable columns = connection.GetSchema("Columns", [null, "ADMIN", "SALES_2026"]);
```

## Notes

- The typed `Meta` methods are async-only. Prefer calling them from async code; there is no
  synchronous wrapper. Each method has a trailing-`CancellationToken` overload
  with the same arguments in the same order. (The synchronous `GetSchema()`
  collections above are the exception.)
- Each call uses `NzConnection.CreateCommand` internally and therefore follows
  the connection's command timeout, transaction state and one-operation rule.
- The underlying queries target Netezza system views (`_v_database`,
  `_v_schema`, `_v_table`, `_v_relation_column`, `_v_view`, `_v_procedure`,
  `_v_function`, `_v_session`, `_v_qryhist`, `_v_table_storage_stat`,
  `_v_table_dist_map`, `_v_table_organize_column`, `_v_object_data`,
  `_v_relation_keydata`, `_v_sequence`, `_v_user`, `_v_group`, `_v_synonym`,
  `_v_external`, `_v_extobject` and `_v_extzones`).
- System schemas (`DEFINITION_SCHEMA`, `INZA`, `NZ_QUERY_HISTORY`) and system
  tables are excluded from table listings.
- Some catalog views do not exist on every Netezza version. The methods that
  depend on optional views (`GetQueryHistoryAsync`, `GetOrganizeColumnsAsync`,
  `GetTableKeysAsync`, `GetTableCommentAsync`, `GetTableOwnerAsync`) return an
  empty result or `null` instead of throwing for `42P01`.
