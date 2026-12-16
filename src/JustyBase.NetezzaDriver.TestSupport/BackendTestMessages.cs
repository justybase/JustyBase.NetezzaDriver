using System.Buffers.Binary;
using System.Text;

namespace JustyBase.NetezzaDriver.TestSupport;

/// <summary>
/// Builds byte-exact backend messages for replay fault injection. Every
/// message uses the Netezza framing observed on the wire: one message code,
/// a four-byte frame header (<c>-1</c>) and a four-byte payload length.
/// </summary>
public static class BackendTestMessages
{
    private const int FrameHeader = -1;

    public static byte[] CommandComplete(string tag = "SELECT 0")
        => Frame((byte)'C', Encoding.UTF8.GetBytes(tag + "\0"));

    public static byte[] ReadyForQuery()
        => Frame((byte)'Z', []);

    public static byte[] Success(string tag = "SELECT 0")
        => Concat(CommandComplete(tag), ReadyForQuery());

    public static byte[] Error(string message, string sqlState = "42S02", string severity = "ERROR", string? detail = null, string? hint = null)
        => Frame((byte)'E', Diagnostic(severity, sqlState, message, detail, hint));

    public static byte[] Notice(string message, string sqlState = "01000", string severity = "NOTICE", string? detail = null, string? hint = null)
        => Frame((byte)'N', Diagnostic(severity, sqlState, message, detail, hint));

    public static byte[] ErrorThenReady(string message, string sqlState = "42S02", string? detail = null, string? hint = null)
        => Concat(Error(message, sqlState, detail: detail, hint: hint), ReadyForQuery());

    public static byte[] NoticeThenSuccess(string message, string tag = "SELECT 0")
        => Concat(Notice(message), Success(tag));

    // EXTAB socket status codes carried inside 'U' / 'l' transfers.
    private const int ExtabSockData = 1;
    private const int ExtabSockError = 2;
    private const int ExtabSockDone = 3;

    /// <summary>
    /// Server asks the client to create a local unload destination ('u').
    /// The parser skips 22 bytes of fixed structure, then reads a 4-byte file
    /// name length and the UTF-8 file name.
    /// </summary>
    public static byte[] ExternalTableUnloadRequest(string fileName)
    {
        byte[] name = Encoding.UTF8.GetBytes(fileName);
        byte[] payload = new byte[22 + 4 + name.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(22, 4), name.Length);
        name.CopyTo(payload.AsSpan(26));
        return Frame((byte)'u', payload);
    }

    /// <summary>
    /// Server sends unload data for the file opened by a preceding 'u':
    /// one DATA block per chunk followed by DONE.
    /// </summary>
    public static byte[] ExternalTableUnloadData(params byte[][] chunks)
    {
        using var payload = new MemoryStream();
        foreach (byte[] chunk in chunks)
        {
            WriteInt32(payload, ExtabSockData);
            WriteInt32(payload, chunk.Length);
            payload.Write(chunk);
        }

        WriteInt32(payload, ExtabSockDone);
        return Frame((byte)'U', payload.ToArray());
    }

    /// <summary>
    /// Server reports an unload error inside the 'U' frame (EXTAB_SOCK_ERROR).
    /// </summary>
    public static byte[] ExternalTableUnloadError(string message, string errorObject)
    {
        byte[] messageBytes = Encoding.UTF8.GetBytes(message);
        byte[] objectBytes = Encoding.UTF8.GetBytes(errorObject);
        using var payload = new MemoryStream();
        WriteInt32(payload, ExtabSockError);
        WriteInt16(payload, messageBytes.Length);
        payload.Write(messageBytes);
        WriteInt16(payload, objectBytes.Length);
        payload.Write(objectBytes);
        return Frame((byte)'U', payload.ToArray());
    }

    /// <summary>
    /// Server asks the client to stream a local file into the query ('l').
    /// After the frame header the parser reads an unused int32 (the frame
    /// payload length), the NUL-terminated file name, host version, format and
    /// block size.
    /// </summary>
    public static byte[] ExternalTableLoadRequest(
        string fileName,
        int blockSize = 4096,
        int format = 0,
        int hostVersion = 1)
    {
        using var payload = new MemoryStream();
        payload.Write(Encoding.UTF8.GetBytes(fileName));
        payload.WriteByte(0);
        WriteInt32(payload, hostVersion);
        WriteInt32(payload, format);
        WriteInt32(payload, blockSize);
        return Frame((byte)'l', payload.ToArray());
    }

    /// <summary>
    /// Server sends a related log/bad/stats file notification ('e').
    /// The "logDirectoryLength" field is the byte count of the directory name
    /// including its NUL terminator; it is followed by the NUL-terminated simple
    /// file name, the log type and length-prefixed content chunks ending with
    /// a zero length.
    /// </summary>
    public static byte[] ExternalTableFileTransferLog(
        string logDirectory,
        string fileName,
        int logType,
        params byte[][] chunks)
    {
        byte[] directory = Encoding.UTF8.GetBytes(logDirectory);
        using var message = new MemoryStream();
        message.WriteByte((byte)'e');
        WriteInt32(message, FrameHeader);
        WriteInt32(message, directory.Length + 1);
        message.Write(directory);
        message.WriteByte(0);
        message.Write(Encoding.UTF8.GetBytes(fileName));
        message.WriteByte(0);
        WriteInt32(message, logType);
        foreach (byte[] chunk in chunks)
        {
            WriteInt32(message, chunk.Length);
            message.Write(chunk);
        }

        WriteInt32(message, 0);
        return message.ToArray();
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteInt16(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buffer, checked((short)value));
        stream.Write(buffer);
    }

    public static byte[] Frame(byte code, ReadOnlySpan<byte> payload)
    {
        byte[] message = new byte[9 + payload.Length];
        message[0] = code;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), FrameHeader);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(5), payload.Length);
        payload.CopyTo(message.AsSpan(9));
        return message;
    }

    public static byte[] Concat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts)
        {
            length += part.Length;
        }

        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }

    private static byte[] Diagnostic(string severity, string sqlState, string message, string? detail, string? hint)
    {
        var payload = new List<byte>(64);
        Append(payload, 'S', severity);
        Append(payload, 'C', sqlState);
        Append(payload, 'M', message);
        if (detail is not null)
        {
            Append(payload, 'D', detail);
        }
        if (hint is not null)
        {
            Append(payload, 'H', hint);
        }
        payload.Add(0);
        return payload.ToArray();
    }

    private static void Append(List<byte> payload, char code, string value)
    {
        payload.Add((byte)code);
        payload.AddRange(Encoding.UTF8.GetBytes(value));
        payload.Add(0);
    }
}
