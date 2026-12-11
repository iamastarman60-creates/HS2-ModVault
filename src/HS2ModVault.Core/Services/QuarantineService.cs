using System.Security.Cryptography;
using System.Text.Json;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class QuarantineService
{
    public const string QuarantineFolderName = "_HS2ModVault_Quarantine";
    public const string ManifestFileName = "undo_manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string GetQuarantineRoot(string gameRootPath) =>
        Path.Combine(Path.GetFullPath(gameRootPath), QuarantineFolderName);

    public QuarantinePreview Preview(string gameRootPath, IEnumerable<QuarantineRequestItem> requests)
    {
        var fullRoot = Path.GetFullPath(gameRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var qRoot = GetQuarantineRoot(fullRoot);
        var batchPreviewDir = Path.Combine(qRoot, "<timestamp_batch>", "files");
        var plan = new List<QuarantinePlanItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var req in requests)
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                continue;

            var fullPath = Path.GetFullPath(req.FilePath);
            if (!seen.Add(fullPath))
                continue;

            if (!IsPathInsideRoot(fullPath, fullRoot))
            {
                plan.Add(new QuarantinePlanItem(
                    fullPath, fullPath, string.Empty, 0, req.RuleId, req.FindingTitle,
                    CanMove: false, SkipReason: "Path is outside the target HS2 directory."));
                continue;
            }

            if (IsPathInsideRoot(fullPath, qRoot))
            {
                plan.Add(new QuarantinePlanItem(
                    fullPath, Path.GetRelativePath(fullRoot, fullPath), string.Empty, 0, req.RuleId, req.FindingTitle,
                    CanMove: false, SkipReason: "File is already inside the quarantine folder."));
                continue;
            }

            if (!File.Exists(fullPath))
            {
                plan.Add(new QuarantinePlanItem(
                    fullPath, Path.GetRelativePath(fullRoot, fullPath), string.Empty, 0, req.RuleId, req.FindingTitle,
                    CanMove: false, SkipReason: "File does not exist on disk."));
                continue;
            }

            var relPath = Path.GetRelativePath(fullRoot, fullPath);
            var size = new FileInfo(fullPath).Length;
            var dest = Path.Combine(batchPreviewDir, relPath);

            plan.Add(new QuarantinePlanItem(
                fullPath, relPath, dest, size, req.RuleId, req.FindingTitle, CanMove: true));
        }

        return new QuarantinePreview(fullRoot, qRoot, plan);
    }

    public async Task<QuarantineBatchManifest> ExecuteAsync(
        string gameRootPath,
        IEnumerable<QuarantineRequestItem> requests,
        string reason = "Health Audit Quarantine",
        CancellationToken ct = default)
    {
        var preview = Preview(gameRootPath, requests);
        var movable = preview.Items.Where(i => i.CanMove).ToList();
        if (movable.Count == 0)
            throw new InvalidOperationException("No eligible files to quarantine.");

        var now = DateTimeOffset.UtcNow;
        var batchId = $"{now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        var batchDir = Path.Combine(preview.QuarantineRootPath, batchId);
        var filesDir = Path.Combine(batchDir, "files");
        Directory.CreateDirectory(filesDir);

        var entries = new List<QuarantineEntry>();
        var manifest = new QuarantineBatchManifest(
            BatchId: batchId,
            CreatedAtUtc: now,
            ToolVersion: HealthAuditRunner.CurrentToolVersion,
            GameRootPath: preview.GameRootPath,
            Reason: reason,
            Entries: entries);

        var manifestPath = Path.Combine(batchDir, ManifestFileName);

        foreach (var item in movable)
        {
            ct.ThrowIfCancellationRequested();

            var sha256 = await ComputeSha256Async(item.OriginalFullPath, ct);
            var destPath = Path.Combine(filesDir, item.RelativePath);
            var destParent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destParent))
                Directory.CreateDirectory(destParent);

            File.Move(item.OriginalFullPath, destPath);

            entries.Add(new QuarantineEntry(
                OriginalFullPath: item.OriginalFullPath,
                RelativePath: item.RelativePath,
                QuarantinedRelativePath: Path.Combine("files", item.RelativePath),
                SizeBytes: item.SizeBytes,
                Sha256: sha256,
                RuleId: item.RuleId,
                FindingTitle: item.FindingTitle));

            // Persist incrementally so undo metadata is always intact even on interruption
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), ct);
        }

        return manifest;
    }

    public IReadOnlyList<QuarantineBatchManifest> ListBatches(string gameRootPath)
    {
        var qRoot = GetQuarantineRoot(gameRootPath);
        if (!Directory.Exists(qRoot))
            return Array.Empty<QuarantineBatchManifest>();

        var batches = new List<QuarantineBatchManifest>();
        foreach (var dir in Directory.EnumerateDirectories(qRoot))
        {
            var manifestPath = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<QuarantineBatchManifest>(json, JsonOptions);
                if (manifest is not null)
                    batches.Add(manifest);
            }
            catch
            {
                // Skip unreadable manifests
            }
        }

        return batches.OrderByDescending(b => b.CreatedAtUtc).ToList();
    }

    public async Task<RestoreResult> RestoreBatchAsync(
        string gameRootPath,
        string batchId,
        bool dryRun = true,
        CancellationToken ct = default)
    {
        var qRoot = GetQuarantineRoot(gameRootPath);
        var batchDir = Path.Combine(qRoot, batchId);
        var manifestPath = Path.Combine(batchDir, ManifestFileName);

        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Quarantine batch manifest not found: {manifestPath}");

        var json = await File.ReadAllTextAsync(manifestPath, ct);
        var manifest = JsonSerializer.Deserialize<QuarantineBatchManifest>(json, JsonOptions)
            ?? throw new InvalidDataException("Invalid undo_manifest.json.");

        int restored = 0;
        int skipped = 0;
        var messages = new List<string>();
        bool modified = false;

        for (int i = 0; i < manifest.Entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = manifest.Entries[i];
            if (entry.RestoredAtUtc is not null)
            {
                skipped++;
                messages.Add($"[Already restored] {entry.RelativePath}");
                continue;
            }

            var quarantinedPath = Path.Combine(batchDir, entry.QuarantinedRelativePath);
            if (!File.Exists(quarantinedPath))
            {
                skipped++;
                messages.Add($"[Missing in vault] {entry.RelativePath}");
                continue;
            }

            if (File.Exists(entry.OriginalFullPath))
            {
                skipped++;
                messages.Add($"[Collision - destination exists] {entry.RelativePath}");
                continue;
            }

            if (dryRun)
            {
                restored++;
                messages.Add($"[Dry-Run Restore] {entry.RelativePath}");
                continue;
            }

            var currentHash = await ComputeSha256Async(quarantinedPath, ct);
            if (!string.Equals(currentHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                messages.Add($"[Hash mismatch - skipped for safety] {entry.RelativePath}");
                continue;
            }

            var targetDir = Path.GetDirectoryName(entry.OriginalFullPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            File.Move(quarantinedPath, entry.OriginalFullPath);
            manifest.Entries[i] = entry with { RestoredAtUtc = DateTimeOffset.UtcNow };
            modified = true;
            restored++;
            messages.Add($"[Restored] {entry.RelativePath}");
        }

        if (!dryRun && modified)
        {
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), ct);
            PruneEmptyDirectories(Path.Combine(batchDir, "files"));
        }

        return new RestoreResult(batchId, dryRun, restored, skipped, messages);
    }

    public async Task<RestoreResult> RestoreSingleEntryAsync(
    string gameRootPath,
    string batchId,
    string targetRelativePath,
    bool dryRun = true,
    CancellationToken ct = default)
{
    var qRoot = GetQuarantineRoot(gameRootPath);
    var batchDir = Path.Combine(qRoot, batchId);
    var manifestPath = Path.Combine(batchDir, ManifestFileName);

    if (!File.Exists(manifestPath))
        return new RestoreResult(batchId, dryRun, 0, 1, new[] { $"Manifest not found: {manifestPath}" });

    var json = await File.ReadAllTextAsync(manifestPath, ct);
    var manifest = JsonSerializer.Deserialize<QuarantineBatchManifest>(json, JsonOptions);
    if (manifest is null)
        return new RestoreResult(batchId, dryRun, 0, 1, new[] { "Invalid undo_manifest.json." });

    int idx = manifest.Entries.FindIndex(e =>
        e.RestoredAtUtc is null &&
        e.RelativePath.Equals(targetRelativePath, StringComparison.OrdinalIgnoreCase));

    if (idx < 0)
        return new RestoreResult(batchId, dryRun, 0, 1, new[] { $"Active entry not found: {targetRelativePath}" });

    var entry = manifest.Entries[idx];
    var quarantinedPath = Path.Combine(batchDir, entry.QuarantinedRelativePath);
    if (!File.Exists(quarantinedPath))
        return new RestoreResult(batchId, dryRun, 0, 1, new[] { $"Missing in vault: {entry.RelativePath}" });

    if (File.Exists(entry.OriginalFullPath))
        return new RestoreResult(batchId, dryRun, 0, 1, new[] { $"Destination already exists: {entry.RelativePath}" });

    if (dryRun)
        return new RestoreResult(batchId, true, 1, 0, new[] { $"[Dry-Run Restore] {entry.RelativePath}" });

    var currentHash = await ComputeSha256Async(quarantinedPath, ct);
    if (!string.Equals(currentHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
        return new RestoreResult(batchId, false, 0, 1, new[] { $"Hash mismatch for {entry.RelativePath}" });

    var targetDir = Path.GetDirectoryName(entry.OriginalFullPath);
    if (!string.IsNullOrEmpty(targetDir))
        Directory.CreateDirectory(targetDir);

    File.Move(quarantinedPath, entry.OriginalFullPath);
    manifest.Entries[idx] = entry with { RestoredAtUtc = DateTimeOffset.UtcNow };
    await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions), ct);
    PruneEmptyDirectories(Path.Combine(batchDir, "files"));

    return new RestoreResult(batchId, false, 1, 0, new[] { $"[Restored] {entry.RelativePath}" });
}

    private static bool IsPathInsideRoot(string fullPath, string fullRoot)
    {
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash);
    }

    private static void PruneEmptyDirectories(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return;

        foreach (var sub in Directory.EnumerateDirectories(rootDir))
        {
            PruneEmptyDirectories(sub);
            if (!Directory.EnumerateFileSystemEntries(sub).Any())
                Directory.Delete(sub);
        }
    }
}