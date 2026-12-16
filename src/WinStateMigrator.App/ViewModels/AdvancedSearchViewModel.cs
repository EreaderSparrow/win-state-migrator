using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class PresetToggleOption : ObservableObject
{
    private bool _isSelected;

    public PresetToggleOption(string name, bool isSelected = false)
    {
        Name = name;
        _isSelected = isSelected;
    }

    public string Name { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SearchResultItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected;

    public SearchResultItemViewModel(SearchMatch match, Action onSelectionChanged)
    {
        Match = match;
        _onSelectionChanged = onSelectionChanged;
    }

    public SearchMatch Match { get; }
    public string Name => Match.Name;
    public string FullPath => Match.FullPath;
    public string DirectoryPath => Match.DirectoryPath;
    public string DriveRoot => Match.DriveRoot;
    public string Extension => Match.IsDirectory
        ? "DIR"
        : string.IsNullOrEmpty(Match.Extension) ? "—" : Match.Extension.TrimStart('.').ToUpperInvariant();
    public long SizeBytes => Match.SizeBytes;
    public string SizeText => Match.IsDirectory ? "<DIR>" : ByteSizeFormatter.Format(Match.SizeBytes);
    public DateTimeOffset LastWriteUtc => Match.LastWriteUtc;
    public string ModifiedText => Match.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }

    internal void SetSelectedSilent(bool value)
    {
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }
}

