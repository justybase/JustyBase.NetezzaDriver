namespace JustyBase.NetezzaDriver;

/// <summary>Catalog information about a table.</summary>
/// <param name="Schema">Schema (database namespace) containing the table.</param>
/// <param name="TableName">Table name.</param>
/// <param name="Owner">Object owner, when known.</param>
/// <param name="ObjType">Catalog object type, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="RowCount">Estimated row count, when known.</param>
public sealed record NzTableInfo(
    string Schema,
    string TableName,
    string? Owner,
    string? ObjType,
    long? ObjId,
    long? RowCount);

/// <summary>Catalog information about a table column.</summary>
/// <param name="ColumnName">Column name.</param>
/// <param name="Ordinal">Zero-based column ordinal within its table.</param>
/// <param name="DataType">Declared data type name.</param>
/// <param name="IsNullable">Whether the column allows NULL values.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="Description">Catalog comment/description, when present.</param>
/// <param name="DefaultValue">Default expression text, when present.</param>
public sealed record NzColumnInfo(
    string ColumnName,
    int Ordinal,
    string DataType,
    bool IsNullable,
    long? ObjId,
    string? Description = null,
    string? DefaultValue = null);

/// <summary>Catalog information about a view.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="ViewName">View name.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="Definition">Object definition (DDL/view body) text, when available.</param>
public sealed record NzViewInfo(
    string Schema,
    string ViewName,
    string? Owner,
    long? ObjId,
    string? Definition);

/// <summary>Catalog information about a stored procedure.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="ProcName">Procedure name.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="Signature">Procedure/function signature text, when known.</param>
/// <param name="Returns">Return type text, when known.</param>
/// <param name="IsBuiltin">Whether the object is a built-in, when known.</param>
/// <param name="Source">Procedure source text, when available.</param>
/// <param name="ExecutedAsOwner">Whether the procedure executes with owner rights, when known.</param>
/// <param name="Arguments">Argument list text, when known.</param>
/// <param name="Description">Catalog comment/description, when present.</param>
public sealed record NzProcedureInfo(
    string Schema,
    string ProcName,
    string? Owner,
    long? ObjId,
    string? Signature,
    string? Returns,
    bool? IsBuiltin,
    string? Source,
    bool? ExecutedAsOwner = null,
    string? Arguments = null,
    string? Description = null);

/// <summary>Storage statistics for a table.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="TableName">Table name.</param>
/// <param name="UsedBytes">Bytes used on disk, when known.</param>
/// <param name="AllocatedBytes">Bytes allocated, when known.</param>
/// <param name="SizeMb">Size in megabytes, when known.</param>
/// <param name="Skew">Distribution skew value, when known.</param>
public sealed record NzTableSizeInfo(
    string Schema,
    string TableName,
    long? UsedBytes,
    long? AllocatedBytes,
    long? SizeMb,
    double? Skew);

/// <summary>Information about one server session.</summary>
/// <param name="SessionId">Server session id.</param>
/// <param name="Username">Login user name, when known.</param>
/// <param name="Database">Database name, when known.</param>
/// <param name="ConnectTime">Session connect time, when known.</param>
/// <param name="Priority">Session priority, when known.</param>
/// <param name="Status">Session status, when known.</param>
/// <param name="ClientType">Client type reported by the connecting driver, when known.</param>
/// <param name="ClientOsUser">Client OS user reported at login, when known.</param>
public sealed record NzSessionInfo(
    long SessionId,
    string? Username,
    string? Database,
    DateTime? ConnectTime,
    string? Priority,
    string? Status,
    string? ClientType,
    string? ClientOsUser);

/// <summary>Search result identifying one catalog object.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="Name">Object name.</param>
/// <param name="Type">Catalog object type.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
public sealed record NzObjectInfo(
    string Schema,
    string Name,
    string Type,
    string? Owner,
    long? ObjId);

