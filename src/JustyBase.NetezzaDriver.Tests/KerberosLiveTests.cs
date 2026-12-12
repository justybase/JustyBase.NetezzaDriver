namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Live Kerberos exchange against a Kerberos-enabled appliance. Requires a
/// Kerberos FQDN as Host (an IP literal cannot carry the service principal
/// "netezza/&lt;fqdn&gt;"), a database user, and either an ambient ticket
/// (kinit on Linux/macOS, domain logon on Windows) or an explicit principal
/// via NZ_KRB_USER/NZ_KRB_PASSWORD/NZ_KRB_DOMAIN. Skipped loudly when
/// NZ_KRB_HOST is not set.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KerberosLiveTests
{
    [Fact]
    public void Kerberos_StrictExchange_AuthenticatesMutually()
    {
        string? host = Environment.GetEnvironmentVariable("NZ_KRB_HOST");
        if (string.IsNullOrEmpty(host))
        {
            throw new InvalidOperationException(
                "Set NZ_KRB_HOST to the Kerberos-enabled appliance FQDN to run the live Kerberos test.");
        }

        string database = Environment.GetEnvironmentVariable("NZ_KRB_DB") ?? Config.DbName;
        string user = Environment.GetEnvironmentVariable("NZ_KRB_USER") ?? Config.UserName;
        string? krbPassword = Environment.GetEnvironmentVariable("NZ_KRB_PASSWORD");
        string? krbDomain = Environment.GetEnvironmentVariable("NZ_KRB_DOMAIN");

        var builder = new NzConnectionStringBuilder
        {
            Host = host,
            Database = database,
            UserName = user,
            Kerberos = true,
            SslMode = SslMode.Disable,
        };
        if (!string.IsNullOrEmpty(krbPassword))
            builder.KerberosPassword = krbPassword;
        if (!string.IsNullOrEmpty(krbDomain))
            builder.KerberosDomain = krbDomain;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NZ_KRB_USERNAME")))
            builder.KerberosUsername = Environment.GetEnvironmentVariable("NZ_KRB_USERNAME")!;

        using var connection = new NzConnection(builder.ConnectionString);
        connection.Open();
        try
        {
            Assert.True(connection.LastKerberosAuthCode is 2 or 7,
                $"expected a Kerberos auth code, got {connection.LastKerberosAuthCode}");
            using var command = connection.CreateCommand("SELECT CURRENT_USER");
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.False(string.IsNullOrWhiteSpace(reader.GetString(0)));
        }
        finally
        {
            connection.Close();
        }
    }
}
