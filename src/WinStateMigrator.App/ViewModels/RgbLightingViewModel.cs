using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record RgbSwatchPreset(string Name, string Hex, byte R, byte G, byte B);
public sealed record RgbEffectOption(string Label, RgbEffectKind Kind);

public sealed class RgbDeviceItemViewModel : ObservableObject
{
    private readonly Action<RgbDeviceItemViewModel, bool> _onIncludeChanged;
    private bool _isIncluded;

    public RgbDeviceItemViewModel(
        RgbDeviceInfo device,
        bool isIncluded,
        Action<RgbDeviceItemViewModel, bool> onIncludeChanged)
    {
        Device = device;
        _isIncluded = isIncluded;
        _onIncludeChanged = onIncludeChanged;
    }

    public RgbDeviceInfo Device { get; }
    public int Index => Device.Index;
    public string Name => Device.Name;
    public string DeviceType => Device.DeviceType;
    public string Vendor => Device.Vendor;
    public int LedCount => Device.LedCount;
    public int ActiveModeIndex => Device.ActiveModeIndex;
    public string ActiveModeName => Device.ActiveModeName;
    public string PrimaryColorHex => Device.PrimaryColorHex;
    public IReadOnlyList<RgbModeInfo> Modes => Device.Modes;
    public string Description => Device.Description;
    public string Serial => Device.Serial;
    public string Location => Device.Location;
    public string StableKey => Device.StableKey;
    public IReadOnlyList<RgbZoneInfo> Zones => Device.Zones;
    public bool HasResizableZones => Device.HasResizableZones;
    public bool HasUnconfiguredZones => Device.HasUnconfiguredZones;

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (SetProperty(ref _isIncluded, value))
            {
                _onIncludeChanged(this, value);
            }
        }
    }
}

public sealed class RgbZoneItemViewModel : ObservableObject
{
    private int _currentLedCount;
    private int _editableLedCount;

    public RgbZoneItemViewModel(RgbZoneInfo zone, int? preservedEditableCount = null)
    {
        DeviceIndex = zone.DeviceIndex;
        ZoneIndex = zone.Index;
        Name = zone.Name;
        ZoneType = zone.ZoneType;
        LedsMin = zone.LedsMin;
        LedsMax = zone.LedsMax;
        IsResizable = zone.IsResizable;
        _currentLedCount = zone.LedCount;

        var maxAllowed = MaxAllowedLedCount;
        if (preservedEditableCount.HasValue && zone.LedCount == 0 && zone.IsResizable)
        {
            _editableLedCount = Math.Clamp(preservedEditableCount.Value, 0, maxAllowed);
        }
        else if (zone.LedCount == 0 && zone.IsResizable)
        {
            _editableLedCount = Math.Clamp(24, 0, maxAllowed);
        }
        else
        {
            _editableLedCount = Math.Clamp(zone.LedCount, 0, maxAllowed);
        }

        SetPresetCountCommand = new RelayCommand(p =>
        {
            if (p is int count)
            {
                EditableLedCount = count;
            }
            else if (p is string text && int.TryParse(text, out var parsed))
            {
                EditableLedCount = parsed;
            }
        });
    }

    public int DeviceIndex { get; }
    public int ZoneIndex { get; }
    public string Name { get; }
    public string ZoneType { get; }
    public int LedsMin { get; }
    public int LedsMax { get; }
    public bool IsResizable { get; }

    public int MaxAllowedLedCount => Math.Min(Math.Max(LedsMax, 1), RgbLightingService.MaxSafeZoneLeds);

    public int SliderMaxLedCount => Math.Clamp(Math.Max(120, EditableLedCount), 120, MaxAllowedLedCount);

    public int CurrentLedCount
    {
        get => _currentLedCount;
        set
        {
            if (SetProperty(ref _currentLedCount, value))
            {
                OnPropertyChanged(nameof(NeedsConfiguration));
                OnPropertyChanged(nameof(StatusBadgeText));
                OnPropertyChanged(nameof(StatusColorHex));
                OnPropertyChanged(nameof(RangeText));
            }
        }
    }

    public int EditableLedCount
    {
        get => _editableLedCount;
        set
        {
            var clamped = Math.Clamp(value, 0, MaxAllowedLedCount);
            if (_editableLedCount == clamped)
            {
                return;
            }

            _editableLedCount = clamped;
            OnPropertyChanged(nameof(SliderMaxLedCount));
            OnPropertyChanged();
        }
    }

    public bool NeedsConfiguration => IsResizable && CurrentLedCount == 0;
    public string StatusBadgeText => NeedsConfiguration ? "⚠ 0 LEDs (Set ARGB Count)" : $"{CurrentLedCount} LEDs";
    public string StatusColorHex => NeedsConfiguration ? "#FBBF24" : "#34D399";
    public string RangeText => IsResizable ? $"Resizable ({LedsMin}–{Math.Min(LedsMax, RgbLightingService.MaxSafeZoneLeds)})" : $"Fixed ({CurrentLedCount})";

    public RelayCommand SetPresetCountCommand { get; }
}

