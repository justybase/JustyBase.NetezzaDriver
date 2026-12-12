using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;

namespace JustyBase.NetezzaDriver;

/// <summary>A named or positional query parameter. Values are rendered as escaped SQL literals before execution.</summary>
public sealed class NzParameter : DbParameter
{
    private string? _parameterName;
    private object? _value;
    private DbType _dbType = DbType.Object;
    private ParameterDirection _direction = ParameterDirection.Input;
    private int _size;
    private bool _nullable;
    private bool _isPositional;
    private byte _precision;
    private byte _scale;
    private bool _sourceColumnNullMapping;
    private string? _sourceColumn;
    private DataRowVersion _sourceVersion = DataRowVersion.Current;

    /// <summary>Creates an unnamed parameter.</summary>
    public NzParameter() { }

    /// <summary>Creates a named parameter with the given value; the <see cref="DbType"/> is inferred from it.</summary>
    public NzParameter(string? name, object? value)
    {
        _parameterName = name;
        _value = value;
        if (value is not null && value is not DBNull)
        {
            _dbType = ValueToDbType(value);
        }
    }

    /// <summary>Creates a named parameter with an explicit <see cref="DbType"/>.</summary>
    public NzParameter(string? name, DbType dbType)
    {
        _parameterName = name;
        _dbType = dbType;
    }

    /// <summary>Gets or sets whether this parameter binds to a positional <c>?</c> placeholder instead of by name.</summary>
    public bool IsPositional
    {
        get => _isPositional;
        set => _isPositional = value;
    }

    internal string? ResolvedName
    {
        get
        {
            if (_parameterName is null) return null;
            if (_parameterName.Length > 0 && (_parameterName[0] == ':' || _parameterName[0] == '@'))
                return _parameterName[1..];
            return _parameterName;
        }
    }

    internal ReadOnlySpan<char> GetResolvedNameSpan()
    {
        var name = _parameterName;
        if (string.IsNullOrEmpty(name))
            return ReadOnlySpan<char>.Empty;
        if (name[0] == ':' || name[0] == '@')
            return name.AsSpan(1);
        return name.AsSpan();
    }

    /// <inheritdoc/>
    [AllowNull]
    public override string ParameterName
    {
        get => _parameterName ?? string.Empty;
        set => _parameterName = value;
    }

    /// <inheritdoc/>
    public override object? Value
    {
        get => _value;
        set
        {
            _value = value;
            if (value is not null && value is not DBNull)
                _dbType = ValueToDbType(value);
        }
    }

    /// <inheritdoc/>
    public override DbType DbType
    {
        get => _dbType;
        set => _dbType = value;
    }

    /// <inheritdoc/>
    public override ParameterDirection Direction
    {
        get => _direction;
        set
        {
            if (value != ParameterDirection.Input)
                throw new NotSupportedException("Only Input direction is supported.");
            _direction = value;
        }
    }

    /// <inheritdoc/>
    public override int Size
    {
        get => _size;
        set => _size = value;
    }

    /// <inheritdoc/>
    public override bool IsNullable
    {
        get => _nullable;
        set => _nullable = value;
    }

    /// <inheritdoc/>
    public override byte Precision
    {
        get => _precision;
        set => _precision = value;
    }

    /// <inheritdoc/>
    public override byte Scale
    {
        get => _scale;
        set => _scale = value;
    }

    /// <inheritdoc/>
    [AllowNull]
    public override string SourceColumn
    {
        get => _sourceColumn ?? string.Empty;
        set => _sourceColumn = value;
    }

    /// <inheritdoc/>
    public override bool SourceColumnNullMapping
    {
        get => _sourceColumnNullMapping;
        set => _sourceColumnNullMapping = value;
    }

    /// <inheritdoc/>
    public override DataRowVersion SourceVersion
    {
        get => _sourceVersion;
        set => _sourceVersion = value;
    }

    /// <inheritdoc/>
    public override void ResetDbType()
    {
        _dbType = DbType.Object;
    }

    internal string ToSqlLiteral()
    {
        return ValueToSqlLiteral(_value);
    }

    internal void AppendSqlLiteral(ref ValueStringBuilder sb)
    {
        var value = _value;
        if (value is null || value is DBNull)
        {
            sb.Append("NULL");
            return;
        }

        AppendSqlLiteral(value, ref sb);
    }

