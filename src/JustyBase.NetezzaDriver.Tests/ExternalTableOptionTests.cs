namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Option surface of the external-table transfer kill switch: default,
/// parsing, builder and safe strings, pool key, and bulk-copy fallback.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ExternalTableOptionTests
{
    private const string BaseConnectionString =
        "Host=nz.example;Database=JUST_DATA;User=admin;Password=secret";

    [Fact]
    public void DefaultsToEnabledAndLeavesBulkInsertEnabled()
    {
        using var connection = new NzConnection(BaseConnectionString);
        var builder = new NzConnectionStringBuilder();

        Assert.True(connection.ExternalTableTransfersConfigured);
        Assert.True(connection.BulkInsertEnabled);
        Assert.True(builder.ExternalTableTransfers);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("off")]
    public void KillSwitch_AcceptsFalseSpellings(string value)
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};ExternalTableTransfers={value}");

        Assert.False(connection.ExternalTableTransfersConfigured);
        Assert.False(connection.BulkInsertEnabled);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("on")]
    public void KillSwitch_AcceptsTrueSpellings(string value)
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};ExternalTableTransfers={value}");

        Assert.True(connection.ExternalTableTransfersConfigured);
        Assert.True(connection.BulkInsertEnabled);
    }

    [Theory]
    [InlineData("sometimes")]
    [InlineData("2")]
    public void KillSwitch_RejectsInvalidValues(string value)
    {
        var error = Assert.Throws<NetezzaException>(
            () => new NzConnection($"{BaseConnectionString};ExternalTableTransfers={value}"));

        Assert.Contains("ExternalTableTransfers", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KillSwitch_RoundTripsThroughBuilderAndSafeString()
    {
        var builder = new NzConnectionStringBuilder
        {
            Host = "nz.example",
            Database = "JUST_DATA",
            UserName = "admin",
            Password = "secret",
            ExternalTableTransfers = false,
        };

        Assert.Contains("ExternalTableTransfers=False", builder.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("ExternalTableTransfers=False", builder.SafeConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", builder.SafeConnectionString, StringComparison.Ordinal);

        using var connection = new NzConnection(builder.ConnectionString);
        Assert.False(connection.ExternalTableTransfersConfigured);
        Assert.Contains("ExternalTableTransfers=False", connection.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("ExternalTableTransfers=False", connection.SafeConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", connection.SafeConnectionString, StringComparison.Ordinal);

        using var reparsed = new NzConnection(connection.ConnectionString);
        Assert.False(reparsed.ExternalTableTransfersConfigured);
    }

    [Fact]
    public void KillSwitch_LowercaseKey_IsAccepted()
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};externaltabletransfers=false");

        Assert.False(connection.ExternalTableTransfersConfigured);
    }

    [Fact]
    public void KillSwitch_IsIncludedInConnectionStringForPoolKeyIsolation()
    {
        using var enabled = new NzConnection(
            $"{BaseConnectionString};Pooling=true;MaxPoolSize=1");
        using var disabled = new NzConnection(
            $"{BaseConnectionString};Pooling=true;MaxPoolSize=1;ExternalTableTransfers=false");

        Assert.NotEqual(enabled.ConnectionString, disabled.ConnectionString);
        Assert.Contains("ExternalTableTransfers=True", enabled.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("ExternalTableTransfers=False", disabled.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void HonorDeclaredExternalPaths_DefaultsToFalse()
    {
        using var connection = new NzConnection(BaseConnectionString);
        var builder = new NzConnectionStringBuilder();

        Assert.False(connection.HonorDeclaredExternalPathsConfigured);
        Assert.False(builder.HonorDeclaredExternalPaths);
        Assert.Contains("HonorDeclaredExternalPaths=False", connection.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("HonorDeclaredExternalPaths=False", connection.SafeConnectionString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("on")]
    public void HonorDeclaredExternalPaths_AcceptsTrueSpellings(string value)
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};HonorDeclaredExternalPaths={value}");

        Assert.True(connection.HonorDeclaredExternalPathsConfigured);
        Assert.True(connection.ExternalTableTransfersConfigured);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("off")]
    public void HonorDeclaredExternalPaths_AcceptsFalseSpellings(string value)
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};HonorDeclaredExternalPaths={value}");

        Assert.False(connection.HonorDeclaredExternalPathsConfigured);
    }

    [Theory]
    [InlineData("sometimes")]
    [InlineData("2")]
    public void HonorDeclaredExternalPaths_RejectsInvalidValues(string value)
    {
        var error = Assert.Throws<NetezzaException>(
            () => new NzConnection($"{BaseConnectionString};HonorDeclaredExternalPaths={value}"));

        Assert.Contains("HonorDeclaredExternalPaths", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HonorDeclaredExternalPaths_RoundTripsThroughBuilderAndSafeString()
    {
        var builder = new NzConnectionStringBuilder
        {
            Host = "nz.example",
            Database = "JUST_DATA",
            UserName = "admin",
            Password = "secret",
            HonorDeclaredExternalPaths = true,
        };

        Assert.True(builder.HonorDeclaredExternalPaths);
        Assert.Contains("HonorDeclaredExternalPaths=True", builder.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("HonorDeclaredExternalPaths=True", builder.SafeConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", builder.SafeConnectionString, StringComparison.Ordinal);

        using var connection = new NzConnection(builder.ConnectionString);
        Assert.True(connection.HonorDeclaredExternalPathsConfigured);
        Assert.Contains("HonorDeclaredExternalPaths=True", connection.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("HonorDeclaredExternalPaths=True", connection.SafeConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", connection.SafeConnectionString, StringComparison.Ordinal);

        using var reparsed = new NzConnection(connection.ConnectionString);
        Assert.True(reparsed.HonorDeclaredExternalPathsConfigured);
    }

    [Fact]
    public void HonorDeclaredExternalPaths_LowercaseKey_IsAccepted()
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};honordeclaredexternalpaths=true");

        Assert.True(connection.HonorDeclaredExternalPathsConfigured);
    }

    [Fact]
    public void HonorDeclaredExternalPaths_IsIncludedInConnectionStringForPoolKeyIsolation()
    {
        using var secure = new NzConnection(
            $"{BaseConnectionString};Pooling=true;MaxPoolSize=1");
        using var compatibility = new NzConnection(
            $"{BaseConnectionString};Pooling=true;MaxPoolSize=1;HonorDeclaredExternalPaths=true");

        Assert.NotEqual(secure.ConnectionString, compatibility.ConnectionString);
        Assert.Contains("HonorDeclaredExternalPaths=False", secure.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("HonorDeclaredExternalPaths=True", compatibility.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void HonorDeclaredExternalPaths_DoesNotOverrideKillSwitch()
    {
        using var connection = new NzConnection(
            $"{BaseConnectionString};HonorDeclaredExternalPaths=true;ExternalTableTransfers=false");

        Assert.True(connection.HonorDeclaredExternalPathsConfigured);
        Assert.False(connection.ExternalTableTransfersConfigured);
        Assert.False(connection.BulkInsertEnabled);
    }
}
