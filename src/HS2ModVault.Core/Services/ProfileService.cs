using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class ProfileService
{
    public const string ProfilesVaultFolderName = "_HS2ModVault_Profiles";
    public const string MasterModsFolderName = "MasterMods";
    public const string ProfilesSubFolderName = "Profiles";
    public const string FullMasterProfileName = "Full (Master)";
    private const string VaultStateFileName = "vault_state.json";

    private static readonly string[] BlockingProcessNames =
    {
        "HoneySelect2",
        "StudioNEOV2",
        "InitSetting"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private sealed record VaultState(string ActiveProfileName, DateTimeOffset LastSwitchedUtc);

    public string GetVaultRoot(string gameRootPath) =>
        Path.Combine(Path.GetFullPath(gameRootPath), ProfilesVaultFolderName);

    public string GetMasterModsPath(string gameRootPath) =>
        Path.Combine(GetVaultRoot(gameRootPath), MasterModsFolderName);

    public string GetProfilesDir(string gameRootPath) =>
        Path.Combine(GetVaultRoot(gameRootPath), ProfilesSubFolderName);

    public ProfileVaultStatus GetStatus(string gameRootPath)
    {
        var fullRoot = Path.GetFullPath(gameRootPath);
        var modsPath = Path.Combine(fullRoot, "mods");
        var masterPath = GetMasterModsPath(fullRoot);
        var profilesDir = GetProfilesDir(fullRoot);

        var runningProc = DetectRunningGameProcess();
        bool isModsJunction = Directory.Exists(modsPath) && IsReparsePoint(modsPath);
        bool isInitialized = Directory.Exists(masterPath) && isModsJunction;

        var profiles = new List<ProfileMetadata>();
        if (Directory.Exists(masterPath))
        {
            profiles.Add(new ProfileMetadata(
                Name: FullMasterProfileName,
                Preset: ProfilePreset.Full,
                Description: "Direct junction to MasterMods (every installed archive).",
                ModCount: -1,
                LogicalBytes: 0,
                CreatedAtUtc: Directory.GetCreationTimeUtc(masterPath)));
        }

        if (Directory.Exists(profilesDir))
        {
            foreach (var jsonFile in Directory.EnumerateFiles(profilesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var meta = JsonSerializer.Deserialize<ProfileMetadata>(File.ReadAllText(jsonFile), JsonOptions);
                    if (meta is not null && Directory.Exists(Path.Combine(profilesDir, meta.Name)))
                        profiles.Add(meta);
                }
                catch
                {
                    // Skip unreadable profile metadata
                }
            }
        }

        string? activeProfile = null;
        if (isInitialized)
        {
            var statePath = Path.Combine(GetVaultRoot(fullRoot), VaultStateFileName);
            if (File.Exists(statePath))
            {
                try
                {
                    var state = JsonSerializer.Deserialize<VaultState>(File.ReadAllText(statePath), JsonOptions);
                    activeProfile = state?.ActiveProfileName;
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(activeProfile))
                activeProfile = FullMasterProfileName;
        }

        return new ProfileVaultStatus(
            IsInitialized: isInitialized,
            IsGameRunning: runningProc is not null,
            RunningProcessName: runningProc,
            ActiveProfileName: activeProfile,
            MasterModsPath: masterPath,
            Profiles: profiles.OrderByDescending(p => p.Name == FullMasterProfileName)
                              .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                              .ToList());
    }

    public string InitializeVault(string gameRootPath, bool dryRun = true)
    {
        EnsureGameNotRunning();

        var fullRoot = Path.GetFullPath(gameRootPath);
        var modsPath = Path.Combine(fullRoot, "mods");
        var vaultRoot = GetVaultRoot(fullRoot);
        var masterPath = GetMasterModsPath(fullRoot);
        var profilesDir = GetProfilesDir(fullRoot);

        if (Directory.Exists(masterPath) && Directory.Exists(modsPath) && IsReparsePoint(modsPath))
            return "Profile Vault is already initialized.";

        if (!Directory.Exists(modsPath))
            throw new DirectoryNotFoundException($"mods folder not found: {modsPath}");

        if (IsReparsePoint(modsPath))
            throw new InvalidOperationException("mods\\ is already a symlink/junction managed outside HS2ModVault.");

        if (Directory.Exists(masterPath))
            throw new InvalidOperationException($"MasterMods already exists at {masterPath}. Resolve before initializing.");

        if (dryRun)
        {
            return $"[DRY-RUN] Would move:\n  {modsPath}\n-> {masterPath}\n\nAnd create NTFS directory junction:\n  {modsPath} -> {masterPath}\n\nZero bytes copied, zero Admin rights required, 100% reversible via 'Revert to Standard mods\\'.";
        }

        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(profilesDir);

        // Instant same-volume atomic directory rename
        Directory.Move(modsPath, masterPath);
        try
        {
            CreateDirectoryJunction(modsPath, masterPath);
            SaveVaultState(vaultRoot, FullMasterProfileName);
        }
        catch
        {
            // Roll back rename if junction creation fails
            if (!Directory.Exists(modsPath) && Directory.Exists(masterPath))
                Directory.Move(masterPath, modsPath);
            throw;
        }

        return $"Profile Vault initialized! Active profile: {FullMasterProfileName}.";
    }

    public string RevertToStandardMods(string gameRootPath, bool dryRun = true)
    {
        EnsureGameNotRunning();

        var fullRoot = Path.GetFullPath(gameRootPath);
        var modsPath = Path.Combine(fullRoot, "mods");
        var masterPath = GetMasterModsPath(fullRoot);

        if (!Directory.Exists(masterPath))
            throw new InvalidOperationException("Profile Vault is not initialized (MasterMods not found).");

        if (!Directory.Exists(modsPath) || !IsReparsePoint(modsPath))
            throw new InvalidOperationException("mods\\ is not a junction; refusing to modify for safety.");

        if (dryRun)
        {
            return $"[DRY-RUN] Would remove junction '{modsPath}' (leaving all files untouched) and restore '{masterPath}' back to '{modsPath}'.";
        }

        // Deleting a junction with recursive=false removes ONLY the reparse point, never the target files
        Directory.Delete(modsPath, recursive: false);
        Directory.Move(masterPath, modsPath);

        var statePath = Path.Combine(GetVaultRoot(fullRoot), VaultStateFileName);
        if (File.Exists(statePath))
            File.Delete(statePath);

        return "Reverted cleanly to standard mods\\ directory.";
    }

    public async Task<ProfileBuildPreview> BuildPresetProfileAsync(
        string gameRootPath,
        string profileName,
        ProfilePreset preset,
        bool dryRun = true,
        int maxDegreeOfParallelism = 6,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var safeName = SanitizeProfileName(profileName);
        if (string.IsNullOrWhiteSpace(safeName) ||
            safeName.Equals(FullMasterProfileName, StringComparison.OrdinalIgnoreCase) ||
            safeName.Equals(MasterModsFolderName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose a valid profile name (not 'MasterMods' or 'Full (Master)').");
        }

        var fullRoot = Path.GetFullPath(gameRootPath);
        var masterPath = GetMasterModsPath(fullRoot);
        bool initialized = Directory.Exists(masterPath);

        if (!dryRun)
        {
            EnsureGameNotRunning();
            if (!initialized)
                throw new InvalidOperationException("Initialize the Profile Vault first before creating a zero-copy profile.");
        }

        string sourceModsDir = initialized ? masterPath : Path.Combine(fullRoot, "mods");
        List<ModArchiveInfo> included;
        List<ModArchiveInfo> excluded;
        string description;

        if (preset is ProfilePreset.UsedOnly or ProfilePreset.StudioFocus)
        {
            var analyzer = new ModUsageAnalyzer();
            var usage = await analyzer.AnalyzeAsync(
                fullRoot, maxDegreeOfParallelism, progress, ct, modsDirectoryOverride: sourceModsDir);

            if (preset == ProfilePreset.UsedOnly)
            {
                included = usage.ModEntries
                    .Where(e => !e.Mod.IsWrongGame && (e.IsUsed || e.IsProtectedCoreType))
                    .Select(e => e.Mod)
                    .ToList();
                excluded = usage.ModEntries
                    .Where(e => e.Mod.IsWrongGame || (!e.IsUsed && !e.IsProtectedCoreType))
                    .Select(e => e.Mod)
                    .ToList();
                description = "Only mods referenced by UserData cards/scenes + protected Shaders/Uncensors/Maps.";
            }
            else
            {
                included = usage.ModEntries
                    .Where(e => !e.Mod.IsWrongGame &&
                                (e.Category == ModUsageCategory.Studio || e.IsUsed || e.IsProtectedCoreType))
                    .Select(e => e.Mod)
                    .ToList();
                excluded = usage.ModEntries
                    .Where(e => e.Mod.IsWrongGame ||
                                (e.Category != ModUsageCategory.Studio && !e.IsUsed && !e.IsProtectedCoreType))
                    .Select(e => e.Mod)
                    .ToList();
                description = "All Studio prop/scene mods + Used character/clothes mods + protected core mods.";
            }
        }
        else
        {
            var scanner = new ModArchiveScanner();
            var (mods, _) = await scanner.ScanAsync(
                fullRoot, maxDegreeOfParallelism, progress, ct, modsDirectoryOverride: sourceModsDir);

            if (preset == ProfilePreset.LightweightHScene)
            {
                included = mods
                    .Where(m => !m.IsWrongGame && m.Category != ModUsageCategory.Studio)
                    .ToList();
                excluded = mods
                    .Where(m => m.IsWrongGame || m.Category == ModUsageCategory.Studio)
                    .ToList();
                description = "Lightweight H-Scene profile: all HS2 character, clothes, map, shader & uncensor mods (excludes Studio-only packs).";
            }
            else
            {
                included = mods.Where(m => !m.IsWrongGame).ToList();
                excluded = mods.Where(m => m.IsWrongGame).ToList();
                description = "All valid HS2 mods (excludes wrong-game archives).";
            }
        }

        var preview = new ProfileBuildPreview(
            ProfileName: safeName,
            Preset: preset,
            IncludedModsCount: included.Count,
            IncludedLogicalBytes: included.Sum(m => m.SizeBytes),
            ExcludedModsCount: excluded.Count,
            ExcludedLogicalBytes: excluded.Sum(m => m.SizeBytes));

        if (dryRun)
            return preview;

        var profilesDir = GetProfilesDir(fullRoot);
        Directory.CreateDirectory(profilesDir);

        var profileFolder = Path.Combine(profilesDir, safeName);
        if (Directory.Exists(profileFolder))
            Directory.Delete(profileFolder, recursive: true);

        Directory.CreateDirectory(profileFolder);

        int total = included.Count;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var mod = included[i];
            var linkPath = Path.Combine(profileFolder, mod.RelativePath);
            var linkParent = Path.GetDirectoryName(linkPath);
            if (!string.IsNullOrEmpty(linkParent))
                Directory.CreateDirectory(linkParent);

            if (!CreateHardLink(linkPath, mod.FilePath, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"CreateHardLink failed (Win32 error {err}) for '{mod.RelativePath}'. Ensure HS2 is on an NTFS drive.");
            }

            if (i == total - 1 || i % 100 == 0)
                progress?.Report(new ScanProgress($"Linking profile '{safeName}'", i + 1, total));
        }

        var metadata = new ProfileMetadata(
            Name: safeName,
            Preset: preset,
            Description: description,
            ModCount: included.Count,
            LogicalBytes: preview.IncludedLogicalBytes,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var metaPath = Path.Combine(profilesDir, $"{safeName}.json");
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(metadata, JsonOptions), ct);

        return preview;
    }

    public string SwitchProfile(string gameRootPath, string profileName, bool dryRun = true)
    {
        EnsureGameNotRunning();

        var fullRoot = Path.GetFullPath(gameRootPath);
        var modsPath = Path.Combine(fullRoot, "mods");
        var vaultRoot = GetVaultRoot(fullRoot);
        var masterPath = GetMasterModsPath(fullRoot);

        if (!Directory.Exists(masterPath) || !Directory.Exists(modsPath) || !IsReparsePoint(modsPath))
            throw new InvalidOperationException("Profile Vault is not initialized. Initialize it before switching profiles.");

        string targetDir = profileName.Equals(FullMasterProfileName, StringComparison.OrdinalIgnoreCase)
            ? masterPath
            : Path.Combine(GetProfilesDir(fullRoot), profileName);

        if (!Directory.Exists(targetDir))
            throw new DirectoryNotFoundException($"Profile folder not found: {targetDir}");

        if (dryRun)
            return $"[DRY-RUN] Would repoint junction '{modsPath}' -> '{targetDir}'.";

        Directory.Delete(modsPath, recursive: false);
        CreateDirectoryJunction(modsPath, targetDir);
        SaveVaultState(vaultRoot, profileName);

        return $"Switched active profile to '{profileName}'.";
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

    private static void EnsureGameNotRunning()
    {
        var proc = DetectRunningGameProcess();
        if (proc is not null)
            throw new InvalidOperationException($"{proc}.exe is currently running. Close Honey Select 2 / StudioNEOV2 first.");
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0 || !Directory.Exists(junctionPath))
            throw new IOException($"Failed to create NTFS junction (exit {proc.ExitCode}): {stderr} {stdout}".Trim());
    }

    private static void SaveVaultState(string vaultRoot, string activeProfileName)
    {
        var state = new VaultState(activeProfileName, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(vaultRoot, VaultStateFileName), JsonSerializer.Serialize(state, JsonOptions));
    }

    private static string SanitizeProfileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Trim().Where(c => !invalid.Contains(c)).ToArray());
        return cleaned.Trim('.');
    }
}