// ── New record types for enhanced schema search ──

/// <summary>Catalog information about a database.</summary>
/// <param name="DatabaseName">Database name.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="DefaultSchema">Default schema of the database, when known.</param>
public sealed record NzDatabaseInfo(
    string DatabaseName,
    string? Owner,
    string? DefaultSchema);

/// <summary>Catalog information about a user-defined function.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="FunctionName">Function name.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="Signature">Procedure/function signature text, when known.</param>
/// <param name="Returns">Return type text, when known.</param>
/// <param name="Language">Implementation language, when known.</param>
/// <param name="IsFluid">Whether the function is fluid, when known.</param>
public sealed record NzFunctionInfo(
    string Schema,
    string FunctionName,
    string? Owner,
    long? ObjId,
    string? Signature,
    string? Returns,
    string? Language,
    bool? IsFluid);

/// <summary>Catalog information about a synonym.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="SynonymName">Synonym name.</param>
/// <param name="RefObjectName">Name of the referenced object, when known.</param>
/// <param name="RefDatabase">Database of the referenced object, when known.</param>
/// <param name="RefSchema">Schema of the referenced object, when known.</param>
/// <param name="Description">Catalog comment/description, when present.</param>
public sealed record NzSynonymInfo(
    string Schema,
    string SynonymName,
    string? RefObjectName,
    string? RefDatabase,
    string? RefSchema,
    string? Description);

/// <summary>Catalog information about a table constraint.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="TableName">Table name.</param>
/// <param name="ConstraintName">Constraint name.</param>
/// <param name="ConstraintType">Constraint kind code ('p' primary key, 'f' foreign key, 'u' unique).</param>
/// <param name="ColumnName">Column the constraint is defined on.</param>
/// <param name="PkDatabase">Database containing the referenced primary key, when known.</param>
/// <param name="PkSchema">Schema containing the referenced primary key, when known.</param>
/// <param name="PkTable">Table containing the referenced primary key, when known.</param>
/// <param name="PkColumn">Referenced primary-key column, when known.</param>
/// <param name="UpdateType">Referential action on UPDATE.</param>
/// <param name="DeleteType">Referential action on DELETE.</param>
public sealed record NzConstraintInfo(
    string Schema,
    string TableName,
    string ConstraintName,
    char ConstraintType,        // 'p' = PK, 'f' = FK, 'u' = UQ
    string ColumnName,
    string? PkDatabase,
    string? PkSchema,
    string? PkTable,
    string? PkColumn,
    string? UpdateType,
    string? DeleteType);

/// <summary>One column of a table distribution key.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="TableName">Table name.</param>
/// <param name="ColumnName">Column name.</param>
/// <param name="DistAttNum">The dist att num value, when known.</param>
public sealed record NzDistKeyInfo(
    string Schema,
    string TableName,
    string ColumnName,
    int DistAttNum);

/// <summary>One column of a table organize key.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="TableName">Table name.</param>
/// <param name="ColumnName">Column name.</param>
/// <param name="AttNum">Catalog attribute number (physical column ordinal).</param>
public sealed record NzOrganizeKeyInfo(
    string Schema,
    string TableName,
    string ColumnName,
    int AttNum);

/// <summary>Detailed catalog information about one object.</summary>
/// <param name="Schema">Schema (database namespace) name, when known.</param>
/// <param name="ObjectName">The object name value, when known.</param>
/// <param name="ObjectType">The object type value, when known.</param>
/// <param name="Owner">Owner user name, when known.</param>
/// <param name="ObjId">Catalog object id, when known.</param>
/// <param name="Description">Catalog comment/description, when present.</param>
/// <param name="CreatedDate">The created date value, when known.</param>
public sealed record NzObjectDetailInfo(
    string Schema,
    string ObjectName,
    string ObjectType,
    string? Owner,
    long? ObjId,
    string? Description,
    DateTime? CreatedDate);
