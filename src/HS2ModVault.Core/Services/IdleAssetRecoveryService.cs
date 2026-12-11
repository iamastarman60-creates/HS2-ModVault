using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed record IdleModRecord(
    ModArchiveInfo Archive,
    IdleSourceType SourceType,
    string? QuarantineBatchId = null,
    string? QuarantineOriginalRelPath = null
);

public sealed record IdlePluginRecord(
    PluginAssemblyInfo Assembly,
    IdleSourceType SourceType,
    string? QuarantineBatchId = null,
    string? QuarantineOriginalRelPath = null
);

public sealed record IdleAssetIndex(
    string GameRootPath,
    IReadOnlySet<string> ActivePluginTokens,
    IReadOnlyList<IdleModRecord> IdleMods,
    IReadOnlyList<IdlePluginRecord> IdlePlugins
);

public sealed class IdleAssetRecoveryService
{
    private static readonly string[] DisabledModSuffixes =
    {
        ".zipmod_", ".zipmod.disabled", ".zipmod.bak", ".zipmod.off",
        ".zip_", ".zip.disabled", ".zip.bak", ".zip.off"
    };

    private static readonly string[] DisabledPluginSuffixes =
    {
        ".dl_", ".dll_", ".dll.disabled", ".dll.bak", ".dll.off"
    };

    private static readonly string[] BlockingProcessNames =
    {
        "HoneySelect2",
        "StudioNEOV2",
        "InitSetting"
    };

