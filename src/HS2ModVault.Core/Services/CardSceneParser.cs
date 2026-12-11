using System.Buffers.Binary;
using System.Text;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class CardSceneParser
{
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    // Length-prefixed Illusion markers (BinaryWriter 7-bit string length + UTF-8 bytes)
    private static readonly byte[] AisCharaMarker = BuildLengthPrefixedUtf8("【AIS_Chara】");
    private static readonly byte[] AisClothesMarker = BuildLengthPrefixedUtf8("【AIS_Clothes】");
    private static readonly byte[] KkExMarker = BuildLengthPrefixedUtf8("KKEx");

    private static readonly HashSet<string> ExplicitGuidKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModID",
        "GUID",
        "ModGUID",
        "BodyGUID",
        "PenisGUID",
        "BallsGUID",
        "ShaderGUID"
    };

    private static readonly HashSet<string> IgnoredPlaceholderGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "default",
        "none",
        "null",
        "com.deathweasel.bepinex.uncensorselector.default",
        "com.deathweasel.bepinex.uncensorselector.default.body",
        "com.deathweasel.bepinex.uncensorselector.default.penis",
        "com.deathweasel.bepinex.uncensorselector.default.balls"
    };

    private static byte[] BuildLengthPrefixedUtf8(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var result = new byte[utf8.Length + 1];
        result[0] = (byte)utf8.Length;
        Buffer.BlockCopy(utf8, 0, result, 1, utf8.Length);
        return result;
    }

    public ParsedCardInfo ParseFile(
        string filePath,
        string rootPath,
        IReadOnlySet<string>? knownModGuids = null,
        IReadOnlySet<string>? knownAssetBundles = null)
    {
        var relPath = Path.GetRelativePath(rootPath, filePath);
        var defaultName = Path.GetFileNameWithoutExtension(filePath);
        long size = 0;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = fs.Length;

            if (!TrySkipPngToPayload(fs, out long payloadStart))
            {
                return new ParsedCardInfo(
                    filePath, relPath, size, CardAssetType.Unknown, defaultName, 0,
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
                    "Not a valid PNG file");
            }

            long remaining = fs.Length - payloadStart;
            if (remaining < 16)
            {
                return new ParsedCardInfo(
                    filePath, relPath, size, CardAssetType.PlainPng, defaultName, 0,
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            }

            var payload = new byte[remaining];
            fs.ReadExactly(payload, 0, payload.Length);

            return ParsePayload(filePath, relPath, size, defaultName, payload, knownModGuids, knownAssetBundles);
        }
        catch (Exception ex)
        {
            return new ParsedCardInfo(
                filePath, relPath, size, CardAssetType.Unknown, defaultName, 0,
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TrySkipPngToPayload(FileStream fs, out long payloadStart)
    {
        payloadStart = 0;
        if (fs.Length < 24)
            return false;

        Span<byte> sig = stackalloc byte[8];
        fs.ReadExactly(sig);
        if (!sig.SequenceEqual(PngSignature))
            return false;

        Span<byte> chunkHeader = stackalloc byte[8];
        while (fs.Position + 8 <= fs.Length)
        {
            fs.ReadExactly(chunkHeader);
            uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            bool isIend = chunkHeader[4] == (byte)'I'
                       && chunkHeader[5] == (byte)'E'
                       && chunkHeader[6] == (byte)'N'
                       && chunkHeader[7] == (byte)'D';

            long nextPos = fs.Position + chunkLen + 4;
            if (nextPos > fs.Length)
                return false;

            fs.Seek(chunkLen + 4, SeekOrigin.Current);
            if (isIend)
            {
                payloadStart = fs.Position;
                return true;
            }
        }

        return false;
    }

    private static ParsedCardInfo ParsePayload(
        string filePath,
        string relPath,
        long size,
        string defaultName,
        byte[] payload,
        IReadOnlySet<string>? knownModGuids,
        IReadOnlySet<string>? knownAssetBundles)
    {
        var span = payload.AsSpan();
        var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plugins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var assetType = DetectAssetType(span, relPath);
        string displayName = defaultName;
        int embeddedCharaCount = 0;

        // 1. Parse Coordinate card header name if applicable
        if (assetType == CardAssetType.CoordinateCard)
        {
            var coordName = TryReadCoordinateName(span);
            if (!string.IsNullOrWhiteSpace(coordName))
                displayName = coordName;
        }

        // 2. Find and parse EVERY 【AIS_Chara】 BlockHeader (standalone character card OR embedded characters inside Studio scenes)
        int searchOffset = 0;
        while (searchOffset < span.Length)
        {
            int idx = span[searchOffset..].IndexOf(AisCharaMarker);
            if (idx < 0)
                break;

            int markerPos = searchOffset + idx;
            embeddedCharaCount++;

            if (TryParseAisCharaBlock(span, markerPos, out string? charaName, out ReadOnlySpan<byte> kkExBlock))
            {
                if (assetType == CardAssetType.CharacterCard && !string.IsNullOrWhiteSpace(charaName))
                    displayName = charaName;

                if (!kkExBlock.IsEmpty && MiniMessagePackReader.TryDecode(kkExBlock, out var kkExObj))
                {
                    ExtractFromKkExDictionary(kkExObj, guids, bundles, plugins, knownModGuids, knownAssetBundles);
                }
            }

            searchOffset = markerPos + AisCharaMarker.Length;
        }

        // 3. Find and parse length-prefixed "KKEx" tail blocks (Coordinate cards & Studio scenes)
        searchOffset = 0;
        while (searchOffset < span.Length)
        {
            int idx = span[searchOffset..].IndexOf(KkExMarker);
            if (idx < 0)
                break;

            int markerPos = searchOffset + idx;
            int afterMarker = markerPos + KkExMarker.Length;

            if (afterMarker + 8 <= span.Length)
            {
                int extVersion = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(afterMarker, 4));
                int extLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(afterMarker + 4, 4));

                if (extVersion is >= 1 and <= 10 && extLength > 0 && afterMarker + 8 + extLength <= span.Length)
                {
                    var kkExSlice = span.Slice(afterMarker + 8, extLength);
                    if (MiniMessagePackReader.TryDecode(kkExSlice, out var kkExObj))
                    {
                        ExtractFromKkExDictionary(kkExObj, guids, bundles, plugins, knownModGuids, knownAssetBundles);
                        searchOffset = afterMarker + 8 + extLength;
                        continue;
                    }
                }
            }

            searchOffset = markerPos + KkExMarker.Length;
        }

        if (assetType == CardAssetType.Unknown && (guids.Count > 0 || plugins.Count > 0))
            assetType = embeddedCharaCount > 0 ? CardAssetType.StudioScene : CardAssetType.Unknown;

        return new ParsedCardInfo(
            FilePath: filePath,
            RelativePath: relPath,
            SizeBytes: size,
            AssetType: assetType,
            DisplayName: displayName,
            EmbeddedCharacterCount: assetType == CardAssetType.StudioScene ? embeddedCharaCount : 0,
            ReferencedGuids: guids.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList(),
            ReferencedAssetBundles: bundles.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList(),
            KkExPlugins: plugins.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
        );
    }

    private static CardAssetType DetectAssetType(ReadOnlySpan<byte> payload, string relPath)
    {
        if (payload.Length >= 4 + AisCharaMarker.Length &&
            payload.Slice(4, AisCharaMarker.Length).SequenceEqual(AisCharaMarker))
        {
            return CardAssetType.CharacterCard;
        }

        if (payload.Length >= 4 + AisClothesMarker.Length &&
            payload.Slice(4, AisClothesMarker.Length).SequenceEqual(AisClothesMarker))
        {
            return CardAssetType.CoordinateCard;
        }

        // Studio scenes start with a 7-bit length-prefixed version string like "1.0.0" or "1.1.0"
        int p = 0;
        if (TryRead7BitString(payload, ref p, out var ver) &&
            ver.Length is >= 3 and <= 12 &&
            char.IsDigit(ver[0]) && ver.Contains('.'))
        {
            return CardAssetType.StudioScene;
        }

        var lowerRel = relPath.ToLowerInvariant();
        if (lowerRel.Contains("studio\\scene") || lowerRel.Contains("studio/scene"))
            return CardAssetType.StudioScene;
        if (lowerRel.Contains("coordinate"))
            return CardAssetType.CoordinateCard;
        if (lowerRel.Contains("chara"))
            return CardAssetType.CharacterCard;

        return CardAssetType.Unknown;
    }

    private static string? TryReadCoordinateName(ReadOnlySpan<byte> payload)
    {
        int pos = 4 + AisClothesMarker.Length;
        if (!TryRead7BitString(payload, ref pos, out _)) return null; // version
        if (pos + 4 > payload.Length) return null;
        pos += 4; // language
        if (!TryRead7BitString(payload, ref pos, out var coordName)) return null;
        return coordName.Trim();
    }

    private static bool TryParseAisCharaBlock(
        ReadOnlySpan<byte> payload,
        int markerPos,
        out string? charaFullName,
        out ReadOnlySpan<byte> kkExBlock)
    {
        charaFullName = null;
        kkExBlock = ReadOnlySpan<byte>.Empty;

        int pos = markerPos + AisCharaMarker.Length;
        if (!TryRead7BitString(payload, ref pos, out _)) return false; // loadVersion
        if (pos + 4 > payload.Length) return false;
        pos += 4; // language
        if (!TryRead7BitString(payload, ref pos, out _)) return false; // userID
        if (!TryRead7BitString(payload, ref pos, out _)) return false; // dataID

        if (pos + 4 > payload.Length) return false;
        int blockHeaderSize = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
        pos += 4;

        if (blockHeaderSize <= 0 || pos + blockHeaderSize + 8 > payload.Length)
            return false;

        var headerSlice = payload.Slice(pos, blockHeaderSize);
        pos += blockHeaderSize;

        long totalDataSize = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
        pos += 8;
        int baseDataOffset = pos;

        if (totalDataSize <= 0 || baseDataOffset >= payload.Length)
            return false;

        if (!MiniMessagePackReader.TryDecode(headerSlice, out var headerObj))
            return false;

        if (headerObj is not Dictionary<string, object?> headerMap ||
            !headerMap.TryGetValue("lstInfo", out var lstObj) ||
            lstObj is not List<object?> lstInfo)
        {
            return false;
        }

        foreach (var entryObj in lstInfo)
        {
            if (entryObj is not Dictionary<string, object?> info)
                continue;

            var name = info.TryGetValue("name", out var nObj) ? nObj?.ToString() : null;
            if (string.IsNullOrEmpty(name))
                continue;

            long blockPos = info.TryGetValue("pos", out var pObj) && pObj is long lp ? lp : -1;
            long blockSize = info.TryGetValue("size", out var sObj) && sObj is long ls ? ls : -1;

            if (blockPos < 0 || blockSize <= 0 || baseDataOffset + blockPos + blockSize > payload.Length)
                continue;

            var blockSlice = payload.Slice(baseDataOffset + (int)blockPos, (int)blockSize);

            if (name.Equals("KKEx", StringComparison.OrdinalIgnoreCase))
            {
                kkExBlock = blockSlice;
            }
            else if (name.Equals("Parameter", StringComparison.OrdinalIgnoreCase) && charaFullName is null)
            {
                if (MiniMessagePackReader.TryDecode(blockSlice, out var paramObj) &&
                    paramObj is Dictionary<string, object?> paramMap &&
                    paramMap.TryGetValue("fullname", out var fnObj))
                {
                    charaFullName = fnObj?.ToString()?.Trim();
                }
            }
        }

        return true;
    }

    private static void ExtractFromKkExDictionary(
        object? rootObj,
        HashSet<string> guids,
        HashSet<string> bundles,
        HashSet<string> plugins,
        IReadOnlySet<string>? knownModGuids,
        IReadOnlySet<string>? knownAssetBundles)
    {
        if (rootObj is not Dictionary<string, object?> topMap)
            return;

        foreach (var (pluginId, pluginDataObj) in topMap)
        {
            if (!string.IsNullOrWhiteSpace(pluginId))
                plugins.Add(pluginId.Trim());

            bool isAutoResolver = pluginId.Contains("universalautoresolver", StringComparison.OrdinalIgnoreCase)
                               || pluginId.Contains("sideloader", StringComparison.OrdinalIgnoreCase);
            bool isUncensor = pluginId.Contains("uncensorselector", StringComparison.OrdinalIgnoreCase);

            object? dataPayload = UnwrapPluginData(pluginDataObj);
            if (dataPayload is not null)
            {
                WalkNode(dataPayload, isAutoResolver, isUncensor, 0, guids, bundles, knownModGuids, knownAssetBundles);
            }
        }
    }

    private static object? UnwrapPluginData(object? pluginDataObj)
    {
        // PluginData serialized as [version, data]
        if (pluginDataObj is List<object?> list && list.Count >= 2)
            return list[1];

        // PluginData serialized as {"version": ..., "data": ...}
        if (pluginDataObj is Dictionary<string, object?> map)
        {
            if (map.TryGetValue("data", out var inner))
                return inner;
            return map;
        }

        return pluginDataObj;
    }

    private static void WalkNode(
        object? node,
        bool isAutoResolver,
        bool isUncensor,
        int depth,
        HashSet<string> guids,
        HashSet<string> bundles,
        IReadOnlySet<string>? knownModGuids,
        IReadOnlySet<string>? knownAssetBundles)
    {
        if (node is null || depth > 24)
            return;

        switch (node)
        {
            case Dictionary<string, object?> map:
                foreach (var (key, val) in map)
                {
                    if (val is string strVal)
                    {
                        var trimmed = strVal.Trim();
                        if (ExplicitGuidKeys.Contains(key))
                        {
                            TryAddGuid(trimmed, guids);
                        }
                        else
                        {
                            CheckGeneralString(trimmed, guids, bundles, knownModGuids, knownAssetBundles);
                        }
                    }
                    else if (val is byte[] bytes)
                    {
                        // BepisPlugins stores ResolveInfo lists and MaterialEditor tables as nested MessagePack byte[]
                        if (bytes.Length is >= 2 and <= 10_000_000 && MiniMessagePackReader.TryDecode(bytes, out var nested))
                        {
                            WalkNode(nested, isAutoResolver, isUncensor, depth + 1, guids, bundles, knownModGuids, knownAssetBundles);
                        }
                    }
                    else
                    {
                        WalkNode(val, isAutoResolver, isUncensor, depth + 1, guids, bundles, knownModGuids, knownAssetBundles);
                    }
                }
                break;

            case List<object?> list:
                // Handle ResolveInfo serialized as positional array [ModID, Slot, LocalSlot, ...]
                if (isAutoResolver && list.Count is >= 2 and <= 10 && list[0] is string firstStr && list[1] is long)
                {
                    TryAddGuid(firstStr.Trim(), guids);
                }

                foreach (var item in list)
                {
                    if (item is byte[] bytes)
                    {
                        if (bytes.Length is >= 2 and <= 10_000_000 && MiniMessagePackReader.TryDecode(bytes, out var nested))
                        {
                            WalkNode(nested, isAutoResolver, isUncensor, depth + 1, guids, bundles, knownModGuids, knownAssetBundles);
                        }
                    }
                    else if (item is string s)
                    {
                        CheckGeneralString(s.Trim(), guids, bundles, knownModGuids, knownAssetBundles);
                    }
                    else
                    {
                        WalkNode(item, isAutoResolver, isUncensor, depth + 1, guids, bundles, knownModGuids, knownAssetBundles);
                    }
                }
                break;

            case string str:
                CheckGeneralString(str.Trim(), guids, bundles, knownModGuids, knownAssetBundles);
                break;
        }
    }

    private static void TryAddGuid(string candidate, HashSet<string> guids)
    {
        if (candidate.Length is < 2 or > 200)
            return;
        if (candidate.Contains('\n') || candidate.Contains('\r'))
            return;
        if (IgnoredPlaceholderGuids.Contains(candidate))
            return;

        guids.Add(candidate);
    }

    private static void CheckGeneralString(
        string candidate,
        HashSet<string> guids,
        HashSet<string> bundles,
        IReadOnlySet<string>? knownModGuids,
        IReadOnlySet<string>? knownAssetBundles)
    {
        if (candidate.Length is < 2 or > 300)
            return;

        if (knownModGuids is not null && knownModGuids.Contains(candidate))
        {
            guids.Add(candidate);
            return;
        }

        if (candidate.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = candidate.Replace('\\', '/').ToLowerInvariant();
            if (normalized.StartsWith("abdata/", StringComparison.Ordinal))
                normalized = normalized[7..];

            if (knownAssetBundles is null || knownAssetBundles.Contains(normalized))
                bundles.Add(normalized);
        }
    }

    private static bool TryRead7BitString(ReadOnlySpan<byte> data, ref int pos, out string value)
    {
        value = string.Empty;
        int length = 0;
        int shift = 0;

        while (true)
        {
            if (pos >= data.Length || shift >= 35)
                return false;

            byte b = data[pos++];
            length |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;
            shift += 7;
        }

        if (length < 0 || length > 262_144 || pos + length > data.Length)
            return false;

        value = Encoding.UTF8.GetString(data.Slice(pos, length));
        pos += length;
        return true;
    }
}