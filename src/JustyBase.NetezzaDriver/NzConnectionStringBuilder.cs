using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Builds and parses Netezza connection strings. Derives from
/// <see cref="DbConnectionStringBuilder"/> so the standard ADO.NET surface
/// (indexer, <see cref="DbConnectionStringBuilder.TryGetValue"/>,
/// <see cref="DbConnectionStringBuilder.Remove"/>, quoting and
/// <see cref="DbProviderFactory.CreateConnectionStringBuilder"/>) works as
/// expected.
/// </summary>
public sealed class NzConnectionStringBuilder : DbConnectionStringBuilder
{
    internal const string RedactedPassword = "********";

    private static readonly string[] UserKeys = ["User", "Username"];
    private static readonly string[] PasswordKeys = ["Password", "Pwd"];
    private static readonly string[] HostKeys = ["Host", "Server"];

    /// <summary>
    /// Creates a builder populated with the driver defaults (port 5480,
    /// pooling sizes, validation interval and so on).
    /// </summary>
    public NzConnectionStringBuilder()
    {
        Host = string.Empty;
        Database = string.Empty;
        UserName = string.Empty;
        Password = string.Empty;
        Port = 5480;
        Timeout = 0;
        Pooling = true;
        PoolTimeout = DefaultPoolTimeoutSeconds;
        MinPoolSize = 0;
        MaxPoolSize = 10;
        ConnectionIdleTimeout = 30;
        ConnectionLifetime = 0;
        BulkInsert = true;
        ConnectionValidationInterval = DefaultConnectionValidationInterval;
        SendClientOsUser = true;
        TcpKeepAlive = true;
        TcpKeepAliveIdle = DefaultTcpKeepAliveIdleSeconds;
        TcpKeepAliveInterval = DefaultTcpKeepAliveIntervalSeconds;
        TcpKeepAliveCount = DefaultTcpKeepAliveCount;
    }

    /// <summary>
    /// Parses an existing connection string. Legacy <c>{value}</c> quoting is
    /// still accepted, in addition to the standard double-quote escaping
    /// performed by <see cref="DbConnectionStringBuilder"/>.
    /// </summary>
    public NzConnectionStringBuilder(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ConnectionString = NormalizeLegacyBraces(connectionString);
    }

    /// <summary>Gets or sets the appliance host name or IP address.</summary>
    public string Host
    {
        get => GetString(HostKeys, string.Empty);
        set => this["Host"] = value;
    }

    /// <summary>Gets or sets the initial database.</summary>
    public string Database
    {
        get => GetString("Database", string.Empty);
        set => this["Database"] = value;
    }

    /// <summary>Gets or sets the login user name (the <c>User</c> key).</summary>
    public string UserName
    {
        get => GetString(UserKeys, string.Empty);
        set => this["User"] = value;
    }

    /// <summary>Gets or sets the login password. Redact it before logging (see <see cref="SafeConnectionString"/>).</summary>
    public string Password
    {
        get => GetString(PasswordKeys, string.Empty);
        set => this["Password"] = value;
    }