    // Large or non-mod game folders skipped during loose-folder sweep
    private static readonly HashSet<string> IgnoredTopLevelDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "abdata",
        "UserData",
        "HoneySelect2_Data",
        "StudioNEOV2_Data",
        "MonoBleedingEdge",
        "mods",
        "BepInEx",
        QuarantineService.QuarantineFolderName,
        ProfileService.ProfilesVaultFolderName
    };

    // Maps common ExtensibleSaveFormat (KKEx) IDs to their BepInEx plugin GUIDs / assembly stems
    private static readonly Dictionary<string, string[]> KkExPluginAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["com.bepis.sideloader.universalautoresolver"] = new[] { "com.bepis.bepinex.sideloader", "HS2_Sideloader", "Sideloader" },
        ["KSOX"] = new[] { "KSOX", "Marco.SkinOverlay", "HS2_OverlayMods", "SkinOverlay" },
        ["KCOX"] = new[] { "KCOX", "Marco.ClothesOverlay", "HS2_OverlayMods", "ClothesOverlay" },
        ["KKABMX.Core"] = new[] { "KKABMX.Core", "HS2ABMX", "BonemodX" },
        ["MoreAccessories"] = new[] { "com.joan6694.illusionplugins.moreaccessories", "MoreAccessories" },
        ["com.deathweasel.bepinex.materialeditor"] = new[] { "com.deathweasel.bepinex.materialeditor", "HS2_MaterialEditor", "MaterialEditor" },
        ["com.deathweasel.bepinex.uncensorselector"] = new[] { "com.deathweasel.bepinex.uncensorselector", "HS2_UncensorSelector", "UncensorSelector" },
        ["com.deathweasel.bepinex.pushup"] = new[] { "com.deathweasel.bepinex.pushup", "HS2_PushUp", "PushUp" },
        ["com.deathweasel.bepinex.colliders"] = new[] { "com.deathweasel.bepinex.colliders", "HS2_Colliders", "Colliders" },
        ["com.deathweasel.bepinex.dynamicboneeditor"] = new[] { "com.deathweasel.bepinex.dynamicboneeditor", "HS2_DynamicBoneEditor" },
        ["com.deathweasel.bepinex.invisiblebody"] = new[] { "com.deathweasel.bepinex.invisiblebody", "HS2_InvisibleBody" },
        ["madevil.kk.ca"] = new[] { "madevil.hs2.ca", "AdditionalAccessoryControls", "HS2_AdditionalAccessoryControls" },
        ["com.hooh.heelz"] = new[] { "HS2Heelz", "Heelz", "com.hooh.heelz" },
        ["HS2_Heelz"] = new[] { "HS2Heelz", "Heelz", "com.hooh.heelz" },
        ["KK_PregnancyPlus"] = new[] { "KK_PregnancyPlus", "HS2_PregnancyPlus" }
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public async Task<IdleAssetIndex> BuildIdleIndexAsync(
        string gameRootPath,
        IReadOnlySet<string>? activeModGuids = null,
        int maxDegreeOfParallelism = 6,
        CancellationToken ct = default)
    {
        var fullRoot = Path.GetFullPath(gameRootPath);
        var idleModCandidates = new List<(string FilePath, string BaseRoot, IdleSourceType SourceType, string? BatchId, string? OrigRel)>();
        var idlePluginCandidates = new List<(string FilePath, bool IsDisabled, string NormName, IdleSourceType SourceType, string? BatchId, string? OrigRel)>();

        // 1. Index active BepInEx plugins + disabled plugins in BepInEx\plugins
        var activePluginTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pluginsDir = Path.Combine(fullRoot, "BepInEx", "plugins");
        if (Directory.Exists(pluginsDir))
        {
            foreach (var file in Directory.EnumerateFiles(pluginsDir, "*.*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    var asm = AssemblyMetadataInspector.Inspect(file, fullRoot, isDisabled: false, name);
                    AddPluginTokens(activePluginTokens, asm);
                }
                else if (TryNormalizeDisabledPlugin(name, out var normDll))
                {
                    idlePluginCandidates.Add((file, true, normDll, IdleSourceType.DisabledInPlace, null, null));
                }
                else if (IsModOrDisabledModFile(name))
                {
                    // Misplaced .zipmod inside BepInEx\plugins
                    idleModCandidates.Add((file, fullRoot, IdleSourceType.MisplacedInGameDir, null, null));
                }
            }
        }

        // 2. Disabled mods inside mods\ (.zipmod_, .zipmod.disabled, .zipmod.bak)
        var modsDir = Path.Combine(fullRoot, "mods");
        if (Directory.Exists(modsDir))
        {
            foreach (var file in Directory.EnumerateFiles(modsDir, "*.*", SearchOption.AllDirectories))
            {
                if (TryNormalizeDisabledMod(Path.GetFileName(file), out _))
                {
                    idleModCandidates.Add((file, modsDir, IdleSourceType.DisabledInPlace, null, null));
                }
            }
        }

        // 3. Profile MasterMods (only when Profile Vault is active AND not currently on Full Master)
        var profileService = new ProfileService();
        var profileStatus = profileService.GetStatus(fullRoot);
        if (profileStatus.IsInitialized &&
            !string.Equals(profileStatus.ActiveProfileName, ProfileService.FullMasterProfileName, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(profileStatus.MasterModsPath))
        {
            foreach (var file in Directory.EnumerateFiles(profileStatus.MasterModsPath, "*.*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(".zipmod", StringComparison.OrdinalIgnoreCase) || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(profileStatus.MasterModsPath, file);
                    var activeEquivalent = Path.Combine(modsDir, rel);
                    if (!File.Exists(activeEquivalent))
                    {
                        idleModCandidates.Add((file, profileStatus.MasterModsPath, IdleSourceType.ProfileMasterVault, null, null));
                    }
                }
            }
        }

        // 4. Active (un-restored) items in _HS2ModVault_Quarantine\
        var qService = new QuarantineService();
        var qRoot = qService.GetQuarantineRoot(fullRoot);
        foreach (var batch in qService.ListBatches(fullRoot))
        {
            var batchDir = Path.Combine(qRoot, batch.BatchId);
            foreach (var entry in batch.Entries.Where(e => e.RestoredAtUtc is null))
            {
                var qFile = Path.Combine(batchDir, entry.QuarantinedRelativePath);
                if (!File.Exists(qFile)) continue;

                var fileName = Path.GetFileName(qFile);
                if (IsModOrDisabledModFile(fileName))
                {
                    idleModCandidates.Add((qFile, Path.Combine(batchDir, "files"), IdleSourceType.QuarantineVault, batch.BatchId, entry.RelativePath));
                }
                else if (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    idlePluginCandidates.Add((qFile, false, fileName, IdleSourceType.QuarantineVault, batch.BatchId, entry.RelativePath));
                }
                else if (TryNormalizeDisabledPlugin(fileName, out var normDll))
                {
                    idlePluginCandidates.Add((qFile, true, normDll, IdleSourceType.QuarantineVault, batch.BatchId, entry.RelativePath));
                }
            }
        }

        // 5. Loose files in <GameRoot> and non-standard subfolders (e.g. BackupMods\, OptionalPlugins\, Downloads\)
        ScanLooseDirectory(fullRoot, fullRoot, idleModCandidates, idlePluginCandidates);

        // Also check non-standard BepInEx subfolders (e.g. BepInEx\disabled_plugins, BepInEx\optional)
        var bepDir = Path.Combine(fullRoot, "BepInEx");
        if (Directory.Exists(bepDir))
        {
            var skipBep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "plugins", "patchers", "core", "config", "cache", "Translation"
            };

            foreach (var sub in Directory.EnumerateDirectories(bepDir))
            {
                if (!skipBep.Contains(Path.GetFileName(sub)))
                    CollectLooseFilesRecursive(sub, fullRoot, idleModCandidates, idlePluginCandidates);
            }
        }

        // 6. Inspect candidate idle mods in parallel
        var idleModsBag = new ConcurrentBag<IdleModRecord>();
        await Parallel.ForEachAsync(
            idleModCandidates,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(maxDegreeOfParallelism, 1, 16), CancellationToken = ct },
            (cand, token) =>
            {
                token.ThrowIfCancellationRequested();
                var info = ModArchiveScanner.InspectArchive(cand.FilePath, cand.BaseRoot);
                if (!info.IsWrongGame &&
                    (!string.IsNullOrWhiteSpace(info.Guid) || (info.AdditionalGuids?.Count ?? 0) > 0))
                {
                    idleModsBag.Add(new IdleModRecord(info, cand.SourceType, cand.BatchId, cand.OrigRel));
                }
                return ValueTask.CompletedTask;
            });

        // 7. Inspect candidate idle plugins
        var idlePlugins = new List<IdlePluginRecord>();
        foreach (var cand in idlePluginCandidates)
        {
            ct.ThrowIfCancellationRequested();
            var asm = AssemblyMetadataInspector.Inspect(cand.FilePath, fullRoot, cand.IsDisabled, cand.NormName);
            if (asm.IsManaged)
            {
                idlePlugins.Add(new IdlePluginRecord(asm, cand.SourceType, cand.BatchId, cand.OrigRel));
            }
        }

        return new IdleAssetIndex(
            GameRootPath: fullRoot,
            ActivePluginTokens: activePluginTokens,
            IdleMods: idleModsBag.OrderBy(m => m.SourceType).ThenBy(m => m.Archive.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            IdlePlugins: idlePlugins.OrderBy(p => p.SourceType).ThenBy(p => p.Assembly.RelativePath, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public IdleRecoveryScanResult MatchMissingAssets(
        string gameRootPath,
        SingleCardCheckResult checkResult,
        IdleAssetIndex index)
    {
        var fullRoot = Path.GetFullPath(gameRootPath);
        var recoverable = new List<RecoverableAssetMatch>();
        var trulyMissing = new List<string>();
        var unmatchedPlugins = new List<string>();

        // Index idle mods by primary GUID + UncensorSelector sub-GUIDs (preferring ProfileMaster/Disabled/Quarantine over loose)
        var idleModByGuid = new Dictionary<string, IdleModRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in index.IdleMods)
        {
            if (!string.IsNullOrWhiteSpace(rec.Archive.Guid))
                idleModByGuid.TryAdd(rec.Archive.Guid!, rec);

            if (rec.Archive.AdditionalGuids is not null)
            {
                foreach (var sub in rec.Archive.AdditionalGuids)
                    idleModByGuid.TryAdd(sub, rec);
            }
        }

        // 1. Match missing mod GUIDs against idle mods
        var matchedSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var missingGuid in checkResult.MissingGuids)
        {
            if (idleModByGuid.TryGetValue(missingGuid, out var idleRec))
            {
                if (!matchedSourcePaths.Add(idleRec.Archive.FilePath))
                    continue;

                var (targetPath, actionDesc) = BuildModActivationPlan(fullRoot, idleRec);
                recoverable.Add(new RecoverableAssetMatch(
                    MissingId: missingGuid,
                    Kind: IdleAssetKind.ModArchive,
                    SourceType: idleRec.SourceType,
                    FoundFullPath: idleRec.Archive.FilePath,
                    FoundRelativePath: Path.GetRelativePath(fullRoot, idleRec.Archive.FilePath),
                    TargetActivationPath: targetPath,
                    DisplayName: idleRec.Archive.Name ?? Path.GetFileName(idleRec.Archive.FilePath),
                    SizeBytes: idleRec.Archive.SizeBytes,
                    ActionDescription: actionDesc,
                    QuarantineBatchId: idleRec.QuarantineBatchId,
                    QuarantineOriginalRelPath: idleRec.QuarantineOriginalRelPath));
            }
            else
            {
                trulyMissing.Add(missingGuid);
            }
        }

        // 2. Match inactive KKEx plugins against idle/disabled plugin DLLs
        foreach (var kkExId in checkResult.KkExPlugins)
        {
            if (IsPluginActive(kkExId, index.ActivePluginTokens))
                continue;

            var idlePlug = FindMatchingIdlePlugin(kkExId, index.IdlePlugins);
            if (idlePlug is not null)
            {
                if (!matchedSourcePaths.Add(idlePlug.Assembly.FilePath))
                    continue;

                var (targetPath, actionDesc) = BuildPluginActivationPlan(fullRoot, idlePlug);
                recoverable.Add(new RecoverableAssetMatch(
                    MissingId: kkExId,
                    Kind: IdleAssetKind.PluginDll,
                    SourceType: idlePlug.SourceType,
                    FoundFullPath: idlePlug.Assembly.FilePath,
                    FoundRelativePath: idlePlug.Assembly.RelativePath,
                    TargetActivationPath: targetPath,
                    DisplayName: idlePlug.Assembly.PluginNames.FirstOrDefault() ?? idlePlug.Assembly.NormalizedDllName,
                    SizeBytes: idlePlug.Assembly.SizeBytes,
                    ActionDescription: actionDesc,
                    QuarantineBatchId: idlePlug.QuarantineBatchId,
                    QuarantineOriginalRelPath: idlePlug.QuarantineOriginalRelPath));
            }
            else
            {
                unmatchedPlugins.Add(kkExId);
            }
        }

        return new IdleRecoveryScanResult(
            RecoverableAssets: recoverable,
            TrulyMissingModGuids: trulyMissing,
            UnmatchedKkExPlugins: unmatchedPlugins);
    }

    public async Task<RecoveryExecutionResult> ActivateAsync(
        string gameRootPath,
        IEnumerable<RecoverableAssetMatch> items,
        bool dryRun = true,
        CancellationToken ct = default)
    {
        var list = items.ToList();
        if (!dryRun && list.Any(i => i.Kind == IdleAssetKind.PluginDll))
        {
            var running = DetectRunningGameProcess();
            if (running is not null)
                throw new InvalidOperationException($"{running}.exe is running. Close Honey Select 2 / StudioNEOV2 before activating plugins.");
        }

        var qService = new QuarantineService();
        int activated = 0;
        int skipped = 0;
        var messages = new List<string>();

        foreach (var item in list)
        {
            ct.ThrowIfCancellationRequested();

            if (!File.Exists(item.FoundFullPath))
            {
                skipped++;
                messages.Add($"[SKIP - Source missing] {item.FoundRelativePath}");
                continue;
            }

            if (File.Exists(item.TargetActivationPath))
            {
                skipped++;
                messages.Add($"[SKIP - Target already exists] {Path.GetRelativePath(gameRootPath, item.TargetActivationPath)}");
                continue;
            }

            if (dryRun)
            {
                activated++;
                messages.Add($"[DRY-RUN] {item.ActionDescription}: {item.FoundRelativePath} -> {Path.GetRelativePath(gameRootPath, item.TargetActivationPath)}");
                continue;
            }

            switch (item.SourceType)
            {
                case IdleSourceType.QuarantineVault when !string.IsNullOrWhiteSpace(item.QuarantineBatchId)
                                                      && !string.IsNullOrWhiteSpace(item.QuarantineOriginalRelPath):
                {
                    var res = await qService.RestoreSingleEntryAsync(
                        gameRootPath, item.QuarantineBatchId!, item.QuarantineOriginalRelPath!, dryRun: false, ct);
                    if (res.RestoredCount > 0)
                    {
                        activated++;
                        messages.Add($"[RESTORED] {item.MissingId} -> {item.QuarantineOriginalRelPath}");
                    }
                    else
                    {
                        skipped++;
                        messages.Add($"[SKIP] {string.Join("; ", res.Messages)}");
                    }
                    break;
                }

                case IdleSourceType.DisabledInPlace:
                {
                    File.Move(item.FoundFullPath, item.TargetActivationPath);
                    activated++;
                    messages.Add($"[ENABLED] {item.MissingId} -> {Path.GetRelativePath(gameRootPath, item.TargetActivationPath)}");
                    break;
                }

                case IdleSourceType.ProfileMasterVault:
                case IdleSourceType.MisplacedInGameDir:
                default:
                {
                    var targetDir = Path.GetDirectoryName(item.TargetActivationPath);
                    if (!string.IsNullOrEmpty(targetDir))
                        Directory.CreateDirectory(targetDir);

                    // Zero-copy NTFS hard link first (leaves backup/MasterMods untouched); fallback to Copy if cross-volume/non-NTFS
                    if (!CreateHardLink(item.TargetActivationPath, item.FoundFullPath, IntPtr.Zero))
                    {
                        File.Copy(item.FoundFullPath, item.TargetActivationPath, overwrite: false);
                        messages.Add($"[COPIED] {item.MissingId} -> {Path.GetRelativePath(gameRootPath, item.TargetActivationPath)}");
                    }
                    else
                    {
                        messages.Add($"[LINKED (0 B)] {item.MissingId} -> {Path.GetRelativePath(gameRootPath, item.TargetActivationPath)}");
                    }
                    activated++;
                    break;
                }
            }
        }

        return new RecoveryExecutionResult(dryRun, activated, skipped, messages);
    }

    private static (string TargetPath, string ActionDescription) BuildModActivationPlan(string fullRoot, IdleModRecord rec)
    {
        switch (rec.SourceType)
        {
            case IdleSourceType.DisabledInPlace:
            {
                var dir = Path.GetDirectoryName(rec.Archive.FilePath) ?? Path.Combine(fullRoot, "mods");
                TryNormalizeDisabledMod(Path.GetFileName(rec.Archive.FilePath), out var cleanName);
                return (Path.Combine(dir, cleanName), "Enable disabled mod (rename in-place)");
            }
            case IdleSourceType.ProfileMasterVault:
            {
                var target = Path.Combine(fullRoot, "mods", rec.Archive.RelativePath);
                return (target, "Hard-link from MasterMods into active profile (0 B)");
            }
            case IdleSourceType.QuarantineVault when !string.IsNullOrWhiteSpace(rec.QuarantineOriginalRelPath):
            {
                var target = Path.Combine(fullRoot, rec.QuarantineOriginalRelPath!);
                return (target, "Restore mod from Quarantine Vault");
            }
            default:
            {
                var fileName = Path.GetFileName(rec.Archive.FilePath);
                if (TryNormalizeDisabledMod(fileName, out var cleanName))
                    fileName = cleanName;
                var target = Path.Combine(fullRoot, "mods", "_Recovered", fileName);
                return (target, "Link/copy idle mod into mods\\_Recovered\\ (keeps original)");
            }
        }
    }

    private static (string TargetPath, string ActionDescription) BuildPluginActivationPlan(string fullRoot, IdlePluginRecord rec)
    {
        switch (rec.SourceType)
        {
            case IdleSourceType.DisabledInPlace:
            {
                var dir = Path.GetDirectoryName(rec.Assembly.FilePath) ?? Path.Combine(fullRoot, "BepInEx", "plugins");
                return (Path.Combine(dir, rec.Assembly.NormalizedDllName), "Enable disabled plugin (.dl_ -> .dll)");
            }
            case IdleSourceType.QuarantineVault when !string.IsNullOrWhiteSpace(rec.QuarantineOriginalRelPath):
            {
                var target = Path.Combine(fullRoot, rec.QuarantineOriginalRelPath!);
                return (target, "Restore plugin from Quarantine Vault");
            }
            default:
            {
                var target = Path.Combine(fullRoot, "BepInEx", "plugins", "_Recovered", rec.Assembly.NormalizedDllName);
                return (target, "Link/copy idle plugin into BepInEx\\plugins\\_Recovered\\");
            }
        }
    }

    private static void ScanLooseDirectory(
        string rootDir,
        string fullRoot,
        List<(string FilePath, string BaseRoot, IdleSourceType SourceType, string? BatchId, string? OrigRel)> modList,
        List<(string FilePath, bool IsDisabled, string NormName, IdleSourceType SourceType, string? BatchId, string? OrigRel)> pluginList)
    {
        // Loose files directly in <GameRoot>
        foreach (var file in Directory.EnumerateFiles(rootDir, "*.*", SearchOption.TopDirectoryOnly))
        {
            ClassifyLooseFile(file, fullRoot, modList, pluginList);
        }

        // Subfolders not in standard HS2 ignore list
        foreach (var sub in Directory.EnumerateDirectories(rootDir))
        {
            var dirName = Path.GetFileName(sub);
            if (IgnoredTopLevelDirs.Contains(dirName))
                continue;

            CollectLooseFilesRecursive(sub, fullRoot, modList, pluginList);
        }
    }

    private static void CollectLooseFilesRecursive(
        string directory,
        string fullRoot,
        List<(string FilePath, string BaseRoot, IdleSourceType SourceType, string? BatchId, string? OrigRel)> modList,
        List<(string FilePath, bool IsDisabled, string NormName, IdleSourceType SourceType, string? BatchId, string? OrigRel)> pluginList)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
            {
                ClassifyLooseFile(file, fullRoot, modList, pluginList);
            }
        }
        catch
        {
            // Ignore unreadable folders
        }
    }

    private static void ClassifyLooseFile(
        string file,
        string fullRoot,
        List<(string FilePath, string BaseRoot, IdleSourceType SourceType, string? BatchId, string? OrigRel)> modList,
        List<(string FilePath, bool IsDisabled, string NormName, IdleSourceType SourceType, string? BatchId, string? OrigRel)> pluginList)
    {
        var name = Path.GetFileName(file);
        if (IsModOrDisabledModFile(name))
        {
            modList.Add((file, fullRoot, IdleSourceType.MisplacedInGameDir, null, null));
        }
        else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            pluginList.Add((file, false, name, IdleSourceType.MisplacedInGameDir, null, null));
        }
        else if (TryNormalizeDisabledPlugin(name, out var normDll))
        {
            pluginList.Add((file, true, normDll, IdleSourceType.MisplacedInGameDir, null, null));
        }
    }

    private static bool IsModOrDisabledModFile(string fileName)
    {
        if (fileName.EndsWith(".zipmod", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return true;

        return TryNormalizeDisabledMod(fileName, out _);
    }

    private static bool TryNormalizeDisabledMod(string fileName, out string activeName)
    {
        foreach (var suffix in DisabledModSuffixes)
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var stem = fileName[..^suffix.Length];
                activeName = suffix.StartsWith(".zipmod", StringComparison.OrdinalIgnoreCase)
                    ? stem + ".zipmod"
                    : stem + ".zip";
                return true;
            }
        }

        activeName = fileName;
        return false;
    }

    private static bool TryNormalizeDisabledPlugin(string fileName, out string activeDllName)
    {
        foreach (var suffix in DisabledPluginSuffixes)
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                activeDllName = fileName[..^suffix.Length] + ".dll";
                return true;
            }
        }

        activeDllName = fileName;
        return false;
    }

    private static void AddPluginTokens(HashSet<string> tokens, PluginAssemblyInfo asm)
    {
        foreach (var g in asm.PluginGuids)
        {
            tokens.Add(g);
            tokens.Add(NormalizeKey(g));
        }
        foreach (var n in asm.PluginNames)
        {
            tokens.Add(n);
            tokens.Add(NormalizeKey(n));
        }
        if (!string.IsNullOrWhiteSpace(asm.AssemblyName))
        {
            tokens.Add(asm.AssemblyName);
            tokens.Add(NormalizeKey(asm.AssemblyName));
            tokens.Add(StripGamePrefix(NormalizeKey(asm.AssemblyName)));
        }

        var stem = Path.GetFileNameWithoutExtension(asm.NormalizedDllName);
        tokens.Add(stem);
        tokens.Add(NormalizeKey(stem));
        tokens.Add(StripGamePrefix(NormalizeKey(stem)));
    }

    private static bool IsPluginActive(string kkExId, IReadOnlySet<string> activeTokens)
    {
        if (activeTokens.Contains(kkExId)) return true;

        var norm = NormalizeKey(kkExId);
        if (activeTokens.Contains(norm) || activeTokens.Contains(StripGamePrefix(norm)))
            return true;

        if (KkExPluginAliases.TryGetValue(kkExId, out var aliases))
        {
            foreach (var alias in aliases)
            {
                if (activeTokens.Contains(alias) || activeTokens.Contains(NormalizeKey(alias)))
                    return true;
            }
        }

        return false;
    }

    private static IdlePluginRecord? FindMatchingIdlePlugin(string kkExId, IReadOnlyList<IdlePluginRecord> idlePlugins)
    {
        var targetTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            kkExId,
            NormalizeKey(kkExId),
            StripGamePrefix(NormalizeKey(kkExId))
        };

        if (KkExPluginAliases.TryGetValue(kkExId, out var aliases))
        {
            foreach (var a in aliases)
            {
                targetTokens.Add(a);
                targetTokens.Add(NormalizeKey(a));
                targetTokens.Add(StripGamePrefix(NormalizeKey(a)));
            }
        }

        // Remove overly short tokens to prevent false positives
        targetTokens.RemoveWhere(t => t.Length < 4);

        foreach (var idle in idlePlugins)
        {
            var candidateTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddPluginTokens(candidateTokens, idle.Assembly);

            if (targetTokens.Any(t => candidateTokens.Contains(t)))
                return idle;
        }

        return null;
    }

    private static string NormalizeKey(string text) =>
        new string(text.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static string StripGamePrefix(string normalized)
    {
        string[] prefixes = { "hs2", "ai", "ais", "kk", "kks" };
        foreach (var p in prefixes)
        {
            if (normalized.StartsWith(p, StringComparison.Ordinal) && normalized.Length - p.Length >= 4)
                return normalized[p.Length..];
        }
        return normalized;
    }

    private static string? DetectRunningGameProcess()
    {
        foreach (var procName in BlockingProcessNames)
        {
            if (Process.GetProcessesByName(procName).Length > 0)
                return procName;
        }
        return null;
    }
}