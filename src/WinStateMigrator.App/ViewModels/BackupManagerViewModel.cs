using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class ManagedSnapshotItemViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private bool _isSelected;

    public ManagedSnapshotItemViewModel(ManagedSnapshotInfo info, Action onChanged)
    {
        Info = info;
        _onChanged = onChanged;
    }

    public ManagedSnapshotInfo Info { get; }
    public string SnapshotId => Info.SnapshotId;
    public string SnapshotDirectory => Info.SnapshotDirectory;
    public string CreatedText => Info.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string SourceMachine => Info.SourceMachineSummary;
    public string CategoriesSummary => Info.CategoriesSummary;
    public string FileCountText => $"{Info.FileCount:N0} files";
    public string SizeText => ByteSizeFormatter.Format(Info.TotalUncompressedBytes);
    public string Compression => Info.Compression;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onChanged();
            }
        }
    }
}

public sealed class BackupManagerViewModel : ObservableObject
{
    public static IReadOnlyList<string> CategoryFilterOptions { get; } =
    [
        "All Categories",
        CategoryMapper.Gaming,
        CategoryMapper.Software,
        CategoryMapper.Downloads,
        CategoryMapper.Documents,
        CategoryMapper.Desktop,
        CategoryMapper.Pictures,
        CategoryMapper.Videos
    ];

    private readonly MainViewModel _shell;
    private string _backupRootPath;
    private string _mergeOutputPath;
    private bool _deleteOldAfterMerge = false;
    private bool _useZstdOnMerge = true;
    private CombinePolicyOption _selectedMergePolicy;
    private string _selectedCategoryFilter = "All Categories";
    private string _statusText = "Scan your backup folder to view, verify, merge (keep latest or keep both), or clean up snapshots.";
    private ManagedSnapshotItemViewModel? _focusedSnapshot;

    public BackupManagerViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedMergePolicy = BackupViewModel.CombinePolicyOptions[0];
        Snapshots = [];
        _backupRootPath = shell.Backup.DestinationPath;
        _mergeOutputPath = string.IsNullOrWhiteSpace(_backupRootPath)
            ? string.Empty
            : Path.Combine(_backupRootPath, "UnifiedBackup");

