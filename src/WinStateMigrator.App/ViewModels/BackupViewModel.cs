using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record SnapshotModeOption(string Label, SnapshotMode Mode);

public sealed class BackupViewModel : ObservableObject
{
    public static IReadOnlyList<SnapshotModeOption> SnapshotModeOptions { get; } =
    [
        new("Merge into Existing Backup & Keep Latest Copy (Single Unified Backup)", SnapshotMode.MergeKeepLatest),
        new("New Timestamped Snapshot (<Folder>\\<Timestamp>)", SnapshotMode.NewTimestampedSnapshot),
        new("Incremental Sync Existing Snapshot Folder (In-Place)", SnapshotMode.IncrementalUpdateExisting)
    ];

    public static IReadOnlyList<CombinePolicyOption> CombinePolicyOptions { get; } =
    [
        new("Keep Both if Different (Safest)", MergeDuplicatePolicy.KeepBothIfContentDiffers),
        new("Keep Latest Copy Only", MergeDuplicatePolicy.KeepLatestOnly)
    ];

    private readonly MainViewModel _shell;
    private readonly DiscoveryScanner _scanner = new();
    private readonly BackupEngine _backupEngine = new();
    private readonly List<string> _customPaths = [];
    private readonly List<CustomPathEntry> _scopedCustomPaths = [];
    private readonly Dictionary<(string ContextId, string Category), BackupCategoryNodeViewModel> _contextCategoryCache = new();
    private readonly Dictionary<(string ContextId, string Category), MissingFolderPrompt?> _contextMissingPrompts = new();
    private readonly Dictionary<string, Dictionary<string, string>> _driveTokenOverrides = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<WindowsInstanceInfo> _detectedWindowsInstances = [];
    private DriveTabOptionViewModel? _selectedDriveContext;
    private CombinePolicyOption _selectedCombinePolicy;
    private string _searchText = string.Empty;
    private bool _excludeCaches = true;
    private bool _includeRegistry = true;
    private bool _exportInstalledApps = true;
    private bool _useZstdCompression = true;
    private bool _verifyIntegrity = true;
    private SnapshotModeOption _selectedSnapshotMode;
    private string _destinationPath;
    private string _scanSummaryText = "Pick a category on the left and click Scan, or run a Full PC Scan.";
    private string _ludusaviDbStatusText = "PCGamingWiki DB: Not downloaded (optional)";
    private int _selectedFilesCount;
    private int _selectedRegistryCount;
    private string _formattedSelectedSize = "0 B";

    public BackupViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedSnapshotMode = SnapshotModeOptions[0];
        _selectedCombinePolicy = CombinePolicyOptions[0];
        _destinationPath = SuggestDefaultBackupDrivePath();

        Categories = [];
        AvailableDrives = [];
        DriveContexts = [];

        LoadPersistedDriveOverrides();

        ScanSystemCommand = new AsyncRelayCommand(ScanSystemAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        AddCustomFolderCommand = new AsyncRelayCommand(AddCustomFolderAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        BrowseDestinationCommand = new RelayCommand(BrowseDestination, () => !_shell.IsBusy);
        SaveDestinationAsDefaultCommand = new RelayCommand(SaveDestinationAsDefault, () => !_shell.IsBusy && !string.IsNullOrWhiteSpace(DestinationPath));
        SelectAllCommand = new RelayCommand(() => SetAllChecked(true), () => Categories.Count > 0 && !_shell.IsBusy);
        ClearSelectionCommand = new RelayCommand(() => SetAllChecked(false), () => Categories.Count > 0 && !_shell.IsBusy);
        StartBackupCommand = new AsyncRelayCommand(StartBackupAsync, CanStartBackup, _shell.HandleUnhandledError);
        RefreshDrivesCommand = new RelayCommand(() => RefreshAvailableDrives(notifyShell: true), () => !_shell.IsBusy);
        UpdateLudusaviDbCommand = new AsyncRelayCommand(UpdateLudusaviDatabaseAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        SelectDriveContextCommand = new RelayCommand(param =>
        {
            if (param is DriveTabOptionViewModel tab)
            {
                SelectedDriveContext = tab;
            }
        }, _ => !_shell.IsBusy);
        PointMissingFolderCommand = new AsyncRelayCommand(PointFolderForActiveCategoryAsync, () => !_shell.IsBusy && SelectedDriveContext is not null, _shell.HandleUnhandledError);
        UseExplorerFolderAsTargetCommand = new AsyncRelayCommand(UseExplorerFolderForActiveCategoryAsync, CanUseExplorerFolderForActiveCategory, _shell.HandleUnhandledError);
        OpenActiveSourceInExplorerCommand = new RelayCommand(OpenActiveSourceInExplorer, () => _shell.SelectedSection is not null && !string.IsNullOrWhiteSpace(GetResolvedFolderForCategory(_shell.SelectedSection.Key)));
        BackupAllWindowsInstancesCommand = new AsyncRelayCommand(
            () => BackupAllWindowsInstancesForCategoryAsync(_shell.SelectedSection.Key, _shell.SelectedSection.FolderSlug, combineAfter: false),
            () => !_shell.IsBusy && HasMultipleWindowsInstances && !string.IsNullOrWhiteSpace(DestinationPath) && _shell.SelectedSection is not null,
            _shell.HandleUnhandledError);
        CombineWindowsBackupsCommand = new AsyncRelayCommand(
            () => CombineCategoryInstanceBackupsAsync(_shell.SelectedSection.Key, _shell.SelectedSection.FolderSlug),
            () => !_shell.IsBusy && HasMultipleWindowsInstances && !string.IsNullOrWhiteSpace(DestinationPath) && _shell.SelectedSection is not null,
            _shell.HandleUnhandledError);
        BackupAndCombineWindowsCommand = new AsyncRelayCommand(
            () => BackupAllWindowsInstancesForCategoryAsync(_shell.SelectedSection.Key, _shell.SelectedSection.FolderSlug, combineAfter: true),
            () => !_shell.IsBusy && HasMultipleWindowsInstances && !string.IsNullOrWhiteSpace(DestinationPath) && _shell.SelectedSection is not null,
            _shell.HandleUnhandledError);

        RefreshAvailableDrives(notifyShell: false);
        RefreshLudusaviStatusText();
    }

    public ObservableCollection<BackupCategoryNodeViewModel> Categories { get; }
    public ObservableCollection<DriveSelectionOption> AvailableDrives { get; }
    public ObservableCollection<DriveTabOptionViewModel> DriveContexts { get; }

    public IReadOnlyList<WindowsInstanceInfo> DetectedWindowsInstances => _detectedWindowsInstances;
    public bool HasMultipleWindowsInstances => _detectedWindowsInstances.Count > 1;

    public string MultiWindowsBannerText
    {
        get
        {
            if (_detectedWindowsInstances.Count <= 1)
            {
                return string.Empty;
            }

            var labels = string.Join("  •  ", _detectedWindowsInstances.Select(w => w.DisplayLabel));
            return $"{_detectedWindowsInstances.Count} Windows installations detected: {labels}";
        }
    }

    public AsyncRelayCommand ScanSystemCommand { get; }
    public AsyncRelayCommand AddCustomFolderCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand SaveDestinationAsDefaultCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand StartBackupCommand { get; }
    public RelayCommand RefreshDrivesCommand { get; }
    public AsyncRelayCommand UpdateLudusaviDbCommand { get; }
    public RelayCommand SelectDriveContextCommand { get; }
    public AsyncRelayCommand PointMissingFolderCommand { get; }
    public AsyncRelayCommand UseExplorerFolderAsTargetCommand { get; }
    public RelayCommand OpenActiveSourceInExplorerCommand { get; }
    public AsyncRelayCommand BackupAllWindowsInstancesCommand { get; }
    public AsyncRelayCommand CombineWindowsBackupsCommand { get; }
    public AsyncRelayCommand BackupAndCombineWindowsCommand { get; }

    public DriveTabOptionViewModel? SelectedDriveContext
    {
        get => _selectedDriveContext;
        set
        {
            if (value is null || ReferenceEquals(_selectedDriveContext, value))
            {
                return;
            }

            if (_selectedDriveContext is not null)
            {
                _selectedDriveContext.IsSelected = false;
            }

            _selectedDriveContext = value;
            _selectedDriveContext.IsSelected = true;
            OnPropertyChanged();
            SyncNonGamingCategoriesFromActiveContext();
            RefreshDriveTabBadges(_shell.SelectedSection.Key);
            NotifyActiveDriveContextVisualsChanged();

            // Auto-sync the docked File Explorer to the selected drive's resolved folder (or drive root)
            var targetDir = GetResolvedFolderForCategory(_shell.SelectedSection.Key);
            var explorerTarget = !string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir)
                ? targetDir
                : _selectedDriveContext.DriveRoot;
            if (_shell.IsCategoryView && !_shell.IsGameSavesCategory && Directory.Exists(explorerTarget))
            {
                _shell.FileExplorer.InspectTokenizedOrAbsolutePath(explorerTarget);
            }
        }
    }

    public CombinePolicyOption SelectedCombinePolicy
    {
        get => _selectedCombinePolicy;
        set => SetProperty(ref _selectedCombinePolicy, value);
    }

    public string LudusaviDbStatusText
    {
        get => _ludusaviDbStatusText;
        private set => SetProperty(ref _ludusaviDbStatusText, value);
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

    public bool ExcludeCaches
    {
        get => _excludeCaches;
        set => SetProperty(ref _excludeCaches, value);
    }

    public bool IncludeRegistry
    {
        get => _includeRegistry;
        set
        {
            if (SetProperty(ref _includeRegistry, value))
            {
                RecalculateSelectionMetrics();
            }
        }
    }

    public bool ExportInstalledApps
    {
        get => _exportInstalledApps;
        set => SetProperty(ref _exportInstalledApps, value);
    }

    public bool UseZstdCompression
    {
        get => _useZstdCompression;
        set => SetProperty(ref _useZstdCompression, value);
    }

    public bool VerifyIntegrity
    {
        get => _verifyIntegrity;
        set => SetProperty(ref _verifyIntegrity, value);
    }

    public SnapshotModeOption SelectedSnapshotMode
    {
        get => _selectedSnapshotMode;
        set => SetProperty(ref _selectedSnapshotMode, value);
    }

    public string DestinationPath
    {
        get => _destinationPath;
        set
        {
            if (SetProperty(ref _destinationPath, value))
            {
                OnPropertyChanged(nameof(DestinationFreeSpaceText));
                StartBackupCommand?.RaiseCanExecuteChanged();
                SaveDestinationAsDefaultCommand?.RaiseCanExecuteChanged();
                BackupAllWindowsInstancesCommand?.RaiseCanExecuteChanged();
                CombineWindowsBackupsCommand?.RaiseCanExecuteChanged();
                BackupAndCombineWindowsCommand?.RaiseCanExecuteChanged();
                _shell.RefreshActiveCategoryCommands();
            }
        }
    }

    public string DestinationFreeSpaceText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DestinationPath))
            {
                return string.Empty;
            }

