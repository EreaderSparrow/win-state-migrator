using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// 1. Event-Driven Anti-Hunt Focus-Lock &amp; Hardware Profile Guardian:
///    Watches Windows Webcam ConsentStore (<c>LastUsedTimeStop == 0</c>) via zero-CPU <c>RegNotifyChangeKeyValue</c>
///    plus Windows Sleep/Resume events, defeating Anker C200 stream-init focus jumps and Zoom/Teams/Discord auto-focus resets.
/// 2. Universal Camera Firmware Forensics Analyzer (SHA-256, MD5, CRC-32, Shannon Entropy, ASCII tag scanner, sanity checks).
/// 3. AI-Authorable Virtual Firmware Override Engine (<c>.waom-camfw.json</c>) for safe register/XU overrides on ANY UVC webcam.
/// 4. Verified Native Anker <c>08 EE</c> / <c>09 FF</c> USB-CDC (<c>9600 8N1</c>) Bootloader Flasher &amp; Recovery Unbricker.
/// </summary>
public static class CameraFirmwareAndGuardianService
{
    public const int AnkerCdcChunkPayloadBytes = 498; // 0x01F2 verified from AWDevice.dll @ 0x1007A540
    private const string WebcamConsentRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private static readonly HashSet<string> AnkerCdcSupportedPids = new(StringComparer.OrdinalIgnoreCase)
    {
        "3361", // C300
        "3362", // C302
        "3367", // C310
        "3368", // C202
        "3369", // PowerConf C200
        "3383"  // PowerConf B600
    };

    private static readonly object GuardianLock = new();
    private static CancellationTokenSource? _guardianCts;
    private static bool _powerEventHooked;
    private static volatile bool _suppressGuardianDuringManualCalibration;

    public static bool IsGuardianRunning
    {
        get
        {
            lock (GuardianLock)
            {
                return _guardianCts is not null;
            }
        }
    }

    public static void SetManualCalibrationSuppression(bool suppress) =>
        _suppressGuardianDuringManualCalibration = suppress;

    // =========================================================================
    // 1. Event-Driven Focus-Lock & Stream-Start Guardian (0% Idle CPU)
    // =========================================================================

    public static void EnsureGuardianRunning()
    {
        if (!OperatingSystem.IsWindows()) return;

        lock (GuardianLock)
        {
            if (!_powerEventHooked)
            {
                try
                {
                    SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
                    _powerEventHooked = true;
                }
                catch { }
            }

            if (_guardianCts is not null) return;
            var cts = new CancellationTokenSource();
            _guardianCts = cts;
            _ = Task.Run(() => RunWebcamStreamStartGuardianLoopAsync(cts.Token), cts.Token);
        }
    }

    public static void StopGuardian()
    {
        lock (GuardianLock)
        {
            if (_powerEventHooked)
            {
                try { SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged; } catch { }
                _powerEventHooked = false;
            }

            if (_guardianCts is null) return;
            try { _guardianCts.Cancel(); } catch { }
            try { _guardianCts.Dispose(); } catch { }
            _guardianCts = null;
        }
    }

    private static void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;

