using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace JustyBase.NetezzaDriver;

/// <summary>Identifies the client application type reported to the appliance in the handshake.</summary>
public enum ClientTypeId : short
{
    /// <summary>Invalid client type; never sent to the server.</summary>
    Invalid = -1,
    /// <summary>No specific client type.</summary>
    None = 0,
    /// <summary>Generic SQL client.</summary>
    Sql = 1,
    /// <summary>ODBC client.</summary>
    SqlOdbc = 2,
    /// <summary>JDBC client.</summary>
    SqlJdbc = 3,
    /// <summary>Data-loading client.</summary>
    Load = 4,
    /// <summary>Generic client tool.</summary>
    Client = 5,
    /// <summary>Backup and recovery client.</summary>
    Bnr = 6,
    /// <summary>Reclaim utility client.</summary>
    Reclaim = 7,
    //Unknown = 8,
    /// <summary>OLE DB client.</summary>
    SqlOledb = 9,
    /// <summary>Internal driver client.</summary>
    Internal = 10,
    /// <summary>.NET client (the type this driver reports).</summary>
    SqlDotnet = 11,
    /// <summary>Go client.</summary>
    SqlGolang = 12,
    /// <summary>Python (nzpy) client.</summary>
    SqlPython = 13
    //Unknown2 = 14
}

enum BackendMessageCode : byte
{
    AuthenticationRequest = (byte)'R',
    BackendKeyData = (byte)'K',
    BindComplete = (byte)'2',
    CommandComplete = (byte)'C',
    CopyData = (byte)'d',
    CopyDone = (byte)'c',
    CopyInResponse = (byte)'G',
    CopyOutResponse = (byte)'H',
    DataRow = (byte)'D',
    RowStandard = (byte)'Y',
    RowDescriptionStandard = (byte)'X',
    EmptyQueryResponse = (byte)'I',
    ErrorResponse = (byte)'E', // 69
    NoData = (byte)'n',
    NoticeResponse = (byte)'N',
    ParameterStatus = (byte)'S',
    ParseComplete = (byte)'1',
    PortalSuspended = (byte)'s',
    ReadyForQuery = (byte)'Z',
    RowDescription = (byte)'T',
    ParameterDescription = (byte)'t',
    NotificationResponse = (byte)'A'
}

/// <summary>Legacy session security level requested during the handshake. Superseded by <see cref="SslMode"/>; the two cannot be combined in one connection string.</summary>
public enum SecurityLevelCode : int
{
    /// <summary>Prefer an unsecured session; upgrade to TLS only if the server requires it.</summary>
    PreferredUnsecured = 0,
    /// <summary>Only unsecured (plaintext) sessions are acceptable.</summary>
    OnlyUnsecuredSession = 1,
    /// <summary>Prefer a TLS-secured session.</summary>
    PreferredSecuredSession = 2,
    /// <summary>Only TLS-secured sessions are acceptable.</summary>
    OnlySecuredSession = 3
}

/// <summary>
/// Transport security policy, mirroring the <c>sslmode</c> values used by the
/// Rust, Node and Java drivers.
/// </summary>
public enum SslMode
{
    /// <summary>Require plaintext; fail if the server demands TLS.</summary>
    Disable = 0,

    /// <summary>Default: ask for plaintext, accept a server-forced TLS upgrade.</summary>
    Prefer = 1,

    /// <summary>Require TLS. The server certificate is not validated, matching the other drivers.</summary>
    Require = 2,

    /// <summary>Require TLS and validate the certificate chain, but not the host name.</summary>
    VerifyCA = 3,

    /// <summary>Require TLS and validate both the certificate chain and the host name.</summary>
    VerifyFull = 4,
}

/// <summary>
/// Encoding of <c>CHAR</c>, <c>VARCHAR</c> and <c>VAR_FIXED_CHAR</c> values on
/// the binary (DBOS) result path. National character types and the text result
/// path always use UTF-8. The default matches the other drivers.
/// </summary>
public enum CharEncoding
{
    /// <summary>ISO-8859-1, the Netezza database encoding in most installations.</summary>
    Latin1 = 0,

    /// <summary>UTF-8.</summary>
    Utf8 = 1,

    /// <summary>ISO-8859-15 (Latin-9). Differs from Latin-1 at the euro sign
    /// and seven further code points; select it for databases whose stored
    /// CHAR/VARCHAR text is Latin-9 encoded.</summary>
    Latin9 = 2,
}


//static class FrontendMessageCode
//{
//internal const byte Describe =   (byte)'D';
//internal const byte Sync =       (byte)'S';
//internal const byte Execute =    (byte)'E';
//internal const byte Parse =      (byte)'P';
//internal const byte Bind =       (byte)'B';
//internal const byte Close =      (byte)'C';
//internal const byte Query =    (byte)'Q';
//internal const byte CopyData = (byte)'d';
//internal const byte CopyDone = (byte)'c';
//internal const byte CopyFail = (byte)'f';
//internal const byte Terminate =  (byte)'X';
//internal const byte Password =   (byte)'p';
//internal const byte Flush =      (byte)'H';
//}

//enum StatementOrPortal : byte
//{
//    Statement = (byte)'S',
//    Portal = (byte)'P'
//}

internal static class Core
{
    //public const int CONN_NOT_CONNECTED = 0;
    //public const int CONN_CONNECTED = 1;
    //public const int CONN_FETCHING = 3;
    //public const int CONN_CANCELLED = 4;

    public const int EXTAB_SOCK_DATA = 1;//  # block of records
    public const int EXTAB_SOCK_ERROR = 2;//  # error message
    public const int EXTAB_SOCK_DONE = 3;//  # normal wrap-up
                                         //public const int EXTAB_SOCK_FLUSH = 4;//  # Flush the current buffer/data

    //public static byte[] FLUSH_MSG;
    //public static byte[] SYNC_MSG;
    //public static byte[] TERMINATE_MSG;
    //public static byte[] COPY_DONE_MSG;
    //public static byte[] EXECUTE_MSG;

    //static Core()
    //{
    //FLUSH_MSG  = CreateMessage(FrontendMessageCode.Flush);
    //SYNC_MSG = CreateMessage(FrontendMessageCode.Sync);
    //TERMINATE_MSG = CreateMessage(FrontendMessageCode.Terminate);
    //COPY_DONE_MSG = CreateMessage((byte)BackendMessageCode.CopyDone);
    //EXECUTE_MSG = CreateMessage(FrontendMessageCode.Execute, [0,0,0,0,0]);
    //}
    //private static byte[] CreateMessage(byte code, byte[]? data = null)
    //{
    //    return CreateMessage([code],data);
    //}
    //private static byte[] CreateMessage(byte[] code, byte[]? data = null)
    //{
    //    data ??= [];
    //    return code.Concat(IPack(data.Length + 4)).Concat(data).ToArray();
    //}

    public static void IPack(int value, Span<byte> destination)
    {
        value = BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        Unsafe.As<byte, int>(ref bytes[0]) = value;
        bytes.CopyTo(destination);
    }
}
