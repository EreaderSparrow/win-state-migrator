using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.App.Views;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record BreadcrumbSegment(string Label, string FullPath);

public sealed class FileEntryViewModel : ObservableObject
{
    private readonly Action<FileEntryViewModel>? _onSelectionChanged;
    private FileSystemEntryInfo _info;
    private long _sizeBytes;
    private bool _isSizeKnown;
    private bool _isSelected;
    private bool _isCutPending;
    private bool _isRenaming;
    private string _editName = string.Empty;

    public FileEntryViewModel(FileSystemEntryInfo info, Action<FileEntryViewModel>? onSelectionChanged = null)
    {
        _info = info;
        _onSelectionChanged = onSelectionChanged;
        _sizeBytes = info.SizeBytes;
        _isSizeKnown = !info.IsDirectory || info.IsParentLink || info.IsSymlink;
    }

    public FileSystemEntryInfo Info => _info;
    public string Name => _info.Name;
    public string FullPath => _info.FullPath;
    public bool IsDirectory => _info.IsDirectory;
    public bool IsParentLink => _info.IsParentLink;
    public bool IsHidden => _info.IsHidden;
    public bool IsSystem => _info.IsSystem;
    public bool IsReadOnly => _info.IsReadOnly;
    public bool IsSymlink => _info.IsSymlink;
    public FileAttributes Attributes => _info.Attributes;
    public string UnixMode => _info.UnixMode;
    public string WinAttrs => _info.WinAttrs;
    public string Extension => _info.IsDirectory ? (_info.IsParentLink ? string.Empty : "folder") : _info.Extension;
    public DateTimeOffset LastWriteUtc => _info.LastWriteUtc;
    public bool IsVirtualArchiveEntry { get; init; }
    public int ArchiveEntryIndex { get; init; } = -1;
    public string? ArchiveInternalPath { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged?.Invoke(this);
            }
        }
    }

    public void SetSelectedSilent(bool value)
    {
        SetProperty(ref _isSelected, value, nameof(IsSelected));
    }

    public bool IsCutPending
    {
        get => _isCutPending;
        set
        {
            if (SetProperty(ref _isCutPending, value))
            {
                OnPropertyChanged(nameof(RowOpacity));
            }
        }
    }

    public bool IsRenaming
    {
        get => _isRenaming;
        set => SetProperty(ref _isRenaming, value);
    }

    public string EditName
    {
        get => _editName;
        set => SetProperty(ref _editName, value);
    }

    public double RowOpacity => IsCutPending ? 0.50 : ((IsHidden || IsSystem) ? 0.68 : 1.0);

    public long SizeBytes
    {
        get => _sizeBytes;
        private set
        {
            if (SetProperty(ref _sizeBytes, value))
            {
                OnPropertyChanged(nameof(SizeText));
            }
        }
    }

    public bool IsSizeKnown
    {
        get => _isSizeKnown;
        private set
        {
            if (SetProperty(ref _isSizeKnown, value))
            {
                OnPropertyChanged(nameof(SizeText));
            }
        }
    }

    public void SetComputedDirectorySize(long bytes)
    {
        _sizeBytes = bytes;
        _isSizeKnown = true;
        OnPropertyChanged(nameof(SizeBytes));
        OnPropertyChanged(nameof(IsSizeKnown));
        OnPropertyChanged(nameof(SizeText));
    }

    public void UpdateInfo(FileSystemEntryInfo updated, bool preserveDirectorySize)
    {
        _info = updated;
        if (!preserveDirectorySize || !updated.IsDirectory || updated.IsSymlink || updated.IsParentLink)
        {
            _sizeBytes = updated.SizeBytes;
            _isSizeKnown = !updated.IsDirectory || updated.IsParentLink || updated.IsSymlink;
        }

        OnPropertyChanged(nameof(Info));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FullPath));
        OnPropertyChanged(nameof(IsDirectory));
        OnPropertyChanged(nameof(IsParentLink));
        OnPropertyChanged(nameof(IsHidden));
        OnPropertyChanged(nameof(IsSystem));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(IsSymlink));
        OnPropertyChanged(nameof(Attributes));
        OnPropertyChanged(nameof(UnixMode));
        OnPropertyChanged(nameof(WinAttrs));
        OnPropertyChanged(nameof(Extension));
        OnPropertyChanged(nameof(LastWriteUtc));
        OnPropertyChanged(nameof(SizeBytes));
        OnPropertyChanged(nameof(IsSizeKnown));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ModifiedText));
        OnPropertyChanged(nameof(TypeBadge));
        OnPropertyChanged(nameof(NameColorHex));
        OnPropertyChanged(nameof(RowOpacity));
    }

    public string SizeText
    {
        get
        {
            if (IsParentLink) return string.Empty;
            if (IsSymlink && IsDirectory) return "<LINK>";
            if (IsDirectory && !IsSizeKnown) return "…";
            return ByteSizeFormatter.Format(SizeBytes);
        }
    }

    public string ModifiedText => _info.LastWriteUtc == DateTimeOffset.MinValue
        ? "—"
        : _info.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string TypeBadge => IsParentLink
        ? "UP"
        : IsDirectory
            ? "DIR"
            : string.IsNullOrEmpty(_info.Extension)
                ? "FILE"
                : _info.Extension.TrimStart('.').ToUpperInvariant();

    public string NameColorHex
    {
        get
        {
            if (IsParentLink) return "#9CA3AF";
            if (IsSymlink) return "#22D3EE";
            if (IsDirectory) return "#60A5FA";
            if (IsHidden || IsSystem) return "#9CA3AF";

            var ext = _info.Extension.ToLowerInvariant();
            return ext switch
            {
                ".exe" or ".bat" or ".cmd" or ".ps1" or ".msi" => "#34D399",
                ".sav" or ".save" or ".sl2" or ".srm" or ".ps2" or ".mcr" or ".ess" or ".fos" => "#FBBF24",
                ".json" or ".toml" or ".yaml" or ".yml" or ".ini" or ".cfg" or ".xml" => "#C084FC",
                ".zip" or ".7z" or ".rar" or ".zst" or ".gz" or ".iso" => "#F87171",
                ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "#F472B6",
                _ => "#E5E7EB"
            };
        }
    }
}

public sealed class FileExplorerViewModel : ObservableObject, IDisposable
{
    public const string ThisPcPath = "This PC";
    public const string ArchiveSchemePrefix = "archive://";
    private const int MaxUndoStackDepth = 25;

    public static IReadOnlyList<string> SortOptions { get; } = ["Name", "Size (Absolute)", "Modified", "Type"];
    public static IReadOnlyList<string> ViewModeOptions { get; } = ["Compact", "Detailed", "Tiles"];

    private enum ExplorerUndoKind { Create, Rename, Move, Copy, RecycleBinDelete }
    private sealed record ExplorerUndoItem(
        ExplorerUndoKind Kind,
        string Description,
        IReadOnlyList<(string FromPath, string ToPath)> PathPairs);

    private readonly MainViewModel _shell;
    private readonly PathTokenizer _tokenizer = new();
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();
    private readonly Stack<ExplorerUndoItem> _undoStack = new();
    private readonly List<FileEntryViewModel> _allEntries = [];
    private readonly HashSet<string> _cutPendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _archivePasswords = new(StringComparer.OrdinalIgnoreCase);
    private string? _cachedArchivePath;
    private List<ArchiveEntryInfo> _cachedArchiveEntries = [];
    private long _lastLiveSizeSortTicks;

    private readonly object _watcherLock = new();
    private readonly ConcurrentQueue<string> _watcherEvents = new();
    private readonly System.Threading.Timer _watcherDebounceTimer;
    private FileSystemWatcher? _watcher;
    private int _watcherDebounceScheduled;
    private int _internalMutationDepth;
    private int _reconcileRunning;
    private int _activeSizeTasks;

    private CancellationTokenSource? _navCts;
    private CancellationTokenSource? _dirSizeCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _hashCts;
    private int _navRequestId;
    private int _previewRequestId;

    private bool _suppressSelectionNotifications;
    private bool _sortDeferredWhileRenaming;
    private int _initialized;
    private bool _disposed;

    private string _currentDirectory = string.Empty;
    private string _editablePath = string.Empty;
    private string _filterText = string.Empty;
    private bool _showHidden;
    private bool _dotfilesOnly;
    private string _selectedSort = "Size (Absolute)";
    private bool _sortDescending = true;
    private string _selectedViewMode = "Compact";
    private string _directoryStatsText = "Click any item on the left (or a drive) to inspect its directory.";
    private FileEntryViewModel? _selectedEntry;
    private int _selectedCount;
    private string _selectionSummaryText = string.Empty;
    private string _previewHeader = "Select a file to inspect (UTF-8 text or automatic xxd hex dump)";
    private string _previewContent = string.Empty;
    private string _sha256Text = string.Empty;
    private bool _isHashing;
    private bool _isCalculatingSizes;

