using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public sealed class ScenePackerService
{
    private readonly ModArchiveScanner _modScanner = new();
    private readonly ModUsageAnalyzer _usageAnalyzer = new();

    public async Task<ScenePackPreview> PreviewAsync(
        string gameRootPath,
        string pngFilePath,
        IReadOnlyList<ModArchiveInfo>? cachedMods = null,
        int maxDegreeOfParallelism = 6,
        CancellationToken ct = default)
    {
        var mods = cachedMods ?? await LoadMasterOrActiveModsAsync(gameRootPath, maxDegreeOfParallelism, ct);
        var check = await _usageAnalyzer.CheckSingleFileAsync(gameRootPath, pngFilePath, mods, maxDegreeOfParallelism, ct);

        var modByRelPath = mods
            .GroupBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var packedItems = new List<PackedModItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var present in check.PresentMods)
        {
            if (present.ModRelativePath is null || !modByRelPath.TryGetValue(present.ModRelativePath, out var mod))
                continue;

            if (!seenPaths.Add(mod.FilePath))
                continue;

            packedItems.Add(new PackedModItem(
                Guid: present.Guid,
                RelativeModPath: mod.RelativePath,
                SourceFullPath: mod.FilePath,
                SizeBytes: mod.SizeBytes));
        }

        long totalBytes = check.Card.SizeBytes + packedItems.Sum(p => p.SizeBytes);

        return new ScenePackPreview(
            SourceAsset: check.Card,
            ModsToPack: packedItems.OrderByDescending(p => p.SizeBytes).ToList(),
            MissingGuids: check.MissingGuids,
            TotalEstimatedBytes: totalBytes);
    }

    public async Task<ScenePackResult> PackAsync(
        string gameRootPath,
        string pngFilePath,
        string outputZipPath,
        IReadOnlyList<ModArchiveInfo>? cachedMods = null,
        int maxDegreeOfParallelism = 6,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var preview = await PreviewAsync(gameRootPath, pngFilePath, cachedMods, maxDegreeOfParallelism, ct);

        var outFull = Path.GetFullPath(outputZipPath);
        var outDir = Path.GetDirectoryName(outFull);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var tempZip = outFull + ".tmp";
        if (File.Exists(tempZip))
            File.Delete(tempZip);

        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                // 1. Add the PNG card or Studio scene in its matching UserData subfolder
                var assetEntryPath = DetermineUserDataEntryPath(gameRootPath, preview.SourceAsset);
                zip.CreateEntryFromFile(preview.SourceAsset.FilePath, assetEntryPath, CompressionLevel.NoCompression);

                // 2. Add every required .zipmod using NoCompression (zipmods are already compressed archives)
                int total = preview.ModsToPack.Count;
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var mod = preview.ModsToPack[i];
                    var entryName = "mods/" + mod.RelativeModPath.Replace('\\', '/');
                    zip.CreateEntryFromFile(mod.SourceFullPath, entryName, CompressionLevel.NoCompression);

                    progress?.Report(new ScanProgress("Packing Scene Suitcase", i + 1, total, mod.RelativeModPath));
                }

                // 3. Add README_SUITCASE.txt manifest
                var readmeEntry = zip.CreateEntry("README_SUITCASE.txt", CompressionLevel.Optimal);
                using var writer = new StreamWriter(readmeEntry.Open(), Encoding.UTF8);
                await writer.WriteAsync(BuildSuitcaseReadme(preview, assetEntryPath));
            }

            File.Move(tempZip, outFull, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
            throw;
        }

        sw.Stop();
        long zipSize = new FileInfo(outFull).Length;

        return new ScenePackResult(
            OutputZipPath: outFull,
            OutputZipBytes: zipSize,
            PackedModsCount: preview.ModsToPack.Count,
            MissingGuidsCount: preview.MissingGuids.Count,
            ElapsedMilliseconds: sw.ElapsedMilliseconds);
    }

    private async Task<IReadOnlyList<ModArchiveInfo>> LoadMasterOrActiveModsAsync(
        string gameRootPath,
        int maxDegreeOfParallelism,
        CancellationToken ct)
    {
        var masterPath = new ProfileService().GetMasterModsPath(gameRootPath);
        string? overrideDir = Directory.Exists(masterPath) ? masterPath : null;
        var (mods, _) = await _modScanner.ScanAsync(gameRootPath, maxDegreeOfParallelism, null, ct, overrideDir);
        return mods;
    }

    private static string DetermineUserDataEntryPath(string gameRootPath, ParsedCardInfo card)
    {
        var userDataRoot = Path.Combine(Path.GetFullPath(gameRootPath), "UserData");
        var fullCard = Path.GetFullPath(card.FilePath);

        if (fullCard.StartsWith(userDataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(userDataRoot, fullCard).Replace('\\', '/');
            return "UserData/" + rel;
        }

        var fileName = Path.GetFileName(fullCard);
        return card.AssetType switch
        {
            CardAssetType.StudioScene => $"UserData/studio/scene/{fileName}",
            CardAssetType.CoordinateCard => $"UserData/coordinate/{fileName}",
            _ => $"UserData/chara/female/{fileName}"
        };
    }

    private static string BuildSuitcaseReadme(ScenePackPreview preview, string assetEntryPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"HS2 ModVault Scene Suitcase (v{HealthAuditRunner.CurrentToolVersion})");
        sb.AppendLine("============================================================");
        sb.AppendLine($"Asset Name     : {preview.SourceAsset.DisplayName}");
        sb.AppendLine($"Asset Type     : {preview.SourceAsset.AssetType}");
        sb.AppendLine($"Archive Path   : {assetEntryPath}");
        sb.AppendLine($"Packed Mods    : {preview.ModsToPack.Count}");
        sb.AppendLine($"Missing GUIDs  : {preview.MissingGuids.Count}");
        sb.AppendLine();
        sb.AppendLine("HOW TO INSTALL:");
        sb.AppendLine("  Extract this ZIP directly into your Honey Select 2 DX root folder.");
        sb.AppendLine("  The card/scene goes into UserData\\ and required .zipmods go into mods\\.");
        sb.AppendLine();

        if (preview.SourceAsset.KkExPlugins.Count > 0)
        {
            sb.AppendLine("KKEx / ExtendedSave Plugins Referenced:");
            foreach (var p in preview.SourceAsset.KkExPlugins)
                sb.AppendLine($"  - {p}");
            sb.AppendLine();
        }

        if (preview.MissingGuids.Count > 0)
        {
            sb.AppendLine("WARNING — Missing GUIDs (were not installed on the source PC):");
            foreach (var g in preview.MissingGuids)
                sb.AppendLine($"  - {g}");
            sb.AppendLine();
        }

        sb.AppendLine("Included Mods:");
        foreach (var m in preview.ModsToPack)
            sb.AppendLine($"  - [{m.Guid}] mods/{m.RelativeModPath.Replace('\\', '/')}");

        return sb.ToString();
    }
}