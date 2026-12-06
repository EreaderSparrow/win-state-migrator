using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record RgbEffectOption(string Label, RgbEffectKind Kind);
public sealed record ColorSwatchOption(string Name, string Hex);

public sealed class RgbLightingViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<RgbEffectOption> EffectOptions { get; } =
    [
        new("Static Solid Color", RgbEffectKind.Static),
        new("Breathing Pulse", RgbEffectKind.Breathing),
        new("Rainbow Wave", RgbEffectKind.RainbowWave),
        new("Color Cycle", RgbEffectKind.ColorCycle),
        new("Lights Out (Stealth)", RgbEffectKind.LightsOut)
    ];

    public static IReadOnlyList<ColorSwatchOption> QuickSwatches { get; } =
    [
        new("Cyber Blue", "#2563EB"),
        new("Ice Cyan", "#06B6D4"),
        new("Neon Purple", "#A855F7"),
        new("Hot Pink", "#EC4899"),
        new("Crimson", "#EF4444"),
        new("Sunset", "#F97316"),
        new("Gold", "#F59E0B"),
        new("Emerald", "#10B981"),
        new("Pure White", "#FFFFFF"),
        new("Off", "#000000")
    ];

    private readonly MainViewModel _shell;
    private readonly RgbLightingService _rgbService = new();
    private CancellationTokenSource? _effectCts;

    private bool _isConnected;
    private string _statusText = "Click 'Connect / Scan' (or 'Start OpenRGB Server') to control Gigabyte, Sapphire, ASUS, MSI, PNY, Zotac, Razer, Logitech & Corsair RGB.";
    private byte _red = 0x25;
    private byte _green = 0x63;
    private byte _blue = 0xEB;
    private string _hexColorText = "#2563EB";
    private RgbEffectOption _selectedEffect;
    private int _effectSpeed = 50;
    private RgbDeviceInfo? _selectedDevice;
    private RgbModeInfo? _selectedDeviceMode;
    private string _newProfileName = "Cyber Blue Setup";
    private RgbLightingProfile? _selectedProfile;
    private bool _suppressHexSync;

    public RgbLightingViewModel(MainViewModel shell)
    {
        _shell = shell;
        _selectedEffect = EffectOptions[0];

        Devices = [];
        SelectedDeviceModes = [];
        Profiles = [];

        ConnectCommand = new AsyncRelayCommand(ConnectAndScanAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        StartOpenRgbServerCommand = new AsyncRelayCommand(StartOpenRgbAndConnectAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        InstallOpenRgbCommand = new AsyncRelayCommand(InstallOpenRgbAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        PickSwatchCommand = new RelayCommand(p =>
        {
            if (p is ColorSwatchOption swatch && RgbLightingService.TryParseHexColor(swatch.Hex, out var r, out var g, out var b))
            {
                SetRgb(r, g, b);
                if (swatch.Hex == "#000000")
                {
                    SelectedEffect = EffectOptions.First(e => e.Kind == RgbEffectKind.LightsOut);
                }
                else if (SelectedEffect.Kind == RgbEffectKind.LightsOut)
                {
                    SelectedEffect = EffectOptions[0];
                }

                if (IsConnected)
                {
                    _ = ApplyToAllAsync();
                }
            }
        });
        ApplyToAllCommand = new AsyncRelayCommand(ApplyToAllAsync, () => IsConnected && !_shell.IsBusy, _shell.HandleUnhandledError);
        LightsOutCommand = new AsyncRelayCommand(LightsOutAsync, () => IsConnected && !_shell.IsBusy, _shell.HandleUnhandledError);
        ApplyToSelectedDeviceCommand = new AsyncRelayCommand(ApplyToSelectedDeviceAsync, () => IsConnected && SelectedDevice is not null && !_shell.IsBusy, _shell.HandleUnhandledError);
        SaveProfileCommand = new RelayCommand(SaveProfile, () => !string.IsNullOrWhiteSpace(NewProfileName));
        ApplySelectedProfileCommand = new AsyncRelayCommand(ApplySelectedProfileAsync, () => IsConnected && SelectedProfile is not null && !_shell.IsBusy, _shell.HandleUnhandledError);
        DeleteSelectedProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile is not null);
        OpenLcdFusionPageCommand = new RelayCommand(() =>
        {
            Process.Start(new ProcessStartInfo("https://github.com/itsmylife44/LcdFusion") { UseShellExecute = true });
        });

        ReloadProfiles();
    }

    public ObservableCollection<RgbDeviceInfo> Devices { get; }
    public ObservableCollection<RgbModeInfo> SelectedDeviceModes { get; }
    public ObservableCollection<RgbLightingProfile> Profiles { get; }

    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand StartOpenRgbServerCommand { get; }
    public AsyncRelayCommand InstallOpenRgbCommand { get; }
    public RelayCommand PickSwatchCommand { get; }
    public AsyncRelayCommand ApplyToAllCommand { get; }
    public AsyncRelayCommand LightsOutCommand { get; }
    public AsyncRelayCommand ApplyToSelectedDeviceCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public AsyncRelayCommand ApplySelectedProfileCommand { get; }
    public RelayCommand DeleteSelectedProfileCommand { get; }
    public RelayCommand OpenLcdFusionPageCommand { get; }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionBadgeText));
                RefreshCommandStates();
            }
        }
    }

    public string ConnectionBadgeText => IsConnected
        ? $"Connected • {Devices.Count} RGB Device(s)"
        : "Not Connected to OpenRGB SDK (127.0.0.1:6742)";

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public byte Red
    {
        get => _red;
        set { if (SetProperty(ref _red, value)) SyncHexFromRgb(); }
    }

    public byte Green
    {
        get => _green;
        set { if (SetProperty(ref _green, value)) SyncHexFromRgb(); }
    }

    public byte Blue
    {
        get => _blue;
        set { if (SetProperty(ref _blue, value)) SyncHexFromRgb(); }
    }

    public string HexColorText
    {
        get => _hexColorText;
        set
        {
            if (SetProperty(ref _hexColorText, value) && !_suppressHexSync)
            {
                if (RgbLightingService.TryParseHexColor(value, out var r, out var g, out var b))
                {
                    _suppressHexSync = true;
                    Red = r;
                    Green = g;
                    Blue = b;
                    _suppressHexSync = false;
                    OnPropertyChanged(nameof(PreviewColorHex));
                }
            }
        }
    }

    public string PreviewColorHex => RgbLightingService.ToHex(Red, Green, Blue);

    public RgbEffectOption SelectedEffect { get => _selectedEffect; set => SetProperty(ref _selectedEffect, value); }
    public int EffectSpeed { get => _effectSpeed; set => SetProperty(ref _effectSpeed, value); }

    public RgbDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                SelectedDeviceModes.Clear();
                if (value is not null)
                {
                    foreach (var m in value.Modes) SelectedDeviceModes.Add(m);
                    SelectedDeviceMode = SelectedDeviceModes.FirstOrDefault(m => m.Index == value.ActiveModeIndex)
                                         ?? SelectedDeviceModes.FirstOrDefault();
                }
                ApplyToSelectedDeviceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public RgbModeInfo? SelectedDeviceMode
    {
        get => _selectedDeviceMode;
        set => SetProperty(ref _selectedDeviceMode, value);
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

    public RgbLightingProfile? SelectedProfile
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
        ConnectCommand.RaiseCanExecuteChanged();
        StartOpenRgbServerCommand.RaiseCanExecuteChanged();
        InstallOpenRgbCommand.RaiseCanExecuteChanged();
        ApplyToAllCommand.RaiseCanExecuteChanged();
        LightsOutCommand.RaiseCanExecuteChanged();
        ApplyToSelectedDeviceCommand.RaiseCanExecuteChanged();
        SaveProfileCommand.RaiseCanExecuteChanged();
        ApplySelectedProfileCommand.RaiseCanExecuteChanged();
        DeleteSelectedProfileCommand.RaiseCanExecuteChanged();
    }

    private void SetRgb(byte r, byte g, byte b)
    {
        _suppressHexSync = true;
        Red = r;
        Green = g;
        Blue = b;
        _suppressHexSync = false;
        HexColorText = RgbLightingService.ToHex(r, g, b);
        OnPropertyChanged(nameof(PreviewColorHex));
    }

    private void SyncHexFromRgb()
    {
        if (_suppressHexSync) return;
        _suppressHexSync = true;
        HexColorText = RgbLightingService.ToHex(Red, Green, Blue);
        _suppressHexSync = false;
        OnPropertyChanged(nameof(PreviewColorHex));
    }

    private async Task ConnectAndScanAsync()
    {
        StopActiveEffect();
        await _shell.ExecuteManagedOperationAsync("Connecting to OpenRGB SDK", async _ =>
        {
            var connected = await Task.Run(() => _rgbService.TryConnect(out var err) ? (true, string.Empty) : (false, err));
            if (!connected.Item1)
            {
                _shell.RunOnUiThread(() =>
                {
                    IsConnected = false;
                    Devices.Clear();
                    StatusText = $"Could not connect to OpenRGB SDK (127.0.0.1:6742): {connected.Item2}. Click 'Start OpenRGB Server' to launch it automatically!";
                });
                return;
            }

            var devs = await Task.Run(_rgbService.GetDevices);
            _shell.RunOnUiThread(() =>
            {
                Devices.Clear();
                foreach (var d in devs) Devices.Add(d);
                IsConnected = true;
                OnPropertyChanged(nameof(ConnectionBadgeText));
                SelectedDevice = Devices.FirstOrDefault();
                StatusText = $"Connected! Detected {devs.Count} RGB device(s) ({devs.Sum(d => d.LedCount)} total LEDs).";
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "RGB", StatusText));
            });
        });
    }

    private async Task StartOpenRgbAndConnectAsync()
    {
        if (!RgbLightingService.TryStartOpenRgbServerHeadless(out var msg))
        {
            StatusText = msg;
            return;
        }

        StatusText = msg + " Waiting 3 seconds for hardware detection...";
        await Task.Delay(3000);
        await ConnectAndScanAsync();
    }

    private async Task InstallOpenRgbAsync()
    {
        var confirm = MessageBox.Show(
            "Install OpenRGB (CalcProgrammer1.OpenRGB) via Microsoft Winget?\n\nOpenRGB provides open-source hardware drivers for 1,000+ RGB devices (Gigabyte, Sapphire, ASUS, MSI, PNY, Zotac, Razer, Logitech, Corsair) with zero vendor bloatware.",
            "Install OpenRGB",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        await _shell.ExecuteManagedOperationAsync("Installing OpenRGB via Winget", async token =>
        {
            var ok = await RgbLightingService.TryInstallOpenRgbViaWingetAsync(token);
            _shell.RunOnUiThread(() =>
            {
                StatusText = ok
                    ? "OpenRGB installed! Click 'Start OpenRGB Server' to detect all your RGB hardware."
                    : "Winget install did not complete — you can download OpenRGB from openrgb.org.";
            });
        });
    }

    private async Task ApplyToAllAsync()
    {
        if (!IsConnected) return;
        StopActiveEffect();

        var effect = SelectedEffect.Kind;
        var r = Red;
        var g = Green;
        var b = Blue;
        var speed = EffectSpeed;

        if (effect is RgbEffectKind.Static or RgbEffectKind.LightsOut)
        {
            var (tr, tg, tb) = effect == RgbEffectKind.LightsOut ? ((byte)0, (byte)0, (byte)0) : (r, g, b);
            var count = await Task.Run(() => _rgbService.ApplyStaticColorToAll(tr, tg, tb));
            StatusText = effect == RgbEffectKind.LightsOut
                ? $"Lights Out applied to {count} RGB device(s)."
                : $"Applied {RgbLightingService.ToHex(tr, tg, tb)} to {count} RGB device(s).";
            return;
        }

        // Animated software effect loop (Breathing, RainbowWave, ColorCycle)
        _effectCts = new CancellationTokenSource();
        var ct = _effectCts.Token;
        StatusText = $"Streaming '{SelectedEffect.Label}' across {Devices.Count} RGB device(s) (Speed {speed}%)...";

        _ = Task.Run(async () =>
        {
            try
            {
                await _rgbService.RunSoftwareEffectLoopAsync(effect, r, g, b, speed, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _shell.RunOnUiThread(() => StatusText = $"RGB effect stopped: {ex.Message}");
            }
        }, ct);
    }

    private Task LightsOutAsync()
    {
        SelectedEffect = EffectOptions.First(e => e.Kind == RgbEffectKind.LightsOut);
        return ApplyToAllAsync();
    }

    private async Task ApplyToSelectedDeviceAsync()
    {
        if (!IsConnected || SelectedDevice is null) return;
        StopActiveEffect();

        var dev = SelectedDevice;
        var modeIdx = SelectedDeviceMode?.Index;
        var r = Red;
        var g = Green;
        var b = Blue;

        var ok = await Task.Run(() => _rgbService.ApplyToSingleDevice(dev.Index, modeIdx, r, g, b));
        StatusText = ok
            ? $"Updated '{dev.Name}' → Mode: {SelectedDeviceMode?.Name ?? "Current"}, Color: {PreviewColorHex}."
            : $"Failed to update '{dev.Name}'.";
    }

    private void ReloadProfiles()
    {
        var loaded = RgbLightingService.LoadProfiles();
        Profiles.Clear();
        foreach (var p in loaded.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            Profiles.Add(p);
        }
    }

    private void SaveProfile()
    {
        var name = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var profile = new RgbLightingProfile(
            Id: Guid.NewGuid().ToString("N"),
            Name: name,
            Effect: SelectedEffect.Kind,
            Red: Red,
            Green: Green,
            Blue: Blue,
            EffectSpeedPercent: EffectSpeed,
            SavedUtc: DateTimeOffset.UtcNow);

        var all = RgbLightingService.LoadProfiles();
        all.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        all.Add(profile);
        RgbLightingService.SaveProfiles(all);

        ReloadProfiles();
        SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        StatusText = $"Saved RGB profile '{name}' ({profile.Effect} • {profile.ColorHex}).";
    }

    private async Task ApplySelectedProfileAsync()
    {
        if (SelectedProfile is null) return;
        var p = SelectedProfile;
        SetRgb(p.Red, p.Green, p.Blue);
        EffectSpeed = p.EffectSpeedPercent;
        SelectedEffect = EffectOptions.FirstOrDefault(e => e.Kind == p.Effect) ?? EffectOptions[0];
        await ApplyToAllAsync();
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null) return;
        var name = SelectedProfile.Name;
        var all = RgbLightingService.LoadProfiles();
        all.RemoveAll(p => p.Id.Equals(SelectedProfile.Id, StringComparison.OrdinalIgnoreCase));
        RgbLightingService.SaveProfiles(all);
        ReloadProfiles();
        StatusText = $"Deleted RGB profile '{name}'.";
    }

    private void StopActiveEffect()
    {
        _effectCts?.Cancel();
        _effectCts?.Dispose();
        _effectCts = null;
    }

    public void Dispose()
    {
        StopActiveEffect();
        _rgbService.Dispose();
    }
}
