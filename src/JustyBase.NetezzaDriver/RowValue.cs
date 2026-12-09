using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace JustyBase.NetezzaDriver;

/// <summary>Decoded cell value of one result-set column. Exactly one typed field is valid, selected by <see cref="RowValue.typeCode"/>; the others hold defaults. Internal optimisation type shared by the readers' hot paths.</summary>
[StructLayout(LayoutKind.Explicit)]
public struct RowValue
{
    /// <summary>Gets or sets the type code value.</summary>
    [FieldOffset(8)]
    public TypeCodeEx typeCode;
    /// <summary>Gets or sets the bool value value.</summary>
    [FieldOffset(12)]
    public bool boolValue;
    /// <summary>Gets or sets the char value value.</summary>
    [FieldOffset(12)]
    public char charValue;
    /// <summary>Gets or sets the sbyte value value.</summary>
    [FieldOffset(12)]
    public sbyte sbyteValue;
    /// <summary>Gets or sets the byte value value.</summary>
    [FieldOffset(12)]
    public byte byteValue;
    /// <summary>Gets or sets the int16 value value.</summary>
    [FieldOffset(12)]
    public Int16 int16Value;
    /// <summary>Gets or sets the uint16 value value.</summary>
    [FieldOffset(12)]
    public UInt16 uint16Value;
    /// <summary>Gets or sets the uint32 value value.</summary>
    [FieldOffset(12)]
    public UInt32 uint32Value;
    /// <summary>Gets or sets the int32 value value.</summary>
    [FieldOffset(12)]
    public Int32 int32Value;
    /// <summary>Gets or sets the uint64 value value.</summary>
    [FieldOffset(12)]
    public UInt64 uint64Value;
    /// <summary>Gets or sets the int64 value value.</summary>
    [FieldOffset(12)]
    public Int64 int64Value;
    /// <summary>Gets or sets the single value value.</summary>
    [FieldOffset(12)]
    public float singleValue;
    /// <summary>Gets or sets the double value value.</summary>
    [FieldOffset(12)]
    public double doubleValue;
    /// <summary>Gets or sets the decimal value value.</summary>
    [FieldOffset(12)]
    public decimal decimalValue;
    /// <summary>Gets or sets the date time value value.</summary>
    [FieldOffset(12)]
    public DateTime dateTimeValue;
    /// <summary>Gets or sets the time span value value.</summary>
    [FieldOffset(12)]
    public TimeSpan timeSpanValue;
    /// <summary>Gets or sets the string value value.</summary>
    [FieldOffset(0)]
    public string stringValue;
    /// <summary>Gets or sets the object value value.</summary>
    [FieldOffset(0)]
    public object objectValue;

    internal void ResetForReuse() => this = default;

    /// <summary>
    /// Sentinel stored in <see cref="typeCode"/> to mark a column that has not
    /// been decoded yet under <see cref="NzConnection.UseLazyColumnDecoding"/>.
    /// </summary>
    internal const TypeCodeEx NotDecoded = (TypeCodeEx)(-1);

    internal void ResetForLazyDecode()
    {
        this = default;
        typeCode = NotDecoded;
    }

    /// <summary>Returns the boxed value indicated by <see cref="RowValue.typeCode"/> (DBNull.Value for SQL NULL).</summary>
    public readonly object GetValue() => typeCode switch
    {
        TypeCodeEx.Empty or TypeCodeEx.DBNull => DBNull.Value,
        TypeCodeEx.Boolean => boolValue,
        TypeCodeEx.Char => charValue,
        TypeCodeEx.SByte => sbyteValue,
        TypeCodeEx.Byte => byteValue,
        TypeCodeEx.Int16 => int16Value,
        TypeCodeEx.UInt16 => uint16Value,
        TypeCodeEx.UInt32 => uint32Value,
        TypeCodeEx.Int32 => int32Value,
        TypeCodeEx.UInt64 => uint64Value,
        TypeCodeEx.Int64 => int64Value,
        TypeCodeEx.Single => singleValue,
        TypeCodeEx.Double => doubleValue,
        TypeCodeEx.Decimal => decimalValue,
        TypeCodeEx.DateTime => dateTimeValue,
        TypeCodeEx.TimeSpan => timeSpanValue,
        TypeCodeEx.String => stringValue,
        TypeCodeEx.Object => objectValue,
        _ => objectValue,
    };

}

/// <summary>Tag identifying which typed field of <see cref="RowValue"/> is valid. Mirrors <see cref="System.TypeCode"/> and extends it with Empty and DBNull states.</summary>
public enum TypeCodeEx : int
{
    /// <summary>The empty value.</summary>
    Empty = 0,
    /// <summary>The object value.</summary>
    Object = 1,
    /// <summary>The db null value.</summary>
    DBNull = 2,
    /// <summary>The boolean value.</summary>
    Boolean = 3,
    /// <summary>The char value.</summary>
    Char = 4,
    /// <summary>The s byte value.</summary>
    SByte = 5,
    /// <summary>The byte value.</summary>
    Byte = 6,
    /// <summary>The int16 value.</summary>
    Int16 = 7,
    /// <summary>The u int16 value.</summary>
    UInt16 = 8,
    /// <summary>The int32 value.</summary>
    Int32 = 9,
    /// <summary>The u int32 value.</summary>
    UInt32 = 10,
    /// <summary>The int64 value.</summary>
    Int64 = 11,
    /// <summary>The u int64 value.</summary>
    UInt64 = 12,
    /// <summary>The single value.</summary>
    Single = 13,
    /// <summary>The double value.</summary>
    Double = 14,
    /// <summary>The decimal value.</summary>
    Decimal = 15,
    /// <summary>The date time value.</summary>
    DateTime = 16,
    /// <summary>The time span value.</summary>
    TimeSpan = 17,
    /// <summary>The string value.</summary>
    String = 18,
}
