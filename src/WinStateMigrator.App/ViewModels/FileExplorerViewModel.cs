using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record BreadcrumbSegment(string Label, string FullPath);

public sealed class FileEntryViewModel : ObservableObject
{
    private long _sizeBytes;
    private bool _isSizeKnown;

    public FileEntryViewModel(FileSystemEntryInfo info)
    {
        Info = info;
        _sizeBytes = info.SizeBytes;
        _isSizeKnown = !info.IsDirectory || info.IsParentLink || info.IsSymlink;
    }

    public FileSystemEntryInfo Info { get; }
    public string Name => Info.Name;
    public string FullPath => Info.FullPath;
    public bool IsDirectory => Info.IsDirectory;
    public bool IsParentLink => Info.IsParentLink;
    public bool IsHidden => Info.IsHidden;
    public bool IsSymlink => Info.IsSymlink;
    public string UnixMode => Info.UnixMode;
    public string WinAttrs => Info.WinAttrs;
    public string Extension => Info.IsDirectory ? (Info.IsParentLink ? string.Empty : "folder") : Info.Extension;
    public DateTimeOffset LastWriteUtc => Info.LastWriteUtc;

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

    public string ModifiedText => Info.LastWriteUtc == DateTimeOffset.MinValue
        ? "—"
        : Info.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string TypeBadge => IsParentLink
        ? "UP"
        : IsDirectory
            ? "DIR"
            : string.IsNullOrEmpty(Info.Extension)
                ? "FILE"
                : Info.Extension.TrimStart('.').ToUpperInvariant();

