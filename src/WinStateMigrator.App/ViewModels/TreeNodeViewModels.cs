using System.Collections.ObjectModel;
using System.IO;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public enum BackupSortColumn
{
    Name,
    Size,
    Date,
    Files,
    Selected
}

public sealed class BackupCategoryNodeViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool? _isChecked = true;
    private bool _isExpanded = true;
    private bool _isVisible = true;
    private bool _suppressPropagation;
    private string _currentFilterQuery = string.Empty;
    private BackupSortColumn _sortColumn = BackupSortColumn.Size;
    private bool _sortDescending = true;

    public BackupCategoryNodeViewModel(
        DiscoveredCategory model,
        Action onSelectionChanged,
        BackupSortColumn initialSortColumn = BackupSortColumn.Size,
        bool initialSortDescending = true)
    {
        Name = model.Name;
        Description = model.Description;
        _onSelectionChanged = onSelectionChanged;
        _sortColumn = initialSortColumn;
        _sortDescending = initialSortDescending;

        Items = new ObservableCollection<BackupItemNodeViewModel>(
            model.Items.Select(i => new BackupItemNodeViewModel(i, OnChildCheckedChanged)));
        VisibleItems = [];

        RecalculateTriStateFromChildren();
        RebuildVisibleItems();
    }

    public string Name { get; }
    public string Description { get; }
    public ObservableCollection<BackupItemNodeViewModel> Items { get; }
    public ObservableCollection<BackupItemNodeViewModel> VisibleItems { get; }

    public BackupSortColumn SortColumn => _sortColumn;
    public bool SortDescending => _sortDescending;
    public string CurrentFilterQuery => _currentFilterQuery;

    public long TotalBytes => Items.Sum(i => i.Model.TotalBytes);
    public string FormattedSize => ByteSizeFormatter.Format(TotalBytes);
    public string SummaryBadge => $"{Items.Count} item(s) • {Items.Sum(i => i.Model.Files.Count)} files";

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            var target = value ?? false;
            if (_isChecked == target)
            {
                return;
            }

            _isChecked = target;
            OnPropertyChanged();

            if (!_suppressPropagation)
            {
                _suppressPropagation = true;
                foreach (var child in Items)
                {
                    child.SetCheckedSilent(target);
                }
                _suppressPropagation = false;
                _onSelectionChanged();
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public void ToggleSort(BackupSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = column != BackupSortColumn.Name;
        }

        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortDescending));
        RebuildVisibleItems();
    }

    public void SetSort(BackupSortColumn column, bool descending)
    {
        _sortColumn = column;
        _sortDescending = descending;
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortDescending));
        RebuildVisibleItems();
    }

    public void ApplyFilter(string query)
    {
        _currentFilterQuery = query ?? string.Empty;
        OnPropertyChanged(nameof(CurrentFilterQuery));

        if (string.IsNullOrWhiteSpace(_currentFilterQuery))
        {
            IsVisible = true;
            foreach (var item in Items)
            {
                item.IsVisible = true;
            }
            RebuildVisibleItems();
            return;
        }

        var anyChildVisible = false;
        foreach (var item in Items)
        {
            var match = item.Matches(_currentFilterQuery);
            item.IsVisible = match;
            if (match)
            {
                anyChildVisible = true;
            }
        }

        IsVisible = anyChildVisible || Name.Contains(_currentFilterQuery, StringComparison.OrdinalIgnoreCase);
        if (anyChildVisible)
        {
            IsExpanded = true;
        }

        RebuildVisibleItems();
    }

    private void RebuildVisibleItems()
    {
        var matching = Items.Where(i => i.IsVisible);

        IEnumerable<BackupItemNodeViewModel> ordered = _sortColumn switch
        {
            BackupSortColumn.Name => _sortDescending
                ? matching.OrderByDescending(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),

            BackupSortColumn.Size => _sortDescending
                ? matching.OrderByDescending(i => i.SizeBytes).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(i => i.SizeBytes).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),

            BackupSortColumn.Date => _sortDescending
                ? matching.OrderByDescending(i => i.LastModifiedUtc).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(i => i.LastModifiedUtc).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),

            BackupSortColumn.Files => _sortDescending
                ? matching.OrderByDescending(i => i.FileCount).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(i => i.FileCount).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),

            BackupSortColumn.Selected => _sortDescending
                ? matching.OrderByDescending(i => i.IsChecked).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(i => i.IsChecked).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),

            _ => matching.OrderByDescending(i => i.SizeBytes).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
        };

        var desired = ordered.ToList();
        var desiredSet = new HashSet<BackupItemNodeViewModel>(desired);

        for (var i = VisibleItems.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(VisibleItems[i]))
            {
                VisibleItems.RemoveAt(i);
            }
        }

        for (var targetIdx = 0; targetIdx < desired.Count; targetIdx++)
        {
            var target = desired[targetIdx];
            if (targetIdx < VisibleItems.Count && ReferenceEquals(VisibleItems[targetIdx], target))
            {
                continue;
            }

            var existingIdx = -1;
            for (var j = targetIdx + 1; j < VisibleItems.Count; j++)
            {
                if (ReferenceEquals(VisibleItems[j], target))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                VisibleItems.Move(existingIdx, targetIdx);
            }
            else
            {
                VisibleItems.Insert(targetIdx, target);
            }
        }
    }

    private void OnChildCheckedChanged()
    {
        if (_suppressPropagation)
        {
            return;
        }

        RecalculateTriStateFromChildren();
        _onSelectionChanged();
    }

    public void RecalculateTriStateFromChildren()
    {
        if (Items.Count == 0)
        {
            _isChecked = false;
        }
        else if (Items.All(i => i.IsChecked))
        {
            _isChecked = true;
        }
        else if (Items.All(i => !i.IsChecked))
        {
            _isChecked = false;
        }
        else
        {
            _isChecked = null;
        }

        OnPropertyChanged(nameof(IsChecked));
    }
}