            if (DiskSpacePreflightService.TryGetAvailableFreeSpace(DestinationPath, out var freeBytes))
            {
                var root = Path.GetPathRoot(Path.GetFullPath(DestinationPath)) ?? DestinationPath;
                return $"Free on {root}: {ByteSizeFormatter.Format(freeBytes)}";
            }

            return string.Empty;
        }
    }

    public string ScanSummaryText
    {
        get => _scanSummaryText;
        private set => SetProperty(ref _scanSummaryText, value);
    }

    public int SelectedFilesCount
    {
        get => _selectedFilesCount;
        private set => SetProperty(ref _selectedFilesCount, value);
    }

    public int SelectedRegistryCount
    {
        get => _selectedRegistryCount;
        private set => SetProperty(ref _selectedRegistryCount, value);
    }

    public string FormattedSelectedSize
    {
        get => _formattedSelectedSize;
        private set => SetProperty(ref _formattedSelectedSize, value);
    }

    public void RefreshAvailableDrives(bool notifyShell = true)
    {
        var previousSelectedGameDrives = AvailableDrives
            .Where(d => d.IsSelected)
            .Select(d => d.DriveRoot)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var previousContextId = SelectedDriveContext?.ContextId;

        _detectedWindowsInstances = WindowsInstallationDetector.DetectWindowsInstances();
        var winByDrive = _detectedWindowsInstances
            .GroupBy(w => w.DriveRoot, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var drives = GameSaveDiscoveryService.GetAvailableFixedAndRemovableDrives();
        AvailableDrives.Clear();
        foreach (var drive in drives)
        {
            var defaultSelected = previousSelectedGameDrives.Count > 0
                ? previousSelectedGameDrives.Contains(drive)
                : true;
            var label = drive.TrimEnd('\\');
            if (winByDrive.TryGetValue(drive, out var winList) && winList.Count > 0)
            {
                var users = string.Join(",", winList.Select(w => w.UserName));
                label = $"{label} (Win: {users})";
            }
            AvailableDrives.Add(new DriveSelectionOption(drive, defaultSelected, label));
        }

        var contexts = WindowsInstallationDetector.BuildDriveContexts(_driveTokenOverrides);
        DriveContexts.Clear();
        DriveTabOptionViewModel? toSelect = null;
        foreach (var ctx in contexts)
        {
            var vm = new DriveTabOptionViewModel(ctx, isSelected: false);
            DriveContexts.Add(vm);
            if (previousContextId is not null && ctx.ContextId.Equals(previousContextId, StringComparison.OrdinalIgnoreCase))
            {
                toSelect = vm;
            }
        }

        toSelect ??= DriveContexts.FirstOrDefault(d => d.IsActiveWindows) ?? DriveContexts.FirstOrDefault();
        if (toSelect is not null)
        {
            _selectedDriveContext = toSelect;
            _selectedDriveContext.IsSelected = true;
            OnPropertyChanged(nameof(SelectedDriveContext));
        }

        OnPropertyChanged(nameof(DetectedWindowsInstances));
        OnPropertyChanged(nameof(HasMultipleWindowsInstances));
        OnPropertyChanged(nameof(MultiWindowsBannerText));
        if (notifyShell)
        {
            RefreshCommandStates();
            NotifyActiveDriveContextVisualsChanged();
        }
    }

    public IReadOnlyList<string> GetSelectedGameDrives() =>
        AvailableDrives
            .Where(d => d.IsSelected)
            .Select(d => d.DriveRoot)
            .ToList();

    public BackupCategoryNodeViewModel? FindCategory(string categoryName)
    {
        if (!categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) &&
            SelectedDriveContext is not null)
        {
            if (_contextCategoryCache.TryGetValue((SelectedDriveContext.ContextId, categoryName), out var cached))
            {
                return cached;
            }
            return null;
        }

        return Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));
    }

    public PathTokenizer GetActiveTokenizerForCategory(string categoryName)
    {
        if (!categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) &&
            SelectedDriveContext is not null)
        {
            return new PathTokenizer(SelectedDriveContext.Context.EffectiveTokens);
        }

        return new PathTokenizer();
    }

    public MissingFolderPrompt? GetMissingFolderPromptForCategory(string categoryName)
    {
        if (categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) ||
            categoryName.Equals(CategoryMapper.UserData, StringComparison.OrdinalIgnoreCase) ||
            SelectedDriveContext is null)
        {
            return null;
        }

        var key = (SelectedDriveContext.ContextId, categoryName);
        if (_contextMissingPrompts.TryGetValue(key, out var scannedPrompt))
        {
            return scannedPrompt;
        }

        return ProbeMissingFolderForContext(SelectedDriveContext.Context, categoryName);
    }

    public string? GetResolvedFolderForCategory(string categoryName)
    {
        if (categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) ||
            SelectedDriveContext is null)
        {
            return null;
        }

        var ctx = SelectedDriveContext.Context;
        var tokenizer = new PathTokenizer(ctx.EffectiveTokens);

        if (categoryName.Equals(CategoryMapper.Downloads, StringComparison.OrdinalIgnoreCase))
        {
            return tokenizer.TryDetokenize("%DOWNLOADS%", out var dl) && Directory.Exists(dl) ? dl : null;
        }

        if (categoryName.Equals(CategoryMapper.Profile, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var tok in new[] { "%DOCUMENTS%", "%DESKTOP%", "%PICTURES%", "%VIDEOS%", "%SAVEDGAMES%" })
            {
                if (tokenizer.TryDetokenize(tok, out var path) && Directory.Exists(path))
                {
                    return ctx.Kind == DriveContextKind.DataDrive
                        ? path
                        : (tokenizer.TryDetokenize("%USERPROFILE%", out var up) && Directory.Exists(up) ? up : path);
                }
            }
            return null;
        }

        if (categoryName.Equals(CategoryMapper.Software, StringComparison.OrdinalIgnoreCase))
        {
            if (tokenizer.TryDetokenize("%APPDATA%", out var appData) && Directory.Exists(appData))
            {
                return appData;
            }
            if (tokenizer.TryDetokenize("%LOCALAPPDATA%", out var localAppData) && Directory.Exists(localAppData))
            {
                return localAppData;
            }
            return null;
        }

        if (categoryName.Equals(CategoryMapper.UserData, StringComparison.OrdinalIgnoreCase))
        {
            return ctx.DriveRoot;
        }

        return null;
    }

    public void RefreshDriveTabBadges(string activeCategory)
    {
        foreach (var tab in DriveContexts)
        {
            if (string.IsNullOrWhiteSpace(activeCategory) ||
                activeCategory.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase))
            {
                tab.StatusBadge = string.Empty;
                continue;
            }

            if (_contextCategoryCache.TryGetValue((tab.ContextId, activeCategory), out var cached) && cached.Items.Count > 0)
            {
                tab.StatusBadge = $"{cached.Items.Count}";
            }
            else if (ProbeMissingFolderForContext(tab.Context, activeCategory) is not null)
            {
                tab.StatusBadge = "?";
            }
            else
            {
                tab.StatusBadge = string.Empty;
            }
        }
    }

    public void RefreshCommandStates()
    {
        ScanSystemCommand?.RaiseCanExecuteChanged();
        AddCustomFolderCommand?.RaiseCanExecuteChanged();
        BrowseDestinationCommand?.RaiseCanExecuteChanged();
        SaveDestinationAsDefaultCommand?.RaiseCanExecuteChanged();
        SelectAllCommand?.RaiseCanExecuteChanged();
        ClearSelectionCommand?.RaiseCanExecuteChanged();
        StartBackupCommand?.RaiseCanExecuteChanged();
        RefreshDrivesCommand?.RaiseCanExecuteChanged();
        UpdateLudusaviDbCommand?.RaiseCanExecuteChanged();
        SelectDriveContextCommand?.RaiseCanExecuteChanged();
        PointMissingFolderCommand?.RaiseCanExecuteChanged();
        UseExplorerFolderAsTargetCommand?.RaiseCanExecuteChanged();
        OpenActiveSourceInExplorerCommand?.RaiseCanExecuteChanged();
        BackupAllWindowsInstancesCommand?.RaiseCanExecuteChanged();
        CombineWindowsBackupsCommand?.RaiseCanExecuteChanged();
        BackupAndCombineWindowsCommand?.RaiseCanExecuteChanged();
    }

    public void RefreshLudusaviStatusText()
    {
        var cachePath = LudusaviManifestParser.GetDefaultCachePath();
        if (File.Exists(cachePath))
        {
            var info = new FileInfo(cachePath);
            LudusaviDbStatusText = $"PCGamingWiki DB: Cached ({info.LastWriteTime:yyyy-MM-dd})";
        }
        else
        {
            LudusaviDbStatusText = "PCGamingWiki DB: Offline (click Update for 20,000+ games)";
        }
    }

    public async Task UpdateLudusaviDatabaseAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Updating Ludusavi PCGamingWiki DB", async token =>
        {
            var progress = new Progress<string>(status => _shell.SetStatusPhase("Game DB Update", status));
            var db = await LudusaviManifestParser.DownloadAndParseDefaultManifestAsync(null, progress, token);

            _shell.RunOnUiThread(() =>
            {
                LudusaviDbStatusText = $"PCGamingWiki DB: {db.Games.Count:N0} games • {db.SteamAppNames.Count:N0} Steam IDs";
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "LudusaviDB",
                    $"Updated PCGamingWiki manifest: {db.Games.Count:N0} Windows game entries and {db.SteamAppNames.Count:N0} Steam AppID mappings."));
            });
        });

        await ScanSingleCategoryAsync(GameSaveDiscoveryService.GameSavesCategory);
    }

    public async Task PinPathDirectlyAsync(string targetPath, string? targetCategory)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(targetCategory) &&
            !targetCategory.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) &&
            SelectedDriveContext is not null)
        {
            var entry = new CustomPathEntry(targetPath, targetCategory, SelectedDriveContext.ContextId);
            if (!_scopedCustomPaths.Any(p => p.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) && p.ContextId.Equals(entry.ContextId, StringComparison.OrdinalIgnoreCase)))
            {
                _scopedCustomPaths.Add(entry);
            }
        }
        else if (!_customPaths.Contains(targetPath, StringComparer.OrdinalIgnoreCase))
        {
            _customPaths.Add(targetPath);
        }

        if (!string.IsNullOrWhiteSpace(targetCategory))
        {
            await ScanSingleCategoryAsync(targetCategory);
        }
        else
        {
            await ScanSystemAsync();
        }
    }

    public async Task ScanSystemAsync()
    {
        var activeWinContext = DriveContexts.FirstOrDefault(d => d.IsActiveWindows)?.Context;

        await _shell.ExecuteManagedOperationAsync("Scanning System State", async token =>
        {
            var options = new ScanOptions(
                ExcludeCaches: ExcludeCaches,
                IncludeRegistry: IncludeRegistry,
                CustomPaths: _customPaths,
                SelectedGameDrives: GetSelectedGameDrives(),
                TargetDriveContext: activeWinContext,
                ScopedCustomPaths: _scopedCustomPaths);

            var progress = new Progress<string>(status =>
            {
                _shell.SetStatusPhase("Discovery Scan", status);
            });

            var result = await _scanner.ScanSystemAsync(options, progress, token);

            _shell.RunOnUiThread(() =>
            {
                Categories.Clear();
                foreach (var cat in result.Categories)
                {
                    var vm = new BackupCategoryNodeViewModel(cat, OnAnySelectionChanged);
                    vm.ApplyFilter(SearchText);
                    Categories.Add(vm);
                    if (activeWinContext is not null && !cat.Name.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase))
                    {
                        _contextCategoryCache[(activeWinContext.ContextId, cat.Name)] = vm;
                    }
                }

                if (result.Warnings is { Count: > 0 })
                {
                    foreach (var warn in result.Warnings)
                    {
                        _shell.AppendLog(warn);
                    }
                }

                OnAnySelectionChanged();
                ScanSummaryText =
                    $"Discovered {result.Categories.Count} categories • {result.TotalFiles:N0} files ({ByteSizeFormatter.Format(result.TotalBytes)}) • {result.TotalRegistryKeys} HKCU registry keys.";

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Scanner",
                    ScanSummaryText));
                RefreshDriveTabBadges(_shell.SelectedSection.Key);
                _shell.RefreshSidebarBadges();
                RefreshCommandStates();
                NotifyActiveDriveContextVisualsChanged();
            });
        });
    }

    public async Task ScanSingleCategoryAsync(string categoryName)
    {
        var isGaming = categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase);
        var targetContext = isGaming ? null : SelectedDriveContext?.Context;
        var contextLabel = targetContext is not null ? $" on {targetContext.DriveLabel}" : string.Empty;

        await _shell.ExecuteManagedOperationAsync($"Scanning {categoryName}{contextLabel}", async token =>
        {
            var options = new ScanOptions(
                ExcludeCaches: ExcludeCaches,
                IncludeRegistry: IncludeRegistry,
                CustomPaths: isGaming ? _customPaths : null,
                SelectedGameDrives: GetSelectedGameDrives(),
                FilterCategory: categoryName,
                TargetDriveContext: targetContext,
                ScopedCustomPaths: _scopedCustomPaths);

            var progress = new Progress<string>(status =>
            {
                _shell.SetStatusPhase($"Scanning {categoryName}{contextLabel}", status);
            });

            var result = await _scanner.ScanSystemAsync(options, progress, token);

            _shell.RunOnUiThread(() =>
            {
                var scannedCat = result.Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));
                BackupCategoryNodeViewModel? newVm = null;
                if (scannedCat is not null)
                {
                    newVm = new BackupCategoryNodeViewModel(scannedCat, OnAnySelectionChanged);
                    newVm.ApplyFilter(SearchText);
                }

                if (targetContext is not null)
                {
                    if (newVm is not null)
                    {
                        _contextCategoryCache[(targetContext.ContextId, categoryName)] = newVm;
                    }
                    else
                    {
                        _contextCategoryCache.Remove((targetContext.ContextId, categoryName));
                    }

                    var missingPrompt = result.MissingFolders?.FirstOrDefault(m => m.Category.Equals(categoryName, StringComparison.OrdinalIgnoreCase));
                    _contextMissingPrompts[(targetContext.ContextId, categoryName)] = missingPrompt;
                }

                UpsertCategoryInCollection(categoryName, newVm);

                if (result.Warnings is { Count: > 0 })
                {
                    foreach (var warn in result.Warnings)
                    {
                        _shell.AppendLog(warn);
                    }
                }

                OnAnySelectionChanged();
                var itemCount = scannedCat?.Items.Count ?? 0;
                var fileCount = scannedCat?.TotalFiles ?? 0;
                var totalBytes = scannedCat?.TotalBytes ?? 0;
                ScanSummaryText =
                    $"{categoryName}{contextLabel}: found {itemCount} item(s) • {fileCount:N0} files ({ByteSizeFormatter.Format(totalBytes)}).";

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Scanner",
                    ScanSummaryText));
                RefreshDriveTabBadges(categoryName);
                _shell.RefreshSidebarBadges();
                RefreshCommandStates();
                NotifyActiveDriveContextVisualsChanged();
            });
        });
    }

    public async Task AddCustomFolderForCategoryAsync(string? targetCategory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = string.IsNullOrWhiteSpace(targetCategory)
                ? "Pin a Custom Folder to Backup (e.g., C:\\Games, D:\\Projects)"
                : $"Pin a Custom Folder into '{targetCategory}'"
        };

        if (!string.IsNullOrWhiteSpace(targetCategory) &&
            !targetCategory.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase) &&
            SelectedDriveContext is not null &&
            Directory.Exists(SelectedDriveContext.DriveRoot))
        {
            dialog.InitialDirectory = SelectedDriveContext.DriveRoot;
        }

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        await PinPathDirectlyAsync(dialog.FolderName, targetCategory);
    }

    private Task AddCustomFolderAsync() => AddCustomFolderForCategoryAsync(null);

    private async Task PointFolderForActiveCategoryAsync()
    {
        if (SelectedDriveContext is null)
        {
            return;
        }

        var category = _shell.SelectedSection.Key;
        var tokenName = ResolvePrimaryTokenForCategory(category);
        var friendlyName = ResolveFriendlyFolderLabel(category);

        var dialog = new OpenFolderDialog
        {
            Title = $"Point to {friendlyName} folder on {SelectedDriveContext.DriveRoot}"
        };

        var currentResolved = GetResolvedFolderForCategory(category);
        if (!string.IsNullOrWhiteSpace(currentResolved) && Directory.Exists(currentResolved))
        {
            dialog.InitialDirectory = currentResolved;
        }
        else if (Directory.Exists(SelectedDriveContext.DriveRoot))
        {
            dialog.InitialDirectory = SelectedDriveContext.DriveRoot;
        }

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        await AssignPointedFolderAndScanAsync(SelectedDriveContext, category, tokenName, dialog.FolderName);
    }

    private bool CanUseExplorerFolderForActiveCategory()
    {
        if (_shell.IsBusy || SelectedDriveContext is null)
        {
            return false;
        }

        var dir = _shell.FileExplorer.CurrentDirectory;
        return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir);
    }

    private async Task UseExplorerFolderForActiveCategoryAsync()
    {
        if (SelectedDriveContext is null)
        {
            return;
        }

        var dir = _shell.FileExplorer.CurrentDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        var category = _shell.SelectedSection.Key;
        var tokenName = ResolvePrimaryTokenForCategory(category);
        await AssignPointedFolderAndScanAsync(SelectedDriveContext, category, tokenName, dir);
    }

    private async Task AssignPointedFolderAndScanAsync(
        DriveTabOptionViewModel tab,
        string category,
        string tokenName,
        string chosenFolderPath)
    {
        var normalized = PathTokenizer.NormalizePath(chosenFolderPath);

        if (!_driveTokenOverrides.TryGetValue(tab.ContextId, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _driveTokenOverrides[tab.ContextId] = map;
        }
        map[tokenName] = normalized;
        SavePersistedDriveOverrides();

        var updatedOverrides = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
        tab.Context = tab.Context with { CustomTokenOverrides = updatedOverrides };
        _contextMissingPrompts[(tab.ContextId, category)] = null;

        _shell.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Info,
            "DriveLocator",
            $"Mapped {tokenName} on {tab.PillLabel} -> '{normalized}'.",
            normalized));

        NotifyActiveDriveContextVisualsChanged();
        await ScanSingleCategoryAsync(category);
    }

    private void OpenActiveSourceInExplorer()
    {
        var path = GetResolvedFolderForCategory(_shell.SelectedSection.Key);
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            _shell.FileExplorer.InspectTokenizedOrAbsolutePath(path);
        }
    }

    private void BrowseDestination()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Target Backup Folder on External or Secondary Drive"
        };

        if (!string.IsNullOrWhiteSpace(DestinationPath) && Directory.Exists(DestinationPath))
        {
            dialog.InitialDirectory = DestinationPath;
        }

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DestinationPath = dialog.FolderName;

            // If the user has never explicitly set a default backup folder yet, remember their first picked folder automatically
            var cfg = AppSettingsService.Load();
            if (string.IsNullOrWhiteSpace(cfg.DefaultBackupFolder))
            {
                SaveDestinationAsDefault();
            }
        }
    }

    private void SaveDestinationAsDefault()
    {
        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        _shell.Settings.DefaultBackupFolder = DestinationPath;
        _shell.BackupManager.BackupRootPath = DestinationPath;
        _shell.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Success,
            "Settings",
            $"Saved '{DestinationPath}' as your default backup folder.",
            DestinationPath));
    }

    public void SetCategoryChecked(string categoryName, bool isChecked)
    {
        var cat = FindCategory(categoryName);
        if (cat is not null)
        {
            cat.IsChecked = isChecked;
            OnAnySelectionChanged();
        }
    }

    private void SetAllChecked(bool isChecked)
    {
        foreach (var cat in Categories)
        {
            cat.IsChecked = isChecked;
        }
        OnAnySelectionChanged();
    }

    private void OnAnySelectionChanged()
    {
        RecalculateSelectionMetrics();
        _shell.RefreshActiveCategoryCommands();
    }

    private void RecalculateSelectionMetrics()
    {
        var selectedItems = GetSelectedItems();
        var uniqueFiles = selectedItems
            .SelectMany(i => i.Files)
            .GroupBy(f => f.SourceAbsolutePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        SelectedFilesCount = uniqueFiles.Count;
        SelectedRegistryCount = IncludeRegistry ? selectedItems.Sum(i => i.RegistryTargets.Count) : 0;
        FormattedSelectedSize = ByteSizeFormatter.Format(uniqueFiles.Sum(f => f.SizeBytes));
        StartBackupCommand.RaiseCanExecuteChanged();
    }

    public List<DiscoveredItem> GetSelectedItems(string? categoryName = null)
    {
        var source = string.IsNullOrWhiteSpace(categoryName)
            ? Categories.SelectMany(c => c.Items)
            : (FindCategory(categoryName)?.Items ?? Enumerable.Empty<BackupItemNodeViewModel>());

        return source
            .Where(i => i.IsChecked)
            .Select(i => i.Model)
            .ToList();
    }

    public bool CanBackupCategory(string categoryName)
    {
        if (_shell.IsBusy || string.IsNullOrWhiteSpace(DestinationPath))
        {
            return false;
        }

        var items = GetSelectedItems(categoryName);
        return items.Any(i => i.Files.Count > 0 || (IncludeRegistry && i.RegistryTargets.Count > 0));
    }

    private bool CanStartBackup() =>
        !_shell.IsBusy &&
        !string.IsNullOrWhiteSpace(DestinationPath) &&
        (SelectedFilesCount > 0 || SelectedRegistryCount > 0 || ExportInstalledApps);

    public async Task StartCategoryBackupAsync(string categoryName, string folderSlug)
    {
        var selectedItems = GetSelectedItems(categoryName);
        if (selectedItems.Count == 0 || string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        var isGaming = categoryName.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase);
        var sourceContext = isGaming ? null : SelectedDriveContext?.Context;

        string categoryDest;
        if (!isGaming && sourceContext is not null && (HasMultipleWindowsInstances || !sourceContext.IsActiveWindows))
        {
            var instanceFolder = WindowsInstallationDetector.BuildInstanceFolderName(sourceContext);
            categoryDest = Path.Combine(DestinationPath, folderSlug, instanceFolder);
        }
        else
        {
            categoryDest = Path.Combine(DestinationPath, folderSlug);
        }

        var label = sourceContext is not null ? $"{categoryName} ({sourceContext.DriveLabel})" : categoryName;
        await RunBackupInternalAsync(selectedItems, categoryDest, $"Backing up {label}", exportApps: false, sourceContext: sourceContext);
    }

    public async Task BackupAllWindowsInstancesForCategoryAsync(string categoryName, string folderSlug, bool combineAfter)
    {
        if (string.IsNullOrWhiteSpace(DestinationPath) || _detectedWindowsInstances.Count < 2)
        {
            return;
        }

        var winContexts = DriveContexts
            .Where(d => d.IsWindowsInstance)
            .Select(d => d.Context)
            .ToList();

        if (winContexts.Count < 2)
        {
            return;
        }

        // Fast upfront aggregate pre-flight check if all Windows instances are already scanned & cached
        var cachedPlans = new List<(SourceDriveContext Ctx, List<DiscoveredItem> Items)>();
        var allInstancesCached = true;
        foreach (var ctx in winContexts)
        {
            if (_contextCategoryCache.TryGetValue((ctx.ContextId, categoryName), out var cachedCat) && cachedCat.Items.Count > 0)
            {
                var checkedItems = cachedCat.Items.Where(i => i.IsChecked).Select(i => i.Model).ToList();
                var effectiveItems = checkedItems.Count > 0 ? checkedItems : cachedCat.Items.Select(i => i.Model).ToList();
                cachedPlans.Add((ctx, effectiveItems));
            }
            else
            {
                allInstancesCached = false;
                break;
            }
        }

        if (allInstancesCached && cachedPlans.Count > 0)
        {
            var upfrontSpaceCheck = CheckAggregateMultiWindowsDiskSpace(
                DestinationPath,
                folderSlug,
                cachedPlans,
                combineAfter,
                out var breakdownLines);

            if (!upfrontSpaceCheck.HasEnoughSpace)
            {
                var pickAnother = MessageBox.Show(
                    $"{upfrontSpaceCheck.SummaryMessage}\n\n" +
                    $"Breakdown:\n{string.Join("\n", breakdownLines)}\n\n" +
                    "WAOM blocked this backup before writing a single file so your drive does not fill up.\n\n" +
                    "Click Yes to pick a different Backup Folder, or No to cancel.",
                    "Not Enough Disk Space",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (pickAnother == MessageBoxResult.Yes)
                {
                    BrowseDestination();
                }
                return;
            }
        }

        var title = combineAfter
            ? $"Backing Up & Combining {categoryName} ({winContexts.Count} Windows Instances)"
            : $"Backing Up {categoryName} Across {winContexts.Count} Windows Instances";

        var instanceResults = new List<(string InstanceLabel, BackupSummary Summary)>();
        SnapshotMergeSummary? combinedSummary = null;

        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            title,
            $"Scanning & checking disk space across {winContexts.Count} Windows installations...",
            async token =>
        {
            // PHASE 1: Gather/scan ALL Windows instances first (0 bytes written to disk yet)
            var preparedInstances = new List<(SourceDriveContext Ctx, List<DiscoveredItem> Items)>();

            foreach (var ctx in winContexts)
            {
                token.ThrowIfCancellationRequested();

                if (_contextCategoryCache.TryGetValue((ctx.ContextId, categoryName), out var cachedCat) && cachedCat.Items.Count > 0)
                {
                    var checkedItems = cachedCat.Items.Where(i => i.IsChecked).Select(i => i.Model).ToList();
                    var effectiveItems = checkedItems.Count > 0 ? checkedItems : cachedCat.Items.Select(i => i.Model).ToList();
                    preparedInstances.Add((ctx, effectiveItems));
                    continue;
                }

                _shell.SetStatusPhase("Multi-Windows Scan", $"Scanning {categoryName} on {ctx.DriveLabel}...");

                var scanOptions = new ScanOptions(
                    ExcludeCaches: ExcludeCaches,
                    IncludeRegistry: IncludeRegistry && ctx.IsActiveWindows,
                    FilterCategory: categoryName,
                    TargetDriveContext: ctx,
                    ScopedCustomPaths: _scopedCustomPaths,
                    SelectedGameDrives: [ctx.DriveRoot]);

                var scanResult = await _scanner.ScanSystemAsync(
                    scanOptions,
                    new Progress<string>(s => _shell.SetStatusPhase($"Scanning {ctx.DriveLabel}", s)),
                    token);

                var cat = scanResult.Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));
                if (cat is null || cat.Items.Count == 0)
                {
                    _shell.AppendLog(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Info,
                        "MultiWindows",
                        $"No {categoryName} items found on {ctx.DriveLabel}; skipping."));
                    continue;
                }

                _shell.RunOnUiThread(() =>
                {
                    var nodeVm = new BackupCategoryNodeViewModel(cat, OnAnySelectionChanged);
                    nodeVm.ApplyFilter(SearchText);
                    _contextCategoryCache[(ctx.ContextId, categoryName)] = nodeVm;
                });

                preparedInstances.Add((ctx, cat.Items.ToList()));
            }

            if (preparedInstances.Count == 0)
            {
                return null;
            }

            // PHASE 2: Validate path overlaps AND total aggregate disk space across ALL instances (+ Combined) BEFORE writing a single byte!
            var normBaseDest = PathTokenizer.NormalizePath(DestinationPath);
            var baseIsDriveRoot = IsDriveRootPath(normBaseDest);
            foreach (var (ctx, items) in preparedInstances)
            {
                var instanceFolder = WindowsInstallationDetector.BuildInstanceFolderName(ctx);
                var instanceDest = Path.Combine(DestinationPath, folderSlug, instanceFolder);
                var normInstDest = PathTokenizer.NormalizePath(instanceDest);
                var allItemFiles = items.SelectMany(i => i.Files).ToList();
                if (HasBidirectionalPathOverlap(allItemFiles, normInstDest) ||
                    (!baseIsDriveRoot && !string.IsNullOrWhiteSpace(normBaseDest) && HasBidirectionalPathOverlap(allItemFiles, normBaseDest)))
                {
                    throw new IOException(
                        $"Backup aborted before writing: destination '{DestinationPath}' overlaps one of the selected source folders on {ctx.DriveLabel}. Choose a separate backup drive/folder.");
                }
            }

            var aggregateSpaceCheck = CheckAggregateMultiWindowsDiskSpace(
                DestinationPath,
                folderSlug,
                preparedInstances,
                combineAfter && preparedInstances.Count >= 2,
                out var phase2Breakdown);

            if (!aggregateSpaceCheck.HasEnoughSpace)
            {
                throw new IOException(
                    $"Pre-flight disk space check failed (0 bytes written):\n{aggregateSpaceCheck.SummaryMessage}\n\nBreakdown:\n{string.Join("\n", phase2Breakdown)}");
            }

            // PHASE 3: Execute per-instance backups (now guaranteed to have enough space for all instances + combine)
            var createdSnapshotDirs = new List<string>();
            foreach (var (ctx, items) in preparedInstances)
            {
                token.ThrowIfCancellationRequested();
                var instanceFolder = WindowsInstallationDetector.BuildInstanceFolderName(ctx);
                var instanceDest = Path.Combine(DestinationPath, folderSlug, instanceFolder);

                var backupOptions = new BackupOptions(
                    DestinationPath: instanceDest,
                    SnapshotMode: SelectedSnapshotMode.Mode,
                    Compression: UseZstdCompression ? CompressionKind.Zstd : CompressionKind.None,
                    IncludeRegistry: IncludeRegistry && ctx.IsActiveWindows,
                    ExportInstalledApps: false,
                    VerifyIntegrityAfterBackup: VerifyIntegrity,
                    SourceContext: ctx,
                    DuplicateDestinationPolicy: SelectedCombinePolicy.Policy);

                var engine = new BackupEngine(new PathTokenizer(ctx.EffectiveTokens));
                var summary = await engine.RunBackupAsync(
                    items,
                    backupOptions,
                    _shell.CreateProgressReporter(),
                    token);

                instanceResults.Add((ctx.DriveLabel, summary));
                createdSnapshotDirs.Add(summary.SnapshotDirectory);
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "MultiWindows",
                    $"Backed up {categoryName} from {ctx.DriveLabel}: {summary.TotalFilesBackedUp:N0} files -> {summary.SnapshotDirectory}",
                    summary.SnapshotDirectory));
            }

            if (combineAfter && createdSnapshotDirs.Count >= 2)
            {
                var combinedOut = Path.Combine(DestinationPath, folderSlug, "Combined");
                var estCombineBytes = instanceResults.Sum(r => r.Summary.TotalWrittenArchiveBytes > 0 ? r.Summary.TotalWrittenArchiveBytes : r.Summary.TotalUncompressedBytes);
                var combineSpace = DiskSpacePreflightService.CheckDestinationSpace(combinedOut, estCombineBytes);
                if (!combineSpace.HasEnoughSpace)
                {
                    throw new IOException(
                        $"Per-instance backups succeeded, but pre-flight disk space check failed before combining into '{combinedOut}':\n{combineSpace.SummaryMessage}");
                }
                combinedSummary = await BackupManagerService.MergeSnapshotsAsync(
                    new SnapshotMergeOptions(
                        SourceSnapshotDirectories: createdSnapshotDirs,
                        OutputSnapshotDirectory: combinedOut,
                        UseZstdCompression: UseZstdCompression,
                        DeleteSourceSnapshotsAfterMerge: false,
                        DuplicatePolicy: SelectedCombinePolicy.Policy,
                        FilterCategories: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { categoryName }),
                    new Progress<string>(msg => _shell.SetStatusPhase($"Combining {categoryName}", msg)),
                    token,
                    _shell.CreateProgressReporter());

                var capturedMerge = combinedSummary;
                _shell.RunOnUiThread(() =>
                {
                    _shell.Restore.SnapshotPath = capturedMerge.OutputSnapshotDirectory;
                    var conflictNote = capturedMerge.RenamedConflictsKept > 0
                        ? $", {capturedMerge.RenamedConflictsKept} differing duplicate(s) kept with source tag"
                        : string.Empty;
                    _shell.AppendLog(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Success,
                        "Combine",
                        $"Combined {capturedMerge.InputSnapshotsMerged} {categoryName} backups into '{capturedMerge.OutputSnapshotDirectory}': " +
                        $"{capturedMerge.TotalUniqueFilesKept:N0} files ({ByteSizeFormatter.Format(capturedMerge.TotalUncompressedBytes)}), " +
                        $"{capturedMerge.DuplicateFilesDeduplicated:N0} deduplicated{conflictNote}.",
                        capturedMerge.OutputSnapshotDirectory));
                });
            }

            _shell.RunOnUiThread(() =>
            {
                SyncNonGamingCategoriesFromActiveContext();
                RefreshDriveTabBadges(categoryName);
                _shell.RefreshSidebarBadges();
                NotifyActiveDriveContextVisualsChanged();
            });

            return instanceResults.Count > 0
                ? OperationReportFactory.FromMultiWindowsBackup(categoryName, instanceResults, combinedSummary, VerifyIntegrity)
                : null;
        });
    }

    public async Task CombineCategoryInstanceBackupsAsync(string categoryName, string folderSlug)
    {
        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        var categoryRoot = Path.Combine(DestinationPath, folderSlug);
        var combinedOut = Path.Combine(categoryRoot, "Combined");
        var discovered = await Task.Run(() => BackupManagerService.DiscoverSnapshots(categoryRoot, maxDepth: 2)
            .Where(s => !PathTokenizer.NormalizePath(s.SnapshotDirectory)
                .Equals(PathTokenizer.NormalizePath(combinedOut), StringComparison.OrdinalIgnoreCase))
            .ToList());

        if (discovered.Count < 2)
        {
            MessageBox.Show(
                $"Found {discovered.Count} per-instance backup(s) under:\n{categoryRoot}\n\n" +
                $"Click 'Backup Each Windows' first (or click 'Backup & Combine into 1') to create separate backups for each Windows SSD and combine them.",
                "Need 2+ Instance Backups to Combine",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var estCombineBytes = discovered.Sum(d => d.TotalUncompressedBytes);
        var combineSpaceCheck = DiskSpacePreflightService.CheckDestinationSpace(combinedOut, estCombineBytes);
        if (!combineSpaceCheck.HasEnoughSpace)
        {
            MessageBox.Show(
                $"{combineSpaceCheck.SummaryMessage}\n\nPlease free up space or change your Backup Folder to a drive with more free space before combining.",
                "Not Enough Disk Space",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"Combine {discovered.Count} {categoryName} backup(s) into a single unified backup?\n\n" +
            $"Sources:\n• " + string.Join("\n• ", discovered.Select(d => $"{d.SourceMachineSummary} ({d.FileCount:N0} files)")) +
            $"\n\nOutput:\n{combinedOut}\n\n" +
            $"Duplicate Policy: {SelectedCombinePolicy.Label}\n" +
            "• Existing per-instance backups will remain untouched.",
            $"Combine {categoryName} Backups",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            $"Combining {categoryName} Backups",
            $"Merging {discovered.Count} {categoryName} snapshots into '{combinedOut}'...",
            async token =>
        {
            var mergeSummary = await BackupManagerService.MergeSnapshotsAsync(
                new SnapshotMergeOptions(
                    SourceSnapshotDirectories: discovered.Select(d => d.SnapshotDirectory).ToList(),
                    OutputSnapshotDirectory: combinedOut,
                    UseZstdCompression: UseZstdCompression,
                    DeleteSourceSnapshotsAfterMerge: false,
                    DuplicatePolicy: SelectedCombinePolicy.Policy,
                    FilterCategories: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { categoryName }),
                new Progress<string>(msg => _shell.SetStatusPhase($"Combining {categoryName}", msg)),
                token,
                _shell.CreateProgressReporter());

            _shell.RunOnUiThread(() =>
            {
                _shell.Restore.SnapshotPath = mergeSummary.OutputSnapshotDirectory;
                var conflictNote = mergeSummary.RenamedConflictsKept > 0
                    ? $", {mergeSummary.RenamedConflictsKept} differing conflict(s) preserved with source tag"
                    : string.Empty;
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Combine",
                    $"Combined {mergeSummary.InputSnapshotsMerged} {categoryName} backups into '{mergeSummary.OutputSnapshotDirectory}': " +
                    $"{mergeSummary.TotalUniqueFilesKept:N0} files ({ByteSizeFormatter.Format(mergeSummary.TotalUncompressedBytes)}), " +
                    $"{mergeSummary.DuplicateFilesDeduplicated:N0} deduplicated{conflictNote}.",
                    mergeSummary.OutputSnapshotDirectory));
            });

            return OperationReportFactory.FromMergeSummary(
                $"{categoryName} (Multi-Windows Combine)",
                mergeSummary);
        });
    }

    private async Task StartBackupAsync()
    {
        var selectedItems = GetSelectedItems();
        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        var activeWinContext = DriveContexts.FirstOrDefault(d => d.IsActiveWindows)?.Context;
        await RunBackupInternalAsync(selectedItems, DestinationPath, "Running Full Backup", exportApps: ExportInstalledApps, sourceContext: activeWinContext);
    }

    private async Task RunBackupInternalAsync(
        List<DiscoveredItem> selectedItems,
        string targetDestination,
        string operationTitle,
        bool exportApps,
        SourceDriveContext? sourceContext = null)
    {
        var normalizedDest = PathTokenizer.NormalizePath(targetDestination);
        var normalizedBaseDest = PathTokenizer.NormalizePath(DestinationPath);
        var baseIsDriveRoot = IsDriveRootPath(normalizedBaseDest);
        var uniqueSourceFiles = selectedItems
            .SelectMany(i => i.Files)
            .GroupBy(f => f.SourceAbsolutePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (HasBidirectionalPathOverlap(uniqueSourceFiles, normalizedDest) ||
            (!baseIsDriveRoot && !string.IsNullOrWhiteSpace(normalizedBaseDest) && HasBidirectionalPathOverlap(uniqueSourceFiles, normalizedBaseDest)))
        {
            MessageBox.Show(
                $"The chosen backup destination ('{DestinationPath}') overlaps (is inside or contains) one of the selected source folders. Please pick an external drive or separate backup directory.",
                "Invalid Backup Destination",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var requiredBytes = uniqueSourceFiles.Sum(f => f.SizeBytes);
        var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(
            targetDestination,
            requiredBytes,
            uniqueSourceFiles.Select(f => f.SizeBytes));

        if (!spaceCheck.HasEnoughSpace)
        {
            var pickAnother = MessageBox.Show(
                $"{spaceCheck.SummaryMessage}\n\n" +
                "WAOM blocked this backup before writing so your drive does not fill up.\n\n" +
                "Click Yes to pick a different Backup Folder, or No to cancel.",
                "Not Enough Disk Space",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (pickAnother == MessageBoxResult.Yes)
            {
                BrowseDestination();
            }
            return;
        }

        var options = new BackupOptions(
            DestinationPath: targetDestination,
            SnapshotMode: SelectedSnapshotMode.Mode,
            Compression: UseZstdCompression ? CompressionKind.Zstd : CompressionKind.None,
            IncludeRegistry: IncludeRegistry && (sourceContext?.IsActiveWindows ?? true),
            ExportInstalledApps: exportApps && (sourceContext?.IsActiveWindows ?? true),
            VerifyIntegrityAfterBackup: VerifyIntegrity,
            SourceContext: sourceContext,
            DuplicateDestinationPolicy: SelectedCombinePolicy.Policy);

        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            operationTitle,
            $"Destination: {targetDestination}",
            async token =>
        {
            var engine = sourceContext is not null
                ? new BackupEngine(new PathTokenizer(sourceContext.EffectiveTokens))
                : _backupEngine;

            var summary = await engine.RunBackupAsync(
                selectedItems,
                options,
                _shell.CreateProgressReporter(),
                token);

            _shell.RunOnUiThread(() =>
            {
                _shell.Restore.SnapshotPath = summary.SnapshotDirectory;
            });

            return OperationReportFactory.FromBackupSummary(
                operationTitle,
                summary,
                VerifyIntegrity);
        });
    }

    private void SyncNonGamingCategoriesFromActiveContext()
    {
        if (SelectedDriveContext is null)
        {
            return;
        }

        foreach (var catName in new[] { CategoryMapper.Software, CategoryMapper.Downloads, CategoryMapper.Profile, CategoryMapper.UserData })
        {
            _contextCategoryCache.TryGetValue((SelectedDriveContext.ContextId, catName), out var cached);
            UpsertCategoryInCollection(catName, cached);
        }

        OnAnySelectionChanged();
        _shell.RefreshSidebarBadges();
    }

    private void UpsertCategoryInCollection(string categoryName, BackupCategoryNodeViewModel? newVm)
    {
        var existing = Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var idx = Categories.IndexOf(existing);
            Categories.RemoveAt(idx);
            if (newVm is not null)
            {
                Categories.Insert(idx, newVm);
            }
        }
        else if (newVm is not null)
        {
            Categories.Add(newVm);
        }
    }

    private void NotifyActiveDriveContextVisualsChanged()
    {
        UseExplorerFolderAsTargetCommand?.RaiseCanExecuteChanged();
        OpenActiveSourceInExplorerCommand?.RaiseCanExecuteChanged();
        PointMissingFolderCommand?.RaiseCanExecuteChanged();
        if (_shell.SelectedSection is not null)
        {
            _shell.RefreshActiveCategoryCommands();
        }
    }

    private static MissingFolderPrompt? ProbeMissingFolderForContext(SourceDriveContext context, string categoryName)
    {
        var tokenizer = new PathTokenizer(context.EffectiveTokens);
        if (categoryName.Equals(CategoryMapper.Downloads, StringComparison.OrdinalIgnoreCase))
        {
            if (tokenizer.TryDetokenize("%DOWNLOADS%", out var dl) && Directory.Exists(dl))
            {
                return null;
            }

            var checkedSummary = context.Kind == DriveContextKind.DataDrive
                ? $"Checked {context.DriveRoot}Downloads and {context.DriveRoot}Users\\*\\Downloads."
                : $"Expected Downloads folder not found on {context.DriveLabel}.";

            return new MissingFolderPrompt(
                Category: CategoryMapper.Downloads,
                TokenName: "%DOWNLOADS%",
                DisplayName: "Downloads",
                DriveRoot: context.DriveRoot,
                CheckedPathsSummary: checkedSummary);
        }

        if (categoryName.Equals(CategoryMapper.Profile, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var tok in new[] { "%DOCUMENTS%", "%DESKTOP%", "%PICTURES%", "%VIDEOS%", "%SAVEDGAMES%" })
            {
                if (tokenizer.TryDetokenize(tok, out var path) && Directory.Exists(path))
                {
                    return null;
                }
            }

            return new MissingFolderPrompt(
                Category: CategoryMapper.Profile,
                TokenName: "%DOCUMENTS%",
                DisplayName: "Documents / Profile Folder",
                DriveRoot: context.DriveRoot,
                CheckedPathsSummary: $"No standard Documents, Desktop, Pictures, Videos, or Saved Games folders found on {context.DriveRoot}.");
        }

        if (categoryName.Equals(CategoryMapper.Software, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var tok in new[] { "%APPDATA%", "%LOCALAPPDATA%", "%LOCALLOW%" })
            {
                if (tokenizer.TryDetokenize(tok, out var path) && Directory.Exists(path))
                {
                    return null;
                }
            }

            return new MissingFolderPrompt(
                Category: CategoryMapper.Software,
                TokenName: "%APPDATA%",
                DisplayName: "AppData / Software Configs",
                DriveRoot: context.DriveRoot,
                CheckedPathsSummary: $"No Windows AppData folder found on {context.DriveRoot}. Point to a portable apps or AppData folder if stored on this disk.");
        }

        return null;
    }

    private static string ResolvePrimaryTokenForCategory(string categoryName) =>
        CategoryMapper.Normalize(categoryName) switch
        {
            CategoryMapper.Downloads => "%DOWNLOADS%",
            CategoryMapper.Profile => "%DOCUMENTS%",
            CategoryMapper.Software => "%APPDATA%",
            _ => "%DOWNLOADS%"
        };

    private static string ResolveFriendlyFolderLabel(string categoryName) =>
        CategoryMapper.Normalize(categoryName) switch
        {
            CategoryMapper.Downloads => "Downloads",
            CategoryMapper.Profile => "Documents / Profile",
            CategoryMapper.Software => "AppData / Software Configs",
            _ => categoryName
        };

    private void LoadPersistedDriveOverrides()
    {
        try
        {
            var cfg = AppSettingsService.Load();
            if (cfg.DriveTokenOverrides is not null)
            {
                foreach (var (ctxId, map) in cfg.DriveTokenOverrides)
                {
                    if (map is not null)
                    {
                        _driveTokenOverrides[ctxId] = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
        }
        catch
        {
            // Ignore settings read errors
        }
    }

    private void SavePersistedDriveOverrides()
    {
        try
        {
            var cfg = AppSettingsService.Load();
            var copy = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ctxId, map) in _driveTokenOverrides)
            {
                copy[ctxId] = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            }
            AppSettingsService.Save(cfg with { DriveTokenOverrides = copy });
        }
        catch
        {
            // Ignore settings write errors
        }
    }

    private static DiskSpaceCheckResult CheckAggregateMultiWindowsDiskSpace(
        string destinationPath,
        string folderSlug,
        IReadOnlyList<(SourceDriveContext Ctx, List<DiscoveredItem> Items)> instancePlans,
        bool includeCombinedCopy,
        out List<string> breakdownLines)
    {
        var parts = new List<SpaceRequirementPart>(instancePlans.Count);
        var allFileSizes = new List<long>();

        foreach (var (ctx, items) in instancePlans)
        {
            var uniqueFiles = items
                .SelectMany(i => i.Files)
                .GroupBy(f => f.SourceAbsolutePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            long instanceBytes = 0;
            foreach (var f in uniqueFiles)
            {
                instanceBytes += Math.Max(0L, f.SizeBytes);
                allFileSizes.Add(f.SizeBytes);
            }

            parts.Add(new SpaceRequirementPart(ctx.DriveLabel, instanceBytes, uniqueFiles.Count));
        }

        var probeTarget = Path.Combine(destinationPath, folderSlug);
        return DiskSpacePreflightService.CheckAggregateDestinationSpace(
            probeTarget,
            parts,
            includeCombinedCopy,
            out breakdownLines,
            allFileSizes);
    }

    private static bool IsDriveRootPath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        try
        {
            var root = Path.GetPathRoot(normalizedPath)?.TrimEnd('\\');
            var trimmed = normalizedPath.TrimEnd('\\');
            return !string.IsNullOrWhiteSpace(root) &&
                   string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasBidirectionalPathOverlap(IEnumerable<DiscoveredFileEntry> files, string normalizedDest)
    {
        var destPrefix = normalizedDest + Path.DirectorySeparatorChar;
        foreach (var f in files)
        {
            var src = f.SourceAbsolutePath;
            if (src.Equals(normalizedDest, StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var srcDir = Path.GetDirectoryName(src);
            if (!string.IsNullOrEmpty(srcDir) &&
                normalizedDest.StartsWith(srcDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string SuggestDefaultBackupDrivePath()
    {
        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var externalDrive = DriveInfo.GetDrives()
                .Where(d =>
                    d.IsReady &&
                    d.DriveType is DriveType.Removable or DriveType.Fixed &&
                    !string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d =>
                {
                    try { return d.AvailableFreeSpace; } catch { return 0L; }
                })
                .FirstOrDefault();

            if (externalDrive is not null)
            {
                return Path.Combine(externalDrive.Name, "WinStateBackups");
            }
        }
        catch
        {
            // Ignore drive enumeration error
        }

        return string.Empty;
    }
}
