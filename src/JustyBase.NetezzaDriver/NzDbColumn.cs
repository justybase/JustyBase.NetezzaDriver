using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>Column metadata for one result-set column, extended with Netezza-specific provider type information.</summary>
public sealed class NzDbColumn : DbColumn
{
    /// <summary>Gets the Netezza provider type oid of the column (see the NzType* constants on <see cref="NzConnection"/>).</summary>
    public int ProviderType { get; internal set; }
    /// <summary>Gets the server-supplied type modifier of the column (e.g. VARCHAR length code, or -1 when not applicable).</summary>
    public int TypeModifier { get; internal set; }
    /// <summary>Gets the declared type name of the column (e.g. VARCHAR(32)), or null when unknown.</summary>
    public string? DeclaredTypeName { get; internal set; }

    internal NzDbColumn(
        string columnName,
        int? columnOrdinal,
        int providerType,
        int typeModifier,
        Type dataType,
        string? dataTypeName,
        int? columnSize,
        int? numericPrecision,
        int? numericScale,
        bool? allowDBNull,
        string? baseColumnName,
        string? baseServerName,
        string? declaredTypeName)
    {
        ColumnName = columnName;
        ColumnOrdinal = columnOrdinal;
        ProviderType = providerType;
        TypeModifier = typeModifier;
        DataType = dataType;
        DataTypeName = dataTypeName ?? dataType.Name;
        ColumnSize = columnSize;
        NumericPrecision = numericPrecision;
        NumericScale = numericScale;
        AllowDBNull = allowDBNull;
        BaseColumnName = baseColumnName;
        BaseServerName = baseServerName;
        DeclaredTypeName = declaredTypeName;
        IsAutoIncrement = false;
        IsIdentity = false;
        IsLong = false;
        IsReadOnly = false;
        IsUnique = false;
    }
}
