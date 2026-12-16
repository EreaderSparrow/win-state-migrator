using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Infrastructure;

/// <summary>
/// Ultra-lightweight (~40 MB RAM) headless Windows boot &amp; system tray daemon for applying
/// Startup RGB profiles, restoring ARGB zone sizes, and streaming the Launch Default AIO LCD profile
/// without instantiating the full 12-module MainWindow until the user opens WAOM.
/// </summary>
public sealed class HeadlessHardwareTrayHost : IDisposable
{
    public const string OpenMainWindowSignalName = @"Local\WAOM_OpenStudio_Signal";

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const int WM_APP_TRAY = 0x8000 + 77;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;

    private readonly Action _onOpenMainWindowRequested;
    private readonly RgbLightingService _rgbService = new();
    private readonly AioLcdService _lcdService = new();
    private readonly HardwareSensorService _sensorService = new();
    private readonly CancellationTokenSource _cts = new();

    private HwndSource? _messageSink;
    private nint _hIcon;
    private bool _trayAdded;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _registeredSignalWait;
    private int _handoffTriggered;
    private bool _disposed;

    public HeadlessHardwareTrayHost(Action onOpenMainWindowRequested)
    {
        _onOpenMainWindowRequested = onOpenMainWindowRequested;
    }

    /// <summary>
    /// Runs startup hardware tasks. Returns <c>true</c> if resident background streaming (AIO LCD or animated RGB)
    /// is active and the tray daemon should remain running; returns <c>false</c> if all one-shot tasks finished and the process can exit.
    /// </summary>
    public async Task<bool> StartAsync(AppSettings settings)
    {
        var ct = _cts.Token;

        // 0. Apply per-device Windows Boot Default Speaker/Mic EQ profiles & pre-hook active physical speakers
        try
        {
            await Task.Run(() => SoundCustomizerService.ApplyStartupAudioProfilesOnBoot(preHookAllActiveSpeakers: true), ct);
        }
        catch { }

        // 0b. Promote system tray icons if Always Show All System Tray Icons is active
        try
        {
            ProWindowsSetupService.InitializeFromSettingsOnStartup(settings);
        }
        catch { }

        // 0c. Apply Windows Boot Default Camera profiles, Virtual Firmware Overrides & Anti-Hunt Focus-Lock Guardian
        try
        {
            await Task.Run(() => CameraStudioService.ApplyStartupCameraProfilesOnBoot(), ct);
        }
        catch { }

        // 1. Apply startup multi-monitor Display Layout if enabled
        try
        {
            if (DisplayLayoutService.IsStartupAutoApplyEnabled())
            {
                var dlSettings = DisplayLayoutService.LoadSettings();
                var monitors = DisplayLayoutService.GetConnectedMonitors();
                var profiles = DisplayLayoutService.LoadProfiles();
                var match = DisplayLayoutService.FindBestMatchingProfile(profiles, monitors, dlSettings);
                if (match is not null)
                {
                    DisplayLayoutService.ApplyProfile(match, monitors, dlSettings);
                }
            }
        }
        catch { }

        bool needsResidentLoop = CameraFirmwareAndGuardianService.IsGuardianRunning;

        // 2. Restore saved OpenRGB zone sizes & apply Startup RGB Profile (including motherboard cold-boot settling)
        try
        {
            var hwCfg = RgbLightingService.LoadHardwareConfig();
            var profiles = RgbLightingService.LoadProfiles();
            var startupProfile = RgbLightingService.ResolveStartupProfile(settings, profiles);
            bool hasSavedZones = settings.ApplySavedRgbZoneSizesOnLaunch && hwCfg.DeviceConfigs.Count > 0;
            bool hasRgbProfile = startupProfile is not null;

            if (hasSavedZones || hasRgbProfile)
            {
                var (rgbOk, _) = await _rgbService.ConnectAndPrepareForStartupBootAsync(ct);
                if (rgbOk && startupProfile is not null)
                {
                    var excluded = new HashSet<string>(hwCfg.DisabledDeviceKeys ?? [], StringComparer.OrdinalIgnoreCase);

                    if (startupProfile.Effect is RgbEffectKind.Static or RgbEffectKind.LightsOut)
                    {
                        byte r = startupProfile.Effect == RgbEffectKind.LightsOut ? (byte)0 : startupProfile.Red;
                        byte g = startupProfile.Effect == RgbEffectKind.LightsOut ? (byte)0 : startupProfile.Green;
                        byte b = startupProfile.Effect == RgbEffectKind.LightsOut ? (byte)0 : startupProfile.Blue;
                        int bright = startupProfile.Effect == RgbEffectKind.LightsOut ? 100 : startupProfile.BrightnessPercent;

                        await Task.Run(() => _rgbService.ApplyStaticColorToAllDetailed(r, g, b, bright, excluded), ct);

                        // Second confirmation push 1.5s later so late post-logon motherboard USB HID resets never override wake-up color
                        await Task.Delay(1500, ct);
                        await Task.Run(() =>
                        {
                            _rgbService.ReapplySavedZoneSizes();
                            _rgbService.ApplyStaticColorToAllDetailed(r, g, b, bright, excluded);
                        }, ct);
                    }
                    else
                    {
                        needsResidentLoop = true;
                        _ = Task.Run(() => _rgbService.RunSoftwareEffectLoopAsync(
                            startupProfile.Effect,
                            startupProfile.Red,
                            startupProfile.Green,
                            startupProfile.Blue,
                            startupProfile.EffectSpeedPercent,
                            ct,
                            startupProfile.BrightnessPercent,
                            excluded), ct);
                    }
                }
            }
        }
        catch { }

        // 3. Connect & stream Launch Default AIO Watercooler LCD Profile
        if (settings.AutoStartAioLcdOnLaunch)
        {
            bool lcdConnected = await Task.Run(() => _lcdService.TryConnect(out _), ct);
            if (lcdConnected && _lcdService.ConnectedDevice is { } dev)
            {
                needsResidentLoop = true;
                StartHeadlessLcdStream(dev, settings, ct);
            }
        }

        if (!needsResidentLoop)
        {
            return false;
        }

        InitializeTrayIconAndSignal();
        return true;
    }