public sealed class BackupItemNodeViewModel : ObservableObject
{
    private readonly Action _notifyParent;
    private bool _isChecked;
    private bool _isVisible = true;

    public BackupItemNodeViewModel(DiscoveredItem model, Action notifyParent)
    {
        Model = model;
        _notifyParent = notifyParent;
        _isChecked = model.DefaultSelected;
    }

    public DiscoveredItem Model { get; }
    public string DisplayName => Model.DisplayName;
    public string TokenizedPath => Model.TokenizedDisplayPath;
    public bool IsDirectory => Model.IsDirectory;
    public long SizeBytes => Model.TotalBytes;
    public string FormattedSize => ByteSizeFormatter.Format(Model.TotalBytes);
    public DateTimeOffset LastModifiedUtc => Model.EffectiveLastModifiedUtc;
    public string ModifiedText => LastModifiedUtc == DateTimeOffset.MinValue
        ? "—"
        : LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public int FileCount => Model.FileCount;
    public string FileCountNumberText => $"{Model.FileCount:N0}";
    public string FileCountText => $"{Model.Files.Count:N0} file(s)";
    public bool HasRegistry => Model.RegistryTargets.Count > 0;
    public string RegistryText => Model.RegistryTargets.Count > 0 ? $"+ {Model.RegistryTargets.Count} HKCU key(s)" : string.Empty;
    public bool IsTruncated => Model.IsTruncated;
    public string TruncationWarning => Model.TruncationWarning ?? string.Empty;

    public string TypeBadge
    {
        get
        {
            if (Model.IsDirectory)
            {
                return "DIR";
            }

            var ext = Path.GetExtension(DisplayName);
            if (string.IsNullOrWhiteSpace(ext))
            {
                return "FILE";
            }

            var clean = ext.TrimStart('.').ToUpperInvariant();
            return clean.Length > 5 ? clean[..5] : clean;
        }
    }

    public string NameColorHex
    {
        get
        {
            if (Model.IsDirectory)
            {
                return "#60A5FA";
            }

            var ext = Path.GetExtension(DisplayName).ToLowerInvariant();
            return ext switch
            {
                ".exe" or ".bat" or ".cmd" or ".ps1" or ".msi" => "#34D399",
                ".sav" or ".save" or ".sl2" or ".srm" or ".ps2" or ".mcr" or ".ess" or ".fos" => "#FBBF24",
                ".json" or ".toml" or ".yaml" or ".yml" or ".ini" or ".cfg" or ".xml" => "#C084FC",
                ".zip" or ".7z" or ".rar" or ".zst" or ".gz" or ".iso" => "#F87171",
                ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "#F472B6",
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" => "#38BDF8",
                ".doc" or ".docx" or ".pdf" or ".xlsx" or ".pptx" => "#93C5FD",
                _ => "#F3F4F6"
            };
        }
    }

