using JustyBase.NetezzaDriver.TestSupport;
using System.Collections;
using System.Collections.ObjectModel;
using System.Data.Common;

namespace JustyBase.NetezzaDriver.Tests;

[Trait("Category", "Unit")]
public sealed class BulkCopySchemaWidthsTests
{
    [Fact]
    public void Derive_MapsNzProviderTypesToFormattedWidths()
    {
        DbColumn[] schema =
        [
            Nz("I", 23, typeof(int)),                 // INTEGER
            Nz("BIG", 20, typeof(long)),              // BIGINT
            Nz("SMALL", 21, typeof(short)),           // SMALLINT
            Nz("BYTE", 2500, typeof(short)),          // BYTEINT
            Nz("FLAG", 16, typeof(bool)),             // BOOLEAN
            Nz("AMOUNT", 1700, typeof(decimal), precision: 10, scale: 2),
            Nz("WIDE_NUM", 1700, typeof(string), precision: 38, scale: 0),
            Nz("C", 1042, typeof(string), columnSize: 5),
            Nz("VC", 1043, typeof(string), columnSize: 32),
            Nz("NC", 2522, typeof(string), columnSize: 10),
            Nz("NVC", 2530, typeof(string), columnSize: 100),
            Nz("D", 1082, typeof(DateTime)),
            Nz("T", 1083, typeof(TimeSpan)),
            Nz("TS", 1114, typeof(DateTime)),
            Nz("R", 700, typeof(float)),
            Nz("F", 701, typeof(double)),
        ];
        var reader = new SchemaReader(schema, schema.Select(c => c.DataType!).ToArray());

        int[] widths = BulkCopySchemaWidths.Derive(reader);

        Assert.Equal(
            [11, 20, 6, 6, 5, 12, 39, 5, 32, 10, 100, 26, 15, 26, 32, 32],
            widths);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public void Derive_UsesGenericColumnsAndFieldTypes()
    {
        DbColumn[] schema =
        [
            new FakeColumn("NAME", typeof(string), columnSize: 25),
            new FakeColumn("AMOUNT", typeof(decimal), precision: 9, scale: 3),
            new FakeColumn("ID", typeof(int?)),
            new FakeColumn("DAY", typeof(DateOnly)),
            new FakeColumn("KEY", typeof(Guid)),
        ];
        var reader = new SchemaReader(schema, schema.Select(c => c.DataType!).ToArray());

        int[] widths = BulkCopySchemaWidths.Derive(reader);

        Assert.Equal([25, 11, 11, 10, 36], widths);
    }

    [Fact]
    public void Derive_WithoutSchema_FallsBackToFieldTypesForFixedTypes()
    {
        var reader = new SchemaReader(null, [typeof(int), typeof(long), typeof(bool), typeof(DateTime), typeof(TimeSpan)]);

        int[] widths = BulkCopySchemaWidths.Derive(reader);

        Assert.Equal([11, 20, 5, 26, 15], widths);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public void Derive_UsesNumericFallbackWidthsWhenPrecisionIsMissing()
    {
        var reader = new SchemaReader(
            [Nz("N", 1700, typeof(decimal)), new FakeColumn("D", typeof(decimal), scale: 2)],
            [typeof(decimal), typeof(decimal)]);

        Assert.Equal([39, 40], BulkCopySchemaWidths.Derive(reader));

        var tooPrecise = new SchemaReader(
            [Nz("N", 1700, typeof(decimal), precision: 20_000, scale: 0)],
            [typeof(decimal)]);
        var error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(tooPrecise));
        Assert.Contains("precision", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Derive_RejectsUnboundedOversizedUnsupportedAndOverflowingColumns()
    {
        // String without a bounded length.
        var unbounded = new SchemaReader([Nz("TXT", 1043, typeof(string))], [typeof(string)]);
        var error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(unbounded));
        Assert.Contains("column 1 ('TXT')", error.Message, StringComparison.Ordinal);
        Assert.Contains("StreamingColumnWidths", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, unbounded.Reads);

        // String wider than the 16,000-character streaming limit.
        var oversized = new SchemaReader(
            [Nz("TXT", 2530, typeof(string), columnSize: 16_001)], [typeof(string)]);
        error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(oversized));
        Assert.Contains("16000", error.Message, StringComparison.Ordinal);

        // Text-surfaced Nz type without a trustworthy bounded length.
        var interval = new SchemaReader(
            [Nz("SPAN", 1186, typeof(string), columnSize: 16)], [typeof(string)]);
        error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(interval));
        Assert.Contains("no bounded character length", error.Message, StringComparison.Ordinal);

        // Unsupported CLR type.
        var binary = new SchemaReader([Nz("BIN", 17, typeof(byte[]))], [typeof(byte[])]);
        error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(binary));
        Assert.Contains("Byte[]", error.Message, StringComparison.Ordinal);

