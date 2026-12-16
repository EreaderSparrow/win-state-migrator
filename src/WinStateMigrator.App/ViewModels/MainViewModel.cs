using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record TerminalLineItemViewModel(
    string TimeText,
    string Tag,
    string Text,
    string TagColorHex,
    string TextColorHex);

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Action<string> _externalFileOpener;
    private CancellationTokenSource? _activeCts;
    private Views.OperationReportWindow? _activeLiveReportWindow;
    private bool _isBusy;
    private double _progressPercent;
    private bool _isIndeterminate;
    private string _currentPhase = "Idle";
    private string _currentItem = "Ready — 100% offline, zero telemetry.";
    private string _throughputText = "0.0 MB/s";
    private string _countersText = "0 / 0 files";
    private int _vssCount;
    private int _skippedWarningCount;

    public static IReadOnlyList<LayoutModeOption> LayoutModeOptions { get; } =
    [
        new("Side-by-Side (List | Explorer)", WorkspaceLayoutMode.SideBySide),
        new("Swapped (Explorer | List)", WorkspaceLayoutMode.Swapped),
        new("Top / Bottom Split", WorkspaceLayoutMode.TopBottom),
        new("Focus: List Only", WorkspaceLayoutMode.FullList),
        new("Focus: Explorer Only", WorkspaceLayoutMode.FullExplorer)
    ];

    private NavSectionItem _selectedSection;
    private bool _isCategoryRestoreMode;
    private int _fullToolsTabIndex;
    private LayoutModeOption _selectedLayoutMode;
    private bool _isExplorerPoppedOut;
    private bool _isSearchPoppedOut;
    private bool _isTerminalExpanded = true;

    public MainViewModel(Action<string>? externalFileOpener = null)
    {
        _externalFileOpener = externalFileOpener ?? OpenFileWithDefaultApp;
        IsElevated = ElevationHelper.IsProcessElevated();
        MachineContextBadge = $"{Environment.UserName}@{Environment.MachineName}";
        ElevationBadgeText = IsElevated ? "Admin (VSS Ready)" : "Standard User";

        AuditLogs = [];
        TerminalLines = [];
        LiveTerminalBus.LineWritten += OnLiveTerminalLineWritten;
        Backup = new BackupViewModel(this);
        Restore = new RestoreViewModel(this);
        FileExplorer = new FileExplorerViewModel(this);
        FileExplorer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileExplorerViewModel.CurrentDirectory))
            {
                Backup.UseExplorerFolderAsTargetCommand.RaiseCanExecuteChanged();
            }
        };
        AdvancedSearch = new AdvancedSearchViewModel(this);
        BackupManager = new BackupManagerViewModel(this);
        DisplayLayouts = new DisplayLayoutsViewModel(this);
        RgbLighting = new RgbLightingViewModel(this);
        SoundCustomizer = new SoundCustomizerViewModel(this);
        CameraStudio = new CameraStudioViewModel(this);
        DriverUpdates = new DriverUpdatesViewModel(this);
        SystemSpeed = new SystemSpeedViewModel(this);
        ProWindowsSetup = new ProWindowsSetupViewModel(this);
        Win11Debloat = new Win11DebloatViewModel(this);
        Settings = new SettingsViewModel(this);
        DevDiagnostics = new DevQaDiagnosticsViewModel(this);
        _selectedLayoutMode = LayoutModeOptions[0];

        CategorySections =
        [
            new(CategoryMapper.Gaming, "Gaming", "Game saves (official, repacks, Steam-emu, PCGamingWiki 20k+ DB), emulators & mod managers", NavSectionKind.Category, supportsDrivePicker: true, folderSlug: "Gaming"),
            new(CategoryMapper.Software, "Software", "Discord, Chrome, Vegas Pro, OBS, VS Code, terminals, utilities & AppData configs", NavSectionKind.Category, folderSlug: "Software"),
            new(CategoryMapper.Downloads, "Downloads", "Your Downloads folder — view all files & subfolders, sort columns, inspect, backup or move", NavSectionKind.Category, folderSlug: "Downloads"),
            new(CategoryMapper.Documents, "Documents", "Your Documents folder — view all files & subfolders, sort columns, inspect, backup or move", NavSectionKind.Category, folderSlug: "Documents"),
            new(CategoryMapper.Desktop, "Desktop", "Your Desktop folder — view all files & subfolders, sort columns, inspect, backup or move", NavSectionKind.Category, folderSlug: "Desktop"),
            new(CategoryMapper.Pictures, "Pictures", "Your Pictures folder — view all files & subfolders, sort columns, inspect, backup or move", NavSectionKind.Category, folderSlug: "Pictures"),
            new(CategoryMapper.Videos, "Videos", "Your Videos folder — view all files & subfolders, sort columns, inspect, backup or move", NavSectionKind.Category, folderSlug: "Videos")
        ];

        ToolSections =
        [
            new("BackupManager", "Backup Manager", "View, verify, merge duplicate backups (keep latest file), and manage snapshots", NavSectionKind.BackupManager),
            new("AdvancedSearch", "Advanced Search", "Multi-drive search by video/file type, size, date, partial name or regex — move or copy files across drives", NavSectionKind.AdvancedSearch),
            new("FileExplorer", "File Explorer", "Linux-inspired browser with real folder sizes, absolute size sort, views, UTF-8 / xxd preview & terminal launch", NavSectionKind.FileExplorer),
            new("DisplayLayouts", "Display Layouts", "Save & auto-switch desktop icon & app window positions for 1, 2, or 3+ monitor setups", NavSectionKind.DisplayLayouts),
            new("RgbLighting", "RGB & Lighting", "Control Gigabyte, Sapphire, ASUS, MSI, PNY, Zotac, Razer, Logitech & Corsair RGB + AIO Watercooler LCD", NavSectionKind.RgbLighting),
            new("SoundCustomizer", "Sound & Mic", "Per-device 10-band Speaker EQ, Studio Mic tuning & live Discord/Game Voice Changers", NavSectionKind.SoundCustomizer),
            new("CameraStudio", "Camera Studio", "Universal UVC & Anker C200/C300 webcam tweaker: permanent focus lock, FOV, color grading, privacy masks & firmware lab", NavSectionKind.CameraStudio),
            new("DriverUpdates", "Driver Updates", "Official WHQL & vendor driver updates for GPU, CPU, Motherboard, Sound Card, LAN/Wi-Fi & USB + Driver Backup", NavSectionKind.DriverUpdates),
            new("SystemSpeed", "System Speed", "CCleaner-style junk cleaner, Startup Apps manager, and hidden Windows 11 speed/gaming tweaks", NavSectionKind.SystemSpeed),
            new("ProWindowsSetup", "Pro OS Setup", "Essential power-user & fresh-Windows settings: classic right-click menu, show all tray icons, file extensions, hidden files, 1:1 raw mouse & more", NavSectionKind.ProWindowsSetup),
            new("Win11Debloat", "Win11 Debloat", "1-click safe Windows 11 debloat: Copilot, OneDrive, telemetry, ads, background apps & bloatware", NavSectionKind.Win11Debloat),
            new("FullSnapshotTools", "Full Snapshot & Apps", "Multi-category backup/restore, Dry-Run Diff Preview, Winget app reinstall & Watch Mode", NavSectionKind.FullTools),
            new("ActivityLog", "Activity Log", "Complete timestamped audit log of scans, backups, restores & file moves", NavSectionKind.ActivityLog),
            new("Settings", "Settings", "Startup with Windows, automatic GitHub updates, backup defaults, RGB/AIO LCD & driver preferences", NavSectionKind.Settings)
        ];

