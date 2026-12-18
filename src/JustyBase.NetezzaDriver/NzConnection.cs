using JustyBase.NetezzaDriver.AbortQuery;
using JustyBase.NetezzaDriver.StringPool;
using JustyBase.NetezzaDriver.TypeConvertions;
using JustyBase.NetezzaDriver.Utility;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace JustyBase.NetezzaDriver;

public sealed partial class NzConnection : DbConnection
{
    private string? _error;
    private NetezzaException? _backendException;

    private int _commandNumber = -1;

    /// <summary>Gets or sets whether this connection currently has an open transaction. Maintained by BeginTransaction/Commit/Rollback; setting it manually does not issue SQL.</summary>
    public bool InTransaction { get; set; }
    /// <summary>Gets or sets whether statements run in autocommit mode when no explicit transaction is open. Consulted by the execution paths that manage transactions implicitly.</summary>
    public bool AutoCommit { get; set; } = true;

    /// <summary>
    /// The physical connection socket to the backend.
    /// </summary>
    Socket _socket = default!;

    /// <summary>
    /// The physical connection stream to the backend, without anything on top.
    /// </summary>
    //NetworkStream _baseStream = default!;
    public bool IsBaseStreamNull => _stream == null;//??

    /// <summary>
    /// The physical connection stream to the backend, layered with an SSL/TTLS stream if in secure mode.
    /// this should be used mailny for reading and writing?
    /// </summary>
    Stream _stream = default!;

    /// <summary>
    /// Application-level read buffer layered over <see cref="_stream"/>.
    /// Serves protocol primitives without a stream call each and lets row
    /// payloads be decoded in place (no per-row copy).
    /// </summary>
    private NzReadBuffer? _readBuffer;

    private readonly List<string> _commandsWithCount = ["INSERT", "DELETE", "UPDATE"];
    private readonly ILogger? _logger = null!;
    private bool _tcpKeepAlive = true;
    private int _tcpKeepAliveIdleSeconds = NzConnectionStringBuilder.DefaultTcpKeepAliveIdleSeconds;
    private int _tcpKeepAliveIntervalSeconds = NzConnectionStringBuilder.DefaultTcpKeepAliveIntervalSeconds;
    private int _tcpKeepAliveCount = NzConnectionStringBuilder.DefaultTcpKeepAliveCount;

    internal bool TcpKeepAliveEnabled => _tcpKeepAlive;
    internal int TcpKeepAliveIdleSeconds => _tcpKeepAliveIdleSeconds;
    internal int TcpKeepAliveIntervalSeconds => _tcpKeepAliveIntervalSeconds;
    internal int TcpKeepAliveCount => _tcpKeepAliveCount;

    private bool _poolingEnabled;
    private int _poolTimeoutSeconds = NzConnectionStringBuilder.DefaultPoolTimeoutSeconds;
    private int _poolMaxSize = 10;
    private int _poolIdleTimeoutSeconds = 30;
    private int _poolLifetimeSeconds;
    private readonly List<KeyValuePair<string, string>> _sessionSettings = [];

    internal bool PoolingEnabled => _poolingEnabled;
    internal IReadOnlyList<KeyValuePair<string, string>> ConfiguredSessionSettings => _sessionSettings;

    private BackendKeyDataMessage? _backendKeyData;

    /// <summary>Gets the server backend process id for this session, or -1 when the server did not supply one (e.g. replay transports).</summary>
    public int Pid => _backendKeyData?.BackendProcessId ?? -1;

    // ADO.NET connections are not thread-safe. The lease covers a command from
    // the moment it is sent until its reader is closed, so concurrent use fails
    // with a clear exception instead of interleaving two protocol responses.
    private readonly object _operationSync = new();
    private OperationLease? _activeOperation;

    // Serializes cancel requests for this connection only. The old static lock
    // made a slow cancel on one connection delay cancels on every connection.
    private readonly SemaphoreSlim _cancelGate = new(1, 1);

    // True between sending a query and reading ReadyForQuery. Cancellation
    // handlers use it to avoid sending a cancel request for an idle session.
    private volatile bool _commandInFlight;

    internal bool IsCommandInFlight => _commandInFlight;

    // Identifies the physical session. A cancel request that waited on the
    // per-connection gate must not hit a session opened after a reconnect.
    private int _sessionGeneration;

    /// <summary>
    /// Claims the connection's single operation slot. The returned lease must
    /// be disposed when the command completes or its reader is closed.
    /// </summary>
    internal OperationLease BeginOperation(string description)
    {
        lock (_operationSync)
        {
            if (_activeOperation is not null)
            {
                throw new InvalidOperationException(
                    $"The connection already has an active operation ({_activeOperation.Description}). " +
                    "NzConnection does not support concurrent commands on one connection; " +
                    "close the active reader or wait for the running command to finish.");
            }

            var lease = new OperationLease(this, description);
            _activeOperation = lease;
            return lease;
        }
    }

    internal void EndOperation(OperationLease lease)
    {
        lock (_operationSync)
        {
            if (ReferenceEquals(_activeOperation, lease))
            {
                _activeOperation = null;
            }
        }
    }

    private void ClearActiveOperation()
    {
        lock (_operationSync)
        {
            _activeOperation = null;
        }
    }

    private string _database = string.Empty;
    private string _user = string.Empty;
    private string _password = string.Empty;
    private string _host = string.Empty;
    private int _port;
    private bool _bulkInsertEnabled = true;
    private bool _sendClientOsUser = true;

    /// <summary>Gets the UTC time at which this connection object was established (last successful open).</summary>
    public DateTime CreatedAt { get; internal set; } = DateTime.UtcNow;

    /// <summary>Type code for rec addr columns.</summary>
    public const int NzTypeRecAddr = 1;
    /// <summary>Type code for double columns.</summary>
    public const int NzTypeDouble = 2;
    /// <summary>Type code for int columns.</summary>
    public const int NzTypeInt = 3;
    /// <summary>Type code for float columns.</summary>
    public const int NzTypeFloat = 4;
    /// <summary>Type code for money columns.</summary>
    public const int NzTypeMoney = 5;
    /// <summary>Type code for date columns.</summary>
    public const int NzTypeDate = 6;
    /// <summary>Type code for numeric columns.</summary>
    public const int NzTypeNumeric = 7;
    /// <summary>Type code for time columns.</summary>
    public const int NzTypeTime = 8;
    /// <summary>Type code for timestamp columns.</summary>
    public const int NzTypeTimestamp = 9;
    /// <summary>Type code for interval columns.</summary>
    public const int NzTypeInterval = 10;
    /// <summary>Type code for time tz columns.</summary>
    public const int NzTypeTimeTz = 11;
    /// <summary>Type code for bool columns.</summary>
    public const int NzTypeBool = 12;
    /// <summary>Type code for int1 columns.</summary>
    public const int NzTypeInt1 = 13;
    /// <summary>Type code for binary columns.</summary>
    public const int NzTypeBinary = 14;
    /// <summary>Type code for char columns.</summary>
    public const int NzTypeChar = 15;
    /// <summary>Type code for var char columns.</summary>
    public const int NzTypeVarChar = 16;
    /// <summary>Deprecated type code (BLAST-era large 'text' object). Kept for compatibility.</summary>
    public const int NzDEPR_Text = 17; // OBSOLETE 3.0: BLAST Era Large 'text' Object
    /// <summary>Type code for an untyped string literal (PG UNKNOWN oid 18).</summary>
    public const int NzTypeUnknown = 18; // corresponds to PG UNKNOWNOID data type - an untyped string literal
    /// <summary>Type code for int2 columns.</summary>
    public const int NzTypeInt2 = 19;
    /// <summary>Type code for int8 columns.</summary>
    public const int NzTypeInt8 = 20;
    /// <summary>Type code for var fixed char columns.</summary>
    public const int NzTypeVarFixedChar = 21;
    /// <summary>Type code for geometry columns.</summary>
    public const int NzTypeGeometry = 22;
    /// <summary>Type code for var binary columns.</summary>
    public const int NzTypeVarBinary = 23;
    /// <summary>Deprecated type code (BLAST-era large 'binary' object). Kept for compatibility.</summary>
    public const int NzDEPR_Blob = 24; // OBSOLETE 3.0: BLAST Era Large 'binary' Object
    /// <summary>Type code for n char columns.</summary>
    public const int NzTypeNChar = 25;
    /// <summary>Type code for n var char columns.</summary>
    public const int NzTypeNVarChar = 26;
    /// <summary>Deprecated type code (BLAST-era 'nchar text' object). Kept for compatibility.</summary>
    public const int NzDEPR_NText = 27; // OBSOLETE 3.0: BLAST Era Large 'nchar text' Object
                                        // skip 28
                                        // skip 29
    /// <summary>Type code for json columns.</summary>
    public const int NzTypeJson = 30;
    /// <summary>Type code for jsonb columns.</summary>
    public const int NzTypeJsonb = 31;
    /// <summary>Type code for jsonpath columns.</summary>
    public const int NzTypeJsonpath = 32;
    /// <summary>Sentinel type code marking the end of the type table.</summary>
    public const int NzTypeLastEntry = 33;
    /// <summary>Type code with the historical IntvsAbsTime vs absolute-time ambiguity (see nzpy issue 61).</summary>
    public const int NzTypeIntvsAbsTimeFIX = 39;//https://github.com/IBM/nzpy/issues/61

    /// <summary>
    /// Creates an unconfigured connection. Intended for
    /// <see cref="DbProviderFactory.CreateConnection"/>; assign
    /// <see cref="ConnectionString"/> before opening.
    /// </summary>
    public NzConnection()
    {
        _database = string.Empty;
        _user = string.Empty;
        _password = string.Empty;
        _host = string.Empty;
        _port = 5480;
        _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
    }

