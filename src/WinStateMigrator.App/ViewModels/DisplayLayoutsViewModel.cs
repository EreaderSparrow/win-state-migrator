using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record IconModeOption(string Label, IconPlacementMode Mode);
public sealed record IconSizeOption(string Label, DesktopIconSizePreset Preset);
public sealed record IconSortOption(string Label, DesktopIconSortOrder Order);
public sealed record ProfileRuleChoice(string Label, string? ProfileId);

public sealed class DisplayProfileItemViewModel : ObservableObject
{
    public DisplayProfileItemViewModel(DisplayLayoutProfile model)
    {
        Model = model;
    }

    public DisplayLayoutProfile Model { get; }
    public string Name => Model.Name;
    public string MonitorBadge => Model.MonitorCount == 1 ? "1 Monitor" : $"{Model.MonitorCount} Monitors";
    public string IconRuleSummary => Model.IconPlacementMode == IconPlacementMode.ArrangeOnTargetMonitor
        ? $"Screen {Model.TargetMonitorIndex} • {Model.IconSortOrder} ({Model.IconSizePreset})"
        : $"Exact Positions ({Model.IconSizePreset})";
    public string CountsSummary => $"{Model.Icons.Count} icons • {Model.Windows.Count} windows";
    public string SavedText => Model.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class DisplayLayoutsViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<IconModeOption> IconModeOptions { get; } =
    [
        new("Arrange All Icons on Target Screen (Smart Sort)", IconPlacementMode.ArrangeOnTargetMonitor),
        new("Keep Exact Saved Icon Positions", IconPlacementMode.ExactSavedPositions)
    ];

    public static IReadOnlyList<IconSizeOption> IconSizeOptions { get; } =
    [
        new("Keep Current Size", DesktopIconSizePreset.KeepCurrent),
        new("Small Icons", DesktopIconSizePreset.Small),
        new("Medium Icons", DesktopIconSizePreset.Medium),
        new("Large Icons", DesktopIconSizePreset.Large)
    ];

    public static IReadOnlyList<IconSortOption> IconSortOptions { get; } =
    [
        new("Smart Categories (Launchers → Games → Apps)", DesktopIconSortOrder.SmartCategories),
        new("Smart Categories (New Column Per Category)", DesktopIconSortOrder.SmartCategoriesColumnPerGroup),
        new("Name (A → Z)", DesktopIconSortOrder.NameAscending),
        new("Date Installed / Modified (Newest First)", DesktopIconSortOrder.DateNewestFirst),
        new("Type / Extension", DesktopIconSortOrder.TypeThenName),
        new("Saved Order", DesktopIconSortOrder.SavedOrder)
    ];

    private readonly MainViewModel _shell;
    private CancellationTokenSource? _displayChangeDebounceCts;
    private bool _isAutoApplying;
    private string _lastAppliedTopologySig = string.Empty;
    private DateTimeOffset _lastAutoApplyUtc = DateTimeOffset.MinValue;
    private bool _isSessionLocked;

    private string _newProfileName = string.Empty;
    private IconModeOption _selectedIconMode;
    private IconSizeOption _selectedIconSize;
    private IconSortOption _selectedIconSort;
    private DisplayMonitorInfo? _selectedTargetMonitor;
    private bool _includeIcons = true;
    private bool _includeWindows = true;
    private bool _autoSwitchOnMonitorChange;
    private bool _autoApplyOnWindowsStartup;
    private bool _lockIconOrderAcrossMonitors;
    private List<string> _lockedMasterIconOrder = [];
    private ProfileRuleChoice? _selectedProfileFor1Screen;
    private ProfileRuleChoice? _selectedProfileFor2Screens;
    private ProfileRuleChoice? _selectedProfileFor3Screens;
    private bool _suppressSettingsSave;
    private string _statusText = "Save layouts for 1, 2, or 3+ monitor setups, assign which profile runs for 1/2/3 screens, or lock icon order across monitors.";
    private DisplayProfileItemViewModel? _selectedProfile;