#if WAOM_DEV_DIAGNOSTICS
        ToolSections.Add(new("DevDiagnostics", "QA Diagnostics (DEV)", "Dev-only live automated QA test suites & benchmarks (Waves 1–6, hard 10 GB write cap)", NavSectionKind.DevDiagnostics));
#endif

        var startupCfg = AppSettingsService.Load();
        _isTerminalExpanded = startupCfg.ShowTerminalOnStartup;
        Backup.UseZstdCompression = startupCfg.UseZstdByDefault;
        Backup.VerifyIntegrity = startupCfg.VerifyHashesByDefault;
        if (!string.IsNullOrWhiteSpace(startupCfg.DefaultBackupFolder))
        {
            Backup.DestinationPath = startupCfg.DefaultBackupFolder;
            BackupManager.BackupRootPath = startupCfg.DefaultBackupFolder;
        }
        DriverUpdates.CreateRestorePointBeforeInstall = startupCfg.CreateRestorePointBeforeDrivers;

        var normalizedStartupKey = CategorySections.Any(s => s.Key.Equals(startupCfg.DefaultStartupSectionKey, StringComparison.OrdinalIgnoreCase)) ||
                                   ToolSections.Any(s => s.Key.Equals(startupCfg.DefaultStartupSectionKey, StringComparison.OrdinalIgnoreCase))
            ? startupCfg.DefaultStartupSectionKey
            : CategoryMapper.Normalize(startupCfg.DefaultStartupSectionKey);

        var defaultNav = CategorySections.Concat(ToolSections)
            .FirstOrDefault(s => s.Key.Equals(normalizedStartupKey, StringComparison.OrdinalIgnoreCase))
            ?? CategorySections[0];

        _selectedSection = defaultNav;
        _selectedSection.IsSelected = true;

        SelectSectionCommand = new RelayCommand(param =>
        {
            if (param is NavSectionItem item)
            {
                SelectedSection = item;
            }
        });

        RelaunchAsAdminCommand = new RelayCommand(RelaunchElevated, () => !IsElevated && !IsBusy);
        CancelOperationCommand = new RelayCommand(CancelActiveOperation, () => IsBusy);
        ExportAuditLogCommand = new AsyncRelayCommand(ExportAuditLogAsync, () => AuditLogs.Count > 0, HandleUnhandledError);
        ClearAuditLogCommand = new RelayCommand(() =>
        {
            AuditLogs.Clear();
            ExportAuditLogCommand.RaiseCanExecuteChanged();
            RefreshSidebarBadges();
        }, () => AuditLogs.Count > 0 && !IsBusy);

        ToggleTerminalCommand = new RelayCommand(() => IsTerminalExpanded = !IsTerminalExpanded);
        ClearTerminalCommand = new RelayCommand(() => TerminalLines.Clear());
        CopyTerminalCommand = new RelayCommand(() =>
        {
            if (TerminalLines.Count == 0) return;
            var text = string.Join(Environment.NewLine, TerminalLines.Select(l => $"[{l.TimeText}] [{l.Tag}] {l.Text}"));
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                LiveTerminalBus.Success("Copied terminal output to clipboard.");
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Warn($"Clipboard is busy: {ex.Message}");
            }
        });

        SwitchToBackupModeCommand = new RelayCommand(() => IsCategoryRestoreMode = false);
        SwitchToRestoreModeCommand = new RelayCommand(() => IsCategoryRestoreMode = true);

        ScanActiveCategoryCommand = new AsyncRelayCommand(
            () => Backup.ScanSingleCategoryAsync(SelectedSection.Key),
            () => !IsBusy && IsCategoryView,
            HandleUnhandledError);

        AddCustomFolderActiveCategoryCommand = new AsyncRelayCommand(
            () => Backup.AddCustomFolderForCategoryAsync(SelectedSection.Key),
            () => !IsBusy && IsCategoryView,
            HandleUnhandledError);

        SelectAllActiveCategoryCommand = new RelayCommand(
            () =>
            {
                if (IsCategoryRestoreMode)
                {
                    Restore.SetCategoryGroupsChecked(SelectedSection.Key, true);
                }
                else
                {
                    Backup.SetCategoryChecked(SelectedSection.Key, true);
                }
            },
            () => !IsBusy && IsCategoryView);

        ClearActiveCategoryCommand = new RelayCommand(
            () =>
            {
                if (IsCategoryRestoreMode)
                {
                    Restore.SetCategoryGroupsChecked(SelectedSection.Key, false);
                }
                else
                {
                    Backup.SetCategoryChecked(SelectedSection.Key, false);
                }
            },
            () => !IsBusy && IsCategoryView);

        BackupActiveCategoryCommand = new AsyncRelayCommand(
            () => Backup.StartCategoryBackupAsync(SelectedSection.Key, SelectedSection.FolderSlug),
            () => IsCategoryView && Backup.CanBackupCategory(SelectedSection.Key),
            HandleUnhandledError);

        DryRunActiveCategoryCommand = new AsyncRelayCommand(
            () => Restore.RunCategoryDryRunAsync(SelectedSection.Key),
            () => IsCategoryView && Restore.CanRestoreCategory(SelectedSection.Key),
            HandleUnhandledError);

        RestoreActiveCategoryCommand = new AsyncRelayCommand(
            () => Restore.ExecuteCategoryRestoreAsync(SelectedSection.Key),
            () => IsCategoryView && Restore.CanRestoreCategory(SelectedSection.Key),
            HandleUnhandledError);

        HighlightBackupItemCommand = new RelayCommand(param =>
        {
            if (param is BackupItemNodeViewModel item)
            {
                _ = HighlightBackupItemAsync(item);
            }
        });

        OpenBackupItemCommand = new RelayCommand(param =>
        {
            if (param is BackupItemNodeViewModel item)
            {
                _ = OpenBackupItemAsync(item);
            }
        });

        InspectBackupItemCommand = HighlightBackupItemCommand;

        InspectRestoreGroupCommand = new RelayCommand(param =>
        {
            if (param is RestoreGroupNodeViewModel group)
            {
                if (SelectedLayoutMode.Mode == WorkspaceLayoutMode.FullList && !IsExplorerPoppedOut)
                {
                    SelectedLayoutMode = LayoutModeOptions[0];
                }
                FileExplorer.InspectTokenizedOrAbsolutePath(group.SamplePath);
            }
        });

        AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Info,
            "Startup",
            IsElevated
                ? "WAOM running with Administrator privileges (Volume Shadow Copy ready for locked files)."
                : "WAOM running in Standard User mode. Click 'Admin (VSS)' if you need VSS for exclusively locked files."));

        Backup.RefreshDriveTabBadges(_selectedSection.Key);
        Backup.RefreshCommandStates();
        RefreshActiveCategoryCommands();
    }

    public BackupViewModel Backup { get; }
    public RestoreViewModel Restore { get; }
    public FileExplorerViewModel FileExplorer { get; }
    public AdvancedSearchViewModel AdvancedSearch { get; }
    public BackupManagerViewModel BackupManager { get; }
    public DisplayLayoutsViewModel DisplayLayouts { get; }
    public RgbLightingViewModel RgbLighting { get; }
    public SoundCustomizerViewModel SoundCustomizer { get; }
    public CameraStudioViewModel CameraStudio { get; }
    public DriverUpdatesViewModel DriverUpdates { get; }
    public SystemSpeedViewModel SystemSpeed { get; }
    public ProWindowsSetupViewModel ProWindowsSetup { get; }
    public Win11DebloatViewModel Win11Debloat { get; }
    public SettingsViewModel Settings { get; }
    public DevQaDiagnosticsViewModel DevDiagnostics { get; }
    public ObservableCollection<AuditLogItemViewModel> AuditLogs { get; }
    public ObservableCollection<TerminalLineItemViewModel> TerminalLines { get; }
    public ObservableCollection<NavSectionItem> CategorySections { get; }
    public ObservableCollection<NavSectionItem> ToolSections { get; }

    public bool IsElevated { get; }
    public string MachineContextBadge { get; }
    public string ElevationBadgeText { get; }

    public RelayCommand RelaunchAsAdminCommand { get; }
    public RelayCommand CancelOperationCommand { get; }
    public AsyncRelayCommand ExportAuditLogCommand { get; }
    public RelayCommand ClearAuditLogCommand { get; }
    public RelayCommand ToggleTerminalCommand { get; }
    public RelayCommand ClearTerminalCommand { get; }
    public RelayCommand CopyTerminalCommand { get; }

    public bool IsTerminalExpanded
    {
        get => _isTerminalExpanded;
        set
        {
            if (SetProperty(ref _isTerminalExpanded, value))
            {
                OnPropertyChanged(nameof(TerminalToggleButtonLabel));
            }
        }
    }

    public string TerminalToggleButtonLabel => IsTerminalExpanded ? ">_ Hide Terminal" : ">_ Show Terminal";

    public RelayCommand SwitchToBackupModeCommand { get; }
    public RelayCommand SwitchToRestoreModeCommand { get; }
    public RelayCommand SelectSectionCommand { get; }
    public AsyncRelayCommand ScanActiveCategoryCommand { get; }
    public AsyncRelayCommand AddCustomFolderActiveCategoryCommand { get; }
    public RelayCommand SelectAllActiveCategoryCommand { get; }
    public RelayCommand ClearActiveCategoryCommand { get; }
    public AsyncRelayCommand BackupActiveCategoryCommand { get; }
    public AsyncRelayCommand DryRunActiveCategoryCommand { get; }
    public AsyncRelayCommand RestoreActiveCategoryCommand { get; }
    public RelayCommand HighlightBackupItemCommand { get; }
    public RelayCommand OpenBackupItemCommand { get; }
    public RelayCommand InspectBackupItemCommand { get; }
    public RelayCommand InspectRestoreGroupCommand { get; }

    /// <summary>
    /// Single-click action on a left-panel row: highlights that file or folder in the File Explorer on the right.
    /// </summary>
    public Task HighlightBackupItemAsync(BackupItemNodeViewModel item)
    {
        if (SelectedLayoutMode.Mode == WorkspaceLayoutMode.FullList && !IsExplorerPoppedOut)
        {
            SelectedLayoutMode = LayoutModeOptions[0];
        }

        var tokenizer = Backup.GetActiveTokenizerForCategory(SelectedSection.Key);
        var isDotfileItem = item.Model.SourceKind == DiscoverySourceKind.Dotfile ||
                            item.TokenizedPath.EndsWith("\\.*", StringComparison.OrdinalIgnoreCase);

        if (isDotfileItem)
        {
            var userProfile = tokenizer.TryDetokenize("%USERPROFILE%", out var profileDir) && Directory.Exists(profileDir)
                ? profileDir
                : (item.Model.Files.Count > 0 ? Path.GetDirectoryName(item.Model.Files[0].SourceAbsolutePath) ?? item.TokenizedPath : item.TokenizedPath);
            return FileExplorer.NavigateToAsync(userProfile, recordHistory: true, dotfilesOnly: true);
        }

        var targetPath = item.ResolveAbsolutePath(tokenizer);
        return FileExplorer.HighlightPathInExplorerAsync(targetPath, dotfilesOnly: false);
    }

    /// <summary>
    /// Double-click action on a left-panel row:
    /// - If it's a folder, opens that folder inside the File Explorer pane on the right.
    /// - If it's a file (e.g., Word doc, txt, zip), opens the file directly using its associated Windows application.
    /// </summary>
    public Task OpenBackupItemAsync(BackupItemNodeViewModel item)
    {
        var tokenizer = Backup.GetActiveTokenizerForCategory(SelectedSection.Key);
        var isDotfileItem = item.Model.SourceKind == DiscoverySourceKind.Dotfile ||
                            item.TokenizedPath.EndsWith("\\.*", StringComparison.OrdinalIgnoreCase);

        if (isDotfileItem)
        {
            if (SelectedLayoutMode.Mode == WorkspaceLayoutMode.FullList && !IsExplorerPoppedOut)
            {
                SelectedLayoutMode = LayoutModeOptions[0];
            }

            var userProfile = tokenizer.TryDetokenize("%USERPROFILE%", out var profileDir) && Directory.Exists(profileDir)
                ? profileDir
                : (item.Model.Files.Count > 0 ? Path.GetDirectoryName(item.Model.Files[0].SourceAbsolutePath) ?? item.TokenizedPath : item.TokenizedPath);
            return FileExplorer.NavigateToAsync(userProfile, recordHistory: true, dotfilesOnly: true);
        }

        var targetPath = item.ResolveAbsolutePath(tokenizer);

        if (Directory.Exists(targetPath))
        {
            if (SelectedLayoutMode.Mode == WorkspaceLayoutMode.FullList && !IsExplorerPoppedOut)
            {
                SelectedLayoutMode = LayoutModeOptions[0];
            }

            return FileExplorer.NavigateToAsync(targetPath, recordHistory: true, dotfilesOnly: false);
        }

        if (File.Exists(targetPath))
        {
            try
            {
                _externalFileOpener(targetPath);
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Warn($"Could not open '{item.DisplayName}': {ex.Message}");
                SetStatusPhase("Open Failed", ex.Message);
            }

            return Task.CompletedTask;
        }

        // Fallback if path no longer exists on disk: navigate Explorer to nearest existing parent
        if (SelectedLayoutMode.Mode == WorkspaceLayoutMode.FullList && !IsExplorerPoppedOut)
        {
            SelectedLayoutMode = LayoutModeOptions[0];
        }
        return FileExplorer.HighlightPathInExplorerAsync(targetPath, dotfilesOnly: false);
    }

    private static void OpenFileWithDefaultApp(string filePath)
    {
        Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
    }

    public NavSectionItem SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (value is not null && !ReferenceEquals(_selectedSection, value))
            {
                _selectedSection.IsSelected = false;
                _selectedSection = value;
                _selectedSection.IsSelected = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCategoryView));
                OnPropertyChanged(nameof(IsBackupManagerView));
                OnPropertyChanged(nameof(IsAdvancedSearchView));
                OnPropertyChanged(nameof(IsFileExplorerView));
                OnPropertyChanged(nameof(IsDisplayLayoutsView));
                OnPropertyChanged(nameof(IsRgbLightingView));
                OnPropertyChanged(nameof(IsSoundCustomizerView));
                OnPropertyChanged(nameof(IsCameraStudioView));
                OnPropertyChanged(nameof(IsDriverUpdatesView));
                OnPropertyChanged(nameof(IsSystemSpeedView));
                OnPropertyChanged(nameof(IsProWindowsSetupView));
                OnPropertyChanged(nameof(IsWin11DebloatView));
                OnPropertyChanged(nameof(IsFullToolsView));
                OnPropertyChanged(nameof(IsActivityLogView));
                OnPropertyChanged(nameof(IsSettingsView));
                OnPropertyChanged(nameof(IsDevDiagnosticsView));
                OnPropertyChanged(nameof(ShowDrivePicker));
                OnPropertyChanged(nameof(ShowGameMultiDrivePicker));
                OnPropertyChanged(nameof(ShowPerDriveTabBar));
                OnPropertyChanged(nameof(ShowMultiWindowsBanner));
                OnPropertyChanged(nameof(IsGameSavesCategory));
                OnPropertyChanged(nameof(ActiveBackupCategory));
                OnPropertyChanged(nameof(ActiveRestoreCategory));
                OnPropertyChanged(nameof(HasActiveBackupItems));
                OnPropertyChanged(nameof(HasActiveRestoreGroups));
                OnPropertyChanged(nameof(ActiveCategoryBackupSummary));
                OnPropertyChanged(nameof(ScanActiveCategoryButtonLabel));
                OnPropertyChanged(nameof(BackupActiveCategoryButtonLabel));
                OnPropertyChanged(nameof(RestoreActiveCategoryButtonLabel));
                Backup.RefreshDriveTabBadges(_selectedSection.Key);
                RefreshActiveCategoryCommands();
                if (_selectedSection.Kind == NavSectionKind.Category &&
                    IsCategoryBackupMode &&
                    CategoryMapper.IsUserFolderCategory(_selectedSection.Key))
                {
                    var resolvedFolder = Backup.GetResolvedFolderForCategory(_selectedSection.Key);
                    if (!string.IsNullOrWhiteSpace(resolvedFolder) &&
                        Directory.Exists(resolvedFolder) &&
                        !string.Equals(
                            Path.TrimEndingDirectorySeparator(FileExplorer.CurrentDirectory ?? string.Empty),
                            Path.TrimEndingDirectorySeparator(resolvedFolder),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        FileExplorer.InspectTokenizedOrAbsolutePath(resolvedFolder, dotfilesOnly: false);
                    }
                }
                else if (_selectedSection.Kind == NavSectionKind.RgbLighting)
                {
                    RgbLighting.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.SoundCustomizer)
                {
                    SoundCustomizer.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.CameraStudio)
                {
                    CameraStudio.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.DriverUpdates)
                {
                    DriverUpdates.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.SystemSpeed)
                {
                    SystemSpeed.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.ProWindowsSetup)
                {
                    ProWindowsSetup.OnSectionActivated();
                }
                else if (_selectedSection.Kind == NavSectionKind.Settings)
                {
                    Settings.RefreshRgbProfileChoices();
                }
            }
        }
    }

    public bool IsCategoryRestoreMode
    {
        get => _isCategoryRestoreMode;
        set
        {
            if (SetProperty(ref _isCategoryRestoreMode, value))
            {
                OnPropertyChanged(nameof(IsCategoryBackupMode));
                OnPropertyChanged(nameof(ShowDrivePicker));
                OnPropertyChanged(nameof(ShowGameMultiDrivePicker));
                OnPropertyChanged(nameof(ShowPerDriveTabBar));
                OnPropertyChanged(nameof(ShowMultiWindowsBanner));
                RefreshActiveCategoryCommands();
            }
        }
    }

    public bool IsCategoryBackupMode => !IsCategoryRestoreMode;
    public bool IsCategoryView => SelectedSection?.Kind == NavSectionKind.Category;
    public bool IsBackupManagerView => SelectedSection?.Kind == NavSectionKind.BackupManager;
    public bool IsAdvancedSearchView => SelectedSection?.Kind == NavSectionKind.AdvancedSearch;
    public bool IsFileExplorerView => SelectedSection?.Kind == NavSectionKind.FileExplorer;
    public bool IsDisplayLayoutsView => SelectedSection?.Kind == NavSectionKind.DisplayLayouts;
    public bool IsRgbLightingView => SelectedSection?.Kind == NavSectionKind.RgbLighting;
    public bool IsSoundCustomizerView => SelectedSection?.Kind == NavSectionKind.SoundCustomizer;
    public bool IsCameraStudioView => SelectedSection?.Kind == NavSectionKind.CameraStudio;
    public bool IsDriverUpdatesView => SelectedSection?.Kind == NavSectionKind.DriverUpdates;
    public bool IsSystemSpeedView => SelectedSection?.Kind == NavSectionKind.SystemSpeed;
    public bool IsProWindowsSetupView => SelectedSection?.Kind == NavSectionKind.ProWindowsSetup;
    public bool IsWin11DebloatView => SelectedSection?.Kind == NavSectionKind.Win11Debloat;
    public bool IsFullToolsView => SelectedSection?.Kind == NavSectionKind.FullTools;
    public bool IsActivityLogView => SelectedSection?.Kind == NavSectionKind.ActivityLog;
    public bool IsSettingsView => SelectedSection?.Kind == NavSectionKind.Settings;
    public bool IsDevDiagnosticsView => SelectedSection?.Kind == NavSectionKind.DevDiagnostics;
    public bool ShowDrivePicker => IsCategoryView && IsCategoryBackupMode && (SelectedSection?.SupportsDrivePicker ?? false);
    public bool ShowGameMultiDrivePicker => IsCategoryView && IsCategoryBackupMode && IsGameSavesCategory;
    public bool ShowPerDriveTabBar => IsCategoryView && IsCategoryBackupMode && !IsGameSavesCategory;
    public bool ShowMultiWindowsBanner => IsCategoryView && IsCategoryBackupMode && !IsGameSavesCategory && Backup.HasMultipleWindowsInstances;
    public bool IsGameSavesCategory => IsCategoryView && SelectedSection is not null && SelectedSection.Key.Equals(CategoryMapper.Gaming, StringComparison.OrdinalIgnoreCase);

    public MissingFolderPrompt? ActiveCategoryMissingPrompt =>
        IsCategoryView && IsCategoryBackupMode ? Backup.GetMissingFolderPromptForCategory(SelectedSection.Key) : null;

    public bool HasActiveMissingFolderPrompt => ActiveCategoryMissingPrompt is not null && !HasActiveBackupItems;
    public bool HasEmptyNonMissingPrompt => !HasActiveBackupItems && !HasActiveMissingFolderPrompt;

    public string? ActiveCategoryResolvedFolder =>
        ShowPerDriveTabBar ? Backup.GetResolvedFolderForCategory(SelectedSection.Key) : null;

    public bool HasActiveResolvedFolder => ShowPerDriveTabBar && !string.IsNullOrWhiteSpace(ActiveCategoryResolvedFolder);

    public string ActiveSourceFolderLabel =>
        Backup.SelectedDriveContext is not null && !string.IsNullOrWhiteSpace(ActiveCategoryResolvedFolder)
            ? $"Source ({Backup.SelectedDriveContext.PillLabel}): {ActiveCategoryResolvedFolder}"
            : string.Empty;

    public string MissingFolderTitle =>
        ActiveCategoryMissingPrompt is not null
            ? $"Couldn't locate {ActiveCategoryMissingPrompt.DisplayName} on {ActiveCategoryMissingPrompt.DriveRoot}"
            : string.Empty;

    public string MissingFolderSubtitle =>
        ActiveCategoryMissingPrompt is not null
            ? $"{ActiveCategoryMissingPrompt.CheckedPathsSummary} Point WAOM to the folder on this disk, or browse to it in the Explorer pane on the right."
            : string.Empty;

    public string PointMissingFolderButtonLabel =>
        ActiveCategoryMissingPrompt is not null
            ? $"Point to {ActiveCategoryMissingPrompt.DisplayName} Folder..."
            : "Point to Folder...";

    public LayoutModeOption SelectedLayoutMode
    {
        get => _selectedLayoutMode;
        set => SetProperty(ref _selectedLayoutMode, value);
    }

    public bool IsExplorerPoppedOut
    {
        get => _isExplorerPoppedOut;
        set => SetProperty(ref _isExplorerPoppedOut, value);
    }

    public bool IsSearchPoppedOut
    {
        get => _isSearchPoppedOut;
        set => SetProperty(ref _isSearchPoppedOut, value);
    }

    public void SelectFileExplorerSection()
    {
        SelectedSection = ToolSections.First(s => s.Kind == NavSectionKind.FileExplorer);
    }

    public BackupCategoryNodeViewModel? ActiveBackupCategory =>
        IsCategoryView ? Backup.FindCategory(SelectedSection.Key) : null;

    public RestoreCategoryNodeViewModel? ActiveRestoreCategory =>
        IsCategoryView ? Restore.FindCategory(SelectedSection.Key) : null;

    public bool HasActiveBackupItems => ActiveBackupCategory is { Items.Count: > 0 };
    public bool HasActiveRestoreGroups => ActiveRestoreCategory is { Groups.Count: > 0 };

    public string ScanActiveCategoryButtonLabel => $"Scan {SelectedSection.Title}";
    public string BackupActiveCategoryButtonLabel => $"Backup {SelectedSection.Title}";
    public string RestoreActiveCategoryButtonLabel => $"Restore {SelectedSection.Title}";

    public string ActiveCategoryBackupSummary
    {
        get
        {
            if (!IsCategoryView)
            {
                return string.Empty;
            }

            var selected = Backup.GetSelectedItems(SelectedSection.Key);
            var files = selected.Sum(i => i.Files.Count);
            var bytes = selected.Sum(i => i.TotalBytes);
            return $"{selected.Count} item(s) selected • {files:N0} files • {ByteSizeFormatter.Format(bytes)}";
        }
    }

    public int FullToolsTabIndex
    {
        get => _fullToolsTabIndex;
        set => SetProperty(ref _fullToolsTabIndex, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RelaunchAsAdminCommand.RaiseCanExecuteChanged();
                CancelOperationCommand.RaiseCanExecuteChanged();
                ClearAuditLogCommand.RaiseCanExecuteChanged();
                Backup.RefreshCommandStates();
                Restore.RefreshCommandStates();
                BackupManager.RefreshCommandStates();
                DisplayLayouts.RefreshCommandStates();
                RgbLighting.RefreshCommandStates();
                SoundCustomizer.RefreshCommandStates();
                CameraStudio.RefreshCommandStates();
                DriverUpdates.RefreshCommandStates();
                SystemSpeed.RefreshCommandStates();
                ProWindowsSetup.RefreshCommandStates();
                Win11Debloat.RefreshCommandStates();
                Settings.RefreshCommandStates();
                RefreshActiveCategoryCommands();
            }
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => SetProperty(ref _isIndeterminate, value);
    }

    public string CurrentPhase
    {
        get => _currentPhase;
        private set => SetProperty(ref _currentPhase, value);
    }

    public string CurrentItem
    {
        get => _currentItem;
        private set => SetProperty(ref _currentItem, value);
    }

    public string ThroughputText
    {
        get => _throughputText;
        private set => SetProperty(ref _throughputText, value);
    }

    public string CountersText
    {
        get => _countersText;
        private set => SetProperty(ref _countersText, value);
    }

    public int VssCount
    {
        get => _vssCount;
        private set => SetProperty(ref _vssCount, value);
    }

    public int SkippedWarningCount
    {
        get => _skippedWarningCount;
        private set => SetProperty(ref _skippedWarningCount, value);
    }

    public void OpenDryRunPreviewInTools()
    {
        SelectedSection = ToolSections.First(s => s.Kind == NavSectionKind.FullTools);
        FullToolsTabIndex = 1; // Full Restore tab
        Restore.SelectedSubTabIndex = 1; // Dry-Run Diff Preview sub-tab
    }

    public void RefreshSidebarBadges()
    {
        foreach (var sec in CategorySections)
        {
            var cat = Backup.FindCategory(sec.Key);
            sec.BadgeText = cat is { Items.Count: > 0 } ? $"{cat.Items.Count}" : string.Empty;
        }

        var logSec = ToolSections.FirstOrDefault(s => s.Kind == NavSectionKind.ActivityLog);
        if (logSec is not null)
        {
            logSec.BadgeText = AuditLogs.Count > 0 ? $"{AuditLogs.Count}" : string.Empty;
        }
    }

    public void RefreshActiveCategoryCommands()
    {
        OnPropertyChanged(nameof(IsGameSavesCategory));
        OnPropertyChanged(nameof(ShowGameMultiDrivePicker));
        OnPropertyChanged(nameof(ShowPerDriveTabBar));
        OnPropertyChanged(nameof(ShowMultiWindowsBanner));
        OnPropertyChanged(nameof(ActiveBackupCategory));
        OnPropertyChanged(nameof(ActiveRestoreCategory));
        OnPropertyChanged(nameof(HasActiveBackupItems));
        OnPropertyChanged(nameof(HasActiveRestoreGroups));
        OnPropertyChanged(nameof(ActiveCategoryBackupSummary));
        OnPropertyChanged(nameof(ActiveCategoryMissingPrompt));
        OnPropertyChanged(nameof(HasActiveMissingFolderPrompt));
        OnPropertyChanged(nameof(HasEmptyNonMissingPrompt));
        OnPropertyChanged(nameof(ActiveCategoryResolvedFolder));
        OnPropertyChanged(nameof(HasActiveResolvedFolder));
        OnPropertyChanged(nameof(ActiveSourceFolderLabel));
        OnPropertyChanged(nameof(MissingFolderTitle));
        OnPropertyChanged(nameof(MissingFolderSubtitle));
        OnPropertyChanged(nameof(PointMissingFolderButtonLabel));

        ScanActiveCategoryCommand?.RaiseCanExecuteChanged();
        AddCustomFolderActiveCategoryCommand?.RaiseCanExecuteChanged();
        SelectAllActiveCategoryCommand?.RaiseCanExecuteChanged();
        ClearActiveCategoryCommand?.RaiseCanExecuteChanged();
        BackupActiveCategoryCommand?.RaiseCanExecuteChanged();
        DryRunActiveCategoryCommand?.RaiseCanExecuteChanged();
        RestoreActiveCategoryCommand?.RaiseCanExecuteChanged();
    }

    public async Task ExecuteManagedOperationAsync(string operationTitle, Func<CancellationToken, Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        _activeCts = new CancellationTokenSource();
        using var sleepGuard = SystemSleepGuard.Acquire();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        CurrentPhase = operationTitle;
        CurrentItem = "Starting...";
        ThroughputText = "0.0 MB/s";
        LiveTerminalBus.Info($"── Starting: {operationTitle} ──");

        try
        {
            await work(_activeCts.Token);
            if (!_activeCts.IsCancellationRequested)
            {
                ProgressPercent = 100;
                CurrentPhase = "Ready";
                CurrentItem = $"{operationTitle} completed.";
                LiveTerminalBus.Success($"── Completed: {operationTitle} ──");
            }
        }
        catch (OperationCanceledException)
        {
            CurrentPhase = "Cancelled";
            CurrentItem = $"{operationTitle} was cancelled by user.";
            AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Cancelled", CurrentItem));
        }
        catch (Exception ex)
        {
            HandleUnhandledError(ex);
        }
        finally
        {
            IsIndeterminate = false;
            _activeCts.Dispose();
            _activeCts = null;
            IsBusy = false;
        }
    }

    public async Task ExecuteManagedOperationWithLiveReportAsync(
        string operationTitle,
        string initialSubtitle,
        Func<CancellationToken, Task<OperationReportData?>> work)
    {
        if (IsBusy)
        {
            return;
        }

        Views.OperationReportWindow? liveWin = null;
        RunOnUiThread(() =>
        {
            liveWin = new Views.OperationReportWindow(operationTitle, initialSubtitle, CancelActiveOperation);
            var owner = Application.Current?.MainWindow;
            if (owner is not null && owner.IsLoaded && owner.IsVisible)
            {
                liveWin.Owner = owner;
            }
            liveWin.Show();
            _activeLiveReportWindow = liveWin;
        });

        OperationReportData? completedReport = null;
        string? cancelledMsg = null;
        string? errorMsg = null;

        _activeCts = new CancellationTokenSource();
        using var sleepGuard = SystemSleepGuard.Acquire();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        CurrentPhase = operationTitle;
        CurrentItem = initialSubtitle;
        ThroughputText = "0.0 MB/s";
        LiveTerminalBus.Info($"── Starting: {operationTitle} ──");

        try
        {
            completedReport = await work(_activeCts.Token);
            if (!_activeCts.IsCancellationRequested)
            {
                ProgressPercent = 100;
                CurrentPhase = "Ready";
                CurrentItem = $"{operationTitle} completed.";
                LiveTerminalBus.Success($"── Completed: {operationTitle} ──");
            }
        }
        catch (OperationCanceledException)
        {
            CurrentPhase = "Cancelled";
            cancelledMsg = $"{operationTitle} was cancelled by user.";
            CurrentItem = cancelledMsg;
            AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Cancelled", cancelledMsg));
        }
        catch (Exception ex)
        {
            errorMsg = ex.Message;
            AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Error, "Error", ex.Message));
            RunOnUiThread(() =>
            {
                CurrentPhase = "Error";
                CurrentItem = ex.Message;
            });
        }
        finally
        {
            IsIndeterminate = false;
            _activeCts.Dispose();
            _activeCts = null;
            _activeLiveReportWindow = null;
            IsBusy = false;
        }

        if (liveWin is not null)
        {
            RunOnUiThread(() =>
            {
                var owner = Application.Current?.MainWindow;
                if (owner is not null && owner.WindowState == WindowState.Minimized)
                {
                    owner.WindowState = WindowState.Normal;
                }

                if (completedReport is not null)
                {
                    liveWin.TransitionToFinalReport(completedReport);
                }
                else if (cancelledMsg is not null)
                {
                    liveWin.TransitionToCancelledOrError(operationTitle, cancelledMsg, isCancelled: true);
                }
                else if (errorMsg is not null)
                {
                    liveWin.TransitionToCancelledOrError(operationTitle, errorMsg, isCancelled: false);
                }
                else
                {
                    liveWin.TransitionToCancelledOrError(operationTitle, "No items were processed.", isCancelled: true);
                }
            });
        }
    }

    public IProgress<OperationProgress> CreateProgressReporter() =>
        new Progress<OperationProgress>(p =>
        {
            IsIndeterminate = p.TotalFiles <= 0;
            ProgressPercent = p.TotalFiles > 0 ? (p.ProcessedFiles * 100.0) / p.TotalFiles : 0;
            CurrentPhase = p.Phase;
            CurrentItem = string.IsNullOrWhiteSpace(p.CurrentItem) ? CurrentItem : p.CurrentItem;
            ThroughputText = $"{p.ThroughputMegabytesPerSec:F1} MB/s";
            CountersText = $"{p.ProcessedFiles:N0} / {p.TotalFiles:N0} files";
            VssCount = p.VssFilesRead;
            SkippedWarningCount = p.SkippedLockedFiles;

            _activeLiveReportWindow?.UpdateLiveProgress(p);

            if (p.LatestLog is not null)
            {
                AppendLog(p.LatestLog);
            }
        });

    public void SetStatusPhase(string phase, string detail)
    {
        PostToUiThreadBackground(() =>
        {
            CurrentPhase = phase;
            CurrentItem = detail;
            _activeLiveReportWindow?.UpdateLiveStage(phase, detail);
        });
    }

    public void AppendLog(AuditLogEntry entry, bool echoToTerminal = true)
    {
        PostToUiThreadBackground(() =>
        {
            _activeLiveReportWindow?.AppendLiveLog(entry);

            AuditLogs.Insert(0, new AuditLogItemViewModel(
                TimeText: entry.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                Severity: entry.Severity,
                SeverityLabel: entry.Severity.ToString().ToUpperInvariant(),
                Stage: entry.Stage,
                Message: entry.Message,
                TargetPath: entry.TargetPath));

            while (AuditLogs.Count > 1000)
            {
                AuditLogs.RemoveAt(AuditLogs.Count - 1);
            }

            ExportAuditLogCommand.RaiseCanExecuteChanged();
            ClearAuditLogCommand.RaiseCanExecuteChanged();
            RefreshSidebarBadges();
        });

        if (echoToTerminal)
        {
            var kind = entry.Severity switch
            {
                AuditSeverity.Success => TerminalLineKind.Success,
                AuditSeverity.Warning => TerminalLineKind.Warning,
                AuditSeverity.Error => TerminalLineKind.Error,
                _ => TerminalLineKind.Info
            };
            LiveTerminalBus.Write(kind, entry.Stage.ToUpperInvariant(), entry.Message);
        }
    }

    private void OnLiveTerminalLineWritten(TerminalLogLine line)
    {
        var (tagHex, textHex) = line.Kind switch
        {
            TerminalLineKind.Command => ("#FBBF24", "#FDE68A"),
            TerminalLineKind.Output => ("#94A3B8", "#CBD5E1"),
            TerminalLineKind.Success => ("#34D399", "#A7F3D0"),
            TerminalLineKind.Warning => ("#F59E0B", "#FDE68A"),
            TerminalLineKind.Error => ("#F87171", "#FCA5A5"),
            _ => ("#60A5FA", "#E2E8F0")
        };

        PostToUiThreadBackground(() =>
        {
            TerminalLines.Add(new TerminalLineItemViewModel(
                line.TimeText,
                line.Tag,
                line.Text,
                tagHex,
                textHex));

            var maxLines = Math.Clamp(AppSettingsService.Load().MaxTerminalLines, 100, 10000);
            while (TerminalLines.Count > maxLines)
            {
                TerminalLines.RemoveAt(0);
            }
        });
    }

    public async Task RunPostLaunchTasksAsync(bool isWindowsAutoStart)
    {
        try
        {
            // Ensure Windows 11 system tray auto-promoter runs if enabled
            await Task.Run(() => ProWindowsSetupService.InitializeFromSettingsOnStartup());

            // Apply per-device Windows Boot Default audio profiles & pre-hook physical speakers on startup
            if (IsElevated)
            {
                await Task.Run(() => SoundCustomizerService.ApplyStartupAudioProfilesOnBoot(preHookAllActiveSpeakers: true));
                await SoundCustomizer.ReloadAfterStartupBootInitAsync();
            }

            // Apply Windows Boot Default camera profiles, Virtual Firmware Overrides & Anti-Hunt Focus-Lock Guardian
            await Task.Run(() => CameraStudioService.ApplyStartupCameraProfilesOnBoot());

            await Task.Delay(1000);

            if (isWindowsAutoStart)
            {
                try
                {
                    var dlSettings = DisplayLayoutService.LoadSettings();
                    if (DisplayLayoutService.IsStartupAutoApplyEnabled())
                    {
                        var monitors = DisplayLayoutService.GetConnectedMonitors();
                        var profiles = DisplayLayoutService.LoadProfiles();
                        var match = DisplayLayoutService.FindBestMatchingProfile(profiles, monitors, dlSettings);
                        if (match is not null)
                        {
                            DisplayLayoutService.ApplyProfile(match, monitors, dlSettings);
                            LiveTerminalBus.Success($"Applied startup Display Layout profile '{match.Name}'.");
                        }
                    }
                }
                catch { }
            }

            await RgbLighting.RunStartupHardwareActionsAsync();
            await Settings.CheckAndRunAutoUpdateAsync(isAutomaticLaunchCheck: true);
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Post-launch startup check note: {ex.Message}");
        }
    }

    public void ShowOperationReport(OperationReportData report)
    {
        RunOnUiThread(() =>
        {
            var win = new Views.OperationReportWindow(report);
            var owner = Application.Current?.MainWindow;
            if (owner is not null && owner.IsLoaded && owner.IsVisible)
            {
                win.Owner = owner;
                if (owner.WindowState == WindowState.Minimized)
                {
                    owner.WindowState = WindowState.Normal;
                }
            }

            win.Loaded += (_, _) =>
            {
                win.Activate();
                win.Focus();
            };

            win.ShowDialog();
        });
    }

    public void HandleUnhandledError(Exception ex)
    {
        AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Error, "Error", ex.Message));
        RunOnUiThread(() =>
        {
            CurrentPhase = "Error";
            CurrentItem = ex.Message;
            MessageBox.Show(ex.Message, "WAOM Error", MessageBoxButton.OK, MessageBoxImage.Error);
        });
    }

    public void PostToUiThreadBackground(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            // Non-blocking Background priority ensures user input (e.g. clicking Cancel) ALWAYS preempts log bursts!
            dispatcher.BeginInvoke(action, System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (TaskCanceledException)
        {
            // Ignore late background callbacks during shutdown
        }
    }

    public void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            dispatcher.Invoke(action);
        }
        catch (TaskCanceledException)
        {
            // Ignore late background log/UI callbacks during application shutdown
        }
    }

    private void CancelActiveOperation()
    {
        _activeCts?.Cancel();
    }

    private void RelaunchElevated()
    {
        if (ElevationHelper.TryRelaunchAsAdministrator())
        {
            Application.Current?.Shutdown();
        }
    }

    private async Task ExportAuditLogAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Audit Report Log",
            FileName = "restore_report.log",
            Filter = "Log Files (*.log)|*.log|Text Files (*.txt)|*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# WAOM (Windows All-In-One Maintenance) Audit Log — Exported {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(new string('=', 80));

        foreach (var item in AuditLogs.Reverse())
        {
            sb.AppendFormat("[{0}] [{1,-8}] [{2,-10}] {3}", item.TimeText, item.SeverityLabel, item.Stage, item.Message);
            if (!string.IsNullOrWhiteSpace(item.TargetPath))
            {
                sb.Append(" | ").Append(item.TargetPath);
            }
            sb.AppendLine();
        }

        await File.WriteAllTextAsync(dialog.FileName, sb.ToString(), Encoding.UTF8);
        AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Export", $"Exported audit report to '{dialog.FileName}'.", dialog.FileName));
    }

    public void Dispose()
    {
        LiveTerminalBus.LineWritten -= OnLiveTerminalLineWritten;
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        Restore.Dispose();
        FileExplorer.Dispose();
        AdvancedSearch.Dispose();
        DisplayLayouts.Dispose();
        RgbLighting.Dispose();
        SoundCustomizer.Dispose();
        CameraStudio.Dispose();
        DevDiagnostics.Dispose();
    }
}
