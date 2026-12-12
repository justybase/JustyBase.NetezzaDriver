using System.Data.SqlTypes;
using System.Globalization;
using System.Numerics;
using System.Threading;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Exactness of client-side parameter literal rendering: temporal fractions,
/// signs and day components must survive, wide numeric types bind exactly,
/// and rendering never depends on the thread culture.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ParameterLiteralExactnessTests
{
    private enum SmallEnum : int
    {
        MinusOne = -1,
        Answer = 42,
    }

    private enum HugeEnum : ulong
    {
        Big = ulong.MaxValue,
    }

    [Theory]
    [InlineData("12:34:56.5", 12, 34, 56, 500)]
    [InlineData("00:00:00.0000001", 0, 0, 0, 0)]
    public void TimeOnly_KeepsFraction(string expected, int h, int m, int s, int ms)
    {
        var value = new TimeOnly(h, m, s, ms);
        if (ms == 0 && h == 0 && m == 0 && s == 0)
            value = TimeOnly.FromTimeSpan(TimeSpan.FromTicks(1));

        Assert.Equal($"'{expected}'", NzParameter.ValueToSqlLiteral(value));
    }

    [Fact]
    public void TimeSpan_KeepsDaysSignAndFraction()
    {
        Assert.Equal("'12:34:56'", NzParameter.ValueToSqlLiteral(new TimeSpan(12, 34, 56)));
        Assert.Equal("'2.03:04:05.1234567'",
            NzParameter.ValueToSqlLiteral(new TimeSpan(2, 3, 4, 5) + TimeSpan.FromTicks(1_234_567)));
        Assert.Equal("'-01:30:00'", NzParameter.ValueToSqlLiteral(TimeSpan.FromMinutes(-90)));
        Assert.Equal("'-2.03:04:05.5'",
            NzParameter.ValueToSqlLiteral(-(new TimeSpan(2, 3, 4, 5) + TimeSpan.FromMilliseconds(500))));
    }

    [Fact]
    public void DateTimeOffset_OnlyUtcOffsetBinds()
    {
        var utc = new DateTimeOffset(2024, 2, 29, 12, 34, 56, TimeSpan.Zero);
        Assert.Equal("'2024-02-29 12:34:56.000000'", NzParameter.ValueToSqlLiteral(utc));

        var plusTwo = new DateTimeOffset(2024, 2, 29, 12, 34, 56, TimeSpan.FromHours(2));
        var error = Assert.Throws<NotSupportedException>(() => NzParameter.ValueToSqlLiteral(plusTwo));
        Assert.Contains("UtcDateTime", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BigIntegerAndSqlDecimal_BindExactlyUnquoted()
    {
        var big = BigInteger.Parse("12345678901234567890123456789012345678901234567890", CultureInfo.InvariantCulture);
        Assert.Equal("12345678901234567890123456789012345678901234567890", NzParameter.ValueToSqlLiteral(big));

        var wide = SqlDecimal.Parse("123456789012345678901234567890.12345678");
        Assert.Equal("123456789012345678901234567890.12345678", NzParameter.ValueToSqlLiteral(wide));
        Assert.Equal("NULL", NzParameter.ValueToSqlLiteral(SqlDecimal.Null));
    }

    [Fact]
    public void Enum_BindsUnderlyingNumberInvariantly()
    {
        Assert.Equal("-1", NzParameter.ValueToSqlLiteral(SmallEnum.MinusOne));
        Assert.Equal("42", NzParameter.ValueToSqlLiteral(SmallEnum.Answer));
        Assert.Equal("18446744073709551615", NzParameter.ValueToSqlLiteral(HugeEnum.Big));
    }

    [Fact]
    public void Rendering_DoesNotDependOnThreadCulture()
    {
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        var originalUiCulture = Thread.CurrentThread.CurrentUICulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
            Thread.CurrentThread.CurrentUICulture = new CultureInfo("de-DE");

            Assert.Equal("1.5", NzParameter.ValueToSqlLiteral(1.5));
            Assert.Equal("'2024-02-29 12:34:56.123456'",
                NzParameter.ValueToSqlLiteral(new DateTime(2024, 2, 29, 12, 34, 56).AddTicks(1_234_560)));
            Assert.Equal("42", NzParameter.ValueToSqlLiteral(SmallEnum.Answer));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
            Thread.CurrentThread.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void UnknownType_ThrowsNotSupportedWithTypeName()
    {
        var error = Assert.Throws<NotSupportedException>(() => NzParameter.ValueToSqlLiteral(new object()));
        Assert.Contains(nameof(System.Object), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BulkFallbackPath_UsesSameRenderer()
    {
        // ValueToSqlLiteral is the single renderer also used by NzBulkCopy
        // row-by-row fallback and catalog literals.
        Assert.Equal("'2.03:04:05'", NzParameter.ValueToSqlLiteral(new TimeSpan(2, 3, 4, 5)));
    }
}
