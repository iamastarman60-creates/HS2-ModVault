using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HS2ModVault.Core.Models;
using HS2ModVault.Core.Services;

namespace HS2ModVault.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        return cmd switch
        {
            "audit" => await RunAuditAsync(args[1..]),
            "quarantine" => await RunQuarantineAsync(args[1..]),
            "undo" => await RunUndoAsync(args[1..]),
            "usage" => await RunUsageAsync(args[1..]),
            "check" => await RunCheckCardAsync(args[1..]),
            "pack" => await RunPackAsync(args[1..]),
            "profile" => await RunProfileAsync(args[1..]),
            _ => UnknownCommand(args[0])
        };
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'.");
        PrintUsage();
        return 1;
    }

    private static async Task<int> RunAuditAsync(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("Missing <HS2InstallPath>."); return 1; }

        string targetPath = args[0];
        int threads = 6;
        string? jsonOut = null;
        string? mdOut = null;
        bool verbose = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--threads" when i + 1 < args.Length && int.TryParse(args[i + 1], out int t): threads = t; i++; break;
                case "--json" when i + 1 < args.Length: jsonOut = args[++i]; break;
                case "--md" when i + 1 < args.Length: mdOut = args[++i]; break;
                case "--verbose" or "-v": verbose = true; break;
                default: Console.Error.WriteLine($"Unrecognized option: {args[i]}"); return 1;
            }
        }

        Console.WriteLine($"HS2 ModVault & Dependency Doctor v{HealthAuditRunner.CurrentToolVersion} [READ-ONLY AUDIT]");
        Console.WriteLine($"Target: {targetPath} (Threads: {threads})\n");

        var report = await RunScanWithProgressAsync(targetPath, threads);
        PrintSummary(report, verbose);

        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
            await File.WriteAllTextAsync(jsonOut, JsonSerializer.Serialize(report, jsonOptions));
            Console.WriteLine($"JSON report written to: {Path.GetFullPath(jsonOut)}");
        }

        if (!string.IsNullOrWhiteSpace(mdOut))
        {
            await File.WriteAllTextAsync(mdOut, BuildMarkdownReport(report));
            Console.WriteLine($"Markdown report written to: {Path.GetFullPath(mdOut)}");
        }

        return 0;
    }

    private static async Task<int> RunQuarantineAsync(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("Missing <HS2InstallPath>."); return 1; }

        string targetPath = args[0];
        bool apply = false;
        int threads = 6;
        var ruleFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--apply": apply = true; break;
                case "--dry-run": apply = false; break;
                case "--rule" when i + 1 < args.Length: ruleFilter.Add(args[++i]); break;
                case "--threads" when i + 1 < args.Length && int.TryParse(args[i + 1], out int t): threads = t; i++; break;
                default: Console.Error.WriteLine($"Unrecognized option: {args[i]}"); return 1;
            }
        }

        Console.WriteLine($"HS2 ModVault Quarantine [{(apply ? "APPLY - REVERSIBLE MOVE" : "DRY-RUN PREVIEW")}]");
        var report = await RunScanWithProgressAsync(targetPath, threads);

        var requests = report.Findings
            .Where(f => ruleFilter.Count == 0 || ruleFilter.Contains(f.RuleId))
            .SelectMany(f => f.Targets
                .Where(t => t.Role == TargetRole.QuarantineCandidate)
                .Select(t => new QuarantineRequestItem(t.FilePath, f.RuleId, f.Title)))
            .ToList();

        var qService = new QuarantineService();
        var preview = qService.Preview(targetPath, requests);

        Console.WriteLine($"Safe Quarantine Candidates: {preview.MovableCount} file(s) ({FormatBytes(preview.TotalMovableBytes)})");
        foreach (var item in preview.Items)
        {
            var status = item.CanMove ? "[MOVE]" : $"[SKIP: {item.SkipReason}]";
            Console.WriteLine($"  {status} [{item.RuleId}] {item.RelativePath} ({FormatBytes(item.SizeBytes)})");
        }

        if (!apply)
        {
            Console.WriteLine("\nDry-run only. No files were moved. Re-run with --apply to move into reversible Quarantine.");
            return 0;
        }

        if (preview.MovableCount == 0)
        {
            Console.WriteLine("\nNothing to quarantine.");
            return 0;
        }

        var manifest = await qService.ExecuteAsync(targetPath, requests, "CLI Safe Quarantine");
        Console.WriteLine($"\nQuarantined {manifest.Entries.Count} file(s).");
        Console.WriteLine($"Batch ID : {manifest.BatchId}");
        Console.WriteLine($"Undo cmd : HS2ModVault.Cli undo \"{targetPath}\" {manifest.BatchId} --apply");
        return 0;
    }

    private static async Task<int> RunUndoAsync(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("Missing <HS2InstallPath>."); return 1; }

        string targetPath = args[0];
        var qService = new QuarantineService();

        if (args.Length == 1 || args[1].Equals("--list", StringComparison.OrdinalIgnoreCase))
        {
            var batches = qService.ListBatches(targetPath);
            if (batches.Count == 0)
            {
                Console.WriteLine("No quarantine batches found.");
                return 0;
            }

            Console.WriteLine("=== Quarantine Batches ===");
            foreach (var b in batches)
            {
                var state = b.IsFullyRestored ? "RESTORED" : $"{b.ActiveCount} active";
                Console.WriteLine($"  {b.BatchId} | {b.CreatedAtUtc:yyyy-MM-dd HH:mm}Z | {FormatBytes(b.TotalBytes)} | {state} | {b.Reason}");
            }
            return 0;
        }

        string batchId = args[1];
        bool apply = args.Skip(2).Any(a => a.Equals("--apply", StringComparison.OrdinalIgnoreCase));

        var result = await qService.RestoreBatchAsync(targetPath, batchId, dryRun: !apply);
        Console.WriteLine($"Batch {result.BatchId} [{(result.IsDryRun ? "DRY-RUN" : "RESTORED")}] — Restored: {result.RestoredCount}, Skipped: {result.SkippedCount}");
        foreach (var msg in result.Messages) Console.WriteLine($"  {msg}");
        if (result.IsDryRun) Console.WriteLine("\nDry-run only. Re-run with --apply to restore files.");
        return 0;
    }

    private static async Task<int> RunUsageAsync(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("Missing <HS2InstallPath>."); return 1; }

        string targetPath = args[0];
        int threads = 6;
        int top = 20;
        string? jsonOut = null;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--threads" when i + 1 < args.Length && int.TryParse(args[i + 1], out int t): threads = t; i++; break;
                case "--top" when i + 1 < args.Length && int.TryParse(args[i + 1], out int n): top = n; i++; break;
                case "--json" when i + 1 < args.Length: jsonOut = args[++i]; break;
                default: Console.Error.WriteLine($"Unrecognized option: {args[i]}"); return 1;
            }
        }

        Console.WriteLine($"HS2 ModVault Usage & Dependency Graph v{HealthAuditRunner.CurrentToolVersion} [READ-ONLY]");
        Console.WriteLine($"Target: {targetPath} (Threads: {threads})\n");

        var progress = CreateConsoleProgress();
        var analyzer = new ModUsageAnalyzer();
        var report = await analyzer.AnalyzeAsync(targetPath, threads, progress);
        if (!Console.IsOutputRedirected)
            Console.WriteLine("\r[Usage analysis complete]                                        \n");

        var s = report.Stats;
        Console.WriteLine("=== UserData & Mod Dependency Summary ===");
        Console.WriteLine($"  UserData PNGs   : {s.TotalPngFilesScanned:N0} total ({s.CharacterCardsCount:N0} chara, {s.CoordinateCardsCount:N0} coord, {s.StudioScenesCount:N0} studio, {s.PlainPngsSkipped:N0} plain PNGs)");
        Console.WriteLine($"  Used Mods       : {s.UsedModsCount:N0} / {s.TotalModArchives:N0} ({FormatBytes(s.UsedModsBytes)})");
        Console.WriteLine($"  Unused Mods     : {s.UnusedModsCount:N0} ({FormatBytes(s.UnusedModsBytes)})");
        Console.WriteLine($"  Unused (Safe*)  : {s.UnusedSafeReclaimableCount:N0} ({FormatBytes(s.UnusedSafeReclaimableBytes)})  [*excludes Shaders/Uncensors/Maps]");
        Console.WriteLine($"  Missing GUIDs   : {s.UniqueMissingGuidsCount:N0} unique GUID(s) referenced by cards/scenes but absent in mods\\");
        Console.WriteLine($"  Duration        : {s.ElapsedMilliseconds / 1000.0:F2}s\n");

        Console.WriteLine($"=== Top {top} Largest Unused Mods (Excl. Protected Shaders/Uncensors/Maps) ===");
        foreach (var entry in report.ModEntries.Where(e => !e.IsUsed && !e.IsProtectedCoreType).Take(top))
            Console.WriteLine($"  {FormatBytes(entry.Mod.SizeBytes),10} | [{entry.Category,-19}] {entry.Mod.RelativePath}");

        if (report.MissingGuids.Count > 0)
        {
            Console.WriteLine($"\n=== Top {Math.Min(15, report.MissingGuids.Count)} Most-Referenced Missing Mod GUIDs ===");
            foreach (var mg in report.MissingGuids.Take(15))
                Console.WriteLine($"  {mg.CardCount,4} card(s) | {mg.Guid}");
        }

        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
            await File.WriteAllTextAsync(jsonOut, JsonSerializer.Serialize(report, jsonOptions));
            Console.WriteLine($"\nJSON usage report written to: {Path.GetFullPath(jsonOut)}");
        }

        return 0;
    }

    private static async Task<int> RunCheckCardAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: HS2ModVault.Cli check \"<HS2InstallPath>\" \"<CardOrScene.png>\" [--recover] [--apply]");
            return 1;
        }

        string rootPath = args[0];
        string pngPath = args[1];
        bool recover = args.Skip(2).Any(a => a.Equals("--recover", StringComparison.OrdinalIgnoreCase));
        bool apply = args.Skip(2).Any(a => a.Equals("--apply", StringComparison.OrdinalIgnoreCase));

        var analyzer = new ModUsageAnalyzer();
        var result = await analyzer.CheckSingleFileAsync(rootPath, pngPath);

        var recoveryService = new IdleAssetRecoveryService();
        var idleIndex = await recoveryService.BuildIdleIndexAsync(rootPath);
        var idleScan = recoveryService.MatchMissingAssets(rootPath, result, idleIndex);

        var c = result.Card;
        Console.WriteLine($"=== Missing Mod & Idle Recovery Check: {Path.GetFileName(c.FilePath)} ===");
        Console.WriteLine($"  Type        : {c.AssetType}{(c.EmbeddedCharacterCount > 0 ? $" ({c.EmbeddedCharacterCount} embedded chara)" : "")}");
        Console.WriteLine($"  Name        : {c.DisplayName}");
        Console.WriteLine($"  Present     : {result.PresentMods.Count} mod(s)");
        Console.WriteLine($"  Found Idle  : {idleScan.RecoverableAssets.Count} recoverable mod/plugin(s) on disk");
        Console.WriteLine($"  Missing     : {idleScan.TrulyMissingModGuids.Count} mod GUID(s) not found anywhere in HS2 folder");
        Console.WriteLine($"  KKEx Plugins: {result.KkExPlugins.Count} block(s)\n");

        if (idleScan.RecoverableAssets.Count > 0)
        {
            WriteColored("--- FOUND IDLE IN GAME DIRECTORY (RECOVERABLE!) ---", ConsoleColor.Cyan);
            foreach (var r in idleScan.RecoverableAssets)
            {
                Console.WriteLine($"  [{r.Kind} | {r.SourceType}] {r.MissingId}");
                Console.WriteLine($"      Found : {r.FoundRelativePath} ({FormatBytes(r.SizeBytes)})");
                Console.WriteLine($"      Action: {r.ActionDescription}");
            }
            Console.WriteLine();
        }

        if (idleScan.TrulyMissingModGuids.Count > 0)
        {
            WriteColored("--- TRULY MISSING MOD GUIDs ---", ConsoleColor.Red);
            foreach (var g in idleScan.TrulyMissingModGuids) Console.WriteLine($"  [MISSING] {g}");
            Console.WriteLine();
        }
        else if (idleScan.RecoverableAssets.Count == 0)
        {
            WriteColored("All referenced Sideloader/Uncensor/KKEx mod GUIDs are installed!", ConsoleColor.Green);
        }

        Console.WriteLine("--- PRESENT MODS ---");
        foreach (var m in result.PresentMods)
            Console.WriteLine($"  [OK] {m.Guid} -> {m.ModRelativePath} ({FormatBytes(m.SizeBytes)})");

        if (recover)
        {
            Console.WriteLine();
            if (idleScan.RecoverableAssets.Count == 0)
            {
                Console.WriteLine("No idle assets available to recover.");
                return 0;
            }

            var exec = await recoveryService.ActivateAsync(rootPath, idleScan.RecoverableAssets, dryRun: !apply);
            Console.WriteLine($"=== Idle Asset Recovery [{(exec.IsDryRun ? "DRY-RUN" : "ACTIVATED")}] ===");
            Console.WriteLine($"  Activated: {exec.ActivatedCount}, Skipped: {exec.SkippedCount}");
            foreach (var msg in exec.Messages)
                Console.WriteLine($"  {msg}");

            if (exec.IsDryRun)
                Console.WriteLine("\nDry-run only. Re-run with --recover --apply to activate these idle files.");
        }

        return 0;
    }

    private static async Task<int> RunPackAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: HS2ModVault.Cli pack \"<HS2InstallPath>\" \"<SceneOrCard.png>\" [--out path.zip] [--apply]");
            return 1;
        }

        string rootPath = args[0];
        string pngPath = args[1];
        string outZip = Path.Combine(Environment.CurrentDirectory, $"{Path.GetFileNameWithoutExtension(pngPath)}_Suitcase.zip");
        bool apply = false;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--out" when i + 1 < args.Length: outZip = args[++i]; break;
                case "--apply": apply = true; break;
                case "--dry-run": apply = false; break;
                default: Console.Error.WriteLine($"Unrecognized option: {args[i]}"); return 1;
            }
        }

        var packer = new ScenePackerService();
        var preview = await packer.PreviewAsync(rootPath, pngPath);

        Console.WriteLine($"=== Scene Suitcase Packer [{(apply ? "PACKING" : "DRY-RUN PREVIEW")}] ===");
        Console.WriteLine($"  Asset        : {preview.SourceAsset.DisplayName} [{preview.SourceAsset.AssetType}]");
        Console.WriteLine($"  Mods to pack : {preview.ModsToPack.Count} ({FormatBytes(preview.TotalEstimatedBytes)})");
        Console.WriteLine($"  Missing GUIDs: {preview.MissingGuids.Count}");
        Console.WriteLine($"  Output ZIP   : {Path.GetFullPath(outZip)}\n");

        foreach (var m in preview.ModsToPack.Take(20))
            Console.WriteLine($"  {FormatBytes(m.SizeBytes),10} | {m.RelativeModPath}");
        if (preview.ModsToPack.Count > 20)
            Console.WriteLine($"  ... (+{preview.ModsToPack.Count - 20} more mods)");

        if (!apply)
        {
            Console.WriteLine("\nDry-run only. Re-run with --apply to generate the portable .zip suitcase.");
            return 0;
        }

        var result = await packer.PackAsync(rootPath, pngPath, outZip, progress: CreateConsoleProgress());
        if (!Console.IsOutputRedirected) Console.WriteLine();
        Console.WriteLine($"Packed {result.PackedModsCount} mod(s) into {result.OutputZipPath} ({FormatBytes(result.OutputZipBytes)}) in {result.ElapsedMilliseconds / 1000.0:F2}s.");
        return 0;
    }

    private static async Task<int> RunProfileAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: HS2ModVault.Cli profile \"<HS2InstallPath>\" <status|init|build|switch|revert> [options]");
            return 1;
        }

        string rootPath = args[0];
        string action = args[1].ToLowerInvariant();
        bool apply = args.Any(a => a.Equals("--apply", StringComparison.OrdinalIgnoreCase));
        var service = new ProfileService();

        try
        {
            switch (action)
            {
                case "status":
                    var st = service.GetStatus(rootPath);
                    Console.WriteLine("=== Zero-Copy Profile Vault Status ===");
                    Console.WriteLine($"  Initialized   : {st.IsInitialized}");
                    Console.WriteLine($"  Game Running  : {(st.IsGameRunning ? st.RunningProcessName : "No")}");
                    Console.WriteLine($"  Active Profile: {st.ActiveProfileName ?? "(Standard mods folder)"}");
                    Console.WriteLine($"  Profiles      : {st.Profiles.Count}");
                    foreach (var p in st.Profiles)
                        Console.WriteLine($"    - {p.Name} [{p.Preset}] {(p.ModCount >= 0 ? $"({p.ModCount:N0} mods, {FormatBytes(p.LogicalBytes)})" : "")}");
                    return 0;

                case "init":
                    Console.WriteLine(service.InitializeVault(rootPath, dryRun: !apply));
                    return 0;

                case "build":
                    if (args.Length < 3) { Console.Error.WriteLine("Missing <ProfileName>."); return 1; }
                    string name = args[2];
                    var preset = ProfilePreset.UsedOnly;
                    for (int i = 3; i < args.Length; i++)
                    {
                        if (args[i].Equals("--preset", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                            preset = Enum.Parse<ProfilePreset>(args[++i], ignoreCase: true);
                    }

                    var preview = await service.BuildPresetProfileAsync(rootPath, name, preset, dryRun: !apply, progress: CreateConsoleProgress());
                    if (!Console.IsOutputRedirected) Console.WriteLine();
                    Console.WriteLine($"Profile '{preview.ProfileName}' [{preview.Preset}] ({(apply ? "CREATED" : "DRY-RUN")})");
                    Console.WriteLine($"  Included: {preview.IncludedModsCount:N0} mods ({FormatBytes(preview.IncludedLogicalBytes)} logical, 0 B extra on disk)");
                    Console.WriteLine($"  Excluded: {preview.ExcludedModsCount:N0} mods ({FormatBytes(preview.ExcludedLogicalBytes)} skipped)");
                    if (!apply) Console.WriteLine("\nDry-run only. Re-run with --apply (after profile init --apply) to create zero-copy hard links.");
                    return 0;

                case "switch":
                    if (args.Length < 3) { Console.Error.WriteLine("Missing <ProfileName>."); return 1; }
                    Console.WriteLine(service.SwitchProfile(rootPath, args[2], dryRun: !apply));
                    return 0;

                case "revert":
                    Console.WriteLine(service.RevertToStandardMods(rootPath, dryRun: !apply));
                    return 0;

                default:
                    Console.Error.WriteLine($"Unknown profile action '{action}'.");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Profile command failed: {ex.Message}");
            return 2;
        }
    }

    private static IProgress<ScanProgress> CreateConsoleProgress()
    {
        bool redirected = Console.IsOutputRedirected;
        return new Progress<ScanProgress>(p =>
        {
            if (redirected) return;
            if (p.Total > 1)
                Console.Write($"\r[{p.Stage}] {p.Completed:N0}/{p.Total:N0} ({(int)(100.0 * p.Completed / p.Total)}%)   ");
            else
                Console.Write($"\r[{p.Stage}]...                                    ");
        });
    }

    private static async Task<AuditReport> RunScanWithProgressAsync(string targetPath, int threads)
    {
        var runner = new HealthAuditRunner();
        var report = await runner.RunAsync(targetPath, threads, CreateConsoleProgress());
        if (!Console.IsOutputRedirected)
            Console.WriteLine("\r[Audit complete]                                        \n");
        return report;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage:
              HS2ModVault.Cli audit "<HS2Path>" [--threads N] [--json path] [--md path] [--verbose]
              HS2ModVault.Cli quarantine "<HS2Path>" [--rule MOD-001] [--dry-run | --apply]
              HS2ModVault.Cli undo "<HS2Path>" [--list | <BatchId> [--apply]]
              HS2ModVault.Cli usage "<HS2Path>" [--threads N] [--top 25] [--json path]
              HS2ModVault.Cli check "<HS2Path>" "<CardOrScene.png>" [--recover] [--apply]
              HS2ModVault.Cli pack "<HS2Path>" "<SceneOrCard.png>" [--out suitcase.zip] [--dry-run | --apply]
              HS2ModVault.Cli profile "<HS2Path>" status
              HS2ModVault.Cli profile "<HS2Path>" init [--dry-run | --apply]
              HS2ModVault.Cli profile "<HS2Path>" build <Name> --preset <UsedOnly|LightweightHScene|StudioFocus|Full> [--apply]
              HS2ModVault.Cli profile "<HS2Path>" switch "<Name>" [--dry-run | --apply]
              HS2ModVault.Cli profile "<HS2Path>" revert [--dry-run | --apply]
            """);
    }

    private static void PrintSummary(AuditReport report, bool verbose)
    {
        var s = report.Stats;
        Console.WriteLine("=== Install Snapshot ===");
        Console.WriteLine($"  Mods scanned    : {s.TotalModArchives:N0} archives ({FormatBytes(s.TotalModsBytes)})");
        Console.WriteLine($"  Plugins         : {s.ActivePlugins:N0} active, {s.DisabledPlugins:N0} disabled");
        Console.WriteLine($"  Patchers        : {s.ActivePatchers:N0} active, {s.DisabledPatchers:N0} disabled");
        Console.WriteLine($"  Configs         : {s.ConfigFiles:N0} .cfg files");
        Console.WriteLine($"  LogOutput.log   : {(s.LogFileFound ? "Found & parsed" : "Not found")}");
        Console.WriteLine($"  Scan duration   : {s.ElapsedMilliseconds / 1000.0:F2}s\n");

        Console.WriteLine("=== Findings Summary ===");
        WriteColored($"  Critical : {report.CriticalCount}", ConsoleColor.Magenta);
        WriteColored($"  Errors   : {report.ErrorCount}", ConsoleColor.Red);
        WriteColored($"  Warnings : {report.WarningCount}", ConsoleColor.Yellow);
        WriteColored($"  Info     : {report.InfoCount}", ConsoleColor.Cyan);
        Console.WriteLine($"  Safe quarantine savings : {FormatBytes(report.SafeQuarantineBytes)} (Total flagged: {FormatBytes(report.TotalReclaimableBytes)})\n");

        var grouped = report.Findings.Where(f => verbose || f.Severity != AuditSeverity.Info).GroupBy(f => f.RuleId);
        foreach (var group in grouped)
        {
            Console.WriteLine($"--- [{group.Key}] ({group.Count()} item(s)) ---");
            foreach (var f in group.Take(verbose ? int.MaxValue : 15))
            {
                var sizeTag = f.ReclaimableBytes > 0 ? $" [{FormatBytes(f.ReclaimableBytes)}]" : string.Empty;
                WriteColored($"  * [{f.Severity}] {f.Title}{sizeTag}", SeverityColor(f.Severity));
                Console.WriteLine($"    {f.Summary}");
                foreach (var t in f.Targets.Take(4))
                {
                    var roleTag = t.Role switch
                    {
                        TargetRole.QuarantineCandidate => "QUARANTINE",
                        TargetRole.Keep => "KEEP",
                        TargetRole.ManualReview => "REVIEW",
                        _ => "REF"
                    };
                    Console.WriteLine($"    -> [{roleTag}] {t.FilePath}");
                }
            }
            Console.WriteLine();
        }
    }

    private static string BuildMarkdownReport(AuditReport report)
    {
        var sb = new StringBuilder();
        var s = report.Stats;
        sb.AppendLine($"# HS2 ModVault Health Audit Report (v{report.ToolVersion})\n");
        sb.AppendLine($"- **Target:** `{report.TargetRootPath}`");
        sb.AppendLine($"- **Mods:** {s.TotalModArchives:N0} archives ({FormatBytes(s.TotalModsBytes)})");
        sb.AppendLine($"- **Safe Quarantine Savings:** {FormatBytes(report.SafeQuarantineBytes)}\n");

        foreach (var group in report.Findings.GroupBy(f => f.RuleId))
        {
            sb.AppendLine($"## {group.Key} ({group.Count()} findings)\n");
            foreach (var f in group)
            {
                sb.AppendLine($"- **[{f.Severity}] {f.Title}**");
                sb.AppendLine($"  - {f.Summary}");
                foreach (var t in f.Targets) sb.AppendLine($"  - `[{t.Role}]` `{t.FilePath}`");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static ConsoleColor SeverityColor(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical => ConsoleColor.Magenta,
        AuditSeverity.Error => ConsoleColor.Red,
        AuditSeverity.Warning => ConsoleColor.Yellow,
        _ => ConsoleColor.Cyan
    };

    private static void WriteColored(string text, ConsoleColor color)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ForegroundColor = prev;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return $"{val:F2} {units[idx]}";
    }
}