    private void StartHeadlessLcdStream(AioLcdDeviceInfo dev, AppSettings settings, CancellationToken ct)
    {
        var (presets, activeId) = AioLcdPresetStore.LoadPresets();
        var preset = presets.FirstOrDefault(p => !string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetId) &&
                                                 p.Id.Equals(settings.StartupAioLcdPresetId, StringComparison.OrdinalIgnoreCase))
                     ?? presets.FirstOrDefault(p => !string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetName) &&
                                                    p.Name.Equals(settings.StartupAioLcdPresetName, StringComparison.OrdinalIgnoreCase))
                     ?? presets.FirstOrDefault(p => !string.IsNullOrWhiteSpace(activeId) &&
                                                    p.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase))
                     ?? presets.FirstOrDefault()
                     ?? AioLcdLayoutPreset.CreateBuiltInPresets()[0];

        preset = preset.Clone();
        preset.UseFahrenheit = settings.UseFahrenheitTemps;
        if (string.IsNullOrWhiteSpace(preset.MediaPath) &&
            !string.IsNullOrWhiteSpace(settings.DefaultAioLcdMediaPath) &&
            File.Exists(settings.DefaultAioLcdMediaPath))
        {
            preset.MediaPath = settings.DefaultAioLcdMediaPath;
        }

        _ = Task.Run(async () =>
        {
            int totalRot = ((dev.BaseRotationDegrees + preset.RotationDegrees) % 360 + 360) % 360;
            int composeW = totalRot is 90 or 270 ? dev.Height : dev.Width;
            int composeH = totalRot is 90 or 270 ? dev.Width : dev.Height;

            List<CompositedBgraFrame> resampledFrames = [];
            if (!string.IsNullOrWhiteSpace(preset.MediaPath) && File.Exists(preset.MediaPath))
            {
                try
                {
                    var rawFrames = AioLcdFrameRenderer.LoadRawMediaFrames(preset.MediaPath);
                    if (rawFrames.Count > 0)
                    {
                        resampledFrames = AioLcdPixelPipeline.ResampleBatchLanczos3(rawFrames, composeW, composeH, preset.MediaTransform);
                    }
                }
                catch { }
            }

            int frameIdx = 0;
            long lastTelemetryTick = 0;
            byte[]? overlayPbgra = null;
            HardwareTelemetrySnapshot telemetry = _sensorService.Capture(700);
            int refreshCapMs = Math.Clamp(settings.AioLcdRefreshIntervalMs, 120, 1000);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    long nowTick = Environment.TickCount64;
                    if (overlayPbgra is null || nowTick - lastTelemetryTick >= 1000)
                    {
                        telemetry = _sensorService.Capture(850);
                        lastTelemetryTick = nowTick;

                        var dispatcher = Application.Current?.Dispatcher;
                        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                        {
                            overlayPbgra = await dispatcher.InvokeAsync(() =>
                                AioLcdFrameRenderer.RenderWidgetsOverlayPbgra(preset, telemetry, composeW, composeH));
                        }
                    }

                    byte[]? bgBgra = null;
                    int delayMs = refreshCapMs;
                    if (resampledFrames.Count > 0)
                    {
                        var f = resampledFrames[frameIdx % resampledFrames.Count];
                        bgBgra = f.BgraPixels;
                        delayMs = resampledFrames.Count > 1 ? Math.Clamp(f.DelayMs, 40, refreshCapMs) : refreshCapMs;
                        frameIdx++;
                    }

                    var (wirePayload, wireW, wireH) = AioLcdFrameRenderer.ComposeWirePayloadOffThread(
                        bgBgra,
                        overlayPbgra,
                        composeW,
                        composeH,
                        preset,
                        dev.UseRgb565,
                        dev.BigEndianRgb565,
                        totalRot);

                    if (!_lcdService.SendFrame(wirePayload, wireW, wireH, dev.UseRgb565, out _))
                    {
                        break;
                    }

                    await Task.Delay(delayMs, ct);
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

    private void InitializeTrayIconAndSignal()
    {
        try
        {
            _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, OpenMainWindowSignalName);
            _registeredSignalWait = ThreadPool.RegisterWaitForSingleObject(
                _openSignal,
                (_, _) => TriggerOpenMainWindow(),
                null,
                -1,
                executeOnlyOnce: true);
        }
        catch { }

        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.Invoke(() =>
        {
            var parameters = new HwndSourceParameters("WAOM_HeadlessTraySink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _messageSink = new HwndSource(parameters);
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            _messageSink.AddHook(WndProc);

            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                _hIcon = ExtractIconW(nint.Zero, exePath, 0);
            }

            AddHeadlessTrayIcon();
        });
    }

    private uint _taskbarCreatedMsg;

    private void AddHeadlessTrayIcon()
    {
        if (_messageSink is null || _disposed) return;

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageSink.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != nint.Zero ? NIF_ICON : 0),
            uCallbackMessage = WM_APP_TRAY,
            hIcon = _hIcon,
            szTip = "WAOM — Background RGB & AIO LCD Active (Double-click to open)"
        };

        _trayAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
        ProWindowsSetupService.PromoteOwnTrayIconInWindows11();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            ProWindowsSetupService.PromoteOwnTrayIconInWindows11();
        });
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            // Automatically restore headless tray icon if explorer.exe restarts
            AddHeadlessTrayIcon();
            handled = true;
            return nint.Zero;
        }

        if (msg == WM_APP_TRAY)
        {
            int eventId = (int)(lParam & 0xFFFF);
            if (eventId is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                handled = true;
                TriggerOpenMainWindow();
            }
            else if (eventId is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                ShowTrayContextMenu(hwnd);
            }
        }
        return nint.Zero;
    }

    private void ShowTrayContextMenu(nint hwnd)
    {
        nint hMenu = CreatePopupMenu();
        if (hMenu == nint.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, 1001, "Open WAOM Studio");
            AppendMenuW(hMenu, MF_STRING, 1002, "RGB Lights Out");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, 1003, "Exit WAOM");

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, nint.Zero);
            PostMessageW(hwnd, 0x0000, nint.Zero, nint.Zero);

            if (cmd == 1001)
            {
                TriggerOpenMainWindow();
            }
            else if (cmd == 1002)
            {
                _ = Task.Run(() => _rgbService.ApplyStaticColorToAllDetailed(0, 0, 0, 100));
            }
            else if (cmd == 1003)
            {
                Dispose();
                App.RequestExplicitApplicationShutdown(0);
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private void TriggerOpenMainWindow()
    {
        if (Interlocked.Exchange(ref _handoffTriggered, 1) != 0)
        {
            return;
        }

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            Dispose();
            _onOpenMainWindowRequested();
        });
    }

    public static bool TrySignalRunningHeadlessInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(OpenMainWindowSignalName, out var existing))
            {
                using (existing)
                {
                    existing.Set();
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }

        try { _registeredSignalWait?.Unregister(null); } catch { }
        try { _openSignal?.Dispose(); } catch { }

        if (_trayAdded && _messageSink is not null)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _messageSink.Handle,
                uID = 1
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _trayAdded = false;
        }

        if (_hIcon != nint.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = nint.Zero;
        }

        try { _messageSink?.Dispose(); } catch { }
        try { _lcdService.Dispose(); } catch { }
        try { _rgbService.Dispose(); } catch { }
        try { _sensorService.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint ExtractIconW(nint hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
}