        _ = Task.Run(async () =>
        {
            try
            {
                // Allow USB composite camera to finish S3/S4 re-enumeration
                await Task.Delay(2200).ConfigureAwait(false);
                EnforceLockedProfilesAndVirtualFirmwarePass();
            }
            catch { }
        });
    }

    private static async Task RunWebcamStreamStartGuardianLoopAsync(CancellationToken ct)
    {
        if (RegOpenKeyExW(HKEY_CURRENT_USER, WebcamConsentRegPath, 0, KEY_NOTIFY | KEY_READ, out nint hKey) != 0 || hKey == nint.Zero)
        {
            return;
        }

        using var regEvent = new AutoResetEvent(false);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int rc = RegNotifyChangeKeyValue(
                    hKey,
                    bWatchSubtree: true,
                    dwNotifyFilter: REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET,
                    hEvent: regEvent.SafeWaitHandle.DangerousGetHandle(),
                    fAsynchronous: true);

                if (rc != 0) break;

                int signaled = WaitHandle.WaitAny([regEvent, ct.WaitHandle]);
                if (signaled != 0 || ct.IsCancellationRequested) break;

                if (!IsAnyApplicationCurrentlyStreamingWebcam())
                {
                    continue;
                }

                // A desktop or Store app just opened a webcam stream!
                // Defeat Anker C200 firmware stream-init focus jump (+250ms, +900ms, +2200ms)
                int[] settleDelaysMs = [250, 650, 1300];
                foreach (int delay in settleDelaysMs)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    if (!_suppressGuardianDuringManualCalibration)
                    {
                        EnforceLockedProfilesAndVirtualFirmwarePass(onlyFocusAndStreamOverrides: true);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    public static bool IsAnyApplicationCurrentlyStreamingWebcam()
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(WebcamConsentRegPath, writable: false);
            if (root is null) return false;

            return HasActiveStreamUnderConsentKey(root);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasActiveStreamUnderConsentKey(RegistryKey parent)
    {
        foreach (var subName in parent.GetSubKeyNames())
        {
            try
            {
                using var sub = parent.OpenSubKey(subName, writable: false);
                if (sub is null) continue;

                var startVal = sub.GetValue("LastUsedTimeStart");
                var stopVal = sub.GetValue("LastUsedTimeStop");
                if (startVal is long startTicks && startTicks > 0 &&
                    stopVal is long stopTicks && stopTicks == 0)
                {
                    return true;
                }

                if (subName.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase) &&
                    HasActiveStreamUnderConsentKey(sub))
                {
                    return true;
                }
            }
            catch { }
        }

        return false;
    }

    public static int EnforceLockedProfilesAndVirtualFirmwarePass(bool onlyFocusAndStreamOverrides = false)
    {
        if (!OperatingSystem.IsWindows()) return 0;

        int enforcedCount = 0;
        try
        {
            var state = CameraStudioService.LoadState();
            if (!state.EnableFocusLockGuardianDaemon && onlyFocusAndStreamOverrides)
            {
                return 0;
            }

            var devices = CameraDirectShowInterop.EnumerateVideoCaptureDevices();
            foreach (var cam in devices.Where(d => !d.IsVirtualCamera && !d.IsCdcRecoveryBootloader))
            {
                // 1. Check active profile / boot default with LockFocusGuardian
                var profile = state.SafeLastStates.FirstOrDefault(p => p.BelongsToCamera(cam))
                              ?? state.SafePresets.FirstOrDefault(p => p.IsStartupDefault && p.BelongsToCamera(cam));

                if (profile is not null)
                {
                    if (!onlyFocusAndStreamOverrides)
                    {
                        CameraStudioService.ApplyHardwareProfileToCamera(cam, profile);
                        enforcedCount++;
                    }
                    else if (!profile.AutoFocus && profile.LockFocusGuardian)
                    {
                        var (readOk, curVal, curIsAuto) = CameraDirectShowInterop.TryReadCameraControlProperty(
                            cam,
                            CameraDirectShowInterop.CamCtrlFocus);

                        if (!readOk || curIsAuto || curVal != profile.ManualFocusValue)
                        {
                            if (CameraDirectShowInterop.SetCameraControlProperty(
                                    cam,
                                    CameraDirectShowInterop.CamCtrlFocus,
                                    profile.ManualFocusValue,
                                    autoMode: false))
                            {
                                enforcedCount++;
                            }
                        }
                    }
                }

                // 2. Apply any matching Virtual Firmware Override packages (.waom-camfw.json)
                foreach (var ov in state.SafeVirtualOverrides)
                {
                    if (onlyFocusAndStreamOverrides && !ov.EnforceOnEveryAppStreamOpen) continue;
                    if (!VirtualOverrideMatchesCamera(ov, cam)) continue;

                    ApplyVirtualFirmwareOverrideToHardware(cam, ov);
                    enforcedCount++;
                }
            }
        }
        catch { }

        return enforcedCount;
    }

    // =========================================================================
    // 2. Universal AI / Custom Virtual Firmware Override Engine (.waom-camfw.json)
    // =========================================================================

    public static bool VirtualOverrideMatchesCamera(VirtualFirmwareOverridePackage pkg, CameraDeviceInfo cam)
    {
        if (!string.IsNullOrWhiteSpace(pkg.TargetUsbVid) &&
            !string.Equals(pkg.TargetUsbVid, cam.UsbVid, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pkg.TargetUsbPid) &&
            !string.Equals(pkg.TargetUsbPid, cam.UsbPid, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pkg.TargetCameraNameContains) &&
            !cam.FriendlyName.Contains(pkg.TargetCameraNameContains, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(pkg.TargetUsbVid) ||
               !string.IsNullOrWhiteSpace(pkg.TargetUsbPid) ||
               !string.IsNullOrWhiteSpace(pkg.TargetCameraNameContains);
    }

    public static VirtualFirmwareOverridePackage CreateAiReadyOverrideTemplate(
        CameraDeviceInfo camera,
        SavedCameraProfile currentProfile)
    {
        var sampleXu = new List<RawXuRegisterOverride>();
        if (camera.IsAnkerWebcam)
        {
            sampleXu.Add(new RawXuRegisterOverride(
                ControlSelector: 0x12,
                PayloadHex: ((byte)currentProfile.AntiFlicker).ToString("X2"),
                Note: "Anker XU CS=0x12 Anti-Flicker (00=Off, 32=50Hz, 3C=60Hz)"));
            sampleXu.Add(new RawXuRegisterOverride(
                ControlSelector: 0x11,
                PayloadHex: currentProfile.HardwareHorizontalFlip ? "01" : "00",
                Note: "Anker XU CS=0x11 Hardware ISP Horizontal Mirror (00=Normal, 01=Mirrored)"));
        }

        return new VirtualFirmwareOverridePackage(
            SchemaVersion: "1.0",
            PackageName: $"{camera.FriendlyName} — Permanent Anti-Hunt AF & Studio ISP Override",
            Author: Environment.UserName,
            Description: "AI/User-editable Virtual Firmware Behavior Override for WAOM. Enforces locked manual focus, white balance, FOV, and UVC/Extension-Unit registers at Windows boot and every time any app opens the camera — zero flash brick risk.",
            TargetUsbVid: camera.UsbVid,
            TargetUsbPid: camera.UsbPid,
            TargetCameraNameContains: string.IsNullOrWhiteSpace(camera.UsbVid) ? camera.FriendlyName : null,
            EnforceOnWindowsBoot: true,
            EnforceOnEveryAppStreamOpen: true,
            ForceManualFocusLock: !currentProfile.AutoFocus,
            LockedFocusValue: currentProfile.ManualFocusValue,
            ForceAutoWhiteBalance: currentProfile.AutoWhiteBalance,
            LockedWhiteBalanceKelvin: currentProfile.ManualWhiteBalanceKelvin,
            ForceAutoExposure: currentProfile.AutoExposure,
            LockedExposureEv: currentProfile.ManualExposureValue,
            Brightness: currentProfile.Brightness,
            Contrast: currentProfile.Contrast,
            Saturation: currentProfile.Saturation,
            Sharpness: currentProfile.Sharpness,
            Gamma: currentProfile.Gamma,
            AnkerFovDegrees: camera.IsAnkerWebcam ? currentProfile.FovDegrees : null,
            AntiFlicker: currentProfile.AntiFlicker,
            HardwareHorizontalFlip: camera.IsAnkerWebcam ? currentProfile.HardwareHorizontalFlip : null,
            OptimizeBrightnessHdr: camera.IsAnkerWebcam ? currentProfile.OptimizeBrightnessHdr : null,
            AnkerMicPickup: camera.IsAnkerWebcam ? currentProfile.MicPickupMode : null,
            CustomXuWrites: sampleXu);
    }

    public static void SaveVirtualOverrideToFile(VirtualFirmwareOverridePackage pkg, string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(filePath, JsonSerializer.Serialize(pkg, BackupManifest.JsonOptions), Encoding.UTF8);
    }

    public static VirtualFirmwareOverridePackage LoadVirtualOverrideFromFile(string filePath)
    {
        var json = File.ReadAllText(filePath, Encoding.UTF8);
        return JsonSerializer.Deserialize<VirtualFirmwareOverridePackage>(json, BackupManifest.JsonOptions)
               ?? throw new InvalidDataException("Invalid .waom-camfw.json Virtual Firmware Override file.");
    }

    public static void ApplyVirtualFirmwareOverrideToHardware(CameraDeviceInfo cam, VirtualFirmwareOverridePackage ov)
    {
        if (ov.ForceManualFocusLock && ov.LockedFocusValue.HasValue)
        {
            CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlFocus, ov.LockedFocusValue.Value, autoMode: false);
        }

        if (ov.ForceAutoWhiteBalance.HasValue)
        {
            CameraDirectShowInterop.SetVideoProcAmpProperty(
                cam,
                CameraDirectShowInterop.ProcAmpWhiteBalance,
                ov.LockedWhiteBalanceKelvin ?? 4500,
                autoMode: ov.ForceAutoWhiteBalance.Value);
        }

        if (ov.ForceAutoExposure.HasValue)
        {
            CameraDirectShowInterop.SetCameraControlProperty(
                cam,
                CameraDirectShowInterop.CamCtrlExposure,
                ov.LockedExposureEv ?? -6,
                autoMode: ov.ForceAutoExposure.Value);
        }

        if (ov.Brightness.HasValue) CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpBrightness, ov.Brightness.Value);
        if (ov.Contrast.HasValue) CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpContrast, ov.Contrast.Value);
        if (ov.Saturation.HasValue) CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpSaturation, ov.Saturation.Value);
        if (ov.Sharpness.HasValue) CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpSharpness, ov.Sharpness.Value);
        if (ov.Gamma.HasValue) CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpGamma, ov.Gamma.Value);
        if (ov.AntiFlicker.HasValue) CameraDirectShowInterop.SetAntiFlicker(cam, ov.AntiFlicker.Value);

        if (cam.IsAnkerWebcam)
        {
            if (ov.AnkerFovDegrees.HasValue) CameraDirectShowInterop.SetAnkerFovDegrees(cam, ov.AnkerFovDegrees.Value);
            if (ov.HardwareHorizontalFlip.HasValue) CameraDirectShowInterop.SetAnkerHorizontalFlip(cam, ov.HardwareHorizontalFlip.Value);
            if (ov.OptimizeBrightnessHdr.HasValue) CameraDirectShowInterop.SetAnkerOptimizeBrightnessHdr(cam, ov.OptimizeBrightnessHdr.Value);
            if (ov.AnkerMicPickup.HasValue) CameraDirectShowInterop.SetAnkerDirectionalMicPickup(cam, ov.AnkerMicPickup.Value);
        }

        if (ov.CustomXuWrites is { Count: > 0 })
        {
            foreach (var rawWrite in ov.CustomXuWrites)
            {
                if (rawWrite.ControlSelector <= 0 || string.IsNullOrWhiteSpace(rawWrite.PayloadHex)) continue;
                if (TryParseHexPayload(rawWrite.PayloadHex, out byte[] bytes) && bytes.Length > 0)
                {
                    CameraDirectShowInterop.WriteRawExtensionUnitPayload(cam, (uint)rawWrite.ControlSelector, bytes);
                }
            }
        }
    }

    private static bool TryParseHexPayload(string hex, out byte[] bytes)
    {
        var cleaned = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (Uri.IsHexDigit(c)) cleaned.Append(c);
        }

        if (cleaned.Length == 0 || (cleaned.Length % 2) != 0)
        {
            bytes = [];
            return false;
        }

        bytes = Convert.FromHexString(cleaned.ToString());
        return true;
    }

    // =========================================================================
    // 3. Universal Firmware Binary Forensics & Pre-Flash Safety Analyzer
    // =========================================================================

    public static FirmwareBinaryAnalysisReport AnalyzeFirmwareBinary(string filePath, CameraDeviceInfo? targetDevice = null)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("Firmware binary file not found.", filePath);
        }

        byte[] data = File.ReadAllBytes(filePath);
        string sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        string md5 = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
        string crc32 = ComputeCrc32(data).ToString("x8", CultureInfo.InvariantCulture);

        int cdcFrames = data.Length == 0 ? 0 : (int)((data.Length + AnkerCdcChunkPayloadBytes - 1) / AnkerCdcChunkPayloadBytes);
        double entropy = ComputeShannonEntropy(data);
        string entropyClass = entropy switch
        {
            >= 7.72 => "High Entropy (Encrypted / Compressed Firmware Payload)",
            >= 5.10 => "Medium-High Entropy (Raw Compiled ARM / MCU Machine Code)",
            >= 2.50 => "Low-Medium Entropy (Structured Config / Uncompressed Tables)",
            _ => "Very Low Entropy (Sparse / Padding / Text)"
        };

        var tags = ScanPrintableFirmwareTags(data);
        var notes = new List<string>();
        bool sanityOk = true;

        var ext = fi.Extension.ToLowerInvariant();
        if (ext is ".json")
        {
            sanityOk = false;
            notes.Add("This is a JSON file — use 'Import Virtual Firmware Override (.waom-camfw.json)' instead of hardware binary flash.");
        }

        if (data.Length < 32 * 1024)
        {
            sanityOk = false;
            notes.Add($"Binary size ({data.Length:N0} B) is under 32 KB — too small to be a complete UVC ISP/SoC firmware image.");
        }
        else if (data.Length > 16 * 1024 * 1024)
        {
            sanityOk = false;
            notes.Add($"Binary size ({data.Length:N0} B) exceeds 16 MB UVC SPI-NOR flash ceiling.");
        }
        else
        {
            notes.Add($"Size ({data.Length:N0} B / {data.Length / 1024.0:F1} KB) fits standard SPI-NOR camera flash boundaries ({cdcFrames:N0} × 498-byte CDC frames).");
        }

        bool matchesAnkerCdc = false;
        if (targetDevice is not null)
        {
            if (string.Equals(targetDevice.UsbVid, "291A", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(targetDevice.UsbPid) &&
                AnkerCdcSupportedPids.Contains(targetDevice.UsbPid))
            {
                if (ext == ".pkg")
                {
                    sanityOk = false;
                    notes.Add($"Target {targetDevice.FriendlyName} (PID {targetDevice.UsbPid}) uses raw .bin/.fw CDC transfer, NOT BR300 .pkg format.");
                }
                else
                {
                    matchesAnkerCdc = true;
                    notes.Add($"Target {targetDevice.FriendlyName} (291A:{targetDevice.UsbPid}) supports WAOM's native '08 EE' 9600-8N1 USB-CDC bootloader protocol (bootloader verifies package integrity via RX 0x00010704 before flash commit).");
                }
            }
            else
            {
                notes.Add($"Target '{targetDevice.FriendlyName}' is not an Anker 08-EE CDC webcam — direct hardware flashing is locked for safety; use Virtual Firmware Overrides (.waom-camfw.json) to customize its behavior safely!");
            }
        }

        notes.Add("Tip: If your goal is permanently fixing Anker C200 autofocus hunting without modifying SPI flash, enable '🔒 Lock Focus Permanently (Anti-Hunt Guardian)' or apply a Virtual Firmware Override — 0% hardware flash risk!");

        string verdict = !sanityOk
            ? "Pre-Flash Gate: Blocked by Size/Format Safety Check"
            : matchesAnkerCdc
                ? $"Valid Binary Size & Framing • Anker CDC Protocol Compatible ({cdcFrames:N0} frames)"
                : "Forensics Complete • Use Virtual Override for Non-CDC Devices";

        return new FirmwareBinaryAnalysisReport(
            FilePath: filePath,
            FileName: fi.Name,
            FileSizeBytes: data.Length,
            Sha256Hex: sha256,
            Md5Hex: md5,
            Crc32Hex: crc32,
            AnkerCdcFrameCount498: cdcFrames,
            ShannonEntropyBitsPerByte: Math.Round(entropy, 3),
            EntropyClassification: entropyClass,
            DetectedStringsAndTags: tags,
            MatchesAnkerCdcProtocol: matchesAnkerCdc && sanityOk,
            PassedPreFlashSanityChecks: sanityOk,
            VerdictSummary: verdict,
            SafetyNotes: notes);
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return ~crc;
    }

    public static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0.0;
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data) counts[b]++;

        double entropy = 0.0;
        double len = data.Length;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    private static List<string> ScanPrintableFirmwareTags(ReadOnlySpan<byte> data)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();

        string[] interestingKeywords =
        [
            "Anker", "A3369", "A3368", "A3361", "A3367", "A3383", "C200", "C300", "PowerConf",
            "Ver", "FW", "UVC", "Sonix", "Realtek", "Novatek", "Ambarella", "RTOS", "Boot", "ISP"
        ];

        for (int i = 0; i < data.Length && found.Count < 18; i++)
        {
            byte b = data[i];
            if (b >= 0x20 && b <= 0x7E)
            {
                sb.Append((char)b);
            }
            else
            {
                if (sb.Length is >= 5 and <= 64)
                {
                    var candidate = sb.ToString().Trim();
                    if (interestingKeywords.Any(k => candidate.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
                        seen.Add(candidate))
                    {
                        found.Add(candidate);
                    }
                }
                sb.Clear();
            }
        }

        return found;
    }

    // =========================================================================
    // 4. Verified Anker 08-EE / 09-FF USB-CDC Bootloader Framing & Flasher
    // =========================================================================

    /// <summary>
    /// Builds the exact 26-byte <c>EnterUpdate</c> packet verified in <c>AWDevice.dll</c> @ <c>0x10079630</c>.
    /// </summary>
    public static byte[] BuildAnkerCdcEnterUpdatePacket(uint fileSizeBytes, uint totalFrames)
    {
        var pkt = new byte[26];
        pkt[0] = 0x08;
        pkt[1] = 0xEE;
        pkt[2] = 0x00;
        pkt[3] = 0x00;
        pkt[4] = 0x00;
        pkt[5] = 0x07;
        pkt[6] = 0x01; // Command: Enter/Init CDC Update
        pkt[7] = 0x1A; // Length = 26
        pkt[8] = 0x00;
        pkt[9] = 0x00;
        pkt[10] = 0x05;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(11, 2), AnkerCdcChunkPayloadBytes); // F2 01 (498)
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(13, 4), fileSizeBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(17, 4), totalFrames);
        pkt[21] = 0x00;
        pkt[22] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(23, 2), 2000); // D0 07 (2000 ms timeout)
        pkt[25] = ComputeSum8Checksum(pkt.AsSpan(0, 25));
        return pkt;
    }

    /// <summary>
    /// Builds the exact <c>payloadLen + 14</c> byte <c>Data</c> packet verified in <c>AWDevice.dll</c> @ <c>0x1007B180</c>.
    /// </summary>
    public static byte[] BuildAnkerCdcDataChunkPacket(uint frameIndex, ReadOnlySpan<byte> firmwareSlice)
    {
        if (firmwareSlice.IsEmpty || firmwareSlice.Length > AnkerCdcChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(firmwareSlice), $"CDC payload slice must be 1..{AnkerCdcChunkPayloadBytes} bytes.");
        }

        int totalLen = firmwareSlice.Length + 14;
        var pkt = new byte[totalLen];
        pkt[0] = 0x08;
        pkt[1] = 0xEE;
        pkt[2] = 0x00;
        pkt[3] = 0x00;
        pkt[4] = 0x00;
        pkt[5] = 0x07;
        pkt[6] = 0x03; // Command: Firmware Data Chunk
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(7, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(9, 4), frameIndex);
        firmwareSlice.CopyTo(pkt.AsSpan(13, firmwareSlice.Length));
        pkt[totalLen - 1] = ComputeSum8Checksum(pkt.AsSpan(0, totalLen - 1));
        return pkt;
    }

    /// <summary>
    /// Parses &amp; validates a <c>09 FF 00</c> response frame from the Anker CDC bootloader (<c>AWDevice.dll</c> @ <c>0x1007A8D0</c>).
    /// </summary>
    public static bool TryParseAnkerCdcResponseFrame(
        ReadOnlySpan<byte> buffer,
        out uint commandBigEndian,
        out byte[] payloadBody,
        out int consumedBytes)
    {
        commandBigEndian = 0;
        payloadBody = [];
        consumedBytes = 0;

        for (int offset = 0; offset <= buffer.Length - 10; offset++)
        {
            if (buffer[offset] != 0x09 || buffer[offset + 1] != 0xFF || buffer[offset + 2] != 0x00)
            {
                continue;
            }

            ushort frameLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 7, 2));
            if (frameLen < 10 || frameLen > 540)
            {
                continue;
            }

            if (offset + frameLen > buffer.Length)
            {
                // Incomplete frame — wait for more serial bytes
                consumedBytes = offset;
                return false;
            }

            byte expectedSum = ComputeSum8Checksum(buffer.Slice(offset, frameLen - 1));
            if (buffer[offset + frameLen - 1] != expectedSum)
            {
                continue;
            }

            commandBigEndian = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(offset + 3, 4));
            int bodyLen = frameLen - 10;
            payloadBody = bodyLen > 0 ? buffer.Slice(offset + 9, bodyLen).ToArray() : [];
            consumedBytes = offset + frameLen;
            return true;
        }

        return false;
    }

    public static byte ComputeSum8Checksum(ReadOnlySpan<byte> bytes)
    {
        byte sum = 0;
        foreach (byte b in bytes)
        {
            unchecked { sum += b; }
        }
        return sum;
    }

    public static (bool Ok, string Summary) SimulateDryRunCdcPacketPlan(string firmwareFilePath)
    {
        byte[] data = File.ReadAllBytes(firmwareFilePath);
        if (data.Length == 0) return (false, "Firmware file is empty.");

        uint totalFrames = (uint)((data.Length + AnkerCdcChunkPayloadBytes - 1) / AnkerCdcChunkPayloadBytes);
        byte[] enterPkt = BuildAnkerCdcEnterUpdatePacket((uint)data.Length, totalFrames);

        long totalWireBytes = enterPkt.Length;
        byte rollingXor = enterPkt[^1];

        for (uint frame = 0; frame < totalFrames; frame++)
        {
            int offset = (int)(frame * AnkerCdcChunkPayloadBytes);
            int sliceLen = Math.Min(AnkerCdcChunkPayloadBytes, data.Length - offset);
            byte[] chunkPkt = BuildAnkerCdcDataChunkPacket(frame, data.AsSpan(offset, sliceLen));
            totalWireBytes += chunkPkt.Length;
            rollingXor ^= chunkPkt[^1];
        }

        return (true,
            $"Dry-Run Protocol Check PASSED: Built 26B EnterUpdate (checksum 0x{enterPkt[^1]:X2}) + {totalFrames:N0} checksummed 08-EE data frames ({totalWireBytes:N0} wire bytes, rolling digest 0x{rollingXor:X2}). Zero hardware writes sent.");
    }

    /// <summary>
    /// Discovers any Anker webcam currently enumerated in USB-CDC Serial Bootloader Recovery mode (<c>VID_291A</c> COM port).
    /// </summary>
    public static List<(string ComPort, string UsbPid, string FriendlyModel)> DiscoverAnkerCdcRecoveryComPorts()
    {
        var found = new List<(string ComPort, string UsbPid, string FriendlyModel)>();
        if (!OperatingSystem.IsWindows()) return found;

        try
        {
            var activeComPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var serialComm = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false))
            {
                if (serialComm is not null)
                {
                    foreach (var valName in serialComm.GetValueNames())
                    {
                        if (serialComm.GetValue(valName)?.ToString() is { Length: > 0 } port)
                        {
                            activeComPorts.Add(port.Trim());
                        }
                    }
                }
            }

            if (activeComPorts.Count == 0) return found;

            using var usbEnum = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB", writable: false);
            if (usbEnum is null) return found;

            foreach (var hwKeyName in usbEnum.GetSubKeyNames())
            {
                if (!hwKeyName.StartsWith("VID_291A&PID_", StringComparison.OrdinalIgnoreCase)) continue;
                CameraDirectShowInterop.ParseVidPid(hwKeyName, out _, out string? pid);
                if (string.IsNullOrWhiteSpace(pid) || !AnkerCdcSupportedPids.Contains(pid)) continue;

                using var hwKey = usbEnum.OpenSubKey(hwKeyName, writable: false);
                if (hwKey is null) continue;

                foreach (var instName in hwKey.GetSubKeyNames())
                {
                    using var devParams = hwKey.OpenSubKey($@"{instName}\Device Parameters", writable: false);
                    var portName = devParams?.GetValue("PortName")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(portName) && activeComPorts.Contains(portName))
                    {
                        var model = CameraDirectShowInterop.ResolveAnkerProductCode(pid) ?? $"Anker Webcam ({pid})";
                        found.Add((portName, pid, model));
                    }
                }
            }
        }
        catch { }

        return found;
    }

    public static async Task<(bool Ok, string Message)> FlashAnkerCdcFirmwareAsync(
        CameraDeviceInfo targetDevice,
        string firmwareFilePath,
        IProgress<(double Percent, string Stage)>? progress = null,
        CancellationToken ct = default)
    {
        var analysis = AnalyzeFirmwareBinary(firmwareFilePath, targetDevice);
        if (!analysis.MatchesAnkerCdcProtocol || !analysis.PassedPreFlashSanityChecks)
        {
            return (false, $"Pre-flash safety gate rejected binary: {analysis.VerdictSummary}");
        }

        if (IsAnyApplicationCurrentlyStreamingWebcam())
        {
            return (false, "Blocked for safety: An application (Discord/Zoom/OBS/Browser) is actively using a webcam. Close all video calls before flashing firmware.");
        }

        byte[] fwBytes = await File.ReadAllBytesAsync(firmwareFilePath, ct).ConfigureAwait(false);
        uint totalFrames = (uint)((fwBytes.Length + AnkerCdcChunkPayloadBytes - 1) / AnkerCdcChunkPayloadBytes);

        // Critical safety lock: suppress Windows Sleep/Standby for the entire SPI firmware flash,
        // and decouple bootloader erase/program from UI CancellationToken so Cancel can never brick flash mid-write!
        return await Task.Run(async () =>
        {
            using var sleepGuard = SystemSleepGuard.Acquire();
            string? comPort = targetDevice.CdcComPortName;

            // Step 1: Enter CDC Bootloader mode if currently in normal UVC mode
            if (!targetDevice.IsCdcRecoveryBootloader)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((2, $"Sending UVC Extension Unit CS=0x0D (0x0106) bootloader switch to '{targetDevice.FriendlyName}'..."));
                LiveTerminalBus.Command($"Anker XU CS=0x0D -> 0x0106 (switching {targetDevice.FriendlyName} to USB-CDC Bootloader)");
                if (!CameraDirectShowInterop.EnterAnkerCdcBootloaderMode(targetDevice))
                {
                    return (false, "Camera refused CS=0x0D 0x0106 bootloader switch (firmware remained untouched in normal UVC mode).");
                }
            }

            // Point of no return once in bootloader: ignore external cancellation to prevent mid-flash bricking!
            // Step 2: Poll up to 20 x 1000ms for VID_291A CDC COM port enumeration
            progress?.Report((4, "Waiting for USB-CDC Bootloader COM port enumeration (DO NOT UNPLUG USB)..."));
            for (int retry = 0; retry < 20 && string.IsNullOrWhiteSpace(comPort); retry++)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                var ports = DiscoverAnkerCdcRecoveryComPorts();
                var matched = ports.FirstOrDefault(p => string.Equals(p.UsbPid, targetDevice.UsbPid, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(matched.ComPort))
                {
                    comPort = matched.ComPort;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(comPort))
            {
                return (false, "Timed out waiting for Anker USB-CDC COM port after 20 seconds.");
            }

            LiveTerminalBus.Info($"Opened Anker CDC Bootloader on {comPort} (9600 8N1).");
            nint hSerial = OpenWin32SerialPort9600(comPort);
            if (hSerial == INVALID_HANDLE_VALUE || hSerial == nint.Zero)
            {
                return (false, $"Could not open {comPort} (Win32 error {Marshal.GetLastWin32Error()}). Close AnkerWork if it is running in the background!");
            }

            try
            {
                var rxAccum = new List<byte>(1024);

                // Step 3: Send 26-byte EnterUpdate (up to 3 attempts awaiting RX 0x00010702)
                byte[] enterPkt = BuildAnkerCdcEnterUpdatePacket((uint)fwBytes.Length, totalFrames);
                bool handshakeOk = false;
                for (int attempt = 0; attempt < 3 && !handshakeOk; attempt++)
                {
                    WriteSerialBytes(hSerial, enterPkt);
                    var (gotCmd, cmd, _) = ReadNextCdcCommand(hSerial, rxAccum, timeoutMs: 2200);
                    if (gotCmd && cmd == 0x00010702)
                    {
                        handshakeOk = true;
                    }
                }

                if (!handshakeOk)
                {
                    return (false, "CDC Bootloader did not ACK EnterUpdate (0x00010702). No flash blocks were written.");
                }

                // Step 4: Stream 498-byte firmware chunks (5% .. 55%)
                int txErrorCount = 0;
                for (uint frame = 0; frame < totalFrames; frame++)
                {
                    int offset = (int)(frame * AnkerCdcChunkPayloadBytes);
                    int sliceLen = Math.Min(AnkerCdcChunkPayloadBytes, fwBytes.Length - offset);
                    byte[] dataPkt = BuildAnkerCdcDataChunkPacket(frame, fwBytes.AsSpan(offset, sliceLen));

                    bool chunkAcked = false;
                    while (!chunkAcked)
                    {
                        WriteSerialBytes(hSerial, dataPkt);
                        var (gotCmd, cmd, _) = ReadNextCdcCommand(hSerial, rxAccum, timeoutMs: 2500);
                        if (gotCmd && cmd is 0x00010702 or 0x00010703)
                        {
                            chunkAcked = true;
                        }
                        else
                        {
                            txErrorCount++;
                            if (txErrorCount > 20)
                            {
                                return (false, $"Aborted transfer after >20 CDC packet errors at frame {frame}/{totalFrames}. Keep USB plugged in and use CDC Recovery with official firmware.");
                            }
                        }
                    }

                    if ((frame % 16) == 0 || frame + 1 == totalFrames)
                    {
                        double pct = 5.0 + (50.0 * (frame + 1) / totalFrames);
                        progress?.Report((pct, $"Streaming firmware frame {frame + 1:N0} / {totalFrames:N0} (DO NOT UNPLUG)..."));
                    }
                }

                // Step 5: Wait for Bootloader Package Integrity Verification RX 0x00010704 (55% .. 75%)
                progress?.Report((58, "Camera SoC bootloader verifying firmware package signature & checksum..."));
                bool packageVerified = false;
                for (int sec = 0; sec < 79; sec++)
                {
                    var (gotCmd, cmd, body) = ReadNextCdcCommand(hSerial, rxAccum, timeoutMs: 1000);
                    if (gotCmd && cmd == 0x00010704)
                    {
                        if (body.Length > 0 && body[0] == 1)
                        {
                            packageVerified = true;
                            break;
                        }
                        return (false, "Camera SoC bootloader REJECTED firmware image (RX 0x00010704 status=0: invalid/unsigned firmware package). Existing flash was protected!");
                    }
                }

                if (!packageVerified)
                {
                    return (false, "Timed out waiting for bootloader package verification (0x00010704).");
                }

                // Step 6: Wait for Flash Commit Progress RX 0x00010705 (75% .. 95%)
                progress?.Report((75, "Bootloader committing verified firmware to SPI flash (DO NOT UNPLUG)..."));
                for (int sec = 0; sec < 99; sec++)
                {
                    var (gotCmd, cmd, body) = ReadNextCdcCommand(hSerial, rxAccum, timeoutMs: 1000);
                    if (!gotCmd) continue;

                    if (cmd == 0x00010705 && body.Length >= 1)
                    {
                        if (body[0] == 0xFF && body.Length >= 2)
                        {
                            int installPct = Math.Clamp((int)body[1], 0, 100);
                            progress?.Report((75.0 + (installPct * 0.20), $"Flashing internal memory: {installPct}%..."));
                            if (installPct >= 100) break;
                        }
                        else if (body[0] != 0xFF)
                        {
                            return (false, $"Bootloader reported flash commit error code 0x{body[0]:X2}.");
                        }
                    }
                }
            }
            finally
            {
                CloseHandle(hSerial);
            }

            // Step 7: Wait up to 30s for USB UVC re-enumeration
            progress?.Report((96, "Firmware committed! Waiting for camera to reboot into UVC mode..."));
            for (int waitSec = 0; waitSec < 30; waitSec++)
            {
                await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
                var cams = CameraDirectShowInterop.EnumerateVideoCaptureDevices();
                var rebooted = cams.FirstOrDefault(c => string.Equals(c.UsbVid, "291A", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals(c.UsbPid, targetDevice.UsbPid, StringComparison.OrdinalIgnoreCase));
                if (rebooted is not null)
                {
                    progress?.Report((100, $"Firmware flash complete! '{rebooted.FriendlyName}' online (FW v{rebooted.FirmwareVersion ?? "Updated"})."));
                    EnforceLockedProfilesAndVirtualFirmwarePass();
                    return (true, $"Successfully flashed '{rebooted.FriendlyName}' — now running FW v{rebooted.FirmwareVersion ?? "Updated"}!");
                }
            }

            return (true, "Firmware transfer finished; unplug and replug the USB camera if it has not re-enumerated yet.");
        }, ct).ConfigureAwait(false);
    }

    // =========================================================================
    // Win32 Serial COM Port & Registry Interop (Zero External Dependencies)
    // =========================================================================

    private static nint OpenWin32SerialPort9600(string comPortName)
    {
        string devicePath = comPortName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? comPortName
            : $@"\\.\{comPortName}";

        nint hFile = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE, 0, nint.Zero, OPEN_EXISTING, 0, nint.Zero);
        if (hFile == INVALID_HANDLE_VALUE || hFile == nint.Zero)
        {
            return INVALID_HANDLE_VALUE;
        }

        var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf<DCB>() };
        if (GetCommState(hFile, ref dcb))
        {
            dcb.BaudRate = 9600;
            dcb.ByteSize = 8;
            dcb.Parity = 0;   // NOPARITY
            dcb.StopBits = 0; // ONESTOPBIT
            dcb.Flags = 0x00000001; // fBinary = 1, no flow control
            SetCommState(hFile, ref dcb);
        }

        var timeouts = new COMMTIMEOUTS
        {
            ReadIntervalTimeout = 40,
            ReadTotalTimeoutMultiplier = 2,
            ReadTotalTimeoutConstant = 250,
            WriteTotalTimeoutMultiplier = 5,
            WriteTotalTimeoutConstant = 1000
        };
        SetCommTimeouts(hFile, ref timeouts);
        return hFile;
    }

    private static unsafe bool WriteSerialBytes(nint hSerial, ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            return WriteFile(hSerial, (nint)p, (uint)data.Length, out uint written, nint.Zero) && written == data.Length;
        }
    }

    private static unsafe (bool Found, uint Command, byte[] Body) ReadNextCdcCommand(nint hSerial, List<byte> accum, int timeoutMs)
    {
        Span<byte> chunk = stackalloc byte[256];
        long deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            if (accum.Count >= 10)
            {
                var span = CollectionsMarshal.AsSpan(accum);
                if (TryParseAnkerCdcResponseFrame(span, out uint cmd, out byte[] body, out int consumed))
                {
                    accum.RemoveRange(0, consumed);
                    return (true, cmd, body);
                }
                if (consumed > 0)
                {
                    accum.RemoveRange(0, consumed);
                }
            }

            fixed (byte* pChunk = chunk)
            {
                if (ReadFile(hSerial, (nint)pChunk, (uint)chunk.Length, out uint bytesRead, nint.Zero) && bytesRead > 0)
                {
                    for (int i = 0; i < bytesRead; i++) accum.Add(chunk[i]);
                }
                else
                {
                    Thread.Sleep(20);
                }
            }
        }

        return (false, 0, []);
    }

    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    private static readonly nint INVALID_HANDLE_VALUE = new(-1);

    private const uint KEY_NOTIFY = 0x0010;
    private const uint KEY_READ = 0x20019;
    private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
    private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public byte XonChar;
        public byte XoffChar;
        public byte ErrorChar;
        public byte EofChar;
        public byte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(nint hKey, [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree, uint dwNotifyFilter, nint hEvent, [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommState(nint hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommState(nint hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommTimeouts(nint hFile, ref COMMTIMEOUTS lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(nint hFile, nint lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(nint hFile, nint lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