public sealed class RgbLightingViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly RgbLightingService _service = new();
    private readonly AioLcdService _aioLcdService = new();
    private readonly HardwareSensorService _sensorService = new();

    private CancellationTokenSource? _effectCts;
    private CancellationTokenSource? _zoneChaseCts;
    private CancellationTokenSource? _liveStaticDebounceCts;
    private readonly HashSet<string> _disabledDeviceKeys;
    private bool _syncingColor;
    private bool _suppressLiveDebounce;
    private bool _hasAutoInitialized;
    private bool _isZoneOperationBusy;

    private int _selectedSubTabIndex;

    // ── RGB Hardware State ────────────────────────────────────────────────────────
    private bool _isConnected;
    private string _connectionBadge = "RGB Engine Ready — Click 'Scan & Connect'";
    private string _statusMessage = "Auto-detects Gigabyte, Sapphire, ASUS, MSI, PNY, Zotac, Razer, Logitech, Corsair, RAM & ARGB fans — zero external apps required.";

    private byte _red = 37;
    private byte _green = 99;
    private byte _blue = 235;
    private string _hexColor = "#2563EB";
    private SolidColorBrush _previewBrush;
    private int _brightnessPercent = 100;
    private int _effectSpeedPercent = 50;
    private RgbEffectOption _selectedEffect;
    private RgbDeviceItemViewModel? _selectedDevice;
    private RgbModeInfo? _selectedDeviceMode;
    private RgbLightingProfile? _selectedProfile;
    private string _newProfileName = "Cyber Blue Setup";
    private string _startupRgbProfileBadge = string.Empty;
    private bool _isZoneDrawerExpanded;

    public static IReadOnlyList<RgbSwatchPreset> QuickSwatches { get; } =
    [
        new("Cyber Blue", "#2563EB", 37, 99, 235),
        new("Ice Cyan", "#06B6D4", 6, 182, 212),
        new("Neon Purple", "#9333EA", 147, 51, 234),
        new("Hot Pink", "#EC4899", 236, 72, 153),
        new("Crimson", "#EF4444", 239, 68, 68),
        new("Sunset", "#F97316", 249, 115, 22),
        new("Gold", "#F59E0B", 245, 158, 11),
        new("Emerald", "#10B981", 16, 185, 129),
        new("Pure White", "#FFFFFF", 255, 255, 255),
        new("Off", "#000000", 0, 0, 0)
    ];

    public static IReadOnlyList<RgbEffectOption> EffectOptions { get; } =
    [
        new("Static Solid Color", RgbEffectKind.Static),
        new("Smooth Breathing", RgbEffectKind.Breathing),
        new("Rainbow Wave", RgbEffectKind.RainbowWave),
        new("Color Cycle", RgbEffectKind.ColorCycle),
        new("Lights Out (Stealth)", RgbEffectKind.LightsOut)
    ];

    public static IReadOnlyList<int> QuickLedCountPresets { get; } = [12, 16, 24, 36, 48, 60, 90, 120];

    public RgbLightingViewModel(MainViewModel main)
    {
        _main = main;
        _selectedEffect = EffectOptions[0];
        _previewBrush = CreateFrozenBrush(_red, _green, _blue);

        var hwCfg = RgbLightingService.LoadHardwareConfig();
        _disabledDeviceKeys = new HashSet<string>(hwCfg.DisabledDeviceKeys, StringComparer.OrdinalIgnoreCase);
        _service.SetExcludedDeviceKeys(_disabledDeviceKeys);
        _service.UpdateLiveEffectParameters(_red, _green, _blue, _brightnessPercent, _effectSpeedPercent);

        Devices = [];
        Profiles = new ObservableCollection<RgbLightingProfile>(RgbLightingService.LoadProfiles());
        DetectedConflicts = [];
        SelectedDeviceZones = [];

        LcdStudio = new AioLcdStudioViewModel(_main, _aioLcdService, _sensorService);
        LcdStudio.SetActiveViewVisibility(_selectedSubTabIndex == 1);

        // RGB & Conflict Commands
        ConnectAndScanCommand = new AsyncRelayCommand(ConnectAndScanAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        IsolateVendorConflictsCommand = new AsyncRelayCommand(IsolateVendorConflictsAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        StopVendorBloatCommand = IsolateVendorConflictsCommand;
        ApplyAllCommand = new AsyncRelayCommand(ApplyToAllAsync, () => IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        LightsOutCommand = new AsyncRelayCommand(ApplyLightsOutAsync, () => IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        ApplySelectedDeviceCommand = new AsyncRelayCommand(ApplyToSelectedDeviceAsync, () => IsConnected && SelectedDevice is not null && !_main.IsBusy, _main.HandleUnhandledError);
        SaveDeviceModeCommand = new AsyncRelayCommand(SaveSelectedDeviceModeAsync, () => IsConnected && SelectedDevice is not null && !_main.IsBusy, _main.HandleUnhandledError);
        SelectSwatchCommand = new RelayCommand(p =>
        {
            if (p is RgbSwatchPreset preset)
            {
                _suppressLiveDebounce = true;
                try
                {
                    SetRgb(preset.R, preset.G, preset.B);
                }
                finally
                {
                    _suppressLiveDebounce = false;
                }

                if (IsConnected && SelectedEffect.Kind == RgbEffectKind.Static && ApplyAllCommand.CanExecute(null))
                {
                    ApplyAllCommand.Execute(null);
                }
            }
        });
        SaveProfileCommand = new RelayCommand(SaveCurrentProfile, () => !string.IsNullOrWhiteSpace(NewProfileName));
        ApplyProfileCommand = new AsyncRelayCommand(ApplySelectedProfileAsync, () => SelectedProfile is not null && IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        SetStartupProfileCommand = new RelayCommand(SetSelectedAsStartupProfile, () => SelectedProfile is not null);
        DeleteProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile is not null);

        // Per-Zone ARGB Hardware Drawer Commands
        ToggleZoneDrawerCommand = new RelayCommand(
            () => IsZoneDrawerExpanded = !IsZoneDrawerExpanded,
            () => SelectedDevice is { Zones.Count: > 0 });

        ApplyZoneSizeCommand = new RelayCommand(
            p =>
            {
                if (p is RgbZoneItemViewModel zone)
                {
                    _ = RunZoneOperationSafeAsync(() => ApplyZoneSizeAsync(zone));
                }
            },
            p => p is RgbZoneItemViewModel z && z.IsResizable && IsConnected && !_main.IsBusy && !_isZoneOperationBusy);

        IsolateZoneTestCommand = new RelayCommand(
            p =>
            {
                if (p is RgbZoneItemViewModel zone)
                {
                    _ = RunZoneOperationSafeAsync(() => IsolateZoneTestAsync(zone));
                }
            },
            p => p is RgbZoneItemViewModel z && IsConnected && !_main.IsBusy && !_isZoneOperationBusy && (z.CurrentLedCount > 0 || (z.IsResizable && z.EditableLedCount > 0)));

        ChaseTestZoneCommand = new RelayCommand(
            p =>
            {
                if (p is RgbZoneItemViewModel zone)
                {
                    _ = RunZoneOperationSafeAsync(() => ChaseTestZoneAsync(zone));
                }
            },
            p => p is RgbZoneItemViewModel z && IsConnected && !_main.IsBusy && !_isZoneOperationBusy && (z.CurrentLedCount > 0 || (z.IsResizable && z.EditableLedCount > 0)));

        SelectedProfile = Profiles.FirstOrDefault();
        RefreshStartupRgbProfileBadge();
        AppSettingsService.SettingsChanged += OnExternalAppSettingsChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
    }

    private bool _wasConnectedBeforeSuspend;

    private void OnSessionEnding(object sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        try
        {
            if (!AppSettingsService.Load().RgbLightsOutOnShutdown) return;
            StopActiveEffectLoop();
            _service.ApplyShutdownLightsOut(persistToControllerFlash: true);
        }
        catch { }
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _wasConnectedBeforeSuspend = IsConnected;
            StopActiveEffectLoop();
            if (AppSettingsService.Load().RgbLightsOutOnShutdown)
            {
                try { _service.ApplyShutdownLightsOut(persistToControllerFlash: true); } catch { }
            }
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume && _wasConnectedBeforeSuspend)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000);
                    var (ok, _) = await _service.EnsureConnectedAsync();
                    if (ok)
                    {
                        Application.Current?.Dispatcher?.InvokeAsync(() =>
                        {
                            IsConnected = true;
                            if (ApplyAllCommand.CanExecute(null))
                            {
                                ApplyAllCommand.Execute(null);
                            }
                        });
                    }
                }
                catch { }
            });
        }
    }

    private void OnExternalAppSettingsChanged(AppSettings _)
    {
        Application.Current?.Dispatcher?.InvokeAsync(RefreshStartupRgbProfileBadge);
    }

    public AioLcdStudioViewModel LcdStudio { get; }

    public ObservableCollection<RgbDeviceItemViewModel> Devices { get; }
    public ObservableCollection<RgbLightingProfile> Profiles { get; }
    public ObservableCollection<RgbVendorConflict> DetectedConflicts { get; }
    public ObservableCollection<RgbZoneItemViewModel> SelectedDeviceZones { get; }

    public AsyncRelayCommand ConnectAndScanCommand { get; }
    public AsyncRelayCommand IsolateVendorConflictsCommand { get; }
    public AsyncRelayCommand StopVendorBloatCommand { get; }
    public AsyncRelayCommand ApplyAllCommand { get; }
    public AsyncRelayCommand LightsOutCommand { get; }
    public AsyncRelayCommand ApplySelectedDeviceCommand { get; }
    public AsyncRelayCommand SaveDeviceModeCommand { get; }
    public RelayCommand SelectSwatchCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public AsyncRelayCommand ApplyProfileCommand { get; }
    public RelayCommand SetStartupProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }

    public RelayCommand ToggleZoneDrawerCommand { get; }
    public RelayCommand ApplyZoneSizeCommand { get; }
    public RelayCommand IsolateZoneTestCommand { get; }
    public RelayCommand ChaseTestZoneCommand { get; }

    public int SelectedSubTabIndex
    {
        get => _selectedSubTabIndex;
        set
        {
            if (SetProperty(ref _selectedSubTabIndex, value))
            {
                LcdStudio.SetActiveViewVisibility(value == 1);
                if (value == 1 && !LcdStudio.IsConnected && !_main.IsBusy && LcdStudio.ConnectLcdCommand.CanExecute(null))
                {
                    LcdStudio.ConnectLcdCommand.Execute(null);
                }
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public string ConnectionBadge
    {
        get => _connectionBadge;
        private set => SetProperty(ref _connectionBadge, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool HasVendorConflicts => DetectedConflicts.Count > 0;

    public string ConflictBannerText
    {
        get
        {
            if (DetectedConflicts.Count == 0)
            {
                return string.Empty;
            }

            var items = string.Join(", ", DetectedConflicts.Select(c => $"{c.Name} ({c.Kind})"));
            return $"HID Conflict Detected: {items} — may lock motherboard ARGB or overwrite colors.";
        }
    }

    public byte Red
    {
        get => _red;
        set
        {
            if (SetProperty(ref _red, value))
            {
                SyncHexFromRgb();
                OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
            }
        }
    }

    public byte Green
    {
        get => _green;
        set
        {
            if (SetProperty(ref _green, value))
            {
                SyncHexFromRgb();
                OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
            }
        }
    }

    public byte Blue
    {
        get => _blue;
        set
        {
            if (SetProperty(ref _blue, value))
            {
                SyncHexFromRgb();
                OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
            }
        }
    }

    public string HexColor
    {
        get => _hexColor;
        set
        {
            if (SetProperty(ref _hexColor, value) && !_syncingColor)
            {
                if (RgbLightingService.TryParseHexColor(value, out var r, out var g, out var b))
                {
                    _syncingColor = true;
                    _red = r;
                    _green = g;
                    _blue = b;
                    UpdatePreviewBrush();
                    OnPropertyChanged(nameof(Red));
                    OnPropertyChanged(nameof(Green));
                    OnPropertyChanged(nameof(Blue));
                    _syncingColor = false;

                    OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
                }
            }
        }
    }

    public SolidColorBrush PreviewBrush => _previewBrush;

    public int BrightnessPercent
    {
        get => _brightnessPercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _brightnessPercent, clamped))
            {
                OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
            }
        }
    }

    public int EffectSpeedPercent
    {
        get => _effectSpeedPercent;
        set
        {
            var clamped = Math.Clamp(value, 10, 100);
            if (SetProperty(ref _effectSpeedPercent, clamped))
            {
                OnLiveColorOrBrightnessChanged(triggerStaticPush: false);
            }
        }
    }

    public RgbEffectOption SelectedEffect
    {
        get => _selectedEffect;
        set => SetProperty(ref _selectedEffect, value);
    }

    public RgbDeviceItemViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                SelectedDeviceMode = value?.Modes.FirstOrDefault(m => m.Index == value.ActiveModeIndex)
                                     ?? value?.Modes.FirstOrDefault();
                OnPropertyChanged(nameof(HasSelectedDevice));
                RebuildSelectedDeviceZones(value?.Device);
                IsZoneDrawerExpanded = value is { Zones.Count: > 0 };
                RefreshCommandStates();
            }
        }
    }

    public bool HasSelectedDevice => SelectedDevice is not null;

    public bool IsZoneDrawerExpanded
    {
        get => _isZoneDrawerExpanded;
        set => SetProperty(ref _isZoneDrawerExpanded, value);
    }

    public RgbModeInfo? SelectedDeviceMode
    {
        get => _selectedDeviceMode;
        set => SetProperty(ref _selectedDeviceMode, value);
    }

    public RgbLightingProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public string NewProfileName
    {
        get => _newProfileName;
        set
        {
            if (SetProperty(ref _newProfileName, value))
            {
                SaveProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StartupRgbProfileBadge
    {
        get => _startupRgbProfileBadge;
        private set => SetProperty(ref _startupRgbProfileBadge, value);
    }

    private void RefreshStartupRgbProfileBadge()
    {
        var cfg = AppSettingsService.Load();
        var resolved = RgbLightingService.ResolveStartupProfile(cfg, Profiles.ToList(), persistResolvedFallbackToSettings: true);
        StartupRgbProfileBadge = resolved is not null
            ? $"★ Wake-Up: {resolved.Name}"
            : (cfg.ApplyStartupRgbProfile ? "Save a profile for PC wake-up" : "Startup RGB Off");
    }

    private void SyncProfileAsStartupDefaultIfEnabled(string profileName, bool forceEnable = false)
    {
        try
        {
            var cfg = AppSettingsService.Load();
            if (forceEnable || cfg.ApplyStartupRgbProfile)
            {
                AppSettingsService.Save(cfg with
                {
                    ApplyStartupRgbProfile = true,
                    StartupRgbProfileName = profileName
                });
            }
            RefreshStartupRgbProfileBadge();
        }
        catch { }
    }

    private void SetSelectedAsStartupProfile()
    {
        if (SelectedProfile is null) return;
        SyncProfileAsStartupDefaultIfEnabled(SelectedProfile.Name, forceEnable: true);
        StatusMessage = $"Set '{SelectedProfile.Name}' as your PC Wake-Up / Startup RGB profile!";
    }

    /// <summary>
    /// Called automatically when the user opens the RGB &amp; Lighting tab.
    /// </summary>
    public void OnSectionActivated()
    {
        _ = RefreshVendorConflictsAsync();
        if (_hasAutoInitialized || _main.IsBusy) return;
        if (!AppSettingsService.Load().AutoScanDriversAndRgbOnTabOpen) return;
        _hasAutoInitialized = true;
        _ = ConnectAndScanAsync();
    }

    public async Task RunStartupHardwareActionsAsync()
    {
        var settings = AppSettingsService.Load();
        var hwCfg = RgbLightingService.LoadHardwareConfig();
        var startupProfile = RgbLightingService.ResolveStartupProfile(settings, Profiles.ToList());

        var shouldConnectRgb =
            (settings.ApplySavedRgbZoneSizesOnLaunch && hwCfg.DeviceConfigs.Count > 0) ||
            startupProfile is not null;

        if (shouldConnectRgb)
        {
            await _service.ConnectAndPrepareForStartupBootAsync();
            await ConnectAndScanAsync();
            if (IsConnected && startupProfile is not null)
            {
                SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(startupProfile.Name, StringComparison.OrdinalIgnoreCase))
                                  ?? startupProfile;
                await ApplySelectedProfileAsync();
            }
        }

        if (settings.AutoStartAioLcdOnLaunch)
        {
            if (!string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetId) ||
                !string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetName))
            {
                await LcdStudio.LoadPresetByIdOrNameAsync(
                    settings.StartupAioLcdPresetId,
                    settings.StartupAioLcdPresetName);
            }

            await LcdStudio.AutoConnectAndStartAsync(settings.DefaultAioLcdMediaPath);
        }
    }

    public void RefreshCommandStates()
    {
        ConnectAndScanCommand?.RaiseCanExecuteChanged();
        IsolateVendorConflictsCommand?.RaiseCanExecuteChanged();
        ApplyAllCommand?.RaiseCanExecuteChanged();
        LightsOutCommand?.RaiseCanExecuteChanged();
        ApplySelectedDeviceCommand?.RaiseCanExecuteChanged();
        SaveDeviceModeCommand?.RaiseCanExecuteChanged();
        SaveProfileCommand?.RaiseCanExecuteChanged();
        ApplyProfileCommand?.RaiseCanExecuteChanged();
        SetStartupProfileCommand?.RaiseCanExecuteChanged();
        DeleteProfileCommand?.RaiseCanExecuteChanged();
        ToggleZoneDrawerCommand?.RaiseCanExecuteChanged();
        ApplyZoneSizeCommand?.RaiseCanExecuteChanged();
        IsolateZoneTestCommand?.RaiseCanExecuteChanged();
        ChaseTestZoneCommand?.RaiseCanExecuteChanged();
    }

    private void SetRgb(byte r, byte g, byte b)
    {
        _syncingColor = true;
        _red = r;
        _green = g;
        _blue = b;
        _hexColor = RgbLightingService.ToHex(r, g, b);
        UpdatePreviewBrush();
        OnPropertyChanged(nameof(Red));
        OnPropertyChanged(nameof(Green));
        OnPropertyChanged(nameof(Blue));
        OnPropertyChanged(nameof(HexColor));
        _syncingColor = false;

        OnLiveColorOrBrightnessChanged(triggerStaticPush: true);
    }

    private void SyncHexFromRgb()
    {
        if (_syncingColor) return;
        _syncingColor = true;
        _hexColor = RgbLightingService.ToHex(_red, _green, _blue);
        UpdatePreviewBrush();
        OnPropertyChanged(nameof(HexColor));
        _syncingColor = false;
    }

    private void UpdatePreviewBrush()
    {
        _previewBrush = CreateFrozenBrush(_red, _green, _blue);
        OnPropertyChanged(nameof(PreviewBrush));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void OnLiveColorOrBrightnessChanged(bool triggerStaticPush)
    {
        _service.UpdateLiveEffectParameters(_red, _green, _blue, _brightnessPercent, _effectSpeedPercent);

        if (triggerStaticPush &&
            !_suppressLiveDebounce &&
            IsConnected &&
            SelectedEffect.Kind == RgbEffectKind.Static &&
            _effectCts is null &&
            !_isZoneOperationBusy &&
            !_main.IsBusy)
        {
            ScheduleLiveStaticPush();
        }
    }

    private void ScheduleLiveStaticPush()
    {
        CancelLiveStaticDebounce();
        var cts = new CancellationTokenSource();
        _liveStaticDebounceCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(60, ct);
                if (ct.IsCancellationRequested || !IsConnected || SelectedEffect.Kind != RgbEffectKind.Static)
                {
                    return;
                }

                var (r, g, b) = (_red, _green, _blue);
                var bright = _brightnessPercent;
                HashSet<string> excluded;
                lock (_disabledDeviceKeys)
                {
                    excluded = new HashSet<string>(_disabledDeviceKeys, StringComparer.OrdinalIgnoreCase);
                }

                _service.ApplyStaticColorToAllDetailed(r, g, b, bright, excluded);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer slider/color-wheel drag event
            }
            catch { }
        }, ct);
    }

    private void CancelLiveStaticDebounce()
    {
        try
        {
            _liveStaticDebounceCts?.Cancel();
            _liveStaticDebounceCts?.Dispose();
        }
        catch { }
        _liveStaticDebounceCts = null;
    }

    private async Task RefreshVendorConflictsAsync()
    {
        try
        {
            var conflicts = await Task.Run(RgbLightingService.DetectVendorConflicts);
            UpdateDetectedConflicts(conflicts);
        }
        catch
        {
            // Best-effort non-blocking conflict check
        }
    }

    private void UpdateDetectedConflicts(IReadOnlyList<RgbVendorConflict> conflicts)
    {
        DetectedConflicts.Clear();
        foreach (var conflict in conflicts)
        {
            DetectedConflicts.Add(conflict);
        }

        OnPropertyChanged(nameof(HasVendorConflicts));
        OnPropertyChanged(nameof(ConflictBannerText));
    }

    private void RebuildSelectedDeviceZones(RgbDeviceInfo? device)
    {
        var previousCounts = SelectedDeviceZones
            .Where(z => device is not null && z.DeviceIndex == device.Index)
            .ToDictionary(z => z.ZoneIndex, z => z.EditableLedCount);

        SelectedDeviceZones.Clear();
        if (device is null)
        {
            return;
        }

        foreach (var zone in device.Zones)
        {
            int? preserved = previousCounts.TryGetValue(zone.Index, out var prev) ? prev : null;
            SelectedDeviceZones.Add(new RgbZoneItemViewModel(zone, preserved));
        }
    }

    private void ReplaceDevicesPreservingSelection(
        IReadOnlyList<RgbDeviceInfo> updatedDevices,
        string? preferredStableKey = null,
        int? preferredIndex = null)
    {
        var prevKey = preferredStableKey ?? SelectedDevice?.StableKey;
        var prevIdx = preferredIndex ?? SelectedDevice?.Index;

        Devices.Clear();
        foreach (var d in updatedDevices)
        {
            bool included;
            lock (_disabledDeviceKeys)
            {
                included = !_disabledDeviceKeys.Contains(d.StableKey);
            }

            Devices.Add(new RgbDeviceItemViewModel(d, included, OnDeviceIncludeChanged));
        }

        RgbDeviceItemViewModel? match = null;
        if (!string.IsNullOrWhiteSpace(prevKey))
        {
            match = Devices.FirstOrDefault(d => d.StableKey.Equals(prevKey, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null && prevIdx.HasValue)
        {
            match = Devices.FirstOrDefault(d => d.Index == prevIdx.Value);
        }

        match ??= Devices.FirstOrDefault(d => d.HasUnconfiguredZones) ?? Devices.FirstOrDefault();

        if (ReferenceEquals(_selectedDevice, match))
        {
            RebuildSelectedDeviceZones(match?.Device);
            RefreshCommandStates();
            return;
        }

        SelectedDevice = match;
    }

    private void OnDeviceIncludeChanged(RgbDeviceItemViewModel item, bool isIncluded)
    {
        List<string> snapshot;
        lock (_disabledDeviceKeys)
        {
            if (isIncluded)
            {
                _disabledDeviceKeys.Remove(item.StableKey);
            }
            else if (!string.IsNullOrWhiteSpace(item.StableKey))
            {
                _disabledDeviceKeys.Add(item.StableKey);
            }

            snapshot = _disabledDeviceKeys.ToList();
        }

        _service.SetExcludedDeviceKeys(snapshot);
        try
        {
            var cfg = RgbLightingService.LoadHardwareConfig();
            RgbLightingService.SaveHardwareConfig(cfg with { DisabledDeviceKeys = snapshot });
        }
        catch { }

        StatusMessage = isIncluded
            ? $"Included '{item.Name}' in Apply to All."
            : $"Excluded '{item.Name}' from Apply to All.";
    }

    private async Task ConnectAndScanAsync()
    {
        await _main.ExecuteManagedOperationAsync("Initializing Integrated RGB Engine", async ct =>
        {
            var conflicts = await Task.Run(RgbLightingService.DetectVendorConflicts, ct);
            UpdateDetectedConflicts(conflicts);

            var progress = new Progress<string>(msg =>
            {
                StatusMessage = msg;
                ConnectionBadge = "Initializing RGB Engine...";
            });

            var (ok, message) = await _service.EnsureConnectedAsync(progress, ct);

            if (!ok)
            {
                IsConnected = false;
                ConnectionBadge = "RGB Engine Offline";
                StatusMessage = message;
                _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "RGB", message));
                return;
            }

            var detected = await Task.Run(() => _service.GetDevices(), ct);
            ReplaceDevicesPreservingSelection(detected);

            IsConnected = true;
            ConnectionBadge = $"RGB Engine Connected • {Devices.Count} device(s)";

            if (Devices.Count == 0)
            {
                StatusMessage = "Connected to RGB engine, but 0 devices reported. Click 'Isolate GCC / Services & Reconnect' or run as Admin for SMBus access.";
            }
            else
            {
                var unconfiguredDevices = Devices.Where(d => d.HasUnconfiguredZones).ToList();
                if (unconfiguredDevices.Count > 0)
                {
                    var names = string.Join(", ", unconfiguredDevices.Select(d => d.Name));
                    StatusMessage = $"Detected {Devices.Count} RGB device(s). ⚠ '{names}' reports 0 LEDs on ARGB zones — configure LED count in the Zone Drawer below!";
                    if (SelectedDevice is null || !SelectedDevice.HasUnconfiguredZones)
                    {
                        SelectedDevice = unconfiguredDevices[0];
                    }
                    IsZoneDrawerExpanded = true;
                }
                else
                {
                    StatusMessage = $"Detected {Devices.Count} RGB device(s) across motherboard, GPU, RAM, fans & peripherals.";
                }
            }

            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB",
                $"Connected to integrated RGB engine — {Devices.Count} device(s) detected."));
        });
    }

    private async Task IsolateVendorConflictsAsync()
    {
        await _main.ExecuteManagedOperationAsync("Isolating Vendor RGB Conflicts & Reconnecting", async ct =>
        {
            StopActiveEffectLoop();

            var lcdStopped = await Task.Run(AioLcdService.StopConflictingVendorProcesses, ct);
            var (_, summary) = await _service.IsolateVendorConflictsAndReconnectAsync(disableWindowsDynamicLighting: true, ct);
            var remainingConflicts = await Task.Run(RgbLightingService.DetectVendorConflicts, ct);
            UpdateDetectedConflicts(remainingConflicts);

            if (_service.IsConnected)
            {
                var detected = await Task.Run(() => _service.GetDevices(), ct);
                ReplaceDevicesPreservingSelection(detected);
                IsConnected = true;
                ConnectionBadge = $"RGB Engine Connected • {Devices.Count} device(s)";
            }
            else
            {
                Devices.Clear();
                SelectedDevice = null;
                IsConnected = false;
                ConnectionBadge = "RGB Engine Offline";
            }

            var extra = lcdStopped.Count > 0 ? $" Stopped vendor processes: {string.Join(", ", lcdStopped)}." : string.Empty;
            StatusMessage = string.IsNullOrEmpty(extra) ? summary : $"{summary}{extra}";

            _main.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                remainingConflicts.Count == 0 ? AuditSeverity.Success : AuditSeverity.Warning,
                "RGB",
                StatusMessage));
        });
    }

    private async Task ApplyToAllAsync()
    {
        StopActiveEffectLoop();

        if (SelectedEffect.Kind == RgbEffectKind.LightsOut)
        {
            await ApplyLightsOutAsync();
            return;
        }

        HashSet<string> excludedSnapshot;
        lock (_disabledDeviceKeys)
        {
            excludedSnapshot = new HashSet<string>(_disabledDeviceKeys, StringComparer.OrdinalIgnoreCase);
        }

        if (SelectedEffect.Kind == RgbEffectKind.Static)
        {
            var (r, g, b) = (_red, _green, _blue);
            var bright = _brightnessPercent;
            var result = await Task.Run(() => _service.ApplyStaticColorToAllDetailed(r, g, b, bright, excludedSnapshot));
            var refreshed = await Task.Run(() => _service.GetDevices());
            ReplaceDevicesPreservingSelection(refreshed);

            StatusMessage = result.SummaryMessage;
            if (result.SkippedUnconfiguredDevices > 0)
            {
                var unconfigured = Devices.FirstOrDefault(d => d.HasUnconfiguredZones);
                if (unconfigured is not null)
                {
                    SelectedDevice = unconfigured;
                    IsZoneDrawerExpanded = true;
                }
            }

            _main.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                result.SkippedUnconfiguredDevices > 0 ? AuditSeverity.Warning : AuditSeverity.Success,
                "RGB",
                StatusMessage));
            return;
        }

        _effectCts = new CancellationTokenSource();
        var ct = _effectCts.Token;
        var effect = SelectedEffect.Kind;
        var (er, eg, eb) = (_red, _green, _blue);
        var speed = EffectSpeedPercent;
        var brightness = BrightnessPercent;
        var includedCount = Devices.Count(d => d.IsIncluded);

        StatusMessage = $"Running live '{SelectedEffect.Label}' across {includedCount} included device(s) ({brightness}% brightness)...";
        _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "RGB", StatusMessage));

        _ = Task.Run(async () =>
        {
            try
            {
                await _service.RunSoftwareEffectLoopAsync(effect, er, eg, eb, speed, ct, brightness, excludedSnapshot);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Application.Current?.Dispatcher.Invoke(() => StatusMessage = $"Effect stopped: {ex.Message}");
            }
        }, ct);
    }

    private async Task ApplyLightsOutAsync()
    {
        StopActiveEffectLoop();
        HashSet<string> excludedSnapshot;
        lock (_disabledDeviceKeys)
        {
            excludedSnapshot = new HashSet<string>(_disabledDeviceKeys, StringComparer.OrdinalIgnoreCase);
        }

        var result = await Task.Run(() => _service.ApplyStaticColorToAllDetailed(0, 0, 0, 100, excludedSnapshot));
        var refreshed = await Task.Run(() => _service.GetDevices());
        ReplaceDevicesPreservingSelection(refreshed);

        StatusMessage = $"Lights Out applied — turned off LEDs on {result.UpdatedDevices} device(s).";
        _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB", StatusMessage));
    }

    private async Task ApplyToSelectedDeviceAsync()
    {
        if (SelectedDevice is null) return;
        StopActiveEffectLoop();

        var devIdx = SelectedDevice.Index;
        var devKey = SelectedDevice.StableKey;
        var modeIdx = SelectedDeviceMode?.Index;
        var (r, g, b) = (_red, _green, _blue);
        var bright = _brightnessPercent;

        var (ok, needsZoneResize, msg) = await Task.Run(() => _service.ApplyToSingleDeviceDetailed(devIdx, modeIdx, r, g, b, bright));
        var refreshed = await Task.Run(() => _service.GetDevices());
        ReplaceDevicesPreservingSelection(refreshed, preferredStableKey: devKey, preferredIndex: devIdx);

        StatusMessage = msg;
        if (needsZoneResize)
        {
            IsZoneDrawerExpanded = true;
        }

        _main.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            ok ? AuditSeverity.Success : AuditSeverity.Warning,
            "RGB",
            msg));
    }

    private async Task SaveSelectedDeviceModeAsync()
    {
        if (SelectedDevice is null) return;
        var devIdx = SelectedDevice.Index;
        var modeIdx = SelectedDeviceMode?.Index;

        var (ok, msg) = await Task.Run(() => _service.SaveDeviceMode(devIdx, modeIdx));
        StatusMessage = msg;

        _main.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            ok ? AuditSeverity.Success : AuditSeverity.Warning,
            "RGB",
            msg));
    }

    private async Task RunZoneOperationSafeAsync(Func<Task> operation)
    {
        if (_isZoneOperationBusy) return;
        _isZoneOperationBusy = true;
        RefreshCommandStates();

        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            // Cancelled by newer zone chase or shutdown
        }
        catch (Exception ex)
        {
            _main.HandleUnhandledError(ex);
        }
        finally
        {
            _isZoneOperationBusy = false;
            RefreshCommandStates();
        }
    }

    private async Task ApplyZoneSizeAsync(RgbZoneItemViewModel zone)
    {
        StopActiveEffectLoop();
        var targetCount = zone.EditableLedCount;
        var previewColor = RgbLightingService.ScaleRgbByBrightness(_red, _green, _blue, _brightnessPercent);
        var devIdx = zone.DeviceIndex;
        var zoneIdx = zone.ZoneIndex;
        var devKey = SelectedDevice?.StableKey;

        StatusMessage = $"Configuring '{zone.Name}' to {targetCount} LED(s)...";
        var (ok, updatedDev, msg) = await Task.Run(() =>
            _service.ResizeDeviceZone(devIdx, zoneIdx, targetCount, previewColor));

        var refreshed = await Task.Run(() => _service.GetDevices());
        ReplaceDevicesPreservingSelection(refreshed, preferredStableKey: updatedDev?.StableKey ?? devKey, preferredIndex: devIdx);

        StatusMessage = msg;
        _main.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            ok ? AuditSeverity.Success : AuditSeverity.Warning,
            "RGB",
            msg));
    }

    private async Task IsolateZoneTestAsync(RgbZoneItemViewModel zone)
    {
        StopActiveEffectLoop();
        var devIdx = zone.DeviceIndex;
        var zoneIdx = zone.ZoneIndex;
        var devKey = SelectedDevice?.StableKey;
        var (r, g, b) = (_red, _green, _blue);
        var bright = _brightnessPercent;

        if (zone.CurrentLedCount == 0 && zone.IsResizable && zone.EditableLedCount > 0)
        {
            var previewColor = RgbLightingService.ScaleRgbByBrightness(r, g, b, bright);
            var (resizedOk, _, resizeMsg) = await Task.Run(() =>
                _service.ResizeDeviceZone(devIdx, zoneIdx, zone.EditableLedCount, previewColor));
            if (!resizedOk)
            {
                var afterFail = await Task.Run(() => _service.GetDevices());
                ReplaceDevicesPreservingSelection(afterFail, preferredStableKey: devKey, preferredIndex: devIdx);
                StatusMessage = resizeMsg;
                _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "RGB", resizeMsg));
                return;
            }
        }

        var ok = await Task.Run(() => _service.ApplyColorToZone(devIdx, zoneIdx, r, g, b, isolateZone: true, brightnessPercent: bright));
        var refreshed = await Task.Run(() => _service.GetDevices());
        ReplaceDevicesPreservingSelection(refreshed, preferredStableKey: devKey, preferredIndex: devIdx);

        StatusMessage = ok
            ? $"Isolated '{zone.Name}' in {HexColor} ({bright}% brightness, sibling zones blacked out)."
            : $"Could not isolate '{zone.Name}'. Verify zone LED count and stop conflicting vendor software.";
        _main.AppendLog(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            ok ? AuditSeverity.Success : AuditSeverity.Warning,
            "RGB",
            StatusMessage));
    }

    private async Task ChaseTestZoneAsync(RgbZoneItemViewModel zone)
    {
        StopActiveEffectLoop();
        var devIdx = zone.DeviceIndex;
        var zoneIdx = zone.ZoneIndex;
        var devKey = SelectedDevice?.StableKey;
        var (r, g, b) = (_red, _green, _blue);
        var bright = _brightnessPercent;

        if (zone.CurrentLedCount == 0 && zone.IsResizable && zone.EditableLedCount > 0)
        {
            var (resizedOk, _, resizeMsg) = await Task.Run(() =>
                _service.ResizeDeviceZone(devIdx, zoneIdx, zone.EditableLedCount));
            if (!resizedOk)
            {
                var afterFail = await Task.Run(() => _service.GetDevices());
                ReplaceDevicesPreservingSelection(afterFail, preferredStableKey: devKey, preferredIndex: devIdx);
                StatusMessage = resizeMsg;
                _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "RGB", resizeMsg));
                return;
            }
        }

        _zoneChaseCts = new CancellationTokenSource();
        var ct = _zoneChaseCts.Token;

        StatusMessage = $"Running LED chase & pulse verification on '{zone.Name}'...";
        await Task.Run(() => _service.FlashTestZoneAsync(devIdx, zoneIdx, r, g, b, ct, bright), ct);

        var refreshed = await Task.Run(() => _service.GetDevices(), ct);
        ReplaceDevicesPreservingSelection(refreshed, preferredStableKey: devKey, preferredIndex: devIdx);

        StatusMessage = $"Completed LED chase test on '{zone.Name}' ({HexColor}).";
        _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB", StatusMessage));
    }

    private void SaveCurrentProfile()
    {
        var name = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var profile = new RgbLightingProfile(
            Id: Guid.NewGuid().ToString("N")[..8],
            Name: name,
            Effect: SelectedEffect.Kind,
            Red: _red,
            Green: _green,
            Blue: _blue,
            EffectSpeedPercent: EffectSpeedPercent,
            SavedUtc: DateTimeOffset.UtcNow,
            BrightnessPercent: BrightnessPercent);

        var existing = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Profiles.Remove(existing);
        }

        Profiles.Insert(0, profile);
        SelectedProfile = profile;
        RgbLightingService.SaveProfiles(Profiles.ToList());
        SyncProfileAsStartupDefaultIfEnabled(name);
        StatusMessage = $"Saved RGB profile '{name}' ({profile.ColorHex}, {profile.BrightnessPercent}%, {profile.Effect}) — set as active Wake-Up profile.";
    }

    private async Task ApplySelectedProfileAsync()
    {
        if (SelectedProfile is null) return;

        _suppressLiveDebounce = true;
        try
        {
            SetRgb(SelectedProfile.Red, SelectedProfile.Green, SelectedProfile.Blue);
            BrightnessPercent = SelectedProfile.BrightnessPercent;
            EffectSpeedPercent = SelectedProfile.EffectSpeedPercent;
            SelectedEffect = EffectOptions.FirstOrDefault(e => e.Kind == SelectedProfile.Effect) ?? EffectOptions[0];
        }
        finally
        {
            _suppressLiveDebounce = false;
        }

        SyncProfileAsStartupDefaultIfEnabled(SelectedProfile.Name);
        await ApplyToAllAsync();
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null) return;
        var name = SelectedProfile.Name;
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        RgbLightingService.SaveProfiles(Profiles.ToList());
        RefreshStartupRgbProfileBadge();
        StatusMessage = $"Deleted RGB profile '{name}'.";
    }

    private void StopActiveEffectLoop()
    {
        CancelLiveStaticDebounce();

        try
        {
            _effectCts?.Cancel();
            _effectCts?.Dispose();
        }
        catch { }
        _effectCts = null;

        try
        {
            _zoneChaseCts?.Cancel();
            _zoneChaseCts?.Dispose();
        }
        catch { }
        _zoneChaseCts = null;
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        AppSettingsService.SettingsChanged -= OnExternalAppSettingsChanged;
        StopActiveEffectLoop();
        LcdStudio.Dispose();
        _service.Dispose();
        _aioLcdService.Dispose();
        _sensorService.Dispose();
    }
}
