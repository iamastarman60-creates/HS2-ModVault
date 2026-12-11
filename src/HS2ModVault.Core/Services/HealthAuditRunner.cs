using System.Diagnostics;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class HealthAuditRunner
{
    public const string CurrentToolVersion = "1.0.0";

    private readonly ModArchiveScanner _modScanner = new();
    private readonly PluginAndPatcherAuditor _pluginAuditor = new();
    private readonly LogOutputAuditor _logAuditor = new();

    public async Task<AuditReport> RunAsync(
        string gameRootPath,
        int maxDegreeOfParallelism = 6,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(gameRootPath))
            throw new DirectoryNotFoundException($"HS2 directory not found: {gameRootPath}");

        var sw = Stopwatch.StartNew();

        // 1. Scan mods\ archives first so log findings can resolve GUIDs -> exact .zipmod paths
        var (mods, modFindings) = await _modScanner.ScanAsync(
            gameRootPath, maxDegreeOfParallelism, progress, ct);

        // 2. Parse LogOutput.log to resolve face-skin mismatches & loaded plugin names
        progress?.Report(new ScanProgress("Analyzing LogOutput.log", 0, 1));
        var logResult = _logAuditor.Audit(gameRootPath, mods);

        // 3. Audit plugins, patchers, and configs
        var (plugins, patchers, configCount, pluginFindings) =
            _pluginAuditor.Audit(gameRootPath, logResult.LoadedPluginNames, progress);

        sw.Stop();

        var allFindings = modFindings
            .Concat(pluginFindings)
            .Concat(logResult.Findings)
            .OrderBy(f => f.Severity)
            .ThenBy(f => f.RuleId, StringComparer.Ordinal)
            .ThenByDescending(f => f.ReclaimableBytes)
            .ToList();

        var stats = new AuditStats(
            TotalModArchives: mods.Count,
            TotalModsBytes: mods.Sum(m => m.SizeBytes),
            ActivePlugins: plugins.Count(p => !p.IsDisabled),
            DisabledPlugins: plugins.Count(p => p.IsDisabled),
            ActivePatchers: patchers.Count(p => !p.IsDisabled),
            DisabledPatchers: patchers.Count(p => p.IsDisabled),
            ConfigFiles: configCount,
            LogFileFound: logResult.LogFound,
            ElapsedMilliseconds: sw.ElapsedMilliseconds
        );

        return new AuditReport(
            TargetRootPath: Path.GetFullPath(gameRootPath),
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            ToolVersion: CurrentToolVersion,
            Stats: stats,
            Findings: allFindings
        );
    }
}