using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record IconModeOption(string Label, IconPlacementMode Mode);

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
        ? $"Arrange on Monitor {Model.TargetMonitorIndex}"
        : "Exact Saved Positions";
    public string CountsSummary => $"{Model.Icons.Count} icons • {Model.Windows.Count} windows";
    public string SavedText => Model.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class DisplayLayoutsViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<IconModeOption> IconModeOptions { get; } =
    [
        new("Keep Exact Saved Icon Positions", IconPlacementMode.ExactSavedPositions),
        new("Arrange All Icons on Target Monitor (In Order)", IconPlacementMode.ArrangeOnTargetMonitor)
    ];

    private readonly MainViewModel _shell;
    private CancellationTokenSource? _displayChangeDebounceCts;
    private bool _isAutoApplying;
    private string _lastAppliedTopologySig = string.Empty;
    private DateTimeOffset _lastAutoApplyUtc = DateTimeOffset.MinValue;
    private bool _isSessionLocked;

    private string _newProfileName = string.Empty;
    private IconModeOption _selectedIconMode;
    private DisplayMonitorInfo? _selectedTargetMonitor;
    private bool _includeIcons = true;
    private bool _includeWindows = true;
    private bool _autoSwitchOnMonitorChange;
    private string _statusText = "Save a layout for your 1, 2, or 3+ monitor setup — then apply it in 1 click or enable Auto-Switch.";
    private DisplayProfileItemViewModel? _selectedProfile;

    public DisplayLayoutsViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedIconMode = IconModeOptions[0];

        ConnectedMonitors = [];
        Profiles = [];

        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        SaveCurrentProfileCommand = new AsyncRelayCommand(SaveCurrentProfileAsync, () => !_shell.IsBusy && !string.IsNullOrWhiteSpace(NewProfileName), _shell.HandleUnhandledError);
        ApplySelectedProfileCommand = new AsyncRelayCommand(ApplySelectedProfileAsync, () => !_shell.IsBusy && SelectedProfile is not null, _shell.HandleUnhandledError);
        DeleteSelectedProfileCommand = new RelayCommand(DeleteSelectedProfile, () => !_shell.IsBusy && SelectedProfile is not null);
        MoveIconsToTargetMonitorNowCommand = new AsyncRelayCommand(MoveIconsToTargetMonitorNowAsync, () => !_shell.IsBusy && SelectedTargetMonitor is not null, _shell.HandleUnhandledError);

        RefreshMonitors();
        ReloadSavedProfiles();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public ObservableCollection<DisplayMonitorInfo> ConnectedMonitors { get; }
    public ObservableCollection<DisplayProfileItemViewModel> Profiles { get; }

    public RelayCommand RefreshMonitorsCommand { get; }
    public AsyncRelayCommand SaveCurrentProfileCommand { get; }
    public AsyncRelayCommand ApplySelectedProfileCommand { get; }
    public RelayCommand DeleteSelectedProfileCommand { get; }
    public AsyncRelayCommand MoveIconsToTargetMonitorNowCommand { get; }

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

    public IconModeOption SelectedIconMode
    {
        get => _selectedIconMode;
        set => SetProperty(ref _selectedIconMode, value);
    }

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
                StatusText = value
                    ? "Auto-Switch ARMED: plugging or unplugging a monitor will automatically apply the matching saved layout."
                    : "Auto-Switch paused. You can still apply any profile manually with 1 click.";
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

    private void ReloadSavedProfiles()
    {
        var loaded = DisplayLayoutService.LoadProfiles();
        Profiles.Clear();
        foreach (var p in loaded.OrderByDescending(x => x.MonitorCount).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            Profiles.Add(new DisplayProfileItemViewModel(p));
        }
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
                SavedUtc: DateTimeOffset.UtcNow);

            var all = DisplayLayoutService.LoadProfiles();
            all.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            all.Add(profile);
            DisplayLayoutService.SaveProfiles(all);

            _shell.RunOnUiThread(() =>
            {
                ReloadSavedProfiles();
                SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                var msg = $"Saved '{name}' ({monitors.Count} monitor(s), {icons.Count} desktop icon(s), {windows.Count} open app window(s)).";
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
                StatusText = result.Message;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayLayout", result.Message));
            });
        });
    }

    private async Task MoveIconsToTargetMonitorNowAsync()
    {
        if (SelectedTargetMonitor is null) return;
        var mon = SelectedTargetMonitor;

        await _shell.ExecuteManagedOperationAsync($"Moving Desktop Icons to Monitor {mon.Index}", async _ =>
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
                SavedUtc: DateTimeOffset.UtcNow);

            var result = await Task.Run(() => DisplayLayoutService.ApplyProfile(adHoc, monitors));
            _shell.RunOnUiThread(() =>
            {
                StatusText = $"Moved {result.IconsMoved} desktop icon(s) neatly onto {mon.DisplayLabel}.";
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "DisplayLayout", StatusText));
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

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) _isSessionLocked = true;
        else if (e.Reason == SessionSwitchReason.SessionUnlock) _isSessionLocked = false;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!AutoSwitchOnMonitorChange || _isSessionLocked || _isAutoApplying)
        {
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
                // 1500ms debounce for monitor dock/HDR renegotiation bursts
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

                // 5-second cooldown for the same signature
                if (string.Equals(sig2, _lastAppliedTopologySig, StringComparison.OrdinalIgnoreCase) &&
                    (DateTimeOffset.UtcNow - _lastAutoApplyUtc).TotalSeconds < 5)
                {
                    return;
                }

                var savedProfiles = DisplayLayoutService.LoadProfiles();
                var match = DisplayLayoutService.FindBestMatchingProfile(savedProfiles, poll2);
                if (match is null)
                {
                    return;
                }

                _isAutoApplying = true;
                try
                {
                    var result = DisplayLayoutService.ApplyProfile(match, poll2);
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
            catch (OperationCanceledException)
            {
                // Superseded by newer display change event
            }
        }, token);
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _displayChangeDebounceCts?.Cancel();
        _displayChangeDebounceCts?.Dispose();
    }
}