public sealed class AdvancedSearchViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<string> SizeUnits { get; } = ["B", "KB", "MB", "GB"];
    public static IReadOnlyList<string> DatePresets { get; } =
    [
        "Any time",
        "Today",
        "Last 7 days",
        "Last 30 days",
        "Last 6 months",
        "Last year",
        "Older than 1 year"
    ];
    public static IReadOnlyList<string> SortOptions { get; } = ["Size", "Modified", "Name", "Extension", "Drive"];

    private readonly MainViewModel _shell;
    private CancellationTokenSource? _searchCts;

    private string _nameQuery = string.Empty;
    private bool _useRegex;
    private bool _caseSensitive;
    private bool _matchFullPath;
    private string _customExtensions = string.Empty;
    private string _customRootFolder = string.Empty;
    private string _minSizeText = string.Empty;
    private string _minSizeUnit = "MB";
    private string _maxSizeText = string.Empty;
    private string _maxSizeUnit = "GB";
    private string _selectedDatePreset = "Any time";
    private bool _includeHidden;
    private bool _includeFolders;
    private bool _excludeSystemFolders = true;
    private string _selectedSort = "Size";
    private bool _sortDescending = true;
    private string _destinationFolder = string.Empty;
    private bool _isSearching;
    private string _statusText = "Configure filters (e.g. Videos > 100 MB on C: & D:) and click Search.";
    private string _selectionSummaryText = "0 selected";
    private SearchResultItemViewModel? _focusedResult;

    public AdvancedSearchViewModel(MainViewModel shell)
    {
        _shell = shell;
        DriveScopes = [];
        TypePresets = [];
        Results = [];

        foreach (var drive in GameSaveDiscoveryService.GetAvailableFixedAndRemovableDrives())
        {
            DriveScopes.Add(new DriveSelectionOption(drive, isSelected: true));
        }

        foreach (var presetName in AdvancedSearchService.ExtensionPresets.Keys)
        {
            TypePresets.Add(new PresetToggleOption(presetName, isSelected: false));
        }

        StartSearchCommand = new AsyncRelayCommand(StartSearchAsync, () => !IsSearching, _shell.HandleUnhandledError);
        StopSearchCommand = new RelayCommand(StopSearch, () => IsSearching);
        ClearFiltersCommand = new RelayCommand(ClearFilters, () => !IsSearching);
        RefreshDrivesCommand = new RelayCommand(RefreshDriveScopes, () => !IsSearching);
        BrowseCustomRootCommand = new RelayCommand(BrowseCustomRoot, () => !IsSearching);
        BrowseDestinationCommand = new RelayCommand(BrowseDestination);
        SelectAllResultsCommand = new RelayCommand(() => SetAllSelected(true), () => Results.Count > 0);
        ClearSelectionCommand = new RelayCommand(() => SetAllSelected(false), () => Results.Count > 0);
        InvertSelectionCommand = new RelayCommand(InvertSelection, () => Results.Count > 0);
        ToggleSortDirectionCommand = new RelayCommand(() => SortDescending = !SortDescending);
        MoveSelectedCommand = new AsyncRelayCommand(() => TransferSelectedAsync(move: true), CanTransferSelected, _shell.HandleUnhandledError);
        CopySelectedCommand = new AsyncRelayCommand(() => TransferSelectedAsync(move: false), CanTransferSelected, _shell.HandleUnhandledError);
        DeleteSelectedToRecycleBinCommand = new AsyncRelayCommand(DeleteSelectedToRecycleBinAsync, CanDeleteSelected, _shell.HandleUnhandledError);
        InspectFocusedCommand = new RelayCommand(InspectFocused, () => FocusedResult is not null);
        OpenFocusedInExplorerCommand = new RelayCommand(OpenFocusedInExplorer, () => FocusedResult is not null);
    }

    public ObservableCollection<DriveSelectionOption> DriveScopes { get; }
    public ObservableCollection<PresetToggleOption> TypePresets { get; }
    public ObservableCollection<SearchResultItemViewModel> Results { get; }

    public AsyncRelayCommand StartSearchCommand { get; }
    public RelayCommand StopSearchCommand { get; }
    public RelayCommand ClearFiltersCommand { get; }
    public RelayCommand RefreshDrivesCommand { get; }
    public RelayCommand BrowseCustomRootCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand SelectAllResultsCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand InvertSelectionCommand { get; }
    public RelayCommand ToggleSortDirectionCommand { get; }
    public AsyncRelayCommand MoveSelectedCommand { get; }
    public AsyncRelayCommand CopySelectedCommand { get; }
    public AsyncRelayCommand DeleteSelectedToRecycleBinCommand { get; }
    public RelayCommand InspectFocusedCommand { get; }
    public RelayCommand OpenFocusedInExplorerCommand { get; }

    public string NameQuery { get => _nameQuery; set => SetProperty(ref _nameQuery, value); }
    public bool UseRegex { get => _useRegex; set => SetProperty(ref _useRegex, value); }
    public bool CaseSensitive { get => _caseSensitive; set => SetProperty(ref _caseSensitive, value); }
    public bool MatchFullPath { get => _matchFullPath; set => SetProperty(ref _matchFullPath, value); }
    public string CustomExtensions { get => _customExtensions; set => SetProperty(ref _customExtensions, value); }
    public string CustomRootFolder { get => _customRootFolder; set => SetProperty(ref _customRootFolder, value); }
    public string MinSizeText { get => _minSizeText; set => SetProperty(ref _minSizeText, value); }
    public string MinSizeUnit { get => _minSizeUnit; set => SetProperty(ref _minSizeUnit, value); }
    public string MaxSizeText { get => _maxSizeText; set => SetProperty(ref _maxSizeText, value); }
    public string MaxSizeUnit { get => _maxSizeUnit; set => SetProperty(ref _maxSizeUnit, value); }
    public string SelectedDatePreset { get => _selectedDatePreset; set => SetProperty(ref _selectedDatePreset, value); }
    public bool IncludeHidden { get => _includeHidden; set => SetProperty(ref _includeHidden, value); }
    public bool IncludeFolders { get => _includeFolders; set => SetProperty(ref _includeFolders, value); }
    public bool ExcludeSystemFolders { get => _excludeSystemFolders; set => SetProperty(ref _excludeSystemFolders, value); }

    public string DestinationFolder
    {
        get => _destinationFolder;
        set
        {
            if (SetProperty(ref _destinationFolder, value))
            {
                MoveSelectedCommand.RaiseCanExecuteChanged();
                CopySelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (SetProperty(ref _selectedSort, value))
            {
                SortResultsInPlace();
            }
        }
    }

    public bool SortDescending
    {
        get => _sortDescending;
        set
        {
            if (SetProperty(ref _sortDescending, value))
            {
                OnPropertyChanged(nameof(SortDirectionGlyph));
                SortResultsInPlace();
            }
        }
    }

    public string SortDirectionGlyph => SortDescending ? "↓" : "↑";

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                StartSearchCommand.RaiseCanExecuteChanged();
                StopSearchCommand.RaiseCanExecuteChanged();
                ClearFiltersCommand.RaiseCanExecuteChanged();
                RefreshDrivesCommand.RaiseCanExecuteChanged();
                BrowseCustomRootCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SelectionSummaryText
    {
        get => _selectionSummaryText;
        private set => SetProperty(ref _selectionSummaryText, value);
    }

    public SearchResultItemViewModel? FocusedResult
    {
        get => _focusedResult;
        set
        {
            if (SetProperty(ref _focusedResult, value))
            {
                InspectFocusedCommand.RaiseCanExecuteChanged();
                OpenFocusedInExplorerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task StartSearchAsync()
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(CustomRootFolder) && Directory.Exists(CustomRootFolder))
        {
            roots.Add(CustomRootFolder.Trim());
        }
        else
        {
            roots.AddRange(DriveScopes.Where(d => d.IsSelected).Select(d => d.DriveRoot));
        }

        if (roots.Count == 0)
        {
            StatusText = "Select at least one drive or specify a folder to search.";
            return;
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in TypePresets.Where(p => p.IsSelected))
        {
            if (AdvancedSearchService.ExtensionPresets.TryGetValue(preset.Name, out var exts))
            {
                foreach (var e in exts) extensions.Add(e);
            }
        }

        if (!string.IsNullOrWhiteSpace(CustomExtensions))
        {
            foreach (var raw in CustomExtensions.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                var cleaned = raw.Trim();
                if (!string.IsNullOrEmpty(cleaned))
                {
                    extensions.Add(cleaned.StartsWith('.') ? cleaned : "." + cleaned);
                }
            }
        }

        if (!AdvancedSearchService.TryParseSizeFilter(MinSizeText, MinSizeUnit, out var minBytes, out var minErr))
        {
            StatusText = minErr ?? "Invalid minimum size.";
            return;
        }

        if (!AdvancedSearchService.TryParseSizeFilter(MaxSizeText, MaxSizeUnit, out var maxBytes, out var maxErr))
        {
            StatusText = maxErr ?? "Invalid maximum size.";
            return;
        }

        if (minBytes.HasValue && maxBytes.HasValue && minBytes.Value > maxBytes.Value)
        {
            StatusText = "Minimum size cannot be greater than maximum size.";
            return;
        }

        var (afterUtc, beforeUtc) = AdvancedSearchService.ResolveDatePreset(SelectedDatePreset);

        var query = new AdvancedSearchQuery(
            SearchRoots: roots,
            NameQuery: NameQuery,
            UseRegex: UseRegex,
            CaseSensitive: CaseSensitive,
            MatchFullPath: MatchFullPath,
            Extensions: extensions.Count > 0 ? extensions : null,
            MinSizeBytes: minBytes,
            MaxSizeBytes: maxBytes,
            ModifiedAfterUtc: afterUtc,
            ModifiedBeforeUtc: beforeUtc,
            IncludeHidden: IncludeHidden,
            ExcludeSystemFolders: ExcludeSystemFolders,
            MaxResults: 5000,
            IncludeFolders: IncludeFolders);

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        Results.Clear();
        UpdateSelectionSummary();
        IsSearching = true;
        StatusText = $"Searching {string.Join(", ", roots)}...";

        long scanned = 0;
        var batch = new List<SearchMatch>(64);
        var lastFlush = Environment.TickCount64;

        try
        {
            await foreach (var match in AdvancedSearchService.SearchAsync(
                query,
                count =>
                {
                    Interlocked.Exchange(ref scanned, count);
                    _ = Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        if (IsSearching)
                        {
                            StatusText = $"Scanning… {scanned:N0} files checked • {Results.Count:N0} match(es)";
                        }
                    }, DispatcherPriority.Background);
                },
                token))
            {
                batch.Add(match);
                var now = Environment.TickCount64;
                if (batch.Count >= 50 || now - lastFlush >= 100)
                {
                    var toAdd = batch.ToList();
                    batch.Clear();
                    lastFlush = now;
                    await FlushBatchToUiAsync(toAdd);
                }
            }

            if (batch.Count > 0)
            {
                await FlushBatchToUiAsync(batch);
            }

            SortResultsInPlace();
            var totalBytes = Results.Sum(r => r.SizeBytes);
            var capNote = Results.Count >= query.MaxResults ? " (5,000 result cap reached — narrow filters to see more)" : string.Empty;
            StatusText = $"Found {Results.Count:N0} file(s) ({ByteSizeFormatter.Format(totalBytes)}) after checking {scanned:N0} files.{capNote}";
        }
        catch (OperationCanceledException)
        {
            SortResultsInPlace();
            StatusText = $"Search stopped — showing {Results.Count:N0} match(es) found so far.";
        }
        catch (ArgumentException ex)
        {
            StatusText = $"Invalid regex pattern: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
            RefreshResultCommands();
        }
    }

    private async Task FlushBatchToUiAsync(List<SearchMatch> batch)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        await dispatcher.InvokeAsync(() =>
        {
            foreach (var m in batch)
            {
                Results.Add(new SearchResultItemViewModel(m, UpdateSelectionSummary));
            }
            RefreshResultCommands();
        }, DispatcherPriority.Background);
    }

    private void StopSearch()
    {
        _searchCts?.Cancel();
    }

    private void ClearFilters()
    {
        NameQuery = string.Empty;
        UseRegex = false;
        CaseSensitive = false;
        MatchFullPath = false;
        CustomExtensions = string.Empty;
        CustomRootFolder = string.Empty;
        MinSizeText = string.Empty;
        MaxSizeText = string.Empty;
        SelectedDatePreset = "Any time";
        IncludeFolders = false;
        foreach (var p in TypePresets) p.IsSelected = false;
    }

    public void RefreshDriveScopes()
    {
        var previousSelection = DriveScopes.ToDictionary(d => d.DriveRoot, d => d.IsSelected, StringComparer.OrdinalIgnoreCase);
        DriveScopes.Clear();
        foreach (var drive in GameSaveDiscoveryService.GetAvailableFixedAndRemovableDrives())
        {
            var wasSelected = !previousSelection.TryGetValue(drive, out var prev) || prev;
            DriveScopes.Add(new DriveSelectionOption(drive, isSelected: wasSelected));
        }

        StatusText = $"Refreshed drives ({DriveScopes.Count} ready).";
    }

    private void BrowseCustomRoot()
    {
        var picked = Views.WaomFolderPickerDialog.PickFolder(
            Application.Current?.MainWindow,
            title: "WAOM — Choose Specific Folder to Search",
            initialDirectory: !string.IsNullOrWhiteSpace(CustomRootFolder) && Directory.Exists(CustomRootFolder) ? CustomRootFolder : null,
            confirmButtonText: "Search This Folder");

        if (!string.IsNullOrWhiteSpace(picked))
        {
            CustomRootFolder = picked;
        }
    }

    private void BrowseDestination()
    {
        var picked = Views.WaomFolderPickerDialog.PickFolder(
            Application.Current?.MainWindow,
            title: "WAOM — Select Destination Folder for Move / Copy",
            initialDirectory: !string.IsNullOrWhiteSpace(DestinationFolder) && Directory.Exists(DestinationFolder) ? DestinationFolder : null,
            confirmButtonText: "Select Destination");

        if (!string.IsNullOrWhiteSpace(picked))
        {
            DestinationFolder = picked;
        }
    }

    private void SetAllSelected(bool isSelected)
    {
        foreach (var r in Results) r.SetSelectedSilent(isSelected);
        UpdateSelectionSummary();
    }

    private void InvertSelection()
    {
        foreach (var r in Results) r.SetSelectedSilent(!r.IsSelected);
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        var sel = Results.Where(r => r.IsSelected).ToList();
        SelectionSummaryText = $"{sel.Count:N0} selected • {ByteSizeFormatter.Format(sel.Sum(s => s.SizeBytes))}";
        MoveSelectedCommand.RaiseCanExecuteChanged();
        CopySelectedCommand.RaiseCanExecuteChanged();
        DeleteSelectedToRecycleBinCommand.RaiseCanExecuteChanged();
    }

    private void RefreshResultCommands()
    {
        SelectAllResultsCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        InvertSelectionCommand.RaiseCanExecuteChanged();
        MoveSelectedCommand.RaiseCanExecuteChanged();
        CopySelectedCommand.RaiseCanExecuteChanged();
        DeleteSelectedToRecycleBinCommand.RaiseCanExecuteChanged();
    }

    private bool CanTransferSelected() =>
        !_shell.IsBusy &&
        !string.IsNullOrWhiteSpace(DestinationFolder) &&
        Results.Any(r => r.IsSelected);

    private bool CanDeleteSelected() =>
        !_shell.IsBusy &&
        Results.Any(r => r.IsSelected);

    private async Task TransferSelectedAsync(bool move)
    {
        var selected = Results.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0 || string.IsNullOrWhiteSpace(DestinationFolder))
        {
            return;
        }

        var verb = move ? "Move" : "Copy";
        var totalSize = ByteSizeFormatter.Format(selected.Sum(s => s.SizeBytes));
        var confirm = MessageBox.Show(
            $"{verb} {selected.Count:N0} file(s) ({totalSize}) to:\n{DestinationFolder}?\n\n" +
            (move ? "Cross-drive moves verify file size before deleting the source file." : "Existing files with the same name will be auto-numbered."),
            $"Confirm {verb}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var paths = selected.Select(s => s.FullPath).ToList();
        var expectedTotalBytes = selected.Sum(s => Math.Max(0L, s.SizeBytes));
        var opTitle = $"{verb}ing {selected.Count} file(s)";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var localCts = new CancellationTokenSource();
        Views.OperationReportWindow? popup = null;

        _shell.RunOnUiThread(() =>
        {
            popup = new Views.OperationReportWindow(
                opTitle,
                $"Destination: {DestinationFolder}",
                onCancelRequested: () =>
                {
                    try { localCts.Cancel(); } catch { }
                    if (_shell.CancelOperationCommand.CanExecute(null))
                    {
                        _shell.CancelOperationCommand.Execute(null);
                    }
                });
            if (Application.Current?.MainWindow is { IsLoaded: true } owner) popup.Owner = owner;
            popup.Show();
        });

        FileTransferSummary? summary = null;
        var cancelled = false;
        Exception? fatal = null;

        try
        {
            await _shell.ExecuteManagedOperationAsync(opTitle, async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(localCts.Token, token);
                var progress = new Progress<FileTransferProgress>(p =>
                {
                    _shell.SetStatusPhase($"{verb}ing ({p.CompletedCount}/{p.TotalCount})", p.CurrentFile);
                    var speed = sw.Elapsed.TotalSeconds > 0.05
                        ? (p.BytesTransferred / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                        : 0;
                    var opProg = new OperationProgress(
                        Phase: $"{verb}ing Files",
                        CurrentItem: p.CurrentFile,
                        ProcessedFiles: p.CompletedCount,
                        TotalFiles: Math.Max(1, p.TotalCount),
                        ProcessedBytes: p.BytesTransferred,
                        TotalBytes: Math.Max(expectedTotalBytes, p.BytesTransferred),
                        ThroughputMegabytesPerSec: speed,
                        VssFilesRead: 0,
                        SkippedLockedFiles: 0);
                    _shell.RunOnUiThread(() => popup?.UpdateLiveProgress(opProg));
                });

                summary = await AdvancedSearchService.MoveOrCopyFilesAsync(
                    paths,
                    DestinationFolder,
                    moveFiles: move,
                    overwriteExisting: false,
                    progress: progress,
                    cancellationToken: linked.Token);
            });
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            fatal = ex;
        }

        sw.Stop();

        _shell.RunOnUiThread(() =>
        {
            if (summary is not null)
            {
                if (move)
                {
                    foreach (var item in selected)
                    {
                        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
                        {
                            Results.Remove(item);
                        }
                    }
                    UpdateSelectionSummary();
                }

                var msg = $"{verb} complete: {summary.SucceededCount} succeeded, {summary.SkippedCount} skipped, {summary.FailedCount} failed ({ByteSizeFormatter.Format(summary.TotalBytesTransferred)}).";
                StatusText = msg;
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    summary.FailedCount > 0 ? AuditSeverity.Warning : AuditSeverity.Success,
                    "FileMover",
                    msg,
                    DestinationFolder));
            }

            if (popup is null) return;
            if (cancelled || localCts.IsCancellationRequested)
            {
                popup.TransitionToCancelledOrError(opTitle, $"{opTitle} was cancelled by user.", isCancelled: true);
            }
            else if (fatal is not null)
            {
                popup.TransitionToCancelledOrError(opTitle, fatal.Message, isCancelled: false);
            }
            else if (summary is not null)
            {
                var report = OperationReportFactory.FromFileTransferResult(
                    verb,
                    opTitle,
                    summary.SucceededCount,
                    summary.SkippedCount,
                    summary.FailedCount,
                    summary.TotalBytesTransferred,
                    summary.Errors,
                    DestinationFolder,
                    sw.Elapsed);
                popup.TransitionToFinalReport(report);
            }
            else
            {
                popup.Close();
            }
        });
    }

    private async Task DeleteSelectedToRecycleBinAsync()
    {
        var selected = Results.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var confirm = MessageBox.Show(
            $"Send {selected.Count:N0} selected item(s) ({ByteSizeFormatter.Format(selected.Sum(s => s.SizeBytes))}) to the Windows Recycle Bin?",
            "Confirm Recycle Bin Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var targetPaths = selected.Select(s => s.FullPath).ToList();
        await _shell.ExecuteManagedOperationAsync("Sending items to Recycle Bin", async token =>
        {
            var batchResult = await Task.Run(() => FileManagementService.DeleteToRecycleBin(targetPaths), token);

            _shell.RunOnUiThread(() =>
            {
                foreach (var item in selected.Where(s => !File.Exists(s.FullPath) && !Directory.Exists(s.FullPath)).ToList())
                {
                    Results.Remove(item);
                }
                UpdateSelectionSummary();
                StatusText = batchResult.FailedCount > 0
                    ? $"Moved {batchResult.SucceededCount:N0} item(s) to Recycle Bin ({batchResult.FailedCount:N0} failed)."
                    : $"Moved {batchResult.SucceededCount:N0} item(s) to the Recycle Bin.";

                if (batchResult.Errors.Count > 0)
                {
                    MessageBox.Show(
                        string.Join(Environment.NewLine, batchResult.Errors.Take(5)),
                        "Recycle Bin Warning",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            });
        });
    }

    private void InspectFocused()
    {
        if (FocusedResult is not null)
        {
            _shell.FileExplorer.InspectTokenizedOrAbsolutePath(FocusedResult.FullPath);
            _shell.SelectFileExplorerSection();
        }
    }

    private void OpenFocusedInExplorer()
    {
        if (FocusedResult is not null && (File.Exists(FocusedResult.FullPath) || Directory.Exists(FocusedResult.FullPath)))
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            psi.ArgumentList.Add($"/select,{FocusedResult.FullPath}");
            Process.Start(psi);
        }
    }

    private void SortResultsInPlace()
    {
        if (Results.Count <= 1) return;

        var list = Results.ToList();
        IEnumerable<SearchResultItemViewModel> ordered = SelectedSort switch
        {
            "Modified" => SortDescending
                ? list.OrderByDescending(r => r.LastWriteUtc)
                : list.OrderBy(r => r.LastWriteUtc),
            "Name" => SortDescending
                ? list.OrderByDescending(r => r.Name, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "Extension" => SortDescending
                ? list.OrderByDescending(r => r.Extension, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(r => r.Extension, StringComparer.OrdinalIgnoreCase),
            "Drive" => SortDescending
                ? list.OrderByDescending(r => r.DriveRoot, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(r => r.DriveRoot, StringComparer.OrdinalIgnoreCase),
            _ => SortDescending
                ? list.OrderByDescending(r => r.SizeBytes)
                : list.OrderBy(r => r.SizeBytes)
        };

        var snap = ordered.ToList();
        Results.Clear();
        foreach (var item in snap) Results.Add(item);
    }

    public void Dispose()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
    }
}