    private static void AppendSqlLiteral(object value, ref ValueStringBuilder sb)
    {
        switch (value)
        {
            case bool b:
                sb.Append(b ? "TRUE" : "FALSE");
                return;
            case int i:
                AppendFormattable(ref sb, i);
                return;
            case long l:
                AppendFormattable(ref sb, l);
                return;
            case short s:
                AppendFormattable(ref sb, s);
                return;
            case byte bt:
                AppendFormattable(ref sb, bt);
                return;
            case sbyte sbv:
                AppendFormattable(ref sb, sbv);
                return;
            case ushort us:
                AppendFormattable(ref sb, us);
                return;
            case uint ui:
                AppendFormattable(ref sb, ui);
                return;
            case ulong ul:
                AppendFormattable(ref sb, ul);
                return;
            case BigInteger bi:
                AppendFormattable(ref sb, bi);
                return;
            case SqlDecimal sd:
                if (sd.IsNull)
                    sb.Append("NULL");
                else
                    // SqlDecimal's parameterless ToString is culture-invariant
                    // (the type exposes no IFormatProvider overload on .NET).
                    sb.Append(sd.ToString());
                return;
            case string str:
                AppendStringLiteral(ref sb, str);
                return;
            case char c:
                AppendCharLiteral(ref sb, c);
                return;
            case byte[] bytes:
                sb.Append("x'");
                AppendHex(ref sb, bytes);
                sb.Append('\'');
                return;
            case float f:
                AppendFormattable(ref sb, f, "G");
                return;
            case double d:
                AppendFormattable(ref sb, d, "G");
                return;
            case decimal m:
                AppendFormattable(ref sb, m);
                return;
            case DateTime dt:
                AppendQuoted(ref sb, dt, "yyyy-MM-dd HH:mm:ss.ffffff");
                return;
            case DateTimeOffset dto:
                // NPS TIMESTAMP has no time zone; silently dropping a non-zero
                // offset would store a different instant than the caller holds.
                if (dto.Offset != TimeSpan.Zero)
                {
                    throw new NotSupportedException(
                        "A DateTimeOffset parameter with a non-zero offset cannot be bound to a Netezza TIMESTAMP (which has no time zone). " +
                        "Bind dto.UtcDateTime instead.");
                }
                AppendQuoted(ref sb, dto.UtcDateTime, "yyyy-MM-dd HH:mm:ss.ffffff");
                return;
            case DateOnly d:
                AppendQuoted(ref sb, d, "yyyy-MM-dd");
                return;
            case TimeOnly t:
                AppendQuotedTimeOnly(ref sb, t);
                return;
            case TimeSpan ts:
                AppendQuotedTimeSpan(ref sb, ts);
                return;
            case Guid g:
                AppendQuoted(ref sb, g, "D");
                return;
            case Enum e:
                AppendEnum(ref sb, e);
                return;
            default:
                throw new NotSupportedException(
                    $"Parameter value of type '{value.GetType().FullName}' cannot be converted to a SQL literal. " +
                    "Convert the value explicitly (for example to string, a numeric type or byte[]) before binding it.");
        }
    }

    private static void AppendEnum(ref ValueStringBuilder sb, Enum value)
    {
        // Bind the underlying number, invariant-culture, never the member name
        // or a culture-sensitive ToString().
        if (Enum.GetUnderlyingType(value.GetType()) == typeof(ulong))
            AppendFormattable(ref sb, Convert.ToUInt64(value, CultureInfo.InvariantCulture));
        else
            AppendFormattable(ref sb, Convert.ToInt64(value, CultureInfo.InvariantCulture));
    }

    private static void AppendQuotedTimeOnly(ref ValueStringBuilder sb, TimeOnly value)
    {
        sb.Append('\'');
        AppendFormattable(ref sb, value, "HH:mm:ss");
        AppendFraction(ref sb, value.Ticks % TimeSpan.TicksPerSecond);
        sb.Append('\'');
    }

    private static void AppendQuotedTimeSpan(ref ValueStringBuilder sb, TimeSpan value)
    {
        sb.Append('\'');
        var ts = value;
        if (ts < TimeSpan.Zero)
        {
            sb.Append('-');
            ts = ts.Duration();
        }

        if (ts.Days != 0)
        {
            AppendFormattable(ref sb, ts.Days);
            sb.Append('.');
        }

        // Hours here are the 0-23 component of the remaining duration; the
        // day component above carries whole days, and the sign fen above
        // carries negativity, so no information is lost.
        AppendFormattable(ref sb, ts.Hours, "00");
        sb.Append(':');
        AppendFormattable(ref sb, ts.Minutes, "00");
        sb.Append(':');
        AppendFormattable(ref sb, ts.Seconds, "00");
        AppendFraction(ref sb, ts.Ticks % TimeSpan.TicksPerSecond);
        sb.Append('\'');
    }

