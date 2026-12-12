using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Standard ADO.NET schema collections (<see cref="DbConnection.GetSchema(string, string[])"/>)
/// on top of the Netezza system catalog. The typed <see cref="Meta"/> API
/// remains the richer surface; GetSchema exists for tools and frameworks
/// that discover metadata through the standard DbConnection contract.
/// Restriction semantics per collection are exposed through the
/// <c>Restrictions</c> collection itself. Pattern restrictions
/// (schema/table names) are LIKE patterns; the <c>database</c> restriction
/// names the current database (a different database yields an empty table,
/// since catalog views cover one database).
/// </summary>
public sealed partial class NzConnection
{
    private sealed record SchemaCollectionSpec(
        string Name,
        string[] Restrictions,
        (string Column, Type Type)[] Columns);

    private static readonly SchemaCollectionSpec[] SchemaCollections =
    [
        new("Databases", ["database"],
            [("database", typeof(string)), ("owner", typeof(string)), ("defschema", typeof(string))]),
        new("Schemas", ["database", "schema"],
            [("schema", typeof(string))]),
        new("Tables", ["database", "schema", "table_name", "table_type"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("objtype", typeof(string)), ("owner", typeof(string)), ("objid", typeof(long))]),
        new("Views", ["database", "schema", "view_name"],
            [("database", typeof(string)), ("schema", typeof(string)), ("viewname", typeof(string)), ("owner", typeof(string)), ("objid", typeof(long))]),
        new("Columns", ["database", "schema", "relation"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("attname", typeof(string)), ("attnum", typeof(int)), ("format_type", typeof(string)), ("attnotnull", typeof(string)), ("description", typeof(string))]),
        new("Procedures", ["database", "schema", "procedure_name"],
            [("database", typeof(string)), ("schema", typeof(string)), ("procedure", typeof(string)), ("owner", typeof(string)), ("objid", typeof(long)), ("proceduresignature", typeof(string)), ("returns", typeof(string))]),
        new("Synonyms", ["database", "schema", "synonym_name"],
            [("database", typeof(string)), ("schema", typeof(string)), ("synonym_name", typeof(string)), ("refobjname", typeof(string)), ("refdatabase", typeof(string)), ("refschema", typeof(string)), ("description", typeof(string))]),
        new("Sequences", ["database", "schema", "sequence_name"],
            [("database", typeof(string)), ("schema", typeof(string)), ("seqname", typeof(string)), ("owner", typeof(string)), ("objid", typeof(long))]),
        new("PrimaryKeys", ["database", "schema", "relation"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("constraintname", typeof(string)), ("attname", typeof(string))]),
        new("UniqueKeys", ["database", "schema", "relation"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("constraintname", typeof(string)), ("attname", typeof(string))]),
        new("ForeignKeys", ["database", "schema", "relation"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("constraintname", typeof(string)), ("attname", typeof(string)), ("pkdatabase", typeof(string)), ("pkschema", typeof(string)), ("pkrelation", typeof(string)), ("pkattname", typeof(string)), ("updt_type", typeof(string)), ("del_type", typeof(string))]),
        new("ReferencingKeys", ["database", "schema", "relation"],
            [("database", typeof(string)), ("schema", typeof(string)), ("tablename", typeof(string)), ("constraintname", typeof(string)), ("attname", typeof(string)), ("pkdatabase", typeof(string)), ("pkschema", typeof(string)), ("pkrelation", typeof(string)), ("pkattname", typeof(string))]),
    ];

    /// <inheritdoc/>
    public override DataTable GetSchema() => GetSchemaCore(null, null);

    /// <inheritdoc/>
    public override DataTable GetSchema(string collectionName) => GetSchemaCore(collectionName, null);

