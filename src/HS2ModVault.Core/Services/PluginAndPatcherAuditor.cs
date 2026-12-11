using System.Text.RegularExpressions;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class PluginAndPatcherAuditor
{
    private static readonly Regex ConfigGuidRegex =
        new(@"^##\s*Plugin\s+GUID:\s*(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ConfigPluginNameRegex =
        new(@"^##\s*Settings\s+file\s+was\s+created\s+by\s+plugin\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> BuiltInConfigs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx.cfg",
        "BepInEx.SplashScreen.cfg"
    };

    // Subdirectories that intentionally host separate out-of-process runtime libraries
    private static readonly string[] AllowedSupportLibSubpaths =
    {
        @"XUnity.AutoTranslator\Translators\"
    };

    public (
        IReadOnlyList<PluginAssemblyInfo> Plugins,
        IReadOnlyList<PluginAssemblyInfo> Patchers,
        int ConfigCount,
        IReadOnlyList<AuditFinding> Findings)
        Audit(string gameRootPath, IReadOnlySet<string>? logLoadedPluginNames = null, IProgress<ScanProgress>? progress = null)
    {
        var findings = new List<AuditFinding>();

        var pluginsDir = Path.Combine(gameRootPath, "BepInEx", "plugins");
        var patchersDir = Path.Combine(gameRootPath, "BepInEx", "patchers");
        var configDir = Path.Combine(gameRootPath, "BepInEx", "config");

        progress?.Report(new ScanProgress("Scanning plugins", 0, 1));
        var plugins = ScanAssemblyDirectory(pluginsDir, gameRootPath);
        AuditPlugins(plugins, findings);

        progress?.Report(new ScanProgress("Scanning patchers", 0, 1));
        var patchers = ScanAssemblyDirectory(patchersDir, gameRootPath);
        AuditPatchers(patchers, findings);

        progress?.Report(new ScanProgress("Scanning configs", 0, 1));
        int configCount = AuditConfigs(configDir, plugins, patchers, logLoadedPluginNames, findings);

        return (plugins, patchers, configCount, findings);
    }

    private static List<PluginAssemblyInfo> ScanAssemblyDirectory(string directory, string gameRootPath)
    {
        var list = new List<PluginAssemblyInfo>();
        if (!Directory.Exists(directory))
            return list;

        foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(file);
            var (isCandidate, isDisabled, normalizedDllName) = ClassifyAssemblyFile(fileName);
            if (!isCandidate)
                continue;

            list.Add(AssemblyMetadataInspector.Inspect(file, gameRootPath, isDisabled, normalizedDllName));
        }

        return list.OrderBy(p => p.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static (bool IsCandidate, bool IsDisabled, string NormalizedDllName) ClassifyAssemblyFile(string fileName)
    {
        if (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return (true, false, fileName);

        if (fileName.EndsWith(".dl_", StringComparison.OrdinalIgnoreCase))
            return (true, true, fileName[..^4] + ".dll");

        if (fileName.EndsWith(".dll_", StringComparison.OrdinalIgnoreCase))
            return (true, true, fileName[..^1]);

        if (fileName.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase))
            return (true, true, fileName[..^9]);

        if (fileName.EndsWith(".dll.bak", StringComparison.OrdinalIgnoreCase))
            return (true, true, fileName[..^4]);

        if (fileName.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
            return (true, true, fileName[..^4]);

        return (false, false, fileName);
    }

    private static bool IsIntentionalSupportLib(PluginAssemblyInfo asm)
    {
        if (asm.PluginGuids.Count > 0)
            return false;

        return AllowedSupportLibSubpaths.Any(sub =>
            asm.RelativePath.Contains(sub, StringComparison.OrdinalIgnoreCase));
    }

    private static void AuditPlugins(List<PluginAssemblyInfo> plugins, List<AuditFinding> findings)
    {
        var active = plugins.Where(p => !p.IsDisabled).ToList();
        var disabled = plugins.Where(p => p.IsDisabled).ToList();

        // PLG-001: Duplicate active DLL filenames across subfolders
        var dupByFilename = active
            .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var group in dupByFilename)
        {
            var items = group
                .OrderByDescending(i => i.AssemblyVersion, Comparer<string?>.Create(VersionComparer.Compare))
                .ThenByDescending(i => i.RelativePath.Count(c => c == Path.DirectorySeparatorChar)) // Prefer dedicated subfolder
                .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool anyBepInPlugin = items.Any(i => i.PluginGuids.Count > 0);
            bool allSameHash = items.Select(i => i.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

            // Suppress intentional external runtime dependencies (e.g. XUnity.AutoTranslator\Translators\FullNET\ExtProtocol.dll)
            if (!anyBepInPlugin && items.Any(IsIntentionalSupportLib))
                continue;

            var keeper = items[0];
            var extras = items.Skip(1).ToList();

            var targets = new List<FindingTarget>
            {
                new(keeper.FilePath, TargetRole.Keep, keeper.SizeBytes,
                    $"Keep ({VersionComparer.FormatVersion(keeper.AssemblyVersion)})")
            };
            targets.AddRange(extras.Select(e => new FindingTarget(
                e.FilePath,
                anyBepInPlugin ? TargetRole.QuarantineCandidate : TargetRole.ManualReview,
                e.SizeBytes,
                anyBepInPlugin
                    ? $"Older/duplicate plugin ({VersionComparer.FormatVersion(e.AssemblyVersion)})"
                    : $"Duplicate helper library ({VersionComparer.FormatVersion(e.AssemblyVersion)})")));

            var details = string.Join(" | ", items.Select(i =>
                $"{i.RelativePath} ({VersionComparer.FormatVersion(i.AssemblyVersion)})"));

            var severity = !anyBepInPlugin
                ? (allSameHash ? AuditSeverity.Info : AuditSeverity.Warning)
                : (allSameHash ? AuditSeverity.Warning : AuditSeverity.Error);

            findings.Add(new AuditFinding(
                RuleId: "PLG-001",
                Severity: severity,
                Category: AuditCategory.Plugin,
                Title: $"Duplicate {(anyBepInPlugin ? "plugin" : "library")} DLL: {group.Key} ({items.Count} copies)",
                Summary: allSameHash
                    ? $"Identical SHA-256 copies exist in multiple subfolders: {details}"
                    : $"Different versions/hashes of the same DLL filename exist (conflict risk): {details}",
                Targets: targets,
                ReclaimableBytes: anyBepInPlugin ? extras.Sum(e => e.SizeBytes) : 0,
                SuggestedAction: anyBepInPlugin
                    ? $"Keep {keeper.RelativePath} ({VersionComparer.FormatVersion(keeper.AssemblyVersion)}) and quarantine {extras.Count} duplicate(s)."
                    : "Verify whether both subfolders require this helper DLL before quarantining.",
                Metadata: new Dictionary<string, string>
                {
                    ["IdenticalHash"] = allSameHash.ToString(),
                    ["HasBepInPlugin"] = anyBepInPlugin.ToString()
                }));
        }

        // PLG-003: Duplicate active BepInEx Plugin GUIDs under different DLL filenames
        var guidMap = new Dictionary<string, List<PluginAssemblyInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in active)
        {
            foreach (var guid in p.PluginGuids)
            {
                if (!guidMap.TryGetValue(guid, out var list))
                {
                    list = new List<PluginAssemblyInfo>();
                    guidMap[guid] = list;
                }
                list.Add(p);
            }
        }

        foreach (var (guid, rawItems) in guidMap.Where(kv => kv.Value.Count > 1))
        {
            if (rawItems.Select(i => i.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                continue;

            var items = rawItems
                .OrderByDescending(i => i.AssemblyVersion, Comparer<string?>.Create(VersionComparer.Compare))
                .ToList();

            var targets = items
                .Select(i => new FindingTarget(i.FilePath, TargetRole.ManualReview, i.SizeBytes, VersionComparer.FormatVersion(i.AssemblyVersion)))
                .ToList();

            var details = string.Join(" | ", items.Select(i => $"{i.RelativePath} ({VersionComparer.FormatVersion(i.AssemblyVersion)})"));
            findings.Add(new AuditFinding(
                RuleId: "PLG-003",
                Severity: AuditSeverity.Error,
                Category: AuditCategory.Plugin,
                Title: $"Duplicate BepInEx Plugin GUID: {guid}",
                Summary: $"Multiple differently named DLLs register the same BepInPlugin GUID: {details}",
                Targets: targets,
                ReclaimableBytes: items.Skip(1).Sum(i => i.SizeBytes),
                SuggestedAction: "Keep the intended plugin version and quarantine the conflicting DLL."));
        }

        // PLG-002: Disabled plugins (.dl_, .dll.disabled, .dll.bak)
        var activeNames = new HashSet<string>(active.Select(a => a.FileName), StringComparer.OrdinalIgnoreCase);
        foreach (var item in disabled)
        {
            bool hasActiveReplacement = activeNames.Contains(item.NormalizedDllName);
            findings.Add(new AuditFinding(
                RuleId: "PLG-002",
                Severity: hasActiveReplacement ? AuditSeverity.Warning : AuditSeverity.Info,
                Category: AuditCategory.Plugin,
                Title: $"Disabled plugin: {item.FileName}",
                Summary: hasActiveReplacement
                    ? $"Disabled leftover alongside an active '{item.NormalizedDllName}' ({item.RelativePath})."
                    : $"Plugin is disabled on disk ({item.RelativePath}).",
                Targets: new[]
                {
                    new FindingTarget(
                        item.FilePath,
                        hasActiveReplacement ? TargetRole.QuarantineCandidate : TargetRole.ManualReview,
                        item.SizeBytes,
                        hasActiveReplacement ? "Replaced by active DLL" : "Intentionally disabled?")
                },
                ReclaimableBytes: item.SizeBytes,
                SuggestedAction: hasActiveReplacement
                    ? "Safe candidate to quarantine (active DLL already present)."
                    : "Leave as-is if intentionally disabled, or quarantine to declutter."));
        }
    }

    private static void AuditPatchers(List<PluginAssemblyInfo> patchers, List<AuditFinding> findings)
    {
        var active = patchers.Where(p => !p.IsDisabled).ToList();
        var disabled = patchers.Where(p => p.IsDisabled).ToList();

        // PAT-001: Conflicting patcher families
        var familyGroups = active
            .GroupBy(NormalizePatcherFamily, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var group in familyGroups)
        {
            var items = group
                .OrderByDescending(i => i.FileName.Contains("BepInEx5", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(i => i.AssemblyVersion, Comparer<string?>.Create(VersionComparer.Compare))
                .ToList();

            var keeper = items[0];
            var extras = items.Skip(1).ToList();

            var targets = new List<FindingTarget>
            {
                new(keeper.FilePath, TargetRole.Keep, keeper.SizeBytes, $"Keep newer ({VersionComparer.FormatVersion(keeper.AssemblyVersion)})")
            };
            targets.AddRange(extras.Select(e =>
                new FindingTarget(e.FilePath, TargetRole.QuarantineCandidate, e.SizeBytes, $"Older conflicting patcher ({VersionComparer.FormatVersion(e.AssemblyVersion)})")));

            var details = string.Join(" | ", items.Select(i =>
                $"{i.RelativePath} ({i.AssemblyName ?? i.FileName} {VersionComparer.FormatVersion(i.AssemblyVersion)})"));

            findings.Add(new AuditFinding(
                RuleId: "PAT-001",
                Severity: AuditSeverity.Error,
                Category: AuditCategory.Patcher,
                Title: $"Conflicting/duplicate patcher family: {group.Key} ({items.Count} DLLs)",
                Summary: $"Multiple active patchers belong to the same family and conflict at preloader startup: {details}",
                Targets: targets,
                ReclaimableBytes: extras.Sum(e => e.SizeBytes),
                SuggestedAction: $"Keep {keeper.FileName} and quarantine older conflicting patcher(s)."));
        }

        // PAT-002: Missing SplashScreen companion GUI executable
        var splashPatchers = active
            .Where(p => p.FileName.Contains("SplashScreen", StringComparison.OrdinalIgnoreCase)
                     || (p.AssemblyName?.Contains("SplashScreen", StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        foreach (var sp in splashPatchers)
        {
            var dir = Path.GetDirectoryName(sp.FilePath);
            if (string.IsNullOrEmpty(dir))
                continue;

            bool hasBepGui = File.Exists(Path.Combine(dir, "BepInEx.SplashScreen.GUI.exe"));
            bool hasHs2Gui = File.Exists(Path.Combine(dir, "HoneySelect2.SplashScreen.GUI.exe"));

            if (!hasBepGui && !hasHs2Gui)
            {
                findings.Add(new AuditFinding(
                    RuleId: "PAT-002",
                    Severity: AuditSeverity.Error,
                    Category: AuditCategory.Patcher,
                    Title: $"Missing SplashScreen GUI executable for {sp.FileName}",
                    Summary: $"Neither 'BepInEx.SplashScreen.GUI.exe' nor 'HoneySelect2.SplashScreen.GUI.exe' exists in '{dir}'.",
                    Targets: new[] { new FindingTarget(sp.FilePath, TargetRole.ManualReview, sp.SizeBytes, "Missing companion GUI .exe") },
                    SuggestedAction: "Restore the matching SplashScreen GUI exe or quarantine the broken SplashScreen patcher."));
            }
        }

        // PAT-003: Disabled patchers
        foreach (var item in disabled)
        {
            findings.Add(new AuditFinding(
                RuleId: "PAT-003",
                Severity: AuditSeverity.Info,
                Category: AuditCategory.Patcher,
                Title: $"Disabled patcher: {item.FileName}",
                Summary: $"Patcher is disabled on disk ({item.RelativePath}).",
                Targets: new[] { new FindingTarget(item.FilePath, TargetRole.ManualReview, item.SizeBytes) },
                ReclaimableBytes: item.SizeBytes,
                SuggestedAction: "Quarantine if no longer needed."));
        }
    }

    private static string NormalizePatcherFamily(PluginAssemblyInfo patcher)
    {
        var name = Path.GetFileNameWithoutExtension(patcher.FileName).ToLowerInvariant();
        string[] stripTokens = { ".bepinex5", ".bepinex6", ".patcher", "_patcher", ".hs2", "hs2_" };
        foreach (var token in stripTokens)
        {
            name = name.Replace(token, string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        return name.Trim('.', '_', '-');
    }

    private static int AuditConfigs(
        string configDir,
        List<PluginAssemblyInfo> plugins,
        List<PluginAssemblyInfo> patchers,
        IReadOnlySet<string>? logLoadedPluginNames,
        List<AuditFinding> findings)
    {
        if (!Directory.Exists(configDir))
            return 0;

        var knownGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in plugins.Concat(patchers).Where(a => !a.IsDisabled))
        {
            foreach (var g in asm.PluginGuids) knownGuids.Add(g);
            if (!string.IsNullOrWhiteSpace(asm.AssemblyName)) knownGuids.Add(asm.AssemblyName);
            knownGuids.Add(Path.GetFileNameWithoutExtension(asm.FileName));
        }

        var disabledGuids = new HashSet<string>(
            plugins.Concat(patchers).Where(a => a.IsDisabled).SelectMany(a => a.PluginGuids),
            StringComparer.OrdinalIgnoreCase);

        var cfgFiles = Directory.EnumerateFiles(configDir, "*.cfg", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var cfgPath in cfgFiles)
        {
            var fileName = Path.GetFileName(cfgPath);
            if (BuiltInConfigs.Contains(fileName))
                continue;

            string? headerGuid = null;
            string? headerPluginLine = null;

            try
            {
                foreach (var line in File.ReadLines(cfgPath).Take(8))
                {
                    var guidMatch = ConfigGuidRegex.Match(line);
                    if (guidMatch.Success)
                        headerGuid = guidMatch.Groups[1].Value.Trim();

                    var nameMatch = ConfigPluginNameRegex.Match(line);
                    if (nameMatch.Success)
                        headerPluginLine = nameMatch.Groups[1].Value.Trim();
                }
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(headerGuid))
                continue;

            bool matchedInstalled = knownGuids.Contains(headerGuid);
            bool matchedLog = logLoadedPluginNames is not null
                && !string.IsNullOrWhiteSpace(headerPluginLine)
                && logLoadedPluginNames.Any(n => headerPluginLine.StartsWith(n, StringComparison.OrdinalIgnoreCase));

            if (!matchedInstalled && !matchedLog)
            {
                bool belongsToDisabled = disabledGuids.Contains(headerGuid);
                long size = new FileInfo(cfgPath).Length;

                findings.Add(new AuditFinding(
                    RuleId: "CFG-001",
                    Severity: belongsToDisabled ? AuditSeverity.Info : AuditSeverity.Warning,
                    Category: AuditCategory.Config,
                    Title: belongsToDisabled
                        ? $"Config for disabled plugin: {fileName}"
                        : $"Orphaned config: {fileName}",
                    Summary: belongsToDisabled
                        ? $"Config targets GUID '{headerGuid}' ({headerPluginLine ?? "unknown"}), which only exists as a disabled plugin."
                        : $"Config targets GUID '{headerGuid}' ({headerPluginLine ?? "unknown"}), which is not present in active plugins or patchers.",
                    Targets: new[] { new FindingTarget(cfgPath, TargetRole.ManualReview, size, $"GUID: {headerGuid}") },
                    ReclaimableBytes: size,
                    SuggestedAction: "Quarantine orphaned config if you no longer use this plugin.",
                    Metadata: new Dictionary<string, string>
                    {
                        ["PluginGuid"] = headerGuid
                    }));
            }
        }

        return cfgFiles.Count;
    }
}