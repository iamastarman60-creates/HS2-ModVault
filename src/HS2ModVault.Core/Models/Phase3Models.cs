namespace HS2ModVault.Core.Models;

public enum ProfilePreset
{
    Full,
    UsedOnly,
    LightweightHScene,
    StudioFocus
}

public sealed record ProfileMetadata(
    string Name,
    ProfilePreset Preset,
    string Description,
    int ModCount,
    long LogicalBytes,
    DateTimeOffset CreatedAtUtc
);

public sealed record ProfileVaultStatus(
    bool IsInitialized,
    bool IsGameRunning,
    string? RunningProcessName,
    string? ActiveProfileName,
    string MasterModsPath,
    IReadOnlyList<ProfileMetadata> Profiles
);

public sealed record ProfileBuildPreview(
    string ProfileName,
    ProfilePreset Preset,
    int IncludedModsCount,
    long IncludedLogicalBytes,
    int ExcludedModsCount,
    long ExcludedLogicalBytes
);

public sealed record PackedModItem(
    string Guid,
    string RelativeModPath,
    string SourceFullPath,
    long SizeBytes
);

public sealed record ScenePackPreview(
    ParsedCardInfo SourceAsset,
    IReadOnlyList<PackedModItem> ModsToPack,
    IReadOnlyList<string> MissingGuids,
    long TotalEstimatedBytes
);

public sealed record ScenePackResult(
    string OutputZipPath,
    long OutputZipBytes,
    int PackedModsCount,
    int MissingGuidsCount,
    long ElapsedMilliseconds
);