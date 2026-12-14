using WinStateMigrator.App.Infrastructure;

namespace WinStateMigrator.App.ViewModels;

public enum NavSectionKind
{
    Category,
    BackupManager,
    AdvancedSearch,
    FileExplorer,
    DisplayLayouts,
    RgbLighting,
    SoundCustomizer,
    CameraStudio,
    DriverUpdates,
    SystemSpeed,
    ProWindowsSetup,
    Win11Debloat,
    FullTools,
    ActivityLog,
    Settings
}

public enum WorkspaceLayoutMode
{
    SideBySide,
    Swapped,
    TopBottom,
    FullList,
    FullExplorer
}

public sealed record LayoutModeOption(string Label, WorkspaceLayoutMode Mode);

public sealed class DriveSelectionOption : ObservableObject
{
    private bool _isSelected;

    public DriveSelectionOption(string driveRoot, bool isSelected)
    {
        DriveRoot = driveRoot;
        _isSelected = isSelected;
    }

    public string DriveRoot { get; }
    public string Label => DriveRoot.TrimEnd('\\');

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class NavSectionItem : ObservableObject
{
    private string _badgeText = string.Empty;
    private bool _isSelected;

    public NavSectionItem(
        string key,
        string title,
        string subtitle,
        NavSectionKind kind,
        bool supportsDrivePicker = false,
        string folderSlug = "")
    {
        Key = key;
        Title = title;
        Subtitle = subtitle;
        Kind = kind;
        SupportsDrivePicker = supportsDrivePicker;
        FolderSlug = string.IsNullOrWhiteSpace(folderSlug) ? key.Replace(" ", "").Replace("&", "") : folderSlug;
    }

    public string Key { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public NavSectionKind Kind { get; }
    public bool SupportsDrivePicker { get; }
    public string FolderSlug { get; }

    public string BadgeText
    {
        get => _badgeText;
        set => SetProperty(ref _badgeText, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
