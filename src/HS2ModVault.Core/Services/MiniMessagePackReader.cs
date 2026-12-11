using System.Buffers.Binary;
using System.Text;

namespace HS2ModVault.Core.Services;

/// <summary>
/// Zero-dependency, fault-tolerant read-only MessagePack decoder for Illusion BlockHeader &amp; ExtensibleSaveFormat (KKEx) blobs.
/// </summary>
public static class MiniMessagePackReader
{
    private const int MaxDepth = 32;
    private const int MaxCollectionItems = 250_000;

    public static bool TryDecode(ReadOnlySpan<byte> data, out object? value)
    {
        value = null;
        if (data.Length == 0)
            return false;

        int pos = 0;
        if (!TryReadValue(data, ref pos, 0, out value))
            return false;

        return true;
    }

    private static bool TryReadValue(ReadOnlySpan<byte> data, ref int pos, int depth, out object? value)
    {
        value = null;
        if (depth > MaxDepth || pos >= data.Length)
            return false;

        byte code = data[pos++];

        // Positive fixint (0x00 - 0x7F)
        if (code <= 0x7F)
        {
            value = (long)code;
            return true;
        }

        // FixMap (0x80 - 0x8F)
        if (code is >= 0x80 and <= 0x8F)
            return TryReadMap(data, ref pos, code & 0x0F, depth + 1, out value);

        // FixArray (0x90 - 0x9F)
        if (code is >= 0x90 and <= 0x9F)
            return TryReadArray(data, ref pos, code & 0x0F, depth + 1, out value);

        // FixStr (0xA0 - 0xBF)
        if (code is >= 0xA0 and <= 0xBF)
            return TryReadString(data, ref pos, code & 0x1F, out value);

        // Negative fixint (0xE0 - 0xFF)
        if (code >= 0xE0)
        {
            value = (long)(sbyte)code;
            return true;
        }

        switch (code)
        {
            case 0xC0: value = null; return true;
            case 0xC2: value = false; return true;
            case 0xC3: value = true; return true;

            // Binary
            case 0xC4: return TryReadU8(data, ref pos, out int b8) && TryReadBytes(data, ref pos, b8, out value);
            case 0xC5: return TryReadU16(data, ref pos, out int b16) && TryReadBytes(data, ref pos, b16, out value);
            case 0xC6: return TryReadU32(data, ref pos, out int b32) && TryReadBytes(data, ref pos, b32, out value);

            // Ext (1 type byte + N data bytes)
            case 0xC7: return TryReadU8(data, ref pos, out int e8) && TrySkipExt(data, ref pos, e8, out value);
            case 0xC8: return TryReadU16(data, ref pos, out int e16) && TrySkipExt(data, ref pos, e16, out value);
            case 0xC9: return TryReadU32(data, ref pos, out int e32) && TrySkipExt(data, ref pos, e32, out value);

            // Floats
            case 0xCA:
                if (pos + 4 > data.Length) return false;
                value = (double)BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos, 4));
                pos += 4;
                return true;
            case 0xCB:
                if (pos + 8 > data.Length) return false;
                value = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(pos, 8));
                pos += 8;
                return true;

            // Unsigned ints
            case 0xCC:
                if (pos + 1 > data.Length) return false;
                value = (long)data[pos++];
                return true;
            case 0xCD:
                if (pos + 2 > data.Length) return false;
                value = (long)BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                pos += 2;
                return true;
            case 0xCE:
                if (pos + 4 > data.Length) return false;
                value = (long)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                pos += 4;
                return true;
            case 0xCF:
                if (pos + 8 > data.Length) return false;
                value = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos, 8));
                pos += 8;
                return true;

            // Signed ints
            case 0xD0:
                if (pos + 1 > data.Length) return false;
                value = (long)(sbyte)data[pos++];
                return true;
            case 0xD1:
                if (pos + 2 > data.Length) return false;
                value = (long)BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2));
                pos += 2;
                return true;
            case 0xD2:
                if (pos + 4 > data.Length) return false;
                value = (long)BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos, 4));
                pos += 4;
                return true;
            case 0xD3:
                if (pos + 8 > data.Length) return false;
                value = BinaryPrimitives.ReadInt64BigEndian(data.Slice(pos, 8));
                pos += 8;
                return true;

            // FixExt
            case 0xD4: return TrySkipExt(data, ref pos, 1, out value);
            case 0xD5: return TrySkipExt(data, ref pos, 2, out value);
            case 0xD6: return TrySkipExt(data, ref pos, 4, out value);
            case 0xD7: return TrySkipExt(data, ref pos, 8, out value);
            case 0xD8: return TrySkipExt(data, ref pos, 16, out value);

            // Strings
            case 0xD9: return TryReadU8(data, ref pos, out int s8) && TryReadString(data, ref pos, s8, out value);
            case 0xDA: return TryReadU16(data, ref pos, out int s16) && TryReadString(data, ref pos, s16, out value);
            case 0xDB: return TryReadU32(data, ref pos, out int s32) && TryReadString(data, ref pos, s32, out value);

            // Arrays
            case 0xDC: return TryReadU16(data, ref pos, out int a16) && TryReadArray(data, ref pos, a16, depth + 1, out value);
            case 0xDD: return TryReadU32(data, ref pos, out int a32) && TryReadArray(data, ref pos, a32, depth + 1, out value);

            // Maps
            case 0xDE: return TryReadU16(data, ref pos, out int m16) && TryReadMap(data, ref pos, m16, depth + 1, out value);
            case 0xDF: return TryReadU32(data, ref pos, out int m32) && TryReadMap(data, ref pos, m32, depth + 1, out value);

            default:
                return false;
        }
    }

    private static bool TryReadU8(ReadOnlySpan<byte> data, ref int pos, out int len)
    {
        len = 0;
        if (pos + 1 > data.Length) return false;
        len = data[pos++];
        return true;
    }

    private static bool TryReadU16(ReadOnlySpan<byte> data, ref int pos, out int len)
    {
        len = 0;
        if (pos + 2 > data.Length) return false;
        len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        return true;
    }

    private static bool TryReadU32(ReadOnlySpan<byte> data, ref int pos, out int len)
    {
        len = 0;
        if (pos + 4 > data.Length) return false;
        uint raw = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        if (raw > int.MaxValue) return false;
        len = (int)raw;
        pos += 4;
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> data, ref int pos, int len, out object? value)
    {
        value = null;
        if (len < 0 || pos + len > data.Length) return false;
        value = Encoding.UTF8.GetString(data.Slice(pos, len));
        pos += len;
        return true;
    }

    private static bool TryReadBytes(ReadOnlySpan<byte> data, ref int pos, int len, out object? value)
    {
        value = null;
        if (len < 0 || pos + len > data.Length) return false;
        value = data.Slice(pos, len).ToArray();
        pos += len;
        return true;
    }

    private static bool TrySkipExt(ReadOnlySpan<byte> data, ref int pos, int len, out object? value)
    {
        value = null;
        if (len < 0 || pos + 1 + len > data.Length) return false;
        pos += 1 + len; // type byte + payload
        return true;
    }

    private static bool TryReadArray(ReadOnlySpan<byte> data, ref int pos, int count, int depth, out object? value)
    {
        value = null;
        if (count < 0 || count > MaxCollectionItems) return false;
        var list = new List<object?>(Math.Min(count, 1024));
        for (int i = 0; i < count; i++)
        {
            if (!TryReadValue(data, ref pos, depth, out var item))
                return false;
            list.Add(item);
        }
        value = list;
        return true;
    }

    private static bool TryReadMap(ReadOnlySpan<byte> data, ref int pos, int count, int depth, out object? value)
    {
        value = null;
        if (count < 0 || count > MaxCollectionItems) return false;
        var dict = new Dictionary<string, object?>(Math.Min(count, 1024), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadValue(data, ref pos, depth, out var k))
                return false;
            if (!TryReadValue(data, ref pos, depth, out var v))
                return false;
            var keyStr = k?.ToString() ?? string.Empty;
            dict[keyStr] = v;
        }
        value = dict;
        return true;
    }
}