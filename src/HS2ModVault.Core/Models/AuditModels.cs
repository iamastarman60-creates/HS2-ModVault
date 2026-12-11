namespace HS2ModVault.Core.Models;

public enum AuditSeverity
{
    Critical = 0,
    Error = 1,
    Warning = 2,
    Info = 3
}

public enum AuditCategory
{
    ModArchive,
    Plugin,
    Patcher,
    Config,
    Log
}

public enum TargetRole
{
    QuarantineCandidate,
    Keep,
    ManualReview,
    ReferenceOnly
}

public sealed record FindingTarget(
    string FilePath,
    TargetRole Role,
    long SizeBytes = 0,
    string? Note = null
);

public sealed record AuditFinding(
    string RuleId,
    AuditSeverity Severity,
    AuditCategory Category,
    string Title,
    string Summary,
    IReadOnlyList<FindingTarget> Targets,
    long ReclaimableBytes = 0,
    string? SuggestedAction = null,
    IReadOnlyDictionary<string, string>? Metadata = null
)
{
    public IReadOnlyList<string> FilePaths => Targets.Select(t => t.FilePath).ToList();
    public int SafeQuarantineCount => Targets.Count(t => t.Role == TargetRole.QuarantineCandidate);
}

public sealed record ModArchiveInfo(
    string FilePath,
    string RelativePath,
    long SizeBytes,
    string? Guid,
    string? Name,
    string? Version,
    string? Author,
    IReadOnlyList<string> Games,
    bool IsWrongGame,
    bool HasNestedManifest,
    bool RequiredXmlSanitization,
    string? ManifestError,
    ModUsageCategory Category = ModUsageCategory.Other,
    IReadOnlyList<string>? AssetBundlePaths = null,
    IReadOnlyList<string>? AdditionalGuids = null
);

public sealed record PluginAssemblyInfo(
    string FilePath,
    string RelativePath,
    string FileName,
    string NormalizedDllName,
    long SizeBytes,
    bool IsDisabled,
    string Sha256,
    bool IsManaged,
    string? AssemblyName,
    string? AssemblyVersion,
    IReadOnlyList<string> PluginGuids,
    IReadOnlyList<string> PluginNames,
    IReadOnlyList<string> TargetProcesses,
    string? InspectError
);

public sealed record ScanProgress(
    string Stage,
    int Completed,
    int Total,
    string? CurrentItem = null
);

public sealed record AuditStats(
    int TotalModArchives,
    long TotalModsBytes,
    int ActivePlugins,
    int DisabledPlugins,
    int ActivePatchers,
    int DisabledPatchers,
    int ConfigFiles,
    bool LogFileFound,
    long ElapsedMilliseconds
);

public sealed record AuditReport(
    string TargetRootPath,
    DateTimeOffset GeneratedAtUtc,
    string ToolVersion,
    AuditStats Stats,
    IReadOnlyList<AuditFinding> Findings
)
{
    public long TotalReclaimableBytes => Findings.Sum(f => f.ReclaimableBytes);
    public long SafeQuarantineBytes => Findings
        .SelectMany(f => f.Targets)
        .Where(t => t.Role == TargetRole.QuarantineCandidate)
        .DistinctBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
        .Sum(t => t.SizeBytes);

    public int CriticalCount => Findings.Count(f => f.Severity == AuditSeverity.Critical);
    public int ErrorCount => Findings.Count(f => f.Severity == AuditSeverity.Error);
    public int WarningCount => Findings.Count(f => f.Severity == AuditSeverity.Warning);
    public int InfoCount => Findings.Count(f => f.Severity == AuditSeverity.Info);
}

public sealed record QuarantineRequestItem(
    string FilePath,
    string RuleId,
    string FindingTitle
);

public sealed record QuarantinePlanItem(
    string OriginalFullPath,
    string RelativePath,
    string DestinationFullPath,
    long SizeBytes,
    string RuleId,
    string FindingTitle,
    bool CanMove,
    string? SkipReason = null
);

public sealed record QuarantinePreview(
    string GameRootPath,
    string QuarantineRootPath,
    IReadOnlyList<QuarantinePlanItem> Items
)
{
    public int MovableCount => Items.Count(i => i.CanMove);
    public int SkippedCount => Items.Count(i => !i.CanMove);
    public long TotalMovableBytes => Items.Where(i => i.CanMove).Sum(i => i.SizeBytes);
}

public sealed record QuarantineEntry(
    string OriginalFullPath,
    string RelativePath,
    string QuarantinedRelativePath,
    long SizeBytes,
    string Sha256,
    string RuleId,
    string FindingTitle,
    DateTimeOffset? RestoredAtUtc = null
);

public sealed record QuarantineBatchManifest(
    string BatchId,
    DateTimeOffset CreatedAtUtc,
    string ToolVersion,
    string GameRootPath,
    string Reason,
    List<QuarantineEntry> Entries
)
{
    public int ActiveCount => Entries.Count(e => e.RestoredAtUtc is null);
    public int RestoredCount => Entries.Count(e => e.RestoredAtUtc is not null);
    public long TotalBytes => Entries.Sum(e => e.SizeBytes);
    public bool IsFullyRestored => Entries.Count > 0 && ActiveCount == 0;
}

public sealed record RestoreResult(
    string BatchId,
    bool IsDryRun,
    int RestoredCount,
    int SkippedCount,
    IReadOnlyList<string> Messages
);