    public FileExplorerViewModel(MainViewModel shell)
    {
        _shell = shell;
        Entries = [];
        Breadcrumbs = [];

        _showHidden = AppSettingsService.Load().ExplorerShowHiddenItems;
        AppSettingsService.SettingsChanged += OnAppSettingsChanged;

        _watcherDebounceTimer = new Timer(_ => OnWatcherDebounceElapsed(), null, Timeout.Infinite, Timeout.Infinite);

        NavigateBackCommand = new RelayCommand(NavigateBack, () => _backStack.Count > 0);
        NavigateForwardCommand = new RelayCommand(NavigateForward, () => _forwardStack.Count > 0);
        NavigateUpCommand = new RelayCommand(NavigateUp, CanNavigateUp);
        RefreshCommand = new RelayCommand(() => _ = NavigateToAsync(CurrentDirectory, recordHistory: false), () => HasValidCurrentDirectory() || IsThisPcPath(CurrentDirectory) || IsArchiveVirtualPath(CurrentDirectory));
        UndoCommand = new AsyncRelayCommand(UndoLastActionAsync, () => _undoStack.Count > 0 && !_shell.IsBusy, _shell.HandleUnhandledError);
        GoToEditablePathCommand = new RelayCommand(() => _ = NavigateToAsync(EditablePath, recordHistory: true), () => !string.IsNullOrWhiteSpace(EditablePath));
        NavigateToPathCommand = new RelayCommand(p =>
        {
            if (p is string path && !string.IsNullOrWhiteSpace(path))
            {
                _ = NavigateToAsync(path, recordHistory: true);
            }
        });
        ActivateEntryCommand = new RelayCommand(p =>
        {
            var entry = p as FileEntryViewModel ?? SelectedEntry;
            ActivateEntry(entry);
        });
        ToggleSortDirectionCommand = new RelayCommand(() => SortDescending = !SortDescending);
        ToggleHiddenCommand = new RelayCommand(() => ShowHidden = !ShowHidden);
        ComputeSha256Command = new AsyncRelayCommand(ComputeSha256ForSelectedAsync, () => SelectedEntry is { IsDirectory: false } && !IsHashing, _shell.HandleUnhandledError);
        CopyPathCommand = new RelayCommand(CopyActivePaths, () => !string.IsNullOrWhiteSpace(GetActiveTargetPath()));
        OpenInExplorerCommand = new RelayCommand(OpenInExplorer, HasValidCurrentDirectory);
        OpenTerminalHereCommand = new RelayCommand(OpenTerminalHere, HasValidCurrentDirectory);
        PinCurrentFolderCommand = new AsyncRelayCommand(PinCurrentFolderAsync, () => HasValidCurrentDirectory() && !_shell.IsBusy, _shell.HandleUnhandledError);

        SelectAllCommand = new RelayCommand(SelectAllEntries, () => Entries.Any(e => !e.IsParentLink));
        ClearSelectionCommand = new RelayCommand(ClearSelection, () => SelectedCount > 0);
        BeginRenameCommand = new RelayCommand(BeginRenameSelected, () => CanRenameSelected && !IsInsideArchive);
        CommitRenameCommand = new RelayCommand(p => CommitRename(p as FileEntryViewModel ?? Entries.FirstOrDefault(e => e.IsRenaming)));
        CancelRenameCommand = new RelayCommand(p => CancelRename(p as FileEntryViewModel ?? Entries.FirstOrDefault(e => e.IsRenaming)));
        NewFolderCommand = new RelayCommand(CreateNewFolderAndRename, HasValidCurrentDirectory);
        NewFileCommand = new RelayCommand(CreateNewFileAndRename, HasValidCurrentDirectory);
        DeleteToRecycleBinCommand = new AsyncRelayCommand(DeleteSelectedToRecycleBinAsync, () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        DeletePermanentlyCommand = new AsyncRelayCommand(DeleteSelectedPermanentlyAsync, () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        CopyEntriesCommand = new RelayCommand(CopySelectedToClipboard, () => HasSelection);
        CutEntriesCommand = new RelayCommand(CutSelectedToClipboard, () => HasSelection && !IsInsideArchive);
        PasteEntriesCommand = new AsyncRelayCommand(PasteFromClipboardAsync, () => HasValidCurrentDirectory() && SafeClipboardHasFileDrop(), _shell.HandleUnhandledError);
        DuplicateEntriesCommand = new AsyncRelayCommand(DuplicateSelectedAsync, () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        MoveToCommand = new AsyncRelayCommand(() => TransferSelectedToFolderAsync(isMove: true), () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        CopyToCommand = new AsyncRelayCommand(() => TransferSelectedToFolderAsync(isMove: false), () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        CompressZipCommand = new AsyncRelayCommand(() => CompressSelectedAsync(ArchiveOutputFormat.Zip), () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        CompressSevenZipCommand = new AsyncRelayCommand(() => CompressSelectedAsync(ArchiveOutputFormat.SevenZip), () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        CompressAdvancedCommand = new AsyncRelayCommand(() => CompressSelectedAsync(ArchiveOutputFormat.SevenZip), () => HasSelection && !IsInsideArchive, _shell.HandleUnhandledError);
        BrowseArchiveCommand = new RelayCommand(BrowseSelectedArchive, () => CanBrowseSingleArchive);
        ExtractArchiveCommand = new AsyncRelayCommand(() => ExtractSelectedArchiveAsync(ArchiveExtractionMode.MergeIntoSingleFolder, promptDestination: false), () => CanExtractSelected, _shell.HandleUnhandledError);
        ExtractArchiveSubfoldersCommand = new AsyncRelayCommand(() => ExtractSelectedArchiveAsync(ArchiveExtractionMode.SubfolderPerArchive, promptDestination: false), () => CanExtractSelected && !IsInsideArchive, _shell.HandleUnhandledError);
        ExtractArchiveToCommand = new AsyncRelayCommand(() => ExtractSelectedArchiveAsync(ArchiveExtractionMode.MergeIntoSingleFolder, promptDestination: true), () => CanExtractSelected, _shell.HandleUnhandledError);
        TestArchivesCommand = new AsyncRelayCommand(TestSelectedArchivesAsync, () => CanTestArchives, _shell.HandleUnhandledError);
        PropertiesCommand = new RelayCommand(ShowPropertiesDialog, HasValidCurrentDirectory);

        var initialDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            _currentDirectory = Path.GetFullPath(initialDir);
            _editablePath = _currentDirectory;
            RebuildBreadcrumbs(_currentDirectory);
        }
    }

    public event EventHandler<FileEntryViewModel>? ScrollEntryIntoViewRequested;
    public event EventHandler? SelectionSyncRequested;

    public bool IsSuppressingSelectionSync => _suppressSelectionNotifications;

    public void EnsureInitialized()
    {
        if (_disposed || Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        var target = !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory)
            ? CurrentDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
        {
            _ = NavigateToAsync(target, recordHistory: false);
        }
    }

    public ObservableCollection<FileEntryViewModel> Entries { get; }
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; }

    public RelayCommand NavigateBackCommand { get; }
    public RelayCommand NavigateForwardCommand { get; }
    public RelayCommand NavigateUpCommand { get; }
    public AsyncRelayCommand UndoCommand { get; }
    public string UndoTooltip => _undoStack.Count > 0
        ? $"Undo {_undoStack.Peek().Description} (Ctrl+Z)"
        : "Undo last Rename, Move, Copy, or Recycle Bin Delete (Ctrl+Z)";
    public RelayCommand RefreshCommand { get; }
    public RelayCommand GoToEditablePathCommand { get; }
    public RelayCommand NavigateToPathCommand { get; }
    public RelayCommand ActivateEntryCommand { get; }
    public RelayCommand ToggleSortDirectionCommand { get; }
    public RelayCommand ToggleHiddenCommand { get; }
    public AsyncRelayCommand ComputeSha256Command { get; }
    public RelayCommand CopyPathCommand { get; }
    public RelayCommand OpenInExplorerCommand { get; }
    public RelayCommand OpenTerminalHereCommand { get; }
    public AsyncRelayCommand PinCurrentFolderCommand { get; }

    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand BeginRenameCommand { get; }
    public RelayCommand CommitRenameCommand { get; }
    public RelayCommand CancelRenameCommand { get; }
    public RelayCommand NewFolderCommand { get; }
    public RelayCommand NewFileCommand { get; }
    public AsyncRelayCommand DeleteToRecycleBinCommand { get; }
    public AsyncRelayCommand DeletePermanentlyCommand { get; }
    public RelayCommand CopyEntriesCommand { get; }
    public RelayCommand CutEntriesCommand { get; }
    public AsyncRelayCommand PasteEntriesCommand { get; }
    public AsyncRelayCommand DuplicateEntriesCommand { get; }
    public AsyncRelayCommand MoveToCommand { get; }
    public AsyncRelayCommand CopyToCommand { get; }
    public AsyncRelayCommand CompressZipCommand { get; }
    public AsyncRelayCommand CompressSevenZipCommand { get; }
    public AsyncRelayCommand CompressAdvancedCommand { get; }
    public RelayCommand BrowseArchiveCommand { get; }
    public AsyncRelayCommand ExtractArchiveCommand { get; }
    public AsyncRelayCommand ExtractArchiveSubfoldersCommand { get; }
    public AsyncRelayCommand ExtractArchiveToCommand { get; }
    public AsyncRelayCommand TestArchivesCommand { get; }
    public RelayCommand PropertiesCommand { get; }

    public string CurrentDirectory
    {
        get => _currentDirectory;
        private set
        {
            if (SetProperty(ref _currentDirectory, value))
            {
                EditablePath = value;
                RefreshCommandStates();
            }
        }
    }

    public string EditablePath
    {
        get => _editablePath;
        set
        {
            if (SetProperty(ref _editablePath, value))
            {
                GoToEditablePathCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                OnPropertyChanged(nameof(HasFilterText));
                ApplyFilterAndSortInPlace();
            }
        }
    }

    public bool HasFilterText => !string.IsNullOrEmpty(FilterText);

    public bool ShowHidden
    {
        get => _showHidden;
        set
        {
            if (SetProperty(ref _showHidden, value))
            {
                OnPropertyChanged(nameof(HiddenToggleLabel));
                PersistShowHiddenSetting(value);
                ApplyFilterAndSortInPlace();
            }
        }
    }

    public string HiddenToggleLabel => ShowHidden ? "👁 Hidden (Ctrl+H)" : "Hidden Off (Ctrl+H)";

    public bool DotfilesOnly
    {
        get => _dotfilesOnly;
        set
        {
            if (SetProperty(ref _dotfilesOnly, value))
            {
                OnPropertyChanged(nameof(DotfilesToggleLabel));
                ApplyFilterAndSortInPlace();
            }
        }
    }

    public string DotfilesToggleLabel => DotfilesOnly ? ".* Dotfiles Only" : ".* Dotfiles";

    public string SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (SetProperty(ref _selectedSort, value))
            {
                _sortDescending = value is "Size (Absolute)" or "Modified";
                OnPropertyChanged(nameof(SortDescending));
                OnPropertyChanged(nameof(SortDirectionGlyph));
                ApplySortInPlace();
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
                ApplySortInPlace();
            }
        }
    }

    public string SortDirectionGlyph => SortDescending ? "↓" : "↑";

    public string SelectedViewMode
    {
        get => _selectedViewMode;
        set
        {
            if (SetProperty(ref _selectedViewMode, value))
            {
                OnPropertyChanged(nameof(IsCompactView));
                OnPropertyChanged(nameof(IsDetailedView));
                OnPropertyChanged(nameof(IsTilesView));
            }
        }
    }

    public bool IsCompactView => SelectedViewMode == "Compact";
    public bool IsDetailedView => SelectedViewMode == "Detailed";
    public bool IsTilesView => SelectedViewMode == "Tiles";

    public string DirectoryStatsText
    {
        get => _directoryStatsText;
        private set => SetProperty(ref _directoryStatsText, value);
    }

    public bool IsCalculatingSizes
    {
        get => _isCalculatingSizes;
        private set => SetProperty(ref _isCalculatingSizes, value);
    }

    public FileEntryViewModel? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
            {
                Sha256Text = string.Empty;
                ComputeSha256Command.RaiseCanExecuteChanged();
                CopyPathCommand.RaiseCanExecuteChanged();

                if (_selectedEntry is not null && !_selectedEntry.IsDirectory)
                {
                    if (_selectedEntry.IsVirtualArchiveEntry &&
                        TryParseArchiveVirtualPath(CurrentDirectory, out var arcDiskPath, out _))
                    {
                        _ = LoadArchiveEntryPreviewAsync(arcDiskPath, _selectedEntry);
                    }
                    else
                    {
                        _ = LoadPreviewAsync(_selectedEntry.FullPath);
                    }
                }
                else if (_selectedEntry is not null && _selectedEntry.IsDirectory)
                {
                    PreviewHeader = $"DIR  {_selectedEntry.FullPath}  ({_selectedEntry.SizeText})";
                    PreviewContent = "Double-click folder (or press Enter) to open it.";
                }
                else
                {
                    PreviewHeader = string.IsNullOrWhiteSpace(CurrentDirectory)
                        ? "Select a file to inspect (UTF-8 text or automatic xxd hex dump)"
                        : $"DIR  {CurrentDirectory}";
                    PreviewContent = Entries.Any(e => !e.IsParentLink)
                        ? "Select a file to preview UTF-8 text or xxd hex dump."
                        : "(Empty directory)";
                }

                RefreshSelectionState();
            }
        }
    }

    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (SetProperty(ref _selectedCount, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanRenameSelected));
                OnPropertyChanged(nameof(CanExtractSelected));
            }
        }
    }

    public bool HasSelection => SelectedCount > 0;
    public bool CanRenameSelected => SelectedCount == 1;

    public bool IsInsideArchive => IsArchiveVirtualPath(CurrentDirectory);

    public bool CanExtractSelected
    {
        get
        {
            if (IsInsideArchive)
            {
                return true;
            }

            return GetSelectedArchivePathsOnDisk().Count > 0;
        }
    }

    public bool CanBrowseSingleArchive
    {
        get
        {
            if (IsInsideArchive) return false;
            var sel = GetActionableSelection();
            return sel.Count == 1 && !sel[0].IsDirectory && FileManagementService.IsArchiveFile(sel[0].FullPath);
        }
    }

    public bool CanTestArchives => !IsInsideArchive && GetSelectedArchivePathsOnDisk().Count > 0;

    public string ExtractHereLabel
    {
        get
        {
            if (IsInsideArchive)
            {
                return HasSelection ? "Extract Selected Here" : "Extract All Here";
            }

            var count = GetSelectedArchivePathsOnDisk().Count;
            return count > 1 ? $"Extract Here (Merge {count})" : "Extract Here";
        }
    }

    private List<string> GetSelectedArchivePathsOnDisk()
    {
        if (IsInsideArchive) return [];
        return GetActionableSelection()
            .Where(e => !e.IsDirectory && FileManagementService.IsArchiveFile(e.FullPath))
            .Select(e => e.FullPath)
            .ToList();
    }

    public string SelectionSummaryText
    {
        get => _selectionSummaryText;
        private set => SetProperty(ref _selectionSummaryText, value);
    }

    public string PreviewHeader
    {
        get => _previewHeader;
        private set => SetProperty(ref _previewHeader, value);
    }

    public string PreviewContent
    {
        get => _previewContent;
        private set => SetProperty(ref _previewContent, value);
    }

    public string Sha256Text
    {
        get => _sha256Text;
        private set => SetProperty(ref _sha256Text, value);
    }

    public bool IsHashing
    {
        get => _isHashing;
        private set
        {
            if (SetProperty(ref _isHashing, value))
            {
                ComputeSha256Command.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<FileEntryViewModel> GetActionableSelection()
    {
        var selected = Entries.Where(e => e.IsSelected && !e.IsParentLink).ToList();
        if (selected.Count == 0 && SelectedEntry is { IsParentLink: false } single && Entries.Contains(single))
        {
            selected.Add(single);
        }

        return selected;
    }

    public void SyncSelectionFromListBox(IReadOnlyList<FileEntryViewModel> selectedItems, FileEntryViewModel? primarySelected)
    {
        if (_disposed || _suppressSelectionNotifications)
        {
            return;
        }

        var selectedSet = new HashSet<FileEntryViewModel>(selectedItems);

        _suppressSelectionNotifications = true;
        try
        {
            foreach (var entry in _allEntries)
            {
                entry.SetSelectedSilent(selectedSet.Contains(entry));
            }

            SelectedEntry = primarySelected ?? selectedItems.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
    }

    private void SelectEntriesByPath(IReadOnlyList<string> pathsToSelect)
    {
        if (_disposed || pathsToSelect.Count == 0)
        {
            return;
        }

        var targetSet = new HashSet<string>(
            pathsToSelect.Select(p => Path.TrimEndingDirectorySeparator(p)),
            StringComparer.OrdinalIgnoreCase);

        var matches = Entries
            .Where(e => !e.IsParentLink && targetSet.Contains(Path.TrimEndingDirectorySeparator(e.FullPath)))
            .ToList();

        if (matches.Count == 0)
        {
            return;
        }

        var matchSet = new HashSet<FileEntryViewModel>(matches);

        _suppressSelectionNotifications = true;
        try
        {
            foreach (var entry in _allEntries)
            {
                entry.SetSelectedSilent(matchSet.Contains(entry));
            }

            SelectedEntry = matches[0];
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
        ScrollEntryIntoViewRequested?.Invoke(this, matches[0]);
    }

    public void RefreshCommandStates()
    {
        NavigateUpCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        CopyPathCommand.RaiseCanExecuteChanged();
        OpenInExplorerCommand.RaiseCanExecuteChanged();
        OpenTerminalHereCommand.RaiseCanExecuteChanged();
        PinCurrentFolderCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        BeginRenameCommand.RaiseCanExecuteChanged();
        NewFolderCommand.RaiseCanExecuteChanged();
        NewFileCommand.RaiseCanExecuteChanged();
        DeleteToRecycleBinCommand.RaiseCanExecuteChanged();
        DeletePermanentlyCommand.RaiseCanExecuteChanged();
        CopyEntriesCommand.RaiseCanExecuteChanged();
        CutEntriesCommand.RaiseCanExecuteChanged();
        PasteEntriesCommand.RaiseCanExecuteChanged();
        DuplicateEntriesCommand.RaiseCanExecuteChanged();
        MoveToCommand.RaiseCanExecuteChanged();
        CopyToCommand.RaiseCanExecuteChanged();
        CompressZipCommand.RaiseCanExecuteChanged();
        CompressSevenZipCommand.RaiseCanExecuteChanged();
        CompressAdvancedCommand.RaiseCanExecuteChanged();
        BrowseArchiveCommand.RaiseCanExecuteChanged();
        ExtractArchiveCommand.RaiseCanExecuteChanged();
        ExtractArchiveSubfoldersCommand.RaiseCanExecuteChanged();
        ExtractArchiveToCommand.RaiseCanExecuteChanged();
        TestArchivesCommand.RaiseCanExecuteChanged();
        PropertiesCommand.RaiseCanExecuteChanged();
        UndoCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UndoTooltip));
        OnPropertyChanged(nameof(IsInsideArchive));
        OnPropertyChanged(nameof(CanExtractSelected));
        OnPropertyChanged(nameof(CanBrowseSingleArchive));
        OnPropertyChanged(nameof(CanTestArchives));
        OnPropertyChanged(nameof(ExtractHereLabel));
    }

    public void InspectTokenizedOrAbsolutePath(string rawPath, bool dotfilesOnly = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var resolved = _tokenizer.Detokenize(rawPath);
        string? targetDir = null;
        string? highlightFile = null;

        if (Directory.Exists(resolved))
        {
            targetDir = resolved;
        }
        else if (File.Exists(resolved))
        {
            targetDir = Path.GetDirectoryName(resolved);
            highlightFile = resolved;
        }
        else
        {
            var candidate = Path.GetDirectoryName(resolved);
            while (!string.IsNullOrEmpty(candidate) && !Directory.Exists(candidate))
            {
                candidate = Path.GetDirectoryName(candidate);
            }
            targetDir = candidate;
        }

        if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
        {
            _ = NavigateToAsync(targetDir, recordHistory: true, selectFilePath: highlightFile, dotfilesOnly: dotfilesOnly);
        }
    }

    /// <summary>
    /// Highlights a file or subfolder inside its parent directory in the File Explorer without drilling into a folder.
    /// If the Explorer is already showing the parent directory, selects and scrolls the row into view immediately.
    /// </summary>
    public void HighlightPathInExplorer(string rawPath, bool dotfilesOnly = false) =>
        _ = HighlightPathInExplorerAsync(rawPath, dotfilesOnly);

    public Task HighlightPathInExplorerAsync(string rawPath, bool dotfilesOnly = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return Task.CompletedTask;
        }

        var resolved = _tokenizer.Detokenize(rawPath.Trim());
        var root = Path.GetPathRoot(resolved);
        var trimmed = !string.IsNullOrEmpty(root) && string.Equals(resolved, root, StringComparison.OrdinalIgnoreCase)
            ? resolved
            : Path.TrimEndingDirectorySeparator(resolved);

        if (File.Exists(trimmed) || Directory.Exists(trimmed))
        {
            var parentDir = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                var fullParent = Path.GetFullPath(parentDir);
                var sameParent = !IsInsideArchive &&
                                 !string.IsNullOrWhiteSpace(CurrentDirectory) &&
                                 string.Equals(
                                     Path.TrimEndingDirectorySeparator(CurrentDirectory),
                                     Path.TrimEndingDirectorySeparator(fullParent),
                                     StringComparison.OrdinalIgnoreCase) &&
                                 DotfilesOnly == dotfilesOnly &&
                                 _allEntries.Count > 0;

                if (sameParent)
                {
                    var match = _allEntries.FirstOrDefault(e =>
                        !e.IsParentLink &&
                        Path.TrimEndingDirectorySeparator(e.FullPath).Equals(trimmed, StringComparison.OrdinalIgnoreCase));

                    if (match is not null)
                    {
                        _shell.RunOnUiThread(() =>
                        {
                            if (!Entries.Contains(match))
                            {
                                if (!string.IsNullOrEmpty(_filterText))
                                {
                                    _filterText = string.Empty;
                                    OnPropertyChanged(nameof(FilterText));
                                    OnPropertyChanged(nameof(HasFilterText));
                                }

                                if ((match.IsHidden || match.IsSystem) && !_showHidden)
                                {
                                    _showHidden = true;
                                    OnPropertyChanged(nameof(ShowHidden));
                                    OnPropertyChanged(nameof(HiddenToggleLabel));
                                }

                                ApplyFilterAndSortInPlace(resetSelectionIfMissing: false);
                            }

                            SelectEntriesByPath([trimmed]);
                        });
                        return Task.CompletedTask;
                    }
                }

                return NavigateToAsync(fullParent, recordHistory: true, selectFilePath: trimmed, dotfilesOnly: dotfilesOnly);
            }

            return NavigateToAsync(resolved, recordHistory: true, dotfilesOnly: dotfilesOnly);
        }

        var fallback = Path.GetDirectoryName(trimmed);
        while (!string.IsNullOrEmpty(fallback) && !Directory.Exists(fallback))
        {
            fallback = Path.GetDirectoryName(fallback);
        }

        return !string.IsNullOrWhiteSpace(fallback) && Directory.Exists(fallback)
            ? NavigateToAsync(fallback, recordHistory: true, dotfilesOnly: dotfilesOnly)
            : Task.CompletedTask;
    }

    public static bool IsThisPcPath(string? path) =>
        string.Equals(path?.Trim(), ThisPcPath, StringComparison.OrdinalIgnoreCase);

    public async Task NavigateToAsync(string path, bool recordHistory = true, string? selectFilePath = null, bool? dotfilesOnly = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (IsThisPcPath(path))
        {
            await NavigateToThisPcAsync(recordHistory);
            return;
        }

        if (IsArchiveVirtualPath(path))
        {
            await NavigateToArchiveAsync(path, recordHistory);
            return;
        }

        var resolved = _tokenizer.Detokenize(path.Trim());
        if (File.Exists(resolved))
        {
            selectFilePath = resolved;
            resolved = Path.GetDirectoryName(resolved) ?? resolved;
        }

        if (!Directory.Exists(resolved))
        {
            DirectoryStatsText = $"Directory not found: {resolved}";
            return;
        }

        Interlocked.Exchange(ref _initialized, 1);
        var fullDir = Path.GetFullPath(resolved);
        var isChangingDir = !string.IsNullOrWhiteSpace(CurrentDirectory) &&
                            !string.Equals(CurrentDirectory, fullDir, StringComparison.OrdinalIgnoreCase);

        if (dotfilesOnly.HasValue)
        {
            _shell.RunOnUiThread(() => DotfilesOnly = dotfilesOnly.Value);
        }
        else if (isChangingDir && DotfilesOnly)
        {
            // Automatically clear Dotfiles Only when drilling into a dot-folder (e.g. .opensave/) or switching dirs
            _shell.RunOnUiThread(() => DotfilesOnly = false);
        }

        if (recordHistory && isChangingDir)
        {
            _backStack.Push(CurrentDirectory);
            _forwardStack.Clear();
            NavigateBackCommand.RaiseCanExecuteChanged();
            NavigateForwardCommand.RaiseCanExecuteChanged();
        }

        _navCts?.Cancel();
        _navCts?.Dispose();
        _dirSizeCts?.Cancel();
        _dirSizeCts?.Dispose();

        _navCts = new CancellationTokenSource();
        _dirSizeCts = CancellationTokenSource.CreateLinkedTokenSource(_navCts.Token);
        var token = _navCts.Token;
        var sizeToken = _dirSizeCts.Token;
        var reqId = Interlocked.Increment(ref _navRequestId);
        Volatile.Write(ref _activeSizeTasks, 0);

        try
        {
            // Always enumerate ALL entries (including hidden/system) so ShowHidden & FilterText filter in-memory!
            var items = await Task.Run(
                () => FileInspectorService.ListDirectory(fullDir, showHidden: true, filterText: null, "Name", token),
                token);

            if (reqId != _navRequestId || token.IsCancellationRequested)
            {
                return;
            }

            List<FileEntryViewModel> dirEntriesToMeasure = [];

            _shell.RunOnUiThread(() =>
            {
                if (reqId != _navRequestId)
                {
                    return;
                }

                CurrentDirectory = fullDir;
                RebuildBreadcrumbs(fullDir);
                RebindDirectoryWatcher(fullDir);

                _suppressSelectionNotifications = true;
                FileEntryViewModel? toSelect = null;
                var normalizedSelectTarget = string.IsNullOrWhiteSpace(selectFilePath)
                    ? null
                    : Path.TrimEndingDirectorySeparator(selectFilePath);
                try
                {
                    _allEntries.Clear();
                    Entries.Clear();

                    foreach (var info in items)
                    {
                        var vm = new FileEntryViewModel(info, OnEntrySelectionChanged)
                        {
                            IsCutPending = _cutPendingPaths.Contains(info.FullPath)
                        };
                        _allEntries.Add(vm);

                        if (info.IsDirectory && !info.IsParentLink && !info.IsSymlink)
                        {
                            dirEntriesToMeasure.Add(vm);
                        }

                        if (normalizedSelectTarget is not null &&
                            Path.TrimEndingDirectorySeparator(info.FullPath).Equals(normalizedSelectTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            toSelect = vm;
                        }
                    }

                    if (DotfilesOnly && dirEntriesToMeasure.Count > 1)
                    {
                        // Measure dot-folders first so sizes appear immediately in Dotfiles Only view
                        dirEntriesToMeasure = dirEntriesToMeasure
                            .OrderByDescending(d => d.Name.StartsWith('.'))
                            .ToList();
                    }

                    ApplyFilterAndSortInPlace(resetSelectionIfMissing: false);

                    if (toSelect is not null && !Entries.Contains(toSelect))
                    {
                        var changedFilter = false;
                        if (!string.IsNullOrEmpty(_filterText))
                        {
                            _filterText = string.Empty;
                            OnPropertyChanged(nameof(FilterText));
                            OnPropertyChanged(nameof(HasFilterText));
                            changedFilter = true;
                        }

                        if ((toSelect.IsHidden || toSelect.IsSystem) && !_showHidden && !DotfilesOnly)
                        {
                            _showHidden = true;
                            OnPropertyChanged(nameof(ShowHidden));
                            OnPropertyChanged(nameof(HiddenToggleLabel));
                            changedFilter = true;
                        }

                        if (changedFilter)
                        {
                            ApplyFilterAndSortInPlace(resetSelectionIfMissing: false);
                        }
                    }

                    if (toSelect is not null && Entries.Contains(toSelect))
                    {
                        toSelect.SetSelectedSilent(true);
                        SelectedEntry = toSelect;
                    }
                    else
                    {
                        var firstFile = Entries.FirstOrDefault(e => !e.IsDirectory);
                        if (firstFile is not null)
                        {
                            firstFile.SetSelectedSilent(true);
                            SelectedEntry = firstFile;
                        }
                        else
                        {
                            SelectedEntry = null;
                            PreviewHeader = $"DIR  {fullDir}";
                            PreviewContent = dirEntriesToMeasure.Count > 0
                                ? $"Contains {dirEntriesToMeasure.Count} subdirectory(ies). Double-click a folder to explore."
                                : "(Empty directory)";
                        }
                    }
                }
                finally
                {
                    _suppressSelectionNotifications = false;
                }

                RefreshSelectionState();
                UpdateDirectoryStatsText();
                SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
                if (toSelect is not null && Entries.Contains(toSelect))
                {
                    ScrollEntryIntoViewRequested?.Invoke(this, toSelect);
                }
            });

            if (dirEntriesToMeasure.Count > 0)
            {
                _ = ComputeFolderSizesInBackgroundAsync(dirEntriesToMeasure, reqId, sizeToken);
            }
            else
            {
                IsCalculatingSizes = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer navigation
        }
    }

    private async Task ComputeFolderSizesInBackgroundAsync(
        List<FileEntryViewModel> dirEntries,
        int reqId,
        CancellationToken token)
    {
        if (dirEntries.Count == 0 || token.IsCancellationRequested)
        {
            return;
        }

        Interlocked.Increment(ref _activeSizeTasks);
        _shell.RunOnUiThread(() =>
        {
            if (reqId == _navRequestId)
            {
                IsCalculatingSizes = true;
                UpdateDirectoryStatsText();
            }
        });

        var updates = new ConcurrentQueue<(FileEntryViewModel Entry, long Size)>();
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        var producer = Parallel.ForEachAsync(
            dirEntries,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
            (entry, ct) =>
            {
                var size = FileInspectorService.ComputeDirectorySizeBytes(entry.FullPath, ct);
                updates.Enqueue((entry, size));
                return ValueTask.CompletedTask;
            });

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(450));
            while (!producer.IsCompleted)
            {
                await timer.WaitForNextTickAsync(token);
                DrainSizeUpdates(updates, reqId);
            }

            await producer;
            DrainSizeUpdates(updates, reqId, finalPass: true);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on directory change
        }
        finally
        {
            var remaining = Interlocked.Decrement(ref _activeSizeTasks);
            if (reqId == _navRequestId && remaining <= 0)
            {
                _shell.RunOnUiThread(() =>
                {
                    if (reqId == _navRequestId)
                    {
                        IsCalculatingSizes = false;
                        UpdateDirectoryStatsText();
                    }
                });
            }
        }
    }

    private void DrainSizeUpdates(
        ConcurrentQueue<(FileEntryViewModel Entry, long Size)> updates,
        int reqId,
        bool finalPass = false)
    {
        if (updates.IsEmpty && !finalPass)
        {
            return;
        }

        var batch = new List<(FileEntryViewModel Entry, long Size)>();
        while (updates.TryDequeue(out var u))
        {
            batch.Add(u);
        }

        if (batch.Count == 0 && !finalPass)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = dispatcher.InvokeAsync(() =>
        {
            if (reqId != _navRequestId || _disposed)
            {
                return;
            }

            foreach (var (entry, size) in batch)
            {
                entry.SetComputedDirectorySize(size);
            }

            if (SelectedSort == "Size (Absolute)")
            {
                var nowTicks = Environment.TickCount64;
                if (finalPass || nowTicks - _lastLiveSizeSortTicks >= 600)
                {
                    _lastLiveSizeSortTicks = nowTicks;
                    ApplySortInPlace();
                }
            }

            RefreshSelectionState();
            UpdateDirectoryStatsText();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Sorts visible entries non-destructively via ObservableCollection.Move so multi-selection,
    /// SelectedEntry, scroll offset, and inline rename focus are never destroyed.
    /// </summary>
    public void ApplySortInPlace()
    {
        if (Entries.Any(e => e.IsRenaming) || _allEntries.Any(e => e.IsRenaming))
        {
            _sortDeferredWhileRenaming = true;
            return;
        }

        ApplyFilterAndSortInPlace();
    }

    private void ApplyFilterAndSortInPlace(bool resetSelectionIfMissing = true)
    {
        if (Entries.Any(e => e.IsRenaming) || _allEntries.Any(e => e.IsRenaming))
        {
            _sortDeferredWhileRenaming = true;
            return;
        }

        _sortDeferredWhileRenaming = false;

        var parentLink = _allEntries.FirstOrDefault(e => e.IsParentLink);
        var filter = string.IsNullOrWhiteSpace(FilterText) ? null : FilterText.Trim();

        var filtered = new List<FileEntryViewModel>(_allEntries.Count);
        foreach (var entry in _allEntries)
        {
            if (entry.IsParentLink)
            {
                continue;
            }

            var trimmedName = entry.Name.TrimEnd('/');
            if (DotfilesOnly)
            {
                if (!trimmedName.StartsWith('.'))
                {
                    continue;
                }
            }
            else if (!ShowHidden && (entry.IsHidden || entry.IsSystem))
            {
                continue;
            }

            if (filter is not null)
            {
                if (!trimmedName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            filtered.Add(entry);
        }

        IEnumerable<FileEntryViewModel> sorted = SelectedSort switch
        {
            "Size (Absolute)" => SortDescending
                ? filtered.OrderByDescending(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            "Modified" => SortDescending
                ? filtered.OrderByDescending(e => e.LastWriteUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(e => e.LastWriteUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            "Type" => SortDescending
                ? filtered.OrderByDescending(e => e.TypeBadge, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(e => e.TypeBadge, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            _ => SortDescending
                ? filtered.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };

        var desired = new List<FileEntryViewModel>(filtered.Count + 1);
        if (parentLink is not null)
        {
            desired.Add(parentLink);
        }
        desired.AddRange(sorted);

        var desiredSet = new HashSet<FileEntryViewModel>(desired);

        _suppressSelectionNotifications = true;
        try
        {
            // Remove entries that are now filtered out (backwards to preserve indices)
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                var current = Entries[i];
                if (!desiredSet.Contains(current))
                {
                    current.SetSelectedSilent(false);
                    Entries.RemoveAt(i);
                }
            }

            // Insert or Move entries into exact sorted order without clearing!
            for (var targetIdx = 0; targetIdx < desired.Count; targetIdx++)
            {
                var target = desired[targetIdx];
                if (targetIdx < Entries.Count && ReferenceEquals(Entries[targetIdx], target))
                {
                    continue;
                }

                var existingIdx = -1;
                for (var j = targetIdx + 1; j < Entries.Count; j++)
                {
                    if (ReferenceEquals(Entries[j], target))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    Entries.Move(existingIdx, targetIdx);
                }
                else
                {
                    Entries.Insert(targetIdx, target);
                }
            }

            if (resetSelectionIfMissing && SelectedEntry is not null && !desiredSet.Contains(SelectedEntry))
            {
                SelectedEntry = Entries.FirstOrDefault(e => e.IsSelected && !e.IsParentLink);
            }
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        UpdateDirectoryStatsText();
        SelectAllCommand.RaiseCanExecuteChanged();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnEntrySelectionChanged(FileEntryViewModel _)
    {
        if (_suppressSelectionNotifications)
        {
            return;
        }

        RefreshSelectionState();
    }

    private void RefreshSelectionState()
    {
        var selected = GetActionableSelection();
        SelectedCount = selected.Count;

        if (selected.Count == 0)
        {
            SelectionSummaryText = string.Empty;
        }
        else if (selected.Count == 1)
        {
            var single = selected[0];
            var sizePart = single.IsDirectory && !single.IsSizeKnown ? "sizing…" : ByteSizeFormatter.Format(single.SizeBytes);
            SelectionSummaryText = $"1 item selected • {sizePart}";
        }
        else
        {
            var knownBytes = selected.Sum(e => e.SizeBytes);
            var anySizing = selected.Any(e => e.IsDirectory && !e.IsSizeKnown);
            var suffix = anySizing ? " (sizing…)" : string.Empty;
            SelectionSummaryText = $"{selected.Count} items selected • {ByteSizeFormatter.Format(knownBytes)}{suffix}";
        }

        RefreshCommandStates();
    }

    private void UpdateDirectoryStatsText()
    {
        var dirCount = Entries.Count(e => e.IsDirectory && !e.IsParentLink);
        var fileCount = Entries.Count(e => !e.IsDirectory);
        var totalBytes = Entries.Where(e => !e.IsParentLink).Sum(e => e.SizeBytes);
        var suffix = IsCalculatingSizes ? " (sizing…)" : string.Empty;
        DirectoryStatsText = $"{dirCount} dir(s), {fileCount} file(s) • {ByteSizeFormatter.Format(totalBytes)}{suffix}";
    }

    // ─── Entry Activation & Navigation ────────────────────────────────────────

    private void ActivateEntry(FileEntryViewModel? entry)
    {
        if (entry is null || entry.IsRenaming)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            _ = NavigateToAsync(entry.FullPath, recordHistory: true);
            return;
        }

        // Wave 5: Double-clicking any supported archive on disk enters virtual archive:// browsing (zero extraction!)
        if (!entry.IsVirtualArchiveEntry && FileManagementService.IsArchiveFile(entry.FullPath) && File.Exists(entry.FullPath))
        {
            _ = NavigateToAsync(BuildArchiveVirtualPath(entry.FullPath, string.Empty), recordHistory: true);
            return;
        }

        // Inside virtual archive://, double-clicking a file refreshes its in-memory preview
        if (entry.IsVirtualArchiveEntry && TryParseArchiveVirtualPath(CurrentDirectory, out var arcDiskPath, out _))
        {
            _ = LoadArchiveEntryPreviewAsync(arcDiskPath, entry);
            return;
        }

        try
        {
            if (File.Exists(entry.FullPath))
            {
                Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Could not open '{entry.Name}': {ex.Message}");
            _shell.SetStatusPhase("Open Failed", ex.Message);
        }
    }

    private void SelectAllEntries()
    {
        _suppressSelectionNotifications = true;
        try
        {
            FileEntryViewModel? firstActionable = null;
            foreach (var entry in Entries)
            {
                if (entry.IsParentLink)
                {
                    entry.SetSelectedSilent(false);
                }
                else
                {
                    entry.SetSelectedSilent(true);
                    firstActionable ??= entry;
                }
            }

            if (SelectedEntry is null || SelectedEntry.IsParentLink)
            {
                SelectedEntry = firstActionable;
            }
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ClearSelection()
    {
        _suppressSelectionNotifications = true;
        try
        {
            foreach (var entry in _allEntries)
            {
                entry.SetSelectedSilent(false);
            }

            SelectedEntry = null;
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
    }

    // ─── Inline Rename (F2) ───────────────────────────────────────────────────

    private void BeginRenameSelected()
    {
        var selected = GetActionableSelection();
        if (selected.Count != 1)
        {
            return;
        }

        BeginRename(selected[0]);
    }

    private void BeginRename(FileEntryViewModel entry)
    {
        if (entry.IsParentLink)
        {
            return;
        }

        foreach (var other in _allEntries)
        {
            if (!ReferenceEquals(other, entry) && other.IsRenaming)
            {
                other.IsRenaming = false;
            }
        }

        entry.EditName = Path.GetFileName(entry.FullPath.TrimEnd('\\', '/'));
        entry.IsRenaming = true;
    }

    private void CommitRename(FileEntryViewModel? entry)
    {
        if (entry is null || !entry.IsRenaming)
        {
            return;
        }

        var oldPath = entry.FullPath;
        var currentLeaf = Path.GetFileName(oldPath.TrimEnd('\\', '/'));
        var newName = (entry.EditName ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(newName) || string.Equals(newName, currentLeaf, StringComparison.Ordinal))
        {
            entry.IsRenaming = false;
            ResumeDeferredSortIfNeeded();
            return;
        }

        if (!FileManagementService.IsValidFileName(newName, out var nameError))
        {
            System.Media.SystemSounds.Exclamation.Play();
            var hint = $"{nameError ?? "Invalid filename."} Try another name (or press Esc to cancel).";
            LiveTerminalBus.Warn(hint);
            _shell.SetStatusPhase("Invalid Filename", hint);
            DirectoryStatsText = $"⚠ {hint}";
            // Keep inline rename active so the user can edit immediately
            entry.IsRenaming = true;
            return;
        }

        var parentDir = Path.GetDirectoryName(oldPath.TrimEnd('\\', '/'));
        if (!string.IsNullOrWhiteSpace(parentDir) &&
            !string.Equals(newName, currentLeaf, StringComparison.OrdinalIgnoreCase))
        {
            var candidatePath = Path.Combine(parentDir, newName);
            if (File.Exists(candidatePath) || Directory.Exists(candidatePath))
            {
                System.Media.SystemSounds.Exclamation.Play();
                var hint = $"Try again — another item is already named '{newName}' (press Esc to cancel).";
                LiveTerminalBus.Warn(hint);
                _shell.SetStatusPhase("Name Already Exists", hint);
                DirectoryStatsText = $"⚠ {hint}";
                // Keep inline rename active so the user can tweak the name and press Enter again
                entry.IsRenaming = true;
                return;
            }
        }

        // Clear IsRenaming BEFORE executing OS rename / potential modal error so LostKeyboardFocus never re-enters
        entry.IsRenaming = false;

        try
        {
            string updatedPath;
            using (SuppressWatcherScope())
            {
                updatedPath = FileManagementService.RenameEntry(oldPath, newName);
            }

            if (_cutPendingPaths.Remove(oldPath))
            {
                _cutPendingPaths.Add(updatedPath);
            }

            var updatedInfo = BuildEntryInfo(updatedPath);
            if (updatedInfo is not null)
            {
                entry.UpdateInfo(updatedInfo, preserveDirectorySize: true);
            }

            PushUndo(new ExplorerUndoItem(
                ExplorerUndoKind.Rename,
                $"Rename '{currentLeaf}' → '{newName}'",
                [(oldPath, updatedPath)]));

            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "Rename", $"Renamed '{currentLeaf}' -> '{newName}'.", updatedPath), echoToTerminal: false);
            _shell.SetStatusPhase("Renamed", $"{currentLeaf} → {newName}");

            if (ReferenceEquals(SelectedEntry, entry))
            {
                if (entry.IsDirectory)
                {
                    PreviewHeader = $"DIR  {entry.FullPath}  ({entry.SizeText})";
                }
                else
                {
                    _ = LoadPreviewAsync(entry.FullPath);
                }
            }

            _sortDeferredWhileRenaming = false;
            ApplyFilterAndSortInPlace();
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Error($"Rename failed: {ex.Message}");
            _shell.SetStatusPhase("Rename Failed", ex.Message);
            MessageBox.Show(GetOwnerWindow(), ex.Message, "Rename Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            ResumeDeferredSortIfNeeded();
        }
    }

    private void CancelRename(FileEntryViewModel? entry)
    {
        if (entry is null || !entry.IsRenaming)
        {
            return;
        }

        entry.IsRenaming = false;
        entry.EditName = Path.GetFileName(entry.FullPath.TrimEnd('\\', '/'));
        ResumeDeferredSortIfNeeded();
    }

    private void ResumeDeferredSortIfNeeded()
    {
        if (_sortDeferredWhileRenaming && !_allEntries.Any(e => e.IsRenaming))
        {
            _sortDeferredWhileRenaming = false;
            ApplySortInPlace();
        }
    }

    // ─── Create New Folder / New File ─────────────────────────────────────────

    private void CreateNewFolderAndRename()
    {
        if (!HasValidCurrentDirectory())
        {
            return;
        }

        try
        {
            string createdPath;
            using (SuppressWatcherScope())
            {
                createdPath = FileManagementService.CreateNewFolder(CurrentDirectory);
            }

            InsertCreatedEntryAndBeginRename(createdPath);
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "New Folder", $"Created folder '{Path.GetFileName(createdPath)}'.", createdPath), echoToTerminal: false);
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Error($"Create folder failed: {ex.Message}");
            MessageBox.Show(GetOwnerWindow(), ex.Message, "Create Folder Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CreateNewFileAndRename()
    {
        if (!HasValidCurrentDirectory())
        {
            return;
        }

        try
        {
            string createdPath;
            using (SuppressWatcherScope())
            {
                createdPath = FileManagementService.CreateNewFile(CurrentDirectory);
            }

            InsertCreatedEntryAndBeginRename(createdPath);
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "New File", $"Created file '{Path.GetFileName(createdPath)}'.", createdPath), echoToTerminal: false);
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Error($"Create file failed: {ex.Message}");
            MessageBox.Show(GetOwnerWindow(), ex.Message, "Create File Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InsertCreatedEntryAndBeginRename(string createdPath)
    {
        var info = BuildEntryInfo(createdPath);
        if (info is null)
        {
            return;
        }

        var vm = new FileEntryViewModel(info, OnEntrySelectionChanged);
        if (vm.IsDirectory)
        {
            vm.SetComputedDirectorySize(0);
        }

        // Record creation on the Ctrl+Z undo stack BEFORE inline rename so Ctrl+Z mirrors Windows Explorer
        PushUndo(new ExplorerUndoItem(
            ExplorerUndoKind.Create,
            $"Create '{Path.GetFileName(createdPath.TrimEnd('\\', '/'))}'",
            [(createdPath, createdPath)]));

        _allEntries.Add(vm);

        _suppressSelectionNotifications = true;
        try
        {
            foreach (var existing in _allEntries)
            {
                existing.SetSelectedSilent(ReferenceEquals(existing, vm));
            }

            var insertIndex = Entries.Count > 0 && Entries[0].IsParentLink ? 1 : 0;
            Entries.Insert(insertIndex, vm);
            SelectedEntry = vm;
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        UpdateDirectoryStatsText();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
        ScrollEntryIntoViewRequested?.Invoke(this, vm);
        BeginRename(vm);
    }

    // ─── Delete (Recycle Bin & Permanent) ─────────────────────────────────────

    private async Task DeleteSelectedToRecycleBinAsync()
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        var paths = selected.Select(e => e.FullPath).ToList();

        if (!await PromptAndUnmountLockedDiskImagesAsync(paths, permanent: false))
        {
            return;
        }

        _shell.SetStatusPhase("Moving to Recycle Bin...", $"{paths.Count} item(s)");

        FileOperationBatchResult result;
        using (SuppressWatcherScope())
        {
            result = await Task.Run(() => FileManagementService.DeleteToRecycleBin(paths));
        }

        var succeededEntries = selected
            .Where(e => !File.Exists(e.FullPath) && !Directory.Exists(e.FullPath))
            .ToList();

        if (result.SucceededCount > 0)
        {
            var deletedPairs = succeededEntries.Select(e => (e.FullPath, e.FullPath)).ToList();
            if (deletedPairs.Count > 0)
            {
                var label = deletedPairs.Count == 1
                    ? $"Delete '{Path.GetFileName(deletedPairs[0].Item1.TrimEnd('\\', '/'))}'"
                    : $"Delete {deletedPairs.Count} item(s)";
                PushUndo(new ExplorerUndoItem(ExplorerUndoKind.RecycleBinDelete, label, deletedPairs));
            }

            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Info,
                "Recycle Bin",
                $"Moved {result.SucceededCount} item(s) to Recycle Bin.",
                CurrentDirectory), echoToTerminal: false);
            _shell.SetStatusPhase("Moved to Recycle Bin", $"{result.SucceededCount} item(s)");
        }

        var failedPaths = paths
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToList();

        if (result.FailedCount == 0 && failedPaths.Count == 0)
        {
            OptimisticallyRemoveEntries(succeededEntries);
            return;
        }

        if (failedPaths.Count == 0)
        {
            failedPaths = paths;
        }

        _shell.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Error,
            "Recycle Bin",
            result.Errors.FirstOrDefault() ?? $"{result.FailedCount} item(s) could not be moved to Recycle Bin.",
            CurrentDirectory), echoToTerminal: false);

        await ReconcileCurrentDirectoryAsync(failedPaths);
        SelectEntriesByPath(failedPaths);

        var (remainingIsos, remainingLocks, hasAnyLock) = await Task.Run(() => (
            FileManagementService.FindCandidateDiskImages(failedPaths),
            FileManagementService.DetectLockingProcesses(failedPaths),
            FileManagementService.HasAnyLockedFiles(failedPaths)));

        if (remainingIsos.Count == 0 && remainingLocks.Count == 0 && !hasAnyLock)
        {
            var sizeText = await ResolveDisplaySizeTextAsync(failedPaths);
            var itemName = Path.GetFileName(failedPaths[0].TrimEnd('\\', '/'));
            var promptText = failedPaths.Count == 1
                ? $"'{itemName}' ({sizeText}) could not be moved to the Recycle Bin (it likely exceeds this drive's Recycle Bin size limit).\n\nWould you like to permanently delete it instead?"
                : $"'{itemName}' and {failedPaths.Count - 1} other item(s) ({sizeText}) could not be moved to the Recycle Bin (they likely exceed this drive's Recycle Bin size limit).\n\nWould you like to permanently delete them instead?";

            var permConfirm = MessageBox.Show(
                GetOwnerWindow(),
                promptText,
                "Recycle Bin Capacity Exceeded",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (permConfirm == MessageBoxResult.Yes)
            {
                await ExecutePermanentDeleteForPathsAsync(failedPaths);
            }
            else
            {
                _shell.SetStatusPhase("Recycle Bin Cancelled", itemName);
            }

            return;
        }

        MessageBox.Show(
            GetOwnerWindow(),
            string.Join(Environment.NewLine, result.Errors.Take(5)),
            "Recycle Bin Warning",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private async Task DeleteSelectedPermanentlyAsync()
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        var previewLines = string.Join(Environment.NewLine, selected.Take(5).Select(e => $"  • {e.Name.TrimEnd('/')}"));
        if (selected.Count > 5)
        {
            previewLines += $"{Environment.NewLine}  ...and {selected.Count - 5} more";
        }

        var confirm = MessageBox.Show(
            GetOwnerWindow(),
            $"PERMANENTLY delete {selected.Count} item(s)?\n\n{previewLines}\n\nThis bypasses the Recycle Bin and CANNOT be undone.",
            "Confirm Permanent Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var paths = selected.Select(e => e.FullPath).ToList();

        if (!await PromptAndUnmountLockedDiskImagesAsync(paths, permanent: true))
        {
            return;
        }

        await ExecutePermanentDeleteForPathsAsync(paths);
    }

    private async Task ExecutePermanentDeleteForPathsAsync(IReadOnlyList<string> paths)
    {
        _shell.SetStatusPhase("Permanently Deleting...", $"{paths.Count} item(s)");

        FileOperationBatchResult result;
        using (SuppressWatcherScope())
        {
            result = await FileManagementService.DeletePermanentlyAsync(paths);
        }

        var deletedSet = new HashSet<string>(
            paths.Where(p => !File.Exists(p) && !Directory.Exists(p))
                 .Select(p => Path.TrimEndingDirectorySeparator(p)),
            StringComparer.OrdinalIgnoreCase);

        if (result.SucceededCount > 0)
        {
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Warning,
                "Permanent Delete",
                $"Permanently deleted {result.SucceededCount} item(s).",
                CurrentDirectory), echoToTerminal: false);
            _shell.SetStatusPhase("Permanently Deleted", $"{result.SucceededCount} item(s)");
        }

        var failedPaths = paths
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToList();

        if (result.FailedCount == 0 && failedPaths.Count == 0)
        {
            var removedEntries = Entries
                .Where(e => !e.IsParentLink && deletedSet.Contains(Path.TrimEndingDirectorySeparator(e.FullPath)))
                .ToList();
            OptimisticallyRemoveEntries(removedEntries);
            return;
        }

        if (failedPaths.Count == 0)
        {
            failedPaths = paths.ToList();
        }

        _shell.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Error,
            "Permanent Delete",
            result.Errors.FirstOrDefault() ?? $"{result.FailedCount} item(s) could not be deleted.",
            CurrentDirectory), echoToTerminal: false);

        await ReconcileCurrentDirectoryAsync(failedPaths);
        SelectEntriesByPath(failedPaths);

        MessageBox.Show(
            GetOwnerWindow(),
            string.Join(Environment.NewLine, result.Errors.Take(5)),
            "Permanent Delete Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private async Task<bool> PromptAndUnmountLockedDiskImagesAsync(IReadOnlyList<string> paths, bool permanent)
    {
        var candidateIsos = await Task.Run(() => FileManagementService.FindCandidateDiskImages(paths));
        if (candidateIsos.Count == 0)
        {
            return true;
        }

        var firstIsoName = Path.GetFileName(candidateIsos[0]);
        var verb = permanent ? "permanently delete" : "delete";
        var prompt = candidateIsos.Count == 1
            ? $"Mounted Disk Image Detected:\n\n'{firstIsoName}' inside your selection is currently mounted or locked as a virtual drive.\n\nUnmount it automatically and {verb}?"
            : $"Mounted Disk Image Detected:\n\n'{firstIsoName}' (and {candidateIsos.Count - 1} other disk image(s)) inside your selection are currently mounted or locked as virtual drives.\n\nUnmount them automatically and {verb}?";

        var answer = MessageBox.Show(
            GetOwnerWindow(),
            prompt,
            "Mounted Disk Image Detected",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        if (answer != MessageBoxResult.Yes)
        {
            return false;
        }

        var unmountFailures = new List<string>();
        await Task.Run(() =>
        {
            foreach (var iso in candidateIsos)
            {
                LiveTerminalBus.Info($"Attempting automatic virtual disk unmount for '{Path.GetFileName(iso)}'...");
                if (!FileManagementService.TryUnmountVirtualDiskImage(iso, out var unmountMsg))
                {
                    unmountFailures.Add(unmountMsg);
                }
            }
        });

        if (unmountFailures.Count > 0)
        {
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Error,
                "Disk Unmount",
                unmountFailures[0],
                CurrentDirectory), echoToTerminal: false);

            MessageBox.Show(
                GetOwnerWindow(),
                string.Join(Environment.NewLine, unmountFailures.Take(4)),
                "Virtual Disk Unmount Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        return true;
    }

    private async Task<string> ResolveDisplaySizeTextAsync(IReadOnlyList<string> paths)
    {
        long totalBytes = 0;
        var pathSet = new HashSet<string>(
            paths.Select(p => Path.TrimEndingDirectorySeparator(p)),
            StringComparer.OrdinalIgnoreCase);

        var knownLookup = Entries
            .Where(e => !e.IsParentLink && pathSet.Contains(Path.TrimEndingDirectorySeparator(e.FullPath)))
            .ToDictionary(e => Path.TrimEndingDirectorySeparator(e.FullPath), e => e, StringComparer.OrdinalIgnoreCase);

        var unknownPaths = new List<string>();
        foreach (var path in paths)
        {
            var clean = Path.TrimEndingDirectorySeparator(path);
            if (knownLookup.TryGetValue(clean, out var entry) && entry.IsSizeKnown)
            {
                totalBytes += entry.SizeBytes;
            }
            else
            {
                unknownPaths.Add(clean);
            }
        }

        if (unknownPaths.Count > 0)
        {
            using var cts = new CancellationTokenSource(1200);
            try
            {
                totalBytes += await Task.Run(() =>
                {
                    long sum = 0;
                    foreach (var p in unknownPaths)
                    {
                        if (File.Exists(p))
                        {
                            sum += new FileInfo(p).Length;
                        }
                        else if (Directory.Exists(p))
                        {
                            sum += FileInspectorService.ComputeDirectorySizeBytes(p, cts.Token);
                        }
                    }
                    return sum;
                }, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Bounded quick estimate
            }
            catch
            {
            }
        }

        return totalBytes > 0 ? ByteSizeFormatter.Format(totalBytes) : "large size";
    }

    private void OptimisticallyRemoveEntries(IReadOnlyList<FileEntryViewModel> toRemove)
    {
        if (toRemove.Count == 0)
        {
            return;
        }

        var firstRemovedIdx = Entries.IndexOf(toRemove[0]);

        _suppressSelectionNotifications = true;
        try
        {
            foreach (var item in toRemove)
            {
                _cutPendingPaths.Remove(item.FullPath);
                _allEntries.Remove(item);
                Entries.Remove(item);
            }

            var nextSelection = firstRemovedIdx >= 0 && firstRemovedIdx < Entries.Count
                ? Entries[firstRemovedIdx]
                : Entries.LastOrDefault(e => !e.IsParentLink);

            foreach (var entry in _allEntries)
            {
                entry.SetSelectedSilent(false);
            }

            if (nextSelection is not null && !nextSelection.IsParentLink)
            {
                nextSelection.SetSelectedSilent(true);
                SelectedEntry = nextSelection;
            }
            else
            {
                SelectedEntry = null;
            }
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        RefreshSelectionState();
        UpdateDirectoryStatsText();
        SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
    }

    // ─── Cut / Copy / Paste / Duplicate / Move To / Copy To ───────────────────

    private void CopySelectedToClipboard()
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        if (IsInsideArchive && TryParseArchiveVirtualPath(CurrentDirectory, out var archiveDiskPath, out _))
        {
            _ = CopySelectedFromArchiveToClipboardAsync(archiveDiskPath, selected);
            return;
        }

        ClearCutPendingVisuals();
        if (TrySetClipboardFileDrop(selected.Select(e => e.FullPath), isMove: false))
        {
            _shell.SetStatusPhase("Copied to Clipboard", $"{selected.Count} item(s)");
            LiveTerminalBus.Info($"Copied {selected.Count} item(s) to clipboard.");
            PasteEntriesCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task CopySelectedFromArchiveToClipboardAsync(string archiveDiskPath, IReadOnlyList<FileEntryViewModel> selected)
    {
        var indices = CollectVirtualArchiveEntryIndices(selected);
        if (indices.Count == 0) return;

        var stagingRoot = Path.Combine(Path.GetTempPath(), "WAOM_ArchiveClip", Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(stagingRoot);
        var password = ResolveArchivePassword(archiveDiskPath);

        ArchiveBatchResult? result = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await RunExplorerOperationAsync(
                $"Copying {selected.Count} item(s) from {Path.GetFileName(archiveDiskPath)}",
                async (progress, ct) =>
                {
                    result = await ArchiveEngineService.ExtractBatchAsync(
                        [archiveDiskPath],
                        stagingRoot,
                        ArchiveExtractionMode.MergeIntoSingleFolder,
                        FileCollisionBehavior.Overwrite,
                        password,
                        indices,
                        progress,
                        ct);
                });

            if (result is { PasswordRequired: true })
            {
                InvalidateCachedPassword(archiveDiskPath);
                var entered = PromptAndCacheArchivePassword(
                    archiveDiskPath,
                    attempt == 0 ? null : "Incorrect password — please try again.");
                if (entered is null) return;
                password = entered;
                continue;
            }
            break;
        }

        if (result is null || result.FailedCount > 0) return;

        // Collect top-level staged paths corresponding to the selected items inside the archive
        var stagedTargets = new List<string>();
        foreach (var item in selected)
        {
            var rel = (item.ArchiveInternalPath ?? item.Name).Trim('/').Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.Combine(stagingRoot, rel);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                stagedTargets.Add(candidate);
            }
        }
        if (stagedTargets.Count == 0)
        {
            stagedTargets.AddRange(Directory.EnumerateFileSystemEntries(stagingRoot));
        }

        if (stagedTargets.Count > 0 && TrySetClipboardFileDrop(stagedTargets, isMove: false))
        {
            _shell.SetStatusPhase("Copied from Archive", $"{stagedTargets.Count} item(s) ready to Ctrl+V paste");
            LiveTerminalBus.Success($"Copied {stagedTargets.Count} item(s) from '{Path.GetFileName(archiveDiskPath)}' to clipboard — press Ctrl+V in any folder to paste!");
            PasteEntriesCommand.RaiseCanExecuteChanged();
        }
    }

    private string? ResolveArchivePassword(string archiveDiskPath)
    {
        var key = Path.GetFullPath(archiveDiskPath);
        if (_archivePasswords.TryGetValue(key, out var memPw))
        {
            return memPw;
        }

        var saved = ArchivePasswordStore.TryGetSavedPassword(key);
        if (!string.IsNullOrEmpty(saved))
        {
            _archivePasswords[key] = saved;
            return saved;
        }

        return null;
    }

    private string? PromptAndCacheArchivePassword(string archiveDiskPath, string? subtitle = null)
    {
        var key = Path.GetFullPath(archiveDiskPath);
        var prompted = ArchivePasswordDialog.PromptWithRemember(
            GetOwnerWindow(),
            Path.GetFileName(key),
            subtitle);
        if (prompted is null) return null;

        _archivePasswords[key] = prompted.Value.Password;
        if (prompted.Value.Remember)
        {
            ArchivePasswordStore.SavePassword(key, prompted.Value.Password);
        }
        return prompted.Value.Password;
    }

    private void InvalidateCachedPassword(string archiveDiskPath)
    {
        var key = Path.GetFullPath(archiveDiskPath);
        _archivePasswords.Remove(key);
        ArchivePasswordStore.ForgetPassword(key);
    }

    private void CutSelectedToClipboard()
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        ClearCutPendingVisuals();
        foreach (var item in selected)
        {
            _cutPendingPaths.Add(item.FullPath);
            item.IsCutPending = true;
        }

        if (TrySetClipboardFileDrop(selected.Select(e => e.FullPath), isMove: true))
        {
            _shell.SetStatusPhase("Cut to Clipboard", $"{selected.Count} item(s)");
            LiveTerminalBus.Info($"Cut {selected.Count} item(s) to clipboard (pending move).");
            PasteEntriesCommand.RaiseCanExecuteChanged();
        }
    }

    private void ClearCutPendingVisuals()
    {
        _cutPendingPaths.Clear();
        foreach (var item in _allEntries)
        {
            item.IsCutPending = false;
        }
    }

    private static bool TrySetClipboardFileDrop(IEnumerable<string> paths, bool isMove)
    {
        try
        {
            var dropList = new StringCollection();
            foreach (var p in paths)
            {
                dropList.Add(p);
            }

            if (dropList.Count == 0)
            {
                return false;
            }

            var data = new DataObject();
            data.SetFileDropList(dropList);
            // Windows Shell Preferred DropEffect: 2 = DROPEFFECT_MOVE, 5 = DROPEFFECT_COPY | DROPEFFECT_LINK
            var dropEffect = BitConverter.GetBytes(isMove ? 2 : 5);
            data.SetData("Preferred DropEffect", new MemoryStream(dropEffect));
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Clipboard unavailable: {ex.Message}");
            return false;
        }
    }

    private static bool SafeClipboardHasFileDrop()
    {
        try
        {
            return Clipboard.ContainsFileDropList();
        }
        catch
        {
            return false;
        }
    }

    private async Task PasteFromClipboardAsync()
    {
        if (!HasValidCurrentDirectory())
        {
            return;
        }

        List<string> sources = [];
        var isMove = false;

        try
        {
            var dataObj = Clipboard.GetDataObject();
            if (dataObj is null)
            {
                return;
            }

            if (dataObj.GetData(DataFormats.FileDrop) is string[] dropArray)
            {
                sources.AddRange(dropArray.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var list = Clipboard.GetFileDropList();
                foreach (string? item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        sources.Add(item);
                    }
                }
            }

            if (dataObj.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var bytes = ms.ToArray();
                var effect = BitConverter.ToInt32(bytes, 0);
                isMove = (effect & 2) == 2 && (effect & 1) == 0;
            }
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Could not read clipboard: {ex.Message}");
            return;
        }

        if (sources.Count == 0)
        {
            return;
        }

        if (!isMove && _cutPendingPaths.Count > 0 && sources.All(s => _cutPendingPaths.Contains(s)))
        {
            isMove = true;
        }

        var targetDir = CurrentDirectory;
        var collision = ResolveCollisionBehaviorWithPrompt(sources, targetDir, isMove);
        if (collision is null)
        {
            return;
        }

        FileOperationBatchResult? result = null;
        var opKind = isMove ? "Move" : "Copy";
        var opTitle = isMove ? $"Moving {sources.Count} item(s)" : $"Copying {sources.Count} item(s)";

        using (SuppressWatcherScope())
        {
            result = await RunFileTransferWithLivePopupAsync(
                operationKind: opKind,
                operationTitle: opTitle,
                initialSubtitle: $"Destination: {targetDir}",
                outputFolder: targetDir,
                work: (progress, ct) => FileManagementService.CopyOrMoveEntriesAsync(
                    sources,
                    targetDir,
                    isMove,
                    collision.Value,
                    progress,
                    ct));
        }

        if (result is null)
        {
            return;
        }

        if (isMove && result.SucceededCount > 0)
        {
            ClearCutPendingVisuals();
            try { Clipboard.Clear(); } catch { }
            PasteEntriesCommand.RaiseCanExecuteChanged();
        }

        if (result.SucceededCount > 0 && result.CreatedOrUpdatedPaths.Count > 0)
        {
            RecordTransferUndo(isMove, sources, result.CreatedOrUpdatedPaths);
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                opKind,
                $"{(isMove ? "Moved" : "Copied")} {result.SucceededCount} item(s) into '{targetDir}'.",
                targetDir), echoToTerminal: false);
        }

        await ReconcileCurrentDirectoryAsync(result.CreatedOrUpdatedPaths);
    }

    private async Task DuplicateSelectedAsync()
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        var paths = selected.Select(e => e.FullPath).ToList();
        FileOperationBatchResult? result = null;

        using (SuppressWatcherScope())
        {
            result = await RunFileTransferWithLivePopupAsync(
                operationKind: "Duplicate",
                operationTitle: $"Duplicating {paths.Count} item(s)",
                initialSubtitle: $"Folder: {CurrentDirectory}",
                outputFolder: CurrentDirectory,
                work: (_, ct) => FileManagementService.DuplicateEntriesAsync(paths, ct));
        }

        if (result is null)
        {
            return;
        }

        if (result.SucceededCount > 0 && result.CreatedOrUpdatedPaths.Count > 0)
        {
            RecordTransferUndo(isMove: false, paths, result.CreatedOrUpdatedPaths);
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                "Duplicate",
                $"Duplicated {result.SucceededCount} item(s) in '{CurrentDirectory}'.",
                CurrentDirectory), echoToTerminal: false);
        }

        await ReconcileCurrentDirectoryAsync(result.CreatedOrUpdatedPaths);
    }

    private async Task TransferSelectedToFolderAsync(bool isMove)
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0)
        {
            return;
        }

        var initialDir = HasValidCurrentDirectory()
            ? CurrentDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var destDir = WaomFolderPickerDialog.PickFolder(
            GetOwnerWindow(),
            title: isMove ? "WAOM — Move Selected Items To..." : "WAOM — Copy Selected Items To...",
            initialDirectory: initialDir,
            confirmButtonText: isMove ? "Move Here" : "Copy Here");

        if (string.IsNullOrWhiteSpace(destDir))
        {
            return;
        }

        var paths = selected.Select(e => e.FullPath).ToList();
        var collision = ResolveCollisionBehaviorWithPrompt(paths, destDir, isMove);
        if (collision is null)
        {
            return;
        }

        FileOperationBatchResult? result = null;
        var opKind = isMove ? "Move" : "Copy";
        var opTitle = isMove ? $"Moving {paths.Count} item(s)" : $"Copying {paths.Count} item(s)";

        using (SuppressWatcherScope())
        {
            result = await RunFileTransferWithLivePopupAsync(
                operationKind: opKind,
                operationTitle: opTitle,
                initialSubtitle: $"Destination: {destDir}",
                outputFolder: destDir,
                work: (progress, ct) => FileManagementService.CopyOrMoveEntriesAsync(
                    paths,
                    destDir,
                    isMove,
                    collision.Value,
                    progress,
                    ct));
        }

        if (result is null)
        {
            return;
        }

        if (result.SucceededCount > 0 && result.CreatedOrUpdatedPaths.Count > 0)
        {
            RecordTransferUndo(isMove, paths, result.CreatedOrUpdatedPaths);
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                opKind,
                $"{(isMove ? "Moved" : "Copied")} {result.SucceededCount} item(s) to '{destDir}'.",
                destDir), echoToTerminal: false);
        }

        await ReconcileCurrentDirectoryAsync(
            string.Equals(Path.TrimEndingDirectorySeparator(destDir), Path.TrimEndingDirectorySeparator(CurrentDirectory), StringComparison.OrdinalIgnoreCase)
                ? result.CreatedOrUpdatedPaths
                : null);
    }

    private async Task<FileOperationBatchResult?> RunFileTransferWithLivePopupAsync(
        string operationKind,
        string operationTitle,
        string initialSubtitle,
        string outputFolder,
        Func<IProgress<OperationProgress>, CancellationToken, Task<FileOperationBatchResult>> work)
    {
        using var localCts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        OperationReportWindow? popup = null;
        long lastReportedBytes = 0;

        _shell.RunOnUiThread(() =>
        {
            popup = new OperationReportWindow(
                operationTitle,
                initialSubtitle,
                onCancelRequested: () =>
                {
                    try { localCts.Cancel(); } catch { }
                    if (_shell.CancelOperationCommand.CanExecute(null))
                    {
                        _shell.CancelOperationCommand.Execute(null);
                    }
                });
            var owner = GetOwnerWindow();
            if (owner is not null && owner.IsLoaded) popup.Owner = owner;
            popup.Show();
        });

        FileOperationBatchResult? result = null;
        var cancelled = false;
        Exception? fatal = null;

        try
        {
            await RunExplorerOperationAsync(
                operationTitle,
                async (shellProgress, shellCt) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(localCts.Token, shellCt);
                    var combinedProgress = new Progress<OperationProgress>(p =>
                    {
                        if (p.ProcessedBytes > lastReportedBytes)
                        {
                            Interlocked.Exchange(ref lastReportedBytes, p.ProcessedBytes);
                        }
                        shellProgress?.Report(p);
                        _shell.RunOnUiThread(() => popup?.UpdateLiveProgress(p));
                    });
                    result = await work(combinedProgress, linked.Token);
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
            if (popup is null) return;
            if (cancelled || localCts.IsCancellationRequested)
            {
                popup.TransitionToCancelledOrError(operationTitle, $"{operationTitle} was cancelled by user.", isCancelled: true);
            }
            else if (fatal is not null)
            {
                popup.TransitionToCancelledOrError(operationTitle, fatal.Message, isCancelled: false);
            }
            else if (result is not null)
            {
                var report = OperationReportFactory.FromFileTransferResult(
                    operationKind,
                    operationTitle,
                    result.SucceededCount,
                    result.SkippedCount,
                    result.FailedCount,
                    Interlocked.Read(ref lastReportedBytes),
                    result.Errors,
                    outputFolder,
                    sw.Elapsed);
                popup.TransitionToFinalReport(report);
            }
            else
            {
                popup.Close();
            }
        });

        return result;
    }

    // ─── Archive Compress, Browse, Test & Multi-Archive Extract (Wave 5) ─────

    private void BrowseSelectedArchive()
    {
        var selected = GetSelectedArchivePathsOnDisk();
        if (selected.Count != 1)
        {
            return;
        }

        _ = NavigateToAsync(BuildArchiveVirtualPath(selected[0], string.Empty), recordHistory: true);
    }

    private async Task CompressSelectedAsync(ArchiveOutputFormat initialFormat)
    {
        var selected = GetActionableSelection();
        if (selected.Count == 0 || !HasValidCurrentDirectory())
        {
            return;
        }

        var defaultStem = selected.Count == 1
            ? (selected[0].IsDirectory
                ? Path.GetFileName(selected[0].FullPath.TrimEnd('\\', '/'))
                : Path.GetFileNameWithoutExtension(selected[0].FullPath))
            : Path.GetFileName(CurrentDirectory.TrimEnd('\\', '/'));

        if (string.IsNullOrWhiteSpace(defaultStem))
        {
            defaultStem = "archive";
        }

        var paths = selected.Select(e => e.FullPath).ToList();
        var options = ArchiveCompressDialog.Prompt(
            GetOwnerWindow(),
            paths,
            CurrentDirectory,
            defaultStem,
            initialFormat);

        if (options is null)
        {
            return;
        }

        ArchiveBatchResult? result = null;
        var sw = Stopwatch.StartNew();
        var opTitle = $"Compressing {Path.GetFileName(options.OutputPath)}";
        var outputFolder = Path.GetDirectoryName(options.OutputPath) ?? CurrentDirectory;

        using (SuppressWatcherScope())
        {
            result = await RunArchiveOperationWithLivePopupAsync(
                operationKind: "Archive Compression",
                operationTitle: opTitle,
                initialSubtitle: $"{paths.Count} item(s) → {options.Format} ({options.Level})",
                outputFolder: outputFolder,
                work: (progress, ct) => ArchiveEngineService.CreateArchiveAsync(paths, options, progress, ct));
        }
        sw.Stop();

        if (result is null)
        {
            return;
        }

        if (result.ArchivesProcessed > 0)
        {
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                "Archive",
                $"Created '{Path.GetFileName(options.OutputPath)}' ({result.EntriesProcessed} file(s), {ByteSizeFormatter.Format(result.TotalBytes)}).",
                options.OutputPath), echoToTerminal: false);
        }

        await ReconcileCurrentDirectoryAsync(result.CreatedPaths);
    }

    private async Task ExtractSelectedArchiveAsync(ArchiveExtractionMode defaultMode, bool promptDestination)
    {
        List<string> archivePaths;
        HashSet<int>? specificIndices = null;
        string defaultBaseDir;
        var mode = defaultMode;

        if (IsInsideArchive && TryParseArchiveVirtualPath(CurrentDirectory, out var currentArchive, out _))
        {
            archivePaths = [currentArchive];
            defaultBaseDir = Path.GetDirectoryName(currentArchive) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var selectedVirtual = GetActionableSelection();
            if (selectedVirtual.Count > 0)
            {
                specificIndices = CollectVirtualArchiveEntryIndices(selectedVirtual);
            }
        }
        else
        {
            archivePaths = GetSelectedArchivePathsOnDisk();
            if (archivePaths.Count == 0)
            {
                return;
            }
            defaultBaseDir = CurrentDirectory;
        }

        var groups = ArchiveVolumeGrouper.GroupSelectedArchives(archivePaths);
        if (groups.Count == 0)
        {
            return;
        }

        // Fast fail on missing split-volume parts before prompting user for destination
        var missingLines = groups
            .Where(g => g.MissingParts.Count > 0)
            .Select(g => $"• {Path.GetFileName(g.AnchorPath)}: missing {string.Join(", ", g.MissingParts)}")
            .ToList();
        if (missingLines.Count > 0)
        {
            MessageBox.Show(
                GetOwnerWindow(),
                $"Cannot extract split archive because required volume part(s) are missing:\n\n{string.Join("\n", missingLines)}",
                "Missing Split Archive Part(s)",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        string destinationDir;
        if (promptDestination)
        {
            var title = groups.Count == 1
                ? $"WAOM — Extract '{Path.GetFileName(groups[0].AnchorPath)}' To..."
                : $"WAOM — Extract {groups.Count} Archive(s) To...";

            var picked = WaomFolderPickerDialog.PickFolder(
                GetOwnerWindow(),
                title: title,
                initialDirectory: defaultBaseDir,
                confirmButtonText: "Extract Here");

            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            destinationDir = picked;

            if (!IsInsideArchive && groups.Count > 1)
            {
                var chosenMode = ArchivePasswordDialog.PromptExtractionMode(GetOwnerWindow(), groups.Count, destinationDir);
                if (chosenMode is null)
                {
                    return;
                }
                mode = chosenMode.Value;
            }
        }
        else
        {
            destinationDir = defaultBaseDir;
        }

        // Reuse any cached session or DPAPI-remembered password for the anchor archive
        var password = ResolveArchivePassword(groups[0].AnchorPath);

        // Pre-flight collision check (Replace / Keep Both / Skip / Cancel)
        var collisionBehavior = FileCollisionBehavior.Overwrite;
        var (conflictCount, firstConflict, pwNeededForPrecheck) = await Task.Run(() =>
            ArchiveEngineService.CountPotentialCollisions(archivePaths, destinationDir, mode, password, specificIndices));

        if (pwNeededForPrecheck)
        {
            InvalidateCachedPassword(groups[0].AnchorPath);
            var entered = PromptAndCacheArchivePassword(groups[0].AnchorPath);
            if (entered is null)
            {
                return;
            }
            password = entered;

            (conflictCount, firstConflict, _) = await Task.Run(() =>
                ArchiveEngineService.CountPotentialCollisions(archivePaths, destinationDir, mode, password, specificIndices));
        }

        if (conflictCount > 0)
        {
            var choice = FileConflictDialog.Prompt(
                GetOwnerWindow(),
                isMove: false,
                destinationDirectory: destinationDir,
                conflictingNames: conflictCount == 1
                    ? [firstConflict ?? "existing file"]
                    : [$"{firstConflict ?? "existing file"} (and {conflictCount - 1} other file(s))"]);
            if (choice is null)
            {
                return;
            }
            collisionBehavior = choice.Value;
        }

        ArchiveBatchResult? result = null;
        var label = groups.Count == 1
            ? $"Extracting {Path.GetFileName(groups[0].AnchorPath)}"
            : $"Extracting {groups.Count} archives ({(mode == ArchiveExtractionMode.MergeIntoSingleFolder ? "Merge" : "Subfolders")})";

        for (var attempt = 0; attempt < 3; attempt++)
        {
            using (SuppressWatcherScope())
            {
                result = await RunArchiveOperationWithLivePopupAsync(
                    operationKind: "Archive Extraction",
                    operationTitle: label,
                    initialSubtitle: $"Destination: {destinationDir}",
                    outputFolder: destinationDir,
                    work: (progress, ct) => ArchiveEngineService.ExtractBatchAsync(
                        archivePaths,
                        destinationDir,
                        mode,
                        collisionBehavior,
                        password,
                        specificIndices,
                        progress,
                        ct));
            }

            if (result is { PasswordRequired: true })
            {
                InvalidateCachedPassword(groups[0].AnchorPath);
                var entered = PromptAndCacheArchivePassword(
                    groups[0].AnchorPath,
                    attempt == 0 ? null : "Incorrect password — please try again.");
                if (entered is null)
                {
                    return;
                }
                password = entered;
                continue;
            }

            break;
        }

        if (result is null)
        {
            return;
        }

        if (result.FailedCount == 0)
        {
            var summary = groups.Count == 1
                ? $"Extracted '{Path.GetFileName(groups[0].AnchorPath)}' ({result.EntriesProcessed} file(s), {result.SkippedCount} skipped) into '{destinationDir}'."
                : $"Extracted {result.ArchivesProcessed} archive(s) ({result.EntriesProcessed} file(s), {result.SkippedCount} skipped) into '{destinationDir}'.";
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                "Extract",
                summary,
                destinationDir), echoToTerminal: false);
            _shell.SetStatusPhase("Extraction Complete", summary);
        }

        if (!IsInsideArchive)
        {
            var highlight = mode == ArchiveExtractionMode.SubfolderPerArchive
                ? groups.Select(g => Path.Combine(destinationDir, g.SuggestedSubfolderName)).ToList()
                : result.CreatedPaths.Take(20).ToList();
            await ReconcileCurrentDirectoryAsync(highlight);
        }
    }

    private async Task<ArchiveBatchResult?> RunArchiveOperationWithLivePopupAsync(
        string operationKind,
        string operationTitle,
        string initialSubtitle,
        string outputFolder,
        Func<IProgress<OperationProgress>, CancellationToken, Task<ArchiveBatchResult>> work)
    {
        using var localCts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        OperationReportWindow? popup = null;

        _shell.RunOnUiThread(() =>
        {
            popup = new OperationReportWindow(
                operationTitle,
                initialSubtitle,
                onCancelRequested: () =>
                {
                    try { localCts.Cancel(); } catch { }
                    if (_shell.CancelOperationCommand.CanExecute(null))
                    {
                        _shell.CancelOperationCommand.Execute(null);
                    }
                });
            var owner = GetOwnerWindow();
            if (owner is not null && owner.IsLoaded) popup.Owner = owner;
            popup.Show();
        });

        ArchiveBatchResult? result = null;
        var cancelled = false;
        Exception? fatal = null;

        try
        {
            await RunExplorerOperationAsync(
                operationTitle,
                async (shellProgress, shellCt) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(localCts.Token, shellCt);
                    var combinedProgress = new Progress<OperationProgress>(p =>
                    {
                        shellProgress?.Report(p);
                        _shell.RunOnUiThread(() => popup?.UpdateLiveProgress(p));
                    });
                    result = await work(combinedProgress, linked.Token);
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
            if (popup is null) return;
            if (result is { PasswordRequired: true })
            {
                // Close quietly so password prompt can appear cleanly before retry
                popup.Close();
                return;
            }
            if (cancelled || localCts.IsCancellationRequested)
            {
                popup.TransitionToCancelledOrError(operationTitle, $"{operationTitle} was cancelled by user.", isCancelled: true);
            }
            else if (fatal is not null)
            {
                popup.TransitionToCancelledOrError(operationTitle, fatal.Message, isCancelled: false);
            }
            else if (result is not null)
            {
                var report = OperationReportFactory.FromArchiveBatchResult(
                    operationKind, operationTitle, result, outputFolder, sw.Elapsed);
                popup.TransitionToFinalReport(report);
            }
            else
            {
                popup.Close();
            }
        });

        return result;
    }

    private async Task TestSelectedArchivesAsync()
    {
        var archivePaths = GetSelectedArchivePathsOnDisk();
        if (archivePaths.Count == 0)
        {
            return;
        }

        var groups = ArchiveVolumeGrouper.GroupSelectedArchives(archivePaths);
        var password = ResolveArchivePassword(groups[0].AnchorPath);

        List<ArchiveTestResult>? results = null;
        await RunExplorerOperationAsync(
            $"Testing {groups.Count} archive(s) (CRC/SHA)",
            async (progress, ct) =>
            {
                results = await ArchiveEngineService.TestArchivesAsync(archivePaths, password, progress, ct);
            });

        if (results is null || results.Count == 0)
        {
            return;
        }

        var passed = results.Count(r => r.Passed);
        var failed = results.Count - passed;
        var lines = results.Select(r =>
            $"{(r.Passed ? "✓ PASS" : "✕ FAIL")}  {Path.GetFileName(r.ArchivePath)}\n       {r.Message}");

        MessageBox.Show(
            GetOwnerWindow(),
            $"Archive Integrity Test Results ({passed}/{results.Count} passed):\n\n{string.Join("\n\n", lines)}",
            failed == 0 ? "Archive Test Passed" : "Archive Test Found Errors",
            MessageBoxButton.OK,
            failed == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private HashSet<int> CollectVirtualArchiveEntryIndices(IReadOnlyList<FileEntryViewModel> selectedEntries)
    {
        var indices = new HashSet<int>();
        foreach (var item in selectedEntries)
        {
            if (item.IsDirectory)
            {
                var prefix = (item.ArchiveInternalPath ?? string.Empty).Trim('/');
                if (!string.IsNullOrEmpty(prefix))
                {
                    var folderPrefix = prefix + "/";
                    foreach (var arcEntry in _cachedArchiveEntries)
                    {
                        var norm = arcEntry.InternalPath.TrimStart('/');
                        if (norm.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                            norm.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            indices.Add(arcEntry.Index);
                        }
                    }
                }
            }
            else if (item.ArchiveEntryIndex >= 0)
            {
                indices.Add(item.ArchiveEntryIndex);
            }
        }
        return indices;
    }

    // ─── Properties Modal ─────────────────────────────────────────────────────

    private void ShowPropertiesDialog()
    {
        var selected = GetActionableSelection();
        IReadOnlyList<string> paths = selected.Count > 0
            ? selected.Select(e => e.FullPath).ToList()
            : (HasValidCurrentDirectory() ? [CurrentDirectory] : []);

        if (paths.Count == 0)
        {
            return;
        }

        var win = new FilePropertiesWindow(paths, OnPropertiesAttributesApplied)
        {
            Owner = GetOwnerWindow()
        };
        win.ShowDialog();
    }

    private void OnPropertiesAttributesApplied(string fullPath, bool isReadOnly, bool isHidden)
    {
        var match = _allEntries.FirstOrDefault(e => e.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        var updatedInfo = BuildEntryInfo(fullPath);
        if (updatedInfo is not null)
        {
            match.UpdateInfo(updatedInfo, preserveDirectorySize: true);
            ApplyFilterAndSortInPlace();
        }
    }

    // ─── Live Directory Watcher & Incremental Reconciliation ──────────────────

    private void RebindDirectoryWatcher(string directoryPath)
    {
        lock (_watcherLock)
        {
            DisposeWatcherLocked();

            while (_watcherEvents.TryDequeue(out _))
            {
            }

            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                return;
            }

            try
            {
                var fsw = new FileSystemWatcher(directoryPath)
                {
                    InternalBufferSize = 65536,
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName
                                 | NotifyFilters.DirectoryName
                                 | NotifyFilters.Attributes
                                 | NotifyFilters.Size
                                 | NotifyFilters.LastWrite
                };

                fsw.Created += OnWatcherFileSystemEvent;
                fsw.Deleted += OnWatcherFileSystemEvent;
                fsw.Changed += OnWatcherFileSystemEvent;
                fsw.Renamed += OnWatcherRenamedEvent;
                fsw.Error += OnWatcherError;
                fsw.EnableRaisingEvents = true;

                _watcher = fsw;
            }
            catch
            {
                // Ignore watch errors on restricted or virtual filesystem paths
            }
        }
    }

    private void DisposeWatcherLocked()
    {
        if (_watcher is not null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnWatcherFileSystemEvent;
                _watcher.Deleted -= OnWatcherFileSystemEvent;
                _watcher.Changed -= OnWatcherFileSystemEvent;
                _watcher.Renamed -= OnWatcherRenamedEvent;
                _watcher.Error -= OnWatcherError;
                _watcher.Dispose();
            }
            catch
            {
            }

            _watcher = null;
        }
    }

    private void OnWatcherFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        EnqueueWatcherSignal(e.FullPath);
    }

    private void OnWatcherRenamedEvent(object sender, RenamedEventArgs e)
    {
        EnqueueWatcherSignal(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        EnqueueWatcherSignal("*");
    }

    private void EnqueueWatcherSignal(string path)
    {
        if (_disposed || Volatile.Read(ref _internalMutationDepth) > 0)
        {
            return;
        }

        _watcherEvents.Enqueue(path);
        if (Interlocked.Exchange(ref _watcherDebounceScheduled, 1) == 0)
        {
            try
            {
                _watcherDebounceTimer.Change(220, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnWatcherDebounceElapsed()
    {
        Interlocked.Exchange(ref _watcherDebounceScheduled, 0);
        if (_disposed)
        {
            return;
        }

        var hasEvents = false;
        while (_watcherEvents.TryDequeue(out _))
        {
            hasEvents = true;
        }

        if (!hasEvents)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = dispatcher.InvokeAsync(() => _ = ReconcileCurrentDirectoryAsync(), DispatcherPriority.Background);
    }

    private async Task ReconcileCurrentDirectoryAsync(IReadOnlyList<string>? selectPaths = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            return;
        }

        if (Interlocked.Exchange(ref _reconcileRunning, 1) != 0)
        {
            return;
        }

        try
        {
            var dir = CurrentDirectory;
            var reqId = _navRequestId;

            if (!Directory.Exists(dir))
            {
                // Current directory was deleted externally — navigate gracefully to nearest existing parent
                var candidate = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir));
                while (!string.IsNullOrEmpty(candidate) && !Directory.Exists(candidate))
                {
                    candidate = Path.GetDirectoryName(candidate);
                }

                if (string.IsNullOrEmpty(candidate) || !Directory.Exists(candidate))
                {
                    var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    candidate = Directory.Exists(profile) ? profile : Path.GetPathRoot(dir) ?? "C:\\";
                }

                LiveTerminalBus.Warn($"Current directory '{dir}' no longer exists; navigating to '{candidate}'.");
                await NavigateToAsync(candidate, recordHistory: false);
                return;
            }

            var freshItems = await Task.Run(
                () => FileInspectorService.ListDirectory(dir, showHidden: true, filterText: null, "Name", CancellationToken.None));

            if (_disposed || reqId != _navRequestId || !string.Equals(CurrentDirectory, dir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            List<FileEntryViewModel> newDirsToMeasure = [];
            HashSet<string>? selectSet = selectPaths is { Count: > 0 }
                ? new HashSet<string>(selectPaths.Select(p => Path.TrimEndingDirectorySeparator(p)), StringComparer.OrdinalIgnoreCase)
                : null;

            _shell.RunOnUiThread(() =>
            {
                if (_disposed || reqId != _navRequestId || !string.Equals(CurrentDirectory, dir, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var existingByPath = new Dictionary<string, FileEntryViewModel>(StringComparer.OrdinalIgnoreCase);
                foreach (var existing in _allEntries)
                {
                    existingByPath[existing.FullPath] = existing;
                }

                var nextAll = new List<FileEntryViewModel>(freshItems.Count);
                var selectedNewEntries = new List<FileEntryViewModel>();

                foreach (var info in freshItems)
                {
                    if (existingByPath.TryGetValue(info.FullPath, out var existing))
                    {
                        var preserveDirSize = existing.IsDirectory && !existing.IsParentLink && !existing.IsSymlink;
                        existing.UpdateInfo(info, preserveDirSize);
                        existing.IsCutPending = _cutPendingPaths.Contains(info.FullPath);
                        nextAll.Add(existing);

                        if (selectSet is not null && selectSet.Contains(Path.TrimEndingDirectorySeparator(info.FullPath)))
                        {
                            selectedNewEntries.Add(existing);
                        }
                    }
                    else
                    {
                        var vm = new FileEntryViewModel(info, OnEntrySelectionChanged)
                        {
                            IsCutPending = _cutPendingPaths.Contains(info.FullPath)
                        };
                        nextAll.Add(vm);

                        if (info.IsDirectory && !info.IsParentLink && !info.IsSymlink)
                        {
                            newDirsToMeasure.Add(vm);
                        }

                        if (selectSet is not null && selectSet.Contains(Path.TrimEndingDirectorySeparator(info.FullPath)))
                        {
                            selectedNewEntries.Add(vm);
                        }
                    }
                }

                _allEntries.Clear();
                _allEntries.AddRange(nextAll);

                if (selectedNewEntries.Count > 0)
                {
                    _suppressSelectionNotifications = true;
                    try
                    {
                        foreach (var item in _allEntries)
                        {
                            item.SetSelectedSilent(selectedNewEntries.Contains(item));
                        }

                        ApplyFilterAndSortInPlace(resetSelectionIfMissing: false);
                        SelectedEntry = selectedNewEntries[0];
                        ScrollEntryIntoViewRequested?.Invoke(this, selectedNewEntries[0]);
                    }
                    finally
                    {
                        _suppressSelectionNotifications = false;
                    }

                    RefreshSelectionState();
                    SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    ApplyFilterAndSortInPlace();
                }
            });

            if (newDirsToMeasure.Count > 0)
            {
                var sizeToken = _dirSizeCts?.Token ?? CancellationToken.None;
                _ = ComputeFolderSizesInBackgroundAsync(newDirsToMeasure, reqId, sizeToken);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconcileRunning, 0);
        }
    }

    private IDisposable SuppressWatcherScope()
    {
        Interlocked.Increment(ref _internalMutationDepth);
        return new WatcherSuppressionScope(this);
    }

    private sealed class WatcherSuppressionScope(FileExplorerViewModel owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._internalMutationDepth);
            }
        }
    }

    // ─── Preview, SHA-256, Breadcrumbs & Shell Helpers ────────────────────────

    private async Task LoadPreviewAsync(string filePath)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var token = _previewCts.Token;
        var reqId = Interlocked.Increment(ref _previewRequestId);

        PreviewHeader = "Loading preview...";
        PreviewContent = string.Empty;

        try
        {
            var result = await FileInspectorService.ReadFilePreviewAsync(filePath, token);
            if (reqId != _previewRequestId || token.IsCancellationRequested)
            {
                return;
            }

            _shell.RunOnUiThread(() =>
            {
                PreviewHeader = result.SummaryHeader;
                PreviewContent = result.Content;
            });
        }
        catch (OperationCanceledException)
        {
            // Ignore cancelled preview
        }
    }

    private async Task ComputeSha256ForSelectedAsync()
    {
        if (SelectedEntry is null || SelectedEntry.IsDirectory)
        {
            return;
        }

        var path = SelectedEntry.FullPath;
        _hashCts?.Cancel();
        _hashCts?.Dispose();
        _hashCts = new CancellationTokenSource();
        IsHashing = true;
        Sha256Text = "Computing SHA-256...";

        try
        {
            var hash = await FileInspectorService.ComputeSha256Async(path, _hashCts.Token);
            Sha256Text = $"SHA-256: {hash}";
        }
        catch (OperationCanceledException)
        {
            Sha256Text = string.Empty;
        }
        catch (Exception ex)
        {
            Sha256Text = $"Hash error: {ex.Message}";
        }
        finally
        {
            IsHashing = false;
        }
    }

    // ─── Virtual archive:// Browsing & In-Memory Preview (Wave 5) ─────────────

    public static bool IsArchiveVirtualPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.Trim().StartsWith(ArchiveSchemePrefix, StringComparison.OrdinalIgnoreCase);

    public static string BuildArchiveVirtualPath(string archiveDiskPath, string innerSubDir)
    {
        var cleanInner = (innerSubDir ?? string.Empty).Replace('\\', '/').Trim('/');
        return $"{ArchiveSchemePrefix}{Path.GetFullPath(archiveDiskPath)}|{cleanInner}";
    }

    public static bool TryParseArchiveVirtualPath(string? virtualPath, out string archiveDiskPath, out string innerSubDir)
    {
        archiveDiskPath = string.Empty;
        innerSubDir = string.Empty;
        if (!IsArchiveVirtualPath(virtualPath)) return false;

        var payload = virtualPath!.Trim()[ArchiveSchemePrefix.Length..];
        var sep = payload.IndexOf('|');
        if (sep < 0)
        {
            archiveDiskPath = payload;
            innerSubDir = string.Empty;
        }
        else
        {
            archiveDiskPath = payload[..sep];
            innerSubDir = payload[(sep + 1)..].Replace('\\', '/').Trim('/');
        }
        return !string.IsNullOrWhiteSpace(archiveDiskPath);
    }

    private async Task NavigateToArchiveAsync(string virtualPath, bool recordHistory)
    {
        if (!TryParseArchiveVirtualPath(virtualPath, out var archiveDiskPath, out var innerSubDir))
        {
            return;
        }

        if (!File.Exists(archiveDiskPath))
        {
            DirectoryStatsText = $"Archive not found: {archiveDiskPath}";
            return;
        }

        // Load or reuse cached entries for this archive
        List<ArchiveEntryInfo> allArchiveEntries;
        if (string.Equals(_cachedArchivePath, archiveDiskPath, StringComparison.OrdinalIgnoreCase) &&
            _cachedArchiveEntries.Count > 0)
        {
            allArchiveEntries = _cachedArchiveEntries;
        }
        else
        {
            var pw = ResolveArchivePassword(archiveDiskPath);
            List<ArchiveEntryInfo> loaded = [];
            string? listErr = null;
            bool needsPw = false;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var attemptPw = pw;
                var scan = await Task.Run(() =>
                {
                    var e = ArchiveEngineService.ListEntries(archiveDiskPath, attemptPw, out var pReq, out var err);
                    return (Entries: e, PwReq: pReq, Err: err);
                });

                loaded = scan.Entries;
                needsPw = scan.PwReq;
                listErr = scan.Err;

                if (needsPw)
                {
                    InvalidateCachedPassword(archiveDiskPath);
                    var entered = PromptAndCacheArchivePassword(
                        archiveDiskPath,
                        attempt == 0 ? null : "Incorrect password — please try again.");
                    if (entered is null)
                    {
                        return;
                    }
                    pw = entered;
                    continue;
                }

                break;
            }

            if (!string.IsNullOrWhiteSpace(listErr))
            {
                DirectoryStatsText = $"Archive error: {listErr}";
                MessageBox.Show(GetOwnerWindow(), listErr, "Cannot Open Archive", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _cachedArchivePath = archiveDiskPath;
            _cachedArchiveEntries = loaded;
            allArchiveEntries = loaded;
        }

        var normalizedVirtual = BuildArchiveVirtualPath(archiveDiskPath, innerSubDir);
        var isChangingDir = !string.Equals(CurrentDirectory, normalizedVirtual, StringComparison.OrdinalIgnoreCase);
        if (recordHistory && isChangingDir && !string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            _backStack.Push(CurrentDirectory);
            _forwardStack.Clear();
            NavigateBackCommand.RaiseCanExecuteChanged();
            NavigateForwardCommand.RaiseCanExecuteChanged();
        }

        _navCts?.Cancel();
        _dirSizeCts?.Cancel();
        Interlocked.Increment(ref _navRequestId);
        Volatile.Write(ref _activeSizeTasks, 0);

        // Build immediate children for innerSubDir
        var prefix = string.IsNullOrEmpty(innerSubDir) ? string.Empty : innerSubDir + "/";
        var dirMap = new Dictionary<string, (long TotalSize, DateTimeOffset LastWrite)>(StringComparer.OrdinalIgnoreCase);
        var fileItems = new List<FileEntryViewModel>();

        foreach (var item in allArchiveEntries)
        {
            var p = item.InternalPath.Trim('/');
            if (string.IsNullOrEmpty(p)) continue;

            if (!string.IsNullOrEmpty(prefix))
            {
                if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                p = p[prefix.Length..];
            }

            if (string.IsNullOrEmpty(p)) continue;

            var slash = p.IndexOf('/');
            if (slash >= 0 || item.IsDirectory)
            {
                var childDirName = slash >= 0 ? p[..slash] : p;
                if (string.IsNullOrEmpty(childDirName)) continue;
                if (!dirMap.TryGetValue(childDirName, out var acc))
                {
                    acc = (0L, item.LastWriteUtc);
                }
                dirMap[childDirName] = (
                    acc.TotalSize + (item.IsDirectory ? 0L : Math.Max(0L, item.UncompressedSize)),
                    item.LastWriteUtc > acc.LastWrite ? item.LastWriteUtc : acc.LastWrite);
            }
            else
            {
                var ext = Path.GetExtension(p);
                var info = new FileSystemEntryInfo(
                    Name: p,
                    FullPath: $"{BuildArchiveVirtualPath(archiveDiskPath, string.IsNullOrEmpty(innerSubDir) ? p : $"{innerSubDir}/{p}")}",
                    IsDirectory: false,
                    IsParentLink: false,
                    IsHidden: p.StartsWith('.'),
                    IsSymlink: false,
                    UnixMode: item.IsEncrypted ? "-r--r--r--*" : "-rw-r--r--",
                    WinAttrs: item.IsEncrypted ? "ARC+ENC" : "ARC",
                    SizeBytes: Math.Max(0L, item.UncompressedSize),
                    LastWriteUtc: item.LastWriteUtc,
                    Extension: ext,
                    Attributes: FileAttributes.Archive);
                fileItems.Add(new FileEntryViewModel(info, OnEntrySelectionChanged)
                {
                    IsVirtualArchiveEntry = true,
                    ArchiveEntryIndex = item.Index,
                    ArchiveInternalPath = item.InternalPath
                });
            }
        }

        var parentTarget = string.IsNullOrEmpty(innerSubDir)
            ? (Path.GetDirectoryName(archiveDiskPath) ?? ThisPcPath)
            : BuildArchiveVirtualPath(archiveDiskPath,
                innerSubDir.Contains('/') ? innerSubDir[..innerSubDir.LastIndexOf('/')] : string.Empty);

        var vms = new List<FileEntryViewModel>
        {
            new FileEntryViewModel(new FileSystemEntryInfo(
                Name: "..",
                FullPath: parentTarget,
                IsDirectory: true,
                IsParentLink: true,
                IsHidden: false,
                IsSymlink: false,
                UnixMode: "drwxr-xr-x",
                WinAttrs: "UP",
                SizeBytes: 0,
                LastWriteUtc: DateTimeOffset.MinValue,
                Extension: string.Empty,
                Attributes: FileAttributes.Directory), OnEntrySelectionChanged)
        };

        foreach (var (dirName, stats) in dirMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var childInner = string.IsNullOrEmpty(innerSubDir) ? dirName : $"{innerSubDir}/{dirName}";
            var info = new FileSystemEntryInfo(
                Name: dirName + "/",
                FullPath: BuildArchiveVirtualPath(archiveDiskPath, childInner),
                IsDirectory: true,
                IsParentLink: false,
                IsHidden: dirName.StartsWith('.'),
                IsSymlink: false,
                UnixMode: "drwxr-xr-x",
                WinAttrs: "ARC-DIR",
                SizeBytes: stats.TotalSize,
                LastWriteUtc: stats.LastWrite,
                Extension: string.Empty,
                Attributes: FileAttributes.Directory);
            var vm = new FileEntryViewModel(info, OnEntrySelectionChanged)
            {
                IsVirtualArchiveEntry = true,
                ArchiveInternalPath = childInner
            };
            vm.SetComputedDirectorySize(stats.TotalSize);
            vms.Add(vm);
        }

        vms.AddRange(fileItems);

        _shell.RunOnUiThread(() =>
        {
            StopDirectoryWatcher();
            CurrentDirectory = normalizedVirtual;
            EditablePath = normalizedVirtual;
            RebuildBreadcrumbs(normalizedVirtual);

            _suppressSelectionNotifications = true;
            try
            {
                _allEntries.Clear();
                _allEntries.AddRange(vms);
                ApplyFilterAndSortInPlace(resetSelectionIfMissing: true);
                SelectedEntry = Entries.FirstOrDefault(e => !e.IsParentLink) ?? Entries.FirstOrDefault();
            }
            finally
            {
                _suppressSelectionNotifications = false;
            }

            IsCalculatingSizes = false;
            var totalArcBytes = allArchiveEntries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0L, e.UncompressedSize));
            DirectoryStatsText = $"ARCHIVE VIEW • {dirMap.Count} dir(s), {fileItems.Count} file(s) here • {allArchiveEntries.Count} total ({ByteSizeFormatter.Format(totalArcBytes)})";
            PreviewHeader = $"ARCHIVE  {Path.GetFileName(archiveDiskPath)}  ({allArchiveEntries.Count} entries — zero-extract browse mode)";
            PreviewContent = "Click any file to preview in memory, or select items and click 'Extract To...' to extract selectively.";
            RefreshSelectionState();
            SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    private async Task LoadArchiveEntryPreviewAsync(string archiveDiskPath, FileEntryViewModel entry)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var token = _previewCts.Token;
        var reqId = Interlocked.Increment(ref _previewRequestId);

        PreviewHeader = $"Loading in-memory preview for '{entry.Name}'...";
        PreviewContent = string.Empty;

        var password = ResolveArchivePassword(archiveDiskPath);

        var (bytes, truncated, pwRequired, error) = await Task.Run(
            () => ArchiveEngineService.ExtractSingleEntryToBytes(archiveDiskPath, entry.ArchiveEntryIndex, 256 * 1024, password),
            token);

        if (reqId != _previewRequestId || token.IsCancellationRequested) return;

        if (pwRequired)
        {
            InvalidateCachedPassword(archiveDiskPath);
            var entered = PromptAndCacheArchivePassword(archiveDiskPath);
            if (entered is null)
            {
                PreviewHeader = $"ENCRYPTED  {entry.Name}";
                PreviewContent = "(Password required to preview this archive entry.)";
                return;
            }
            (bytes, truncated, pwRequired, error) = await Task.Run(
                () => ArchiveEngineService.ExtractSingleEntryToBytes(archiveDiskPath, entry.ArchiveEntryIndex, 256 * 1024, entered),
                token);
            if (reqId != _previewRequestId || token.IsCancellationRequested) return;
        }

        if (!string.IsNullOrWhiteSpace(error) || bytes is null)
        {
            PreviewHeader = $"ARCHIVE PREVIEW  {entry.Name}";
            PreviewContent = error ?? "(Unable to preview entry.)";
            return;
        }

        var (header, content) = FormatInMemoryPreview(entry.Name, bytes, entry.SizeBytes, truncated);
        _shell.RunOnUiThread(() =>
        {
            PreviewHeader = header;
            PreviewContent = content;
        });
    }

    private static (string Header, string Content) FormatInMemoryPreview(
        string entryName,
        byte[] bytes,
        long fullSize,
        bool truncated)
    {
        if (bytes.Length == 0)
        {
            return ($"ARCHIVE TEXT  {entryName} (0 B)", "(Empty file)");
        }

        var isBinary = false;
        var checkLen = Math.Min(bytes.Length, 4096);
        var controlCount = 0;
        for (var i = 0; i < checkLen; i++)
        {
            var b = bytes[i];
            if (b == 0)
            {
                isBinary = true;
                break;
            }
            if (b < 0x09 || (b > 0x0D && b < 0x20))
            {
                controlCount++;
            }
        }
        if (!isBinary && checkLen > 0 && (double)controlCount / checkLen > 0.12)
        {
            isBinary = true;
        }

        if (!isBinary)
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            if (truncated)
            {
                text += $"\n\n... (in-memory preview truncated at {ByteSizeFormatter.Format(bytes.Length)} of {ByteSizeFormatter.Format(fullSize)})";
            }
            return ($"ARCHIVE TEXT (In-Memory)  {entryName}  •  {ByteSizeFormatter.Format(fullSize)}", text);
        }

        var hexLen = Math.Min(bytes.Length, 4096);
        var sb = new System.Text.StringBuilder(hexLen * 4);
        for (var offset = 0; offset < hexLen; offset += 16)
        {
            sb.Append($"{offset:x8}: ");
            var lineLen = Math.Min(16, hexLen - offset);
            for (var i = 0; i < 16; i++)
            {
                if (i < lineLen) sb.Append($"{bytes[offset + i]:x2}");
                else sb.Append("  ");
                if (i % 2 == 1) sb.Append(' ');
            }
            sb.Append(' ');
            for (var i = 0; i < lineLen; i++)
            {
                var c = bytes[offset + i];
                sb.Append(c is >= 32 and <= 126 ? (char)c : '.');
            }
            sb.AppendLine();
        }
        return ($"ARCHIVE BINARY (In-Memory xxd hex — first {hexLen:N0} of {fullSize:N0} bytes)  {entryName}", sb.ToString());
    }

    private void RebuildBreadcrumbs(string fullPath)
    {
        Breadcrumbs.Clear();
        Breadcrumbs.Add(new BreadcrumbSegment(ThisPcPath, ThisPcPath));

        if (IsThisPcPath(fullPath))
        {
            return;
        }

        if (TryParseArchiveVirtualPath(fullPath, out var arcDiskPath, out var innerSubDir))
        {
            var diskRoot = Path.GetPathRoot(arcDiskPath);
            if (!string.IsNullOrEmpty(diskRoot))
            {
                Breadcrumbs.Add(new BreadcrumbSegment(diskRoot.TrimEnd('\\'), diskRoot));
                var parentDir = Path.GetDirectoryName(arcDiskPath) ?? string.Empty;
                if (parentDir.Length > diskRoot.Length)
                {
                    var rem = parentDir[diskRoot.Length..];
                    var segs = rem.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                    var accPath = diskRoot;
                    foreach (var s in segs)
                    {
                        accPath = Path.Combine(accPath, s);
                        Breadcrumbs.Add(new BreadcrumbSegment(s, accPath));
                    }
                }
            }

            // Archive file root breadcrumb
            Breadcrumbs.Add(new BreadcrumbSegment($"📦 {Path.GetFileName(arcDiskPath)}", BuildArchiveVirtualPath(arcDiskPath, string.Empty)));

            if (!string.IsNullOrEmpty(innerSubDir))
            {
                var innerParts = innerSubDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var accInner = string.Empty;
                foreach (var p in innerParts)
                {
                    accInner = string.IsNullOrEmpty(accInner) ? p : $"{accInner}/{p}";
                    Breadcrumbs.Add(new BreadcrumbSegment(p, BuildArchiveVirtualPath(arcDiskPath, accInner)));
                }
            }
            return;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        Breadcrumbs.Add(new BreadcrumbSegment(root.TrimEnd('\\'), root));
        var remainder = fullPath[root.Length..];
        var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var acc = root;
        foreach (var part in parts)
        {
            acc = Path.Combine(acc, part);
            Breadcrumbs.Add(new BreadcrumbSegment(part, acc));
        }
    }

    private Task NavigateToThisPcAsync(bool recordHistory)
    {
        var isChangingDir = !IsThisPcPath(CurrentDirectory);
        if (recordHistory && isChangingDir && !string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            _backStack.Push(CurrentDirectory);
            _forwardStack.Clear();
            NavigateBackCommand.RaiseCanExecuteChanged();
            NavigateForwardCommand.RaiseCanExecuteChanged();
        }

        _navCts?.Cancel();
        _dirSizeCts?.Cancel();
        Interlocked.Increment(ref _navRequestId);
        Volatile.Write(ref _activeSizeTasks, 0);

        var driveInfos = new List<FileSystemEntryInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel;
                var used = Math.Max(0L, d.TotalSize - d.AvailableFreeSpace);
                var display = $"{d.Name.TrimEnd('\\')} ({label} — {ByteSizeFormatter.Format(d.AvailableFreeSpace)} free / {ByteSizeFormatter.Format(d.TotalSize)})";
                driveInfos.Add(new FileSystemEntryInfo(
                    Name: display,
                    FullPath: d.Name,
                    IsDirectory: true,
                    IsParentLink: false,
                    IsHidden: false,
                    IsSymlink: false,
                    UnixMode: "drwxr-xr-x",
                    WinAttrs: "DRV-",
                    SizeBytes: used,
                    LastWriteUtc: DateTimeOffset.MinValue,
                    Extension: string.Empty,
                    Attributes: FileAttributes.Directory));
            }
            catch
            {
                // Ignore unready/protected drive
            }
        }

        _shell.RunOnUiThread(() =>
        {
            StopDirectoryWatcher();
            CurrentDirectory = ThisPcPath;
            EditablePath = ThisPcPath;
            RebuildBreadcrumbs(ThisPcPath);

            _suppressSelectionNotifications = true;
            try
            {
                _allEntries.Clear();
                Entries.Clear();
                foreach (var info in driveInfos)
                {
                    var vm = new FileEntryViewModel(info, OnEntrySelectionChanged);
                    vm.SetComputedDirectorySize(info.SizeBytes);
                    _allEntries.Add(vm);
                    Entries.Add(vm);
                }

                SelectedEntry = Entries.FirstOrDefault();
                PreviewHeader = $"THIS PC — {driveInfos.Count} ready drive(s)";
                PreviewContent = "Double-click any drive above to browse its files and folders.";
            }
            finally
            {
                _suppressSelectionNotifications = false;
            }

            IsCalculatingSizes = false;
            DirectoryStatsText = $"This PC • {driveInfos.Count} ready drive(s)";
            RefreshCommandStates();
            SelectionSyncRequested?.Invoke(this, EventArgs.Empty);
        });

        return Task.CompletedTask;
    }

    private void StopDirectoryWatcher()
    {
        lock (_watcherLock)
        {
            if (_watcher is not null)
            {
                try
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                }
                catch { }
                _watcher = null;
            }
        }
    }

    private FileCollisionBehavior? ResolveCollisionBehaviorWithPrompt(
        IReadOnlyList<string> sourcePaths,
        string destinationDirectory,
        bool isMove)
    {
        var conflicts = new List<string>();
        var normDest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));

        foreach (var raw in sourcePaths)
        {
            try
            {
                var src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                var srcParent = Path.GetDirectoryName(src);
                var isSameFolder = !string.IsNullOrEmpty(srcParent) &&
                    string.Equals(Path.TrimEndingDirectorySeparator(srcParent), normDest, StringComparison.OrdinalIgnoreCase);

                if (isSameFolder)
                {
                    // Same-folder copy intentionally duplicates as "name - Copy" without conflict prompt
                    continue;
                }

                var leaf = Path.GetFileName(src);
                var candidate = Path.Combine(normDest, leaf);
                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    conflicts.Add(leaf);
                }
            }
            catch
            {
                // Let engine report invalid paths
            }
        }

        if (conflicts.Count == 0)
        {
            return FileCollisionBehavior.AutoRename;
        }

        return FileConflictDialog.Prompt(GetOwnerWindow(), isMove, destinationDirectory, conflicts);
    }

    private void PushUndo(ExplorerUndoItem item)
    {
        if (_undoStack.Count >= MaxUndoStackDepth)
        {
            var kept = _undoStack.Take(MaxUndoStackDepth - 1).Reverse().ToList();
            _undoStack.Clear();
            foreach (var k in kept)
            {
                _undoStack.Push(k);
            }
        }

        _undoStack.Push(item);
        UndoCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UndoTooltip));
    }

    private void RecordTransferUndo(bool isMove, IReadOnlyList<string> sources, IReadOnlyList<string> createdPaths)
    {
        if (isMove)
        {
            var pairs = new List<(string FromPath, string ToPath)>();
            for (var i = 0; i < Math.Min(sources.Count, createdPaths.Count); i++)
            {
                pairs.Add((sources[i], createdPaths[i]));
            }

            if (pairs.Count > 0)
            {
                PushUndo(new ExplorerUndoItem(
                    ExplorerUndoKind.Move,
                    $"Move {pairs.Count} item(s)",
                    pairs));
            }
        }
        else
        {
            var pairs = createdPaths.Select(p => (string.Empty, p)).ToList();
            if (pairs.Count > 0)
            {
                PushUndo(new ExplorerUndoItem(
                    ExplorerUndoKind.Copy,
                    $"Copy {pairs.Count} item(s)",
                    pairs));
            }
        }
    }

    private async Task UndoLastActionAsync()
    {
        if (_undoStack.Count == 0)
        {
            return;
        }

        var action = _undoStack.Pop();
        UndoCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UndoTooltip));

        var errors = new List<string>();
        var restoredPaths = new List<string>();

        using (SuppressWatcherScope())
        {
            await RunExplorerOperationAsync($"Undoing {action.Description}", async (progress, ct) =>
            {
                switch (action.Kind)
                {
                    case ExplorerUndoKind.Create:
                        var createdItems = action.PathPairs
                            .Select(p => p.ToPath)
                            .Where(p => File.Exists(p) || Directory.Exists(p))
                            .ToList();
                        if (createdItems.Count > 0)
                        {
                            var delCreated = await Task.Run(() => FileManagementService.DeleteToRecycleBin(createdItems), ct);
                            errors.AddRange(delCreated.Errors);
                        }
                        break;

                    case ExplorerUndoKind.Rename:
                        foreach (var (oldPath, newPath) in action.PathPairs)
                        {
                            try
                            {
                                var oldLeaf = Path.GetFileName(oldPath.TrimEnd('\\', '/'));
                                if (File.Exists(newPath) || Directory.Exists(newPath))
                                {
                                    var back = FileManagementService.RenameEntry(newPath, oldLeaf);
                                    restoredPaths.Add(back);
                                }
                            }
                            catch (Exception ex)
                            {
                                errors.Add($"Undo rename failed: {ex.Message}");
                            }
                        }
                        break;

                    case ExplorerUndoKind.Move:
                        foreach (var (origPath, movedPath) in action.PathPairs)
                        {
                            try
                            {
                                var origDir = Path.GetDirectoryName(origPath);
                                if (!string.IsNullOrWhiteSpace(origDir) && Directory.Exists(origDir) &&
                                    (File.Exists(movedPath) || Directory.Exists(movedPath)))
                                {
                                    var res = await FileManagementService.CopyOrMoveEntriesAsync(
                                        [movedPath],
                                        origDir,
                                        isMove: true,
                                        FileCollisionBehavior.AutoRename,
                                        progress,
                                        ct);
                                    restoredPaths.AddRange(res.CreatedOrUpdatedPaths);
                                    errors.AddRange(res.Errors);
                                }
                            }
                            catch (Exception ex)
                            {
                                errors.Add($"Undo move failed: {ex.Message}");
                            }
                        }
                        break;

                    case ExplorerUndoKind.Copy:
                        var existingCopies = action.PathPairs
                            .Select(p => p.ToPath)
                            .Where(p => File.Exists(p) || Directory.Exists(p))
                            .ToList();
                        if (existingCopies.Count > 0)
                        {
                            var del = await Task.Run(() => FileManagementService.DeleteToRecycleBin(existingCopies), ct);
                            errors.AddRange(del.Errors);
                        }
                        break;

                    case ExplorerUndoKind.RecycleBinDelete:
                        var pathsToRestore = action.PathPairs.Select(p => p.FromPath).ToList();
                        if (pathsToRestore.Count > 0)
                        {
                            var restored = await Task.Run(() => FileManagementService.RestoreFromRecycleBin(pathsToRestore), ct);
                            restoredPaths.AddRange(restored.CreatedOrUpdatedPaths);
                            errors.AddRange(restored.Errors);
                        }
                        break;
                }
            });
        }

        if (HasValidCurrentDirectory())
        {
            await ReconcileCurrentDirectoryAsync(restoredPaths.Count > 0 ? restoredPaths : null);
        }

        if (errors.Count > 0)
        {
            MessageBox.Show(
                GetOwnerWindow(),
                string.Join(Environment.NewLine, errors.Take(5)),
                "Undo Warning",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            _shell.SetStatusPhase("Undo Complete", $"Undid: {action.Description}");
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "Undo", $"Undid {action.Description}."), echoToTerminal: false);
        }
    }

    private void NavigateBack()
    {
        if (_backStack.Count == 0) return;
        var prev = _backStack.Pop();
        if (!string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            _forwardStack.Push(CurrentDirectory);
        }
        NavigateBackCommand.RaiseCanExecuteChanged();
        NavigateForwardCommand.RaiseCanExecuteChanged();
        _ = NavigateToAsync(prev, recordHistory: false);
    }

    private void NavigateForward()
    {
        if (_forwardStack.Count == 0) return;
        var next = _forwardStack.Pop();
        if (!string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            _backStack.Push(CurrentDirectory);
        }
        NavigateBackCommand.RaiseCanExecuteChanged();
        NavigateForwardCommand.RaiseCanExecuteChanged();
        _ = NavigateToAsync(next, recordHistory: false);
    }

    private bool CanNavigateUp() =>
        !string.IsNullOrWhiteSpace(CurrentDirectory) && !IsThisPcPath(CurrentDirectory);

    private bool HasValidCurrentDirectory() =>
        !string.IsNullOrWhiteSpace(CurrentDirectory) && !IsThisPcPath(CurrentDirectory) && !IsArchiveVirtualPath(CurrentDirectory) && Directory.Exists(CurrentDirectory);

    private void NavigateUp()
    {
        if (IsThisPcPath(CurrentDirectory))
        {
            return;
        }

        if (TryParseArchiveVirtualPath(CurrentDirectory, out var arcDiskPath, out var innerSubDir))
        {
            if (!string.IsNullOrEmpty(innerSubDir))
            {
                var parentInner = innerSubDir.Contains('/') ? innerSubDir[..innerSubDir.LastIndexOf('/')] : string.Empty;
                _ = NavigateToAsync(BuildArchiveVirtualPath(arcDiskPath, parentInner), recordHistory: true);
            }
            else
            {
                var diskParent = Path.GetDirectoryName(arcDiskPath);
                if (!string.IsNullOrWhiteSpace(diskParent) && Directory.Exists(diskParent))
                {
                    _ = NavigateToAsync(diskParent, recordHistory: true, selectFilePath: arcDiskPath);
                }
                else
                {
                    _ = NavigateToAsync(ThisPcPath, recordHistory: true);
                }
            }
            return;
        }

        var parent = Directory.GetParent(CurrentDirectory);
        if (parent is not null)
        {
            _ = NavigateToAsync(parent.FullName, recordHistory: true);
        }
        else
        {
            _ = NavigateToAsync(ThisPcPath, recordHistory: true);
        }
    }

    private string GetActiveTargetPath()
    {
        var sel = GetActionableSelection();
        if (sel.Count > 0)
        {
            return sel[0].FullPath;
        }

        return CurrentDirectory;
    }

    private void CopyActivePaths()
    {
        var sel = GetActionableSelection();
        var text = sel.Count > 0
            ? string.Join(Environment.NewLine, sel.Select(e => e.FullPath))
            : CurrentDirectory;

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            Clipboard.SetDataObject(text, copy: true);
            _shell.SetStatusPhase("Copied Path(s)", sel.Count > 1 ? $"{sel.Count} paths copied" : text);
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Clipboard unavailable: {ex.Message}");
        }
    }

    private void OpenInExplorer()
    {
        if (!HasValidCurrentDirectory())
        {
            return;
        }

        var target = GetActionableSelection().FirstOrDefault()?.FullPath;
        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            if (!string.IsNullOrWhiteSpace(target) && (File.Exists(target) || Directory.Exists(target)))
            {
                psi.Arguments = $"/select,\"{target}\"";
            }
            else
            {
                psi.Arguments = $"\"{CurrentDirectory}\"";
            }

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Could not launch Explorer: {ex.Message}");
        }
    }

    private void OpenTerminalHere()
    {
        if (!HasValidCurrentDirectory())
        {
            return;
        }

        try
        {
            var wtPsi = new ProcessStartInfo("wt.exe") { UseShellExecute = true };
            wtPsi.ArgumentList.Add("-d");
            wtPsi.ArgumentList.Add(CurrentDirectory);
            Process.Start(wtPsi);
        }
        catch
        {
            try
            {
                var psPsi = new ProcessStartInfo("powershell.exe")
                {
                    WorkingDirectory = CurrentDirectory,
                    UseShellExecute = true
                };
                Process.Start(psPsi);
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Warn($"Could not launch terminal: {ex.Message}");
            }
        }
    }

    private async Task PinCurrentFolderAsync()
    {
        var targetPath = GetActiveTargetPath();
        if (string.IsNullOrWhiteSpace(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
        {
            return;
        }

        var targetCategory = _shell.IsCategoryView
            ? _shell.SelectedSection.Key
            : CategoryMapper.Documents;

        await _shell.Backup.PinPathDirectlyAsync(targetPath, targetCategory);
    }

    private async Task RunExplorerOperationAsync(string operationTitle, Func<IProgress<OperationProgress>?, CancellationToken, Task> work)
    {
        if (!_shell.IsBusy)
        {
            await _shell.ExecuteManagedOperationAsync(operationTitle, ct => work(_shell.CreateProgressReporter(), ct));
        }
        else
        {
            _shell.SetStatusPhase(operationTitle, "Running in background...");
            await work(null, CancellationToken.None);
        }
    }

    private void PersistShowHiddenSetting(bool value)
    {
        try
        {
            var current = AppSettingsService.Load();
            if (current.ExplorerShowHiddenItems != value)
            {
                AppSettingsService.Save(current with { ExplorerShowHiddenItems = value });
            }
        }
        catch
        {
        }
    }

    private void OnAppSettingsChanged(AppSettings updated)
    {
        if (_disposed)
        {
            return;
        }

        _shell.RunOnUiThread(() =>
        {
            if (!_disposed && _showHidden != updated.ExplorerShowHiddenItems)
            {
                _showHidden = updated.ExplorerShowHiddenItems;
                OnPropertyChanged(nameof(ShowHidden));
                OnPropertyChanged(nameof(HiddenToggleLabel));
                ApplyFilterAndSortInPlace();
            }
        });
    }

    private static Window? GetOwnerWindow() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
        ?? Application.Current?.MainWindow;

    private static FileSystemEntryInfo? BuildEntryInfo(string fullPath)
    {
        try
        {
            var clean = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            var isDir = Directory.Exists(clean);
            if (!isDir && !File.Exists(clean))
            {
                return null;
            }

            FileSystemInfo fsi = isDir ? new DirectoryInfo(clean) : new FileInfo(clean);
            var attrs = fsi.Attributes;
            if (attrs == (FileAttributes)(-1))
            {
                attrs = isDir ? FileAttributes.Directory : FileAttributes.Normal;
            }

            var isSystem = (attrs & FileAttributes.System) != 0;
            var isReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
            var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
            var leafName = fsi.Name;
            var isHidden = (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0 || leafName.StartsWith('.');
            var ext = isDir ? string.Empty : Path.GetExtension(leafName);
            var sizeBytes = isDir ? 0L : ((FileInfo)fsi).Length;
            var lastWriteUtc = fsi.LastWriteTimeUtc == DateTime.MinValue
                ? DateTimeOffset.MinValue
                : new DateTimeOffset(fsi.LastWriteTimeUtc, TimeSpan.Zero);

            var typeChar = isSymlink ? 'l' : (isDir ? 'd' : '-');
            var isExec = isDir ||
                         ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase);
            var unixMode = $"{typeChar}r{(isReadOnly ? '-' : 'w')}{(isExec ? 'x' : '-')}r-{(isExec ? 'x' : '-')}r-{(isExec ? 'x' : '-')}";
            var winAttrs = $"{(isDir ? 'D' : '-')}{(isReadOnly ? 'R' : '-')}{(isHidden ? 'H' : '-')}{(isSystem ? 'S' : '-')}";

            return new FileSystemEntryInfo(
                Name: isDir ? leafName + "/" : leafName,
                FullPath: fsi.FullName,
                IsDirectory: isDir,
                IsParentLink: false,
                IsHidden: isHidden,
                IsSymlink: isSymlink,
                UnixMode: unixMode,
                WinAttrs: winAttrs,
                SizeBytes: sizeBytes,
                LastWriteUtc: lastWriteUtc,
                Extension: ext,
                Attributes: attrs,
                IsSystem: isSystem,
                IsReadOnly: isReadOnly);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AppSettingsService.SettingsChanged -= OnAppSettingsChanged;

        lock (_watcherLock)
        {
            DisposeWatcherLocked();
        }

        try { _watcherDebounceTimer.Dispose(); } catch { }

        _navCts?.Cancel();
        _navCts?.Dispose();
        _dirSizeCts?.Cancel();
        _dirSizeCts?.Dispose();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _hashCts?.Cancel();
        _hashCts?.Dispose();
    }
}
