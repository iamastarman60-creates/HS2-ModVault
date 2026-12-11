namespace HS2ModVault.Core.Models;

public enum IdleAssetKind
{
    ModArchive,
    PluginDll
}

public enum IdleSourceType
{
    DisabledInPlace,
    QuarantineVault,
    ProfileMasterVault,
    MisplacedInGameDir
}

public sealed record RecoverableAssetMatch(
    string MissingId,
    IdleAssetKind Kind,
    IdleSourceType SourceType,
    string FoundFullPath,
    string FoundRelativePath,
    string TargetActivationPath,
    string DisplayName,
    long SizeBytes,
    string ActionDescription,
    string? QuarantineBatchId = null,
    string? QuarantineOriginalRelPath = null
);

public sealed record IdleRecoveryScanResult(
    IReadOnlyList<RecoverableAssetMatch> RecoverableAssets,
    IReadOnlyList<string> TrulyMissingModGuids,
    IReadOnlyList<string> UnmatchedKkExPlugins
);

public sealed record RecoveryExecutionResult(
    bool IsDryRun,
    int ActivatedCount,
    int SkippedCount,
    IReadOnlyList<string> Messages
);