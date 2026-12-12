using JustyBase.NetezzaDriver.StringPool;
using System.Globalization;
using System.Text;

internal static class NzConnectionHelpers
{
    internal static readonly Encoding ClientEncoding = Encoding.UTF8;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Decodes a JSON/JSONB/JSONPATH value. NPS 11.2 has no declared encoding
    /// for these types: a value whose characters all exist in Latin-9 is sent
    /// in Latin-9, otherwise the whole value is sent in UTF-8, with no marker.
    /// Valid UTF-8 therefore wins; anything else is Latin-9. (A Latin-9 value
    /// that is also valid UTF-8 reads as UTF-8 — the bytes cannot distinguish
    /// the two, and no decoding can.)
    /// </summary>
    internal static string DecodeJsonText(ReadOnlySpan<byte> data)
    {
        try
        {
            return StrictUtf8.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return JustyBase.NetezzaDriver.Latin9Encoding.Instance.GetString(data);
        }
    }

    // NPS 11.2 releases JSON/JSONB/JSONPATH values only to clients announcing
    // CLIENT_VERSION Release 11.2 or later; below that it fails the statement
    // with "Client does not support JSON datatype". 12.0.5.0 is the version
    // the other pure drivers announce and is accepted by NPS 7.2 as well.
    internal const string NZPY_CLIENT_VERSION = "Release 12.0.5.0";

    //add pooling ? 
    internal static string TextRecv(byte[] data, int offset, int length, Sylvan? sp)
    {
        // Clamping is deliberate: a caller asking for more bytes than the buffer
        // holds gets the rest of the buffer rather than an exception. Pinned by
        // TextRecv_ClampsLengthToTheAvailableBuffer.
        if (length + offset > data.Length)
        {
            length = data.Length - offset;
        }

        if (sp is not null)
        {
            return sp.GetString(data.AsSpan(offset, length), ClientEncoding);
        }
        else
        {
            return ClientEncoding.GetString(data, offset, length);
        }
    }

    /// <summary>
    /// SELECT * FROM SYSTEM.ADMIN._T_PROC ORDER BY ROWID LIMIT 1000
    /// </summary>
    /// <param name="data"></param>
    /// <param name="offset"></param>
    /// <param name="length"></param>
    /// <returns></returns>
    internal static string ByteaRecv(byte[] data, int offset, int length)
    {
        //byte[] result = new byte[length];
        //Array.Copy(data, offset, result, 0, length);
        //return result;
        return Encoding.ASCII.GetString(data, offset, length);
    }

    /// <summary>
    /// Decodes a Netezza VARBINARY text cell (`X'&lt;hex&gt;'`) into bytes.
    /// "\\x&lt;hex&gt;" is accepted too; anything else is kept verbatim.
    /// </summary>
    internal static byte[] VarbinaryInTyped(byte[] data, int offset, int length)
    {
        if (length < 0 || offset < 0 || offset + length > data.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        ReadOnlySpan<byte> raw = new ReadOnlySpan<byte>(data, offset, length);
        int start = 0;
        int end = raw.Length;
        while (start < end && raw[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        while (end > start && raw[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') end--;
        ReadOnlySpan<byte> text = raw.Slice(start, end - start);

        ReadOnlySpan<byte> hex = default;
        bool isHex = false;
        if (text.Length >= 3 && (text[0] == (byte)'X' || text[0] == (byte)'x') && text[1] == (byte)'\'' && text[^1] == (byte)'\'')
        {
            hex = text.Slice(2, text.Length - 3);
            isHex = true;
        }
        else if (text.Length >= 2 && text[0] == (byte)'\\' && (text[1] == (byte)'x' || text[1] == (byte)'X'))
        {
            hex = text.Slice(2);
            isHex = true;
        }

        if (isHex)
        {
            return HexToBytes(hex) ?? raw.ToArray();
        }
        return raw.ToArray();
    }

    private static byte[]? HexToBytes(ReadOnlySpan<byte> hex)
    {
        if ((hex.Length & 1) != 0) return null;
        var result = new byte[hex.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            int hi = HexValue(hex[i * 2]);
            int lo = HexValue(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0) return null;
            result[i] = (byte)((hi << 4) | lo);
        }
        return result;
    }

    private static int HexValue(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1,
    };

    internal static bool BoolRecvTyped(byte[] data, int offset, int length)
    {
        return data[offset] == 116; // ASCII for 't'= (byte)'t', (byte)'f' = 102
    }

    //change to sbyte ?, OID 2500
    internal static Int16 ByteRecvTyped(byte[] data, int offset, int length)
    {
        //Int16 to be in pair with ODBC
        return (Int16)SByte.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    internal static long Int8RecvTyped(byte[] data, int offset, int length)
    {
        return long.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    internal static Int16 Int2RecvTyped(byte[] data, int offset, int length)
    {
        return Int16.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    internal static int Int4RecvTyped(byte[] data, int offset, int length)
    {
        return Int32.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    internal static float Float4RecvTyped(byte[] data, int offset, int length)
    {
        return float.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    internal static double Float8RecvTyped(byte[] data, int offset, int length)
    {
        return double.Parse(data.AsSpan().Slice(offset, length), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Converts PostgreSQL numeric format to C# decimal
    /// occurs for SELECT 3.14::NUMERIC(10,4)
    /// </summary>
    internal static decimal NumericInTyped(byte[] data, int offset, int length)
    {
        var sp = new ReadOnlySpan<byte>(data, offset, length);
        return decimal.Parse(sp, CultureInfo.InvariantCulture);
    }

    // Receives timestamp with timezone as integer from PostgreSQL data stream
    //private object TimestamptzRecvInteger(byte[] data, int offset, int length)
    //{
    //    Debug.Fail("TimestamptzRecvInteger usage");
    //    //
    //    //return Encoding.UTF8.GetString(data, offset, length);
    //    return Encoding.ASCII.GetString(data, offset, length);
    //}

    // Converts C# decimal to PostgreSQL numeric format
    //private byte[] NumericOut(decimal d)
    //{
    //    Debug.Assert(false);
    //    //Encoding.ASCII ?
    //    return _clientEncoding.GetBytes(d.ToString(CultureInfo.InvariantCulture));
    //}

    /// <summary>
    /// Receives interval as integer from PostgreSQL data stream
    /// SELECT '5 hours 41 minutes  15 sec'::interval
    /// </summary>
    internal static string IntervalRecvInteger(byte[] data, int offset, int length)
    {
        return Encoding.ASCII.GetString(data, offset, length);
    }

    /// <summary>
    /// Receives UUID from data stream
    /// </summary>
    internal static Guid UuidRecvTyped(byte[] data, int offset, int length)
    {
        if (length != 16)
        {
            throw new ArgumentException("UUID must be exactly 16 bytes");
        }
        return new Guid(data.AsSpan().Slice(offset, length));
    }

}
