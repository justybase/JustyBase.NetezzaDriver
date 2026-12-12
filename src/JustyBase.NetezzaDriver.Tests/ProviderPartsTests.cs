using JustyBase.NetezzaDriver.TestSupport;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Numerics;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Standard ADO.NET provider parts: DbBatch, NzDataAdapter, provider
/// factory registration, DbConnection.GetSchema, client-side Prepare(),
/// SQLSTATE synthesis, and exact NUMERIC(38) reader access.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderPartsTests
{
    private const string BaseConnectionString = "Host=nz.example;Database=JUST_DATA;User=admin;Password=secret";

    // ---------- SQLSTATE synthesis ----------

    [Theory]
    [InlineData("ERROR:  relation does not exist", "42P01")]
    [InlineData("ERROR:  Divide by 0", "22012")]
    [InlineData("ERROR:  already exists", "42P07")]
    [InlineData("Command timeout", "57014")]
    [InlineData("Query was cancelled.", "57014")]
    [InlineData("some unrecognised backend complaint", null)]
    public void NetezzaException_SynthesisesSqlStateFromMessage(string message, string? expected)
    {
        Assert.Equal(expected, new NetezzaException(message).SqlState);
    }

    [Fact]
    public void BackendSuppliedSqlState_WinsOverSynthesis()
    {
        var response = new BackendDiagnosticResponse(
            Message: "relation does not exist",
            RawResponse: "relation does not exist",
            Severity: "ERROR",
            SqlState: "XX000",
            Detail: null,
            Hint: null,
            Diagnostics: new Dictionary<char, string>());
        Assert.Equal("XX000", new NetezzaException(response).SqlState);
    }

    // ---------- Factory / adapter ----------

    [Fact]
    public void Factory_CreatesBatchAdapterAndRegisters()
    {
        var factory = NzFactory.Instance;
        Assert.True(factory.CanCreateBatch);
        Assert.True(factory.CanCreateDataAdapter);
        Assert.IsType<NzBatch>(factory.CreateBatch());
        Assert.IsType<NzBatchCommand>(factory.CreateBatchCommand());
        Assert.IsType<NzDataAdapter>(factory.CreateDataAdapter());

        NzFactory.Register();
        NzFactory.Register(); // idempotent
        Assert.Same(factory, DbProviderFactories.GetFactory(NzFactory.InvariantName));
    }

    [Fact]
    public void Connection_CreatesTypedBatch()
    {
        using var connection = new NzConnection(BaseConnectionString);
        Assert.True(connection.CanCreateBatch);

        NzBatch typed = connection.CreateBatch();
        Assert.Same(connection, typed.Connection);

        DbBatch untyped = ((DbConnection)connection).CreateBatch();
        Assert.IsType<NzBatch>(untyped);
    }

    [Fact]
    public void DataAdapter_TypedCommandPropertiesRoundTrip()
    {
        using var connection = new NzConnection(BaseConnectionString);
        var adapter = new NzDataAdapter
        {
            SelectCommand = connection.CreateCommand("SELECT 1"),
            InsertCommand = connection.CreateCommand("INSERT INTO t VALUES (@v)"),
            UpdateCommand = connection.CreateCommand("UPDATE t SET v = @v"),
            DeleteCommand = connection.CreateCommand("DELETE FROM t WHERE v = @v"),
        };

        Assert.Equal("SELECT 1", adapter.SelectCommand!.CommandText);
        Assert.Equal("INSERT INTO t VALUES (@v)", adapter.InsertCommand!.CommandText);
        Assert.Equal("UPDATE t SET v = @v", adapter.UpdateCommand!.CommandText);
        Assert.Equal("DELETE FROM t WHERE v = @v", adapter.DeleteCommand!.CommandText);
        // The DbDataAdapter base view sees the same commands.
        Assert.Same(adapter.SelectCommand, ((DbDataAdapter)adapter).SelectCommand);
    }

    // ---------- Prepare ----------

    [Fact]
    public void Prepare_RejectsEmptyTextUnterminatedAndUnbindableParameters()
    {
        var unbound = new NzCommand();
        Assert.Throws<InvalidOperationException>(() => unbound.Prepare());

        using var closed = new NzConnection(BaseConnectionString);

        var unterminated = new NzCommand(closed) { CommandText = "SELECT 'open" };
        var error = Assert.Throws<InvalidOperationException>(() => unterminated.Prepare());
        Assert.Contains("unterminated string literal", error.Message, StringComparison.OrdinalIgnoreCase);

        var validButClosed = new NzCommand(closed) { CommandText = "SELECT 1" };
        Assert.Throws<InvalidOperationException>(() => validButClosed.Prepare());

        var badParameter = new NzCommand(closed) { CommandText = "SELECT @p" };
        badParameter.Parameters.AddWithValue("@p", new object());
        Assert.Throws<InvalidOperationException>(() => badParameter.Prepare());
    }

    [Fact]
    public async Task Prepare_OnOpenReplayConnection_SucceedsAndCachesPlan()
    {
        await using var server = StartReplay();
        using var connection = OpenReplayConnection(server.Port);

        using var command = connection.CreateCommand("SELECT * FROM JUST_DATA.ADMIN.DIMDATE WHERE x = @p");
        command.Parameters.AddWithValue("@p", 42);
        command.Prepare(); // must not throw

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
    }

    // ---------- Batch over the replay wire ----------

    [Fact]
    public async Task Batch_ExecuteNonQuery_SendsOneCombinedTextAndAttributesCounts()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Contains("BATCH_MARKER", StringComparison.Ordinal)
                ? BackendTestMessages.Concat(
                    BackendTestMessages.CommandComplete("INSERT 0 3"),
                    BackendTestMessages.CommandComplete("UPDATE 0 2"),
                    BackendTestMessages.ReadyForQuery())
                : null,
        };

        await using var server = StartReplay(options);
        using var connection = OpenReplayConnection(server.Port);

        var first = new NzBatchCommand("INSERT INTO t /* BATCH_MARKER */ VALUES (@id)");
        first.Parameters.AddWithValue("@id", 42);
        var second = new NzBatchCommand("UPDATE t /* BATCH_MARKER */ SET name = @name");
        second.Parameters.AddWithValue("@name", "O'Brien");

        NzBatch batch = connection.CreateBatch();
        batch.BatchCommands.Add(first);
        batch.BatchCommands.Add(second);

        int affected = batch.ExecuteNonQuery();

        Assert.Equal(5, affected);
        Assert.Equal(3, first.RecordsAffected);
        Assert.Equal(2, second.RecordsAffected);

        string sent = server.Queries[^1];
        Assert.Contains("INSERT INTO t /* BATCH_MARKER */ VALUES (42)", sent, StringComparison.Ordinal);
        Assert.Contains("SET name = 'O''Brien'", sent, StringComparison.Ordinal);
        Assert.Contains(";\n", sent, StringComparison.Ordinal);
    }

    [Fact]
    public void Batch_EmptyOrUnbound_Throws()
    {
        using var connection = new NzConnection(BaseConnectionString);
        Assert.Throws<InvalidOperationException>(() => connection.CreateBatch().ExecuteNonQuery());
        Assert.Throws<InvalidOperationException>(() => new NzBatch().ExecuteNonQuery());
    }

    // ---------- GetSchema ----------

    [Fact]
    public void GetSchema_StandardCollections_WorkWithoutOpenConnection()
    {
        using var connection = new NzConnection(BaseConnectionString);

        DataTable collections = connection.GetSchema();
        Assert.Contains(collections.Rows.Cast<DataRow>(), row =>
            string.Equals((string)row["CollectionName"], "Tables", StringComparison.Ordinal));
        var tablesRow = collections.AsEnumerable()
            .Single(row => (string)row["CollectionName"] == "Tables");
        Assert.Equal(4, (int)tablesRow["NumberOfRestrictions"]);

        // DbConnection.GetSchema(string) with no restrictions behaves the same.
        Assert.Equal(collections.Rows.Count, connection.GetSchema("MetaDataCollections").Rows.Count);

        DataTable restrictions = connection.GetSchema("Restrictions");
        Assert.Contains(restrictions.AsEnumerable(), row =>
            (string)row["CollectionName"] == "Tables"
            && (string)row["RestrictionName"] == "schema");

        DataTable info = connection.GetSchema("DataSourceInformation");
        Assert.Single(info.Rows);
        Assert.Contains("Netezza", (string)info.Rows[0]["DataSourceProductName"], StringComparison.Ordinal);
    }

    [Fact]
    public void GetSchema_UnknownCollectionAndClosedConnection_Throw()
    {
        using var connection = new NzConnection(BaseConnectionString);

        Assert.Throws<ArgumentException>(() => connection.GetSchema("NoSuchCollection"));
        Assert.Throws<InvalidOperationException>(() => connection.GetSchema("Tables"));
        Assert.Throws<ArgumentException>(() => connection.GetSchema(
            "Tables", [null, "ADMIN", "T%", "TABLE", "extra"]));
    }

    [Fact]
    public async Task GetSchema_Tables_QueriesCatalogWithRestrictions()
    {
        var options = new NzReplayOptions
        {
            ResponseOverride = (sql, _) => sql.Contains("_v_table", StringComparison.Ordinal)
                ? BackendTestMessages.Success("SELECT 0")
                : null,
        };

        await using var server = StartReplay(options);
        using var connection = OpenReplayConnection(server.Port);

        DataTable tables = connection.GetSchema("Tables", [null, "ADMIN", "SALES%"]);
        Assert.Empty(tables.Rows);
        Assert.Equal("tablename", tables.Columns[2].ColumnName);

        string sent = server.Queries[^1];
        Assert.Contains("_v_table", sent, StringComparison.Ordinal);
        Assert.Contains("schema LIKE 'ADMIN'", sent, StringComparison.Ordinal);
        Assert.Contains("tablename LIKE 'SALES%'", sent, StringComparison.Ordinal);
    }

    // ---------- Exact NUMERIC(38) reader access ----------

    [Fact]
    public async Task Numeric38_TextValue_ReadsExactlyAsSqlDecimalAndBigInteger()
    {
        using var connection = new NzConnection(BaseConnectionString);
        using var command = new NzCommand(connection);
        var reader = NzDataReader.CreateForTests(command, fieldCount: 1);
        command.NewPreparedStatement!.Description![0].TypeOID = 1700; // NUMERIC

        var wideText = "12345678901234567890123456789012345678";
        command.AddRow(
        [
            new RowValue { typeCode = TypeCodeEx.String, stringValue = wideText },
        ]);

        Assert.Equal(SqlDecimal.Parse(wideText), reader.GetSqlDecimal(0));
        Assert.Equal(SqlDecimal.Parse(wideText), reader.GetFieldValue<SqlDecimal>(0));
        Assert.Equal(BigInteger.Parse(wideText), reader.GetBigInteger(0));
        Assert.Equal(BigInteger.Parse(wideText), reader.GetFieldValue<BigInteger>(0));
        Assert.Equal(wideText, reader.GetString(0));

        var error = Assert.Throws<NetezzaException>(() => reader.GetDecimal(0));
        Assert.Equal("22003", error.SqlState);
        Assert.Throws<NetezzaException>(() => reader.GetFieldValue<decimal>(0));
    }

    [Fact]
    public void Numeric38_NullReadsAsSqlDecimalNull()
    {
        using var connection = new NzConnection(BaseConnectionString);
        using var command = new NzCommand(connection);
        var reader = NzDataReader.CreateForTests(command, fieldCount: 1);
        command.AddRow([new RowValue { typeCode = TypeCodeEx.DBNull }]);

        Assert.True(reader.GetSqlDecimal(0).IsNull);
        Assert.Throws<InvalidCastException>(() => reader.GetBigInteger(0));
    }

    [Fact]
    public async Task Numeric38_DecimalColumn_ReadsAsSqlDecimal()
    {
        WireFixture wire = WireFixture.LoadShipped("dbos_types.bin");
        NzReplayFixture startup = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        var fixture = new NzReplayFixture
        {
            Query = wire.Records[^1].Sql,
            ExpectedRows = 2,
            ExpectedColumns = 11,
            Segments = startup.Segments
                .Take(8)
                .Concat(wire.Records.Select(record => record.Response))
                .ToArray(),
        };

        await using var server = NzReplayServer.Start(fixture);
        using var connection = OpenReplayConnection(server.Port);
        for (int i = 0; i < wire.Records.Count - 1; i++)
        {
            using var setup = connection.CreateCommand(wire.Records[i].Sql);
            setup.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand(wire.Records[^1].Sql);
        using var reader = (NzDataReader)command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(new SqlDecimal(3.1400m), reader.GetSqlDecimal(2));
        Assert.Equal(new SqlDecimal(3.1400m), reader.GetFieldValue<SqlDecimal>(2));
        Assert.Equal(new BigInteger(-9223372036854775807L), reader.GetBigInteger(8));
        Assert.Equal(new BigInteger(int.MinValue), reader.GetFieldValue<BigInteger>(0));
        var textError = Assert.Throws<NetezzaException>(() => reader.GetSqlDecimal(1));
        Assert.Equal("22P02", textError.SqlState);
    }

    // ---------- replay helpers ----------

    private static NzReplayServer StartReplay(NzReplayOptions? options = null)
        => NzReplayServer.Start(NzReplayFixture.LoadShipped("dimdate.nzreplay.gz"), options);

    private static NzConnection OpenReplayConnection(int port)
    {
        var connection = new NzConnection(
            "replay",
            "replay",
            "127.0.0.1",
            "JUST_DATA",
            port,
            SecurityLevelCode.OnlyUnsecuredSession)
        {
            CommandTimeout = Timeout.InfiniteTimeSpan,
            ConnectionTimeoutDuration = TimeSpan.FromSeconds(5),
        };
        connection.Open();
        return connection;
    }
}