    public DisplayLayoutsViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedIconMode = IconModeOptions[0];
        _selectedIconSize = IconSizeOptions[0];
        _selectedIconSort = IconSortOptions[0];
        _autoApplyOnWindowsStartup = DisplayLayoutService.IsStartupAutoApplyEnabled();

        ConnectedMonitors = [];
        Profiles = [];
        ProfileRuleChoices = [];

        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        SaveCurrentProfileCommand = new AsyncRelayCommand(SaveCurrentProfileAsync, () => !_shell.IsBusy && !string.IsNullOrWhiteSpace(NewProfileName), _shell.HandleUnhandledError);
        ApplySelectedProfileCommand = new AsyncRelayCommand(ApplySelectedProfileAsync, () => !_shell.IsBusy && SelectedProfile is not null, _shell.HandleUnhandledError);
        UndoLastApplyCommand = new AsyncRelayCommand(UndoLastApplyAsync, () => !_shell.IsBusy && System.IO.File.Exists(DisplayLayoutService.GetBeforeLastApplyUndoPath()), _shell.HandleUnhandledError);
        DeleteSelectedProfileCommand = new RelayCommand(DeleteSelectedProfile, () => !_shell.IsBusy && SelectedProfile is not null);
        MoveIconsToTargetMonitorNowCommand = new AsyncRelayCommand(MoveIconsToTargetMonitorNowAsync, () => !_shell.IsBusy && SelectedTargetMonitor is not null, _shell.HandleUnhandledError);
        GroupIntoFoldersCommand = new AsyncRelayCommand(GroupIntoFoldersAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        UngroupFoldersCommand = new AsyncRelayCommand(UngroupFoldersAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        SmartLookupIconsCommand = new AsyncRelayCommand(SmartLookupAndArrangeAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        CaptureLockedOrderCommand = new AsyncRelayCommand(CaptureLockedIconOrderAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);

        RefreshMonitors();
        LoadSettingsAndProfiles();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public ObservableCollection<DisplayMonitorInfo> ConnectedMonitors { get; }
    public ObservableCollection<DisplayProfileItemViewModel> Profiles { get; }
    public ObservableCollection<ProfileRuleChoice> ProfileRuleChoices { get; }

    public RelayCommand RefreshMonitorsCommand { get; }
    public AsyncRelayCommand SaveCurrentProfileCommand { get; }
    public AsyncRelayCommand ApplySelectedProfileCommand { get; }
    public AsyncRelayCommand UndoLastApplyCommand { get; }
    public RelayCommand DeleteSelectedProfileCommand { get; }
    public AsyncRelayCommand MoveIconsToTargetMonitorNowCommand { get; }
    public AsyncRelayCommand GroupIntoFoldersCommand { get; }
    public AsyncRelayCommand UngroupFoldersCommand { get; }
    public AsyncRelayCommand SmartLookupIconsCommand { get; }
    public AsyncRelayCommand CaptureLockedOrderCommand { get; }

    public string NewProfileName
    {
        get => _newProfileName;
        set
        {
            if (SetProperty(ref _newProfileName, value))
            {
                SaveCurrentProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IconModeOption SelectedIconMode { get => _selectedIconMode; set => SetProperty(ref _selectedIconMode, value); }
    public IconSizeOption SelectedIconSize { get => _selectedIconSize; set => SetProperty(ref _selectedIconSize, value); }
    public IconSortOption SelectedIconSort { get => _selectedIconSort; set => SetProperty(ref _selectedIconSort, value); }

    public DisplayMonitorInfo? SelectedTargetMonitor
    {
        get => _selectedTargetMonitor;
        set
        {
            if (SetProperty(ref _selectedTargetMonitor, value))
            {
                MoveIconsToTargetMonitorNowCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IncludeIcons { get => _includeIcons; set => SetProperty(ref _includeIcons, value); }
    public bool IncludeWindows { get => _includeWindows; set => SetProperty(ref _includeWindows, value); }

    public bool AutoSwitchOnMonitorChange
    {
        get => _autoSwitchOnMonitorChange;
        set
        {
            if (SetProperty(ref _autoSwitchOnMonitorChange, value))
            {
                PersistSettings();
                StatusText = value
                    ? "Auto-Switch ARMED: plugging or unplugging a monitor will automatically apply your assigned profile."
                    : "Auto-Switch paused. You can still apply any profile manually with 1 click.";
            }
        }
    }

    public bool LockIconOrderAcrossMonitors
    {
        get => _lockIconOrderAcrossMonitors;
        set
        {
            if (SetProperty(ref _lockIconOrderAcrossMonitors, value))
            {
                if (value && _lockedMasterIconOrder.Count == 0 && !_suppressSettingsSave)
                {
                    CaptureLockedOrderCommand.Execute(null);
                }
                else
                {
                    PersistSettings();
                    StatusText = value
                        ? $"Icon Order LOCKED ({_lockedMasterIconOrder.Count} icons): icons will always keep the exact same order across any monitor."
                        : "Icon Order unlocked — profiles will use their own sort rule.";
                }
            }
        }
    }

    public ProfileRuleChoice? SelectedProfileFor1Screen
    {
        get => _selectedProfileFor1Screen;
        set
        {
            if (SetProperty(ref _selectedProfileFor1Screen, value))
            {
                PersistSettings();
            }
        }
    }

    public ProfileRuleChoice? SelectedProfileFor2Screens
    {
        get => _selectedProfileFor2Screens;
        set
        {
            if (SetProperty(ref _selectedProfileFor2Screens, value))
            {
                PersistSettings();
            }
        }
    }

    public ProfileRuleChoice? SelectedProfileFor3Screens
    {
        get => _selectedProfileFor3Screens;
        set
        {
            if (SetProperty(ref _selectedProfileFor3Screens, value))
            {
                PersistSettings();
            }
        }
    }

    public bool AutoApplyOnWindowsStartup
    {
        get => _autoApplyOnWindowsStartup;
        set
        {
            if (SetProperty(ref _autoApplyOnWindowsStartup, value))
            {
                if (DisplayLayoutService.SetStartupAutoApplyEnabled(value))
                {
                    StatusText = value
                        ? "Startup Auto-Apply ENABLED: WAOM will silently apply your matching monitor layout every time Windows turns on."
                        : "Startup Auto-Apply disabled.";
                }
                else
                {
                    _autoApplyOnWindowsStartup = !value;
                    OnPropertyChanged();
                }
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public DisplayProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                ApplySelectedProfileCommand.RaiseCanExecuteChanged();
                DeleteSelectedProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public void RefreshCommandStates()
    {
        SaveCurrentProfileCommand.RaiseCanExecuteChanged();
        ApplySelectedProfileCommand.RaiseCanExecuteChanged();
        DeleteSelectedProfileCommand.RaiseCanExecuteChanged();
        MoveIconsToTargetMonitorNowCommand.RaiseCanExecuteChanged();
        GroupIntoFoldersCommand.RaiseCanExecuteChanged();
        UngroupFoldersCommand.RaiseCanExecuteChanged();
        SmartLookupIconsCommand.RaiseCanExecuteChanged();
        CaptureLockedOrderCommand.RaiseCanExecuteChanged();
    }

    public void RefreshMonitors()
    {
        var monitors = DisplayLayoutService.GetConnectedMonitors();
        ConnectedMonitors.Clear();
        foreach (var m in monitors)
        {
            ConnectedMonitors.Add(m);
        }

        SelectedTargetMonitor = ConnectedMonitors.FirstOrDefault(m => m.IsPrimary) ?? ConnectedMonitors.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(NewProfileName) || NewProfileName.EndsWith("Setup", StringComparison.Ordinal))
        {
            NewProfileName = monitors.Count == 1
                ? "1 Monitor — Single Setup"
                : $"{monitors.Count} Monitors — Main Setup";
        }
    }

    private void LoadSettingsAndProfiles()
    {
        _suppressSettingsSave = true;
        try
        {
            var settings = DisplayLayoutService.LoadSettings();
            _autoSwitchOnMonitorChange = settings.AutoSwitchOnMonitorChange;
            _lockIconOrderAcrossMonitors = settings.LockIconOrderAcrossMonitors;
            _lockedMasterIconOrder = settings.LockedMasterIconOrder.ToList();
            OnPropertyChanged(nameof(AutoSwitchOnMonitorChange));
            OnPropertyChanged(nameof(LockIconOrderAcrossMonitors));

            ReloadSavedProfiles(settings);
        }
        finally
        {
            _suppressSettingsSave = false;
        }
    }

    private void ReloadSavedProfiles(DisplayLayoutSettings? existingSettings = null)
    {
        var settings = existingSettings ?? DisplayLayoutService.LoadSettings();
        var loaded = DisplayLayoutService.LoadProfiles();
        Profiles.Clear();
        ProfileRuleChoices.Clear();
        ProfileRuleChoices.Add(new ProfileRuleChoice("(Auto-Detect)", null));

        foreach (var p in loaded.OrderByDescending(x => x.MonitorCount).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            Profiles.Add(new DisplayProfileItemViewModel(p));
            ProfileRuleChoices.Add(new ProfileRuleChoice($"{p.Name} ({p.MonitorCount} scr)", p.Id));
        }

        _suppressSettingsSave = true;
        try
        {
            SelectedProfileFor1Screen = FindRuleChoice(settings.ProfileIdByMonitorCount, 1);
            SelectedProfileFor2Screens = FindRuleChoice(settings.ProfileIdByMonitorCount, 2);
            SelectedProfileFor3Screens = FindRuleChoice(settings.ProfileIdByMonitorCount, 3);
        }
        finally
        {
            _suppressSettingsSave = false;
        }
    }

    private ProfileRuleChoice FindRuleChoice(Dictionary<int, string> map, int monitorCount)
    {
        if (map.TryGetValue(monitorCount, out var id) && !string.IsNullOrWhiteSpace(id))
        {
            var match = ProfileRuleChoices.FirstOrDefault(c => string.Equals(c.ProfileId, id, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return ProfileRuleChoices[0];
    }

    private void PersistSettings()
    {
        if (_suppressSettingsSave) return;

        var map = new Dictionary<int, string>();
        if (!string.IsNullOrWhiteSpace(SelectedProfileFor1Screen?.ProfileId)) map[1] = SelectedProfileFor1Screen.ProfileId!;
        if (!string.IsNullOrWhiteSpace(SelectedProfileFor2Screens?.ProfileId)) map[2] = SelectedProfileFor2Screens.ProfileId!;
        if (!string.IsNullOrWhiteSpace(SelectedProfileFor3Screens?.ProfileId)) map[3] = SelectedProfileFor3Screens.ProfileId!;

        DisplayLayoutService.SaveSettings(new DisplayLayoutSettings(
            ProfileIdByMonitorCount: map,
            LockIconOrderAcrossMonitors: LockIconOrderAcrossMonitors,
            LockedMasterIconOrder: _lockedMasterIconOrder,
            AutoSwitchOnMonitorChange: AutoSwitchOnMonitorChange));
    }

    private async Task CaptureLockedIconOrderAsync()
    {
        var icons = await Task.Run(DisplayLayoutService.CaptureDesktopIcons);
        // Capture current visual reading order (left-to-right columns, top-to-bottom within each column)
        _lockedMasterIconOrder = icons
            .OrderBy(i => i.ScreenX / 60)
            .ThenBy(i => i.ScreenY)
            .Select(i => i.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        PersistSettings();
        StatusText = $"Locked current icon order ({_lockedMasterIconOrder.Count} icons) — icons will keep this exact order whenever moved across monitors.";
    }

    private async Task SaveCurrentProfileAsync()
    {
        var name = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        await _shell.ExecuteManagedOperationAsync($"Capturing '{name}' Display Layout", async _ =>
        {
            var monitors = await Task.Run(DisplayLayoutService.GetConnectedMonitors);
            var icons = IncludeIcons ? await Task.Run(DisplayLayoutService.CaptureDesktopIcons) : [];
            var windows = IncludeWindows ? await Task.Run(DisplayLayoutService.CaptureOpenWindows) : [];

            var targetMonIndex = SelectedTargetMonitor?.Index ?? 1;
            var profile = new DisplayLayoutProfile(
                Id: Guid.NewGuid().ToString("N"),
                Name: name,
                MonitorCount: monitors.Count,
                ExactTopologySignature: DisplayLayoutService.BuildExactTopologySignature(monitors),
                ResolutionSignature: DisplayLayoutService.BuildResolutionSignature(monitors),
                IconPlacementMode: SelectedIconMode.Mode,
                TargetMonitorIndex: targetMonIndex,
                RestoreIcons: IncludeIcons,
                RestoreWindows: IncludeWindows,
                Icons: icons,
                Windows: windows,
                SavedUtc: DateTimeOffset.UtcNow,
                LastAppliedUtc: null,
                IconSizePreset: SelectedIconSize.Preset,
                IconSortOrder: SelectedIconSort.Order,
                AreIconsGroupedInFolders: DisplayLayoutService.AreDesktopIconsCurrentlyGrouped());

            var all = DisplayLayoutService.LoadProfiles();
            all.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            all.Add(profile);
            DisplayLayoutService.SaveProfiles(all);

            _shell.RunOnUiThread(() =>
            {
                ReloadSavedProfiles();
                SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                var msg = $"Saved '{name}' ({monitors.Count} monitor(s), {icons.Count} icon(s), {windows.Count} window(s), {SelectedIconSort.Label}, {SelectedIconSize.Label}).";
                StatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayLayout", msg));
            });
        });
    }

    private async Task ApplySelectedProfileAsync()
    {
        if (SelectedProfile is null) return;
        var profile = SelectedProfile.Model;

        await _shell.ExecuteManagedOperationAsync($"Applying '{profile.Name}'", async _ =>
        {
            var result = await Task.Run(() => DisplayLayoutService.ApplyProfile(profile));
            _shell.RunOnUiThread(() =>
            {
                StatusText = result.Message + " (Click 'Undo Last Apply' to revert.)";
                UndoLastApplyCommand.RaiseCanExecuteChanged();
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayLayout", result.Message));
            });
        });
    }

    private async Task UndoLastApplyAsync()
    {
        var undoProfile = await Task.Run(DisplayLayoutService.TryLoadBeforeLastApplyUndo);
        if (undoProfile is null)
        {
            StatusText = "No 'Before Last Apply' layout snapshot is available yet.";
            UndoLastApplyCommand.RaiseCanExecuteChanged();
            return;
        }

        await _shell.ExecuteManagedOperationAsync("Undoing Last Display Layout Apply", async _ =>
        {
            var result = await Task.Run(() => DisplayLayoutService.ApplyProfile(undoProfile, captureUndoBeforeApply: false));
            _shell.RunOnUiThread(() =>
            {
                StatusText = $"Reverted to pre-apply layout: {result.IconsMoved} icon(s) and {result.WindowsRestored} window(s) restored.";
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "DisplayLayout", StatusText));
            });
        });
    }

    private async Task MoveIconsToTargetMonitorNowAsync()
    {
        if (SelectedTargetMonitor is null) return;
        var mon = SelectedTargetMonitor;
        var sizePreset = SelectedIconSize.Preset;
        var sortOrder = SelectedIconSort.Order;

        await _shell.ExecuteManagedOperationAsync($"Arranging Desktop Icons on Monitor {mon.Index}", async _ =>
        {
            var monitors = await Task.Run(DisplayLayoutService.GetConnectedMonitors);
            var currentIcons = await Task.Run(DisplayLayoutService.CaptureDesktopIcons);
            var adHoc = new DisplayLayoutProfile(
                Id: "adhoc",
                Name: $"Monitor {mon.Index}",
                MonitorCount: monitors.Count,
                ExactTopologySignature: string.Empty,
                ResolutionSignature: string.Empty,
                IconPlacementMode: IconPlacementMode.ArrangeOnTargetMonitor,
                TargetMonitorIndex: mon.Index,
                RestoreIcons: true,
                RestoreWindows: false,
                Icons: currentIcons,
                Windows: [],
                SavedUtc: DateTimeOffset.UtcNow,
                LastAppliedUtc: null,
                IconSizePreset: sizePreset,
                IconSortOrder: sortOrder,
                AreIconsGroupedInFolders: DisplayLayoutService.AreDesktopIconsCurrentlyGrouped());

            var result = await Task.Run(() => DisplayLayoutService.ApplyProfile(adHoc, monitors));
            _shell.RunOnUiThread(() =>
            {
                var taskbarNote = DisplayLayoutService.IsTaskbarAutoHidden() ? " (full height — auto-hide taskbar detected)" : string.Empty;
                StatusText = $"Arranged {result.IconsMoved} desktop icon(s) on {mon.DisplayLabel} by {SelectedIconSort.Label}{taskbarNote}.";
                UndoLastApplyCommand.RaiseCanExecuteChanged();
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayLayout", StatusText));
            });
        });
    }

    private async Task SmartLookupAndArrangeAsync()
    {
        var icons = await Task.Run(DisplayLayoutService.CaptureDesktopIcons);
        var candidates = await Task.Run(() => DesktopIconClassifier.FindOnlineLookupCandidates(icons.Select(i => i.Name)));

        if (candidates.Count == 0)
        {
            StatusText = "All desktop app shortcuts (.lnk/.exe) are already classified offline! Re-arranging now...";
            await MoveIconsToTargetMonitorNowAsync();
            return;
        }

        var preview = string.Join("\n• ", candidates.Take(10));
        var more = candidates.Count > 10 ? $"\n• … and {candidates.Count - 10} more" : string.Empty;
        var consent = MessageBox.Show(
            $"Look up {candidates.Count} unknown app shortcut(s) online via Wikipedia / DuckDuckGo to classify them?\n\n" +
            $"App names to query (.lnk / .exe ONLY — personal documents & folders are NEVER sent):\n• {preview}{more}\n\n" +
            "Results are cached locally so each app is only looked up once.",
            "Privacy Opt-In — Online App Lookup",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (consent != MessageBoxResult.Yes)
        {
            StatusText = "Online app lookup skipped (offline classification only). Re-arranging now...";
            await MoveIconsToTargetMonitorNowAsync();
            return;
        }

        await _shell.ExecuteManagedOperationAsync("Looking Up Unknown Desktop Apps Online", async token =>
        {
            var progress = new Progress<string>(msg => _shell.SetStatusPhase("Smart Icon Lookup", msg));
            var (lookedUp, learned) = await DesktopIconClassifier.LookupAndLearnUnknownIconsAsync(
                icons.Select(i => i.Name),
                progress,
                token,
                userOptedIn: true);

            _shell.RunOnUiThread(() =>
            {
                var msg = lookedUp == 0
                    ? "All desktop app shortcuts are already confidently classified! Re-arranging now..."
                    : $"Looked up {lookedUp} unknown app shortcut(s) online and learned {learned} new category mapping(s) (saved locally). Re-arranging now...";
                StatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "IconLookup", msg));
            });
        });

        await MoveIconsToTargetMonitorNowAsync();
    }

    private async Task GroupIntoFoldersAsync()
    {
        var confirm = MessageBox.Show(
            "Move loose Desktop shortcuts & files into clean category folders (Game Launchers, Games, Browsers, Social & Comms, Creative & Media, Dev & Productivity, Hardware & Utilities)?\n\n" +
            "This is 100% reversible — click 'Ungroup Folders' anytime to put everything back on the main Desktop.",
            "Group Desktop Icons into Category Folders",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        await _shell.ExecuteManagedOperationAsync("Grouping Desktop Icons into Folders", async _ =>
        {
            await Task.Run(() => DisplayLayoutService.SaveBeforeLastApplyUndo());
            var summary = await Task.Run(DisplayLayoutService.GroupDesktopIconsIntoCategoryFolders);
            _shell.RunOnUiThread(() =>
            {
                StatusText = summary.Message;
                UndoLastApplyCommand.RaiseCanExecuteChanged();
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DesktopFolders", summary.Message));
            });
        });
    }

    private async Task UngroupFoldersAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Ungrouping Desktop Category Folders", async _ =>
        {
            await Task.Run(() => DisplayLayoutService.SaveBeforeLastApplyUndo());
            var summary = await Task.Run(DisplayLayoutService.UngroupDesktopCategoryFolders);
            _shell.RunOnUiThread(() =>
            {
                StatusText = summary.Message;
                UndoLastApplyCommand.RaiseCanExecuteChanged();
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DesktopFolders", summary.Message));
            });
        });
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null) return;
        var name = SelectedProfile.Name;
        var all = DisplayLayoutService.LoadProfiles();
        all.RemoveAll(p => p.Id.Equals(SelectedProfile.Model.Id, StringComparison.OrdinalIgnoreCase));
        DisplayLayoutService.SaveProfiles(all);
        ReloadSavedProfiles();
        StatusText = $"Deleted layout profile '{name}'.";
    }

    private bool _pendingReplayAfterUnlock;

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLocked = true;
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isSessionLocked = false;
            if (_pendingReplayAfterUnlock)
            {
                _pendingReplayAfterUnlock = false;
                OnDisplaySettingsChanged(this, EventArgs.Empty);
            }
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && AutoSwitchOnMonitorChange)
        {
            if (_isSessionLocked)
            {
                _pendingReplayAfterUnlock = true;
            }
            else
            {
                OnDisplaySettingsChanged(this, EventArgs.Empty);
            }
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!AutoSwitchOnMonitorChange || _isAutoApplying)
        {
            return;
        }

        if (_isSessionLocked)
        {
            _pendingReplayAfterUnlock = true;
            return;
        }

        _displayChangeDebounceCts?.Cancel();
        _displayChangeDebounceCts?.Dispose();
        _displayChangeDebounceCts = new CancellationTokenSource();
        var token = _displayChangeDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, token);
                var poll1 = DisplayLayoutService.GetConnectedMonitors();
                var sig1 = DisplayLayoutService.BuildExactTopologySignature(poll1);
                await Task.Delay(250, token);
                var poll2 = DisplayLayoutService.GetConnectedMonitors();
                var sig2 = DisplayLayoutService.BuildExactTopologySignature(poll2);

                if (!string.Equals(sig1, sig2, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (string.Equals(sig2, _lastAppliedTopologySig, StringComparison.OrdinalIgnoreCase) &&
                    (DateTimeOffset.UtcNow - _lastAutoApplyUtc).TotalSeconds < 5)
                {
                    return;
                }

                var savedProfiles = DisplayLayoutService.LoadProfiles();
                var settings = DisplayLayoutService.LoadSettings();
                var match = DisplayLayoutService.FindBestMatchingProfile(savedProfiles, poll2, settings);
                if (match is null)
                {
                    return;
                }

                _isAutoApplying = true;
                try
                {
                    var result = DisplayLayoutService.ApplyProfile(match, poll2, settings);
                    _lastAppliedTopologySig = sig2;
                    _lastAutoApplyUtc = DateTimeOffset.UtcNow;

                    _ = Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        RefreshMonitors();
                        StatusText = $"Auto-switched to '{match.Name}' ({poll2.Count} monitor(s)): {result.IconsMoved} icons, {result.WindowsRestored} windows.";
                        _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayAuto", StatusText));
                    }, DispatcherPriority.Background);
                }
                finally
                {
                    _isAutoApplying = false;
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _displayChangeDebounceCts?.Cancel();
        _displayChangeDebounceCts?.Dispose();
    }
}