    /// <inheritdoc/>
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues)
        => GetSchemaCore(collectionName, restrictionValues);

    private DataTable GetSchemaCore(string? collectionName, string?[]? restrictionValues)
    {
        if (collectionName is null)
            return BuildMetaDataCollectionsTable();

        string name = collectionName.Trim();

        if (name.Equals("MetaDataCollections", StringComparison.OrdinalIgnoreCase))
            return BuildMetaDataCollectionsTable();

        if (name.Equals("Restrictions", StringComparison.OrdinalIgnoreCase))
            return BuildRestrictionsTable();

        if (name.Equals("DataSourceInformation", StringComparison.OrdinalIgnoreCase))
            return BuildDataSourceInformationTable();

        var spec = SchemaCollections.FirstOrDefault(c =>
            c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
        {
            throw new ArgumentException(
                $"The collection '{collectionName}' is not supported. Supported collections are: " +
                "MetaDataCollections, Restrictions, DataSourceInformation, " +
                string.Join(", ", SchemaCollections.Select(c => c.Name)) + ".",
                nameof(collectionName));
        }

        ValidateRestrictions(spec, restrictionValues);

        if (State != ConnectionState.Open)
            throw new InvalidOperationException("GetSchema requires an open connection.");

        var table = CreateSchemaTable(spec.Columns);

        // The catalog views describe the current database only.
        string? databaseRestriction = RestrictionAt(restrictionValues, 0);
        if (databaseRestriction is not null
            && !databaseRestriction.Equals(Database, StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Databases", StringComparison.OrdinalIgnoreCase))
        {
            return table;
        }

        string sql = BuildCatalogSql(spec.Name, restrictionValues);
        FillTableFromQuery(sql, table, spec, restrictionValues);
        return table;
    }

    private static void ValidateRestrictions(SchemaCollectionSpec spec, string?[]? restrictionValues)
    {
        if (restrictionValues is not null && restrictionValues.Length > spec.Restrictions.Length)
        {
            throw new ArgumentException(
                $"Collection '{spec.Name}' accepts at most {spec.Restrictions.Length} restriction value(s) " +
                $"({string.Join(", ", spec.Restrictions)}), but {(restrictionValues.Length)} were supplied.",
                nameof(restrictionValues));
        }
    }

    private static string? RestrictionAt(string?[]? values, int index)
        => values is not null && index < values.Length ? values[index] : null;

    [SuppressMessage("Trimming", "IL2077",
        Justification = "Column types are closed typeof() literals in the static SchemaCollections specs and the literal tables below; no Type values flow in from unannotated sources.")]
    private static DataTable CreateSchemaTable((string Column, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach (var (column, type) in columns)
            table.Columns.Add(column, type);
        return table;
    }

    private static DataTable BuildMetaDataCollectionsTable()
    {
        var table = CreateSchemaTable(
        [
            ("CollectionName", typeof(string)),
            ("NumberOfRestrictions", typeof(int)),
            ("NumberOfIdentifierParts", typeof(int)),
        ]);

        foreach (var spec in SchemaCollections)
            table.Rows.Add(spec.Name, spec.Restrictions.Length, spec.Name is "Columns" or "Tables" ? 3 : 1);
        table.Rows.Add("MetaDataCollections", 0, 0);
        table.Rows.Add("Restrictions", 0, 0);
        table.Rows.Add("DataSourceInformation", 0, 0);
        return table;
    }

    private static DataTable BuildRestrictionsTable()
    {
        var table = CreateSchemaTable(
        [
            ("CollectionName", typeof(string)),
            ("RestrictionName", typeof(string)),
            ("RestrictionNumber", typeof(int)),
            ("RestrictionDefault", typeof(string)),
            ("RestrictionType", typeof(string)),
        ]);

        foreach (var spec in SchemaCollections)
        {
            for (int i = 0; i < spec.Restrictions.Length; i++)
                table.Rows.Add(spec.Name, spec.Restrictions[i], i + 1, DBNull.Value, "String");
        }

        return table;
    }

    private DataTable BuildDataSourceInformationTable()
    {
        var table = CreateSchemaTable(
        [
            ("DataSourceProductName", typeof(string)),
            ("DataSourceProductVersion", typeof(string)),
            ("DataSourceClassName", typeof(string)),
            ("GroupByBehavior", typeof(string)),
            ("IdentifierPattern", typeof(string)),
            ("IdentifierCase", typeof(int)),
            ("UserIdCase", typeof(int)),
            ("ReservedWords", typeof(string)),
            ("StringLiteralPattern", typeof(string)),
            ("SupportsColumnDefinition", typeof(bool)),
            ("SupportsMultipleActiveResults", typeof(bool)),
            ("SupportsOpenSchema", typeof(bool)),
        ]);

        table.Rows.Add(
            "IBM Netezza Performance Server ",
            ServerVersion,
            typeof(NzConnection).FullName,
            "CannotGroupByColumnsNotInSelect",
            "\"([^\"]|\"\")*\"",
            1,
            1,
            string.Empty,
            "'([^']|'')*'",
            false,
            false,
            true);
        return table;
    }

    private string BuildCatalogSql(string collection, string?[]? restrictions)
    {
        string Lit(string value) => NzParameter.ValueToSqlLiteral(value);
        string? r0 = RestrictionAt(restrictions, 0);
        string? r1 = RestrictionAt(restrictions, 1);
        string? r2 = RestrictionAt(restrictions, 2);
        string? r3 = RestrictionAt(restrictions, 3);

        return collection switch
        {
            "Databases" => "SELECT database AS database, owner AS owner, defschema AS defschema FROM _v_database"
                + (r0 is null ? string.Empty : $" WHERE database = {Lit(r0)}")
                + " ORDER BY database",
            "Schemas" => "SELECT schema AS schema FROM _v_schema"
                + (r1 is null ? string.Empty : $" WHERE schema LIKE {Lit(r1)}")
                + " ORDER BY schema",
            "Tables" => "SELECT " + Lit(Database) + " AS database, schema AS schema, tablename AS tablename, objtype AS objtype, owner AS owner, objid AS objid FROM _v_table WHERE tablename IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema LIKE {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND tablename LIKE {Lit(r2)}")
                + (r3 is null ? string.Empty : $" AND objtype LIKE {Lit(r3)}")
                + " AND schema NOT IN ('DEFINITION_SCHEMA', 'INZA', 'NZ_QUERY_HISTORY') AND objtype <> 'SYSTEM_TABLE' ORDER BY schema, tablename",
            "Views" => "SELECT " + Lit(Database) + " AS database, schema AS schema, viewname AS viewname, owner AS owner, objid AS objid FROM _v_view WHERE viewname IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema LIKE {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND viewname LIKE {Lit(r2)}")
                + " ORDER BY schema, viewname",
            "Columns" => "SELECT " + Lit(Database) + " AS database, schema AS schema, name AS tablename, attname AS attname, attnum AS attnum, format_type AS format_type, CASE WHEN attnotnull THEN 'N' ELSE 'Y' END AS attnotnull, description AS description FROM _v_relation_column WHERE attname IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema = {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND name = {Lit(r2)}")
                + " ORDER BY schema, name, attnum",
            "Procedures" => "SELECT " + Lit(Database) + " AS database, schema AS schema, procedure AS procedure, owner AS owner, objid AS objid, proceduresignature AS proceduresignature, returns AS returns FROM _v_procedure WHERE procedure IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema LIKE {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND procedure LIKE {Lit(r2)}")
                + " ORDER BY schema, procedure",
            "Synonyms" => "SELECT " + Lit(Database) + " AS database, schema AS schema, synonym_name AS synonym_name, refobjname AS refobjname, refdatabase AS refdatabase, refschema AS refschema, description AS description FROM _v_synonym WHERE synonym_name IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema LIKE {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND synonym_name LIKE {Lit(r2)}")
                + " ORDER BY schema, synonym_name",
            "Sequences" => "SELECT " + Lit(Database) + " AS database, schema AS schema, seqname AS seqname, owner AS owner, objid AS objid FROM _v_sequence WHERE seqname IS NOT NULL"
                + (r1 is null ? string.Empty : $" AND schema LIKE {Lit(r1)}")
                + (r2 is null ? string.Empty : $" AND seqname LIKE {Lit(r2)}")
                + " ORDER BY schema, seqname",
            "PrimaryKeys" => KeySql("p", withForeignKeyColumns: false, r1, r2, referenced: false),
            "UniqueKeys" => KeySql("u", withForeignKeyColumns: false, r1, r2, referenced: false),
            "ForeignKeys" => KeySql("f", withForeignKeyColumns: true, r1, r2, referenced: false),
            "ReferencingKeys" => KeySql("f", withForeignKeyColumns: false, r1, r2, referenced: true),
            _ => throw new ArgumentException($"Unknown schema collection '{collection}'.", nameof(collection)),
        };
    }

    private string KeySql(string contypePrefix, bool withForeignKeyColumns, string? schema, string? relation, bool referenced)
    {
        string Lit(string value) => NzParameter.ValueToSqlLiteral(value);
        string constraintColumn = referenced ? "pkrelation = " : "relation = ";
        string sql = "SELECT " + Lit(Database) + " AS database, schema AS schema, relation AS tablename, constraintname AS constraintname, attname AS attname"
            + (withForeignKeyColumns
                ? ", pkdatabase AS pkdatabase, pkschema AS pkschema, pkrelation AS pkrelation, pkattname AS pkattname, updt_type AS updt_type, del_type AS del_type"
                : referenced
                    ? ", pkdatabase AS pkdatabase, pkschema AS pkschema, pkrelation AS pkrelation, pkattname AS pkattname"
                    : string.Empty)
            + $" FROM _v_relation_keydata WHERE contype LIKE '{contypePrefix}%' AND relation IS NOT NULL"
            + (schema is null ? string.Empty : referenced ? $" AND pkschema = {Lit(schema)}" : $" AND schema = {Lit(schema)}")
            + (relation is null ? string.Empty : $" AND {constraintColumn}{Lit(relation)}")
            + " ORDER BY schema, relation, constraintname, conseq";
        return sql;
    }

    private void FillTableFromQuery(string sql, DataTable table, SchemaCollectionSpec spec, string?[]? restrictions)
    {
        using var command = CreateCommand(sql);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var row = table.NewRow();
            int count = Math.Min(table.Columns.Count, reader.FieldCount);
            for (int i = 0; i < count; i++)
            {
                if (reader.IsDBNull(i))
                {
                    row[i] = DBNull.Value;
                    continue;
                }

                object value = reader.GetValue(i);
                var targetType = table.Columns[i].DataType;
                row[i] = targetType.IsInstanceOfType(value)
                    ? value
                    : Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture) ?? DBNull.Value;
            }

            // The leading database column of most collections is synthesized
            // from the session database by the SQL itself; Databases/Schemas
            // carry no such column in their query, handled by arity above.
            _ = spec;
            _ = restrictions;
            table.Rows.Add(row);
        }
    }
}