    public string NameColorHex
    {
        get
        {
            if (IsParentLink) return "#9CA3AF";
            if (IsSymlink) return "#22D3EE";
            if (IsDirectory) return "#60A5FA";
            if (IsHidden) return "#6B7280";

            var ext = Info.Extension.ToLowerInvariant();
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
    public static IReadOnlyList<string> SortOptions { get; } = ["Name", "Size (Absolute)", "Modified", "Type"];
    public static IReadOnlyList<string> ViewModeOptions { get; } = ["Compact", "Detailed", "Tiles"];

    private readonly MainViewModel _shell;
    private readonly PathTokenizer _tokenizer = new();
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private CancellationTokenSource? _navCts;
    private CancellationTokenSource? _dirSizeCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _hashCts;
    private int _navRequestId;
    private int _previewRequestId;

    private string _currentDirectory = string.Empty;
    private string _editablePath = string.Empty;
    private string _filterText = string.Empty;
    private bool _showHidden = true;
    private string _selectedSort = "Size (Absolute)";
    private bool _sortDescending = true;
    private string _selectedViewMode = "Compact";
    private string _directoryStatsText = "Click any item on the left (or a drive) to inspect its directory.";
    private FileEntryViewModel? _selectedEntry;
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

        NavigateBackCommand = new RelayCommand(NavigateBack, () => _backStack.Count > 0);
        NavigateForwardCommand = new RelayCommand(NavigateForward, () => _forwardStack.Count > 0);
        NavigateUpCommand = new RelayCommand(NavigateUp, CanNavigateUp);
        RefreshCommand = new RelayCommand(() => _ = NavigateToAsync(CurrentDirectory, recordHistory: false), () => !string.IsNullOrWhiteSpace(CurrentDirectory));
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
            if (entry is not null && entry.IsDirectory)
            {
                _ = NavigateToAsync(entry.FullPath, recordHistory: true);
            }
        });
        ToggleSortDirectionCommand = new RelayCommand(() =>
        {
            SortDescending = !SortDescending;
        });
        ComputeSha256Command = new AsyncRelayCommand(ComputeSha256ForSelectedAsync, () => SelectedEntry is { IsDirectory: false } && !IsHashing, _shell.HandleUnhandledError);
        CopyPathCommand = new RelayCommand(CopyActivePath, () => !string.IsNullOrWhiteSpace(GetActiveTargetPath()));
        OpenInExplorerCommand = new RelayCommand(OpenInExplorer, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory));
        OpenTerminalHereCommand = new RelayCommand(OpenTerminalHere, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory));
        PinCurrentFolderCommand = new AsyncRelayCommand(PinCurrentFolderAsync, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory) && !_shell.IsBusy, _shell.HandleUnhandledError);

        var initialDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            _ = NavigateToAsync(initialDir, recordHistory: false);
        }
    }

    public ObservableCollection<FileEntryViewModel> Entries { get; }
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; }

    public RelayCommand NavigateBackCommand { get; }
    public RelayCommand NavigateForwardCommand { get; }
    public RelayCommand NavigateUpCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand GoToEditablePathCommand { get; }
    public RelayCommand NavigateToPathCommand { get; }
    public RelayCommand ActivateEntryCommand { get; }
    public RelayCommand ToggleSortDirectionCommand { get; }
    public AsyncRelayCommand ComputeSha256Command { get; }
    public RelayCommand CopyPathCommand { get; }
    public RelayCommand OpenInExplorerCommand { get; }
    public RelayCommand OpenTerminalHereCommand { get; }
    public AsyncRelayCommand PinCurrentFolderCommand { get; }

    public string CurrentDirectory
    {
        get => _currentDirectory;
        private set
        {
            if (SetProperty(ref _currentDirectory, value))
            {
                EditablePath = value;
                NavigateUpCommand.RaiseCanExecuteChanged();
                RefreshCommand.RaiseCanExecuteChanged();
                CopyPathCommand.RaiseCanExecuteChanged();
                OpenInExplorerCommand.RaiseCanExecuteChanged();
                OpenTerminalHereCommand.RaiseCanExecuteChanged();
                PinCurrentFolderCommand.RaiseCanExecuteChanged();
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
            if (SetProperty(ref _filterText, value) && !string.IsNullOrWhiteSpace(CurrentDirectory))
            {
                _ = NavigateToAsync(CurrentDirectory, recordHistory: false);
            }
        }
    }

    public bool ShowHidden
    {
        get => _showHidden;
        set
        {
            if (SetProperty(ref _showHidden, value) && !string.IsNullOrWhiteSpace(CurrentDirectory))
            {
                _ = NavigateToAsync(CurrentDirectory, recordHistory: false);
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
                // Default descending for Size/Modified, ascending for Name/Type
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
                    _ = LoadPreviewAsync(_selectedEntry.FullPath);
                }
                else if (_selectedEntry is not null && _selectedEntry.IsDirectory)
                {
                    PreviewHeader = $"DIR  {_selectedEntry.FullPath}  ({_selectedEntry.SizeText})";
                    PreviewContent = "Double-click folder (or press Enter) to open it.";
                }
            }
        }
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

    public void InspectTokenizedOrAbsolutePath(string rawPath)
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
            _ = NavigateToAsync(targetDir, recordHistory: true, selectFilePath: highlightFile);
        }
    }

    public async Task NavigateToAsync(string path, bool recordHistory = true, string? selectFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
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

        var fullDir = Path.GetFullPath(resolved);

        if (recordHistory &&
            !string.IsNullOrWhiteSpace(CurrentDirectory) &&
            !string.Equals(CurrentDirectory, fullDir, StringComparison.OrdinalIgnoreCase))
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

        var showHidden = ShowHidden;
        var filter = FilterText;

        try
        {
            var items = await Task.Run(
                () => FileInspectorService.ListDirectory(fullDir, showHidden, filter, "Name", token),
                token);

            if (reqId != _navRequestId || token.IsCancellationRequested)
            {
                return;
            }

            List<FileEntryViewModel> dirEntriesToMeasure = [];

            _shell.RunOnUiThread(() =>
            {
                CurrentDirectory = fullDir;
                RebuildBreadcrumbs(fullDir);

                Entries.Clear();
                FileEntryViewModel? toSelect = null;

                foreach (var info in items)
                {
                    var vm = new FileEntryViewModel(info);
                    Entries.Add(vm);
                    if (info.IsDirectory && !info.IsParentLink && !info.IsSymlink)
                    {
                        dirEntriesToMeasure.Add(vm);
                    }

                    if (selectFilePath is not null &&
                        info.FullPath.Equals(selectFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        toSelect = vm;
                    }
                }

                ApplySortInPlace();
                UpdateDirectoryStatsText();

                if (toSelect is not null)
                {
                    SelectedEntry = toSelect;
                }
                else
                {
                    var firstFile = Entries.FirstOrDefault(e => !e.IsDirectory);
                    if (firstFile is not null)
                    {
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
            });

            if (dirEntriesToMeasure.Count > 0)
            {
                _ = ComputeFolderSizesInBackgroundAsync(dirEntriesToMeasure, reqId, sizeToken);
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
        IsCalculatingSizes = true;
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
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(160));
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
            if (reqId == _navRequestId)
            {
                IsCalculatingSizes = false;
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
        if (dispatcher is null)
        {
            return;
        }

        _ = dispatcher.InvokeAsync(() =>
        {
            if (reqId != _navRequestId)
            {
                return;
            }

            foreach (var (entry, size) in batch)
            {
                entry.SetComputedDirectorySize(size);
            }

            if (SelectedSort == "Size (Absolute)")
            {
                ApplySortInPlace();
            }

            UpdateDirectoryStatsText();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Sorts entries in place while pinning ".." at index 0 and preserving SelectedEntry.
    /// When "Size (Absolute)" is chosen, folders, .zip, .exe, .mp4, and all other files are
    /// compared together in ONE unified list strictly by true SizeBytes!
    /// </summary>
    public void ApplySortInPlace()
    {
        if (Entries.Count <= 1)
        {
            return;
        }

        var previousSelected = SelectedEntry;
        var parentLink = Entries.FirstOrDefault(e => e.IsParentLink);
        var rest = Entries.Where(e => !e.IsParentLink).ToList();

        IEnumerable<FileEntryViewModel> sorted = SelectedSort switch
        {
            // Absolute unified sort: folders and files compete head-to-head by true byte size!
            "Size (Absolute)" => SortDescending
                ? rest.OrderByDescending(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : rest.OrderBy(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            "Modified" => SortDescending
                ? rest.OrderByDescending(e => e.LastWriteUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : rest.OrderBy(e => e.LastWriteUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            "Type" => SortDescending
                ? rest.OrderByDescending(e => e.TypeBadge, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : rest.OrderBy(e => e.TypeBadge, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),

            _ => SortDescending
                ? rest.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : rest.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };

        var ordered = new List<FileEntryViewModel>(Entries.Count);
        if (parentLink is not null)
        {
            ordered.Add(parentLink);
        }
        ordered.AddRange(sorted);

        Entries.Clear();
        foreach (var item in ordered)
        {
            Entries.Add(item);
        }

        if (previousSelected is not null && Entries.Contains(previousSelected))
        {
            SelectedEntry = previousSelected;
        }
    }

    private void UpdateDirectoryStatsText()
    {
        var dirCount = Entries.Count(e => e.IsDirectory && !e.IsParentLink);
        var fileCount = Entries.Count(e => !e.IsDirectory);
        var totalBytes = Entries.Where(e => !e.IsParentLink).Sum(e => e.SizeBytes);
        var suffix = IsCalculatingSizes ? " (sizing…)" : string.Empty;
        DirectoryStatsText = $"{dirCount} dir(s), {fileCount} file(s) • {ByteSizeFormatter.Format(totalBytes)}{suffix}";
    }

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

    private void RebuildBreadcrumbs(string fullPath)
    {
        Breadcrumbs.Clear();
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
        !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.GetParent(CurrentDirectory) is not null;

    private void NavigateUp()
    {
        var parent = Directory.GetParent(CurrentDirectory);
        if (parent is not null)
        {
            _ = NavigateToAsync(parent.FullName, recordHistory: true);
        }
    }

    private string GetActiveTargetPath() =>
        SelectedEntry is not null && !SelectedEntry.IsParentLink
            ? SelectedEntry.FullPath
            : CurrentDirectory;

    private void CopyActivePath()
    {
        var target = GetActiveTargetPath();
        if (!string.IsNullOrWhiteSpace(target))
        {
            Clipboard.SetText(target);
            _shell.SetStatusPhase("Copied Path", target);
        }
    }

    private void OpenInExplorer()
    {
        if (string.IsNullOrWhiteSpace(CurrentDirectory) || !Directory.Exists(CurrentDirectory))
        {
            return;
        }

        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        if (SelectedEntry is not null && !SelectedEntry.IsParentLink && File.Exists(SelectedEntry.FullPath))
        {
            psi.ArgumentList.Add($"/select,{SelectedEntry.FullPath}");
        }
        else
        {
            psi.ArgumentList.Add(CurrentDirectory);
        }

        Process.Start(psi);
    }

    private void OpenTerminalHere()
    {
        if (string.IsNullOrWhiteSpace(CurrentDirectory) || !Directory.Exists(CurrentDirectory))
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
            var psPsi = new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = CurrentDirectory,
                UseShellExecute = true
            };
            Process.Start(psPsi);
        }
    }

    private async Task PinCurrentFolderAsync()
    {
        var targetPath = SelectedEntry is not null && !SelectedEntry.IsParentLink
            ? SelectedEntry.FullPath
            : CurrentDirectory;

        if (string.IsNullOrWhiteSpace(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
        {
            return;
        }

        var targetCategory = _shell.IsCategoryView
            ? _shell.SelectedSection.Key
            : CategoryMapper.UserData;

        await _shell.Backup.PinPathDirectlyAsync(targetPath, targetCategory);
    }

    public void Dispose()
    {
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
