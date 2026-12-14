using System.Globalization;
using System.Text;
using System.Text.Json;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// High-level Camera &amp; Webcam Studio orchestrator:
/// - Discovers all physical UVC &amp; virtual cameras (+ Anker CDC Recovery Bootloader COM devices)
/// - Applies hardware UVC + Anker Extension Unit profiles out-of-band without interrupting active calls/streams
/// - Imports existing AnkerWork INI profiles (<c>%APPDATA%\AnkerWork\datainfo_A3369.ini</c>) in 1 click
/// - Persists per-camera presets &amp; Boot Defaults asynchronously (<c>camera_studio.json</c>)
/// - Applies Windows Boot Default camera profiles &amp; starts the Anti-Hunt Focus-Lock Guardian at Windows login.
/// </summary>
public static class CameraStudioService
{
    private static readonly object SaveFileLock = new();
    private sealed record PendingSaveRequest(SavedCameraStudioState State, string? CustomPath);
    private static PendingSaveRequest? _pendingSave;
    private static int _saverRunning;
    private static Task _activeSaveTask = Task.CompletedTask;

    public static string GetStateFilePath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "camera_studio.json");

    public static SavedCameraStudioState LoadState(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new SavedCameraStudioState().Normalize();
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<SavedCameraStudioState>(json, BackupManifest.JsonOptions);
            return (parsed ?? new SavedCameraStudioState()).Normalize();
        }
        catch
        {
            return new SavedCameraStudioState().Normalize();
        }
    }

    public static void SaveState(SavedCameraStudioState state, string? customPath = null)
    {
        var normalized = state.Normalize();
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        var json = JsonSerializer.Serialize(normalized, BackupManifest.JsonOptions);

        lock (SaveFileLock)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    public static void QueueSaveStateBackground(SavedCameraStudioState state, string? customPath = null)
    {
        Interlocked.Exchange(ref _pendingSave, new PendingSaveRequest(state.Normalize(), customPath));
        if (Interlocked.CompareExchange(ref _saverRunning, 1, 0) != 0)
        {
            return;
        }

        _activeSaveTask = Task.Run(DrainSavesCore);
    }

    public static async Task FlushPendingSavesAsync()
    {
        for (int i = 0; i < 4; i++)
        {
            await _activeSaveTask.ConfigureAwait(false);
            if (Volatile.Read(ref _pendingSave) is null && Volatile.Read(ref _saverRunning) == 0)
            {
                break;
            }
        }
    }

    private static void DrainSavesCore()
    {
        try
        {
            while (true)
            {
                var next = Interlocked.Exchange(ref _pendingSave, null);
                if (next is null) break;
                try { SaveState(next.State, next.CustomPath); } catch { }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _saverRunning, 0);
            if (Volatile.Read(ref _pendingSave) is not null &&
                Interlocked.CompareExchange(ref _saverRunning, 1, 0) == 0)
            {
                _activeSaveTask = Task.Run(DrainSavesCore);
            }
        }
    }

    public static List<CameraDeviceInfo> DiscoverAllCameras()
    {
        var mfLinks = CameraMediaFoundationCapture.EnumerateMediaFoundationSymbolicLinks();
        var cameras = CameraDirectShowInterop.EnumerateVideoCaptureDevices(mfLinks);

        // Also append any Anker webcam currently sitting in USB-CDC Bootloader Recovery mode so users can unbrick it!
        foreach (var (comPort, pid, modelName) in CameraFirmwareAndGuardianService.DiscoverAnkerCdcRecoveryComPorts())
        {
            cameras.Insert(0, new CameraDeviceInfo(
                DeviceId: $"CDC_RECOVERY_291A_{pid}_{comPort}",
                FriendlyName: modelName,
                DirectShowDevicePath: string.Empty,
                MediaFoundationSymbolicLink: null,
                UsbVid: "291A",
                UsbPid: pid,
                SerialNumber: null,
                FirmwareVersion: "CDC Bootloader",
                IsAnkerWebcam: true,
                AnkerProductCode: modelName,
                IsVirtualCamera: false,
                IsCdcRecoveryBootloader: true,
                CdcComPortName: comPort));
        }

        return cameras;
    }

    public static void ApplyHardwareProfileToCamera(
        CameraDeviceInfo camera,
        SavedCameraProfile profile,
        CameraHardwareCapabilities? caps = null)
    {
        if (!OperatingSystem.IsWindows() || camera.IsVirtualCamera || camera.IsCdcRecoveryBootloader)
        {
            return;
        }

        // 1. Standard UVC VideoProcAmp properties
        if (caps is null || caps.Brightness.IsSupported)
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpBrightness, profile.Brightness);
        if (caps is null || caps.Contrast.IsSupported)
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpContrast, profile.Contrast);
        if (caps is null || caps.Saturation.IsSupported)
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpSaturation, profile.Saturation);
        if (caps is null || caps.Sharpness.IsSupported)
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpSharpness, profile.Sharpness);
        if (caps is { Gamma.IsSupported: true })
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpGamma, profile.Gamma);
        if (caps is { Hue.IsSupported: true })
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpHue, profile.Hue);
        if (caps is { Gain.IsSupported: true })
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpGain, profile.Gain);
        if (caps is { BacklightCompensation.IsSupported: true })
            CameraDirectShowInterop.SetVideoProcAmpProperty(camera, CameraDirectShowInterop.ProcAmpBacklightComp, profile.BacklightCompensation);

        if (caps is null || caps.WhiteBalance.IsSupported)
        {
            CameraDirectShowInterop.SetVideoProcAmpProperty(
                camera,
                CameraDirectShowInterop.ProcAmpWhiteBalance,
                profile.ManualWhiteBalanceKelvin,
                autoMode: profile.AutoWhiteBalance);
        }

        // 2. Anti-Flicker (both Anker XU 0x12 and UVC PowerlineFrequency 13)
        CameraDirectShowInterop.SetAntiFlicker(camera, profile.AntiFlicker);

        // 3. Anker Extension Unit properties (FOV MUST run BEFORE custom Zoom/Pan/Tilt so custom PTZ isn't overwritten by FOV preset)
        if (camera.IsAnkerWebcam)
        {
            CameraDirectShowInterop.SetAnkerFovDegrees(camera, profile.FovDegrees);
            CameraDirectShowInterop.SetAnkerOptimizeBrightnessHdr(camera, profile.OptimizeBrightnessHdr);
            CameraDirectShowInterop.SetAnkerHorizontalFlip(camera, profile.HardwareHorizontalFlip);
            CameraDirectShowInterop.SetAnkerDirectionalMicPickup(camera, profile.MicPickupMode);
        }

        // 4. Standard UVC CameraControl properties (Focus, Exposure, Zoom, Pan, Tilt)
        if (caps is null || caps.Focus.IsSupported)
        {
            CameraDirectShowInterop.SetCameraControlProperty(
                camera,
                CameraDirectShowInterop.CamCtrlFocus,
                profile.ManualFocusValue,
                autoMode: profile.AutoFocus);
        }

        if (caps is null || caps.Exposure.IsSupported)
        {
            CameraDirectShowInterop.SetCameraControlProperty(
                camera,
                CameraDirectShowInterop.CamCtrlExposure,
                profile.ManualExposureValue,
                autoMode: profile.AutoExposure);
        }

        if (!camera.IsAnkerWebcam && (caps is null || caps.Zoom.IsSupported))
        {
            CameraDirectShowInterop.SetCameraControlProperty(camera, CameraDirectShowInterop.CamCtrlZoom, profile.HardwareZoom);
        }

        if (caps is null || caps.Pan.IsSupported)
            CameraDirectShowInterop.SetCameraControlProperty(camera, CameraDirectShowInterop.CamCtrlPan, profile.HardwarePan);
        if (caps is null || caps.Tilt.IsSupported)
            CameraDirectShowInterop.SetCameraControlProperty(camera, CameraDirectShowInterop.CamCtrlTilt, profile.HardwareTilt);
    }

    public static SavedCameraProfile CreateCurrentSnapshotProfile(
        CameraDeviceInfo camera,
        CameraHardwareCapabilities caps,
        string profileName = "Active Studio")
    {
        var prefRes = caps.SupportedResolutions.Any(r => r.Tier == CameraResolutionTier.P1440_2K)
            ? CameraResolutionTier.P1440_2K
            : (caps.SupportedResolutions.LastOrDefault()?.Tier ?? CameraResolutionTier.P1080);

        return new SavedCameraProfile(
            Id: Guid.NewGuid().ToString("N"),
            ProfileName: profileName,
            DeviceMatchKey: camera.DeviceId,
            DeviceName: camera.FriendlyName,
            SerialNumber: camera.SerialNumber,
            PreferredResolution: prefRes,
            FovDegrees: caps.CurrentAnkerFovDegrees,
            AntiFlicker: caps.CurrentAntiFlicker,
            Brightness: caps.Brightness.IsSupported ? caps.Brightness.CurrentValue : 50,
            Contrast: caps.Contrast.IsSupported ? caps.Contrast.CurrentValue : 50,
            Saturation: caps.Saturation.IsSupported ? caps.Saturation.CurrentValue : 50,
            Sharpness: caps.Sharpness.IsSupported ? caps.Sharpness.CurrentValue : 50,
            Gamma: caps.Gamma.IsSupported ? caps.Gamma.CurrentValue : 400,
            Hue: caps.Hue.IsSupported ? caps.Hue.CurrentValue : 0,
            Gain: caps.Gain.IsSupported ? caps.Gain.CurrentValue : 0,
            BacklightCompensation: caps.BacklightCompensation.IsSupported ? caps.BacklightCompensation.CurrentValue : 0,
            OptimizeBrightnessHdr: caps.CurrentAnkerOptimizeBrightness,
            AutoWhiteBalance: !caps.WhiteBalance.IsSupported || caps.WhiteBalance.IsAuto,
            ManualWhiteBalanceKelvin: caps.WhiteBalance.IsSupported ? caps.WhiteBalance.CurrentValue : 4500,
            AutoFocus: caps.Focus.IsSupported && caps.Focus.IsAuto,
            ManualFocusValue: caps.Focus.IsSupported ? caps.Focus.CurrentValue : 380,
            LockFocusGuardian: !caps.Focus.IsAuto,
            AutoExposure: !caps.Exposure.IsSupported || caps.Exposure.IsAuto,
            ManualExposureValue: caps.Exposure.IsSupported ? caps.Exposure.CurrentValue : -6,
            HardwareZoom: caps.Zoom.IsSupported ? caps.Zoom.CurrentValue : 100,
            HardwarePan: caps.Pan.IsSupported ? caps.Pan.CurrentValue : 0,
            HardwareTilt: caps.Tilt.IsSupported ? caps.Tilt.CurrentValue : 0,
            HardwareHorizontalFlip: caps.CurrentAnkerHorizontalFlip,
            MicPickupMode: caps.CurrentMicPickup,
            IspSettings: CameraIspSettings.Default);
    }

    /// <summary>
    /// Applies <c>IsStartupDefault</c> camera profiles into <paramref name="state"/> (pure in-memory transform for unit tests &amp; boot).
    /// </summary>
    public static (SavedCameraStudioState UpdatedState, List<(CameraDeviceInfo Camera, SavedCameraProfile Profile)> ToApply) ResolveBootStartupProfiles(
        SavedCameraStudioState state,
        IReadOnlyList<CameraDeviceInfo> connectedCameras)
    {
        var normalized = state.Normalize();
        var lastStates = normalized.SafeLastStates.ToList();
        var toApply = new List<(CameraDeviceInfo, SavedCameraProfile)>();

        foreach (var cam in connectedCameras.Where(c => !c.IsVirtualCamera && !c.IsCdcRecoveryBootloader))
        {
            var bootPreset = normalized.SafePresets.FirstOrDefault(p => p.IsStartupDefault && p.BelongsToCamera(cam));
            if (bootPreset is null) continue;

            lastStates.RemoveAll(s => s.BelongsToCamera(cam));
            var appliedSnap = bootPreset with
            {
                DeviceMatchKey = cam.DeviceId,
                DeviceName = cam.FriendlyName,
                SerialNumber = cam.SerialNumber ?? bootPreset.SerialNumber
            };
            lastStates.Add(appliedSnap);
            toApply.Add((cam, appliedSnap));
        }

        return (normalized with { LastActiveDeviceStates = lastStates }, toApply);
    }

    public static (int AppliedCount, string Message) ApplyStartupCameraProfilesOnBoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (0, "Camera startup check skipped.");
        }

        try
        {
            var state = LoadState();
            bool hasAnyStartupPreset = state.SafePresets.Any(p => p.IsStartupDefault);
            bool hasAnyBootOverride = state.SafeVirtualOverrides.Any(o => o.EnforceOnWindowsBoot);
            bool needsFocusGuardian = state.EnableFocusLockGuardianDaemon &&
                                      (state.SafeLastStates.Any(s => !s.AutoFocus && s.LockFocusGuardian) ||
                                       state.SafePresets.Any(p => p.IsStartupDefault && !p.AutoFocus && p.LockFocusGuardian) ||
                                       state.SafeVirtualOverrides.Any(o => o.EnforceOnEveryAppStreamOpen));

            if (!hasAnyStartupPreset && !hasAnyBootOverride && !needsFocusGuardian)
            {
                return (0, "No startup camera profiles configured.");
            }

            var cameras = CameraDirectShowInterop.EnumerateVideoCaptureDevices();
            var (updatedState, toApply) = ResolveBootStartupProfiles(state, cameras);

            int applied = 0;
            foreach (var (cam, profile) in toApply)
            {
                ApplyHardwareProfileToCamera(cam, profile);
                applied++;
            }

            foreach (var cam in cameras.Where(c => !c.IsVirtualCamera && !c.IsCdcRecoveryBootloader))
            {
                foreach (var ov in updatedState.SafeVirtualOverrides.Where(o => o.EnforceOnWindowsBoot))
                {
                    if (CameraFirmwareAndGuardianService.VirtualOverrideMatchesCamera(ov, cam))
                    {
                        CameraFirmwareAndGuardianService.ApplyVirtualFirmwareOverrideToHardware(cam, ov);
                        applied++;
                    }
                }
            }

            if (toApply.Count > 0)
            {
                SaveState(updatedState);
            }

            if (needsFocusGuardian)
            {
                CameraFirmwareAndGuardianService.EnsureGuardianRunning();
            }

            if (applied > 0)
            {
                var msg = $"Applied Windows Startup Default camera profile(s) ({applied} camera update(s), Anti-Hunt Focus Guardian={(needsFocusGuardian ? "Active" : "Standby")}).";
                LiveTerminalBus.Success(msg);
                return (applied, msg);
            }

            return (0, "Camera Focus-Lock Guardian initialized.");
        }
        catch (Exception ex)
        {
            var warn = $"Startup camera profile note: {ex.Message}";
            LiveTerminalBus.Warn(warn);
            return (0, warn);
        }
    }

    // =========================================================================
    // 1-Click AnkerWork Profile Importer (%APPDATA%\AnkerWork\datainfo_*.ini)
    // =========================================================================

    public static string? FindInstalledAnkerWorkIniPath(string? productCode = null)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var ankerDir = Path.Combine(roaming, "AnkerWork");
        if (!Directory.Exists(ankerDir)) return null;

        if (!string.IsNullOrWhiteSpace(productCode))
        {
            var codeToken = productCode.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "A3369";
            var exact = Path.Combine(ankerDir, $"datainfo_{codeToken}.ini");
            if (File.Exists(exact)) return exact;
        }

        var c200 = Path.Combine(ankerDir, "datainfo_A3369.ini");
        if (File.Exists(c200)) return c200;

        return Directory.EnumerateFiles(ankerDir, "datainfo_*.ini").FirstOrDefault();
    }

    public static SavedCameraProfile? TryParseAnkerWorkIni(string iniFilePath, CameraDeviceInfo targetCamera)
    {
        if (!File.Exists(iniFilePath)) return null;
        var lines = File.ReadAllLines(iniFilePath, Encoding.UTF8);

        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string currentSec = "";

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSec = line[1..^1].Trim();
                if (!sections.ContainsKey(currentSec))
                {
                    sections[currentSec] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq > 0 && sections.TryGetValue(currentSec, out var dict))
            {
                dict[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }

        Dictionary<string, string>? chosen = null;
        if (!string.IsNullOrWhiteSpace(targetCamera.SerialNumber) &&
            sections.TryGetValue($"{targetCamera.SerialNumber}_config", out var bySn))
        {
            chosen = bySn;
        }
        chosen ??= sections.FirstOrDefault(kv => kv.Key.EndsWith("_config", StringComparison.OrdinalIgnoreCase)).Value
                   ?? (sections.TryGetValue("config", out var fallback) ? fallback : null);

        if (chosen is null || chosen.Count == 0) return null;

        int ReadInt(string key, int defVal) =>
            chosen.TryGetValue(key, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : defVal;

        int resH = ReadInt("resolutionH", 1440);
        var tier = resH switch
        {
            >= 2160 => CameraResolutionTier.P2160_4K,
            >= 1440 => CameraResolutionTier.P1440_2K,
            >= 1080 => CameraResolutionTier.P1080,
            >= 720 => CameraResolutionTier.P720,
            _ => CameraResolutionTier.P360
        };

        int fov = ReadInt("fovValue", 95);
        if (fov is not (65 or 78 or 95)) fov = 95;

        bool autoFocus = ReadInt("autoFocus", 0) != 0;
        int focusVal = ReadInt("focusValue", 495);

        return new SavedCameraProfile(
            Id: Guid.NewGuid().ToString("N"),
            ProfileName: "Imported AnkerWork Setup",
            DeviceMatchKey: targetCamera.DeviceId,
            DeviceName: targetCamera.FriendlyName,
            SerialNumber: targetCamera.SerialNumber,
            PreferredResolution: tier,
            FovDegrees: fov,
            AntiFlicker: CameraAntiFlickerMode.Hz60,
            Brightness: ReadInt("brightness", 50),
            Contrast: ReadInt("contrast", 50),
            Saturation: ReadInt("saturation", 50),
            Sharpness: ReadInt("sharpness", 50),
            OptimizeBrightnessHdr: ReadInt("brighteningMode", 0) != 0,
            AutoWhiteBalance: ReadInt("autoWhiteBalance", 1) != 0,
            ManualWhiteBalanceKelvin: ReadInt("whiteBalance", 4500),
            AutoFocus: autoFocus,
            ManualFocusValue: focusVal,
            LockFocusGuardian: !autoFocus,
            HardwareZoom: ReadInt("zoom", 100),
            HardwarePan: ReadInt("pan", 0),
            HardwareTilt: ReadInt("tilt", 0),
            HardwareHorizontalFlip: ReadInt("horiFilp", 0) != 0,
            MicPickupMode: AnkerMicPickupMode.Directional90,
            IspSettings: CameraIspSettings.Default);
    }
}
