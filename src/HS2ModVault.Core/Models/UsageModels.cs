namespace HS2ModVault.Core.Models;

public enum CardAssetType
{
    CharacterCard,
    CoordinateCard,
    StudioScene,
    PlainPng,
    Unknown
}

public enum ModUsageCategory
{
    CharacterAndClothes,
    Studio,
    Map,
    Shader,
    Uncensor,
    Other
}

public sealed record ParsedCardInfo(
    string FilePath,
    string RelativePath,
    long SizeBytes,
    CardAssetType AssetType,
    string DisplayName,
    int EmbeddedCharacterCount,
    IReadOnlyList<string> ReferencedGuids,
    IReadOnlyList<string> ReferencedAssetBundles,
    IReadOnlyList<string> KkExPlugins,
    string? ParseError = null
);

public sealed record ModUsageEntry(
    ModArchiveInfo Mod,
    ModUsageCategory Category,
    bool IsProtectedCoreType,
    int ReferenceCount,
    IReadOnlyList<string> ReferencedByRelativePaths,
    string MatchReason
)
{
    public bool IsUsed => ReferenceCount > 0;
}

public sealed record MissingGuidSummary(
    string Guid,
    int CardCount,
    IReadOnlyList<string> SampleCardPaths
);

public sealed record UsageAnalysisStats(
    int TotalModArchives,
    long TotalModsBytes,
    int TotalPngFilesScanned,
    int CharacterCardsCount,
    int CoordinateCardsCount,
    int StudioScenesCount,
    int PlainPngsSkipped,
    int UsedModsCount,
    long UsedModsBytes,
    int UnusedModsCount,
    long UnusedModsBytes,
    int UnusedSafeReclaimableCount,
    long UnusedSafeReclaimableBytes,
    int UniqueMissingGuidsCount,
    long ElapsedMilliseconds
);

public sealed record UsageAnalysisReport(
    string TargetRootPath,
    DateTimeOffset GeneratedAtUtc,
    UsageAnalysisStats Stats,
    IReadOnlyList<ModUsageEntry> ModEntries,
    IReadOnlyList<MissingGuidSummary> MissingGuids,
    IReadOnlyList<ParsedCardInfo> CardsWithParseErrors
);

public sealed record SingleCardModMatch(
    string Guid,
    bool IsPresent,
    string? ModName,
    string? ModRelativePath,
    long SizeBytes
);

public sealed record SingleCardCheckResult(
    ParsedCardInfo Card,
    IReadOnlyList<SingleCardModMatch> PresentMods,
    IReadOnlyList<string> MissingGuids,
    IReadOnlyList<string> KkExPlugins,
    IReadOnlyList<RecoverableAssetMatch>? RecoverableIdleAssets = null,
    IReadOnlyList<string>? UnmatchedKkExPlugins = null
)
{
    public bool AllDependenciesPresent => MissingGuids.Count == 0;
}