using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HS2ModVault.Core.Models;
using HS2ModVault.Core.Services;
using Microsoft.Win32;

namespace HS2ModVault.Gui;

public partial class MainWindow : Window
{
    private readonly HealthAuditRunner _auditRunner = new();
    private readonly ModUsageAnalyzer _usageAnalyzer = new();
    private readonly QuarantineService _quarantineService = new();
    private readonly ProfileService _profileService = new();
    private readonly ScenePackerService _packerService = new();
    private readonly IdleAssetRecoveryService _recoveryService = new();

    private readonly List<FindingRowVm> _allFindings = new();
    private readonly ObservableCollection<FindingRowVm> _visibleFindings = new();

    private readonly List<ModUsageRowVm> _allUsageRows = new();
    private readonly ObservableCollection<ModUsageRowVm> _visibleUsageRows = new();

    private readonly ObservableCollection<IdleMatchRowVm> _idleMatches = new();
    private readonly ObservableCollection<ProfileRowVm> _profiles = new();
    private readonly ObservableCollection<VaultBatchVm> _vaultBatches = new();

    private AuditReport? _lastReport;
    private UsageAnalysisReport? _lastUsageReport;
    private IReadOnlyList<ModArchiveInfo>? _cachedModsForDropCheck;
    private IdleAssetIndex? _cachedIdleIndex;
    private string? _lastDroppedPngPath;
    private List<string> _lastCardMissingGuids = new();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();
        FindingsGrid.ItemsSource = _visibleFindings;
        UsageGrid.ItemsSource = _visibleUsageRows;
        IdleFoundItemsControl.ItemsSource = _idleMatches;
        ProfilesGrid.ItemsSource = _profiles;
        VaultGrid.ItemsSource = _vaultBatches;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        };

        Loaded += (_, _) =>
        {
            PathTextBox.Text = LoadSavedOrDetectedPath();
            RefreshVault();
            RefreshProfiles();
        };
    }

    private static string SettingsFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HS2ModVault", "settings.json");

    private static string LoadSavedOrDetectedPath()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(SettingsFilePath));
                if (doc.RootElement.TryGetProperty("LastGamePath", out var prop))
                {
                    var saved = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(saved) && Directory.Exists(saved))
                        return saved;
                }
            }
        }
        catch { }

        // Auto-detect if placed directly inside an HS2 folder
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (File.Exists(Path.Combine(baseDir, "HoneySelect2.exe")) || Directory.Exists(Path.Combine(baseDir, "mods")))
            return baseDir;

        return string.Empty;
    }

    private static void SaveLastPath(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(new { LastGamePath = path });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch { }
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Honey Select 2 DX Root Folder" };
        if (Directory.Exists(PathTextBox.Text))
            dlg.InitialDirectory = PathTextBox.Text;

        if (dlg.ShowDialog(this) == true)
        {
            PathTextBox.Text = dlg.FolderName;
            SaveLastPath(dlg.FolderName);
            _cachedModsForDropCheck = null;
            _cachedIdleIndex = null;
            RefreshVault();
            RefreshProfiles();
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, $"Folder not found:\n{path}", "Invalid Path", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveLastPath(path);
        SetBusy(true, "Running Health Audit...");
        try
        {
            _lastReport = await _auditRunner.RunAsync(path, maxDegreeOfParallelism: 6, progress: CreateProgressReporter());

            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Value = 100;
            StatusText.Text = $"Health Audit complete in {_lastReport.Stats.ElapsedMilliseconds / 1000.0:F2}s (Read-Only)";

            BindAuditReport(_lastReport);
            RefreshVault();
            RefreshProfiles();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Audit failed";
            MessageBox.Show(this, ex.Message, "Audit Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void UsageScanButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, $"Folder not found:\n{path}", "Invalid Path", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveLastPath(path);
        SetBusy(true, "Scanning mods & UserData cards/scenes...");
        try
        {
            _lastUsageReport = await _usageAnalyzer.AnalyzeAsync(path, maxDegreeOfParallelism: 6, progress: CreateProgressReporter());
            _cachedModsForDropCheck = _lastUsageReport.ModEntries.Select(m => m.Mod).ToList();

            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Value = 100;
            StatusText.Text = $"Usage scan complete in {_lastUsageReport.Stats.ElapsedMilliseconds / 1000.0:F2}s ({_lastUsageReport.Stats.TotalPngFilesScanned:N0} PNGs)";

            BindUsageReport(_lastUsageReport);
            MainTabControl.SelectedIndex = 1;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Usage scan failed";
            MessageBox.Show(this, ex.Message, "Usage Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        ScanButton.IsEnabled = !busy;
        UsageScanButton.IsEnabled = !busy;
        BuildProfileButton.IsEnabled = !busy;
        PackSuitcaseButton.IsEnabled = !busy;
        PreviewIdleButton.IsEnabled = !busy;
        ActivateIdleButton.IsEnabled = !busy;
        if (busy)
        {
            ScanProgressBar.Value = 0;
            if (status is not null) StatusText.Text = status;
        }
    }

    private IProgress<ScanProgress> CreateProgressReporter()
    {
        return new Progress<ScanProgress>(p =>
        {
            if (p.Total > 1)
            {
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = 100.0 * p.Completed / p.Total;
                StatusText.Text = $"{p.Stage}: {p.Completed:N0}/{p.Total:N0}";
            }
            else
            {
                ScanProgressBar.IsIndeterminate = true;
                StatusText.Text = $"{p.Stage}...";
            }
        });
    }

    private void BindAuditReport(AuditReport report)
    {
        KpiModsText.Text = $"{report.Stats.TotalModArchives:N0}";
        KpiModsSubText.Text = $"{FormatBytes(report.Stats.TotalModsBytes)} in mods\\";

        KpiErrorsText.Text = $"{report.CriticalCount + report.ErrorCount:N0}";
        KpiPluginsSubText.Text = $"{report.Stats.ActivePlugins} active / {report.Stats.DisabledPlugins} disabled plugins";
        KpiSavingsSubText.Text = $"Audit savings: {FormatBytes(report.SafeQuarantineBytes)} ({report.WarningCount} warn)";

        _allFindings.Clear();
        foreach (var f in report.Findings)
            _allFindings.Add(new FindingRowVm(f));

        ApplyFilter();
        UpdateSelectionSummary();
    }

    private void BindUsageReport(UsageAnalysisReport report)
    {
        var s = report.Stats;
        KpiModsText.Text = $"{s.TotalModArchives:N0}";
        KpiModsSubText.Text = $"{s.UsedModsCount:N0} used • {s.CharacterCardsCount:N0} chara / {s.StudioScenesCount:N0} studio";

        KpiUnusedText.Text = $"{s.UnusedSafeReclaimableCount:N0}";
        KpiUnusedSubText.Text = $"{FormatBytes(s.UnusedSafeReclaimableBytes)} reclaimable (excl. core)";

        _allUsageRows.Clear();
        foreach (var entry in report.ModEntries)
            _allUsageRows.Add(new ModUsageRowVm(entry));

        MissingLibraryHeader.Text = $"Missing GUIDs Across UserData ({report.MissingGuids.Count:N0})";
        LibraryMissingGuidsList.ItemsSource = report.MissingGuids
            .Take(200)
            .Select(m => $"[{m.CardCount}x] {m.Guid}")
            .ToList();

        ApplyUsageFilter();
        UpdateSelectionSummary();
    }

    private void FilterChanged(object sender, EventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (SeverityFilterBox is null || SearchBox is null) return;

        var mode = SeverityFilterBox.SelectedIndex;
        var query = SearchBox.Text.Trim();

        _visibleFindings.Clear();
        foreach (var vm in _allFindings)
        {
            bool matchesMode = mode switch
            {
                0 => vm.Finding.Severity != AuditSeverity.Info,
                1 => true,
                2 => vm.Finding.Severity is AuditSeverity.Critical or AuditSeverity.Error,
                3 => vm.Finding.Severity == AuditSeverity.Warning,
                4 => vm.Finding.SafeQuarantineCount > 0,
                _ => true
            };

            if (!matchesMode) continue;

            if (!string.IsNullOrEmpty(query))
            {
                bool hit = vm.RuleId.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || vm.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || vm.Finding.Summary.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || vm.Targets.Any(t => t.FilePath.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            _visibleFindings.Add(vm);
        }
    }

    private void UsageFilterChanged(object sender, EventArgs e) => ApplyUsageFilter();

    private void ApplyUsageFilter()
    {
        if (UsageFilterBox is null || CategoryFilterBox is null || UsageSearchBox is null) return;

        int mode = UsageFilterBox.SelectedIndex;
        string? catFilter = CategoryFilterBox.SelectedIndex > 0
            ? (CategoryFilterBox.SelectedItem as ComboBoxItem)?.Content?.ToString()
            : null;
        string query = UsageSearchBox.Text.Trim();

        _visibleUsageRows.Clear();
        foreach (var row in _allUsageRows)
        {
            bool matchMode = mode switch
            {
                0 => !row.Entry.IsUsed && !row.Entry.IsProtectedCoreType,
                1 => !row.Entry.IsUsed,
                2 => row.Entry.IsUsed,
                _ => true
            };
            if (!matchMode) continue;

            if (catFilter is not null && !row.Category.Equals(catFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(query))
            {
                bool hit = row.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (row.Entry.Mod.Guid?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (row.Entry.Mod.Author?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!hit) continue;
            }

            _visibleUsageRows.Add(row);
        }
    }

    private void FindingsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FindingsGrid.SelectedItem is not FindingRowVm vm)
        {
            DetailTitleText.Text = "Select a finding to inspect targets";
            DetailSummaryText.Text = string.Empty;
            DetailActionText.Text = string.Empty;
            TargetsItemsControl.ItemsSource = null;
            return;
        }

        DetailTitleText.Text = $"[{vm.RuleId}] {vm.Title}";
        DetailSummaryText.Text = vm.Finding.Summary;
        DetailActionText.Text = string.IsNullOrWhiteSpace(vm.Finding.SuggestedAction)
            ? "Inspect target paths below."
            : $"Suggested: {vm.Finding.SuggestedAction}";
        TargetsItemsControl.ItemsSource = vm.Targets;
    }

    private void UsageGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UsageGrid.SelectedItem is not ModUsageRowVm vm) return;

        var m = vm.Entry.Mod;
        UsageDetailTitle.Text = $"{m.Name ?? Path.GetFileName(m.FilePath)} ({FormatBytes(m.SizeBytes)})";
        UsageDetailMeta.Text = $"GUID: {m.Guid ?? "(none)"} • Author: {m.Author ?? "?"} • {vm.Entry.MatchReason}";
        UsageRefsList.ItemsSource = vm.Entry.ReferencedByRelativePaths.Count > 0
            ? vm.Entry.ReferencedByRelativePaths
            : new[] { "(Not referenced by any parsed card or scene in UserData)" };
    }

    private void SelectSafeFixes_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _allFindings)
        {
            foreach (var t in f.Targets)
                t.IsSelected = t.Target.Role == TargetRole.QuarantineCandidate;
            f.RefreshSelectionSummary();
        }
        UpdateSelectionSummary();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _allFindings)
        {
            foreach (var t in f.Targets) t.IsSelected = false;
            f.RefreshSelectionSummary();
        }
        UpdateSelectionSummary();
    }

    private void SelectTopUnused_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visibleUsageRows.Where(r => !r.Entry.IsUsed && !r.Entry.IsProtectedCoreType).Take(50))
            row.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void ClearUnusedSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _allUsageRows) row.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void TargetCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (FindingsGrid.SelectedItem is FindingRowVm vm) vm.RefreshSelectionSummary();
        UpdateSelectionSummary();
    }

    private void UsageCheckBox_Click(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private List<QuarantineRequestItem> GetSelectedRequests()
    {
        var auditReqs = _allFindings
            .SelectMany(f => f.Targets
                .Where(t => t.IsSelected && t.CanSelect)
                .Select(t => new QuarantineRequestItem(t.FilePath, f.RuleId, f.Title)));

        var unusedReqs = _allUsageRows
            .Where(u => u.IsSelected)
            .Select(u => new QuarantineRequestItem(u.Entry.Mod.FilePath, "CLEAN-001", $"Unused mod ({u.Category})"));

        return auditReqs.Concat(unusedReqs).ToList();
    }

    private void UpdateSelectionSummary()
    {
        var selectedAudit = _allFindings.SelectMany(f => f.Targets)
            .Where(t => t.IsSelected && t.CanSelect).Select(t => (t.FilePath, t.Target.SizeBytes));

        var selectedUnused = _allUsageRows.Where(u => u.IsSelected)
            .Select(u => (u.Entry.Mod.FilePath, u.Entry.Mod.SizeBytes));

        var distinct = selectedAudit.Concat(selectedUnused)
            .DistinctBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase).ToList();

        SelectionSummaryText.Text = $"Selected for Quarantine: {distinct.Count} file(s) ({FormatBytes(distinct.Sum(x => x.SizeBytes))})";
    }

    private void DryRunPreview_Click(object sender, RoutedEventArgs e)
    {
        var requests = GetSelectedRequests();
        if (requests.Count == 0)
        {
            MessageBox.Show(this, "No files selected in Health Audit or Mod Cleaner.", "Dry-Run Preview", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var preview = _quarantineService.Preview(PathTextBox.Text.Trim(), requests);
        MessageBox.Show(this, FormatPreviewText(preview, isDryRunOnly: true), "Dry-Run Preview (No Files Moved)", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void QuarantineSelected_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        var requests = GetSelectedRequests();
        if (requests.Count == 0)
        {
            MessageBox.Show(this, "No files selected for quarantine.", "Quarantine", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var preview = _quarantineService.Preview(path, requests);
        if (preview.MovableCount == 0)
        {
            MessageBox.Show(this, FormatPreviewText(preview, isDryRunOnly: true), "Nothing Eligible to Move", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this, FormatPreviewText(preview, isDryRunOnly: false), "Confirm Reversible Quarantine", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            var manifest = await _quarantineService.ExecuteAsync(path, requests, "GUI Reversible Quarantine");
            _cachedModsForDropCheck = null;
            _cachedIdleIndex = null;
            MessageBox.Show(this, $"Moved {manifest.Entries.Count} file(s) into reversible Quarantine.\n\nBatch ID: {manifest.BatchId}", "Quarantine Complete", MessageBoxButton.OK, MessageBoxImage.Information);

            ClearSelection_Click(this, new RoutedEventArgs());
            ClearUnusedSelection_Click(this, new RoutedEventArgs());
            RefreshVault();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Quarantine Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // --- Drop PNG, Idle Asset Auto-Recovery & Scene Suitcase Packer ---

    private void DropZone_DragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        var png = files?.FirstOrDefault(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        if (png is null)
        {
            MessageBox.Show(this, "Drop a .png HS2 character card, coordinate card, or Studio scene.", "Unsupported File", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunDropCheckAsync(png);
    }

    private async void PickPngButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select HS2 Character Card, Coordinate Card, or Studio Scene PNG",
            Filter = "HS2 Card/Scene PNG (*.png)|*.png"
        };
        var userData = Path.Combine(PathTextBox.Text.Trim(), "UserData");
        if (Directory.Exists(userData)) dlg.InitialDirectory = userData;

        if (dlg.ShowDialog(this) == true)
            await RunDropCheckAsync(dlg.FileName);
    }

    private async Task RunDropCheckAsync(string pngPath)
    {
        var rootPath = PathTextBox.Text.Trim();
        if (!Directory.Exists(rootPath))
        {
            MessageBox.Show(this, "Set a valid HS2 install folder first.", "Invalid Path", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _lastDroppedPngPath = pngPath;
        StatusText.Text = $"Checking {Path.GetFileName(pngPath)} & scanning idle folders...";
        LoadCardThumbnail(pngPath);

        try
        {
            if (_cachedModsForDropCheck is null)
            {
                var scanner = new ModArchiveScanner();
                var (mods, _) = await scanner.ScanAsync(rootPath, maxDegreeOfParallelism: 6);
                _cachedModsForDropCheck = mods;
            }

            _cachedIdleIndex ??= await _recoveryService.BuildIdleIndexAsync(rootPath);

            var result = await _usageAnalyzer.CheckSingleFileAsync(rootPath, pngPath, _cachedModsForDropCheck);
            var idleScan = _recoveryService.MatchMissingAssets(rootPath, result, _cachedIdleIndex);
            var c = result.Card;

            DropTitleText.Text = $"{c.DisplayName}  [{c.AssetType}]";
            DropSubText.Text = $"{Path.GetFileName(c.FilePath)} • {FormatBytes(c.SizeBytes)} • {result.KkExPlugins.Count} KKEx plugins"
                + (c.EmbeddedCharacterCount > 0 ? $" • {c.EmbeddedCharacterCount} embedded characters" : "");

            _idleMatches.Clear();
            foreach (var match in idleScan.RecoverableAssets)
                _idleMatches.Add(new IdleMatchRowVm(match));

            IdleFoundHeaderText.Text = $"FOUND IDLE IN GAME FOLDER ({_idleMatches.Count})";

            _lastCardMissingGuids = idleScan.TrulyMissingModGuids.ToList();
            MissingHeaderText.Text = $"TRULY MISSING MOD GUIDs ({idleScan.TrulyMissingModGuids.Count})";
            CardMissingList.ItemsSource = idleScan.TrulyMissingModGuids.Count > 0
                ? idleScan.TrulyMissingModGuids
                : new[] { _idleMatches.Count > 0 ? "All missing mods were found idle above!" : "All referenced mods are installed!" };

            long packBytes = result.PresentMods.Sum(p => p.SizeBytes) + c.SizeBytes;
            PresentHeaderText.Text = $"INSTALLED MODS TO PACK ({result.PresentMods.Count} mods • {FormatBytes(packBytes)})";
            CardPresentGrid.ItemsSource = result.PresentMods.Select(p => new CardPresentVm(p)).ToList();

            StatusText.Text = _idleMatches.Count > 0
                ? $"Found {_idleMatches.Count} idle recoverable mod/plugin(s) on disk!"
                : (idleScan.TrulyMissingModGuids.Count == 0
                    ? $"Check complete: All {result.PresentMods.Count} mods present"
                    : $"Check complete: {idleScan.TrulyMissingModGuids.Count} missing GUID(s)");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Card Check Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PreviewIdleButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _idleMatches.Where(m => m.IsSelected).Select(m => m.Match).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "No idle assets selected.", "Idle Recovery Dry-Run", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dry = await _recoveryService.ActivateAsync(PathTextBox.Text.Trim(), selected, dryRun: true);
        var text = "DRY-RUN PREVIEW — ZERO FILES MODIFIED\n\n" + string.Join("\n", dry.Messages);
        MessageBox.Show(this, text, "Idle Asset Activation Preview", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ActivateIdleButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _idleMatches.Where(m => m.IsSelected).Select(m => m.Match).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "No idle assets selected.", "Activate Idle Assets", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var path = PathTextBox.Text.Trim();
        var dry = await _recoveryService.ActivateAsync(path, selected, dryRun: true);
        var confirmMsg = $"Activate {dry.ActivatedCount} idle mod/plugin(s)?\n\n" +
                         string.Join("\n", dry.Messages.Take(15)) +
                         (dry.Messages.Count > 15 ? $"\n... (+{dry.Messages.Count - 15} more)" : "") +
                         "\n\nProceed?";

        if (MessageBox.Show(this, confirmMsg, "Confirm Idle Asset Recovery", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            var exec = await _recoveryService.ActivateAsync(path, selected, dryRun: false);
            _cachedModsForDropCheck = null;
            _cachedIdleIndex = null;
            RefreshVault();

            MessageBox.Show(
                this,
                $"Activated: {exec.ActivatedCount}\nSkipped: {exec.SkippedCount}\n\n" + string.Join("\n", exec.Messages.Take(15)),
                "Idle Assets Activated",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            if (!string.IsNullOrWhiteSpace(_lastDroppedPngPath) && File.Exists(_lastDroppedPngPath))
                await RunDropCheckAsync(_lastDroppedPngPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Activation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PackSuitcaseButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastDroppedPngPath) || !File.Exists(_lastDroppedPngPath))
        {
            MessageBox.Show(this, "Drop or pick a Studio scene / card PNG first.", "Scene Suitcase Packer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var rootPath = PathTextBox.Text.Trim();
        var preview = await _packerService.PreviewAsync(rootPath, _lastDroppedPngPath, _cachedModsForDropCheck);

        var msg = $"Pack portable Scene Suitcase?\n\n" +
                  $"Asset: {preview.SourceAsset.DisplayName} [{preview.SourceAsset.AssetType}]\n" +
                  $"Mods to bundle: {preview.ModsToPack.Count} ({FormatBytes(preview.TotalEstimatedBytes)})\n" +
                  $"Missing GUIDs (logged in README): {preview.MissingGuids.Count}";

        if (MessageBox.Show(this, msg, "Scene Suitcase Preview", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var saveDlg = new SaveFileDialog
        {
            Title = "Save Scene Suitcase ZIP",
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"{Path.GetFileNameWithoutExtension(_lastDroppedPngPath)}_Suitcase.zip"
        };
        if (saveDlg.ShowDialog(this) != true) return;

        SetBusy(true, "Packing Scene Suitcase...");
        try
        {
            var result = await _packerService.PackAsync(
                rootPath, _lastDroppedPngPath, saveDlg.FileName, _cachedModsForDropCheck, progress: CreateProgressReporter());

            ScanProgressBar.Value = 100;
            StatusText.Text = $"Suitcase packed in {result.ElapsedMilliseconds / 1000.0:F2}s ({FormatBytes(result.OutputZipBytes)})";
            MessageBox.Show(
                this,
                $"Suitcase created successfully!\n\nFile: {result.OutputZipPath}\nPacked Mods: {result.PackedModsCount}\nArchive Size: {FormatBytes(result.OutputZipBytes)}",
                "Suitcase Ready",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Pack Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void LoadCardThumbnail(string pngPath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 140;
            bmp.UriSource = new Uri(pngPath);
            bmp.EndInit();
            bmp.Freeze();
            DroppedCardImage.Source = bmp;
        }
        catch { DroppedCardImage.Source = null; }
    }

    private void CopyMissingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastCardMissingGuids.Count == 0)
        {
            MessageBox.Show(this, "No missing GUIDs to copy.", "Copy Missing GUIDs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Clipboard.SetText(string.Join(Environment.NewLine, _lastCardMissingGuids));
        StatusText.Text = $"Copied {_lastCardMissingGuids.Count} missing GUID(s) to clipboard";
    }

    // --- Zero-Copy Profile Switcher ---

    private void RefreshProfiles_Click(object sender, RoutedEventArgs e) => RefreshProfiles();

    private void RefreshProfiles()
    {
        _profiles.Clear();
        var path = PathTextBox.Text.Trim();
        if (!Directory.Exists(path)) return;

        try
        {
            var status = _profileService.GetStatus(path);
            KpiProfileText.Text = status.ActiveProfileName ?? "Standard";

            ProfileStatusTitle.Text = status.IsInitialized
                ? $"Profile Vault Active — Current Profile: {status.ActiveProfileName}"
                : "Profile Vault: Not Initialized (Standard mods\\ folder)";

            ProfileStatusSub.Text = status.IsGameRunning
                ? $"WARNING: {status.RunningProcessName}.exe is running. Close the game before switching profiles."
                : (status.IsInitialized
                    ? $"Master Vault: {status.MasterModsPath}"
                    : "Click 'Initialize Profile Vault' to enable zero-copy NTFS junctions & hard links (no Admin required).");

            InitVaultButton.IsEnabled = !status.IsInitialized && !status.IsGameRunning;
            RevertVaultButton.IsEnabled = status.IsInitialized && !status.IsGameRunning;
            SwitchProfileButton.IsEnabled = status.IsInitialized && !status.IsGameRunning;

            foreach (var p in status.Profiles)
            {
                bool active = string.Equals(p.Name, status.ActiveProfileName, StringComparison.OrdinalIgnoreCase);
                _profiles.Add(new ProfileRowVm(p, active));
            }
        }
        catch { }
    }

    private void InitVault_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        try
        {
            var preview = _profileService.InitializeVault(path, dryRun: true);
            if (MessageBox.Show(this, preview + "\n\nProceed?", "Initialize Zero-Copy Profile Vault", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var msg = _profileService.InitializeVault(path, dryRun: false);
            _cachedIdleIndex = null;
            MessageBox.Show(this, msg, "Profile Vault Ready", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshProfiles();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Initialize Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RevertVault_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        try
        {
            var preview = _profileService.RevertToStandardMods(path, dryRun: true);
            if (MessageBox.Show(this, preview + "\n\nProceed?", "Revert to Standard mods\\", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var msg = _profileService.RevertToStandardMods(path, dryRun: false);
            _cachedModsForDropCheck = null;
            _cachedIdleIndex = null;
            MessageBox.Show(this, msg, "Reverted", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshProfiles();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Revert Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private ProfilePreset GetSelectedPreset() => NewProfilePresetBox.SelectedIndex switch
    {
        0 => ProfilePreset.UsedOnly,
        1 => ProfilePreset.LightweightHScene,
        2 => ProfilePreset.StudioFocus,
        _ => ProfilePreset.UsedOnly
    };

    private async void PreviewNewProfile_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        var name = NewProfileNameBox.Text.Trim();
        var preset = GetSelectedPreset();

        SetBusy(true, $"Previewing profile '{name}'...");
        try
        {
            var preview = await _profileService.BuildPresetProfileAsync(path, name, preset, dryRun: true, progress: CreateProgressReporter());
            ScanProgressBar.Value = 100;
            StatusText.Text = "Profile dry-run preview ready";
            MessageBox.Show(
                this,
                $"DRY-RUN PREVIEW — ZERO FILES MODIFIED\n\nProfile: {preview.ProfileName} [{preview.Preset}]\n" +
                $"Included Mods : {preview.IncludedModsCount:N0} ({FormatBytes(preview.IncludedLogicalBytes)} logical, 0 B extra disk)\n" +
                $"Excluded Mods : {preview.ExcludedModsCount:N0} ({FormatBytes(preview.ExcludedLogicalBytes)} skipped)",
                "Profile Dry-Run Preview",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Preview Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BuildProfile_Click(object sender, RoutedEventArgs e)
    {
        var path = PathTextBox.Text.Trim();
        var name = NewProfileNameBox.Text.Trim();
        var preset = GetSelectedPreset();

        SetBusy(true, $"Building zero-copy profile '{name}'...");
        try
        {
            var preview = await _profileService.BuildPresetProfileAsync(path, name, preset, dryRun: false, progress: CreateProgressReporter());
            ScanProgressBar.Value = 100;
            StatusText.Text = $"Created profile '{preview.ProfileName}' ({preview.IncludedModsCount:N0} hard links)";
            MessageBox.Show(
                this,
                $"Created zero-copy profile '{preview.ProfileName}'!\n\nLinked Mods: {preview.IncludedModsCount:N0}\nExcluded Mods: {preview.ExcludedModsCount:N0}\nExtra Disk Space Used: 0 B",
                "Profile Created",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            RefreshProfiles();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Create Profile Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SwitchProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilesGrid.SelectedItem is not ProfileRowVm vm)
        {
            MessageBox.Show(this, "Select a profile in the list first.", "Switch Profile", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var path = PathTextBox.Text.Trim();
        try
        {
            var msg = _profileService.SwitchProfile(path, vm.Name, dryRun: false);
            _cachedModsForDropCheck = null;
            _cachedIdleIndex = null;
            StatusText.Text = msg;
            RefreshProfiles();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Switch Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // --- Quarantine Vault ---

    private void RefreshVault_Click(object sender, RoutedEventArgs e) => RefreshVault();

    private void RefreshVault()
    {
        _vaultBatches.Clear();
        var path = PathTextBox.Text.Trim();
        if (!Directory.Exists(path)) return;

        foreach (var b in _quarantineService.ListBatches(path))
            _vaultBatches.Add(new VaultBatchVm(b));
    }

    private async void RestoreBatch_Click(object sender, RoutedEventArgs e)
    {
        if (VaultGrid.SelectedItem is not VaultBatchVm batchVm)
        {
            MessageBox.Show(this, "Select a quarantine batch to restore.", "Undo Quarantine", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var path = PathTextBox.Text.Trim();
        var dryRun = await _quarantineService.RestoreBatchAsync(path, batchVm.BatchId, dryRun: true);

        var sb = new StringBuilder();
        sb.AppendLine($"Restore Batch: {batchVm.BatchId}");
        sb.AppendLine($"Will restore {dryRun.RestoredCount} file(s) (Skipped: {dryRun.SkippedCount}):\n");
        foreach (var line in dryRun.Messages.Take(20)) sb.AppendLine("  " + line);
        sb.AppendLine("\nProceed with restore?");

        if (MessageBox.Show(this, sb.ToString(), "Confirm 1-Click Undo", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var result = await _quarantineService.RestoreBatchAsync(path, batchVm.BatchId, dryRun: false);
        _cachedModsForDropCheck = null;
        _cachedIdleIndex = null;
        MessageBox.Show(this, $"Restored {result.RestoredCount} file(s). Skipped: {result.SkippedCount}.", "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        RefreshVault();
    }

    private static string FormatPreviewText(QuarantinePreview preview, bool isDryRunOnly)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isDryRunOnly ? "DRY-RUN PREVIEW — ZERO FILES MODIFIED" : "REVIEW BEFORE MOVING TO REVERSIBLE QUARANTINE");
        sb.AppendLine($"Files to move : {preview.MovableCount} ({FormatBytes(preview.TotalMovableBytes)})");
        if (preview.SkippedCount > 0) sb.AppendLine($"Skipped       : {preview.SkippedCount}");
        sb.AppendLine($"Vault folder  : {preview.QuarantineRootPath}\n");

        foreach (var item in preview.Items.Take(20))
        {
            var tag = item.CanMove ? "[MOVE]" : $"[SKIP: {item.SkipReason}]";
            sb.AppendLine($"{tag} [{item.RuleId}] {item.RelativePath} ({FormatBytes(item.SizeBytes)})");
        }
        if (preview.Items.Count > 20) sb.AppendLine($"... (+{preview.Items.Count - 20} more files)");
        if (!isDryRunOnly) sb.AppendLine("\nAll moves are 100% reversible via undo_manifest.json. Proceed?");
        return sb.ToString();
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return $"{val:F2} {units[idx]}";
    }
}

public sealed class FindingRowVm : INotifyPropertyChanged
{
    public AuditFinding Finding { get; }
    public string RuleId => Finding.RuleId;
    public AuditSeverity Severity => Finding.Severity;
    public string Title => Finding.Title;
    public string SizeDisplay => Finding.ReclaimableBytes > 0 ? MainWindow.FormatBytes(Finding.ReclaimableBytes) : "—";
    public List<TargetRowVm> Targets { get; }

    public string SelectedSummary
    {
        get
        {
            int selected = Targets.Count(t => t.IsSelected);
            int safe = Finding.SafeQuarantineCount;
            return selected > 0 ? $"{selected} sel" : (safe > 0 ? $"{safe} safe" : "—");
        }
    }

    public FindingRowVm(AuditFinding finding)
    {
        Finding = finding;
        Targets = finding.Targets.Select(t => new TargetRowVm(t)).ToList();
    }

    public void RefreshSelectionSummary() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedSummary)));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class TargetRowVm : INotifyPropertyChanged
{
    private bool _isSelected;
    public FindingTarget Target { get; }
    public string FilePath => Target.FilePath;
    public string FileName => Path.GetFileName(Target.FilePath);
    public string Note => Target.Note ?? string.Empty;
    public string SizeDisplay => Target.SizeBytes > 0 ? MainWindow.FormatBytes(Target.SizeBytes) : string.Empty;
    public bool CanSelect => Target.Role is TargetRole.QuarantineCandidate or TargetRole.ManualReview;

    public string RoleBadge => Target.Role switch
    {
        TargetRole.QuarantineCandidate => "[SAFE QUARANTINE]",
        TargetRole.Keep => "[KEEP]",
        TargetRole.ManualReview => "[MANUAL REVIEW]",
        _ => "[REFERENCE]"
    };

    public Brush RoleBrush => Target.Role switch
    {
        TargetRole.QuarantineCandidate => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
        TargetRole.Keep => new SolidColorBrush(Color.FromRgb(88, 166, 255)),
        TargetRole.ManualReview => new SolidColorBrush(Color.FromRgb(210, 153, 34)),
        _ => new SolidColorBrush(Color.FromRgb(139, 148, 158))
    };

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public TargetRowVm(FindingTarget target) => Target = target;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ModUsageRowVm : INotifyPropertyChanged
{
    private bool _isSelected;
    public ModUsageEntry Entry { get; }
    public string RelativePath => Entry.Mod.RelativePath;
    public string Category => Entry.Category.ToString();
    public string SizeDisplay => MainWindow.FormatBytes(Entry.Mod.SizeBytes);

    public string StatusDisplay => Entry.IsUsed
        ? $"Used ({Entry.ReferenceCount}x)"
        : (Entry.IsProtectedCoreType ? "Unused (Core)" : "Unused");

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public ModUsageRowVm(ModUsageEntry entry) => Entry = entry;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class CardPresentVm
{
    public string Guid { get; }
    public string ModRelativePath { get; }
    public string SizeDisplay { get; }

    public CardPresentVm(SingleCardModMatch match)
    {
        Guid = match.Guid;
        ModRelativePath = match.ModRelativePath ?? match.ModName ?? string.Empty;
        SizeDisplay = MainWindow.FormatBytes(match.SizeBytes);
    }
}

public sealed class IdleMatchRowVm : INotifyPropertyChanged
{
    private bool _isSelected = true;
    public RecoverableAssetMatch Match { get; }
    public string MissingId => Match.MissingId;
    public string FoundRelativePath => Match.FoundRelativePath;
    public string KindBadge => $"[{Match.Kind} • {Match.SourceType}]";
    public string ActionSummary => $"{Match.ActionDescription} ({MainWindow.FormatBytes(Match.SizeBytes)})";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public IdleMatchRowVm(RecoverableAssetMatch match) => Match = match;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ProfileRowVm
{
    public ProfileMetadata Metadata { get; }
    public string ActiveBadge { get; }
    public string Name => Metadata.Name;
    public string Preset => Metadata.Preset.ToString();
    public string ModCountDisplay => Metadata.ModCount >= 0 ? $"{Metadata.ModCount:N0}" : "All";
    public string SizeDisplay => Metadata.LogicalBytes > 0 ? MainWindow.FormatBytes(Metadata.LogicalBytes) : "Master";
    public string Description => Metadata.Description;

    public ProfileRowVm(ProfileMetadata meta, bool isActive)
    {
        Metadata = meta;
        ActiveBadge = isActive ? "ACTIVE" : "—";
    }
}

public sealed class VaultBatchVm
{
    public QuarantineBatchManifest Manifest { get; }
    public string BatchId => Manifest.BatchId;
    public string CreatedDisplay => Manifest.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusDisplay => Manifest.IsFullyRestored ? "Restored" : $"Active ({Manifest.ActiveCount} files)";
    public string SizeDisplay => MainWindow.FormatBytes(Manifest.TotalBytes);
    public string Reason => Manifest.Reason;

    public VaultBatchVm(QuarantineBatchManifest manifest) => Manifest = manifest;
}