        // Total width above 64,000 even though each column fits.
        DbColumn[] wide =
        [
            Nz("A", 2530, typeof(string), columnSize: 16_000),
            Nz("B", 2530, typeof(string), columnSize: 16_000),
            Nz("C", 2530, typeof(string), columnSize: 16_000),
            Nz("D", 2530, typeof(string), columnSize: 16_000),
            Nz("E", 2530, typeof(string), columnSize: 10),
        ];
        var total = new SchemaReader(wide, wide.Select(c => c.DataType!).ToArray());
        error = Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(total));
        Assert.Contains("row limit", error.Message, StringComparison.Ordinal);

        // No columns.
        var empty = new SchemaReader([], []);
        Assert.Throws<InvalidOperationException>(() => BulkCopySchemaWidths.Derive(empty));
    }

    [Fact]
    public async Task WriteToServerStreaming_SameConnectionReader_ThrowsWithoutSendingSql()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Port={server.Port};Database=JUST_DATA;User=replay;Password=replay;Timeout=5");
        connection.Open();
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "TARGET";
        using var command = connection.CreateCommand(fixture.Query);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        int queriesBefore = server.Queries.Count;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(reader));

        Assert.Contains("separate connection", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(queriesBefore, server.Queries.Count);
    }

    [Fact]
    public async Task WriteToServerStreaming_ValidatesBeforeReadingSource()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Port={server.Port};Database=JUST_DATA;User=replay;Password=replay;Timeout=5");
        connection.Open();
        int queriesBefore = server.Queries.Count;

        DbColumn[] schema = [Nz("ID", 23, typeof(int)), Nz("TXT", 2530, typeof(string), columnSize: 20)];
        Type[] fieldTypes = [typeof(int), typeof(string)];
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "TARGET";

        // Explicit width count mismatch: rejected before the first ReadAsync.
        copy.StreamingColumnWidths.Add(11);
        var mismatched = new SchemaReader(schema, fieldTypes, [[1, "x"]]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(mismatched));
        Assert.Contains("StreamingColumnWidths", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, mismatched.Reads);

        // Undeliverable schema: rejected before the first ReadAsync.
        copy.StreamingColumnWidths.Clear();
        var unboundedSchema = new SchemaReader(
            [Nz("ID", 23, typeof(int)), Nz("TXT", 1043, typeof(string))],
            fieldTypes,
            [[1, "x"]]);
        error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(unboundedSchema));
        Assert.Contains("column 2 ('TXT')", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, unboundedSchema.Reads);

        // ColumnNames count mismatch: also before reading.
        copy.ColumnNames.Add("ONLY_ONE");
        var columnMismatch = new SchemaReader(schema, fieldTypes, [[1, "x"]]);
        error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(columnMismatch));
        Assert.Contains("ColumnNames", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, columnMismatch.Reads);

        Assert.Equal(queriesBefore, server.Queries.Count);
    }

    [Fact]
    public async Task WriteToServerStreaming_EmptyAndClosedSources()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Port={server.Port};Database=JUST_DATA;User=replay;Password=replay;Timeout=5");
        connection.Open();
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "TARGET";
        DbColumn[] schema = [Nz("ID", 23, typeof(int)), Nz("TXT", 2530, typeof(string), columnSize: 20)];
        Type[] fieldTypes = [typeof(int), typeof(string)];

        int queriesBefore = server.Queries.Count;
        var empty = new SchemaReader(schema, fieldTypes, []);
        Assert.Equal(0, await copy.WriteToServerStreamingAsync(empty));
        Assert.Equal(1, empty.Reads);
        Assert.Equal(queriesBefore, server.Queries.Count);

        // Explicit widths skip schema derivation for a source that has no schema.
        copy.StreamingColumnWidths.Add(10);
        copy.StreamingColumnWidths.Add(10);
        var noSchema = new SchemaReader(null, fieldTypes, []);
        Assert.Equal(0, await copy.WriteToServerStreamingAsync(noSchema));
        Assert.Equal(1, noSchema.Reads);

        var closed = new SchemaReader(schema, fieldTypes, [[1, "x"]]) { Closed = true };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(closed));
        Assert.Contains("closed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, closed.Reads);

        copy.StreamingColumnWidths.Clear();
        var zeroColumns = new SchemaReader([], [], []);
        error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(zeroColumns));
        Assert.Contains("no columns", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, zeroColumns.Reads);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => copy.WriteToServerStreamingAsync(null!));
        Assert.Equal(queriesBefore, server.Queries.Count);
    }

    [Fact]
    public async Task WriteToServerStreaming_DisabledTransfersRejectedBeforeReading()
    {
        var fixture = NzReplayFixture.LoadShipped("dimdate.nzreplay.gz");
        await using var server = NzReplayServer.Start(fixture);
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Port={server.Port};Database=JUST_DATA;User=replay;Password=replay;Timeout=5;BulkInsert=false");
        connection.Open();
        var copy = connection.CreateBulkCopy();
        copy.DestinationTableName = "TARGET";
        var reader = new SchemaReader([Nz("ID", 23, typeof(int))], [typeof(int)], [[1]]);
        int queriesBefore = server.Queries.Count;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => copy.WriteToServerStreamingAsync(reader));

        Assert.Contains("BulkInsert", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, reader.Reads);
        Assert.Equal(queriesBefore, server.Queries.Count);
    }

    private static NzDbColumn Nz(
        string name,
        int providerType,
        Type dataType,
        int? columnSize = null,
        int? precision = null,
        int? scale = null,
        string? declared = null)
        => new(
            columnName: name,
            columnOrdinal: null,
            providerType: providerType,
            typeModifier: -1,
            dataType: dataType,
            dataTypeName: dataType.Name,
            columnSize: columnSize,
            numericPrecision: precision,
            numericScale: scale,
            allowDBNull: true,
            baseColumnName: name,
            baseServerName: "test",
            declaredTypeName: declared ?? dataType.Name);

    private sealed class FakeColumn : DbColumn
    {
        internal FakeColumn(string name, Type dataType, int? columnSize = null, int? precision = null, int? scale = null)
        {
            ColumnName = name;
            DataType = dataType;
            ColumnSize = columnSize;
            NumericPrecision = precision;
            NumericScale = scale;
        }
    }

    private sealed class SchemaReader(
        IReadOnlyList<DbColumn>? schema,
        Type[] fieldTypes,
        object?[][]? rows = null) : DbDataReader, IDbColumnSchemaGenerator
    {
        private readonly object?[][] _rows = rows ?? [];
        private int _index = -1;

        internal int Reads { get; private set; }
        internal bool Closed { get; set; }

        public ReadOnlyCollection<DbColumn> GetColumnSchema()
            => schema is null
                ? throw new NotSupportedException()
                : new ReadOnlyCollection<DbColumn>(schema.ToList());

        public override int FieldCount => fieldTypes.Length;
        public override bool HasRows => _rows.Length > 0;
        public override bool IsClosed => Closed;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override string GetName(int ordinal)
            => schema is not null && ordinal < schema.Count && !string.IsNullOrEmpty(schema[ordinal].ColumnName)
                ? schema[ordinal].ColumnName!
                : $"column{ordinal + 1}";

        public override int GetOrdinal(string name)
        {
            for (int i = 0; i < FieldCount; i++)
            {
                if (string.Equals(GetName(i), name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            throw new IndexOutOfRangeException(name);
        }

        public override string GetDataTypeName(int ordinal) => fieldTypes[ordinal].Name;
        public override Type GetFieldType(int ordinal) => fieldTypes[ordinal];

        public override object GetValue(int ordinal)
        {
            if (_index < 0 || _index >= _rows.Length)
                throw new InvalidOperationException("No current row.");
            return _rows[_index][ordinal] ?? DBNull.Value;
        }

        public override int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, FieldCount);
            for (int i = 0; i < count; i++)
                values[i] = GetValue(i);
            return count;
        }

        public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;

        public override bool Read()
        {
            Reads++;
            _index++;
            return _index < _rows.Length;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Read());
        }

        public override bool NextResult() => false;

        public override IEnumerator GetEnumerator()
        {
            while (Read())
                yield return this;
        }

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
    }
}