    public string FullTooltip
    {
        get
        {
            var pathLine = !string.IsNullOrWhiteSpace(Model.SourcePath) ? Model.SourcePath : TokenizedPath;
            var kindLine = Model.IsDirectory
                ? $"Folder • {FileCount:N0} file(s) • {FormattedSize} • Modified {ModifiedText}"
                : $"File • {FormattedSize} • Modified {ModifiedText}";
            var hint = Model.IsDirectory
                ? "Click to highlight in Explorer • Double-click to open folder on the right"
                : "Click to highlight in Explorer • Double-click to open file";
            var parts = new List<string> { DisplayName, pathLine, kindLine };
            if (HasRegistry) parts.Add(RegistryText);
            if (IsTruncated && !string.IsNullOrWhiteSpace(TruncationWarning)) parts.Add(TruncationWarning);
            parts.Add(hint);
            return string.Join(Environment.NewLine, parts);
        }
    }

    public string ResolveAbsolutePath(PathTokenizer tokenizer)
    {
        if (!string.IsNullOrWhiteSpace(Model.SourcePath))
        {
            return Model.SourcePath;
        }

        if (!string.IsNullOrWhiteSpace(TokenizedPath) &&
            tokenizer.TryDetokenize(TokenizedPath, out var detokenized) &&
            (File.Exists(detokenized) || Directory.Exists(detokenized)))
        {
            return PathTokenizer.NormalizePath(detokenized);
        }

        if (Model.Files.Count > 0)
        {
            var firstFile = Model.Files[0].SourceAbsolutePath;
            return Model.IsDirectory
                ? (Path.GetDirectoryName(firstFile) ?? firstFile)
                : firstFile;
        }

        return tokenizer.Detokenize(TokenizedPath);
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
            {
                _notifyParent();
            }
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    internal void SetCheckedSilent(bool value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    public bool Matches(string query)
    {
        if (DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            TypeBadge.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Model.SourceKind == DiscoverySourceKind.ProfileFolder)
        {
            return false;
        }

        return TokenizedPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (Model.SignatureId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }
}

public sealed record ConflictOverrideChoice(string Label, ConflictResolutionMode? Mode);

public sealed class RestoreCategoryNodeViewModel : ObservableObject
{
    public static IReadOnlyList<ConflictOverrideChoice> ConflictOverrideChoices { get; } =
    [
        new("Use Global Conflict Rule", null),
        new("Backup Existing (.bak) & Overwrite", ConflictResolutionMode.BackupExistingToBak),
        new("Overwrite Existing", ConflictResolutionMode.OverwriteExisting),
        new("Keep Newer File", ConflictResolutionMode.KeepNewer),
        new("Skip if Exists", ConflictResolutionMode.SkipIfExists)
    ];

    private readonly Action _onChanged;
    private bool? _isChecked = true;
    private bool _isExpanded = true;
    private bool _isVisible = true;
    private bool _suppress;
    private ConflictOverrideChoice _selectedOverride;

    public RestoreCategoryNodeViewModel(string categoryName, IEnumerable<SnapshotGroupInfo> groups, Action onChanged)
    {
        CategoryName = categoryName;
        _onChanged = onChanged;
        _selectedOverride = ConflictOverrideChoices[0];

        Groups = new ObservableCollection<RestoreGroupNodeViewModel>(
            groups.Select(g => new RestoreGroupNodeViewModel(g, OnChildChanged)));
        RecalculateFromChildren();
    }

    public string CategoryName { get; }
    public ObservableCollection<RestoreGroupNodeViewModel> Groups { get; }
    public string FormattedSize => ByteSizeFormatter.Format(Groups.Sum(g => g.Model.TotalBytes));
    public string CountSummary => $"{Groups.Sum(g => g.Model.FileCount)} files";

    public ConflictOverrideChoice SelectedOverride
    {
        get => _selectedOverride;
        set
        {
            if (SetProperty(ref _selectedOverride, value))
            {
                _onChanged();
            }
        }
    }

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            var target = value ?? false;
            if (_isChecked == target)
            {
                return;
            }

            _isChecked = target;
            OnPropertyChanged();

            if (!_suppress)
            {
                _suppress = true;
                foreach (var g in Groups)
                {
                    g.SetCheckedSilent(target);
                }
                _suppress = false;
                _onChanged();
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public void ApplyFilter(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            IsVisible = true;
            foreach (var g in Groups)
            {
                g.IsVisible = true;
            }
            return;
        }

        var catMatches = CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase);
        var anyVisible = false;
        foreach (var g in Groups)
        {
            var match = catMatches || g.Matches(query);
            g.IsVisible = match;
            if (match)
            {
                anyVisible = true;
            }
        }

        IsVisible = anyVisible;
        if (anyVisible)
        {
            IsExpanded = true;
        }
    }

    private void OnChildChanged()
    {
        if (_suppress)
        {
            return;
        }

        RecalculateFromChildren();
        _onChanged();
    }

    public void RecalculateFromChildren()
    {
        if (Groups.Count == 0)
        {
            _isChecked = false;
        }
        else if (Groups.All(g => g.IsChecked))
        {
            _isChecked = true;
        }
        else if (Groups.All(g => !g.IsChecked))
        {
            _isChecked = false;
        }
        else
        {
            _isChecked = null;
        }

        OnPropertyChanged(nameof(IsChecked));
    }
}

public sealed class RestoreGroupNodeViewModel : ObservableObject
{
    private readonly Action _notifyParent;
    private bool _isChecked = true;
    private bool _isVisible = true;
    private TargetInstallStatus _installStatus;

    public RestoreGroupNodeViewModel(SnapshotGroupInfo model, Action notifyParent)
    {
        Model = model;
        _notifyParent = notifyParent;
        _installStatus = model.InstallStatus;
        // Select installed and user profile items by default; leave missing apps easy to toggle or stage in Watch Mode
        _isChecked = model.InstallStatus != TargetInstallStatus.NotDetected;
    }

    public SnapshotGroupInfo Model { get; }
    public string DisplayName => Model.DisplayName;
    public string SamplePath => Model.SampleDestinationPath;
    public string FormattedSize => ByteSizeFormatter.Format(Model.TotalBytes);
    public string CountsBadge => Model.RegistryKeyCount > 0
        ? $"{Model.FileCount} files • {Model.RegistryKeyCount} reg"
        : $"{Model.FileCount} files";

    public TargetInstallStatus InstallStatus
    {
        get => _installStatus;
        set
        {
            if (SetProperty(ref _installStatus, value))
            {
                OnPropertyChanged(nameof(InstallStatusText));
            }
        }
    }

    public string InstallStatusText => InstallStatus switch
    {
        TargetInstallStatus.Installed => "Installed on PC",
        TargetInstallStatus.NotDetected => "App Not Yet Installed",
        _ => "User Profile"
    };

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
            {
                _notifyParent();
            }
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    internal void SetCheckedSilent(bool value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    public bool Matches(string query) =>
        DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        SamplePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        InstallStatusText.Contains(query, StringComparison.OrdinalIgnoreCase);
}

public sealed class SelectablePackageViewModel : ObservableObject
{
    private bool _isSelected = true;

    public SelectablePackageViewModel(PackageManagerEntry entry)
    {
        Entry = entry;
    }

    public PackageManagerEntry Entry { get; }
    public string Manager => Entry.Manager;
    public string PackageId => Entry.PackageId;
    public string Name => Entry.Name;
    public string Version => Entry.Version;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class TokenRemapRow : ObservableObject
{
    private string _currentLocalPath;
    private bool _isRemapped;

    public TokenRemapRow(string token, string sourcePath, string currentLocalPath, bool isRemapped)
    {
        Token = token;
        SourcePath = sourcePath;
        DefaultLocalPath = currentLocalPath;
        _currentLocalPath = currentLocalPath;
        _isRemapped = isRemapped;
    }

    public string Token { get; }
    public string SourcePath { get; }
    public string DefaultLocalPath { get; }

    public string CurrentLocalPath
    {
        get => _currentLocalPath;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (SetProperty(ref _currentLocalPath, trimmed))
            {
                IsRemapped = !string.Equals(
                    PathTokenizer.NormalizePath(SourcePath),
                    PathTokenizer.NormalizePath(trimmed),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public bool IsRemapped
    {
        get => _isRemapped;
        private set => SetProperty(ref _isRemapped, value);
    }

    public void ResetToDefault() => CurrentLocalPath = DefaultLocalPath;
}

public sealed record DryRunFileRow(
    string ActionBadge,
    string DestinationPath,
    string Category,
    string FormattedSize,
    string RepathBadge,
    string Reason);

public sealed record DryRunRegistryRow(
    string ActionBadge,
    string KeyPath,
    int ValueCount,
    int RepathedCount,
    string Details);

public sealed record AuditLogItemViewModel(
    string TimeText,
    AuditSeverity Severity,
    string SeverityLabel,
    string Stage,
    string Message,
    string? TargetPath);