    /// <summary>Gets or sets the SQL port (5480 by default).</summary>
    public int Port
    {
        get => GetInt("Port", 5480);
        set => this["Port"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Connect timeout in seconds (0 keeps the driver default).</summary>
    public int Timeout
    {
        get => GetInt("Timeout", 0);
        set => this["Timeout"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Gets or sets the logging factory used for driver diagnostics. When null, the driver does not log.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>
    /// Pool-sizing hint. Only <see cref="NzConnectionPool"/> honors this;
    /// <see cref="NzConnection"/> always opens one physical session, so the
    /// value is ignored when a connection string is passed to it directly.
    /// </summary>
    public bool Pooling
    {
        get => GetBool("Pooling", true);
        set => this["Pooling"] = value.ToString();
    }

    /// <summary>Gets or sets the minimum number of idle connections <see cref="NzConnectionPool"/> maintains.</summary>
    public int MinPoolSize
    {
        get => GetInt("MinPoolSize", 0);
        set => this["MinPoolSize"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Default seconds a transparent-pool <c>Open()</c> waits for a free session before failing.</summary>
    public const int DefaultPoolTimeoutSeconds = 15;

    /// <summary>
    /// Seconds a transparent-pool <c>Open()</c> (see <see cref="Pooling"/> in a
    /// connection string passed to <see cref="NzConnection"/>) waits for a
    /// free pooled session when the pool is at <see cref="MaxPoolSize"/>.
    /// </summary>
    public int PoolTimeout
    {
        get => GetInt("PoolTimeout", DefaultPoolTimeoutSeconds);
        set => this["PoolTimeout"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Gets or sets the maximum number of physical connections <see cref="NzConnectionPool"/> may hold.</summary>
    public int MaxPoolSize
    {
        get => GetInt("MaxPoolSize", 10);
        set => this["MaxPoolSize"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Gets or sets the idle timeout (seconds) after which the pool closes a connection.</summary>
    public int ConnectionIdleTimeout
    {
        get => GetInt("ConnectionIdleTimeout", 30);
        set => this["ConnectionIdleTimeout"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Gets or sets the maximum pooled connection age in seconds; 0 (the default) means unlimited.</summary>
    public int ConnectionLifetime
    {
        get => GetInt("ConnectionLifetime", 0);
        set
        {
            // Keep the historical shape: an unlimited lifetime is omitted.
            if (value > 0)
                this["ConnectionLifetime"] = value.ToString(CultureInfo.InvariantCulture);
            else
                Remove("ConnectionLifetime");
        }
    }

    /// <summary>Enables the external-table path used by <see cref="NzBulkCopy"/>.</summary>
    public bool BulkInsert
    {
        get => GetBool("BulkInsert", true);
        set => this["BulkInsert"] = value.ToString();
    }

    /// <summary>
    /// Allows server-driven external-table file transfers (loads, unloads and
    /// log files). When false every transfer message from the server is
    /// refused and <see cref="NzBulkCopy"/> falls back to row-by-row inserts.
    /// Default true; ordinary file transfers additionally require
    /// <see cref="LocalDataDir"/> or a validated Windows named pipe.
    /// </summary>
    public bool ExternalTableTransfers
    {
        get => GetBool("ExternalTableTransfers", true);
        set => this["ExternalTableTransfers"] = value.ToString();
    }

    /// <summary>
    /// Opt-in compatibility mode for external-table local files. When
    /// <c>false</c> (the default, secure mode), ordinary load sources, unload
    /// targets and log files require <see cref="LocalDataDir"/> confinement
    /// and logs are written inside <see cref="LocalDataDir"/>. When <c>true</c>,
    /// literal file paths declared in the current <c>EXTERNAL</c> statement
    /// are honored without <see cref="LocalDataDir"/>, and server log files
    /// are written to the matching <c>LOGDIR</c> declared in that statement.
    /// The statement/direction/exact-match transfer gate and all file-name,
    /// link, device-path and per-statement limits remain in force.
    /// <see cref="ExternalTableTransfers"/>=<c>false</c> still disables every
    /// transfer. Enabling this option weakens file confinement; use it only
    /// with trusted servers or for migration compatibility.
    /// </summary>
    public bool HonorDeclaredExternalPaths
    {
        get => GetBool("HonorDeclaredExternalPaths", false);
        set => this["HonorDeclaredExternalPaths"] = value.ToString();
    }

    /// <summary>Default seconds a pooled connection may remain idle before it is probed with SELECT 1 on checkout.</summary>
    public const int DefaultConnectionValidationInterval = 30;

    /// <summary>
    /// Seconds a connection may remain idle before the pool probes it with SELECT 1 on checkout.
    /// Defaults to <see cref="DefaultConnectionValidationInterval"/>; set to zero to validate on every checkout.
    /// </summary>
    public int ConnectionValidationInterval
    {
        get => GetInt("ConnectionValidationInterval", DefaultConnectionValidationInterval);
        // Always persisted: 0 is a valid explicit setting and must survive
        // builder -> string -> parser round trips.
        set => this["ConnectionValidationInterval"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Transport security policy. Setting this removes any <c>SecurityLevel</c>
    /// key because the two options are mutually exclusive.
    /// </summary>
    public SslMode SslMode
    {
        get => TryGetString(NzOptionParser.SslModeKeys, out var value)
            && NzOptionParser.TryParseSslMode(value, out var mode)
                ? mode
                : SslMode.Prefer;
        set
        {
            Remove("SecurityLevel");
            this["SslMode"] = NzOptionParser.ToConnectionString(value);
        }
    }

    /// <summary>
    /// Low-level handshake security level. Prefer <see cref="SslMode"/> for new
    /// applications; setting this removes any <c>SslMode</c> key.
    /// </summary>
    public SecurityLevelCode SecurityLevel
    {
        get => TryGetString(NzOptionParser.SecurityLevelKeys, out var value)
            && NzOptionParser.TryParseSecurityLevel(value, out var level)
                ? level
                : SecurityLevelCode.PreferredUnsecured;
        set
        {
            Remove("SslMode");
            this["SecurityLevel"] = value.ToString();
        }
    }

    /// <summary>PEM file with one or more trusted CA certificates for TLS.</summary>
    public string SslCertFilePath
    {
        get => GetString(NzOptionParser.SslCertificateKeys, string.Empty);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Remove("SslCertFilePath");
                Remove("SslCerFilePath");
                Remove("Ssl_Cert");
                Remove("SslCert");
            }
            else
            {
                this["SslCertFilePath"] = value;
            }
        }
    }

    /// <summary>
    /// Host name presented for TLS server-name indication and matched against
    /// the server certificate when the host name is verified, instead of the
    /// dialed <see cref="Host"/>. Empty (the default) verifies against
    /// <see cref="Host"/>. Set it when the connection dials a different
    /// address than the certificate names — for example a loopback SSH
    /// tunnel (<c>Host=127.0.0.1</c>) to a server whose certificate names
    /// its real host. TCP dialing, the Kerberos service principal and
    /// <see cref="Host"/> itself are unaffected.
    /// </summary>
    public string SslTargetHost
    {
        get => GetString(NzOptionParser.SslTargetHostKeys, string.Empty);
        set
        {
            string trimmed = value?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                foreach (string key in NzOptionParser.SslTargetHostKeys)
                    Remove(key);
            }
            else
            {
                this["SslTargetHost"] = trimmed;
            }
        }
    }

    /// <summary>
    /// Validates the server certificate. Defaults to true. <c>SslMode=require</c>
    /// implies false unless this option is set explicitly.
    /// </summary>
    public bool RejectUnauthorized
    {
        get => GetBool("RejectUnauthorized", true);
        set => this["RejectUnauthorized"] = value.ToString();
    }

    /// <summary>Encoding of CHAR/VARCHAR values on the binary result path.</summary>
    public CharEncoding CharVarcharEncoding
    {
        get => TryGetString(NzOptionParser.CharVarcharEncodingKeys, out var value)
            && NzOptionParser.TryParseCharEncoding(value, out var encoding)
                ? encoding
                : CharEncoding.Latin1;
        set
        {
            if (value == CharEncoding.Latin1)
            {
                Remove("CharVarcharEncoding");
            }
            else
            {
                this["CharVarcharEncoding"] = NzOptionParser.ToConnectionString(value);
            }
        }
    }

    /// <summary>
    /// Whether the driver reports the local operating-system account to the
    /// appliance. When enabled, the login that opens the session also sends the
    /// client OS user so <c>_V_SESSION.CLIENT_OS_USERNAME</c> identifies who
    /// connected.
    /// </summary>
    /// <remarks>
    /// Defaults to <c>true</c>, which is the historical behaviour: the value was
    /// always sent. NPS populates <c>CLIENT_OS_USERNAME</c> from the text of a
    /// statement the driver issues, so this is primarily a disclosure control
    /// rather than a protocol switch; the handshake
    /// <c>HSV2_CLIENT_OS_USER</c> field is emptied as well. Set it to
    /// <c>false</c> on clients where the local account name must not leave the
    /// machine; the session then shows an empty <c>CLIENT_OS_USERNAME</c> and
    /// everything else behaves identically.
    /// </remarks>
    public bool SendClientOsUser
    {
        get => GetBool("SendClientOsUser", true);
        set => this["SendClientOsUser"] = value.ToString();
    }

    /// <summary>Default seconds of silence before the first TCP keepalive probe.</summary>
    public const int DefaultTcpKeepAliveIdleSeconds = 60;

    /// <summary>Default seconds between TCP keepalive probes.</summary>
    public const int DefaultTcpKeepAliveIntervalSeconds = 15;

    /// <summary>Default number of unanswered TCP keepalive probes before the OS drops the connection.</summary>
    public const int DefaultTcpKeepAliveCount = 4;

    /// <summary>Whether TCP keepalive probes run on the session socket. Enabled by default so a dead peer is detected in about two minutes instead of the OS default of hours.</summary>
    public bool TcpKeepAlive
    {
        get => GetBool("TcpKeepAlive", true);
        set => this["TcpKeepAlive"] = value.ToString();
    }

    /// <summary>Seconds of connection silence before the first TCP keepalive probe (key <c>TcpKeepaliveIdle</c>).</summary>
    public int TcpKeepAliveIdle
    {
        get => GetInt("TcpKeepAliveIdle", DefaultTcpKeepAliveIdleSeconds);
        set => this["TcpKeepAliveIdle"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Seconds between TCP keepalive probes (key <c>TcpKeepaliveInterval</c>).</summary>
    public int TcpKeepAliveInterval
    {
        get => GetInt("TcpKeepAliveInterval", DefaultTcpKeepAliveIntervalSeconds);
        set => this["TcpKeepAliveInterval"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Unanswered TCP keepalive probes tolerated before the OS drops the connection (key <c>TcpKeepaliveCount</c>).</summary>
    public int TcpKeepAliveCount
    {
        get => GetInt("TcpKeepAliveCount", DefaultTcpKeepAliveCount);
        set => this["TcpKeepAliveCount"] = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Directory that confines local file I/O for external tables (unload
    /// target files and load source/log files) to one directory tree. Empty
    /// (default) means no confinement. A path escaping the directory is
    /// refused before the file is opened.
    /// </summary>
    public string LocalDataDir
    {
        get => GetString("LocalDataDir", string.Empty);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                Remove("LocalDataDir");
            else
                this["LocalDataDir"] = value;
        }
    }

    /// <summary>
    /// When true, an unload may replace an existing local target file.
    /// Default false: the statement fails naming the file and the existing
    /// file is left untouched. Symbolic links and reparse points are
    /// refused regardless of this setting.
    /// </summary>
    public bool UnloadOverwrite
    {
        get => GetBool("UnloadOverwrite", false);
        set => this["UnloadOverwrite"] = value.ToString();
    }

    /// <summary>
    /// When true, an unload whose target file already exists writes to
    /// <c>NAME.YYYYMMDD-HHMMSS</c> (then <c>.2</c>, <c>.3</c>, …) instead of
    /// failing, with a warning. <see cref="UnloadOverwrite"/> wins when both
    /// are set. Default false.
    /// </summary>
    public bool UnloadTimestamp
    {
        get => GetBool("UnloadTimestamp", false);
        set => this["UnloadTimestamp"] = value.ToString();
    }

    /// <summary>
    /// When true, a TLS session whose negotiated cipher suite provides no
    /// forward secrecy (static RSA key exchange, as NPS 7.2 negotiates) is
    /// refused before any credential is sent, and a cleartext session is
    /// refused as well. Default false.
    /// </summary>
    public bool RequireForwardSecrecy
    {
        get => GetBool("RequireForwardSecrecy", false);
        set => this["RequireForwardSecrecy"] = value.ToString();
    }

    /// <summary>
    /// Requires Kerberos mutual authentication: the server must offer a
    /// Kerberos exchange (sendauth code 2 or GSS code 7) and prove its
    /// identity (verified AP-REP); a plaintext/password fallback or an
    /// AUTH_OK without a Kerberos exchange is refused. Default false —
    /// with false, an offered Kerberos exchange still runs with ambient
    /// credentials, and a server that ends GSS without an AP-REP only
    /// logs a warning.
    /// </summary>
    public bool Kerberos
    {
        get => GetBool("Kerberos", false);
        set => this["Kerberos"] = value.ToString();
    }

    /// <summary>Explicit Kerberos principal for unattended use (for example
    /// extracted from a keytab by the caller). Empty/unset uses the ambient
    /// credentials: the OS ticket cache on Linux/macOS, the logged-on user's
    /// LSA credentials on Windows. Setting it also announces the ODBC client
    /// type, like <see cref="Kerberos"/>.</summary>
    public string KerberosUsername
    {
        get => GetString("KerberosUsername", string.Empty);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                Remove("KerberosUsername");
            else
                this["KerberosUsername"] = value;
        }
    }

    /// <summary>Password for <see cref="KerberosUsername"/> (unattended use).
    /// Not included in <see cref="SafeConnectionString"/>.</summary>
    public string KerberosPassword
    {
        get => GetString("KerberosPassword", string.Empty);
        set
        {
            if (value is null || value.Length == 0)
                Remove("KerberosPassword");
            else
                this["KerberosPassword"] = value;
        }
    }

    /// <summary>Realm/domain for <see cref="KerberosUsername"/> when the user
    /// name does not imply it.</summary>
    public string KerberosDomain
    {
        get => GetString("KerberosDomain", string.Empty);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                Remove("KerberosDomain");
            else
                this["KerberosDomain"] = value;
        }
    }

    /// <summary>Gets the connection string with the password replaced by a fixed mask; safe to write to logs.</summary>
    public string SafeConnectionString => ToSafeString();

    /// <inheritdoc/>
    public override string ToString() => ConnectionString;

    /// <summary>Connection string with the password replaced by a fixed mask.</summary>
    public string ToSafeString()
    {
        // Rebuild through the strongly typed properties so the canonical key
        // casing is preserved even when this instance was parsed from a string
        // (DbConnectionStringBuilder normalizes parsed keywords to lowercase).
        var safe = new NzConnectionStringBuilder
        {
            Host = Host,
            Database = Database,
            UserName = UserName,
            Password = RedactedPassword,
            Port = Port,
            Timeout = Timeout,
            Pooling = Pooling,
            MinPoolSize = MinPoolSize,
            MaxPoolSize = MaxPoolSize,
            PoolTimeout = PoolTimeout,
            ConnectionIdleTimeout = ConnectionIdleTimeout,
            ConnectionLifetime = ConnectionLifetime,
            BulkInsert = BulkInsert,
            ExternalTableTransfers = ExternalTableTransfers,
            HonorDeclaredExternalPaths = HonorDeclaredExternalPaths,
            ConnectionValidationInterval = ConnectionValidationInterval,
            CharVarcharEncoding = CharVarcharEncoding,
            SendClientOsUser = SendClientOsUser,
            TcpKeepAlive = TcpKeepAlive,
            TcpKeepAliveIdle = TcpKeepAliveIdle,
            TcpKeepAliveInterval = TcpKeepAliveInterval,
            TcpKeepAliveCount = TcpKeepAliveCount,
            RequireForwardSecrecy = RequireForwardSecrecy,
            UnloadOverwrite = UnloadOverwrite,
            UnloadTimestamp = UnloadTimestamp,
            Kerberos = Kerberos,
            KerberosUsername = KerberosUsername,
            KerberosDomain = KerberosDomain,
        };

        if (!string.IsNullOrWhiteSpace(LocalDataDir))
            safe.LocalDataDir = LocalDataDir;

        if (SslMode != SslMode.Prefer)
        {
            safe.SslMode = SslMode;
        }
        else if (SecurityLevel != SecurityLevelCode.PreferredUnsecured)
        {
            safe.SecurityLevel = SecurityLevel;
        }

        if (!string.IsNullOrEmpty(SslCertFilePath))
        {
            safe.SslCertFilePath = SslCertFilePath;
        }

        if (!string.IsNullOrEmpty(SslTargetHost))
        {
            safe.SslTargetHost = SslTargetHost;
        }

        if (!RejectUnauthorized)
        {
            safe.RejectUnauthorized = false;
        }

        foreach (string key in Keys)
        {
            if (key.StartsWith("Session.", StringComparison.OrdinalIgnoreCase)
                && TryGetValue(key, out var sessionValue))
            {
                safe[key] = sessionValue;
            }
        }

        return safe.ConnectionString;
    }

    private string GetString(string key, string fallback)
        => GetString([key], fallback);

    private string GetString(string[] keys, string fallback)
    {
        foreach (var key in keys)
        {
            if (TryGetValue(key, out var value) && value is not null)
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback;
            }
        }

        return fallback;
    }

    private bool TryGetString(string[] keys, out string value)
    {
        foreach (var key in keys)
        {
            if (TryGetValue(key, out var raw) && raw is not null)
            {
                value = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private int GetInt(string key, int fallback)
        => TryGetValue(key, out var value)
            && int.TryParse(
                Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed)
            ? parsed
            : fallback;

    private bool GetBool(string key, bool fallback)
        => TryGetValue(key, out var value)
            && bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var parsed)
            ? parsed
            : fallback;

    /// <summary>
    /// Converts the legacy <c>{value;with;semicolons}</c> quoting understood by
    /// earlier versions into standard double-quoted values.
    /// </summary>
    private static string NormalizeLegacyBraces(string connectionString)
    {
        if (connectionString.IndexOf('{') < 0)
            return connectionString;

        var builder = new StringBuilder(connectionString.Length + 8);
        bool inBraces = false;
        foreach (char c in connectionString)
        {
            if (!inBraces && c == '{')
            {
                inBraces = true;
                builder.Append('"');
            }
            else if (inBraces && c == '}')
            {
                inBraces = false;
                builder.Append('"');
            }
            else if (inBraces && c == '"')
            {
                builder.Append("\"\"");
            }
            else
            {
                builder.Append(c);
            }
        }

        if (inBraces)
            throw new NetezzaException("Unterminated curly brace in connection string");

        return builder.ToString();
    }
}
