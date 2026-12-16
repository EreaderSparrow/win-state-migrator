using System.Collections.ObjectModel;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class BackupCategoryNodeViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool? _isChecked = true;
    private bool _isExpanded = true;
    private bool _isVisible = true;
    private bool _suppressPropagation;

    public BackupCategoryNodeViewModel(DiscoveredCategory model, Action onSelectionChanged)
    {
        Name = model.Name;
        Description = model.Description;
        _onSelectionChanged = onSelectionChanged;

        Items = new ObservableCollection<BackupItemNodeViewModel>(
            model.Items.Select(i => new BackupItemNodeViewModel(i, OnChildCheckedChanged)));

        RecalculateTriStateFromChildren();
    }

    public string Name { get; }
    public string Description { get; }
    public ObservableCollection<BackupItemNodeViewModel> Items { get; }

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

    public void ApplyFilter(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            IsVisible = true;
            foreach (var item in Items)
            {
                item.IsVisible = true;
            }
            return;
        }

        var catMatches = Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         Description.Contains(query, StringComparison.OrdinalIgnoreCase);

        var anyChildVisible = false;
        foreach (var item in Items)
        {
            var match = catMatches || item.Matches(query);
            item.IsVisible = match;
            if (match)
            {
                anyChildVisible = true;
            }
        }

        IsVisible = anyChildVisible;
        if (anyChildVisible)
        {
            IsExpanded = true;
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
    public string FormattedSize => ByteSizeFormatter.Format(Model.TotalBytes);
    public string FileCountText => $"{Model.Files.Count} file(s)";
    public bool HasRegistry => Model.RegistryTargets.Count > 0;
    public string RegistryText => Model.RegistryTargets.Count > 0 ? $"+ {Model.RegistryTargets.Count} HKCU key(s)" : string.Empty;
    public bool IsTruncated => Model.IsTruncated;
    public string TruncationWarning => Model.TruncationWarning ?? string.Empty;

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
        TokenizedPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (Model.SignatureId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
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
