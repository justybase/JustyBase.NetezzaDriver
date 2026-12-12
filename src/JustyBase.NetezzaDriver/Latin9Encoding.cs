using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// ISO-8859-15 (Latin-9) encoding. Unlike Latin-1 it contains the euro sign
/// and several French/Finlandic letters that the missing code points freed.
/// Implemented directly instead of via <c>Encoding.GetEncoding("ISO-8859-15")</c>
/// so the driver needs no CodePages provider registration or package.
/// Decoding is total (every byte maps to exactly one char); encoding falls
/// back to '?' for characters Latin-9 cannot represent.
/// </summary>
internal sealed class Latin9Encoding : Encoding
{
    internal static readonly Latin9Encoding Instance = new();

    private static readonly char[] DecodeTable = BuildDecodeTable();
    // int (not sbyte) so bytes >= 0x80 are not mistaken for the -1 sentinel.
    private static readonly int[] EncodeTable = BuildEncodeTable();

    private Latin9Encoding()
    {
    }

    public override string WebName => "iso-8859-15";

    public override string EncodingName => "ISO 8859-15 (Latin-9)";

    public override int GetByteCount(char[] chars, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(chars);
        return GetByteCount(chars.AsSpan(index, count));
    }

    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
    {
        ArgumentNullException.ThrowIfNull(chars);
        ArgumentNullException.ThrowIfNull(bytes);
        return GetBytes(chars.AsSpan(charIndex, charCount), bytes.AsSpan(byteIndex));
    }

    public override int GetCharCount(byte[] bytes, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return GetCharCount(bytes.AsSpan(index, count));
    }

    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(chars);
        return GetChars(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex));
    }

    public override int GetMaxByteCount(int charCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(charCount);
        return charCount == 0 ? 1 : charCount;
    }

    public override int GetMaxCharCount(int byteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        return byteCount == 0 ? 1 : byteCount;
    }

    public override int GetByteCount(ReadOnlySpan<char> chars) => chars.Length;

    public override int GetBytes(ReadOnlySpan<char> chars, Span<byte> bytes)
    {
        int written = 0;
        for (int i = 0; i < chars.Length && written < bytes.Length; i++)
        {
            char c = chars[i];
            int b = c < EncodeTable.Length ? EncodeTable[c] : -1;
            if (b < 0)
            {
                // One replacement byte per unrepresentable scalar; a
                // surrogate pair is one scalar, so skip the low surrogate.
                bytes[written++] = (byte)'?';
                if (char.IsHighSurrogate(c) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
                    i++;
                continue;
            }

            bytes[written++] = (byte)b;
        }

        return written;
    }

    public override int GetCharCount(ReadOnlySpan<byte> bytes) => bytes.Length;

    public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars)
    {
        int count = Math.Min(bytes.Length, chars.Length);
        for (int i = 0; i < count; i++)
            chars[i] = DecodeTable[bytes[i]];
        return count;
    }

    private static char[] BuildDecodeTable()
    {
        var table = new char[256];
        for (int i = 0; i < table.Length; i++)
            table[i] = (char)i;

        // The eight code points where ISO-8859-15 differs from ISO-8859-1.
        table[0xA4] = '\u20AC'; // EURO SIGN
        table[0xA6] = '\u0160'; // LATIN CAPITAL LETTER S WITH CARON
        table[0xA8] = '\u0161'; // LATIN SMALL LETTER S WITH CARON
        table[0xB4] = '\u017D'; // LATIN CAPITAL LETTER Z WITH CARON
        table[0xB8] = '\u017E'; // LATIN SMALL LETTER Z WITH CARON
        table[0xBC] = '\u0152'; // LATIN CAPITAL LIGATURE OE
        table[0xBD] = '\u0153'; // LATIN SMALL LIGATURE OE
        table[0xBE] = '\u0178'; // LATIN CAPITAL LETTER Y WITH DIAERESIS

        return table;
    }

    private static int[] BuildEncodeTable()
    {
        var table = new int[char.MaxValue + 1];
        Array.Fill(table, -1);
        for (int i = 0; i < DecodeTable.Length; i++)
            table[DecodeTable[i]] = i;
        return table;
    }
}