        BrowseBackupRootCommand = new RelayCommand(BrowseBackupRoot, () => !_shell.IsBusy);
        ScanBackupsCommand = new AsyncRelayCommand(ScanBackupsAsync, () => !_shell.IsBusy && !string.IsNullOrWhiteSpace(BackupRootPath), _shell.HandleUnhandledError);
        BrowseMergeOutputCommand = new RelayCommand(BrowseMergeOutput, () => !_shell.IsBusy);
        MergeSelectedCommand = new AsyncRelayCommand(MergeSelectedAsync, CanMergeSelected, _shell.HandleUnhandledError);
        VerifyFocusedCommand = new AsyncRelayCommand(VerifyFocusedAsync, () => !_shell.IsBusy && FocusedSnapshot is not null, _shell.HandleUnhandledError);
        LoadFocusedIntoRestoreCommand = new AsyncRelayCommand(LoadFocusedIntoRestoreAsync, () => !_shell.IsBusy && FocusedSnapshot is not null, _shell.HandleUnhandledError);
        InspectFocusedInExplorerCommand = new RelayCommand(InspectFocusedInExplorer, () => FocusedSnapshot is not null);
        DeleteSelectedSnapshotsCommand = new AsyncRelayCommand(DeleteSelectedSnapshotsAsync, () => !_shell.IsBusy && Snapshots.Any(s => s.IsSelected), _shell.HandleUnhandledError);
    }

    public ObservableCollection<ManagedSnapshotItemViewModel> Snapshots { get; }

    public RelayCommand BrowseBackupRootCommand { get; }
    public AsyncRelayCommand ScanBackupsCommand { get; }
    public RelayCommand BrowseMergeOutputCommand { get; }
    public AsyncRelayCommand MergeSelectedCommand { get; }
    public AsyncRelayCommand VerifyFocusedCommand { get; }
    public AsyncRelayCommand LoadFocusedIntoRestoreCommand { get; }
    public RelayCommand InspectFocusedInExplorerCommand { get; }
    public AsyncRelayCommand DeleteSelectedSnapshotsCommand { get; }

    public string BackupRootPath
    {
        get => _backupRootPath;
        set
        {
            if (SetProperty(ref _backupRootPath, value))
            {
                if (string.IsNullOrWhiteSpace(MergeOutputPath) && !string.IsNullOrWhiteSpace(value))
                {
                    MergeOutputPath = Path.Combine(value, "UnifiedBackup");
                }
                ScanBackupsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string MergeOutputPath
    {
        get => _mergeOutputPath;
        set
        {
            if (SetProperty(ref _mergeOutputPath, value))
            {
                MergeSelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool DeleteOldAfterMerge
    {
        get => _deleteOldAfterMerge;
        set => SetProperty(ref _deleteOldAfterMerge, value);
    }

    public bool UseZstdOnMerge
    {
        get => _useZstdOnMerge;
        set => SetProperty(ref _useZstdOnMerge, value);
    }

    public CombinePolicyOption SelectedMergePolicy
    {
        get => _selectedMergePolicy;
        set => SetProperty(ref _selectedMergePolicy, value);
    }

    public string SelectedCategoryFilter
    {
        get => _selectedCategoryFilter;
        set => SetProperty(ref _selectedCategoryFilter, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ManagedSnapshotItemViewModel? FocusedSnapshot
    {
        get => _focusedSnapshot;
        set
        {
            if (SetProperty(ref _focusedSnapshot, value))
            {
                VerifyFocusedCommand.RaiseCanExecuteChanged();
                LoadFocusedIntoRestoreCommand.RaiseCanExecuteChanged();
                InspectFocusedInExplorerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public void RefreshCommandStates()
    {
        BrowseBackupRootCommand.RaiseCanExecuteChanged();
        ScanBackupsCommand.RaiseCanExecuteChanged();
        BrowseMergeOutputCommand.RaiseCanExecuteChanged();
        MergeSelectedCommand.RaiseCanExecuteChanged();
        VerifyFocusedCommand.RaiseCanExecuteChanged();
        LoadFocusedIntoRestoreCommand.RaiseCanExecuteChanged();
        InspectFocusedInExplorerCommand.RaiseCanExecuteChanged();
        DeleteSelectedSnapshotsCommand.RaiseCanExecuteChanged();
    }

    private bool CanMergeSelected() =>
        !_shell.IsBusy &&
        !string.IsNullOrWhiteSpace(MergeOutputPath) &&
        Snapshots.Count(s => s.IsSelected) >= 2;

    private void BrowseBackupRoot()
    {
        var dlg = new OpenFolderDialog { Title = "Select Root Folder Containing Your WinState Backups" };
        if (!string.IsNullOrWhiteSpace(BackupRootPath) && Directory.Exists(BackupRootPath))
        {
            dlg.InitialDirectory = BackupRootPath;
        }

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            BackupRootPath = dlg.FolderName;
            _ = ScanBackupsAsync();
        }
    }

    private void BrowseMergeOutput()
    {
        var dlg = new OpenFolderDialog { Title = "Choose Output Folder for the Single Merged Backup" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            MergeOutputPath = dlg.FolderName;
        }
    }

    public async Task ScanBackupsAsync()
    {
        if (string.IsNullOrWhiteSpace(BackupRootPath))
        {
            return;
        }

        await _shell.ExecuteManagedOperationAsync("Scanning Backup Snapshots", async _ =>
        {
            var found = await Task.Run(() => BackupManagerService.DiscoverSnapshots(BackupRootPath));
            _shell.RunOnUiThread(() =>
            {
                Snapshots.Clear();
                foreach (var s in found)
                {
                    Snapshots.Add(new ManagedSnapshotItemViewModel(s, RefreshCommandStates));
                }

                StatusText = found.Count > 0
                    ? $"Found {found.Count} backup snapshot(s) ({ByteSizeFormatter.Format(found.Sum(f => f.TotalUncompressedBytes))} total). Check 2+ snapshots to merge them into 1 copy keeping only the latest files."
                    : $"No manifest.json backup snapshots found under '{BackupRootPath}'.";
                RefreshCommandStates();
            });
        });
    }

    private async Task MergeSelectedAsync()
    {
        var selected = Snapshots.Where(s => s.IsSelected).ToList();
        if (selected.Count < 2 || string.IsNullOrWhiteSpace(MergeOutputPath))
        {
            return;
        }

        var estCombineBytes = selected.Sum(s => s.Info.TotalUncompressedBytes);
        var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(MergeOutputPath, estCombineBytes);
        if (!spaceCheck.HasEnoughSpace)
        {
            MessageBox.Show(
                $"{spaceCheck.SummaryMessage}\n\nChoose a Merged Output Folder on a drive with enough free space.",
                "Not Enough Disk Space",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var filterSet = !string.IsNullOrWhiteSpace(SelectedCategoryFilter) &&
                        !SelectedCategoryFilter.Equals("All Categories", StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SelectedCategoryFilter }
            : null;

        var categoryNote = filterSet is not null
            ? $"• Category filter: ONLY '{SelectedCategoryFilter}' files will be combined.\n"
            : "• All categories in the selected snapshots will be combined.\n";

        var confirm = MessageBox.Show(
            $"Combine {selected.Count} backup snapshots into a SINGLE unified backup at:\n{MergeOutputPath}?\n\n" +
            categoryNote +
            $"• Duplicate policy: {SelectedMergePolicy.Label}.\n" +
            "• SHA-256 integrity will be verified after combining.\n" +
            (DeleteOldAfterMerge ? "• Old merged source snapshots will be moved to the Recycle Bin after verification." : "• Old source snapshots will be kept untouched."),
            "Confirm Combine Snapshots",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var dirs = selected.Select(s => s.SnapshotDirectory).ToList();
        var label = filterSet is not null ? $"Backup Manager ({SelectedCategoryFilter})" : "Backup Manager";
        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            "Combining Snapshots",
            $"Merging {dirs.Count} snapshot(s) into '{MergeOutputPath}'...",
            async token =>
        {
            var progress = new Progress<string>(msg => _shell.SetStatusPhase("Combining Backups", msg));
            var summary = await BackupManagerService.MergeSnapshotsAsync(
                new SnapshotMergeOptions(
                    SourceSnapshotDirectories: dirs,
                    OutputSnapshotDirectory: MergeOutputPath,
                    UseZstdCompression: UseZstdOnMerge,
                    DeleteSourceSnapshotsAfterMerge: DeleteOldAfterMerge,
                    DuplicatePolicy: SelectedMergePolicy.Policy,
                    FilterCategories: filterSet),
                statusProgress: progress,
                cancellationToken: token,
                operationProgress: _shell.CreateProgressReporter());

            _shell.RunOnUiThread(() =>
            {
                var renamedNote = summary.RenamedConflictsKept > 0
                    ? $", {summary.RenamedConflictsKept:N0} differing conflict(s) kept with source tag"
                    : string.Empty;
                var msg = $"Combined {summary.InputSnapshotsMerged} snapshots into 1 unified backup: " +
                          $"{summary.TotalUniqueFilesKept:N0} files kept ({ByteSizeFormatter.Format(summary.TotalUncompressedBytes)}), " +
                          $"{summary.DuplicateFilesDeduplicated:N0} duplicate(s) deduplicated{renamedNote}" +
                          (summary.OldSnapshotsDeleted > 0 ? $", {summary.OldSnapshotsDeleted} old snapshot(s) sent to Recycle Bin." : ".");
                StatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "BackupManager", msg, summary.OutputSnapshotDirectory));
            });

            return OperationReportFactory.FromMergeSummary(label, summary);
        });

        await ScanBackupsAsync();
    }

    private async Task VerifyFocusedAsync()
    {
        if (FocusedSnapshot is null) return;
        var dir = FocusedSnapshot.SnapshotDirectory;

        await _shell.ExecuteManagedOperationWithLiveReportAsync(
            "Verifying Snapshot SHA-256",
            $"Checking archived checksums in '{dir}'...",
            async token =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var auditLog = new List<AuditLogEntry>();
            var (snapDir, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(dir, token);
            var reporter = _shell.CreateProgressReporter();
            var ok = await BackupEngine.VerifySnapshotAsync(
                snapDir,
                manifest,
                auditLog,
                token,
                onProgress: (verifiedCount, totalCount) =>
                {
                    reporter.Report(new OperationProgress(
                        Phase: "Verifying SHA-256 Integrity",
                        CurrentItem: $"{verifiedCount:N0} / {totalCount:N0} files verified",
                        ProcessedFiles: verifiedCount,
                        TotalFiles: totalCount,
                        ProcessedBytes: 0,
                        TotalBytes: 0,
                        ThroughputMegabytesPerSec: 0,
                        VssFilesRead: 0,
                        SkippedLockedFiles: 0));
                });
            sw.Stop();

            _shell.RunOnUiThread(() =>
            {
                var msg = ok
                    ? $"Integrity PASSED: All {manifest.Files.Count:N0} files in '{manifest.SnapshotId}' match their SHA-256 checksums."
                    : $"Integrity WARNING: One or more files in '{manifest.SnapshotId}' failed SHA-256 verification.";
                StatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, ok ? AuditSeverity.Success : AuditSeverity.Warning, "Verify", msg, snapDir));
            });

            return OperationReportFactory.FromVerification(
                manifest.SnapshotId,
                snapDir,
                manifest.Files.Count,
                ok,
                auditLog,
                sw.Elapsed);
        });
    }

    private async Task LoadFocusedIntoRestoreAsync()
    {
        if (FocusedSnapshot is null) return;
        _shell.Restore.SnapshotPath = FocusedSnapshot.SnapshotDirectory;
        await _shell.Restore.LoadSnapshotFromCurrentPathAsync();
        _shell.OpenDryRunPreviewInTools();
    }

    private void InspectFocusedInExplorer()
    {
        if (FocusedSnapshot is null) return;
        _shell.FileExplorer.InspectTokenizedOrAbsolutePath(FocusedSnapshot.SnapshotDirectory);
        _shell.SelectFileExplorerSection();
    }

    private async Task DeleteSelectedSnapshotsAsync()
    {
        var selected = Snapshots.Where(s => s.IsSelected).ToList();
        if (selected.Count == 0) return;

        var confirm = MessageBox.Show(
            $"Send {selected.Count} selected backup snapshot folder(s) to the Windows Recycle Bin?",
            "Delete Backup Snapshots",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        await _shell.ExecuteManagedOperationAsync("Deleting Snapshots", async _ =>
        {
            var deleted = 0;
            await Task.Run(() =>
            {
                foreach (var s in selected)
                {
                    if (AdvancedSearchService.TryDeleteToRecycleBin(s.SnapshotDirectory))
                    {
                        deleted++;
                    }
                }
            });

            _shell.RunOnUiThread(() =>
            {
                StatusText = $"Moved {deleted} snapshot folder(s) to the Recycle Bin.";
            });
        });

        await ScanBackupsAsync();
    }
}
