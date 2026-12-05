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

    private readonly MainViewModel _shell;
    private readonly DiscoveryScanner _scanner = new();
    private readonly BackupEngine _backupEngine = new();
    private readonly List<string> _customPaths = [];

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
        _destinationPath = SuggestDefaultBackupDrivePath();

        Categories = [];
        AvailableDrives = [];
        RefreshAvailableDrives();

        ScanSystemCommand = new AsyncRelayCommand(ScanSystemAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        AddCustomFolderCommand = new AsyncRelayCommand(AddCustomFolderAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        BrowseDestinationCommand = new RelayCommand(BrowseDestination, () => !_shell.IsBusy);
        SelectAllCommand = new RelayCommand(() => SetAllChecked(true), () => Categories.Count > 0 && !_shell.IsBusy);
        ClearSelectionCommand = new RelayCommand(() => SetAllChecked(false), () => Categories.Count > 0 && !_shell.IsBusy);
        StartBackupCommand = new AsyncRelayCommand(StartBackupAsync, CanStartBackup, _shell.HandleUnhandledError);
        RefreshDrivesCommand = new RelayCommand(RefreshAvailableDrives, () => !_shell.IsBusy);
        UpdateLudusaviDbCommand = new AsyncRelayCommand(UpdateLudusaviDatabaseAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        RefreshLudusaviStatusText();
    }

    public ObservableCollection<BackupCategoryNodeViewModel> Categories { get; }
    public ObservableCollection<DriveSelectionOption> AvailableDrives { get; }

    public AsyncRelayCommand ScanSystemCommand { get; }
    public AsyncRelayCommand AddCustomFolderCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand StartBackupCommand { get; }
    public RelayCommand RefreshDrivesCommand { get; }
    public AsyncRelayCommand UpdateLudusaviDbCommand { get; }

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
                StartBackupCommand.RaiseCanExecuteChanged();
                _shell.RefreshActiveCategoryCommands();
            }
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

    public void RefreshAvailableDrives()
    {
        var previousSelected = AvailableDrives
            .Where(d => d.IsSelected)
            .Select(d => d.DriveRoot)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var drives = GameSaveDiscoveryService.GetAvailableFixedAndRemovableDrives();
        AvailableDrives.Clear();
        foreach (var drive in drives)
        {
            var defaultSelected = previousSelected.Count > 0
                ? previousSelected.Contains(drive)
                : true; // Select detected fixed/removable drives by default so C: and D: are immediately checked
            AvailableDrives.Add(new DriveSelectionOption(drive, defaultSelected));
        }
    }

    public IReadOnlyList<string> GetSelectedGameDrives() =>
        AvailableDrives
            .Where(d => d.IsSelected)
            .Select(d => d.DriveRoot)
            .ToList();

    public BackupCategoryNodeViewModel? FindCategory(string categoryName) =>
        Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));

    public void RefreshCommandStates()
    {
        ScanSystemCommand.RaiseCanExecuteChanged();
        AddCustomFolderCommand.RaiseCanExecuteChanged();
        BrowseDestinationCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        StartBackupCommand.RaiseCanExecuteChanged();
        RefreshDrivesCommand.RaiseCanExecuteChanged();
        UpdateLudusaviDbCommand.RaiseCanExecuteChanged();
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

        // Re-scan Game Saves automatically with the newly downloaded database
        await ScanSingleCategoryAsync(GameSaveDiscoveryService.GameSavesCategory);
    }

    public async Task PinPathDirectlyAsync(string targetPath, string? targetCategory)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
        {
            return;
        }

        if (!_customPaths.Contains(targetPath, StringComparer.OrdinalIgnoreCase))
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
        await _shell.ExecuteManagedOperationAsync("Scanning System State", async token =>
        {
            var options = new ScanOptions(
                ExcludeCaches: ExcludeCaches,
                IncludeRegistry: IncludeRegistry,
                CustomPaths: _customPaths,
                SelectedGameDrives: GetSelectedGameDrives());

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
                }

                OnAnySelectionChanged();
                ScanSummaryText =
                    $"Discovered {result.Categories.Count} categories • {result.TotalFiles:N0} files ({ByteSizeFormatter.Format(result.TotalBytes)}) • {result.TotalRegistryKeys} HKCU registry keys.";

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Scanner",
                    ScanSummaryText));
                _shell.RefreshSidebarBadges();
                RefreshCommandStates();
            });
        });
    }

    public async Task ScanSingleCategoryAsync(string categoryName)
    {
        await _shell.ExecuteManagedOperationAsync($"Scanning {categoryName}", async token =>
        {
            var options = new ScanOptions(
                ExcludeCaches: ExcludeCaches,
                IncludeRegistry: IncludeRegistry,
                CustomPaths: _customPaths,
                SelectedGameDrives: GetSelectedGameDrives(),
                FilterCategory: categoryName);

            var progress = new Progress<string>(status =>
            {
                _shell.SetStatusPhase($"Scanning {categoryName}", status);
            });

            var result = await _scanner.ScanSystemAsync(options, progress, token);

            _shell.RunOnUiThread(() =>
            {
                var existing = FindCategory(categoryName);
                var scannedCat = result.Categories.FirstOrDefault(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    var idx = Categories.IndexOf(existing);
                    Categories.RemoveAt(idx);
                    if (scannedCat is not null)
                    {
                        var vm = new BackupCategoryNodeViewModel(scannedCat, OnAnySelectionChanged);
                        vm.ApplyFilter(SearchText);
                        Categories.Insert(idx, vm);
                    }
                }
                else if (scannedCat is not null)
                {
                    var vm = new BackupCategoryNodeViewModel(scannedCat, OnAnySelectionChanged);
                    vm.ApplyFilter(SearchText);
                    Categories.Add(vm);
                }

                OnAnySelectionChanged();
                var itemCount = scannedCat?.Items.Count ?? 0;
                var fileCount = scannedCat?.TotalFiles ?? 0;
                var totalBytes = scannedCat?.TotalBytes ?? 0;
                ScanSummaryText =
                    $"{categoryName}: found {itemCount} item(s) • {fileCount:N0} files ({ByteSizeFormatter.Format(totalBytes)}).";

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Scanner",
                    ScanSummaryText));
                _shell.RefreshSidebarBadges();
                RefreshCommandStates();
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

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        if (!_customPaths.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _customPaths.Add(dialog.FolderName);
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

    private Task AddCustomFolderAsync() => AddCustomFolderForCategoryAsync(null);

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
        }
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

        var categoryDest = Path.Combine(DestinationPath, folderSlug);
        await RunBackupInternalAsync(selectedItems, categoryDest, $"Backing up {categoryName}", exportApps: false);
    }

    private async Task StartBackupAsync()
    {
        var selectedItems = GetSelectedItems();
        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        await RunBackupInternalAsync(selectedItems, DestinationPath, "Running Full Backup", exportApps: ExportInstalledApps);
    }

    private async Task RunBackupInternalAsync(
        List<DiscoveredItem> selectedItems,
        string targetDestination,
        string operationTitle,
        bool exportApps)
    {
        var normalizedDest = PathTokenizer.NormalizePath(targetDestination);
        if (selectedItems.SelectMany(i => i.Files).Any(f =>
                f.SourceAbsolutePath.StartsWith(normalizedDest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(
                "The chosen backup destination is inside one of the selected source folders. Please pick an external drive or separate backup directory.",
                "Invalid Backup Destination",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var options = new BackupOptions(
            DestinationPath: targetDestination,
            SnapshotMode: SelectedSnapshotMode.Mode,
            Compression: UseZstdCompression ? CompressionKind.Zstd : CompressionKind.None,
            IncludeRegistry: IncludeRegistry,
            ExportInstalledApps: exportApps,
            VerifyIntegrityAfterBackup: VerifyIntegrity);

        await _shell.ExecuteManagedOperationAsync(operationTitle, async token =>
        {
            var summary = await _backupEngine.RunBackupAsync(
                selectedItems,
                options,
                _shell.CreateProgressReporter(),
                token);

            _shell.RunOnUiThread(() =>
            {
                _shell.Restore.SnapshotPath = summary.SnapshotDirectory;
            });
        });
    }

    private static string SuggestDefaultBackupDrivePath()
    {
        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var externalDrive = DriveInfo.GetDrives()
                .FirstOrDefault(d =>
                    d.IsReady &&
                    d.DriveType is DriveType.Removable or DriveType.Fixed &&
                    !string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase));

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
