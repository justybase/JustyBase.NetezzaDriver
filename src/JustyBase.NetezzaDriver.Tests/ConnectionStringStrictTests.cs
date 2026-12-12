using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Strict connection-string validation (unknown keys, conflicting aliases,
/// out-of-range values are refused before any network I/O), TCP keepalive
/// options, the Latin-9 encoding option, and JSON text decoding.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectionStringStrictTests
{
    private const string BaseConnectionString = "Host=nz.example;Database=JUST_DATA;User=admin;Password=secret";

    [Fact]
    public void UnknownNearMissKey_IsRejectedWithSuggestionAndWithoutValue()
    {
        var error = Assert.Throws<NetezzaException>(() => new NzConnection(
            $"{BaseConnectionString};SecurtyLevel=topsecretvalue"));

        Assert.Contains("Unknown connection string key 'SecurtyLevel'", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SecurityLevel", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecretvalue", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownFarKey_IsRejected()
    {
        var error = Assert.Throws<NetezzaException>(() => new NzConnection(
            $"{BaseConnectionString};Frobnicate=1"));

        Assert.Contains("Unknown connection string key", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Host=other.example;Server=nz.example;Database=JUST_DATA;User=admin;Password=secret", "Host", "Server")]
    [InlineData("Host=nz.example;Database=JUST_DATA;User=other;Username=admin;Password=secret", "User", "Username")]
    [InlineData("Host=nz.example;Database=JUST_DATA;User=admin;Password=other;Pwd=secret", "Password", "Pwd")]
    public void ConflictingAliasValues_AreRejected(string cs, string first, string second)
    {
        var error = Assert.Throws<NetezzaException>(() => new NzConnection(cs));
        Assert.Contains(first, error.Message, StringComparison.Ordinal);
        Assert.Contains(second, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EqualAliasValues_AreAccepted()
    {
        using var connection = new NzConnection(
            "Host=nz.example;Server=nz.example;Database=JUST_DATA;User=admin;Username=admin;Password=secret;Pwd=secret");
        Assert.Equal("nz.example", connection.DataSource);
    }

    [Theory]
    [InlineData("BulkInsert=maybe")]
    [InlineData("Pooling=perhaps")]
    [InlineData("MaxPoolSize=0")]
    [InlineData("MinPoolSize=-1")]
    [InlineData("ConnectionIdleTimeout=-5")]
    [InlineData("TcpKeepAliveIdle=0")]
    [InlineData("TcpKeepAliveInterval=-1")]
    [InlineData("TcpKeepAliveCount=0")]
    [InlineData("TcpKeepAlive=forever")]
    [InlineData("Port=0")]
    [InlineData("Port=65536")]
    [InlineData("Timeout=-1")]
    public void InvalidKnownKeyValues_AreRejected(string option)
    {
        Assert.Throws<NetezzaException>(() => new NzConnection($"{BaseConnectionString};{option}"));
    }

    [Fact]
    public void TcpKeepAlive_DefaultsAndRoundTrip()
    {
        using var defaults = new NzConnection(BaseConnectionString);
        Assert.True(defaults.TcpKeepAliveEnabled);
        Assert.Equal(60, defaults.TcpKeepAliveIdleSeconds);
        Assert.Equal(15, defaults.TcpKeepAliveIntervalSeconds);
        Assert.Equal(4, defaults.TcpKeepAliveCount);

        using var configured = new NzConnection(
            $"{BaseConnectionString};TcpKeepalive=false;TcpKeepaliveIdle=30;TcpKeepaliveInterval=5;TcpKeepaliveCount=9");
        Assert.False(configured.TcpKeepAliveEnabled);
        Assert.Equal(30, configured.TcpKeepAliveIdleSeconds);
        Assert.Equal(5, configured.TcpKeepAliveIntervalSeconds);
        Assert.Equal(9, configured.TcpKeepAliveCount);

        using var reparsed = new NzConnection(configured.ConnectionString);
        Assert.False(reparsed.TcpKeepAliveEnabled);
        Assert.Equal(30, reparsed.TcpKeepAliveIdleSeconds);
        Assert.Equal(9, reparsed.TcpKeepAliveCount);

        var builder = new NzConnectionStringBuilder { TcpKeepAlive = false, TcpKeepAliveIdle = 45 };
        Assert.Contains("TcpKeepAliveIdle=45", builder.SafeConnectionString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("latin9", CharEncoding.Latin9)]
    [InlineData("latin-9", CharEncoding.Latin9)]
    [InlineData("iso-8859-15", CharEncoding.Latin9)]
    [InlineData("ISO8859-15", CharEncoding.Latin9)]
    public void Latin9Spellings_Parse(string value, CharEncoding expected)
    {
        using var connection = new NzConnection($"{BaseConnectionString};CharVarcharEncoding={value}");
        Assert.Equal(expected, connection.CharVarcharEncoding);

        using var reparsed = new NzConnection(connection.ConnectionString);
        Assert.Equal(expected, reparsed.CharVarcharEncoding);
    }

    [Fact]
    public void Latin9Encoding_DiffersFromLatin1AtEuroAndLigatures()
    {
        var latin9 = NzOptionParser.ToEncoding(CharEncoding.Latin9);
        Assert.Equal("€", latin9.GetString(new byte[] { 0xA4 }));
        Assert.Equal("ŒœŸŠšŽž", latin9.GetString(new byte[] { 0xBC, 0xBD, 0xBE, 0xA6, 0xA8, 0xB4, 0xB8 }));
        Assert.Equal(new byte[] { 0xA4 }, latin9.GetBytes("€"));
        Assert.Equal(new byte[] { 0xBC }, latin9.GetBytes("Œ"));

        // Other bytes keep their Latin-1 identity.
        Assert.Equal("ó", latin9.GetString(new byte[] { 0xF3 }));
    }

    [Fact]
    public void JsonDecode_PrefersUtf8AndFallsBackToLatin9()
    {
        string utf = "{\"name\":\"zażółć €\"}";
        Assert.Equal(utf, NzConnectionHelpers.DecodeJsonText(Encoding.UTF8.GetBytes(utf)));

        // A lone 0xA4 (euro in Latin-9) is not valid UTF-8, so the value
        // decodes as Latin-9.
        byte[] latin9 = [0x7B, 0x22, 0x61, 0x22, 0x3A, 0x22, 0xA4, 0x22, 0x7D];
        Assert.Equal("{\"a\":\"\u20AC\"}", NzConnectionHelpers.DecodeJsonText(latin9));
    }
}
