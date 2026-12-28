using System.Collections.ObjectModel;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Derives streaming external-column widths from a source reader's schema.
/// A width is the maximum formatted value length in UTF-16 code units.
/// </summary>
internal static class BulkCopySchemaWidths
{
    private const int FallbackNumericWidth = 40;

    internal static int[] Derive(DbDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        int fieldCount = reader.FieldCount;
        if (fieldCount == 0)
            throw new InvalidOperationException("The source data reader has no columns.");

        ReadOnlyCollection<DbColumn>? schema = TryGetSchema(reader);
        var widths = new int[fieldCount];
        long total = 0;
        for (int i = 0; i < fieldCount; i++)
        {
            DbColumn? column = schema is not null && i < schema.Count ? schema[i] : null;
            string name = column?.ColumnName is { Length: > 0 } columnName
                ? columnName
                : reader.GetName(i);
            widths[i] = WidthFor(reader, i, column, name);
            total += widths[i];
            if (total > BulkInsertData.MaxVarcharBytes)
            {
                throw CannotDerive(i, name,
                    $"the derived widths exceed the {BulkInsertData.MaxVarcharBytes}-character row limit " +
                    $"at this column (total {total})");
            }
        }
        return widths;
    }

    private static ReadOnlyCollection<DbColumn>? TryGetSchema(DbDataReader reader)
    {
        try
        {
            return reader.CanGetColumnSchema() ? reader.GetColumnSchema() : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or NotImplementedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static int WidthFor(DbDataReader reader, int ordinal, DbColumn? column, string name)
    {
        if (column is NzDbColumn nz)
        {
            switch (nz.ProviderType)
            {
                case 25:   // TEXT
                case 1042: // CHAR
                case 1043: // VARCHAR
                case 2522: // NCHAR
                case 2530: // NVARCHAR
                    return TextWidth(ordinal, name, nz.ColumnSize);
                case 1700: // NUMERIC
                    return NumericWidth(ordinal, name, nz.NumericPrecision, nz.NumericScale);
            }

            Type nzType = Nullable.GetUnderlyingType(nz.DataType ?? typeof(object)) ?? nz.DataType ?? typeof(object);
            if (nzType == typeof(string))
            {
                // INTERVAL, TIMETZ, JSON and other text-surfaced types have
                // no bounded declared character length to trust.
                throw CannotDerive(ordinal, name,
                    $"the source type '{nz.DeclaredTypeName ?? nz.DataTypeName}' has no bounded character length");
            }
            return WidthForType(ordinal, name, nzType, nz);
        }

        Type? type = column?.DataType;
        if (type is null || type == typeof(object))
            type = reader.GetFieldType(ordinal);
        type = Nullable.GetUnderlyingType(type) ?? type;
        return WidthForType(ordinal, name, type, column);
    }

    private static int WidthForType(int ordinal, string name, Type type, DbColumn? column)
    {
        if (type == typeof(string))
            return TextWidth(ordinal, name, column?.ColumnSize);
        if (type == typeof(char))
            return 1;
        if (type == typeof(bool))
            return 5;
        if (type == typeof(byte) || type == typeof(sbyte))
            return 4;
        if (type == typeof(short))
            return 6;
        if (type == typeof(ushort))
            return 5;
        if (type == typeof(int))
            return 11;
        if (type == typeof(uint))
            return 10;
        if (type == typeof(long) || type == typeof(ulong))
            return 20;
        if (type == typeof(decimal))
            return NumericWidth(ordinal, name, column?.NumericPrecision, column?.NumericScale);
        if (type == typeof(float) || type == typeof(double))
            return 32;
        if (type == typeof(DateTime))
            return 26;
        if (type == typeof(DateOnly))
            return 10;
        if (type == typeof(TimeOnly) || type == typeof(TimeSpan))
            return 15;
        if (type == typeof(Guid))
            return 36;
        throw CannotDerive(ordinal, name,
            $"the CLR type '{type.Name}' is not supported by the text transfer format");
    }

    private static int TextWidth(int ordinal, string name, int? columnSize)
    {
        if (columnSize is > BulkInsertData.MaxNVarCharCharacters)
        {
            throw CannotDerive(ordinal, name,
                $"the declared length {columnSize} exceeds the {BulkInsertData.MaxNVarCharCharacters}-character " +
                "streaming limit");
        }
        if (columnSize is > 0)
            return columnSize.Value;
        throw CannotDerive(ordinal, name,
            "the schema does not report a bounded character length");
    }

    private static int NumericWidth(int ordinal, string name, int? precision, int? scale)
    {
        int digits = precision is > 0 ? precision.Value : FallbackNumericWidth - 2;
        int fractional = scale is > 0 ? scale.Value : 0;
        int width = digits + 1 + (fractional > 0 ? 1 : 0);
        if (width > BulkInsertData.MaxNVarCharCharacters)
        {
            throw CannotDerive(ordinal, name,
                $"the numeric precision {digits} exceeds the {BulkInsertData.MaxNVarCharCharacters}-character " +
                "streaming limit");
        }
        return width;
    }

    private static InvalidOperationException CannotDerive(int ordinal, string name, string reason)
        => new(
            $"Cannot derive a streaming column width for column {ordinal + 1} ('{name}'): {reason}. " +
            "Set StreamingColumnWidths explicitly for this column, cast the source column to a bounded " +
            "character type, or use the buffered WriteToServerAsync overload.");
}
