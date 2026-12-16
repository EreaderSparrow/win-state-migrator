using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record ConflictModeOption(string Label, ConflictResolutionMode Mode);

public sealed class RestoreViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<ConflictModeOption> GlobalConflictModeOptions { get; } =
    [
        new("Backup Existing to .bak Before Overwriting (Safe Default)", ConflictResolutionMode.BackupExistingToBak),
        new("Keep Newer File", ConflictResolutionMode.KeepNewer),
        new("Skip if Exists", ConflictResolutionMode.SkipIfExists),
        new("Overwrite Existing Directly", ConflictResolutionMode.OverwriteExisting)
    ];

    private readonly MainViewModel _shell;
    private readonly SmartRestoreEngine _restoreEngine = new();
    private readonly SoftwareInventoryService _inventoryService = new();
    private readonly DeferredRestoreWatcher _watcher;

    private BackupManifest? _loadedManifest;
    private string _loadedSnapshotDir = string.Empty;

    private string _snapshotPath = string.Empty;
    private bool _hasLoadedSnapshot;
    private string _snapshotHeadline = "No snapshot loaded — browse to a snapshot directory containing manifest.json.";
    private string _searchText = string.Empty;
    private bool _configOnlyOverlay = true;
    private bool _enableFileRepathing = true;
    private bool _includeRegistry = true;
    private ConflictModeOption _selectedGlobalConflictMode;
    private int _selectedSubTabIndex;
    private string _dryRunSummaryBanner = "Click 'Run Dry-Run Preview' to inspect exact destination paths, conflicts, and registry changes before writing.";
    private bool _isWatchModeActive;
    private string _watchModeStatusText = "Inactive — toggle Watch Mode to automatically restore configs for pending apps as soon as you install them.";

    public RestoreViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedGlobalConflictMode = GlobalConflictModeOptions[0];
        _watcher = new DeferredRestoreWatcher(_restoreEngine);
        _watcher.AuditEvent += entry => _shell.AppendLog(entry);
        _watcher.GroupAutoRestored += (_, _) => _shell.RunOnUiThread(RefreshInstallStatuses);

        Categories = [];
        TokenRemappings = [];
        DryRunFiles = [];
        DryRunRegistryItems = [];
        WingetPackages = [];
        StandaloneApps = [];

        BrowseSnapshotCommand = new AsyncRelayCommand(BrowseAndLoadSnapshotAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        LoadSnapshotCommand = new AsyncRelayCommand(LoadSnapshotFromCurrentPathAsync, () => !_shell.IsBusy && !string.IsNullOrWhiteSpace(SnapshotPath), _shell.HandleUnhandledError);
        RunDryRunCommand = new AsyncRelayCommand(RunDryRunPreviewAsync, () => !_shell.IsBusy && HasLoadedSnapshot, _shell.HandleUnhandledError);
        ExecuteRestoreCommand = new AsyncRelayCommand(ExecuteSmartRestoreAsync, () => !_shell.IsBusy && HasLoadedSnapshot, _shell.HandleUnhandledError);
        BatchInstallWingetCommand = new AsyncRelayCommand(BatchInstallSelectedWingetAsync, () => !_shell.IsBusy && WingetPackages.Any(p => p.IsSelected), _shell.HandleUnhandledError);
        ToggleWatchModeCommand = new RelayCommand(ToggleWatchMode, () => HasLoadedSnapshot && !_shell.IsBusy);

        SelectInstalledAndProfileCommand = new RelayCommand(SelectInstalledAndProfile, () => HasLoadedSnapshot);
        SelectAllGroupsCommand = new RelayCommand(() => SetAllGroupsChecked(true), () => HasLoadedSnapshot);
        SelectMissingAppsCommand = new RelayCommand(SelectMissingAppsOnly, () => HasLoadedSnapshot);
        ClearGroupsCommand = new RelayCommand(() => SetAllGroupsChecked(false), () => HasLoadedSnapshot);
        ResetTokenRemappingsCommand = new RelayCommand(ResetTokenRemappings, () => HasLoadedSnapshot && TokenRemappings.Count > 0);
    }

    public ObservableCollection<RestoreCategoryNodeViewModel> Categories { get; }
    public ObservableCollection<TokenRemapRow> TokenRemappings { get; }
    public ObservableCollection<DryRunFileRow> DryRunFiles { get; }
    public ObservableCollection<DryRunRegistryRow> DryRunRegistryItems { get; }
    public ObservableCollection<SelectablePackageViewModel> WingetPackages { get; }
    public ObservableCollection<StandaloneAppEntry> StandaloneApps { get; }

    public AsyncRelayCommand BrowseSnapshotCommand { get; }
    public AsyncRelayCommand LoadSnapshotCommand { get; }
    public AsyncRelayCommand RunDryRunCommand { get; }
    public AsyncRelayCommand ExecuteRestoreCommand { get; }
    public AsyncRelayCommand BatchInstallWingetCommand { get; }
    public RelayCommand ToggleWatchModeCommand { get; }

    public RelayCommand SelectInstalledAndProfileCommand { get; }
    public RelayCommand SelectAllGroupsCommand { get; }
    public RelayCommand SelectMissingAppsCommand { get; }
    public RelayCommand ClearGroupsCommand { get; }
    public RelayCommand ResetTokenRemappingsCommand { get; }

    public string SnapshotPath
    {
        get => _snapshotPath;
        set
        {
            if (SetProperty(ref _snapshotPath, value))
            {
                LoadSnapshotCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLoadedSnapshot
    {
        get => _hasLoadedSnapshot;
        private set
        {
            if (SetProperty(ref _hasLoadedSnapshot, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public string SnapshotHeadline
    {
        get => _snapshotHeadline;
        private set => SetProperty(ref _snapshotHeadline, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                foreach (var cat in Categories)
                {
                    cat.ApplyFilter(_searchText);
                }
            }
        }
    }

    public bool ConfigOnlyOverlay
    {
        get => _configOnlyOverlay;
        set => SetProperty(ref _configOnlyOverlay, value);
    }

    public bool EnableFileRepathing
    {
        get => _enableFileRepathing;
        set => SetProperty(ref _enableFileRepathing, value);
    }

    public bool IncludeRegistry
    {
        get => _includeRegistry;
        set => SetProperty(ref _includeRegistry, value);
    }

    public ConflictModeOption SelectedGlobalConflictMode
    {
        get => _selectedGlobalConflictMode;
        set => SetProperty(ref _selectedGlobalConflictMode, value);
    }

    public int SelectedSubTabIndex
    {
        get => _selectedSubTabIndex;
        set => SetProperty(ref _selectedSubTabIndex, value);
    }

    public string DryRunSummaryBanner
    {
        get => _dryRunSummaryBanner;
        private set => SetProperty(ref _dryRunSummaryBanner, value);
    }

    public bool IsWatchModeActive
    {
        get => _isWatchModeActive;
        private set
        {
            if (SetProperty(ref _isWatchModeActive, value))
            {
                OnPropertyChanged(nameof(WatchButtonLabel));
            }
        }
    }

    public string WatchButtonLabel => IsWatchModeActive
        ? "Stop Watch & Auto-Restore"
        : "Arm Watch & Auto-Restore (While Open)";

    public string WatchModeStatusText
    {
        get => _watchModeStatusText;
        private set => SetProperty(ref _watchModeStatusText, value);
    }

    public void RefreshCommandStates()
    {
        BrowseSnapshotCommand.RaiseCanExecuteChanged();
        LoadSnapshotCommand.RaiseCanExecuteChanged();
        RunDryRunCommand.RaiseCanExecuteChanged();
        ExecuteRestoreCommand.RaiseCanExecuteChanged();
        BatchInstallWingetCommand.RaiseCanExecuteChanged();
        ToggleWatchModeCommand.RaiseCanExecuteChanged();
        SelectInstalledAndProfileCommand.RaiseCanExecuteChanged();
        SelectAllGroupsCommand.RaiseCanExecuteChanged();
        SelectMissingAppsCommand.RaiseCanExecuteChanged();
        ClearGroupsCommand.RaiseCanExecuteChanged();
        ResetTokenRemappingsCommand.RaiseCanExecuteChanged();
    }

    private async Task BrowseAndLoadSnapshotAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Backup Snapshot Directory (or Backup Root)"
        };

        if (!string.IsNullOrWhiteSpace(SnapshotPath) && Directory.Exists(SnapshotPath))
        {
            dialog.InitialDirectory = SnapshotPath;
        }

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        SnapshotPath = ResolveBestSnapshotFolder(dialog.FolderName);
        await LoadSnapshotFromCurrentPathAsync();
    }

    public async Task LoadSnapshotFromCurrentPathAsync()
    {
        if (string.IsNullOrWhiteSpace(SnapshotPath))
        {
            return;
        }

        var candidateDir = ResolveBestSnapshotFolder(SnapshotPath);
        SnapshotPath = candidateDir;

        await _shell.ExecuteManagedOperationAsync("Loading Snapshot Manifest", async token =>
        {
            _watcher.StopWatching();

            var (snapshotDir, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(candidateDir, token);
            var inventory = await SmartRestoreEngine.TryLoadInstalledAppsAsync(snapshotDir, manifest, token);
            var groups = _restoreEngine.InspectSnapshotGroups(manifest);
            var localTokens = PathTokenizer.CaptureCurrentMachineTokens();

            _shell.RunOnUiThread(() =>
            {
                _loadedManifest = manifest;
                _loadedSnapshotDir = snapshotDir;
                IsWatchModeActive = false;
                WatchModeStatusText = "Inactive — toggle Watch Mode to automatically restore configs for pending apps as soon as you install them.";

                SnapshotHeadline =
                    $"Snapshot {manifest.SnapshotId} • Source: {manifest.SourceMachine.UserName}@{manifest.SourceMachine.MachineName} • " +
                    $"{manifest.Files.Count:N0} files ({ByteSizeFormatter.Format(manifest.Files.Sum(f => f.SizeBytes))}) • " +
                    $"{manifest.RegistryKeys.Count} HKCU keys • Compression: {manifest.Compression.ToUpperInvariant()}";

                // Populate Token Remapping Table
                TokenRemappings.Clear();
                foreach (var (tok, oldVal) in manifest.SourceMachine.Tokens.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var newVal = localTokens.TryGetValue(tok, out var lv) ? lv : oldVal;
                    var changed = !string.Equals(
                        PathTokenizer.NormalizePath(oldVal),
                        PathTokenizer.NormalizePath(newVal),
                        StringComparison.OrdinalIgnoreCase);
                    TokenRemappings.Add(new TokenRemapRow(tok, oldVal, newVal, changed));
                }

                // Populate Restore Categories
                Categories.Clear();
                foreach (var catGroup in groups.GroupBy(g => g.Category, StringComparer.OrdinalIgnoreCase))
                {
                    var vm = new RestoreCategoryNodeViewModel(catGroup.Key, catGroup, () => _shell.RefreshActiveCategoryCommands());
                    vm.ApplyFilter(SearchText);
                    Categories.Add(vm);
                }

                // Populate Winget & Standalone Inventory
                WingetPackages.Clear();
                StandaloneApps.Clear();
                if (inventory is not null)
                {
                    foreach (var pkg in inventory.Packages)
                    {
                        var selectable = new SelectablePackageViewModel(pkg);
                        selectable.PropertyChanged += (_, _) => BatchInstallWingetCommand.RaiseCanExecuteChanged();
                        WingetPackages.Add(selectable);
                    }

                    foreach (var app in inventory.StandaloneApps)
                    {
                        StandaloneApps.Add(app);
                    }
                }

                DryRunFiles.Clear();
                DryRunRegistryItems.Clear();
                DryRunSummaryBanner = "Snapshot loaded. Click 'Run Dry-Run Preview' to inspect exact destination paths and conflict actions.";

                HasLoadedSnapshot = true;
                _shell.RefreshActiveCategoryCommands();
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Restore",
                    $"Loaded snapshot '{manifest.SnapshotId}' from {snapshotDir}."));
            });
        });
    }

    public RestoreCategoryNodeViewModel? FindCategory(string categoryName) =>
        Categories.FirstOrDefault(c => c.CategoryName.Equals(categoryName, StringComparison.OrdinalIgnoreCase));

    public void SetCategoryGroupsChecked(string categoryName, bool isChecked)
    {
        var cat = FindCategory(categoryName);
        if (cat is not null)
        {
            cat.IsChecked = isChecked;
        }
    }

    public bool CanRestoreCategory(string categoryName)
    {
        if (_shell.IsBusy || !HasLoadedSnapshot)
        {
            return false;
        }

        var cat = FindCategory(categoryName);
        return cat is not null && cat.Groups.Any(g => g.IsChecked);
    }

    public async Task RunCategoryDryRunAsync(string categoryName)
    {
        if (_loadedManifest is null)
        {
            return;
        }

        var options = BuildCurrentRestoreOptions(categoryName);
        await RunDryRunInternalAsync(options, switchToFullDiffView: true);
    }

    public async Task ExecuteCategoryRestoreAsync(string categoryName)
    {
        if (_loadedManifest is null)
        {
            return;
        }

        var options = BuildCurrentRestoreOptions(categoryName);
        await ExecuteRestoreInternalAsync(options, $"Restoring {categoryName}");
    }

    private Task RunDryRunPreviewAsync()
    {
        if (_loadedManifest is null)
        {
            return Task.CompletedTask;
        }

        return RunDryRunInternalAsync(BuildCurrentRestoreOptions(null), switchToFullDiffView: false);
    }

    private async Task RunDryRunInternalAsync(RestoreOptions options, bool switchToFullDiffView)
    {
        if (_loadedManifest is null)
        {
            return;
        }

        await _shell.ExecuteManagedOperationAsync("Computing Dry-Run Diff", async _ =>
        {
            var plan = await Task.Run(() => _restoreEngine.BuildDryRunPlan(_loadedManifest, options));

            _shell.RunOnUiThread(() =>
            {
                DryRunFiles.Clear();
                foreach (var f in plan.FileActions.Take(2500))
                {
                    DryRunFiles.Add(new DryRunFileRow(
                        ActionBadge: FormatActionBadge(f.Action),
                        DestinationPath: f.ResolvedDestinationPath,
                        Category: f.Entry.Category,
                        FormattedSize: ByteSizeFormatter.Format(f.Entry.SizeBytes),
                        RepathBadge: f.WillRepathContent ? "Re-path" : "As-is",
                        Reason: f.Reason));
                }

                DryRunRegistryItems.Clear();
                foreach (var r in plan.RegistryActions)
                {
                    DryRunRegistryItems.Add(new DryRunRegistryRow(
                        ActionBadge: r.Action.ToString(),
                        KeyPath: r.KeyPath,
                        ValueCount: r.ValueCount,
                        RepathedCount: r.RepathedValueCount,
                        Details: r.PreviewChanges.Count > 0 ? string.Join(" | ", r.PreviewChanges.Take(4)) : "Already matches target HKCU"));
                }

                DryRunSummaryBanner =
                    $"Dry-Run Summary: {plan.FilesToWrite:N0} file(s) to write ({ByteSizeFormatter.Format(plan.TotalBytesToWrite)}), " +
                    $"{plan.FilesToRepath:N0} config(s) will rewrite paths, {plan.FilesSkipped:N0} file(s) skipped, " +
                    $"{plan.RegistryKeysToModify} HKCU key(s) to update. (0 bytes written to disk)";

                SelectedSubTabIndex = 1; // Switch to Dry-Run Diff Preview sub-tab
                if (switchToFullDiffView)
                {
                    _shell.OpenDryRunPreviewInTools();
                }

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Info,
                    "Dry-Run",
                    DryRunSummaryBanner));
            });
        });
    }

    private Task ExecuteSmartRestoreAsync()
    {
        if (_loadedManifest is null)
        {
            return Task.CompletedTask;
        }

        return ExecuteRestoreInternalAsync(BuildCurrentRestoreOptions(null), "Executing Smart Restore");
    }

    private async Task ExecuteRestoreInternalAsync(RestoreOptions options, string operationTitle)
    {
        if (_loadedManifest is null)
        {
            return;
        }

        var plan = await Task.Run(() => _restoreEngine.BuildDryRunPlan(_loadedManifest, options));

        if (plan.FilesToWrite == 0 && plan.RegistryKeysToModify == 0)
        {
            MessageBox.Show(
                "No files or registry keys need to be written with the current selection and conflict rules.",
                "Nothing to Restore",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // Pre-flight disk space check grouped by target volume (accounting for .bak copies if enabled)
        var bytesByVolume = plan.FileActions
            .Where(f => f.Action is DryRunActionKind.CreateNew
                or DryRunActionKind.OverwriteExisting
                or DryRunActionKind.BackupToBakAndOverwrite)
            .GroupBy(f => Path.GetPathRoot(Path.GetFullPath(f.ResolvedDestinationPath)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        foreach (var volGroup in bytesByVolume)
        {
            if (string.IsNullOrWhiteSpace(volGroup.Key)) continue;
            long needed = 0;
            foreach (var item in volGroup)
            {
                needed += item.Entry.SizeBytes;
                if (item.Action == DryRunActionKind.BackupToBakAndOverwrite && File.Exists(item.ResolvedDestinationPath))
                {
                    try { needed += new FileInfo(item.ResolvedDestinationPath).Length; } catch { }
                }
            }

            var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(volGroup.Key, needed);
            if (!spaceCheck.HasEnoughSpace)
            {
                MessageBox.Show(
                    $"{spaceCheck.SummaryMessage}\n\nFree up space on {volGroup.Key} before running Smart Restore.",
                    "Not Enough Disk Space to Restore",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        var confirm = MessageBox.Show(
            $"Ready to execute {operationTitle}?\n\n" +
            $"• Files to write: {plan.FilesToWrite:N0} ({ByteSizeFormatter.Format(plan.TotalBytesToWrite)})\n" +
            $"• Configs to re-path: {plan.FilesToRepath:N0}\n" +
            $"• Files skipped: {plan.FilesSkipped:N0}\n" +
            $"• HKCU registry keys to update: {plan.RegistryKeysToModify}\n" +
            $"• Default conflict mode: {SelectedGlobalConflictMode.Label}\n\n" +
            $"Proceed with restore?",
            "Confirm Smart Restore",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            operationTitle,
            $"Restoring from '{options.SnapshotDirectory}'...",
            async token =>
        {
            var summary = await _restoreEngine.ExecuteRestoreAsync(
                _loadedManifest,
                options,
                _shell.CreateProgressReporter(),
                token);

            _shell.RunOnUiThread(RefreshInstallStatuses);

            return OperationReportFactory.FromRestoreSummary(
                operationTitle,
                summary);
        });
    }

    private async Task BatchInstallSelectedWingetAsync()
    {
        var selected = WingetPackages
            .Where(p => p.IsSelected && p.Manager.Equals("winget", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Entry)
            .ToList();

        if (selected.Count == 0)
        {
            return;
        }

        var confirm = MessageBox.Show(
            $"Run 'winget install' sequentially for {selected.Count} selected package(s)?\n\n" +
            "Note: This invokes Microsoft Winget and connects to your configured winget package sources.",
            "Confirm Winget Batch Reinstall",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await _shell.ExecuteManagedOperationAsync("Batch Installing Apps via Winget", async token =>
        {
            var auditProgress = new Progress<AuditLogEntry>(entry => _shell.AppendLog(entry));
            await _inventoryService.BatchInstallWingetPackagesAsync(selected, auditProgress, token);
            _shell.RunOnUiThread(RefreshInstallStatuses);
        });
    }

    private void ToggleWatchMode()
    {
        if (_loadedManifest is null)
        {
            return;
        }

        if (IsWatchModeActive)
        {
            _watcher.StopWatching();
            IsWatchModeActive = false;
            WatchModeStatusText = "Watch Mode stopped. Zero background watchers active.";
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "WatchMode", WatchModeStatusText));
            return;
        }

        // Watch all signature groups that are currently NotDetected (or checked by user and NotDetected)
        var pendingSignatureKeys = Categories
            .SelectMany(c => c.Groups)
            .Where(g => g.InstallStatus == TargetInstallStatus.NotDetected && g.Model.SignatureId is not null)
            .Select(g => g.Model.GroupKey)
            .ToList();

        if (pendingSignatureKeys.Count == 0)
        {
            MessageBox.Show(
                "All curated signature apps in this snapshot are already detected on this PC! There are no missing app folders left to watch for.",
                "No Pending Apps to Watch",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var options = BuildCurrentRestoreOptions();
        var count = _watcher.StartWatching(_loadedManifest, options, pendingSignatureKeys);
        IsWatchModeActive = count > 0;
        WatchModeStatusText = count > 0
            ? $"Active while window stays open — watching {count} pending target folder(s) for newly installed apps."
            : "Could not find existing parent folders to attach FileSystemWatcher.";
    }

    private void RefreshInstallStatuses()
    {
        if (_loadedManifest is null)
        {
            return;
        }

        var updated = _restoreEngine
            .InspectSnapshotGroups(_loadedManifest)
            .ToDictionary(g => g.GroupKey, g => g.InstallStatus, StringComparer.OrdinalIgnoreCase);

        foreach (var g in Categories.SelectMany(c => c.Groups))
        {
            if (updated.TryGetValue(g.Model.GroupKey, out var newStatus))
            {
                g.InstallStatus = newStatus;
            }
        }
    }

    private RestoreOptions BuildCurrentRestoreOptions(string? filterCategory = null)
    {
        var categoryScope = string.IsNullOrWhiteSpace(filterCategory)
            ? Categories.AsEnumerable()
            : Categories.Where(c => c.CategoryName.Equals(filterCategory, StringComparison.OrdinalIgnoreCase));

        var selectedKeys = categoryScope
            .SelectMany(c => c.Groups)
            .Where(g => g.IsChecked)
            .Select(g => g.Model.GroupKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var categoryOverrides = new Dictionary<string, ConflictResolutionMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in Categories)
        {
            if (cat.SelectedOverride.Mode is { } explicitMode)
            {
                categoryOverrides[cat.CategoryName] = explicitMode;
            }
        }

        HashSet<string>? selectedCategories = string.IsNullOrWhiteSpace(filterCategory)
            ? null
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { filterCategory };

        var customTokens = BuildCustomTargetTokens();
        return new RestoreOptions(
            SnapshotDirectory: _loadedSnapshotDir,
            ConfigOnlyOverlay: ConfigOnlyOverlay,
            EnableFileRepathing: EnableFileRepathing,
            IncludeRegistry: IncludeRegistry,
            GlobalConflictMode: SelectedGlobalConflictMode.Mode,
            CategoryConflictOverrides: categoryOverrides,
            SelectedItemKeys: selectedKeys,
            SelectedCategories: selectedCategories,
            CustomTargetTokens: customTokens);
    }

    private Dictionary<string, string>? BuildCustomTargetTokens()
    {
        if (TokenRemappings.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in TokenRemappings)
        {
            if (!string.IsNullOrWhiteSpace(row.Token) && !string.IsNullOrWhiteSpace(row.CurrentLocalPath))
            {
                map[row.Token] = row.CurrentLocalPath;
            }
        }
        return map.Count > 0 ? map : null;
    }

    private void ResetTokenRemappings()
    {
        foreach (var row in TokenRemappings)
        {
            row.ResetToDefault();
        }
        RefreshInstallStatuses();
    }

    private void SelectInstalledAndProfile()
    {
        foreach (var cat in Categories)
        {
            foreach (var g in cat.Groups)
            {
                g.SetCheckedSilent(g.InstallStatus != TargetInstallStatus.NotDetected);
            }
            cat.RecalculateFromChildren();
        }
    }

    private void SelectMissingAppsOnly()
    {
        foreach (var cat in Categories)
        {
            foreach (var g in cat.Groups)
            {
                g.SetCheckedSilent(g.InstallStatus == TargetInstallStatus.NotDetected);
            }
            cat.RecalculateFromChildren();
        }
    }

    private void SetAllGroupsChecked(bool isChecked)
    {
        foreach (var cat in Categories)
        {
            cat.IsChecked = isChecked;
        }
    }

    private static string ResolveBestSnapshotFolder(string selectedFolder)
    {
        if (File.Exists(Path.Combine(selectedFolder, "manifest.json")))
        {
            return selectedFolder;
        }

        if (Directory.Exists(selectedFolder))
        {
            var latestChild = Directory.EnumerateDirectories(selectedFolder)
                .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
                .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (latestChild is not null)
            {
                return latestChild;
            }
        }

        return selectedFolder;
    }

    private static string FormatActionBadge(DryRunActionKind kind) =>
        kind switch
        {
            DryRunActionKind.CreateNew => "CREATE",
            DryRunActionKind.OverwriteExisting => "OVERWRITE",
            DryRunActionKind.BackupToBakAndOverwrite => ".BAK + WRITE",
            DryRunActionKind.SkippedKeepNewer => "SKIP (NEWER)",
            DryRunActionKind.SkippedAlreadyExists => "SKIP (EXISTS)",
            DryRunActionKind.SkippedBinaryOverlay => "SKIP (BINARY)",
            DryRunActionKind.SkippedMissingArchivePayload => "MISSING",
            _ => kind.ToString()
        };

    public void Dispose()
    {
        _watcher.Dispose();
    }
}
