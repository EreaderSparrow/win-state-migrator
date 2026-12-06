using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record RgbSwatchPreset(string Name, string Hex, byte R, byte G, byte B);
public sealed record RgbEffectOption(string Label, RgbEffectKind Kind);
public sealed record AioResolutionOption(string Label, int Width, int Height);

public sealed class RgbLightingViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly RgbLightingService _service = new();
    private readonly AioLcdService _aioLcdService = new();
    private readonly HardwareSensorService _sensorService = new();

    private CancellationTokenSource? _effectCts;
    private CancellationTokenSource? _lcdStreamCts;
    private CancellationTokenSource? _previewCts;
    private bool _syncingColor;
    private bool _hasAutoInitialized;

    private int _selectedSubTabIndex;

    // ── RGB Hardware State ────────────────────────────────────────────────────────
    private bool _isConnected;
    private string _connectionBadge = "RGB Engine Ready — Click 'Scan & Connect'";
    private string _statusMessage = "Auto-detects Gigabyte, Sapphire, ASUS, MSI, PNY, Zotac, Razer, Logitech, Corsair, RAM & ARGB fans — zero external apps required.";

    private byte _red = 37;
    private byte _green = 99;
    private byte _blue = 235;
    private string _hexColor = "#2563EB";
    private int _effectSpeedPercent = 50;
    private RgbEffectOption _selectedEffect;
    private RgbDeviceInfo? _selectedDevice;
    private RgbModeInfo? _selectedDeviceMode;
    private RgbLightingProfile? _selectedProfile;
    private string _newProfileName = "Cyber Blue Setup";

    // ── AIO Watercooler LCD State ─────────────────────────────────────────────────
    private bool _isLcdConnected;
    private bool _isLcdStreaming;
    private string _lcdStatusBadge = "AIO LCD Not Connected";
    private string _lcdStatusMessage = "Supports Thermalright / ChiZhu USB LCDs (VID_87AD:70DB) natively over WinUSB — images, GIFs & live CPU/GPU temps.";
    private string _selectedMediaPath = string.Empty;
    private string _selectedMediaLabel = "No background image/GIF (OLED dark theme)";
    private List<(BitmapSource Frame, int DelayMs)> _mediaFrames = [];
    private BitmapSource? _lcdPreviewImage;
    private bool _showCpuOverlay = true;
    private bool _showGpuOverlay = true;
    private bool _showRamOverlay = true;
    private bool _showClockOverlay = true;
    private string _customLcdTitle = string.Empty;
    private int _lcdRotationDegrees;
    private AioResolutionOption _selectedLcdResolution;
    private string _liveTelemetrySummary = "Reading live CPU / GPU sensors...";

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

    public static IReadOnlyList<AioResolutionOption> LcdResolutionOptions { get; } =
    [
        new("480 × 480 (Square HD)", 480, 480),
        new("360 × 360 (Square)", 360, 360),
        new("320 × 320 (Square)", 320, 320),
        new("320 × 240 (Landscape)", 320, 240),
        new("240 × 240 (Compact)", 240, 240),
        new("640 × 480 (4:3)", 640, 480),
        new("854 × 480 (Wide)", 854, 480),
        new("800 × 480 (Wide)", 800, 480),
        new("960 × 540 (qHD)", 960, 540),
        new("960 × 320 (Panoramic)", 960, 320),
        new("1280 × 480 (Panoramic)", 1280, 480),
        new("1600 × 720 (Panoramic HD)", 1600, 720),
        new("1920 × 462 (Ultra-Wide)", 1920, 462)
    ];

    public static IReadOnlyList<int> RotationOptions { get; } = [0, 90, 180, 270];

    public RgbLightingViewModel(MainViewModel main)
    {
        _main = main;
        _selectedEffect = EffectOptions[0];
        _selectedLcdResolution = LcdResolutionOptions[0];

        Devices = [];
        Profiles = new ObservableCollection<RgbLightingProfile>(RgbLightingService.LoadProfiles());

        // RGB commands
        ConnectAndScanCommand = new AsyncRelayCommand(ConnectAndScanAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        StopVendorBloatCommand = new AsyncRelayCommand(StopVendorBloatAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        ApplyAllCommand = new AsyncRelayCommand(ApplyToAllAsync, () => IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        LightsOutCommand = new AsyncRelayCommand(ApplyLightsOutAsync, () => IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        ApplySelectedDeviceCommand = new AsyncRelayCommand(ApplyToSelectedDeviceAsync, () => IsConnected && SelectedDevice is not null && !_main.IsBusy, _main.HandleUnhandledError);
        SelectSwatchCommand = new RelayCommand(p =>
        {
            if (p is RgbSwatchPreset preset)
            {
                SetRgb(preset.R, preset.G, preset.B);
                if (IsConnected && SelectedEffect.Kind == RgbEffectKind.Static)
                {
                    _ = ApplyToAllAsync();
                }
            }
        });
        SaveProfileCommand = new RelayCommand(SaveCurrentProfile, () => !string.IsNullOrWhiteSpace(NewProfileName));
        ApplyProfileCommand = new AsyncRelayCommand(ApplySelectedProfileAsync, () => SelectedProfile is not null && IsConnected && !_main.IsBusy, _main.HandleUnhandledError);
        DeleteProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile is not null);

        // AIO LCD commands
        ConnectLcdCommand = new AsyncRelayCommand(ConnectLcdAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        BrowseMediaCommand = new RelayCommand(BrowseMediaFile);
        ClearMediaCommand = new RelayCommand(ClearMediaFile, () => _mediaFrames.Count > 0);
        ToggleLcdStreamCommand = new RelayCommand(ToggleLcdStream, () => IsLcdConnected);
        PushSingleFrameCommand = new AsyncRelayCommand(PushSingleFrameAsync, () => IsLcdConnected && !_main.IsBusy, _main.HandleUnhandledError);

        StartPreviewLoop();
    }

    public ObservableCollection<RgbDeviceInfo> Devices { get; }
    public ObservableCollection<RgbLightingProfile> Profiles { get; }

    public AsyncRelayCommand ConnectAndScanCommand { get; }
    public AsyncRelayCommand StopVendorBloatCommand { get; }
    public AsyncRelayCommand ApplyAllCommand { get; }
    public AsyncRelayCommand LightsOutCommand { get; }
    public AsyncRelayCommand ApplySelectedDeviceCommand { get; }
    public RelayCommand SelectSwatchCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public AsyncRelayCommand ApplyProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }

    public AsyncRelayCommand ConnectLcdCommand { get; }
    public RelayCommand BrowseMediaCommand { get; }
    public RelayCommand ClearMediaCommand { get; }
    public RelayCommand ToggleLcdStreamCommand { get; }
    public AsyncRelayCommand PushSingleFrameCommand { get; }

    public int SelectedSubTabIndex
    {
        get => _selectedSubTabIndex;
        set
        {
            if (SetProperty(ref _selectedSubTabIndex, value) && value == 1 && !IsLcdConnected && !_main.IsBusy)
            {
                _ = ConnectLcdAsync();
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

    public byte Red
    {
        get => _red;
        set
        {
            if (SetProperty(ref _red, value))
            {
                SyncHexFromRgb();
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
                    OnPropertyChanged(nameof(Red));
                    OnPropertyChanged(nameof(Green));
                    OnPropertyChanged(nameof(Blue));
                    OnPropertyChanged(nameof(PreviewBrush));
                    _syncingColor = false;
                }
            }
        }
    }

    public SolidColorBrush PreviewBrush => new(Color.FromRgb(_red, _green, _blue));

    public int EffectSpeedPercent
    {
        get => _effectSpeedPercent;
        set => SetProperty(ref _effectSpeedPercent, Math.Clamp(value, 10, 100));
    }

    public RgbEffectOption SelectedEffect
    {
        get => _selectedEffect;
        set => SetProperty(ref _selectedEffect, value);
    }

    public RgbDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                SelectedDeviceMode = value?.Modes.FirstOrDefault(m => m.Index == value.ActiveModeIndex)
                                     ?? value?.Modes.FirstOrDefault();
                RefreshCommandStates();
            }
        }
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

    // ── AIO LCD Properties ────────────────────────────────────────────────────────

    public bool IsLcdConnected
    {
        get => _isLcdConnected;
        private set
        {
            if (SetProperty(ref _isLcdConnected, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public bool IsLcdStreaming
    {
        get => _isLcdStreaming;
        private set
        {
            if (SetProperty(ref _isLcdStreaming, value))
            {
                OnPropertyChanged(nameof(StreamButtonText));
            }
        }
    }

    public string StreamButtonText => IsLcdStreaming ? "Stop Live Stream" : "Start Live Stream to AIO LCD";

    public string LcdStatusBadge
    {
        get => _lcdStatusBadge;
        private set => SetProperty(ref _lcdStatusBadge, value);
    }

    public string LcdStatusMessage
    {
        get => _lcdStatusMessage;
        private set => SetProperty(ref _lcdStatusMessage, value);
    }

    public string SelectedMediaLabel
    {
        get => _selectedMediaLabel;
        private set => SetProperty(ref _selectedMediaLabel, value);
    }

    public BitmapSource? LcdPreviewImage
    {
        get => _lcdPreviewImage;
        private set => SetProperty(ref _lcdPreviewImage, value);
    }

    public bool ShowCpuOverlay
    {
        get => _showCpuOverlay;
        set => SetProperty(ref _showCpuOverlay, value);
    }

    public bool ShowGpuOverlay
    {
        get => _showGpuOverlay;
        set => SetProperty(ref _showGpuOverlay, value);
    }

    public bool ShowRamOverlay
    {
        get => _showRamOverlay;
        set => SetProperty(ref _showRamOverlay, value);
    }

    public bool ShowClockOverlay
    {
        get => _showClockOverlay;
        set => SetProperty(ref _showClockOverlay, value);
    }

    public string CustomLcdTitle
    {
        get => _customLcdTitle;
        set => SetProperty(ref _customLcdTitle, value);
    }

    public int LcdRotationDegrees
    {
        get => _lcdRotationDegrees;
        set => SetProperty(ref _lcdRotationDegrees, value);
    }

    public AioResolutionOption SelectedLcdResolution
    {
        get => _selectedLcdResolution;
        set => SetProperty(ref _selectedLcdResolution, value);
    }

    public string LiveTelemetrySummary
    {
        get => _liveTelemetrySummary;
        private set => SetProperty(ref _liveTelemetrySummary, value);
    }

    /// <summary>
    /// Called automatically the first time the user opens the RGB &amp; Lighting tab.
    /// </summary>
    public void OnSectionActivated()
    {
        if (_hasAutoInitialized || _main.IsBusy) return;
        if (!AppSettingsService.Load().AutoScanDriversAndRgbOnTabOpen) return;
        _hasAutoInitialized = true;
        _ = ConnectAndScanAsync();
    }

    public async Task RunStartupHardwareActionsAsync()
    {
        var settings = AppSettingsService.Load();

        // Preload default AIO LCD GIF/image if configured
        if (!string.IsNullOrWhiteSpace(settings.DefaultAioLcdMediaPath) && File.Exists(settings.DefaultAioLcdMediaPath) && _mediaFrames.Count == 0)
        {
            try
            {
                var frames = AioLcdFrameRenderer.LoadMediaFrames(settings.DefaultAioLcdMediaPath);
                if (frames.Count > 0)
                {
                    _selectedMediaPath = settings.DefaultAioLcdMediaPath;
                    _mediaFrames = frames;
                    SelectedMediaLabel = $"{Path.GetFileName(settings.DefaultAioLcdMediaPath)} ({frames.Count} frame(s))";
                }
            }
            catch { }
        }

        if (settings.ApplyStartupRgbProfile && !string.IsNullOrWhiteSpace(settings.StartupRgbProfileName))
        {
            var match = Profiles.FirstOrDefault(p => p.Name.Equals(settings.StartupRgbProfileName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                await ConnectAndScanAsync();
                if (IsConnected)
                {
                    SelectedProfile = match;
                    await ApplySelectedProfileAsync();
                }
            }
        }

        if (settings.AutoStartAioLcdOnLaunch)
        {
            await ConnectLcdAsync();
        }
    }

    public void RefreshCommandStates()
    {
        ConnectAndScanCommand.RaiseCanExecuteChanged();
        StopVendorBloatCommand.RaiseCanExecuteChanged();
        ApplyAllCommand.RaiseCanExecuteChanged();
        LightsOutCommand.RaiseCanExecuteChanged();
        ApplySelectedDeviceCommand.RaiseCanExecuteChanged();
        SaveProfileCommand.RaiseCanExecuteChanged();
        ApplyProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        ConnectLcdCommand.RaiseCanExecuteChanged();
        ClearMediaCommand.RaiseCanExecuteChanged();
        ToggleLcdStreamCommand.RaiseCanExecuteChanged();
        PushSingleFrameCommand.RaiseCanExecuteChanged();
    }

    private void SetRgb(byte r, byte g, byte b)
    {
        _syncingColor = true;
        _red = r;
        _green = g;
        _blue = b;
        _hexColor = RgbLightingService.ToHex(r, g, b);
        OnPropertyChanged(nameof(Red));
        OnPropertyChanged(nameof(Green));
        OnPropertyChanged(nameof(Blue));
        OnPropertyChanged(nameof(HexColor));
        OnPropertyChanged(nameof(PreviewBrush));
        _syncingColor = false;
    }

    private void SyncHexFromRgb()
    {
        if (_syncingColor) return;
        _syncingColor = true;
        _hexColor = RgbLightingService.ToHex(_red, _green, _blue);
        OnPropertyChanged(nameof(HexColor));
        OnPropertyChanged(nameof(PreviewBrush));
        _syncingColor = false;
    }

    private async Task ConnectAndScanAsync()
    {
        await _main.ExecuteManagedOperationAsync("Initializing Integrated RGB Engine", async ct =>
        {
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
            Devices.Clear();
            foreach (var d in detected)
            {
                Devices.Add(d);
            }

            IsConnected = true;
            ConnectionBadge = $"RGB Engine Connected • {Devices.Count} device(s)";
            StatusMessage = Devices.Count > 0
                ? $"Detected {Devices.Count} RGB device(s) across motherboard, GPU, RAM, fans & peripherals."
                : "Connected to RGB engine, but 0 devices reported. Click 'Stop Vendor Bloat (GCC/TRCC/TriXX)' or run as Admin for SMBus access.";
            SelectedDevice = Devices.FirstOrDefault();

            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB",
                $"Connected to integrated RGB engine — {Devices.Count} device(s) detected."));
        });
    }

    private async Task StopVendorBloatAsync()
    {
        await _main.ExecuteManagedOperationAsync("Stopping Conflicting Vendor Apps", async ct =>
        {
            var stopped = await Task.Run(AioLcdService.StopConflictingVendorProcesses, ct);
            var msg = stopped.Count > 0
                ? $"Stopped conflicting vendor app(s): {string.Join(", ", stopped)}. Now click Scan & Connect."
                : "No conflicting vendor RGB/LCD apps (TRCC, GCC, TriXX, iCUE) were running.";

            StatusMessage = msg;
            LcdStatusMessage = msg;
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "RGB", msg));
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

        if (SelectedEffect.Kind == RgbEffectKind.Static)
        {
            var (r, g, b) = (_red, _green, _blue);
            var count = await Task.Run(() => _service.ApplyStaticColorToAll(r, g, b));
            StatusMessage = $"Applied static color {HexColor} to {count} RGB device(s).";
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB", StatusMessage));
            return;
        }

        _effectCts = new CancellationTokenSource();
        var ct = _effectCts.Token;
        var effect = SelectedEffect.Kind;
        var (er, eg, eb) = (_red, _green, _blue);
        var speed = EffectSpeedPercent;

        StatusMessage = $"Running live '{SelectedEffect.Label}' across {Devices.Count} device(s)...";
        _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "RGB", StatusMessage));

        _ = Task.Run(async () =>
        {
            try
            {
                await _service.RunSoftwareEffectLoopAsync(effect, er, eg, eb, speed, ct);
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
        var count = await Task.Run(() => _service.ApplyStaticColorToAll(0, 0, 0));
        StatusMessage = $"Lights Out applied — turned off LEDs on {count} device(s).";
        _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB", StatusMessage));
    }

    private async Task ApplyToSelectedDeviceAsync()
    {
        if (SelectedDevice is null) return;
        StopActiveEffectLoop();

        var devIdx = SelectedDevice.Index;
        var devName = SelectedDevice.Name;
        var modeIdx = SelectedDeviceMode?.Index;
        var (r, g, b) = (_red, _green, _blue);

        var ok = await Task.Run(() => _service.ApplyToSingleDevice(devIdx, modeIdx, r, g, b));
        StatusMessage = ok
            ? $"Updated '{devName}' to {HexColor}" + (SelectedDeviceMode is not null ? $" ({SelectedDeviceMode.Name})." : ".")
            : $"Could not update '{devName}'. Reconnect and try again.";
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
            SavedUtc: DateTimeOffset.UtcNow);

        var existing = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Profiles.Remove(existing);
        }

        Profiles.Insert(0, profile);
        SelectedProfile = profile;
        RgbLightingService.SaveProfiles(Profiles.ToList());
        StatusMessage = $"Saved RGB profile '{name}' ({profile.ColorHex}, {profile.Effect}).";
    }

    private async Task ApplySelectedProfileAsync()
    {
        if (SelectedProfile is null) return;
        SetRgb(SelectedProfile.Red, SelectedProfile.Green, SelectedProfile.Blue);
        EffectSpeedPercent = SelectedProfile.EffectSpeedPercent;
        SelectedEffect = EffectOptions.FirstOrDefault(e => e.Kind == SelectedProfile.Effect) ?? EffectOptions[0];
        await ApplyToAllAsync();
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null) return;
        var name = SelectedProfile.Name;
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        RgbLightingService.SaveProfiles(Profiles.ToList());
        StatusMessage = $"Deleted RGB profile '{name}'.";
    }

    private void StopActiveEffectLoop()
    {
        try
        {
            _effectCts?.Cancel();
            _effectCts?.Dispose();
        }
        catch { }
        _effectCts = null;
    }

    // ── AIO Watercooler LCD Logic ─────────────────────────────────────────────────

    private async Task ConnectLcdAsync()
    {
        await _main.ExecuteManagedOperationAsync("Connecting to AIO Watercooler LCD", async ct =>
        {
            var (ok, msg, dev) = await Task.Run(() =>
            {
                var connected = _aioLcdService.TryConnect(out var status);
                return (connected, status, _aioLcdService.ConnectedDevice);
            }, ct);

            IsLcdConnected = ok;
            LcdStatusMessage = msg;
            LcdStatusBadge = ok && dev is not null
                ? $"Connected: {dev.FriendlyName} ({dev.Width}×{dev.Height} {(dev.UseRgb565 ? "RGB565" : "JPEG")} • PM={dev.PanelMode})"
                : "AIO LCD Not Connected";

            if (ok && dev is not null)
            {
                var match = LcdResolutionOptions.FirstOrDefault(r => r.Width == dev.Width && r.Height == dev.Height);
                if (match is not null)
                {
                    SelectedLcdResolution = match;
                }

                // Auto-start live keepalive stream immediately (USBLCDNew hardware reverts to logo if idle >2s)
                if (!IsLcdStreaming)
                {
                    StartLcdStreamInternal();
                }
            }

            _main.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                ok ? AuditSeverity.Success : AuditSeverity.Warning,
                "AIO LCD",
                msg));
        });
    }

    private void BrowseMediaFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Image or Animated GIF for AIO Watercooler LCD",
            Filter = "Images & Animated GIFs (*.gif;*.png;*.jpg;*.jpeg;*.bmp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        try
        {
            var frames = AioLcdFrameRenderer.LoadMediaFrames(dialog.FileName);
            if (frames.Count == 0)
            {
                LcdStatusMessage = "Could not decode any frames from that image/GIF.";
                return;
            }

            _selectedMediaPath = dialog.FileName;
            _mediaFrames = frames;
            SelectedMediaLabel = $"{Path.GetFileName(dialog.FileName)} ({frames.Count} frame{(frames.Count == 1 ? "" : "s")})";
            LcdStatusMessage = $"Loaded '{Path.GetFileName(dialog.FileName)}' ({frames.Count} frame(s)).";
            ClearMediaCommand.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            LcdStatusMessage = $"Failed to load media: {ex.Message}";
        }
    }

    private void ClearMediaFile()
    {
        _selectedMediaPath = string.Empty;
        _mediaFrames = [];
        SelectedMediaLabel = "No background image/GIF (OLED dark theme)";
        ClearMediaCommand.RaiseCanExecuteChanged();
    }

    private async Task PushSingleFrameAsync()
    {
        if (!IsLcdConnected) return;

        var telemetry = await Task.Run(() => _sensorService.Capture());
        var bg = _mediaFrames.Count > 0 ? _mediaFrames[0].Frame : null;
        var opts = BuildCurrentLcdOptions();

        var (preview, payload, wireW, wireH) = AioLcdFrameRenderer.RenderFrame(bg, telemetry, opts);
        LcdPreviewImage = preview;

        var (ok, err) = await Task.Run(() =>
        {
            var sent = _aioLcdService.SendFrame(payload, wireW, wireH, opts.UseRgb565, out var e);
            return (sent, e);
        });

        var fmt = opts.UseRgb565 ? "RGB565" : "JPEG";
        LcdStatusMessage = ok
            ? $"Sent frame ({payload.Length / 1024.0:0.0} KB {fmt}, {wireW}×{wireH}) — note: enable Live Stream so panel keepalive stays active."
            : $"Send failed: {err}";
    }

    private void ToggleLcdStream()
    {
        if (IsLcdStreaming)
        {
            StopLcdStream();
            LcdStatusMessage = "Stopped live AIO LCD stream (panel may revert to factory logo while idle).";
            return;
        }

        if (!IsLcdConnected) return;
        StartLcdStreamInternal();
    }

    private void StartLcdStreamInternal()
    {
        StopLcdStream();
        _lcdStreamCts = new CancellationTokenSource();
        var ct = _lcdStreamCts.Token;
        IsLcdStreaming = true;
        LcdStatusMessage = "Streaming live telemetry / GIF frames to AIO LCD (active keepalive)...";

        _ = Task.Run(async () =>
        {
            var frameIndex = 0;
            var lastTelemetryAt = DateTime.MinValue;
            HardwareTelemetrySnapshot telemetry = _sensorService.Capture();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if ((DateTime.UtcNow - lastTelemetryAt).TotalMilliseconds >= 1000)
                    {
                        telemetry = _sensorService.Capture();
                        lastTelemetryAt = DateTime.UtcNow;
                    }

                    var frames = _mediaFrames;
                    BitmapSource? bg = null;
                    int cfgInterval = Math.Clamp(AppSettingsService.Load().AioLcdRefreshIntervalMs, 150, 900);
                    int delayMs = cfgInterval;

                    if (frames.Count > 0)
                    {
                        var entry = frames[frameIndex % frames.Count];
                        bg = entry.Frame;
                        delayMs = frames.Count > 1 ? Math.Clamp(entry.DelayMs, 50, cfgInterval) : cfgInterval;
                        frameIndex++;
                    }

                    var opts = BuildCurrentLcdOptions();
                    byte[]? payload = null;
                    int wireW = opts.Width;
                    int wireH = opts.Height;
                    BitmapSource? preview = null;

                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher is not null)
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            (preview, payload, wireW, wireH) = AioLcdFrameRenderer.RenderFrame(bg, telemetry, opts);
                            LcdPreviewImage = preview;
                            LiveTelemetrySummary = FormatTelemetrySummary(telemetry);
                        });
                    }

                    if (payload is not null && !_aioLcdService.SendFrame(payload, wireW, wireH, opts.UseRgb565, out var err))
                    {
                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            LcdStatusMessage = $"Stream interrupted: {err}";
                            IsLcdStreaming = false;
                        });
                        break;
                    }

                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        LcdStatusMessage = $"Stream error: {ex.Message}";
                        IsLcdStreaming = false;
                    });
                    break;
                }
            }
        }, ct);
    }

    private void StopLcdStream()
    {
        try
        {
            _lcdStreamCts?.Cancel();
            _lcdStreamCts?.Dispose();
        }
        catch { }
        _lcdStreamCts = null;
        IsLcdStreaming = false;
    }

    private void StartPreviewLoop()
    {
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        _ = Task.Run(async () =>
        {
            var idx = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!IsLcdStreaming && _main.IsRgbLightingView)
                    {
                        var telemetry = _sensorService.Capture();
                        var frames = _mediaFrames;
                        BitmapSource? bg = frames.Count > 0 ? frames[idx++ % frames.Count].Frame : null;
                        var opts = BuildCurrentLcdOptions();

                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            var (preview, _, _, _) = AioLcdFrameRenderer.RenderFrame(bg, telemetry, opts);
                            LcdPreviewImage = preview;
                            LiveTelemetrySummary = FormatTelemetrySummary(telemetry);
                        });
                    }

                    await Task.Delay(_mediaFrames.Count > 1 ? 140 : 1200, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(1500, ct);
                }
            }
        }, ct);
    }

    private AioLcdRenderOptions BuildCurrentLcdOptions()
    {
        var dev = _aioLcdService.ConnectedDevice;
        var w = dev?.Width ?? SelectedLcdResolution.Width;
        var h = dev?.Height ?? SelectedLcdResolution.Height;
        var baseRot = dev?.BaseRotationDegrees ?? 0;
        var totalRot = (baseRot + LcdRotationDegrees) % 360;
        var useFahrenheit = AppSettingsService.Load().UseFahrenheitTemps;

        return new AioLcdRenderOptions(
            Width: w,
            Height: h,
            RotationDegrees: totalRot,
            UseRgb565: dev?.UseRgb565 ?? false,
            BigEndianRgb565: dev?.BigEndianRgb565 ?? false,
            ShowCpuOverlay: ShowCpuOverlay,
            ShowGpuOverlay: ShowGpuOverlay,
            ShowRamOverlay: ShowRamOverlay,
            ShowClockOverlay: ShowClockOverlay,
            AccentHex: HexColor,
            CustomTitle: CustomLcdTitle,
            UseFahrenheit: useFahrenheit);
    }

    private static string FormatTelemetrySummary(HardwareTelemetrySnapshot t)
    {
        var useF = AppSettingsService.Load().UseFahrenheitTemps;
        var cpu = AioLcdFrameRenderer.FormatTemp(t.CpuTempC, useF);
        var gpu = AioLcdFrameRenderer.FormatTemp(t.GpuTempC, useF);
        var ram = t.RamUsedPercent.HasValue ? $"{t.RamUsedPercent.Value:0}%" : "--%";
        return $"Live Sensors:  CPU {cpu}  •  GPU {gpu}  •  RAM {ram}";
    }

    public void Dispose()
    {
        StopActiveEffectLoop();
        StopLcdStream();
        try
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
        }
        catch { }
        _service.Dispose();
        _aioLcdService.Dispose();
        _sensorService.Dispose();
    }
}
