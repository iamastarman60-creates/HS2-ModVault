using System.Collections.Concurrent;
using System.Diagnostics;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class ModUsageAnalyzer
{
    private readonly ModArchiveScanner _modScanner = new();
    private readonly CardSceneParser _cardParser = new();

    private static bool IsProtectedCategory(ModUsageCategory category) =>
        category is ModUsageCategory.Shader or ModUsageCategory.Uncensor or ModUsageCategory.Map;

    public async Task<UsageAnalysisReport> AnalyzeAsync(
        string gameRootPath,
        int maxDegreeOfParallelism = 6,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default,
        string? modsDirectoryOverride = null)
    {
        var sw = Stopwatch.StartNew();

        // 1. Index all mods (primary GUIDs + UncensorSelector sub-GUIDs + .unity3d bundle paths)
        var (mods, _) = await _modScanner.ScanAsync(
            gameRootPath, maxDegreeOfParallelism, progress, ct, modsDirectoryOverride);

        var knownGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bundleToModGuids = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var knownBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods.Where(m => !m.IsWrongGame))
        {
            if (!string.IsNullOrWhiteSpace(mod.Guid))
                knownGuids.Add(mod.Guid!);

            if (mod.AdditionalGuids is not null)
            {
                foreach (var sub in mod.AdditionalGuids)
                    knownGuids.Add(sub);
            }

            if (mod.AssetBundlePaths is not null && !string.IsNullOrWhiteSpace(mod.Guid))
            {
                foreach (var b in mod.AssetBundlePaths)
                {
                    knownBundles.Add(b);
                    if (!bundleToModGuids.TryGetValue(b, out var list))
                    {
                        list = new List<string>();
                        bundleToModGuids[b] = list;
                    }
                    if (!list.Contains(mod.Guid!, StringComparer.OrdinalIgnoreCase))
                        list.Add(mod.Guid!);
                }
            }
        }

        // 2. Scan UserData PNGs
        var userDataDir = Path.Combine(gameRootPath, "UserData");
        var pngFiles = Directory.Exists(userDataDir)
            ? Directory.EnumerateFiles(userDataDir, "*.png", SearchOption.AllDirectories).ToList()
            : new List<string>();

        var parsedBag = new ConcurrentBag<ParsedCardInfo>();
        int totalPngs = pngFiles.Count;
        int donePngs = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxDegreeOfParallelism, 1, 16),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(pngFiles, parallelOptions, (pngPath, token) =>
        {
            token.ThrowIfCancellationRequested();
            var info = _cardParser.ParseFile(pngPath, userDataDir, knownGuids, knownBundles);
            parsedBag.Add(info);

            int done = Interlocked.Increment(ref donePngs);
            if (done == totalPngs || done % 100 == 0)
            {
                progress?.Report(new ScanProgress("Parsing UserData cards & scenes", done, totalPngs, info.RelativePath));
            }

            return ValueTask.CompletedTask;
        });

        var parsedCards = parsedBag.ToList();

        // 3. Cross-reference GUIDs & assetbundles -> Mod usage
        var guidToCards = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var bundleMatchedModGuids = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var missingGuidToCards = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var card in parsedCards)
        {
            foreach (var g in card.ReferencedGuids)
            {
                if (knownGuids.Contains(g))
                    AddCardRef(guidToCards, g, card.RelativePath);
                else
                    AddCardRef(missingGuidToCards, g, card.RelativePath);
            }

            foreach (var b in card.ReferencedAssetBundles)
            {
                if (bundleToModGuids.TryGetValue(b, out var linkedGuids))
                {
                    foreach (var lg in linkedGuids)
                        AddCardRef(bundleMatchedModGuids, lg, card.RelativePath);
                }
            }
        }

        // 4. Build ModUsageEntry list (match primary GUID, UncensorSelector sub-GUIDs, and AssetBundles)
        var modEntries = new List<ModUsageEntry>(mods.Count);
        foreach (var mod in mods)
        {
            var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool byGuid = false;
            bool bySubGuid = false;
            bool byBundle = false;

            if (!string.IsNullOrWhiteSpace(mod.Guid))
            {
                if (guidToCards.TryGetValue(mod.Guid!, out var gCards))
                {
                    byGuid = true;
                    foreach (var c in gCards) refs.Add(c);
                }

                if (bundleMatchedModGuids.TryGetValue(mod.Guid!, out var bCards))
                {
                    byBundle = true;
                    foreach (var c in bCards) refs.Add(c);
                }
            }

            if (mod.AdditionalGuids is not null)
            {
                foreach (var sub in mod.AdditionalGuids)
                {
                    if (guidToCards.TryGetValue(sub, out var subCards))
                    {
                        bySubGuid = true;
                        foreach (var c in subCards) refs.Add(c);
                    }
                }
            }

            bool isProtected = IsProtectedCategory(mod.Category);
            string reason = (byGuid, bySubGuid, byBundle) switch
            {
                (true, _, true) => "GUID + AssetBundle",
                (true, _, false) => "Sideloader/KKEx GUID",
                (false, true, _) => "Manifest Sub-GUID (Uncensor)",
                (false, false, true) => "AssetBundle Path",
                _ => isProtected ? $"Protected ({mod.Category})" : "Unused in UserData"
            };

            modEntries.Add(new ModUsageEntry(
                Mod: mod,
                Category: mod.Category,
                IsProtectedCoreType: isProtected,
                ReferenceCount: refs.Count,
                ReferencedByRelativePaths: refs.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).Take(25).ToList(),
                MatchReason: reason));
        }

        modEntries = modEntries
            .OrderBy(e => e.IsUsed)
            .ThenByDescending(e => e.Mod.SizeBytes)
            .ToList();

        var missingSummaries = missingGuidToCards
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new MissingGuidSummary(
                kv.Key,
                kv.Value.Count,
                kv.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(10).ToList()))
            .ToList();

        sw.Stop();

        var used = modEntries.Where(e => e.IsUsed).ToList();
        var unused = modEntries.Where(e => !e.IsUsed).ToList();
        var unusedSafe = unused.Where(e => !e.IsProtectedCoreType).ToList();

        var stats = new UsageAnalysisStats(
            TotalModArchives: mods.Count,
            TotalModsBytes: mods.Sum(m => m.SizeBytes),
            TotalPngFilesScanned: parsedCards.Count,
            CharacterCardsCount: parsedCards.Count(c => c.AssetType == CardAssetType.CharacterCard),
            CoordinateCardsCount: parsedCards.Count(c => c.AssetType == CardAssetType.CoordinateCard),
            StudioScenesCount: parsedCards.Count(c => c.AssetType == CardAssetType.StudioScene),
            PlainPngsSkipped: parsedCards.Count(c => c.AssetType == CardAssetType.PlainPng),
            UsedModsCount: used.Count,
            UsedModsBytes: used.Sum(e => e.Mod.SizeBytes),
            UnusedModsCount: unused.Count,
            UnusedModsBytes: unused.Sum(e => e.Mod.SizeBytes),
            UnusedSafeReclaimableCount: unusedSafe.Count,
            UnusedSafeReclaimableBytes: unusedSafe.Sum(e => e.Mod.SizeBytes),
            UniqueMissingGuidsCount: missingSummaries.Count,
            ElapsedMilliseconds: sw.ElapsedMilliseconds
        );

        var errorCards = parsedCards.Where(c => c.ParseError is not null).ToList();
        return new UsageAnalysisReport(
            Path.GetFullPath(gameRootPath),
            DateTimeOffset.UtcNow,
            stats,
            modEntries,
            missingSummaries,
            errorCards);
    }

    public async Task<SingleCardCheckResult> CheckSingleFileAsync(
        string gameRootPath,
        string pngFilePath,
        IReadOnlyList<ModArchiveInfo>? cachedMods = null,
        int maxDegreeOfParallelism = 6,
        CancellationToken ct = default)
    {
        var mods = cachedMods ?? (await _modScanner.ScanAsync(gameRootPath, maxDegreeOfParallelism, null, ct)).Archives;

        var modByGuid = new Dictionary<string, ModArchiveInfo>(StringComparer.OrdinalIgnoreCase);
        var bundleToMod = new Dictionary<string, ModArchiveInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods.Where(m => !m.IsWrongGame))
        {
            if (!string.IsNullOrWhiteSpace(mod.Guid))
                modByGuid.TryAdd(mod.Guid!, mod);

            if (mod.AdditionalGuids is not null)
            {
                foreach (var sub in mod.AdditionalGuids)
                    modByGuid.TryAdd(sub, mod);
            }

            if (mod.AssetBundlePaths is not null)
            {
                foreach (var b in mod.AssetBundlePaths)
                    bundleToMod.TryAdd(b, mod);
            }
        }

        var knownGuids = new HashSet<string>(modByGuid.Keys, StringComparer.OrdinalIgnoreCase);
        var knownBundles = new HashSet<string>(bundleToMod.Keys, StringComparer.OrdinalIgnoreCase);

        var parentDir = Path.GetDirectoryName(pngFilePath) ?? gameRootPath;
        var card = _cardParser.ParseFile(pngFilePath, parentDir, knownGuids, knownBundles);

        var present = new List<SingleCardModMatch>();
        var missing = new List<string>();
        var matchedModPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in card.ReferencedGuids)
        {
            if (modByGuid.TryGetValue(g, out var mod))
            {
                if (matchedModPaths.Add(mod.FilePath))
                    present.Add(new SingleCardModMatch(g, true, mod.Name ?? Path.GetFileName(mod.FilePath), mod.RelativePath, mod.SizeBytes));
            }
            else
            {
                missing.Add(g);
            }
        }

        foreach (var b in card.ReferencedAssetBundles)
        {
            if (bundleToMod.TryGetValue(b, out var mod) && matchedModPaths.Add(mod.FilePath))
            {
                present.Add(new SingleCardModMatch(mod.Guid ?? "(bundle)", true, mod.Name ?? Path.GetFileName(mod.FilePath), mod.RelativePath, mod.SizeBytes));
            }
        }

        return new SingleCardCheckResult(
            Card: card,
            PresentMods: present.OrderBy(p => p.Guid, StringComparer.OrdinalIgnoreCase).ToList(),
            MissingGuids: missing.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList(),
            KkExPlugins: card.KkExPlugins);
    }

    private static void AddCardRef(Dictionary<string, List<string>> map, string key, string cardRelPath)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<string>();
            map[key] = list;
        }
        list.Add(cardRelPath);
    }
}