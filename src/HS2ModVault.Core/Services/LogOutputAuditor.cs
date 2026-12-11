using System.Text.RegularExpressions;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed record LogAuditResult(
    bool LogFound,
    IReadOnlySet<string> LoadedPluginNames,
    IReadOnlyList<AuditFinding> Findings
);

public sealed class LogOutputAuditor
{
    private static readonly Regex LoadedPluginRegex =
        new(@"\[Info\s*:\s*BepInEx\]\s+Loading\s+\[(.+?)\s+[\d\.a-zA-Z\-]+\]", RegexOptions.Compiled);

    private static readonly Regex SplashMissingExeRegex =
        new(@"\[Error\s*:\s*Splash\]\s+Failed to start GUI:.*FileNotFoundException:\s+Executable not found or inaccessible at\s+(.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FaceSkinMismatchRegex =
        new(@"\[Error\s*:\s*Sideloader\]\s+Error resolving face skins.*?GUID:([^,\s]+),\s*skin ID:(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SkippedArchiveRegex =
        new(@"\[Info\s*:\s*Sideloader\]\s+Skipping archive ""([^""]+)""\s+because\s+(.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex GenericErrorRegex =
        new(@"\[(Error|Fatal)\s*:\s*([^\]]+)\]\s+(.+)$", RegexOptions.Compiled);

    public LogAuditResult Audit(string gameRootPath, IReadOnlyList<ModArchiveInfo> scannedMods)
    {
        var logPath = Path.Combine(gameRootPath, "BepInEx", "LogOutput.log");
        var loadedPluginNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var findings = new List<AuditFinding>();

        if (!File.Exists(logPath))
            return new LogAuditResult(false, loadedPluginNames, findings);

        var modByGuid = scannedMods
            .Where(m => !string.IsNullOrWhiteSpace(m.Guid))
            .GroupBy(m => m.Guid!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var splashMissingExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var faceSkinErrorsByGuid = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var skippedByLog = new List<(string RelPath, string Reason)>();
        var otherErrors = new Dictionary<string, int>(StringComparer.Ordinal);

        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
        {
            while (reader.ReadLine() is { } line)
            {
                var loadMatch = LoadedPluginRegex.Match(line);
                if (loadMatch.Success)
                {
                    loadedPluginNames.Add(loadMatch.Groups[1].Value.Trim());
                    continue;
                }

                var splashMatch = SplashMissingExeRegex.Match(line);
                if (splashMatch.Success)
                {
                    splashMissingExes.Add(splashMatch.Groups[1].Value.Trim());
                    continue;
                }

                var faceMatch = FaceSkinMismatchRegex.Match(line);
                if (faceMatch.Success)
                {
                    var guid = faceMatch.Groups[1].Value.Trim();
                    var skinId = faceMatch.Groups[2].Value.Trim();
                    if (!faceSkinErrorsByGuid.TryGetValue(guid, out var ids))
                    {
                        ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        faceSkinErrorsByGuid[guid] = ids;
                    }
                    ids.Add(skinId);
                    continue;
                }

                var skipMatch = SkippedArchiveRegex.Match(line);
                if (skipMatch.Success)
                {
                    skippedByLog.Add((skipMatch.Groups[1].Value.Trim(), skipMatch.Groups[2].Value.Trim()));
                    continue;
                }

                var errMatch = GenericErrorRegex.Match(line);
                if (errMatch.Success)
                {
                    var key = $"[{errMatch.Groups[1].Value}:{errMatch.Groups[2].Value.Trim()}] {errMatch.Groups[3].Value.Trim()}";
                    otherErrors[key] = otherErrors.TryGetValue(key, out int count) ? count + 1 : 1;
                }
            }
        }

        // LOG-001: Missing SplashScreen GUI executable reported at runtime
        if (splashMissingExes.Count > 0)
        {
            var targets = new List<FindingTarget>
            {
                new(logPath, TargetRole.ReferenceOnly, 0, "Runtime log reference")
            };
            targets.AddRange(splashMissingExes.Select(exe =>
                new FindingTarget(exe, TargetRole.ReferenceOnly, 0, "Expected executable not found")));

            findings.Add(new AuditFinding(
                RuleId: "LOG-001",
                Severity: AuditSeverity.Error,
                Category: AuditCategory.Log,
                Title: $"SplashScreen GUI failed to launch ({splashMissingExes.Count} missing executable path(s))",
                Summary: "LogOutput.log recorded FileNotFoundException(s) for: " + string.Join(" | ", splashMissingExes),
                Targets: targets,
                SuggestedAction: "Quarantine the older SplashScreen patcher (PAT-001) and restore the matching GUI exe (or quarantine SplashScreen)."));
        }

        // LOG-002: Face-skin / head-ID mismatches resolved to exact .zipmod files
        foreach (var (guid, skinIds) in faceSkinErrorsByGuid.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var matchedMods = modByGuid.TryGetValue(guid, out var mods) ? mods : new List<ModArchiveInfo>();
            var targets = matchedMods.Count > 0
                ? matchedMods.Select(m => new FindingTarget(m.FilePath, TargetRole.ManualReview, m.SizeBytes, $"Skin IDs failed: {skinIds.Count}")).ToList()
                : new List<FindingTarget> { new(logPath, TargetRole.ReferenceOnly, 0, "Archive not found in mods\\") };

            long size = matchedMods.Sum(m => m.SizeBytes);
            var idPreview = string.Join(", ", skinIds.OrderBy(id => id).Take(10));
            if (skinIds.Count > 10)
                idPreview += $" (+{skinIds.Count - 10} more)";

            findings.Add(new AuditFinding(
                RuleId: "LOG-002",
                Severity: AuditSeverity.Error,
                Category: AuditCategory.Log,
                Title: $"Face-skin head-ID mismatch for GUID '{guid}' ({skinIds.Count} skin ID(s))",
                Summary: matchedMods.Count > 0
                    ? $"Sideloader failed resolving skin IDs [{idPreview}] in: {string.Join(", ", matchedMods.Select(m => m.RelativePath))}"
                    : $"Sideloader failed resolving skin IDs [{idPreview}]. Archive with GUID '{guid}' not found in current mods scan.",
                Targets: targets,
                ReclaimableBytes: size,
                SuggestedAction: "Check for an updated HS2 version of this face-skin zipmod, fix head IDs, or quarantine.",
                Metadata: new Dictionary<string, string>
                {
                    ["Guid"] = guid,
                    ["SkinIdCount"] = skinIds.Count.ToString()
                }));
        }

        // LOG-003: Cross-check Sideloader log skips not already caught by static MOD-001
        var staticWrongPaths = new HashSet<string>(
            scannedMods.Where(m => m.IsWrongGame).Select(m => m.RelativePath),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (relPath, reason) in skippedByLog)
        {
            if (staticWrongPaths.Contains(relPath))
                continue;

            var fullPath = Path.Combine(gameRootPath, "mods", relPath);
            long size = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;

            findings.Add(new AuditFinding(
                RuleId: "LOG-003",
                Severity: AuditSeverity.Warning,
                Category: AuditCategory.Log,
                Title: $"Sideloader skipped archive (from log): {Path.GetFileName(relPath)}",
                Summary: $"LogOutput.log reported skipping '{relPath}' because {reason}",
                Targets: new[] { new FindingTarget(fullPath, TargetRole.ManualReview, size, reason) },
                ReclaimableBytes: size,
                SuggestedAction: "Inspect or quarantine skipped archive."));
        }

        // LOG-004: Any other deduplicated Error/Fatal lines
        foreach (var (msg, count) in otherErrors.OrderByDescending(kv => kv.Value).Take(25))
        {
            findings.Add(new AuditFinding(
                RuleId: "LOG-004",
                Severity: msg.StartsWith("[Fatal", StringComparison.Ordinal) ? AuditSeverity.Critical : AuditSeverity.Error,
                Category: AuditCategory.Log,
                Title: $"Runtime log error ({count}x)",
                Summary: msg,
                Targets: new[] { new FindingTarget(logPath, TargetRole.ReferenceOnly) },
                SuggestedAction: "Review BepInEx\\LogOutput.log context."));
        }

        return new LogAuditResult(true, loadedPluginNames, findings);
    }
}