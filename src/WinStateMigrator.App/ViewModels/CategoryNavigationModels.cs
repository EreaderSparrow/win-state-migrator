using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;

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
    Settings,
    DevDiagnostics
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

public sealed record CombinePolicyOption(string Label, MergeDuplicatePolicy Policy);

public sealed class DriveSelectionOption : ObservableObject
{
    private bool _isSelected;

    public DriveSelectionOption(string driveRoot, bool isSelected, string? customLabel = null)
    {
        DriveRoot = driveRoot;
        _isSelected = isSelected;
        Label = string.IsNullOrWhiteSpace(customLabel) ? driveRoot.TrimEnd('\\') : customLabel;
    }

    public string DriveRoot { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class DriveTabOptionViewModel : ObservableObject
{
    private SourceDriveContext _context;
    private bool _isSelected;
    private string _statusBadge = string.Empty;

    public DriveTabOptionViewModel(SourceDriveContext context, bool isSelected)
    {
        _context = context;
        _isSelected = isSelected;
    }

    public SourceDriveContext Context
    {
        get => _context;
        set
        {
            if (SetProperty(ref _context, value))
            {
                OnPropertyChanged(nameof(PillLabel));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string ContextId => _context.ContextId;
    public string DriveRoot => _context.DriveRoot;
    public bool IsWindowsInstance => _context.Kind is DriveContextKind.ActiveWindows or DriveContextKind.SecondaryWindows;
    public bool IsActiveWindows => _context.IsActiveWindows;
    public string PillLabel => _context.DriveLabel;

    public string TooltipText => _context.Kind switch
    {
        DriveContextKind.ActiveWindows => $"Active Windows installation on {_context.DriveRoot} (User: {_context.UserName})",
        DriveContextKind.SecondaryWindows => $"Secondary Windows installation detected on {_context.DriveRoot} (User: {_context.UserName})",
        _ => $"Data / Storage drive {_context.DriveRoot}"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string StatusBadge
    {
        get => _statusBadge;
        set => SetProperty(ref _statusBadge, value);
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