    /// <summary>
    /// Initializes a connection from individual credentials.
    /// <paramref name="securityLevel"/> selects the TLS policy (by default
    /// <see cref="SecurityLevelCode.PreferredUnsecured"/>) and
    /// <paramref name="sslCerFilePath"/> optionally supplies a CA bundle.
    /// </summary>
    public NzConnection(string user, string password, string host, string database,
        int port = 5480, SecurityLevelCode securityLevel = SecurityLevelCode.PreferredUnsecured, string? sslCerFilePath = null, ILoggerFactory? loggerFactory = null)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<NzConnection>();
        _securityLevel = securityLevel;
        _sslCerFilePath = sslCerFilePath;
        _database = database;
        _user = user;
        _password = password;
        _host = host;
        _port = port;
        _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
    }

    /// <summary>
    /// Initializes a connection from a connection string. The
    /// <paramref name="securityLevel"/> and <paramref name="sslCerFilePath"/>
    /// arguments are fallbacks used only when the connection string does not
    /// specify the corresponding option.
    /// </summary>
    public NzConnection(string connectionString, SecurityLevelCode securityLevel = SecurityLevelCode.PreferredUnsecured, string? sslCerFilePath = null, ILoggerFactory? loggerFactory = null)
    {
        var parameters = ParseConnectionString(connectionString);

        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<NzConnection>();
        ApplyIdentity(parameters, databaseOverride: null);
        ApplyTransportOptions(parameters, securityLevel, sslCerFilePath);
        _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
    }

    /// <summary>
    /// Initializes a connection from a connection string, overriding the
    /// database and the command timeout. <paramref name="database"/> takes
    /// precedence over the connection-string <c>Database</c> key.
    /// </summary>
    public NzConnection(string connectionString, string database, int commandTimeoutSec, SecurityLevelCode securityLevel = SecurityLevelCode.PreferredUnsecured, string? sslCerFilePath = null, ILoggerFactory? loggerFactory = null)
    {
        var parameters = ParseConnectionString(connectionString);

        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<NzConnection>();
        ApplyIdentity(parameters, databaseOverride: database);
        ApplyTransportOptions(parameters, securityLevel, sslCerFilePath);
        _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
        this.CommandTimeout = TimeSpan.FromSeconds(commandTimeoutSec);
    }

    private void ApplyIdentity(NzConnectionSettings parameters, string? databaseOverride)
    {
        _database = databaseOverride ?? parameters.Database ?? string.Empty;
        _user = parameters.User;
        _password = parameters.Password;
        _host = parameters.Host;
        _port = parameters.Port ?? 5480;
        _bulkInsertEnabled = parameters.BulkInsert;
        _externalTableTransfers = parameters.ExternalTableTransfers;
        _honorDeclaredExternalPaths = parameters.HonorDeclaredExternalPaths;
        _sendClientOsUser = parameters.SendClientOsUser;
        _tcpKeepAlive = parameters.TcpKeepAlive;
        _tcpKeepAliveIdleSeconds = parameters.TcpKeepAliveIdleSeconds;
        _tcpKeepAliveIntervalSeconds = parameters.TcpKeepAliveIntervalSeconds;
        _tcpKeepAliveCount = parameters.TcpKeepAliveCount;
        _poolingEnabled = parameters.PoolingEnabled;
        _poolTimeoutSeconds = parameters.PoolTimeoutSeconds;
        _poolMaxSize = parameters.MaxPoolSize;
        _poolIdleTimeoutSeconds = parameters.ConnectionIdleTimeout;
        _poolLifetimeSeconds = parameters.ConnectionLifetime;
        _sessionSettings.Clear();
        _sessionSettings.AddRange(parameters.SessionSettings);
        _requireForwardSecrecy = parameters.RequireForwardSecrecy;
        _localDataDir = parameters.LocalDataDir;
        _unloadOverwrite = parameters.UnloadOverwrite;
        _unloadTimestamp = parameters.UnloadTimestamp;
        _kerberosEnabled = parameters.KerberosEnabled;
        _kerberosUsername = parameters.KerberosUsername ?? string.Empty;
        _kerberosPassword = parameters.KerberosPassword ?? string.Empty;
        _kerberosDomain = parameters.KerberosDomain ?? string.Empty;
        ConnectionTimeoutDuration = parameters.Timeout.HasValue
            ? TimeSpan.FromSeconds(parameters.Timeout.Value)
            : TimeSpan.FromSeconds(15);
    }

    private void ApplyTransportOptions(
        NzConnectionSettings parameters,
        SecurityLevelCode fallbackSecurityLevel,
        string? fallbackCertificatePath)
    {
        _sslCerFilePath = string.IsNullOrWhiteSpace(parameters.SslCertFilePath)
            ? fallbackCertificatePath
            : parameters.SslCertFilePath;
        _sslTargetHost = parameters.SslTargetHost;
        _charVarcharEncoding = parameters.CharVarcharEncoding;
        _charVarcharEncodingImpl = NzOptionParser.ToEncoding(_charVarcharEncoding);

        if (parameters.SslMode is { } sslMode)
        {
            _sslMode = sslMode;
            ApplySslMode(sslMode, parameters.RejectUnauthorized);
            return;
        }

        _sslMode = null;
        _securityLevel = parameters.SecurityLevel ?? fallbackSecurityLevel;
        _rejectUnauthorized = parameters.RejectUnauthorized ?? true;
        _verifyHostname = _rejectUnauthorized;
    }

    private void ApplySslMode(SslMode sslMode, bool? rejectUnauthorized)
    {
        if (rejectUnauthorized == false && sslMode is SslMode.VerifyCA or SslMode.VerifyFull)
        {
            throw new NetezzaException(
                $"SslMode={NzOptionParser.ToConnectionString(sslMode)} requires certificate validation; " +
                "RejectUnauthorized=False is not allowed.");
        }

        _securityLevel = sslMode switch
        {
            SslMode.Disable => SecurityLevelCode.OnlyUnsecuredSession,
            SslMode.Prefer => SecurityLevelCode.PreferredUnsecured,
            _ => SecurityLevelCode.OnlySecuredSession,
        };
        _rejectUnauthorized = rejectUnauthorized ?? sslMode != SslMode.Require;
        // verify-ca explicitly checks the chain only; plaintext has no peer
        // certificate to check. Every other validating mode also checks that
        // the certificate matches the requested host.
        _verifyHostname = sslMode is not (SslMode.Disable or SslMode.VerifyCA)
            && _rejectUnauthorized;
    }

    /// <summary>
    /// Parses a connection string into its component parts, supporting passwords that may contain semicolons when enclosed in curly braces.
    /// </summary>
    /// <param name="connectionString">Connection string in format "User=value;Password=value" or "User=value;Password={value;with;semicolons}"</param>
    /// <returns>The parsed connection settings.</returns>
    /// <exception cref="NetezzaException">Thrown when mandatory parameters are missing or format is invalid</exception>
    internal static NzConnectionSettings ParseConnectionString(string connectionString)
    {
        NzConnectionStringBuilder builder;
        try
        {
            builder = new NzConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new NetezzaException($"Invalid connection string: {ex.Message}", ex);
        }

        if (!builder.ContainsKey("User") && !builder.ContainsKey("Username"))
            throw new NetezzaException("Username is required in connection string");

        // With Kerberos (strict or an explicit principal) the password is
        // optional: ambient credentials (ticket cache / logon session) or
        // KerberosPassword authenticate instead.
        bool kerberosRequested = ParseOptionalBool(builder, "Kerberos", fallback: false)
            || builder.ContainsKey("KerberosUsername");

        if (!kerberosRequested && !builder.ContainsKey("Password") && !builder.ContainsKey("Pwd"))
            throw new NetezzaException("Password is required in connection string");

        if (!builder.ContainsKey("Host") && !builder.ContainsKey("Server"))
            throw new NetezzaException("Host is required in connection string");

        ValidateConnectionStringKeys(builder);

        string? database = builder.TryGetValue("Database", out var rawDatabase)
            ? Convert.ToString(rawDatabase, CultureInfo.InvariantCulture)
            : null;

        // Known keys are validated strictly: a mistyped Port or Timeout used
        // to fall back silently to the default, so a typo could connect to
        // the wrong port (or with the wrong timeout) without any signal.
        // Error texts name the key and the allowed shape, never the value,
        // so a secret pasted into the wrong key cannot leak into logs.
        int? port = ParseOptionalInt(builder, "Port", 1, 65535);

        int? parsedTimeout = ParseOptionalInt(builder, "Timeout", 0, int.MaxValue);
        int? timeout = parsedTimeout is > 0 ? parsedTimeout : null;
        // Transparent pooling is opt-in: only an explicit Pooling=true (or
        // another truthy spelling) enables it for this connection string.
        // `NzConnectionPool` remains the explicit-pool API and reads the
        // pool-sizing keys itself.
        bool poolingEnabled = builder.ContainsKey("Pooling")
            && ParseOptionalBool(builder, "Pooling", fallback: false);
        int poolTimeout = ParseOptionalInt(builder, "PoolTimeout", 0, 3600)
            ?? NzConnectionStringBuilder.DefaultPoolTimeoutSeconds;
        var sessionSettings = ParseSessionSettings(builder);
        bool requireForwardSecrecy = ParseOptionalBool(builder, "RequireForwardSecrecy", fallback: false);
        bool kerberosEnabled = ParseOptionalBool(builder, "Kerberos", fallback: false);
        string? kerberosUsername = builder.TryGetValue("KerberosUsername", out var rawKrbUser)
            ? Convert.ToString(rawKrbUser, CultureInfo.InvariantCulture)
            : null;
        string? kerberosPassword = builder.TryGetValue("KerberosPassword", out var rawKrbPassword)
            ? Convert.ToString(rawKrbPassword, CultureInfo.InvariantCulture)
            : null;
        string? kerberosDomain = builder.TryGetValue("KerberosDomain", out var rawKrbDomain)
            ? Convert.ToString(rawKrbDomain, CultureInfo.InvariantCulture)
            : null;
        string localDataDir = builder.TryGetValue("LocalDataDir", out var rawLocalDataDir)
            ? Convert.ToString(rawLocalDataDir, CultureInfo.InvariantCulture) ?? string.Empty
            : string.Empty;
        bool unloadOverwrite = ParseOptionalBool(builder, "UnloadOverwrite", fallback: false);
        bool unloadTimestamp = ParseOptionalBool(builder, "UnloadTimestamp", fallback: false);
        int minPoolSize = ParseOptionalInt(builder, "MinPoolSize", 0, int.MaxValue) ?? 0;
        int maxPoolSize = ParseOptionalInt(builder, "MaxPoolSize", 1, int.MaxValue) ?? 10;
        int connectionIdleTimeout = ParseOptionalInt(builder, "ConnectionIdleTimeout", 0, int.MaxValue) ?? 30;
        int connectionLifetime = ParseOptionalInt(builder, "ConnectionLifetime", 0, int.MaxValue) ?? 0;
        int connectionValidationInterval = ParseOptionalInt(builder, "ConnectionValidationInterval", 0, int.MaxValue)
            ?? NzConnectionStringBuilder.DefaultConnectionValidationInterval;
        bool bulkInsert = ParseOptionalBool(builder, "BulkInsert", fallback: true);
        bool externalTableTransfers = ParseOptionalBool(builder, "ExternalTableTransfers", fallback: true);
        bool honorDeclaredExternalPaths = ParseOptionalBool(builder, "HonorDeclaredExternalPaths", fallback: false);
        bool tcpKeepAlive = ParseOptionalBool(builder, "TcpKeepAlive", fallback: true);
        int tcpKeepAliveIdle = ParseOptionalInt(builder, "TcpKeepAliveIdle", 1, 86400)
            ?? NzConnectionStringBuilder.DefaultTcpKeepAliveIdleSeconds;
        int tcpKeepAliveInterval = ParseOptionalInt(builder, "TcpKeepAliveInterval", 1, 86400)
            ?? NzConnectionStringBuilder.DefaultTcpKeepAliveIntervalSeconds;
        int tcpKeepAliveCount = ParseOptionalInt(builder, "TcpKeepAliveCount", 1, 100)
            ?? NzConnectionStringBuilder.DefaultTcpKeepAliveCount;

        bool hasSslMode = TryGetOption(builder, NzOptionParser.SslModeKeys, out string rawSslMode);
        bool hasSecurityLevel = TryGetOption(builder, NzOptionParser.SecurityLevelKeys, out string rawSecurityLevel);
        if (hasSslMode && hasSecurityLevel)
        {
            throw new NetezzaException(
                "Specify either SslMode or SecurityLevel in the connection string, not both.");
        }

        SslMode? sslMode = null;
        if (hasSslMode)
        {
            if (!NzOptionParser.TryParseSslMode(rawSslMode, out SslMode parsedSslMode))
            {
                throw new NetezzaException(
                    "Invalid SslMode. Expected disable, prefer, require, verify-ca or verify-full.");
            }
            sslMode = parsedSslMode;
        }

        SecurityLevelCode? securityLevel = null;
        if (hasSecurityLevel)
        {
            if (!NzOptionParser.TryParseSecurityLevel(rawSecurityLevel, out SecurityLevelCode parsedSecurityLevel))
            {
                throw new NetezzaException(
                    "Invalid SecurityLevel. Expected 0, 1, 2, 3 or PreferredUnsecured, OnlyUnsecuredSession, PreferredSecuredSession, OnlySecuredSession.");
            }
            securityLevel = parsedSecurityLevel;
        }

        bool? rejectUnauthorized = null;
        if (TryGetOption(builder, NzOptionParser.RejectUnauthorizedKeys, out string rawRejectUnauthorized))
        {
            rejectUnauthorized = rawRejectUnauthorized.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new NetezzaException(
                    "Invalid RejectUnauthorized. Expected true or false."),
            };
        }

        CharEncoding charVarcharEncoding = CharEncoding.Latin1;
        if (TryGetOption(builder, NzOptionParser.CharVarcharEncodingKeys, out string rawCharEncoding)
            && !NzOptionParser.TryParseCharEncoding(rawCharEncoding, out charVarcharEncoding))
        {
            throw new NetezzaException(
                "Invalid CharVarcharEncoding. Expected latin1, latin9 or utf8.");
        }

        bool sendClientOsUser = true;
        if (TryGetOption(builder, NzOptionParser.SendClientOsUserKeys, out string rawSendClientOsUser))
        {
            sendClientOsUser = rawSendClientOsUser.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new NetezzaException(
                    "Invalid SendClientOsUser. Expected true or false."),
            };
        }

        string? sslCertFilePath = TryGetOption(
            builder,
            NzOptionParser.SslCertificateKeys,
            out string rawSslCertFilePath)
            && !string.IsNullOrWhiteSpace(rawSslCertFilePath)
                ? rawSslCertFilePath
                : null;

        string? sslTargetHost = TryGetOption(
            builder,
            NzOptionParser.SslTargetHostKeys,
            out string rawSslTargetHost)
                ? ParseSslTargetHost(rawSslTargetHost)
                : null;

        return new NzConnectionSettings(
            builder.UserName,
            builder.Password,
            builder.Host,
            database,
            port,
            timeout,
            minPoolSize,
            maxPoolSize,
            connectionIdleTimeout,
            connectionLifetime,
            connectionValidationInterval,
            bulkInsert,
            externalTableTransfers,
            honorDeclaredExternalPaths,
            sslMode,
            securityLevel,
            sslCertFilePath,
            sslTargetHost,
            rejectUnauthorized,
            charVarcharEncoding,
            sendClientOsUser,
            tcpKeepAlive,
            tcpKeepAliveIdle,
            tcpKeepAliveInterval,
            tcpKeepAliveCount,
            poolingEnabled,
            poolTimeout,
            sessionSettings,
            requireForwardSecrecy,
            localDataDir.Trim(),
            unloadOverwrite,
            unloadTimestamp,
            kerberosEnabled,
            string.IsNullOrWhiteSpace(kerberosUsername) ? null : kerberosUsername,
            kerberosPassword,
            string.IsNullOrWhiteSpace(kerberosDomain) ? null : kerberosDomain);
    }

    private static readonly HashSet<string> AllowedSessionSettings = new(StringComparer.Ordinal)
    {
        "time_zone", "client_application_name", "client_workstation_name",
        "client_user_id", "client_accounting_string", "priority",
        "query_timeout", "inlist_threshold", "show_deleted_records",
        "serializable", "max_query_restarts", "enable_hashjoin",
        "enable_mergejoin", "enable_nestloop", "enable_seqscan",
        "enable_jit_stats", "enable_jit_join", "enable_factrel_planner",
        "factrel_size_threshold",
    };

    private static List<KeyValuePair<string, string>> ParseSessionSettings(NzConnectionStringBuilder builder)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (string key in builder.Keys)
        {
            string lowered = key.ToLowerInvariant();
            if (!lowered.StartsWith("session.", StringComparison.Ordinal))
                continue;

            string name = lowered["session.".Length..];
            if (!AllowedSessionSettings.Contains(name))
            {
                throw new NetezzaException(
                    $"Unknown session setting 'Session.{name}'. Supported session settings are: {string.Join(", ", AllowedSessionSettings.OrderBy(static s => s, StringComparer.Ordinal))}.");
            }

            builder.TryGetValue(key, out var raw);
            result.Add(new KeyValuePair<string, string>(name, Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty));
        }

        return result;
    }

    private static readonly HashSet<string> SupportedConnectionStringKeys = new(StringComparer.Ordinal)
    {
        "host", "server", "database", "user", "username", "pwd", "password",
        "port", "timeout", "pooling", "pooltimeout", "minpoolsize", "maxpoolsize",
        "connectionidletimeout", "connectionlifetime", "connectionvalidationinterval",
        "bulkinsert", "externaltabletransfers", "honordeclaredexternalpaths", "tcpkeepalive", "tcpkeepaliveidle", "tcpkeepaliveinterval", "tcpkeepalivecount",
        "localdatadir", "unloadoverwrite", "unloadtimestamp",
        "sslmode", "ssl_mode", "securitylevel", "security_level", "requireforwardsecrecy",
        "kerberos", "kerberosusername", "kerberospassword", "kerberosdomain",
        "sslcertfilepath", "sslcerfilepath", "ssl_cert", "sslcert",
        "ssltargethost", "ssl_target_host", "tlstargethost", "tls_target_host",
        "rejectunauthorized", "reject_unauthorized",
        "charvarcharencoding", "char_varchar_encoding", "charvarcharencoding", "charvarencoding",
        "sendclientosuser", "send_client_os_user", "clientosuser", "client_os_user",
    };

    private static readonly string[] CanonicalConnectionStringKeyNames =
    [
        "Host", "Database", "User", "Password", "Port", "Timeout", "Pooling",
        "MinPoolSize", "MaxPoolSize", "PoolTimeout", "ConnectionIdleTimeout", "ConnectionLifetime",
        "ConnectionValidationInterval", "BulkInsert", "ExternalTableTransfers", "HonorDeclaredExternalPaths", "LocalDataDir", "UnloadOverwrite", "UnloadTimestamp", "TcpKeepAlive",
        "TcpKeepAliveIdle", "TcpKeepAliveInterval", "TcpKeepAliveCount",
        "SslMode", "SecurityLevel", "RequireForwardSecrecy", "SslCertFilePath", "SslTargetHost", "RejectUnauthorized",
        "CharVarcharEncoding", "SendClientOsUser",
        "Kerberos", "KerberosUsername", "KerberosPassword", "KerberosDomain",
    ];

    // Unknown keys used to be ignored silently, so a typo such as
    // "SecurtyLevel=3" quietly downgraded a TLS-required session to the
    // default policy. Refuse them before any network I/O, naming the key
    // (never its value) and suggesting the closest known key.
    private static void ValidateConnectionStringKeys(NzConnectionStringBuilder builder)
    {
        foreach (string key in builder.Keys)
        {
            if (key.ToLowerInvariant().StartsWith("session.", StringComparison.Ordinal))
                continue;

            if (!SupportedConnectionStringKeys.Contains(key.ToLowerInvariant()))
            {
                string suggestion = SuggestConnectionStringKey(key);
                throw new NetezzaException(suggestion.Length > 0
                    ? $"Unknown connection string key '{key}'. Did you mean '{suggestion}'?"
                    : $"Unknown connection string key '{key}'.");
            }
        }

        RejectConflictingAliases(builder, "User", "Username");
        RejectConflictingAliases(builder, "Host", "Server");
        RejectConflictingAliases(builder, "Password", "Pwd");
    }

    private static void RejectConflictingAliases(NzConnectionStringBuilder builder, string first, string second)
    {
        if (builder.ContainsKey(first) && builder.ContainsKey(second))
        {
            builder.TryGetValue(first, out var firstValue);
            builder.TryGetValue(second, out var secondValue);
            string firstText = Convert.ToString(firstValue, CultureInfo.InvariantCulture) ?? string.Empty;
            string secondText = Convert.ToString(secondValue, CultureInfo.InvariantCulture) ?? string.Empty;
            if (!string.Equals(firstText, secondText, StringComparison.Ordinal))
            {
                throw new NetezzaException(
                    $"The connection string specifies both '{first}' and '{second}' with different values; specify only one.");
            }
        }
    }

    private static string SuggestConnectionStringKey(string unknownKey)
    {
        string lowered = unknownKey.ToLowerInvariant();
        string best = string.Empty;
        int bestDistance = int.MaxValue;
        foreach (string candidate in CanonicalConnectionStringKeyNames)
        {
            int distance = LevenshteinDistance(lowered, candidate.ToLowerInvariant());
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return bestDistance <= 2 ? best : string.Empty;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0)
            return b.Length;
        if (b.Length == 0)
            return a.Length;

        Span<int> previous = stackalloc int[b.Length + 1];
        Span<int> current = stackalloc int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                int deletion = previous[j] + 1;
                int insertion = current[j - 1] + 1;
                current[j] = Math.Min(substitution, Math.Min(deletion, insertion));
            }

            Span<int> tmp = previous;
            previous = current;
            current = tmp;
        }

        return previous[b.Length];
    }

    private static int? ParseOptionalInt(NzConnectionStringBuilder builder, string key, int min, int max)
    {
        if (!builder.TryGetValue(key, out var raw))
            return null;

        string text = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            || parsed < min || parsed > max)
        {
            throw new NetezzaException(
                $"Invalid {key}. Expected an integer between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.");
        }

        return parsed;
    }

    private static bool ParseOptionalBool(NzConnectionStringBuilder builder, string key, bool fallback)
    {
        if (!builder.TryGetValue(key, out var raw))
            return fallback;

        string text = (Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty).Trim().ToLowerInvariant();
        return text switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => throw new NetezzaException($"Invalid {key}. Expected true or false."),
        };
    }

    private static string? ParseSslTargetHost(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return null;

        // A host name or IP literal only: an embedded space is a mistyped or
        // pasted-together value, never a name a certificate could carry.
        if (trimmed.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new NetezzaException(
                "Invalid SslTargetHost. Expected a host name or IP address without whitespace.");
        }

        return trimmed;
    }

    private static bool TryGetOption(
        NzConnectionStringBuilder builder,
        string[] keys,
        out string value)
    {
        foreach (string key in keys)
        {
            if (builder.ContainsKey(key))
            {
                builder.TryGetValue(key, out object? raw);
                value = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }


    /// <summary>Gets or sets the connect timeout applied when opening a physical session.</summary>
    public TimeSpan ConnectionTimeoutDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <inheritdoc/>
    public override int ConnectionTimeout => (int)ConnectionTimeoutDuration.TotalSeconds;


    private const int _bufferSize = 65536; // 64 KB

    /// <summary>
    /// Size of the application-level read buffer created on open. The 8-64 KB
    /// sweep did not establish a robust throughput difference on the available
    /// replay fixtures, while the smaller sizes increase use of the oversize
    /// payload path for large rows; the default therefore stays at 64 KB.
    /// Internal so the trade-off can be measured without a public tuning knob.
    /// </summary>
    internal int ReadBufferSize { get; set; } = _bufferSize;

    // Enables keepalive with the configured idle/interval/count. Platforms
    // differ in which of the three values they accept (idle and interval
    // are widely supported; the probe count is not everywhere), so each is
    // applied independently and a refusal keeps the OS default for that
    // value with a warning, matching the other drivers' behaviour.
    private void ApplyTcpKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

        TrySetKeepAliveOption(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, _tcpKeepAliveIdleSeconds, "idle");
        TrySetKeepAliveOption(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, _tcpKeepAliveIntervalSeconds, "interval");
        // SocketOptionName.TcpKeepAliveCount is not exposed on net8.0-net10.0,
        // so the probe count stays parsed/stored for round-tripping but the
        // OS default applies until a runtime exposing it is targeted.
        _logger?.LogDebug(
            "TCP keepalive probe count ({KeepAliveCount}) is not applied on this runtime; keeping the OS default.",
            _tcpKeepAliveCount);
    }

    private void TrySetKeepAliveOption(Socket socket, SocketOptionLevel level, SocketOptionName option, int value, string name)
    {
        try
        {
            socket.SetSocketOption(level, option, value);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or InvalidOperationException)
        {
            _logger?.LogWarning(ex, "TCP keepalive {KeepAliveOption} could not be set; keeping the OS default.", name);
        }
    }

    private Stream Initialize(string host, int port, bool useBufferedStream = true, bool setSocketBufferSizes = false)
    {
        try
        {
            if (host is not null)
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                if (setSocketBufferSizes)
                {
                    _socket.ReceiveBufferSize = 65536;  // 64 KB
                    _socket.SendBufferSize = 65536;     // 64 KB
                }
                //if (noDelay)
                //    _socket.NoDelay = true;
            }
            else
            {
                throw new NetezzaException("one of host or unix_sock must be provided");
            }

            if (host is not null)
            {
                using var connectCts = new CancellationTokenSource(ConnectionTimeoutDuration);
                try
                {
                    _socket.ConnectAsync(host, port, connectCts.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (connectCts.IsCancellationRequested)
                {
                    throw new NetezzaException("Connection timeout");
                }
            }

            _socket.ReceiveTimeout = (int)ConnectionTimeoutDuration.TotalMilliseconds;

            var baseStream = new NetworkStream(_socket, ownsSocket: true);


            if (_tcpKeepAlive)
            {
                ApplyTcpKeepAlive(_socket);
            }
            if (useBufferedStream)
            {
                return new BufferedStream(baseStream, _bufferSize);
            }
            else
            {
                return baseStream;
            }
        }
        catch (NetezzaException)
        {
            _socket?.Close();
            throw;
        }
        catch (Exception ex)
        {
            _socket?.Close();
            throw new InterfaceException("communication error", ex);
        }
    }

    private async Task<Stream> InitializeAsync(string host, int port, bool useBufferedStream = true, bool setSocketBufferSizes = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (host is not null)
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                if (setSocketBufferSizes)
                {
                    _socket.ReceiveBufferSize = 65536;
                    _socket.SendBufferSize = 65536;
                }
            }
            else
            {
                throw new NetezzaException("one of host or unix_sock must be provided");
            }

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(ConnectionTimeoutDuration);
            try
            {
                await _socket.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new NetezzaException("Connection timeout");
            }

            _socket.ReceiveTimeout = (int)ConnectionTimeoutDuration.TotalMilliseconds;

            var baseStream = new NetworkStream(_socket, ownsSocket: true);

            if (_tcpKeepAlive)
            {
                ApplyTcpKeepAlive(_socket);
            }

            return useBufferedStream
                ? new BufferedStream(baseStream, _bufferSize)
                : baseStream;
        }
        catch (OperationCanceledException)
        {
            _socket?.Close();
            throw;
        }
        catch (NetezzaException)
        {
            _socket?.Close();
            throw;
        }
        catch (Exception ex)
        {
            _socket?.Close();
            throw new InterfaceException("communication error", ex);
        }
    }

    // Known limitation: the cancel request below is sent over a fresh plaintext
    // socket even for TLS sessions - a dedicated cancel connection cannot reuse
    // the negotiated TLS stream, and the server identifies the session/target
    // query by pid + secret key alone.
    /// <summary>Requests cancellation of the query currently running on this connection, if any.</summary>
    public void CancelQuery()
        => CancelQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Asynchronously requests cancellation of the query currently running on
    /// this connection. No request is sent when the connection is closed or no
    /// session is established.
    /// </summary>
    public async Task CancelQueryAsync(CancellationToken cancellationToken = default)
    {
        var backendKey = Volatile.Read(ref _backendKeyData);
        if (backendKey is null || _stream is null || _state == ConnectionState.Closed)
        {
            return;
        }

        var sessionGeneration = Volatile.Read(ref _sessionGeneration);

        // Only cancels for this connection are serialized. A slow cancel on
        // another connection must not delay this one (the old static lock did).
        await _cancelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _cancelInProgress = true;
        try
        {
            backendKey = Volatile.Read(ref _backendKeyData);
            if (backendKey is null || _stream is null || _state == ConnectionState.Closed ||
                Volatile.Read(ref _sessionGeneration) != sessionGeneration)
            {
                return;
            }

            // Never cancel an idle session or one whose answer is already
            // complete: a late cancel request can reach the idle session
            // afterwards and abort its open transaction.
            if (!_commandInFlight || _answerComplete)
            {
                return;
            }

            var host = _host;
            var port = _port;
            var connectTimeout = ConnectionTimeoutDuration;
            if (connectTimeout <= TimeSpan.Zero || connectTimeout > TimeSpan.FromSeconds(5))
            {
                connectTimeout = TimeSpan.FromSeconds(5);
            }

            // One deadline covers the dial, the write and reading the cancel
            // socket to EOF, so no late cancel can leak into the next
            // statement on this session. The dial targets the connected
            // session endpoint rather than resolving the host name again
            // (DNS may have changed since Open, and a second lookup can be
            // slow or wrong).
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(connectTimeout);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.NoDelay = true;

            System.Net.IPEndPoint? remoteEndPoint = null;
            try
            {
                remoteEndPoint = _socket?.RemoteEndPoint as System.Net.IPEndPoint;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                remoteEndPoint = null;
            }

            bool connected = false;
            try
            {
                if (remoteEndPoint is not null)
                    await socket.ConnectAsync(remoteEndPoint, deadlineCts.Token).ConfigureAwait(false);
                else
                    await socket.ConnectAsync(host, port, deadlineCts.Token).ConfigureAwait(false);
                connected = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new NetezzaException("Cancel request connection timeout");
            }

            if (connected)
            {
                using var cancelStream = new NetworkStream(socket, ownsSocket: false);
                Canceling.WriteCancelRequest(
                    cancelStream,
                    backendKey.BackendProcessId,
                    backendKey.BackendSecretKey);
                await cancelStream.FlushAsync(deadlineCts.Token).ConfigureAwait(false);

                // Read the cancel socket until the server closes it (as
                // libpq does), bounded by the same deadline. Any failure
                // here is best effort: the cancel request has been sent.
                var acknowledgement = new byte[64];
                try
                {
                    while (await cancelStream.ReadAsync(acknowledgement, deadlineCts.Token).ConfigureAwait(false) > 0)
                    {
                        // Discard until EOF or deadline.
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Deadline expired while waiting for the server to close
                    // the cancel socket; the request was already sent.
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    // The backend may close the cancel connection abruptly.
                }
            }
        }
        finally
        {
            _cancelInProgress = false;
            _cancelGate.Release();
        }
    }

    /// <summary>
    /// Builds the statement the driver issues after login. NPS does not
    /// populate <c>_V_SESSION.CLIENT_OS_USERNAME</c> from the handshake: it
    /// scrapes "OS Username: &lt;value&gt;" out of statement text, so omitting
    /// the marker is what keeps the local account private on this path.
    /// Internal so unit tests can pin both shapes without a live appliance.
    /// </summary>
    internal static string BuildClientInfoQuery(bool sendClientOsUser)
    {
        var systemArch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        string procArch = systemArch == System.Runtime.InteropServices.Architecture.X64 ? "AMD64" : "other";
        string osUsername = sendClientOsUser
            ? $@",
        'OS Username: {Environment.UserName}'"
            : string.Empty;

        return $@"select version(),
        'Netezza Python Client Version {NzConnectionHelpers.NZPY_CLIENT_VERSION}',
        '{procArch}',
        'OS Platform: {Environment.OSVersion}'{osUsername}";
    }

    /// <summary>
    /// Sends initial connection queries to setup database session
    /// </summary>
    private bool ConnSendQuery(string dateStyle = "ISO")
    {
        if (!Execute(_nzCommand, "set nz_encoding to 'utf8'"))
            return false;

        // Set the Datestyle to the format the driver expects
        string query = dateStyle switch
        {
            "MDY" => "set DateStyle to 'US'",
            "DMY" => "set DateStyle to 'EUROPEAN'",
            _ => "set DateStyle to 'ISO'"
        };

        if (!Execute(_nzCommand, query))
            return false;

        _nzCommand.CommandText = BuildClientInfoQuery(SendClientOsUser);
        using var rdr = _nzCommand.ExecuteReader();

        while (rdr.Read())
        {
            var row = new object[5];
            rdr.GetValues(row);
            _serverVersion = (row[0] as string) ?? "no version info";
            _logger?.LogDebug("Version info: {Row0}, {Row1}, {Row2}, {Row3}, {Row4}",
                row[0], row[1], row[2], row[3], row[4]);
        }


        if (!Execute(_nzCommand, $"SET CLIENT_VERSION = '{NzConnectionHelpers.NZPY_CLIENT_VERSION}'"))
            return false;

        foreach (var (name, value) in _sessionSettings)
        {
            if (!Execute(_nzCommand, $"SET {name} = {NzParameter.ValueToSqlLiteral(value)}"))
                return false;
            _logger?.LogDebug("Applied session setting {SessionSetting}={SessionValue}", name, value);
        }


        _nzCommand.CommandText = @"select ascii(' ') as space, encoding as ccsid from _v_database where objid = current_db";
        using var rdr2 = _nzCommand.ExecuteReader();
        while (rdr2.Read())
        {
            var row = new object[2];
            rdr2.GetValues(row);
            _logger?.LogDebug("Space: {Row0}, CCSID: {Row1}", row[0], row[1]);
        }

        _nzCommand.CommandText = @"select feature from _v_odbc_feature where spec_level = '3.5'";
        using var rdr3 = _nzCommand.ExecuteReader();
        while (rdr3.Read())
        {
            var row = new object[1];
            rdr3.GetValues(row);
            _logger?.LogDebug("Feature: {Row0}", row[0]);
        }
        _nzCommand.CommandText = "select identifier_case, current_catalog, current_user";

        using var rdr4 = _nzCommand.ExecuteReader();
        while (rdr4.Read())
        {
            var row = new object[3];
            rdr4.GetValues(row);
            _logger?.LogDebug("Case: {Row0}, Catalog: {Row1}, User: {Row2}", row[0], row[1], row[2]);
        }

        return true;
    }

    private async Task<bool> ConnSendQueryAsync(string dateStyle = "ISO", CancellationToken cancellationToken = default)
    {
        if (!await ExecuteAsync(_nzCommand, "set nz_encoding to 'utf8'", cancellationToken).ConfigureAwait(false))
            return false;

        string query = dateStyle switch
        {
            "MDY" => "set DateStyle to 'US'",
            "DMY" => "set DateStyle to 'EUROPEAN'",
            _ => "set DateStyle to 'ISO'"
        };

        if (!await ExecuteAsync(_nzCommand, query, cancellationToken).ConfigureAwait(false))
            return false;

        _nzCommand.CommandText = BuildClientInfoQuery(SendClientOsUser);
        await using var rdr = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[5];
            rdr.GetValues(row);
            _serverVersion = (row[0] as string) ?? "no version info";
            _logger?.LogDebug("Version info: {Row0}, {Row1}, {Row2}, {Row3}, {Row4}",
                row[0], row[1], row[2], row[3], row[4]);
        }

        if (!await ExecuteAsync(_nzCommand, $"SET CLIENT_VERSION = '{NzConnectionHelpers.NZPY_CLIENT_VERSION}'", cancellationToken).ConfigureAwait(false))
            return false;

        foreach (var (name, value) in _sessionSettings)
        {
            if (!await ExecuteAsync(_nzCommand, $"SET {name} = {NzParameter.ValueToSqlLiteral(value)}", cancellationToken).ConfigureAwait(false))
                return false;
            _logger?.LogDebug("Applied session setting {SessionSetting}={SessionValue}", name, value);
        }

        _nzCommand.CommandText = @"select ascii(' ') as space, encoding as ccsid from _v_database where objid = current_db";
        await using var rdr2 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr2.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[2];
            rdr2.GetValues(row);
            _logger?.LogDebug("Space: {Row0}, CCSID: {Row1}", row[0], row[1]);
        }

        _nzCommand.CommandText = @"select feature from _v_odbc_feature where spec_level = '3.5'";
        await using var rdr3 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr3.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[1];
            rdr3.GetValues(row);
            _logger?.LogDebug("Feature: {Row0}", row[0]);
        }

        _nzCommand.CommandText = "select identifier_case, current_catalog, current_user";
        await using var rdr4 = await _nzCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rdr4.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object[3];
            rdr4.GetValues(row);
            _logger?.LogDebug("Case: {Row0}, Catalog: {Row1}, User: {Row2}", row[0], row[1], row[2]);
        }

        return true;
    }

    private SecurityLevelCode _securityLevel = SecurityLevelCode.PreferredUnsecured;
    private SslMode? _sslMode;
    private string? _sslCerFilePath;
    private string? _sslTargetHost;
    private bool _rejectUnauthorized = true;
    private bool _verifyHostname = true;
    private bool _requireForwardSecrecy;

    internal bool RequireForwardSecrecyConfigured => _requireForwardSecrecy;

    private string _localDataDir = string.Empty;
    private bool _externalTableTransfers = true;
    private bool _honorDeclaredExternalPaths;
    private bool _unloadOverwrite;
    private bool _unloadTimestamp;
    private string? _createdUnloadFile;

    private bool _kerberosEnabled;
    private string _kerberosUsername = string.Empty;
    private string _kerberosPassword = string.Empty;
    private string _kerberosDomain = string.Empty;
    private ClientTypeId _announcedClientType = ClientTypeId.SqlDotnet;
    private int? _lastKerberosAuthCode;

    internal bool KerberosEnabledConfigured => _kerberosEnabled;
    internal bool KerberosRequested => _kerberosEnabled || _kerberosUsername.Length > 0;
    internal ClientTypeId AnnouncedClientType => _announcedClientType;

    /// <summary>
    /// The Kerberos authentication code the server offered for this session
    /// (2 = KRB5 sendauth, 7 = GSS), or null when no Kerberos exchange ran.
    /// </summary>
    public int? LastKerberosAuthCode => _lastKerberosAuthCode;

    // With Kerberos requested the session announces the ODBC client type
    // (2), as every other Kerberos-capable driver does: only then does NPS
    // run the KRB5 sendauth exchange whose AP-REP proves the server's
    // identity. Other client types get the GSS exchange that NPS ends
    // without an AP-REP.
    internal ClientTypeId EffectiveClientType(ClientTypeId requested)
        => KerberosRequested && requested == ClientTypeId.SqlDotnet
            ? ClientTypeId.SqlOdbc
            : requested;

    internal string LocalDataDirConfigured => _localDataDir;
    internal bool ExternalTableTransfersConfigured => _externalTableTransfers;
    internal bool HonorDeclaredExternalPathsConfigured => _honorDeclaredExternalPaths;
    internal bool UnloadOverwriteConfigured => _unloadOverwrite;
    internal bool UnloadTimestampConfigured => _unloadTimestamp;
    private CharEncoding _charVarcharEncoding = CharEncoding.Latin1;
    private Encoding _charVarcharEncodingImpl = Encoding.Latin1;
    private readonly ILoggerFactory? _loggerFactory;

    internal SecurityLevelCode SecurityLevel => _securityLevel;
    internal SslMode? ConfiguredSslMode => _sslMode;
    internal bool RejectUnauthorized => _rejectUnauthorized;
    internal bool VerifyHostname => _verifyHostname;
    internal CharEncoding CharVarcharEncoding => _charVarcharEncoding;
    internal string? SslCertFilePath => _sslCerFilePath;
    internal string? SslTargetHost => _sslTargetHost;

    /// <summary>
    /// Whether the local operating-system account is disclosed to the appliance
    /// so that <c>_V_SESSION.CLIENT_OS_USERNAME</c> names the client login.
    /// <see cref="NzConnectionStringBuilder.SendClientOsUser"/> or the
    /// <c>SendClientOsUser</c> connection-string key set the initial value.
    /// </summary>
    /// <remarks>
    /// The value is consumed while opening the session (handshake and the
    /// client-info statement), so changing it on an already open connection has
    /// no effect until the connection is reopened.
    /// </remarks>
    public bool SendClientOsUser
    {
        get => _sendClientOsUser;
        set => _sendClientOsUser = value;
    }

    private bool _disposed;
    // Separate from _disposed because Close() is reusable. Set before tearing
    // down protocol resources and cleared only after a new read buffer exists.
    private int _protocolReadUnavailable = 1;
    private bool _protocolFaulted;
    private long _protocolRowNumber;
    private long _currentProtocolRowNumber;
    /// <summary>
    /// Number of row payloads skipped via the fast discard path (no decode).
    /// Used by benchmarks to quantify early-dispose savings.
    /// </summary>
    internal long DiscardedRows;
    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
            return;
        if (disposing)
            Close();
        _disposed = true;
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await CloseAsync().ConfigureAwait(false);
        _disposed = true;
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Commits the current transaction, if one is open. Committing an
    /// aborted transaction sends ROLLBACK and throws SQLSTATE <c>40000</c>;
    /// losing the connection during COMMIT throws <c>08007</c> (outcome
    /// unknown: the COMMIT may have landed).</summary>
    public void Commit()
    {
        if (this.InTransaction)
        {
            using var lease = BeginOperation("commit");
            if (_txAborted)
            {
                Execute(this._nzCommand, "rollback");
                InTransaction = false;
                _txAborted = false;
                SetState(ConnectionState.Open);
                throw new NetezzaException(
                    "Transaction was aborted and rolled back, not committed.",
                    "40000");
            }

            try
            {
                Execute(this._nzCommand, "commit");
            }
            catch (Exception ex) when (IsProtocolTeardownException(ex) || IsBaseStreamNull || ex is IOException)
            {
                throw new NetezzaException(
                    "Commit outcome unknown: the connection was lost during COMMIT. " +
                    "The COMMIT may have landed; check the data before retrying the transaction.",
                    "08007",
                    ex);
            }

            InTransaction = false;
            SetState(ConnectionState.Open);
        }
    }

    /// <summary>Commits the current transaction, if one is open, asynchronously.</summary>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (this.InTransaction)
        {
            using var lease = BeginOperation("commit");
            if (_txAborted)
            {
                await ExecuteAsync(this._nzCommand, "rollback", cancellationToken).ConfigureAwait(false);
                InTransaction = false;
                _txAborted = false;
                SetState(ConnectionState.Open);
                throw new NetezzaException(
                    "Transaction was aborted and rolled back, not committed.",
                    "40000");
            }

            try
            {
                await ExecuteAsync(this._nzCommand, "commit", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsProtocolTeardownException(ex) || IsBaseStreamNull || ex is IOException)
            {
                throw new NetezzaException(
                    "Commit outcome unknown: the connection was lost during COMMIT. " +
                    "The COMMIT may have landed; check the data before retrying the transaction.",
                    "08007",
                    ex);
            }

            InTransaction = false;
            SetState(ConnectionState.Open);
        }
    }

    /// <summary>Rolls back the current transaction, if one is open.</summary>
    public void Rollback()
    {
        if (this.InTransaction)
        {
            using var lease = BeginOperation("rollback");
            Execute(this._nzCommand, "rollback");
            InTransaction = false;
            SetState(ConnectionState.Open);
        }
    }

    /// <summary>Rolls back the current transaction, if one is open, asynchronously.</summary>
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (this.InTransaction)
        {
            using var lease = BeginOperation("rollback");
            await ExecuteAsync(this._nzCommand, "rollback", cancellationToken).ConfigureAwait(false);
            InTransaction = false;
            SetState(ConnectionState.Open);
        }
    }

    private const int ProtocolSyncTimeoutMs = 2000;

    private byte? _protocolSyncPushback;

    private static NetezzaException ProtocolSyncError(string? context, string detail)
    {
        var preview = string.IsNullOrEmpty(context)
            ? ""
            : context.Replace('\r', ' ').Replace('\n', ' ');
        if (preview.Length > 80)
        {
            preview = preview[..80];
        }
        return new NetezzaException(
            $"Connection protocol out of sync before executing \"{preview}\": {detail}. Reconnect required.");
    }

    /// <summary>
    /// Test helper: send a simple query packet without consuming the backend response
    /// (simulates abandoned SELECT CURRENT_SID after cancel/timeout).
    /// Writes via the socket to avoid BufferedStream's "can't write while read buffer
    /// is non-empty" restriction when RFQ padding is still buffered.
    /// </summary>
    internal void InjectUnreadQuery(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(_socket);

        var queryBytes = Encoding.UTF8.GetBytes(sql);
        var packet = new byte[1 + 4 + queryBytes.Length + 1];
        packet[0] = (byte)'P';
        if (_commandNumber != -1)
        {
            _commandNumber += 1;
            if (_commandNumber > 100000)
            {
                _commandNumber = 1;
            }
            Core.IPack(_commandNumber, packet.AsSpan(1));
        }
        else
        {
            packet[1] = 0xFF;
            packet[2] = 0xFF;
            packet[3] = 0xFF;
            packet[4] = 0xFF;
        }

        queryBytes.CopyTo(packet.AsSpan(5));
        packet[5 + queryBytes.Length] = 0;
        _socket.Send(packet);
    }

    private bool TryReadByteNow(out byte value)
    {
        value = 0;
        if (_readBuffer is null || _socket is null)
        {
            return false;
        }

        // Prefer bytes already buffered by the read buffer: no socket probing.
        if (_readBuffer.BytesBuffered > 0)
        {
            value = _readBuffer.ReadByte();
            return true;
        }

        // Non-blocking probe: BufferedStream/SslStream return immediately when they
        // already have buffered bytes; otherwise NetworkStream hits a non-blocking
        // socket and fails at once (no ~1ms ReceiveTimeout on the healthy empty path).
        bool wasBlocking = _socket.Blocking;
        try
        {
            _socket.Blocking = false;
            int read = _stream.ReadByte();
            if (read < 0)
            {
                return false;
            }
            value = (byte)read;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            _socket.Blocking = wasBlocking;
        }
    }

    private void ReadExactWithDeadline(Span<byte> buffer, long deadlineTickCount64, string? context, string detail)
    {
        // Bytes already in the application buffer are available immediately.
        int offset = _readBuffer!.ReadBuffered(buffer);
        while (offset < buffer.Length)
        {
            if (Environment.TickCount64 > deadlineTickCount64)
            {
                throw ProtocolSyncError(context, detail);
            }

            var oldTimeout = _socket.ReceiveTimeout;
            try
            {
                var remainingMs = (int)Math.Clamp(deadlineTickCount64 - Environment.TickCount64, 1, ProtocolSyncTimeoutMs);
                _socket.ReceiveTimeout = remainingMs;
                int read = _stream.Read(buffer.Slice(offset));
                if (read <= 0)
                {
                    throw ProtocolSyncError(context, detail);
                }
                offset += read;
            }
            catch (IOException ex)
            {
                throw ProtocolSyncError(context, $"{detail} ({ex.Message})");
            }
            catch (SocketException ex)
            {
                throw ProtocolSyncError(context, $"{detail} ({ex.Message})");
            }
            finally
            {
                _socket.ReceiveTimeout = oldTimeout;
            }
        }
    }

    private void SkipBytesExact(int count, long deadlineTickCount64, string? context, string detail)
    {
        while (count > 0)
        {
            int chunk = Math.Min(count, _tmp_buffer.Length);
            ReadExactWithDeadline(_tmp_buffer.AsSpan(0, chunk), deadlineTickCount64, context, detail);
            count -= chunk;
        }
    }

    /// <summary>
    /// Non-blocking: discard leading 0x00 padding already buffered. If a non-null
    /// byte is found, stash it in <see cref="_protocolSyncPushback"/>.
    /// Returns true when orphaned (non-null) data is present.
    /// </summary>
    private bool TryDetectOrphanedData()
    {
        _protocolSyncPushback = null;
        while (TryReadByteNow(out byte b))
        {
            if (b != 0)
            {
                _protocolSyncPushback = b;
                return true;
            }
        }
        return false;
    }

    private bool TryReadProtocolByte(long deadlineTickCount64, out byte value)
    {
        if (_protocolSyncPushback is byte pushed)
        {
            _protocolSyncPushback = null;
            value = pushed;
            return true;
        }

        // Serve from the read buffer before touching the socket deadline logic.
        if (_readBuffer is not null && _readBuffer.BytesBuffered > 0)
        {
            value = _readBuffer.ReadByte();
            return true;
        }

        if (Environment.TickCount64 > deadlineTickCount64)
        {
            value = 0;
            return false;
        }

        var oldTimeout = _socket.ReceiveTimeout;
        try
        {
            var remainingMs = (int)Math.Clamp(deadlineTickCount64 - Environment.TickCount64, 1, ProtocolSyncTimeoutMs);
            _socket.ReceiveTimeout = remainingMs;
            int read = _stream.ReadByte();
            if (read < 0)
            {
                value = 0;
                return false;
            }
            value = (byte)read;
            return true;
        }
        catch (IOException)
        {
            value = 0;
            return false;
        }
        catch (SocketException)
        {
            value = 0;
            return false;
        }
        finally
        {
            _socket.ReceiveTimeout = oldTimeout;
        }
    }

    /// <summary>
    /// If a previous command left an unread backend response on the wire
    /// (e.g. abandoned SELECT CURRENT_SID), consume it up to ReadyForQuery before
    /// the next query so leftover RowDescription/DataRow are not mis-attributed.
    /// Called after the normal 4-byte null padding skip in PreExecution.
    /// </summary>
    private void EnsureProtocolSynced(string? context = null)
    {
        if (_stream is null || _socket is null || _readBuffer is null)
        {
            return;
        }

        // Fast path: nothing buffered beyond the padding already skipped.
        if (!TryDetectOrphanedData())
        {
            return;
        }

        _logger?.LogDebug("Orphaned backend data before command, draining. Context: {Context}", context);

        var deadline = Environment.TickCount64 + ProtocolSyncTimeoutMs;
        Span<byte> headerScratch = stackalloc byte[8];

        while (true)
        {
            if (!TryReadProtocolByte(deadline, out byte type))
            {
                throw ProtocolSyncError(context, "orphaned response incomplete (no ReadyForQuery)");
            }

            while (type == 0)
            {
                if (!TryReadProtocolByte(deadline, out type))
                {
                    throw ProtocolSyncError(context, "truncated orphaned null padding");
                }
            }

            // Netezza messages: type + 4-byte header, then type-specific payload.
            ReadExactWithDeadline(headerScratch[..4], deadline, context, $"truncated orphaned header for type 0x{type:x2}");

            if (type == (byte)BackendMessageCode.ReadyForQuery || type == (byte)'L')
            {
                // Discard trailing null padding already buffered after RFQ (non-blocking).
                // Do not wait — in-flight nulls for this orphan are usually already present
                // after the inject-test delay; waiting would risk eating the next response.
                while (TryReadByteNow(out byte b))
                {
                    if (b != 0)
                    {
                        _protocolSyncPushback = b;
                        break;
                    }
                }
                if (_protocolSyncPushback is byte leftover && leftover != 0)
                {
                    continue;
                }
                _protocolSyncPushback = null;
                return;
            }

            // '0' and 'A' have only the shared 4-byte header (same as IntepretReturnedByte).
            if (type == (byte)'0' || type == (byte)'A')
            {
                continue;
            }

            // Binary row: after the 4-byte header skip, payload is 8 + rowLength (same as ResReadDbosTuple).
            if (type == (byte)BackendMessageCode.RowStandard)
            {
                ReadExactWithDeadline(headerScratch, deadline, context, "truncated orphaned RowStandard header");
                int rowLength = BinaryPrimitives.ReadInt32BigEndian(headerScratch[4..8]);
                if (rowLength < 0 || rowLength > ProtocolLengthValidator.MaxPayloadLength)
                {
                    throw ProtocolSyncError(context, $"invalid orphaned RowStandard rowLength={rowLength}");
                }
                SkipBytesExact(rowLength, deadline, context, "truncated orphaned RowStandard payload");
                continue;
            }

            // EmptyQueryResponse ('I') carries a length-prefixed body after the header
            // (same layout as NoticeResponse in IntepretReturnedByte).
            if (type is (byte)BackendMessageCode.CommandComplete
                or (byte)BackendMessageCode.ErrorResponse
                or (byte)BackendMessageCode.NoticeResponse
                or (byte)BackendMessageCode.EmptyQueryResponse
                or (byte)BackendMessageCode.RowDescription
                or (byte)BackendMessageCode.DataRow
                or (byte)BackendMessageCode.RowDescriptionStandard
                or (byte)'P')
            {
                ReadExactWithDeadline(headerScratch[..4], deadline, context, $"truncated orphaned length for type 0x{type:x2}");
                int len = BinaryPrimitives.ReadInt32BigEndian(headerScratch[..4]);
                if (len < 0 || len > ProtocolLengthValidator.MaxPayloadLength)
                {
                    throw ProtocolSyncError(context, $"invalid orphaned length={len} for type 0x{type:x2}");
                }
                if (len > 0)
                {
                    SkipBytesExact(len, deadline, context, $"truncated orphaned payload for type 0x{type:x2}");
                }
                continue;
            }

            // Unknown length-prefixed backend message
            ReadExactWithDeadline(headerScratch[..4], deadline, context, $"truncated orphaned length for unknown type 0x{type:x2}");
            int unknownLen = BinaryPrimitives.ReadInt32BigEndian(headerScratch[..4]);
            if (unknownLen < 0 || unknownLen > ProtocolLengthValidator.MaxPayloadLength)
            {
                throw ProtocolSyncError(context, $"invalid orphaned length={unknownLen} for unknown type 0x{type:x2}");
            }
            if (unknownLen > 0)
            {
                SkipBytesExact(unknownLen, deadline, context, $"truncated orphaned payload for unknown type 0x{type:x2}");
            }
        }
    }

    private async Task EnsureProtocolSyncedAsync(string? context = null, CancellationToken cancellationToken = default)
    {
        // Orphaned payloads are already buffered after cancel/timeout waits in practice;
        // use the same drain against the shared stream.
        cancellationToken.ThrowIfCancellationRequested();
        EnsureProtocolSynced(context);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (State != ConnectionState.Open)
        {
            throw new InvalidOperationException("Connection must be open to begin a transaction.");
        }

        if (InTransaction)
        {
            throw new InvalidOperationException(
                "A transaction is already in progress on this connection. " +
                "Netezza does not support nested transactions.");
        }

        // NPS runs every transaction serializably, whatever level the caller
        // asks for, so Serializable is the honest report; ReadCommitted and
        // Unspecified map onto it (a stronger guarantee than requested).
        if (isolationLevel is not (IsolationLevel.Unspecified or IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
        {
            throw new NotSupportedException(
                $"IsolationLevel.{isolationLevel} is not supported. " +
                "Netezza transactions run as Serializable; request Serializable, ReadCommitted or Unspecified.");
        }

        AutoCommit = false;
        _txAborted = false;
        _nzCommand ??= (NzCommand)CreateCommand();
        using (var lease = BeginOperation("begin transaction"))
        {
            Execute(this._nzCommand, "begin");
        }
        InTransaction = true;
        SetState(ConnectionState.Open);

        return new NzTransaction(this, IsolationLevel.Serializable);
    }

    /// <inheritdoc/>
    public override void ChangeDatabase(string databaseName)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new ArgumentException("Database name cannot be null or empty.", nameof(databaseName));
        }

        var catalogName = GetValidCatalogIdentifier(databaseName);

        if (State != ConnectionState.Open)
        {
            throw new InvalidOperationException("Connection must be open to change database.");
        }

        if (InTransaction)
        {
            throw new InvalidOperationException("Cannot change database while a transaction is active.");
        }

        if (string.Equals(databaseName, _database, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _nzCommand ??= (NzCommand)CreateCommand();
        using (var lease = BeginOperation("change database"))
        {
            Execute(_nzCommand, $"SET CATALOG {catalogName}");
        }
        _database = databaseName;
        SetState(ConnectionState.Open);
    }

    private static string GetValidCatalogIdentifier(string databaseName)
    {
        var catalogName = databaseName.Trim();

        if (!IsIdentifierStart(catalogName[0]))
        {
            throw new ArgumentException("Database name must be a valid unquoted identifier.", nameof(databaseName));
        }

        for (var i = 1; i < catalogName.Length; i++)
        {
            if (!IsIdentifierPart(catalogName[i]))
            {
                throw new ArgumentException("Database name must be a valid unquoted identifier.", nameof(databaseName));
            }
        }

        return catalogName;
    }

    private static bool IsIdentifierStart(char c)
    {
        return c == '_' || char.IsAsciiLetter(c);
    }

    private static bool IsIdentifierPart(char c)
    {
        return c == '_' || c == '$' || char.IsAsciiLetterOrDigit(c);
    }

    /// <inheritdoc/>
    public override void Close()
    {
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        if (_holdsPoolSession && CaptureAndPushPooledSessionSync())
            return;

        Interlocked.Exchange(ref _protocolReadUnavailable, 1);
        _commandInFlight = false;
        _messageInProgress = false;
        Volatile.Write(ref _backendKeyData, null);
        ClearActiveOperation();
        ReleaseLazyOversize();
        ReleaseScratchBuffers();
        _lazyRowActive = false;
        _readBuffer?.Dispose();
        _readBuffer = null;
        _stream?.Dispose();
        _stream = null!;

        _socket?.Dispose();
        _socket = null!;
        _nzCommand = null!;
        _state = ConnectionState.Closed;
        if (_tmp_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_tmp_buffer);
            _tmp_buffer = [];
        }

        ReleasePoolSlotIfHeld();
    }

    /// <inheritdoc/>
    public override async Task CloseAsync()
    {
        ReleasePendingUnloadTransfer(cleanupCreatedFile: true);
        if (_holdsPoolSession && await CaptureAndPushPooledSessionAsync().ConfigureAwait(false))
            return;

        Interlocked.Exchange(ref _protocolReadUnavailable, 1);
        _commandInFlight = false;
        _messageInProgress = false;
        Volatile.Write(ref _backendKeyData, null);
        ClearActiveOperation();
        ReleaseLazyOversize();
        ReleaseScratchBuffers();
        _lazyRowActive = false;
        _readBuffer?.Dispose();
        _readBuffer = null;
        if (_stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
            _stream = null!;
        }

        _socket?.Dispose();
        _socket = null!;
        _nzCommand = null!;
        _state = ConnectionState.Closed;

        if (_tmp_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_tmp_buffer);
            _tmp_buffer = [];
        }

        ReleasePoolSlotIfHeld();
    }

    private NzCommand _nzCommand = null!;
    /// <summary>Attaches the command used internally for session setup queries.</summary>
    public void SetNzCommand(NzCommand nzCommand)
    {
        _nzCommand = nzCommand;
    }

    /// <inheritdoc/>
    protected override DbCommand CreateDbCommand()
    {
        _nzCommand = new NzCommand(this);
        return _nzCommand;
    }

    /// <summary>Creates a command for <paramref name="sql"/> on this connection.</summary>
    public DbCommand CreateDbCommand(string sql)
    {
        _nzCommand = new NzCommand(this);
        _nzCommand.CommandText = sql;
        return _nzCommand;
    }

    /// <summary>Creates an <see cref="NzCommand"/> for <paramref name="sql"/> on this connection.</summary>
    public NzCommand CreateCommand(string sql)
    {
        return (NzCommand)CreateDbCommand(sql);
    }

    /// <inheritdoc/>
    public override bool CanCreateBatch => true;

    /// <inheritdoc/>
    protected override DbBatch CreateDbBatch() => new NzBatch(this);

    /// <summary>Creates an <see cref="NzBatch"/> bound to this connection. The batch
    /// executes as one combined SQL text in a single round trip.</summary>
    public new NzBatch CreateBatch() => new NzBatch(this);

    /// <summary>
    /// Creates a bulk-copy helper for inserting rows into a Netezza table.
    /// </summary>
    public NzBulkCopy CreateBulkCopy() => new(this);

    internal bool ExecuteBulkCopy(NzCommand command, string sql, BulkInsertData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_pendingBulkData is not null)
            throw new InvalidOperationException("A bulk transfer is already active on this connection.");

        _pendingBulkData = data;
        try
        {
            return Execute(command, sql);
        }
        finally
        {
            _pendingBulkData = null;
        }
    }

    internal async Task<bool> ExecuteBulkCopyAsync(
        NzCommand command,
        string sql,
        BulkInsertData data,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_pendingBulkData is not null)
            throw new InvalidOperationException("A bulk transfer is already active on this connection.");

        _pendingBulkData = data;
        try
        {
            return await ExecuteAsync(command, sql, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pendingBulkData = null;
        }
    }

    /// <inheritdoc/>
    public override void Open()
    {
        Open(ClientTypeId.SqlDotnet);
    }
    /// <summary>Opens the connection, optionally with an explicit client type id and socket options.</summary>
    public void Open(ClientTypeId clientVersionId = ClientTypeId.SqlDotnet, bool useBufferedStream = false, bool setSocketBufferSizes = false)
    {
        if (_state != ConnectionState.Closed)
        {
            throw new InvalidOperationException("The connection is already open.");
        }

        try
        {
            OpenCore(clientVersionId, useBufferedStream, setSocketBufferSizes);
        }
        catch
        {
            try { Close(); } catch { /* preserve the original failure */ }
            throw;
        }
    }

    private void OpenCore(ClientTypeId clientVersionId, bool useBufferedStream, bool setSocketBufferSizes)
    {
        Volatile.Write(ref _protocolReadUnavailable, 1);
        if (_tmp_buffer.Length == 0)
        {
            _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
        }

        if (_poolingEnabled)
        {
            _activePoolKey = BuildPoolKey(clientVersionId, useBufferedStream, setSocketBufferSizes);
            if (TryRentValidatedSync(_activePoolKey))
                return;
            ReservePoolSlotSync(GetPoolState(_activePoolKey));
            _holdsPoolSession = true;
        }

        _state = ConnectionState.Connecting;
        _stream = Initialize(_host, _port, useBufferedStream, setSocketBufferSizes);
        _announcedClientType = EffectiveClientType(clientVersionId);
        Handshake handShake = new(
            _socket,
            _stream,
            _host,
            _sslCerFilePath,
            _loggerFactory,
            _rejectUnauthorized,
            _verifyHostname,
            _sslTargetHost)
        {
            NPSCLIENT_TYPE_PYTHON = _announcedClientType,
            SendClientOsUser = _sendClientOsUser,
            RequireForwardSecrecy = _requireForwardSecrecy,
            KerberosStrict = _kerberosEnabled,
            KerberosUsername = _kerberosUsername.Length > 0 ? _kerberosUsername : null,
            KerberosPassword = _kerberosPassword.Length > 0 ? _kerberosPassword : null,
            KerberosDomain = _kerberosDomain.Length > 0 ? _kerberosDomain : null,
        };
        Stream? response;
        try
        {
            response = handShake.Startup(_database, _securityLevel, _user, _password, null);
        }
        finally
        {
            _lastKerberosAuthCode = handShake.LastKerberosAuthCode;
        }

        _backendKeyData = handShake.BackendKeyData;
        Interlocked.Increment(ref _sessionGeneration);

        if (response is not null)
        {
            _stream = response;
            _readBuffer?.Dispose();
            _readBuffer = new NzReadBuffer(_stream, ReadBufferSize);
            Volatile.Write(ref _protocolReadUnavailable, 0);
            _protocolFaulted = false;
            _messageInProgress = false;
            _protocolRowNumber = 0;
            _currentProtocolRowNumber = 0;
        }
        else
        {
            throw new NetezzaException("Error in handshake");
        }

        _nzCommand = (NzCommand)CreateCommand();
        if (!ConnSendQuery())
        {
            _logger?.LogWarning("Error sending initial setup queries");
        }
        _commandNumber = 0;

        InTransaction = false;
        ResetSessionStateTracking();
        _state = ConnectionState.Open;
        CreatedAt = DateTime.UtcNow;
    }

    /// <inheritdoc/>
    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        return OpenAsync(ClientTypeId.SqlDotnet, cancellationToken);
    }

    // CA1068: this overload is shipped public API since 1.x; moving the
    // CancellationToken last would be binary-breaking for existing callers.
    /// <summary>Opens the connection asynchronously, optionally with an explicit client type id and socket options.</summary>
    [SuppressMessage("Design", "CA1068:OpenAsync", Justification = "Shipped public API; reordering parameters would be binary-breaking.")]
    public async Task OpenAsync(ClientTypeId clientVersionId = ClientTypeId.SqlDotnet, CancellationToken cancellationToken = default, bool useBufferedStream = false, bool setSocketBufferSizes = false)
    {
        if (_state != ConnectionState.Closed)
        {
            throw new InvalidOperationException("The connection is already open.");
        }

        try
        {
            await OpenCoreAsync(clientVersionId, useBufferedStream, setSocketBufferSizes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            try { await CloseAsync().ConfigureAwait(false); } catch { /* preserve the original failure */ }
            throw;
        }
    }

    private async Task OpenCoreAsync(ClientTypeId clientVersionId, bool useBufferedStream, bool setSocketBufferSizes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _protocolReadUnavailable, 1);
        if (_tmp_buffer.Length == 0)
        {
            _tmp_buffer = ArrayPool<byte>.Shared.Rent(4096);
        }

        if (_poolingEnabled)
        {
            _activePoolKey = BuildPoolKey(clientVersionId, useBufferedStream, setSocketBufferSizes);
            if (await TryRentValidatedAsync(_activePoolKey, cancellationToken).ConfigureAwait(false))
                return;
            await ReservePoolSlotAsync(GetPoolState(_activePoolKey), cancellationToken).ConfigureAwait(false);
            _holdsPoolSession = true;
        }

        _state = ConnectionState.Connecting;
        _stream = await InitializeAsync(_host, _port, useBufferedStream, setSocketBufferSizes, cancellationToken).ConfigureAwait(false);
        _announcedClientType = EffectiveClientType(clientVersionId);
        Handshake handShake = new(
            _socket,
            _stream,
            _host,
            _sslCerFilePath,
            _loggerFactory,
            _rejectUnauthorized,
            _verifyHostname,
            _sslTargetHost)
        {
            NPSCLIENT_TYPE_PYTHON = _announcedClientType,
            SendClientOsUser = _sendClientOsUser,
            RequireForwardSecrecy = _requireForwardSecrecy,
            KerberosStrict = _kerberosEnabled,
            KerberosUsername = _kerberosUsername.Length > 0 ? _kerberosUsername : null,
            KerberosPassword = _kerberosPassword.Length > 0 ? _kerberosPassword : null,
            KerberosDomain = _kerberosDomain.Length > 0 ? _kerberosDomain : null,
        };
        Stream? response;
        try
        {
            response = await handShake.StartupAsync(_database, _securityLevel, _user, _password, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lastKerberosAuthCode = handShake.LastKerberosAuthCode;
        }

        _backendKeyData = handShake.BackendKeyData;
        Interlocked.Increment(ref _sessionGeneration);

        if (response is not null)
        {
            _stream = response;
            _readBuffer?.Dispose();
            _readBuffer = new NzReadBuffer(_stream, ReadBufferSize);
            Volatile.Write(ref _protocolReadUnavailable, 0);
            _protocolFaulted = false;
            _messageInProgress = false;
            _protocolRowNumber = 0;
            _currentProtocolRowNumber = 0;
        }
        else
        {
            throw new NetezzaException("Error in handshake");
        }

        _nzCommand = (NzCommand)CreateCommand();
        if (!await ConnSendQueryAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            _logger?.LogWarning("Error sending initial setup queries");
        }
        _commandNumber = 0;

        InTransaction = false;
        ResetSessionStateTracking();
        _state = ConnectionState.Open;
        CreatedAt = DateTime.UtcNow;
    }

}
