using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record BreadcrumbSegment(string Label, string FullPath);

public sealed class FileEntryViewModel : ObservableObject
{
    public FileEntryViewModel(FileSystemEntryInfo info)
    {
        Info = info;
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
    public string SizeText => Info.IsDirectory ? "<DIR>" : ByteSizeFormatter.Format(Info.SizeBytes);
    public string ModifiedText => Info.LastWriteUtc == DateTimeOffset.MinValue
        ? "—"
        : Info.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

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
                ".exe" or ".bat" or ".cmd" or ".ps1" => "#34D399",
                ".sav" or ".save" or ".sl2" or ".srm" or ".ps2" or ".mcr" or ".ess" or ".fos" => "#FBBF24",
                ".json" or ".toml" or ".yaml" or ".yml" or ".ini" or ".cfg" or ".xml" => "#C084FC",
                ".zip" or ".7z" or ".rar" or ".zst" or ".gz" => "#F87171",
                _ => "#E5E7EB"
            };
        }
    }
}

public sealed class FileExplorerViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<string> SortOptions { get; } = ["Name", "Size", "Modified"];

    private readonly MainViewModel _shell;
    private readonly PathTokenizer _tokenizer = new();
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private CancellationTokenSource? _navCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _hashCts;
    private int _navRequestId;
    private int _previewRequestId;

    private string _currentDirectory = string.Empty;
    private string _editablePath = string.Empty;
    private string _filterText = string.Empty;
    private bool _showHidden = true;
    private string _selectedSort = "Name";
    private string _directoryStatsText = "Click any item on the left (or a drive) to inspect its directory.";
    private FileEntryViewModel? _selectedEntry;
    private string _previewHeader = "Select a file to inspect (UTF-8 text or automatic xxd hex dump)";
    private string _previewContent = string.Empty;
    private string _sha256Text = string.Empty;
    private bool _isHashing;
    private bool _isInspectorOpen = true;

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
        ComputeSha256Command = new AsyncRelayCommand(ComputeSha256ForSelectedAsync, () => SelectedEntry is { IsDirectory: false } && !IsHashing, _shell.HandleUnhandledError);
        CopyPathCommand = new RelayCommand(CopyActivePath, () => !string.IsNullOrWhiteSpace(GetActiveTargetPath()));
        OpenInExplorerCommand = new RelayCommand(OpenInExplorer, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory));
        OpenTerminalHereCommand = new RelayCommand(OpenTerminalHere, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory));
        PinCurrentFolderCommand = new AsyncRelayCommand(PinCurrentFolderAsync, () => !string.IsNullOrWhiteSpace(CurrentDirectory) && Directory.Exists(CurrentDirectory) && !_shell.IsBusy, _shell.HandleUnhandledError);
        ToggleInspectorCommand = new RelayCommand(() => IsInspectorOpen = !IsInspectorOpen);

        // Start in UserProfile by default so the standalone File Explorer is immediately populated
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
    public AsyncRelayCommand ComputeSha256Command { get; }
    public RelayCommand CopyPathCommand { get; }
    public RelayCommand OpenInExplorerCommand { get; }
    public RelayCommand OpenTerminalHereCommand { get; }
    public AsyncRelayCommand PinCurrentFolderCommand { get; }
    public RelayCommand ToggleInspectorCommand { get; }

    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        set
        {
            if (SetProperty(ref _isInspectorOpen, value))
            {
                OnPropertyChanged(nameof(InspectorToggleLabel));
            }
        }
    }

    public string InspectorToggleLabel => IsInspectorOpen ? "Hide File Browser" : "Show File Browser";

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
            if (SetProperty(ref _selectedSort, value) && !string.IsNullOrWhiteSpace(CurrentDirectory))
            {
                _ = NavigateToAsync(CurrentDirectory, recordHistory: false);
            }
        }
    }

    public string DirectoryStatsText
    {
        get => _directoryStatsText;
        private set => SetProperty(ref _directoryStatsText, value);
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
                    PreviewHeader = $"DIR  {_selectedEntry.FullPath}";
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

    /// <summary>
    /// Called when the user clicks any discovered Backup or Restore item in the category list.
    /// Detokenizes its path and navigates the Linux-style File Inspector directly to its directory!
    /// </summary>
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
            // Walk up to nearest existing parent directory (e.g. for wildcard paths like %USERPROFILE%\.*)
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
        _navCts = new CancellationTokenSource();
        var token = _navCts.Token;
        var reqId = Interlocked.Increment(ref _navRequestId);

        var showHidden = ShowHidden;
        var filter = FilterText;
        var sort = SelectedSort;

        try
        {
            var items = await Task.Run(
                () => FileInspectorService.ListDirectory(fullDir, showHidden, filter, sort, token),
                token);

            if (reqId != _navRequestId || token.IsCancellationRequested)
            {
                return;
            }

            _shell.RunOnUiThread(() =>
            {
                CurrentDirectory = fullDir;
                RebuildBreadcrumbs(fullDir);

                Entries.Clear();
                FileEntryViewModel? toSelect = null;
                var dirCount = 0;
                var fileCount = 0;
                long totalBytes = 0;

                foreach (var info in items)
                {
                    var vm = new FileEntryViewModel(info);
                    Entries.Add(vm);
                    if (!info.IsParentLink)
                    {
                        if (info.IsDirectory) dirCount++;
                        else
                        {
                            fileCount++;
                            totalBytes += info.SizeBytes;
                        }
                    }

                    if (selectFilePath is not null &&
                        info.FullPath.Equals(selectFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        toSelect = vm;
                    }
                }

                DirectoryStatsText = $"{dirCount} dir(s), {fileCount} file(s) • {ByteSizeFormatter.Format(totalBytes)}";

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
                        PreviewContent = dirCount > 0
                            ? $"Contains {dirCount} subdirectory(ies). Double-click a folder to explore."
                            : "(Empty directory)";
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer navigation
        }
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
            // Prefer Windows Terminal (wt.exe), fall back to PowerShell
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
        if (string.IsNullOrWhiteSpace(CurrentDirectory) || !Directory.Exists(CurrentDirectory))
        {
            return;
        }

        var targetCategory = _shell.IsCategoryView ? _shell.SelectedSection.Key : null;
        await _shell.Backup.PinPathDirectlyAsync(CurrentDirectory, targetCategory);
    }

    public void Dispose()
    {
        _navCts?.Cancel();
        _navCts?.Dispose();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _hashCts?.Cancel();
        _hashCts?.Dispose();
    }
}
