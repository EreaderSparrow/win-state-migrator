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
    private string _scanSummaryText = "Click 'Scan This PC' to discover user state, AppData configs, game saves, dotfiles & HKCU registry keys.";
    private int _selectedFilesCount;
    private int _selectedRegistryCount;
    private string _formattedSelectedSize = "0 B";

    public BackupViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedSnapshotMode = SnapshotModeOptions[0];
        _destinationPath = SuggestDefaultBackupDrivePath();

        Categories = [];

        ScanSystemCommand = new AsyncRelayCommand(ScanSystemAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        AddCustomFolderCommand = new AsyncRelayCommand(AddCustomFolderAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        BrowseDestinationCommand = new RelayCommand(BrowseDestination, () => !_shell.IsBusy);
        SelectAllCommand = new RelayCommand(() => SetAllChecked(true), () => Categories.Count > 0 && !_shell.IsBusy);
        ClearSelectionCommand = new RelayCommand(() => SetAllChecked(false), () => Categories.Count > 0 && !_shell.IsBusy);
        StartBackupCommand = new AsyncRelayCommand(StartBackupAsync, CanStartBackup, _shell.HandleUnhandledError);
    }

    public ObservableCollection<BackupCategoryNodeViewModel> Categories { get; }

    public AsyncRelayCommand ScanSystemCommand { get; }
    public AsyncRelayCommand AddCustomFolderCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand StartBackupCommand { get; }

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
        set => SetProperty(ref _includeRegistry, value);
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

    public void RefreshCommandStates()
    {
        ScanSystemCommand.RaiseCanExecuteChanged();
        AddCustomFolderCommand.RaiseCanExecuteChanged();
        BrowseDestinationCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        StartBackupCommand.RaiseCanExecuteChanged();
    }

    public async Task ScanSystemAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Scanning System State", async token =>
        {
            var options = new ScanOptions(
                ExcludeCaches: ExcludeCaches,
                IncludeRegistry: IncludeRegistry,
                CustomPaths: _customPaths);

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
                    var vm = new BackupCategoryNodeViewModel(cat, RecalculateSelectionMetrics);
                    vm.ApplyFilter(SearchText);
                    Categories.Add(vm);
                }

                RecalculateSelectionMetrics();
                ScanSummaryText =
                    $"Discovered {result.Categories.Count} categories • {result.TotalFiles:N0} files ({ByteSizeFormatter.Format(result.TotalBytes)}) • {result.TotalRegistryKeys} HKCU registry keys.";

                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Success,
                    "Scanner",
                    ScanSummaryText));
                RefreshCommandStates();
            });
        });
    }

    private async Task AddCustomFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Pin a Custom Folder to Backup (e.g., C:\\Games, D:\\Projects)"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        if (!_customPaths.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _customPaths.Add(dialog.FolderName);
        }

        await ScanSystemAsync();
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
        }
    }

    private void SetAllChecked(bool isChecked)
    {
        foreach (var cat in Categories)
        {
            cat.IsChecked = isChecked;
        }
        RecalculateSelectionMetrics();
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

    private List<DiscoveredItem> GetSelectedItems() =>
        Categories
            .SelectMany(c => c.Items)
            .Where(i => i.IsChecked)
            .Select(i => i.Model)
            .ToList();

    private bool CanStartBackup() =>
        !_shell.IsBusy &&
        !string.IsNullOrWhiteSpace(DestinationPath) &&
        (SelectedFilesCount > 0 || SelectedRegistryCount > 0 || ExportInstalledApps);

    private async Task StartBackupAsync()
    {
        var selectedItems = GetSelectedItems();
        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            return;
        }

        // Guard against accidentally backing up a folder into itself
        var normalizedDest = PathTokenizer.NormalizePath(DestinationPath);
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
            DestinationPath: DestinationPath,
            SnapshotMode: SelectedSnapshotMode.Mode,
            Compression: UseZstdCompression ? CompressionKind.Zstd : CompressionKind.None,
            IncludeRegistry: IncludeRegistry,
            ExportInstalledApps: ExportInstalledApps,
            VerifyIntegrityAfterBackup: VerifyIntegrity);

        await _shell.ExecuteManagedOperationAsync("Running Backup", async token =>
        {
            var summary = await _backupEngine.RunBackupAsync(
                selectedItems,
                options,
                _shell.CreateProgressReporter(),
                token);

            _shell.RunOnUiThread(() =>
            {
                if (string.IsNullOrWhiteSpace(_shell.Restore.SnapshotPath))
                {
                    _shell.Restore.SnapshotPath = summary.SnapshotDirectory;
                }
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
