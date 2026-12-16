using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record AutoUpdateModeOption(string Label, GitHubAutoUpdateMode Mode);
public sealed record StartupPageOption(string Label, string SectionKey);
public sealed record LcdIntervalOption(string Label, int IntervalMs);
public sealed record TempUnitOption(string Label, bool UseFahrenheit);
public sealed record AioLcdPresetChoice(string Id, string Name, string Label);

public sealed class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private bool _loading;
    private bool _savingSelf;

    private bool _launchWithWindows;
    private bool _startMinimizedOnBoot;
    private bool _runHeadlessTrayOnStartup = true;
    private bool _closeButtonMinimizesToTray;
    private StartupPageOption _selectedStartupPage;
    private bool _showTerminalOnStartup;
    private int _selectedMaxTerminalLines;

    private AutoUpdateModeOption _selectedAutoUpdateMode;
    private string _updateStatusText;

    private string _defaultBackupFolder = string.Empty;
    private bool _useZstdByDefault = true;
    private bool _verifyHashesByDefault = true;
    private ConflictResolutionMode _selectedDefaultConflictMode = ConflictResolutionMode.KeepNewer;

    private bool _autoScanDriversAndRgbOnTabOpen = true;
    private bool _createRestorePointBeforeDrivers = true;
    private bool _applyStartupRgbProfile;
    private bool _rgbLightsOutOnShutdown = true;
    private bool _keepAioVideoAliveInBackground = true;
    private string _selectedStartupRgbProfileName = string.Empty;
    private bool _autoStartAioLcdOnLaunch;
    private AioLcdPresetChoice? _selectedStartupAioLcdPreset;
    private string _defaultAioLcdMediaPath = string.Empty;
    private LcdIntervalOption _selectedLcdInterval;
    private TempUnitOption _selectedTempUnit;

    public static IReadOnlyList<AutoUpdateModeOption> AutoUpdateModeOptions { get; } =
    [
        new("Auto-Download & Install on Launch (Default)", GitHubAutoUpdateMode.AutoInstallOnLaunch),
        new("Check on Launch & Ask Before Installing", GitHubAutoUpdateMode.PromptBeforeInstall),
        new("Manual Check Only", GitHubAutoUpdateMode.ManualOnly)
    ];

    public static IReadOnlyList<StartupPageOption> StartupPageOptions { get; } =
    [
        new("Gaming (Saves & Emulators)", CategoryMapper.Gaming),
        new("Software & AppData", CategoryMapper.Software),
        new("Downloads", CategoryMapper.Downloads),
        new("Documents", CategoryMapper.Documents),
        new("Desktop", CategoryMapper.Desktop),
        new("Pictures", CategoryMapper.Pictures),
        new("Videos", CategoryMapper.Videos),
        new("Backup Manager", "BackupManager"),
        new("Advanced Search", "AdvancedSearch"),
        new("File Explorer", "FileExplorer"),
        new("Display Layouts", "DisplayLayouts"),
        new("RGB & Lighting", "RgbLighting"),
        new("Sound & Mic", "SoundCustomizer"),
        new("Camera Studio", "CameraStudio"),
        new("Driver Updates", "DriverUpdates"),
        new("System Speed", "SystemSpeed"),
        new("Pro OS Setup", "ProWindowsSetup"),
        new("Win11 Debloat", "Win11Debloat"),
        new("Settings", "Settings")
    ];

    public static IReadOnlyList<int> MaxTerminalLineOptions { get; } = [250, 600, 1500, 5000];

    public static IReadOnlyList<ConflictResolutionMode> ConflictModeOptions { get; } =
    [
        ConflictResolutionMode.KeepNewer,
        ConflictResolutionMode.OverwriteExisting,
        ConflictResolutionMode.SkipIfExists
    ];

    public static IReadOnlyList<LcdIntervalOption> LcdIntervalOptions { get; } =
    [
        new("250 ms (Fast Smooth)", 250),
        new("450 ms (Balanced Default)", 450),
        new("800 ms (Ultra Low-CPU)", 800)
    ];

    public static IReadOnlyList<TempUnitOption> TempUnitOptions { get; } =
    [
        new("Celsius (°C)", false),
        new("Fahrenheit (°F)", true)
    ];

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        _selectedStartupPage = StartupPageOptions[0];
        _selectedAutoUpdateMode = AutoUpdateModeOptions[0];
        _selectedLcdInterval = LcdIntervalOptions[1];
        _selectedTempUnit = TempUnitOptions[0];
        _updateStatusText = $"Installed version: {CurrentVersionText} • Ready to check GitHub ({RepositorySlug}).";

        RgbProfileNames = [];
        AioLcdPresetChoices = [];

        CheckForUpdatesNowCommand = new AsyncRelayCommand(() => CheckAndRunAutoUpdateAsync(isAutomaticLaunchCheck: false), () => !_main.IsBusy, _main.HandleUnhandledError);
        OpenGitHubReleasesCommand = new RelayCommand(OpenGitHubReleases);
        BrowseDefaultBackupFolderCommand = new RelayCommand(BrowseDefaultBackupFolder);
        BrowseDefaultLcdMediaCommand = new RelayCommand(BrowseDefaultLcdMedia);
        ClearDefaultLcdMediaCommand = new RelayCommand(() => DefaultAioLcdMediaPath = string.Empty);
        OpenConfigFolderCommand = new RelayCommand(() => OpenFolderInExplorer(AppSettingsService.GetAppDataRoot()));
        OpenLogsFolderCommand = new RelayCommand(() => OpenFolderInExplorer(Path.Combine(AppSettingsService.GetAppDataRoot(), "logs")));
        ClearSavedArchivePasswordsCommand = new RelayCommand(() =>
        {
            ArchivePasswordStore.ClearAllSavedPasswords();
            UpdateStatusText = "Cleared all saved archive passwords from DPAPI cache.";
            LiveTerminalBus.Info("Cleared all saved archive passwords.");
        });
        ResetSettingsCommand = new RelayCommand(ResetToDefaults);

        AppSettingsService.SettingsChanged += OnExternalSettingsChanged;
        LoadFromSettings(AppSettingsService.Load());
    }

    private void OnExternalSettingsChanged(AppSettings updated)
    {
        if (_savingSelf) return;
        Application.Current?.Dispatcher?.InvokeAsync(() => LoadFromSettings(updated));
    }

    public string CurrentVersionText => GitHubAutoUpdateService.GetCurrentVersionText();
    public string ExecutablePathText => Environment.ProcessPath ?? AppContext.BaseDirectory;
    public string RepositorySlug => "EreaderSparrow/win-state-migrator";

    public ObservableCollection<string> RgbProfileNames { get; }
    public ObservableCollection<AioLcdPresetChoice> AioLcdPresetChoices { get; }

    public AsyncRelayCommand CheckForUpdatesNowCommand { get; }
    public RelayCommand OpenGitHubReleasesCommand { get; }
    public RelayCommand BrowseDefaultBackupFolderCommand { get; }
    public RelayCommand BrowseDefaultLcdMediaCommand { get; }
    public RelayCommand ClearDefaultLcdMediaCommand { get; }
    public RelayCommand OpenConfigFolderCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }
    public RelayCommand ClearSavedArchivePasswordsCommand { get; }
    public RelayCommand ResetSettingsCommand { get; }

    public bool RgbLightsOutOnShutdown
    {
        get => _rgbLightsOutOnShutdown;
        set { if (SetProperty(ref _rgbLightsOutOnShutdown, value)) PersistCurrent(); }
    }

    public bool KeepAioVideoAliveInBackground
    {
        get => _keepAioVideoAliveInBackground;
        set { if (SetProperty(ref _keepAioVideoAliveInBackground, value)) PersistCurrent(); }
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        set => SetProperty(ref _updateStatusText, value);
    }

    public bool LaunchWithWindows
    {
        get => _launchWithWindows;
        set
        {
            if (SetProperty(ref _launchWithWindows, value) && !_loading)
            {
                var (ok, msg) = StartupTaskService.SetLaunchWithWindows(value);
                if (!ok)
                {
                    _loading = true;
                    SetProperty(ref _launchWithWindows, !value);
                    _loading = false;
                }
                UpdateStatusText = msg;
                PersistCurrent();
            }
        }
    }

    public bool StartMinimizedOnBoot
    {
        get => _startMinimizedOnBoot;
        set { if (SetProperty(ref _startMinimizedOnBoot, value)) PersistCurrent(); }
    }

    public bool RunHeadlessTrayOnStartup
    {
        get => _runHeadlessTrayOnStartup;
        set { if (SetProperty(ref _runHeadlessTrayOnStartup, value)) PersistCurrent(); }
    }

    public bool CloseButtonMinimizesToTray
    {
        get => _closeButtonMinimizesToTray;
        set { if (SetProperty(ref _closeButtonMinimizesToTray, value)) PersistCurrent(); }
    }

    public StartupPageOption SelectedStartupPage
    {
        get => _selectedStartupPage;
        set { if (SetProperty(ref _selectedStartupPage, value)) PersistCurrent(); }
    }

    public bool ShowTerminalOnStartup
    {
        get => _showTerminalOnStartup;
        set
        {
            if (SetProperty(ref _showTerminalOnStartup, value))
            {
                if (!_loading) _main.IsTerminalExpanded = value;
                PersistCurrent();
            }
        }
    }

    public int SelectedMaxTerminalLines
    {
        get => _selectedMaxTerminalLines;
        set { if (SetProperty(ref _selectedMaxTerminalLines, value)) PersistCurrent(); }
    }

    public AutoUpdateModeOption SelectedAutoUpdateMode
    {
        get => _selectedAutoUpdateMode;
        set { if (SetProperty(ref _selectedAutoUpdateMode, value)) PersistCurrent(); }
    }

    public string DefaultBackupFolder
    {
        get => _defaultBackupFolder;
        set
        {
            if (SetProperty(ref _defaultBackupFolder, value))
            {
                OnPropertyChanged(nameof(DefaultBackupFolderFreeSpaceText));
                if (!_loading && !string.IsNullOrWhiteSpace(value))
                {
                    _main.Backup.DestinationPath = value;
                    _main.BackupManager.BackupRootPath = value;
                }
                PersistCurrent();
            }
        }
    }

    public string DefaultBackupFolderFreeSpaceText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_defaultBackupFolder))
            {
                return "Auto (picks the non-system drive with the most free space)";
            }

            if (DiskSpacePreflightService.TryGetAvailableFreeSpace(_defaultBackupFolder, out var freeBytes))
            {
                var root = Path.GetPathRoot(Path.GetFullPath(_defaultBackupFolder)) ?? _defaultBackupFolder;
                return $"Available free space on {root}: {ByteSizeFormatter.Format(freeBytes)}";
            }

            return "Warning: Drive or path is currently unavailable.";
        }
    }

    public bool UseZstdByDefault
    {
        get => _useZstdByDefault;
        set
        {
            if (SetProperty(ref _useZstdByDefault, value))
            {
                if (!_loading) _main.Backup.UseZstdCompression = value;
                PersistCurrent();
            }
        }
    }

    public bool VerifyHashesByDefault
    {
        get => _verifyHashesByDefault;
        set
        {
            if (SetProperty(ref _verifyHashesByDefault, value))
            {
                if (!_loading) _main.Backup.VerifyIntegrity = value;
                PersistCurrent();
            }
        }
    }

    public ConflictResolutionMode SelectedDefaultConflictMode
    {
        get => _selectedDefaultConflictMode;
        set { if (SetProperty(ref _selectedDefaultConflictMode, value)) PersistCurrent(); }
    }

    public bool AutoScanDriversAndRgbOnTabOpen
    {
        get => _autoScanDriversAndRgbOnTabOpen;
        set { if (SetProperty(ref _autoScanDriversAndRgbOnTabOpen, value)) PersistCurrent(); }
    }

    public bool CreateRestorePointBeforeDrivers
    {
        get => _createRestorePointBeforeDrivers;
        set
        {
            if (SetProperty(ref _createRestorePointBeforeDrivers, value))
            {
                if (!_loading) _main.DriverUpdates.CreateRestorePointBeforeInstall = value;
                PersistCurrent();
            }
        }
    }

    public bool ApplyStartupRgbProfile
    {
        get => _applyStartupRgbProfile;
        set { if (SetProperty(ref _applyStartupRgbProfile, value)) PersistCurrent(); }
    }

    public string SelectedStartupRgbProfileName
    {
        get => _selectedStartupRgbProfileName;
        set { if (SetProperty(ref _selectedStartupRgbProfileName, value ?? string.Empty)) PersistCurrent(); }
    }

    public bool AutoStartAioLcdOnLaunch
    {
        get => _autoStartAioLcdOnLaunch;
        set { if (SetProperty(ref _autoStartAioLcdOnLaunch, value)) PersistCurrent(); }
    }

    public AioLcdPresetChoice? SelectedStartupAioLcdPreset
    {
        get => _selectedStartupAioLcdPreset;
        set { if (SetProperty(ref _selectedStartupAioLcdPreset, value)) PersistCurrent(); }
    }

    public string DefaultAioLcdMediaPath
    {
        get => _defaultAioLcdMediaPath;
        set { if (SetProperty(ref _defaultAioLcdMediaPath, value ?? string.Empty)) PersistCurrent(); }
    }

    public LcdIntervalOption SelectedLcdInterval
    {
        get => _selectedLcdInterval;
        set { if (SetProperty(ref _selectedLcdInterval, value)) PersistCurrent(); }
    }

    public TempUnitOption SelectedTempUnit
    {
        get => _selectedTempUnit;
        set { if (SetProperty(ref _selectedTempUnit, value)) PersistCurrent(); }
    }

    public void RefreshRgbProfileChoices()
    {
        var profiles = RgbLightingService.LoadProfiles();
        RgbProfileNames.Clear();
        foreach (var p in profiles)
        {
            RgbProfileNames.Add(p.Name);
        }

        if (string.IsNullOrWhiteSpace(_selectedStartupRgbProfileName) && RgbProfileNames.Count > 0)
        {
            _loading = true;
            SetProperty(ref _selectedStartupRgbProfileName, RgbProfileNames[0], nameof(SelectedStartupRgbProfileName));
            _loading = false;
        }

        RefreshAioLcdPresetChoices(AppSettingsService.Load());
    }

    public void RefreshAioLcdPresetChoices(AppSettings? settings = null)
    {
        var cfg = settings ?? AppSettingsService.Load();
        var (presets, _) = AioLcdPresetStore.LoadPresets();

        var wasLoading = _loading;
        _loading = true;
        try
        {
            AioLcdPresetChoices.Clear();
            var followActive = new AioLcdPresetChoice(string.Empty, string.Empty, "(Last Active Studio Layout)");
            AioLcdPresetChoices.Add(followActive);

            foreach (var p in presets)
            {
                AioLcdPresetChoices.Add(new AioLcdPresetChoice(p.Id, p.Name, p.Name));
            }

            var matched = AioLcdPresetChoices.FirstOrDefault(c =>
                              !string.IsNullOrWhiteSpace(cfg.StartupAioLcdPresetId) &&
                              c.Id.Equals(cfg.StartupAioLcdPresetId, StringComparison.OrdinalIgnoreCase))
                          ?? AioLcdPresetChoices.FirstOrDefault(c =>
                              !string.IsNullOrWhiteSpace(cfg.StartupAioLcdPresetName) &&
                              c.Name.Equals(cfg.StartupAioLcdPresetName, StringComparison.OrdinalIgnoreCase))
                          ?? followActive;

            SetProperty(ref _selectedStartupAioLcdPreset, matched, nameof(SelectedStartupAioLcdPreset));
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    public void RefreshCommandStates()
    {
        CheckForUpdatesNowCommand.RaiseCanExecuteChanged();
    }

    public async Task CheckAndRunAutoUpdateAsync(bool isAutomaticLaunchCheck)
    {
        var mode = SelectedAutoUpdateMode.Mode;
        if (isAutomaticLaunchCheck && mode == GitHubAutoUpdateMode.ManualOnly)
        {
            return;
        }

        UpdateStatusText = "Checking GitHub Releases for updates...";
        var check = await GitHubAutoUpdateService.CheckForUpdatesAsync(RepositorySlug);
        UpdateStatusText = check.StatusMessage;

        if (!check.IsUpdateAvailable || string.IsNullOrWhiteSpace(check.AssetDownloadUrl))
        {
            return;
        }

        if (isAutomaticLaunchCheck && mode == GitHubAutoUpdateMode.PromptBeforeInstall)
        {
            var answer = MessageBox.Show(
                $"A new version of WAOM ({check.LatestVersionText}) is available on GitHub!\n\n" +
                $"Installed: {check.CurrentVersionText}\n" +
                $"Release: {check.ReleaseTitle}\n\n" +
                $"Would you like to download and update automatically right now?",
                "WAOM Auto-Update",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (answer != MessageBoxResult.Yes)
            {
                UpdateStatusText = $"Update {check.LatestVersionText} available — skipped by user.";
                return;
            }
        }

        await _main.ExecuteManagedOperationAsync($"Updating to {check.LatestVersionText} from GitHub", async ct =>
        {
            var pctProgress = new Progress<double>(pct =>
            {
                UpdateStatusText = $"Downloading {check.LatestVersionText} from GitHub... {pct:0}%";
            });

            var (ok, stagedPath, dlMsg) = await GitHubAutoUpdateService.DownloadAndVerifyUpdateAsync(check, percentProgress: pctProgress, cancellationToken: ct);
            if (!ok)
            {
                UpdateStatusText = dlMsg;
                LiveTerminalBus.Error(dlMsg);
                return;
            }

            UpdateStatusText = $"Applying {check.LatestVersionText} and restarting...";
            LiveTerminalBus.Success($"Applying update {check.LatestVersionText} and restarting WAOM...");

            if (GitHubAutoUpdateService.LaunchAtomicSwapAndExit(stagedPath))
            {
                Application.Current?.Dispatcher.Invoke(() => App.RequestExplicitApplicationShutdown(0));
            }
        });
    }

    private void LoadFromSettings(AppSettings s)
    {
        _loading = true;
        try
        {
            RefreshRgbProfileChoices();

            var actualTaskRegistered = StartupTaskService.IsRegistered();
            _launchWithWindows = s.LaunchWithWindows || actualTaskRegistered;
            _startMinimizedOnBoot = s.StartMinimizedOnBoot;
            _runHeadlessTrayOnStartup = s.RunHeadlessTrayOnStartup;
            _closeButtonMinimizesToTray = s.CloseButtonMinimizesToTray;
            _selectedStartupPage = StartupPageOptions.FirstOrDefault(o => o.SectionKey.Equals(s.DefaultStartupSectionKey, StringComparison.OrdinalIgnoreCase)) ?? StartupPageOptions[0];
            _showTerminalOnStartup = s.ShowTerminalOnStartup;
            _selectedMaxTerminalLines = MaxTerminalLineOptions.Contains(s.MaxTerminalLines) ? s.MaxTerminalLines : 600;

            _selectedAutoUpdateMode = AutoUpdateModeOptions.FirstOrDefault(o => o.Mode == s.AutoUpdateMode) ?? AutoUpdateModeOptions[0];

            _defaultBackupFolder = s.DefaultBackupFolder;
            OnPropertyChanged(nameof(DefaultBackupFolder));
            OnPropertyChanged(nameof(DefaultBackupFolderFreeSpaceText));
            _useZstdByDefault = s.UseZstdByDefault;
            _verifyHashesByDefault = s.VerifyHashesByDefault;
            _selectedDefaultConflictMode = s.DefaultConflictMode;

            _autoScanDriversAndRgbOnTabOpen = s.AutoScanDriversAndRgbOnTabOpen;
            _createRestorePointBeforeDrivers = s.CreateRestorePointBeforeDrivers;
            _applyStartupRgbProfile = s.ApplyStartupRgbProfile;
            _rgbLightsOutOnShutdown = s.RgbLightsOutOnShutdown;
            _keepAioVideoAliveInBackground = s.KeepAioVideoAliveInBackground;
            _selectedStartupRgbProfileName = s.StartupRgbProfileName;
            _autoStartAioLcdOnLaunch = s.AutoStartAioLcdOnLaunch;
            RefreshAioLcdPresetChoices(s);
            _defaultAioLcdMediaPath = s.DefaultAioLcdMediaPath;
            _selectedLcdInterval = LcdIntervalOptions.FirstOrDefault(o => o.IntervalMs == s.AioLcdRefreshIntervalMs) ?? LcdIntervalOptions[1];
            _selectedTempUnit = TempUnitOptions.FirstOrDefault(o => o.UseFahrenheit == s.UseFahrenheitTemps) ?? TempUnitOptions[0];

            OnPropertyChanged(string.Empty);
        }
        finally
        {
            _loading = false;
        }
    }

    private void PersistCurrent()
    {
        if (_loading) return;

        var existing = AppSettingsService.Load();
        var updated = existing with
        {
            LaunchWithWindows = _launchWithWindows,
            StartMinimizedOnBoot = _startMinimizedOnBoot,
            RunHeadlessTrayOnStartup = _runHeadlessTrayOnStartup,
            CloseButtonMinimizesToTray = _closeButtonMinimizesToTray,
            DefaultStartupSectionKey = _selectedStartupPage.SectionKey,
            ShowTerminalOnStartup = _showTerminalOnStartup,
            MaxTerminalLines = _selectedMaxTerminalLines,
            AutoUpdateMode = _selectedAutoUpdateMode.Mode,
            GitHubRepository = RepositorySlug,
            DefaultBackupFolder = _defaultBackupFolder,
            UseZstdByDefault = _useZstdByDefault,
            VerifyHashesByDefault = _verifyHashesByDefault,
            DefaultConflictMode = _selectedDefaultConflictMode,
            AutoScanDriversAndRgbOnTabOpen = _autoScanDriversAndRgbOnTabOpen,
            CreateRestorePointBeforeDrivers = _createRestorePointBeforeDrivers,
            ApplyStartupRgbProfile = _applyStartupRgbProfile,
            RgbLightsOutOnShutdown = _rgbLightsOutOnShutdown,
            KeepAioVideoAliveInBackground = _keepAioVideoAliveInBackground,
            StartupRgbProfileName = _selectedStartupRgbProfileName,
            AutoStartAioLcdOnLaunch = _autoStartAioLcdOnLaunch,
            StartupAioLcdPresetId = _selectedStartupAioLcdPreset?.Id ?? string.Empty,
            StartupAioLcdPresetName = _selectedStartupAioLcdPreset?.Name ?? string.Empty,
            DefaultAioLcdMediaPath = _defaultAioLcdMediaPath,
            AioLcdRefreshIntervalMs = _selectedLcdInterval.IntervalMs,
            UseFahrenheitTemps = _selectedTempUnit.UseFahrenheit
        };

        _savingSelf = true;
        try
        {
            AppSettingsService.Save(updated);
        }
        finally
        {
            _savingSelf = false;
        }
    }

    private void BrowseDefaultBackupFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Select Default Backup Destination Folder" };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DefaultBackupFolder = dialog.FolderName;
        }
    }

    private void BrowseDefaultLcdMedia()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Default Startup Image or GIF for AIO Watercooler LCD",
            Filter = "Images & Animated GIFs (*.gif;*.png;*.jpg;*.jpeg;*.bmp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            DefaultAioLcdMediaPath = dialog.FileName;
        }
    }

    private void OpenGitHubReleases()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"https://github.com/{RepositorySlug}/releases") { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenFolderInExplorer(string folderPath)
    {
        try
        {
            Directory.CreateDirectory(folderPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folderPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void ResetToDefaults()
    {
        var defaults = new AppSettings();
        StartupTaskService.SetLaunchWithWindows(false);
        AppSettingsService.Save(defaults);
        LoadFromSettings(defaults);
        UpdateStatusText = "All settings have been reset to defaults.";
        LiveTerminalBus.Info("Reset all application settings to defaults.");
    }
}
