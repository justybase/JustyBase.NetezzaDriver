using System.Data;
using System.Data.Common;
using System.Globalization;

namespace JustyBase.NetezzaDriver;

/// <summary>Catalog introspection over the Netezza system catalog: schemas, tables, columns, views, procedures, keys, sizes, sessions and reconstructed DDL. Access via <see cref="NzConnection.Meta"/>.</summary>
public sealed partial class NzMetadata
{
    private readonly NzConnection _connection;

    internal NzMetadata(NzConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>Get schemas asynchronously.</summary>
    public Task<IReadOnlyList<string>> GetSchemasAsync() => GetSchemasAsync(default);

    /// <summary>Get schemas asynchronously.</summary>
    public async Task<IReadOnlyList<string>> GetSchemasAsync(CancellationToken cancellationToken)
    {
        var result = new List<string>();
        await using var cmd = _connection.CreateCommand("SELECT schema FROM _v_schema ORDER BY schema");
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(reader.GetString(0));
        return result.AsReadOnly();
    }

    /// <summary>Get databases asynchronously.</summary>
    public Task<IReadOnlyList<NzDatabaseInfo>> GetDatabasesAsync() => GetDatabasesAsync(default);

    /// <summary>Get databases asynchronously.</summary>
    public async Task<IReadOnlyList<NzDatabaseInfo>> GetDatabasesAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT database, owner, defschema FROM _v_database ORDER BY database";
        return await ExecuteQueryAsync(sql, reader => new NzDatabaseInfo(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get tables asynchronously.</summary>
    public Task<IReadOnlyList<NzTableInfo>> GetTablesAsync(string? schema = null, string? pattern = null) => GetTablesAsync(schema, pattern, default);

    /// <summary>Get tables asynchronously.</summary>
    public async Task<IReadOnlyList<NzTableInfo>> GetTablesAsync(string? schema, string? pattern, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, tablename, owner, objtype, objid, reltuples FROM _v_table WHERE tablename IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        if (pattern is not null)
            sql += $" AND tablename LIKE {SqlStringLiteral(pattern)}";
        sql += " AND schema NOT IN ('DEFINITION_SCHEMA', 'INZA', 'NZ_QUERY_HISTORY')";
        sql += " AND objtype <> 'SYSTEM_TABLE'";
        sql += " ORDER BY schema, tablename";

        return await ExecuteQueryAsync(sql, reader => new NzTableInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get columns asynchronously.</summary>
    public Task<IReadOnlyList<NzColumnInfo>> GetColumnsAsync(string table, string? schema = null) => GetColumnsAsync(table, schema, default);

    /// <summary>Get columns asynchronously.</summary>
    public async Task<IReadOnlyList<NzColumnInfo>> GetColumnsAsync(string table, string? schema, CancellationToken cancellationToken)
    {
        var sql = $"SELECT attname, attnum, format_type, CASE WHEN attnotnull THEN 'N' ELSE 'Y' END, objid, description FROM _v_relation_column WHERE name = {SqlStringLiteral(table)}";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY attnum";

        return await ExecuteQueryAsync(sql, reader => new NzColumnInfo(
            reader.GetString(0),
            (int)reader.GetInt16(1),
            reader.GetString(2),
            reader.GetString(3) == "Y",
            reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            null /* colddefault — column may not exist on some Netezza versions */
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get views asynchronously.</summary>
    public Task<IReadOnlyList<NzViewInfo>> GetViewsAsync(string? schema = null) => GetViewsAsync(schema, default);

    /// <summary>Get views asynchronously.</summary>
    public async Task<IReadOnlyList<NzViewInfo>> GetViewsAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, viewname, owner, objid, definition FROM _v_view WHERE viewname IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, viewname";

        return await ExecuteQueryAsync(sql, reader => new NzViewInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : reader.GetString(4)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get procedures asynchronously.</summary>
    public Task<IReadOnlyList<NzProcedureInfo>> GetProceduresAsync(string? schema = null) => GetProceduresAsync(schema, default);

    /// <summary>Get procedures asynchronously.</summary>
    public async Task<IReadOnlyList<NzProcedureInfo>> GetProceduresAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, procedure, owner, objid, proceduresignature, returns, builtin, proceduresource, executedasowner, arguments, description FROM _v_procedure WHERE procedure IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, procedure";

        return await ExecuteQueryAsync(sql, reader => new NzProcedureInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6) == "t",
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : Convert.ToBoolean(reader.GetValue(8), CultureInfo.InvariantCulture),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get distribution key asynchronously.</summary>
    public Task<IReadOnlyList<string>> GetDistributionKeyAsync(string table, string? schema = null) => GetDistributionKeyAsync(table, schema, default);

    /// <summary>Get distribution key asynchronously.</summary>
    public async Task<IReadOnlyList<string>> GetDistributionKeyAsync(string table, string? schema, CancellationToken cancellationToken)
    {
        var sql = $"SELECT attname FROM _v_table_dist_map WHERE tablename = {SqlStringLiteral(table)}";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY distattnum";

        var result = new List<string>();
        await using var cmd = _connection.CreateCommand(sql);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(reader.GetString(0));
        return result.AsReadOnly();
    }

    /// <summary>Get table sizes asynchronously.</summary>
    public Task<IReadOnlyList<NzTableSizeInfo>> GetTableSizesAsync(string? schema = null) => GetTableSizesAsync(schema, default);

    /// <summary>Get table sizes asynchronously.</summary>
    public async Task<IReadOnlyList<NzTableSizeInfo>> GetTableSizesAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, tablename, used_bytes, allocated_bytes, (used_bytes / 1048576)::BIGINT AS size_mb, skew FROM _v_table_storage_stat WHERE tablename IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY used_bytes DESC";

        return await ExecuteQueryAsync(sql, reader => new NzTableSizeInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
            reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
            ReadNullableDouble(reader, 5)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a nullable floating-point catalog value. Netezza can expose
    /// <c>skew</c> as an exact NUMERIC above System.Decimal's precision; the
    /// reader returns that column as invariant text, so Convert.ToDouble on the
    /// boxed string would throw FormatException on this machine's culture.
    /// </summary>
    internal static double? ReadNullableDouble(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;

        object value = reader.GetValue(ordinal);
        return value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            string s => double.Parse(s, CultureInfo.InvariantCulture),
            _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Get sessions asynchronously.</summary>
    public Task<IReadOnlyList<NzSessionInfo>> GetSessionsAsync() => GetSessionsAsync(default);

    /// <summary>Get sessions asynchronously.</summary>
    public async Task<IReadOnlyList<NzSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT id, username, dbname, conntime, priority, status, type, client_os_username FROM _v_session ORDER BY conntime DESC";

        return await ExecuteQueryAsync(sql, reader => new NzSessionInfo(
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3),
            reader.IsDBNull(4) ? null : reader.GetValue(4).ToString(),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Search objects asynchronously.</summary>
    public Task<IReadOnlyList<NzObjectInfo>> SearchObjectsAsync(string pattern, string? schema = null) => SearchObjectsAsync(pattern, schema, default);

    /// <summary>Search objects asynchronously.</summary>
    public async Task<IReadOnlyList<NzObjectInfo>> SearchObjectsAsync(string pattern, string? schema, CancellationToken cancellationToken)
    {
        var results = new List<NzObjectInfo>();
        var tables = await GetTablesAsync(schema, $"%{pattern}%", cancellationToken).ConfigureAwait(false);
        foreach (var t in tables)
            results.Add(new NzObjectInfo(t.Schema, t.TableName, "TABLE", t.Owner, t.ObjId));

        var views = await GetViewsAsync(schema, cancellationToken).ConfigureAwait(false);
        foreach (var v in views)
        {
            if (schema is null || v.Schema == schema)
                if (v.ViewName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    results.Add(new NzObjectInfo(v.Schema, v.ViewName, "VIEW", v.Owner, v.ObjId));
        }

        var procs = await GetProceduresAsync(schema, cancellationToken).ConfigureAwait(false);
        foreach (var p in procs)
        {
            if (schema is null || p.Schema == schema)
                if (p.ProcName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    results.Add(new NzObjectInfo(p.Schema, p.ProcName, "PROCEDURE", p.Owner, p.ObjId));
        }

        return results.AsReadOnly();
    }

    /// <summary>Get functions asynchronously.</summary>
    public Task<IReadOnlyList<NzFunctionInfo>> GetFunctionsAsync(string? schema = null) => GetFunctionsAsync(schema, default);

    /// <summary>Get functions asynchronously.</summary>
    public async Task<IReadOnlyList<NzFunctionInfo>> GetFunctionsAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, function, owner, objid, functionsignature, returns, env FROM _v_function WHERE function IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, function";

        return await ExecuteQueryAsync(sql, reader =>
        {
            var env = reader.IsDBNull(6) ? null : reader.GetString(6);
            return new NzFunctionInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                env,
                env is not null && env.Contains("com.ibm.nz.fq.SqlReadLauncher", StringComparison.OrdinalIgnoreCase)
            );
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get synonyms asynchronously.</summary>
    public Task<IReadOnlyList<NzSynonymInfo>> GetSynonymsAsync(string? schema = null) => GetSynonymsAsync(schema, default);

    /// <summary>Get synonyms asynchronously.</summary>
    public async Task<IReadOnlyList<NzSynonymInfo>> GetSynonymsAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, synonym_name, refobjname, refdatabase, refschema, description FROM _v_synonym WHERE synonym_name IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, synonym_name";

        return await ExecuteQueryAsync(sql, reader => new NzSynonymInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get constraints asynchronously.</summary>
    public Task<IReadOnlyList<NzConstraintInfo>> GetConstraintsAsync(string? schema = null) => GetConstraintsAsync(schema, default);

    /// <summary>Get constraints asynchronously.</summary>
    public async Task<IReadOnlyList<NzConstraintInfo>> GetConstraintsAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, relation, constraintname, contype, attname, pkdatabase, pkschema, pkrelation, pkattname, updt_type, del_type FROM _v_relation_keydata WHERE relation IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, relation, conseq";

        return await ExecuteQueryAsync(sql, reader => new NzConstraintInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3)[0],
            reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get all distribution keys asynchronously.</summary>
    public Task<IReadOnlyList<NzDistKeyInfo>> GetAllDistributionKeysAsync(string? schema = null) => GetAllDistributionKeysAsync(schema, default);

    /// <summary>Get all distribution keys asynchronously.</summary>
    public async Task<IReadOnlyList<NzDistKeyInfo>> GetAllDistributionKeysAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, tablename, attname, distattnum FROM _v_table_dist_map WHERE tablename IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, tablename, distseqno";

        return await ExecuteQueryAsync(sql, reader => new NzDistKeyInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Get organize keys asynchronously.</summary>
    public Task<IReadOnlyList<NzOrganizeKeyInfo>> GetOrganizeKeysAsync(string? schema = null) => GetOrganizeKeysAsync(schema, default);

    /// <summary>Get organize keys asynchronously.</summary>
    public async Task<IReadOnlyList<NzOrganizeKeyInfo>> GetOrganizeKeysAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, tablename, attname, attnum FROM _v_table_organize_column WHERE tablename IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " ORDER BY schema, tablename, orgseqno";

        return await ExecuteQueryAsync(sql, reader => new NzOrganizeKeyInfo(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns all non-system object types (tables, views, external tables, sequences, synonyms, functions, etc.) with descriptions and creation dates.</summary>
    public Task<IReadOnlyList<NzObjectDetailInfo>> GetObjectDetailsAsync(string? schema = null) => GetObjectDetailsAsync(schema, default);

    /// <summary>Returns all non-system object types (tables, views, external tables, sequences, synonyms, functions, etc.) with descriptions and creation dates.</summary>
    public async Task<IReadOnlyList<NzObjectDetailInfo>> GetObjectDetailsAsync(string? schema, CancellationToken cancellationToken)
    {
        var sql = "SELECT schema, objname, objtype, owner, objid, description, createdate FROM _v_object_data WHERE objname IS NOT NULL";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " AND objtype NOT IN ('AGGREGATE','CONSTRAINT','DATABASE','DATATYPE','GROUP','MANAGEMENT INDEX','MANAGEMENT SEQ','MANAGEMENT TABLE','MANAGEMENT VIEW','SCHEDULER RULE','SCHEMA','SYSTEM INDEX','SYSTEM SEQ','SYSTEM TABLE','SYSTEM VIEW','USER')";
        sql += " ORDER BY schema, objtype, objname";

        return await ExecuteQueryAsync(sql, reader => new NzObjectDetailInfo(
            reader.IsDBNull(0) ? "ADMIN" : reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetDateTime(6)
        ), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enhanced cross-object search that includes all object types, descriptions, and creation dates.</summary>
    public Task<IReadOnlyList<NzObjectDetailInfo>> SearchObjectsDetailedAsync(string pattern, string? schema = null) => SearchObjectsDetailedAsync(pattern, schema, default);

    /// <summary>Enhanced cross-object search that includes all object types, descriptions, and creation dates.</summary>
    public async Task<IReadOnlyList<NzObjectDetailInfo>> SearchObjectsDetailedAsync(string pattern, string? schema, CancellationToken cancellationToken)
    {
        var sql = $"SELECT schema, objname, objtype, owner, objid, description, createdate FROM _v_object_data WHERE UPPER(objname) LIKE UPPER({SqlLikeContainsLiteral(pattern)})";
        if (schema is not null)
            sql += $" AND schema = {SqlStringLiteral(schema)}";
        sql += " AND objtype NOT IN ('AGGREGATE','CONSTRAINT','DATABASE','DATATYPE','GROUP','MANAGEMENT INDEX','MANAGEMENT SEQ','MANAGEMENT TABLE','MANAGEMENT VIEW','SCHEDULER RULE','SCHEMA','SYSTEM INDEX','SYSTEM SEQ','SYSTEM TABLE','SYSTEM VIEW','USER')";
        sql += " ORDER BY schema, objtype, objname";

        return await ExecuteQueryAsync(sql, reader => new NzObjectDetailInfo(
            reader.IsDBNull(0) ? "ADMIN" : reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetDateTime(6)
        ), cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<T>> ExecuteQueryAsync<T>(string sql, Func<DbDataReader, T> mapper, CancellationToken cancellationToken)
    {
        var result = new List<T>();
        await using var cmd = _connection.CreateCommand(sql);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(mapper(reader));
        return result.AsReadOnly();
    }

    private static string SqlStringLiteral(string value) => NzParameter.ValueToSqlLiteral(value);

    private static string SqlLikeContainsLiteral(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        return NzParameter.ValueToSqlLiteral($"%{escaped}%") + " ESCAPE '\\'";
    }
}
