using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class ModArchiveScanner
{
    private static readonly Regex StrayAmpersandRegex =
        new(@"&(?!amp;|lt;|gt;|quot;|apos;|#\d+;|#x[0-9a-fA-F]+;)", RegexOptions.Compiled);

    private static readonly HashSet<string> ValidHs2GameTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "honeyselect2",
        "honeyselect2dx",
        "honeyselect2libido",
        "honeyselect2libidodx",
        "hs2",
        "studioneov2"
    };

    public async Task<(IReadOnlyList<ModArchiveInfo> Archives, IReadOnlyList<AuditFinding> Findings)> ScanAsync(
        string gameRootPath,
        int maxDegreeOfParallelism = 6,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default,
        string? modsDirectoryOverride = null)
    {
        var modsRoot = modsDirectoryOverride ?? Path.Combine(gameRootPath, "mods");
        if (!Directory.Exists(modsRoot))
        {
            return (Array.Empty<ModArchiveInfo>(), new[]
            {
                new AuditFinding(
                    RuleId: "MOD-000",
                    Severity: AuditSeverity.Error,
                    Category: AuditCategory.ModArchive,
                    Title: "mods directory not found",
                    Summary: $"Expected Sideloader mods directory does not exist: {modsRoot}",
                    Targets: new[] { new FindingTarget(modsRoot, TargetRole.ReferenceOnly) })
            });
        }

        var archiveFiles = Directory.EnumerateFiles(modsRoot, "*.*", SearchOption.AllDirectories)
            .Where(f =>
            {
                var ext = Path.GetExtension(f);
                return ext.Equals(".zipmod", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        var results = new ConcurrentBag<ModArchiveInfo>();
        int total = archiveFiles.Count;
        int completed = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxDegreeOfParallelism, 1, 16),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(archiveFiles, parallelOptions, (filePath, token) =>
        {
            token.ThrowIfCancellationRequested();
            var info = InspectArchive(filePath, modsRoot);
            results.Add(info);

            int done = Interlocked.Increment(ref completed);
            if (done == total || done % 50 == 0)
            {
                progress?.Report(new ScanProgress("Scanning mods", done, total, info.RelativePath));
            }

            return ValueTask.CompletedTask;
        });

        var ordered = results.OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        var findings = BuildFindings(ordered);
        return (ordered, findings);
    }

    private static ModArchiveInfo InspectArchive(string filePath, string modsRoot)
    {
        var relPath = Path.GetRelativePath(modsRoot, filePath);
        long size = 0;

        try
        {
            size = new FileInfo(filePath).Length;
            using var archive = ZipFile.OpenRead(filePath);

            var (category, bundlePaths) = ClassifyArchiveEntries(archive, relPath);

            var rootManifest = archive.Entries.FirstOrDefault(e =>
                e.FullName.Equals("manifest.xml", StringComparison.OrdinalIgnoreCase));

            bool nested = false;
            var manifestEntry = rootManifest;
            if (manifestEntry is null)
            {
                manifestEntry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("manifest.xml", StringComparison.OrdinalIgnoreCase));
                nested = manifestEntry is not null;
            }

            if (manifestEntry is null)
            {
                return new ModArchiveInfo(
                    filePath, relPath, size,
                    null, null, null, null, Array.Empty<string>(),
                    false, false, false, "Missing manifest.xml",
                    category, bundlePaths);
            }

            string xmlText;
            using (var stream = manifestEntry.Open())
            using (var reader = new StreamReader(stream))
            {
                xmlText = reader.ReadToEnd();
            }

            var (doc, sanitized, xmlErr) = ParseManifestXml(xmlText);
            if (doc?.Root is null)
            {
                return new ModArchiveInfo(
                    filePath, relPath, size,
                    null, null, null, null, Array.Empty<string>(),
                    false, nested, sanitized, xmlErr ?? "Empty or invalid manifest.xml",
                    category, bundlePaths);
            }

            var root = doc.Root;
            string? guid = GetElementValue(root, "guid");
            string? name = GetElementValue(root, "name");
            string? version = GetElementValue(root, "version");
            string? author = GetElementValue(root, "author");

            var games = root.Elements()
                .Where(e => e.Name.LocalName.Equals("game", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Extract sub-GUIDs declared inside manifest extensions (e.g. UncensorSelector body/penis/balls GUIDs)
            var subGuids = ExtractAdditionalManifestGuids(root, guid);
            if (subGuids.Count > 0 && category == ModUsageCategory.Other)
                category = ModUsageCategory.Uncensor;

            bool isWrongGame = games.Count > 0 && !games.Any(IsHs2CompatibleGame);

            return new ModArchiveInfo(
                filePath, relPath, size,
                Guid: guid,
                Name: name,
                Version: version,
                Author: author,
                Games: games,
                IsWrongGame: isWrongGame,
                HasNestedManifest: nested,
                RequiredXmlSanitization: sanitized,
                ManifestError: string.IsNullOrWhiteSpace(guid) ? "manifest.xml has empty <guid>" : null,
                Category: category,
                AssetBundlePaths: bundlePaths,
                AdditionalGuids: subGuids);
        }
        catch (InvalidDataException ex)
        {
            return new ModArchiveInfo(
                filePath, relPath, size,
                null, null, null, null, Array.Empty<string>(),
                false, false, false,
                $"Corrupt or unsupported zip archive: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new ModArchiveInfo(
                filePath, relPath, size,
                null, null, null, null, Array.Empty<string>(),
                false, false, false,
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<string> ExtractAdditionalManifestGuids(XElement root, string? primaryGuid)
    {
        var extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var el in root.Descendants())
        {
            // Skip direct child <guid> (already captured as primary)
            if (el.Parent == root && el.Name.LocalName.Equals("guid", StringComparison.OrdinalIgnoreCase))
                continue;

            // Nested <guid> elements (e.g. <AI_UncensorSelector><body ...><guid>...</guid>)
            if (el.Name.LocalName.Equals("guid", StringComparison.OrdinalIgnoreCase))
            {
                var val = el.Value.Trim();
                if (!string.IsNullOrWhiteSpace(val) && !val.Equals(primaryGuid, StringComparison.OrdinalIgnoreCase))
                    extras.Add(val);
            }

            // guid="..." attributes (e.g. <body guid="bp.sac_roastie" .../>)
            foreach (var attr in el.Attributes())
            {
                if (attr.Name.LocalName.Equals("guid", StringComparison.OrdinalIgnoreCase))
                {
                    var val = attr.Value.Trim();
                    if (!string.IsNullOrWhiteSpace(val) && !val.Equals(primaryGuid, StringComparison.OrdinalIgnoreCase))
                        extras.Add(val);
                }
            }
        }

        return extras.ToList();
    }

    private static (ModUsageCategory Category, List<string> BundlePaths) ClassifyArchiveEntries(
        ZipArchive archive,
        string relativePath)
    {
        var bundles = new List<string>();
        var lowerRel = relativePath.Replace('\\', '/').ToLowerInvariant();

        bool hasChara = false;
        bool hasStudio = false;
        bool hasMap = false;

        bool hasShaderPath = lowerRel.Contains("materialeditor shaders")
                          || lowerRel.Contains("shader");
        bool hasMapPath = lowerRel.Contains("sideloader modpack - maps")
                       || lowerRel.Contains("/maps/")
                       || lowerRel.Contains("map0")
                       || lowerRel.Contains("map_");
        bool hasUncensor = lowerRel.Contains("uncensorselector")
                        || lowerRel.Contains("uncensor");
        bool hasShader = hasShaderPath;

        foreach (var entry in archive.Entries)
        {
            var full = entry.FullName.Replace('\\', '/');
            var lower = full.ToLowerInvariant();

            if (lower.Contains("abdata/list/characustom/") || lower.Contains("abdata/chara/"))
                hasChara = true;
            if (lower.Contains("abdata/studio/"))
                hasStudio = true;
            if (lower.Contains("abdata/map/") || lower.Contains("abdata/list/map/") || lower.Contains("abdata/adv/scene/"))
                hasMap = true;
            if (lower.Contains("shader"))
                hasShader = true;
            if (lower.Contains("uncensor") || lower.Contains("oo_base"))
                hasUncensor = true;

            if (lower.EndsWith(".unity3d", StringComparison.Ordinal))
            {
                int idx = lower.IndexOf("abdata/", StringComparison.Ordinal);
                var normalized = idx >= 0 ? lower[(idx + 7)..] : lower;
                if (bundles.Count < 128)
                    bundles.Add(normalized);
            }
        }

        ModUsageCategory category;
        if (hasUncensor) category = ModUsageCategory.Uncensor;
        else if (hasShaderPath || (hasShader && !hasChara && !hasStudio)) category = ModUsageCategory.Shader;
        else if (hasMapPath || (hasMap && !hasChara)) category = ModUsageCategory.Map;
        else if (hasChara) category = ModUsageCategory.CharacterAndClothes;
        else if (hasStudio) category = ModUsageCategory.Studio;
        else if (hasShader) category = ModUsageCategory.Shader;
        else category = ModUsageCategory.Other;

        return (category, bundles);
    }

    private static (XDocument? Doc, bool Sanitized, string? Error) ParseManifestXml(string rawXml)
    {
        try
        {
            return (XDocument.Parse(rawXml, LoadOptions.None), false, null);
        }
        catch (XmlException)
        {
            try
            {
                var cleaned = new string(rawXml.Where(c => c == '\t' || c == '\r' || c == '\n' || c >= 0x20).ToArray());
                cleaned = StrayAmpersandRegex.Replace(cleaned, "&amp;");
                return (XDocument.Parse(cleaned, LoadOptions.None), true, null);
            }
            catch (Exception ex)
            {
                return (null, true, $"Malformed manifest.xml: {ex.Message}");
            }
        }
    }

    private static string? GetElementValue(XElement root, string localName)
    {
        return root.Elements()
            .FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            ?.Value.Trim();
    }

    private static bool IsHs2CompatibleGame(string rawGame)
    {
        var normalized = new string(rawGame.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return ValidHs2GameTokens.Contains(normalized);
    }

    private static bool AreLikelySameMod(IReadOnlyList<ModArchiveInfo> items)
    {
        if (items.Select(i => Path.GetFileName(i.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            return true;

        var authors = items
            .Select(i => NormalizeToken(i.Author))
            .Where(a => !string.IsNullOrEmpty(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (authors.Count == 1 && items.All(i => !string.IsNullOrWhiteSpace(i.Author)))
            return true;

        var names = items
            .Select(i => NormalizeToken(i.Name))
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 1 && items.All(i => !string.IsNullOrWhiteSpace(i.Name)))
            return true;

        return false;
    }

    private static string NormalizeToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return new string(text.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    private static List<AuditFinding> BuildFindings(List<ModArchiveInfo> archives)
    {
        var findings = new List<AuditFinding>();

        // MOD-001: Wrong-game zipmods
        foreach (var mod in archives.Where(a => a.IsWrongGame))
        {
            var gameList = string.Join(", ", mod.Games);
            findings.Add(new AuditFinding(
                RuleId: "MOD-001",
                Severity: AuditSeverity.Warning,
                Category: AuditCategory.ModArchive,
                Title: $"Wrong-game archive ({gameList}): {Path.GetFileName(mod.FilePath)}",
                Summary: $"Manifest targets [{gameList}] only (not HS2). Sideloader skips this file at startup.",
                Targets: new[]
                {
                    new FindingTarget(mod.FilePath, TargetRole.QuarantineCandidate, mod.SizeBytes, $"Targets {gameList} only")
                },
                ReclaimableBytes: mod.SizeBytes,
                SuggestedAction: "Safe to quarantine (never loaded by Honey Select 2).",
                Metadata: new Dictionary<string, string>
                {
                    ["Guid"] = mod.Guid ?? "(none)",
                    ["Games"] = gameList
                }));
        }

        // MOD-002 (Same-mod duplicates) vs MOD-006 (Cross-author collisions)
        var dupGroups = archives
            .Where(a => !a.IsWrongGame && !string.IsNullOrWhiteSpace(a.Guid))
            .GroupBy(a => a.Guid!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var group in dupGroups)
        {
            var items = group
                .OrderByDescending(i => i.Version, Comparer<string?>.Create(VersionComparer.Compare))
                .ThenByDescending(i => i.RelativePath.Contains("Exclusive HS2", StringComparison.OrdinalIgnoreCase))
                .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (AreLikelySameMod(items))
            {
                var keeper = items[0];
                var extras = items.Skip(1).ToList();
                var targets = new List<FindingTarget>
                {
                    new(keeper.FilePath, TargetRole.Keep, keeper.SizeBytes, $"Keep ({VersionComparer.FormatVersion(keeper.Version)})")
                };
                targets.AddRange(extras.Select(e =>
                    new FindingTarget(e.FilePath, TargetRole.QuarantineCandidate, e.SizeBytes, $"Superseded/duplicate ({VersionComparer.FormatVersion(e.Version)})")));

                var details = string.Join(" | ", items.Select(i => $"{i.RelativePath} ({VersionComparer.FormatVersion(i.Version)})"));
                findings.Add(new AuditFinding(
                    RuleId: "MOD-002",
                    Severity: AuditSeverity.Warning,
                    Category: AuditCategory.ModArchive,
                    Title: $"Duplicate/older mod versions: {group.Key} ({items.Count} files)",
                    Summary: $"Multiple copies/versions of the same mod share GUID '{group.Key}'. Sideloader keeps only one: {details}",
                    Targets: targets,
                    ReclaimableBytes: extras.Sum(e => e.SizeBytes),
                    SuggestedAction: $"Keep {Path.GetFileName(keeper.FilePath)} ({VersionComparer.FormatVersion(keeper.Version)}) and quarantine {extras.Count} redundant file(s).",
                    Metadata: new Dictionary<string, string>
                    {
                        ["Guid"] = group.Key,
                        ["Count"] = items.Count.ToString()
                    }));
            }
            else
            {
                var targets = items
                    .Select(i => new FindingTarget(
                        i.FilePath,
                        TargetRole.ManualReview,
                        i.SizeBytes,
                        $"Author: {i.Author ?? "?"} | Name: {i.Name ?? "?"} ({VersionComparer.FormatVersion(i.Version)})"))
                    .ToList();

                var details = string.Join(" | ", items.Select(i =>
                    $"{i.RelativePath} [Author: {i.Author ?? "?"}, {VersionComparer.FormatVersion(i.Version)}]"));

                findings.Add(new AuditFinding(
                    RuleId: "MOD-006",
                    Severity: AuditSeverity.Error,
                    Category: AuditCategory.ModArchive,
                    Title: $"Cross-author GUID collision: {group.Key} ({items.Count} distinct mods)",
                    Summary: $"Different mods share GUID '{group.Key}', causing Sideloader to silently drop one of them: {details}",
                    Targets: targets,
                    ReclaimableBytes: 0,
                    SuggestedAction: "Manual review required: do NOT auto-quarantine. Inspect both archives or re-GUID one manifest.",
                    Metadata: new Dictionary<string, string>
                    {
                        ["Guid"] = group.Key,
                        ["Count"] = items.Count.ToString()
                    }));
            }
        }

        // MOD-003: Nested manifest.xml
        foreach (var mod in archives.Where(a => a.HasNestedManifest))
        {
            findings.Add(new AuditFinding(
                RuleId: "MOD-003",
                Severity: AuditSeverity.Error,
                Category: AuditCategory.ModArchive,
                Title: $"Nested manifest.xml (not at archive root): {Path.GetFileName(mod.FilePath)}",
                Summary: "Sideloader requires manifest.xml at the root of the archive; nested manifests are ignored.",
                Targets: new[] { new FindingTarget(mod.FilePath, TargetRole.ManualReview, mod.SizeBytes, "Repack or quarantine") },
                ReclaimableBytes: mod.SizeBytes,
                SuggestedAction: "Repack archive with manifest.xml at root or quarantine."));
        }

        // MOD-004: Corrupt archives / missing manifest
        foreach (var mod in archives.Where(a => a.ManifestError is not null))
        {
            bool isCorrupt = mod.ManifestError!.StartsWith("Corrupt", StringComparison.OrdinalIgnoreCase);
            findings.Add(new AuditFinding(
                RuleId: "MOD-004",
                Severity: isCorrupt ? AuditSeverity.Error : AuditSeverity.Warning,
                Category: AuditCategory.ModArchive,
                Title: $"Invalid mod archive: {Path.GetFileName(mod.FilePath)}",
                Summary: mod.ManifestError!,
                Targets: new[] { new FindingTarget(mod.FilePath, TargetRole.ManualReview, mod.SizeBytes, mod.ManifestError) },
                ReclaimableBytes: mod.SizeBytes,
                SuggestedAction: "Inspect archive; quarantine if not a valid Sideloader zipmod."));
        }

        // MOD-005: Non-standard XML
        foreach (var mod in archives.Where(a => a.RequiredXmlSanitization && a.ManifestError is null))
        {
            findings.Add(new AuditFinding(
                RuleId: "MOD-005",
                Severity: AuditSeverity.Info,
                Category: AuditCategory.ModArchive,
                Title: $"Non-standard XML in manifest.xml: {Path.GetFileName(mod.FilePath)}",
                Summary: "manifest.xml contained unescaped characters (e.g. '&') that required fallback sanitization to parse.",
                Targets: new[] { new FindingTarget(mod.FilePath, TargetRole.ReferenceOnly, mod.SizeBytes) },
                SuggestedAction: "Informational; usually handled by IllusionFixes Manifest Corrector."));
        }

        return findings;
    }
}