    // Appends ".fffffff" with trailing zeros trimmed; appends nothing when
    // the fraction is zero, preserving the historical 'hh:mm:ss' shape for
    // whole-second values.
    private static void AppendFraction(ref ValueStringBuilder sb, long fractionTicks)
    {
        if (fractionTicks == 0)
            return;

        Span<char> digits = stackalloc char[7];
        long remaining = fractionTicks;
        for (int i = 6; i >= 0; i--)
        {
            digits[i] = (char)('0' + (int)(remaining % 10));
            remaining /= 10;
        }

        int length = 7;
        while (length > 0 && digits[length - 1] == '0')
            length--;

        sb.Append('.');
        sb.Append(digits[..length]);
    }

    /// <summary>
    /// Formats a value directly into a stack buffer and appends the resulting
    /// characters, avoiding the intermediate <c>string</c> of <c>ToString()</c>.
    /// </summary>
    private static void AppendFormattable<T>(ref ValueStringBuilder sb, T value, ReadOnlySpan<char> format = default)
        where T : ISpanFormattable
    {
        Span<char> buffer = stackalloc char[128];
        if (value.TryFormat(buffer, out int written, format, CultureInfo.InvariantCulture))
        {
            sb.Append(buffer[..written]);
        }
        else
        {
            sb.Append(value.ToString(format.IsEmpty ? null : format.ToString(), CultureInfo.InvariantCulture));
        }
    }

    private static void AppendQuoted<T>(ref ValueStringBuilder sb, T value, ReadOnlySpan<char> format)
        where T : ISpanFormattable
    {
        sb.Append('\'');
        AppendFormattable(ref sb, value, format);
        sb.Append('\'');
    }

    private static void AppendHex(ref ValueStringBuilder sb, ReadOnlySpan<byte> bytes)
    {
        const string hex = "0123456789abcdef";
        Span<char> pair = stackalloc char[2];
        foreach (byte b in bytes)
        {
            pair[0] = hex[b >> 4];
            pair[1] = hex[b & 0x0F];
            sb.Append(pair);
        }
    }

    private static void AppendCharLiteral(ref ValueStringBuilder sb, char c)
    {
        sb.Append('\'');
        if (c == '\'')
            sb.Append("''");
        else
            sb.Append(c);
        sb.Append('\'');
    }

    private static void AppendStringLiteral(ref ValueStringBuilder sb, string s)
    {
        sb.Append('\'');
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\'')
            {
                sb.Append(s.AsSpan(start, i - start));
                sb.Append("''");
                start = i + 1;
            }
        }
        sb.Append(s.AsSpan(start));
        sb.Append('\'');
    }

    internal static string ValueToSqlLiteral(object? value)
    {
        if (value is null || value is DBNull)
            return "NULL";

        // Single rendering path for command parameters, bulk-copy fallback
        // inserts and catalog literals: the interpolated-string form this
        // replaced formatted dates in the thread culture and silently
        // dropped TimeOnly/TimeSpan fractions, days and signs.
        var sb = new ValueStringBuilder();
        try
        {
            AppendSqlLiteral(value, ref sb);
            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    internal static string FormatStringLiteral(string s)
    {
        return "'" + s.Replace("'", "''") + "'";
    }

    internal static DbType ValueToDbType(object value)
    {
        return value switch
        {
            bool => DbType.Boolean,
            int => DbType.Int32,
            long => DbType.Int64,
            short => DbType.Int16,
            byte => DbType.Byte,
            sbyte => DbType.SByte,
            ushort => DbType.UInt16,
            uint => DbType.UInt32,
            ulong => DbType.UInt64,
            float => DbType.Single,
            double => DbType.Double,
            decimal => DbType.Decimal,
            string => DbType.String,
            DateTime => DbType.DateTime,
            DateOnly => DbType.Date,
            TimeOnly => DbType.Time,
            TimeSpan => DbType.Time,
            byte[] => DbType.Binary,
            Guid => DbType.Guid,
            char => DbType.StringFixedLength,
            DateTimeOffset => DbType.DateTimeOffset,
            SqlDecimal => DbType.Decimal,
            BigInteger => DbType.Object,
            Enum e => Enum.GetUnderlyingType(e.GetType()) switch
            {
                Type t when t == typeof(byte) => DbType.Byte,
                Type t when t == typeof(sbyte) => DbType.SByte,
                Type t when t == typeof(short) => DbType.Int16,
                Type t when t == typeof(ushort) => DbType.UInt16,
                Type t when t == typeof(int) => DbType.Int32,
                Type t when t == typeof(uint) => DbType.UInt32,
                Type t when t == typeof(long) => DbType.Int64,
                Type t when t == typeof(ulong) => DbType.UInt64,
                _ => DbType.Object,
            },
            _ => DbType.Object
        };
    }
}
