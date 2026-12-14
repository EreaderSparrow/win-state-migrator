using System.Text.Json.Serialization;

namespace WinStateMigrator.Core.Models;

public enum CameraResolutionTier
{
    P360,
    P720,
    P1080,
    P1440_2K,
    P2160_4K
}

public enum CameraAntiFlickerMode
{
    Off = 0,
    Hz50 = 50,
    Hz60 = 60
}

public enum AnkerMicPickupMode
{
    Omni360 = 0,
    Directional90 = 90
}

public enum CameraColorLookPreset
{
    NaturalTrueColor,
    WarmPodcastGlow,
    CrispTechStudio,
    TealAndOrangeCinema,
    MoodyNoirMono,
    CyberpunkNeon,
    HighKeyBright
}

public enum CameraMaskShape
{
    None,
    CircleFacecam,
    RoundedStreamerCard,
    Portrait9x16,
    CinemaLetterbox239
}

public enum CameraMaskOutsideMode
{
    DimmedSpotlight,
    PrivacyPixelateRoom,
    SolidBlackout,
    TransparentCutout
}

public enum CameraGreenScreenKeyMode
{
    Off,
    AiPersonNoCloth,
    ChromaColorKey
}

public enum CameraVirtualBackgroundEffect
{
    VirtualGreenScreen,
    StudioBokehBlur,
    CyberNeonStudio,
    ExecutiveDarkLounge,
    CustomImage,
    TransparentCutout
}

public sealed record CameraResolutionOption(
    CameraResolutionTier Tier,
    string Label,
    int Width,
    int Height,
    int TargetFps = 30)
{
    public string DisplayBadge => $"{Label} ({Width}×{Height})";
}

public sealed record UvcPropertyRange(
    bool IsSupported,
    int Min,
    int Max,
    int Step,
    int DefaultValue,
    bool SupportsAuto,
    bool SupportsManual,
    int CurrentValue,
    bool IsAuto)
{
    public static UvcPropertyRange Unsupported { get; } = new(false, 0, 100, 1, 0, false, false, 0, false);

    public int ClampValue(int requested)
    {
        if (!IsSupported || Max <= Min) return requested;
        int clamped = Math.Clamp(requested, Min, Max);
        if (Step > 1)
        {
            clamped = Min + (((clamped - Min) / Step) * Step);
        }
        return Math.Clamp(clamped, Min, Max);
    }
}

public sealed record CameraDeviceInfo(
    string DeviceId,
    string FriendlyName,
    string DirectShowDevicePath,
    string? MediaFoundationSymbolicLink,
    string? UsbVid,
    string? UsbPid,
    string? SerialNumber,
    string? FirmwareVersion,
    bool IsAnkerWebcam,
    string? AnkerProductCode,
    bool IsVirtualCamera,
    bool IsCdcRecoveryBootloader = false,
    string? CdcComPortName = null)
{
    public string DisplayLabel
    {
        get
        {
            if (IsCdcRecoveryBootloader)
            {
                return $"⚠ {FriendlyName} [Bootloader Recovery • {CdcComPortName ?? "CDC"}]";
            }

            if (!string.IsNullOrWhiteSpace(FirmwareVersion))
            {
                return $"{FriendlyName} (FW v{FirmwareVersion})";
            }

            return IsVirtualCamera ? $"{FriendlyName} (Virtual)" : FriendlyName;
        }
    }

    public string HardwareIdentityBadge
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(UsbVid) && !string.IsNullOrWhiteSpace(UsbPid))
            {
                parts.Add($"USB {UsbVid}:{UsbPid}");
            }
            if (!string.IsNullOrWhiteSpace(AnkerProductCode))
            {
                parts.Add(AnkerProductCode);
            }
            if (!string.IsNullOrWhiteSpace(FirmwareVersion))
            {
                parts.Add($"FW v{FirmwareVersion}");
            }
            if (!string.IsNullOrWhiteSpace(SerialNumber))
            {
                parts.Add($"SN {SerialNumber}");
            }
            return parts.Count > 0 ? string.Join(" • ", parts) : (IsVirtualCamera ? "Virtual DirectShow/MF Camera" : "Standard UVC Camera");
        }
    }
}

public sealed record CameraHardwareCapabilities(
    UvcPropertyRange Brightness,
    UvcPropertyRange Contrast,
    UvcPropertyRange Hue,
    UvcPropertyRange Saturation,
    UvcPropertyRange Sharpness,
    UvcPropertyRange Gamma,
    UvcPropertyRange WhiteBalance,
    UvcPropertyRange BacklightCompensation,
    UvcPropertyRange Gain,
    UvcPropertyRange PowerlineFrequency,
    UvcPropertyRange Pan,
    UvcPropertyRange Tilt,
    UvcPropertyRange Roll,
    UvcPropertyRange Zoom,
    UvcPropertyRange Exposure,
    UvcPropertyRange Focus,
    IReadOnlyList<CameraResolutionOption> SupportedResolutions,
    bool SupportsAnkerExtensionUnit,
    uint? AnkerXuNodeId,
    IReadOnlyList<int> SupportedFovDegrees,
    bool SupportsAnkerOptimizeBrightnessHdr,
    bool SupportsAnkerHardwareMirror,
    bool SupportsAnkerDirectionalMicPickup,
    int CurrentAnkerFovDegrees = 95,
    bool CurrentAnkerOptimizeBrightness = false,
    bool CurrentAnkerHorizontalFlip = false,
    CameraAntiFlickerMode CurrentAntiFlicker = CameraAntiFlickerMode.Hz60,
    AnkerMicPickupMode CurrentMicPickup = AnkerMicPickupMode.Omni360)
{
    public static CameraHardwareCapabilities Empty { get; } = new(
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        UvcPropertyRange.Unsupported,
        [
            new(CameraResolutionTier.P360, "360P", 640, 360),
            new(CameraResolutionTier.P720, "720P", 1280, 720),
            new(CameraResolutionTier.P1080, "1080P", 1920, 1080)
        ],
        SupportsAnkerExtensionUnit: false,
        AnkerXuNodeId: null,
        SupportedFovDegrees: [],
        SupportsAnkerOptimizeBrightnessHdr: false,
        SupportsAnkerHardwareMirror: false,
        SupportsAnkerDirectionalMicPickup: false);
}

/// <summary>
/// Real-time Software ISP color grading, digital crop-zoom, framing, shape masking, and room privacy censorship settings.
/// </summary>
public sealed record CameraIspSettings(
    CameraColorLookPreset ColorLook = CameraColorLookPreset.NaturalTrueColor,
    double TemperatureShift = 0.0,       // -100..+100 (Cool Blue <-> Warm Amber)
    double TintShift = 0.0,              // -100..+100 (Green <-> Magenta)
    double Vibrance = 0.0,               // -100..+100 (skin-safe saturation boost)
    double ExposureLift = 0.0,           // -50..+50 (shadow black-level lift/crush)
    double HighlightGain = 1.0,          // 0.50..2.00 (multiplier)
    double SoftwareGamma = 1.0,          // 0.40..2.40
    double RedChannelGain = 1.0,         // 0.50..1.50
    double GreenChannelGain = 1.0,       // 0.50..1.50
    double BlueChannelGain = 1.0,        // 0.50..1.50
    double VignetteStrength = 0.0,       // 0..100%
    double DigitalZoomFactor = 1.0,      // 1.00..4.00x smooth software crop-zoom
    double DigitalPanX = 0.0,            // -1.00..+1.00
    double DigitalPanY = 0.0,            // -1.00..+1.00
    bool SoftwareMirrorHorizontal = false,
    bool SoftwareFlipVertical = false,
    CameraMaskShape MaskShape = CameraMaskShape.None,
    CameraMaskOutsideMode MaskOutsideMode = CameraMaskOutsideMode.DimmedSpotlight,
    double MaskSizePercent = 82.0,       // 35..100%
    double MaskFeatherPercent = 18.0,    // 1..60%
    double SpotlightOutsideBrightness = 0.24, // 0.05..0.75
    int MaskPixelateBlockSize = 18,      // 8..48 px
    bool ShowMaskAccentBorder = true,
    string MaskBorderColorHex = "#3B82F6",
    bool EnablePrivacyCensorZone = false,
    bool PrivacyZoneSolidBlackout = false, // false = heavy mosaic pixelation, true = solid blackout bar
    double PrivacyZoneLeftPercent = 70.0,
    double PrivacyZoneTopPercent = 10.0,
    double PrivacyZoneWidthPercent = 25.0,
    double PrivacyZoneHeightPercent = 40.0,
    bool SplitBeforeAfterCompare = false,
    CameraGreenScreenKeyMode GreenScreenMode = CameraGreenScreenKeyMode.Off,
    CameraVirtualBackgroundEffect VirtualBackgroundEffect = CameraVirtualBackgroundEffect.VirtualGreenScreen,
    bool EcoLowResourceAi = true,
    string ChromaKeyColorHex = "#00B140",
    double GreenScreenThreshold = 42.0,
    double GreenScreenFeather = 20.0,
    double GreenScreenSpillSuppression = 55.0,
    double BackgroundBlurStrength = 65.0,
    string CustomBackgroundImagePath = "")
{
    public static CameraIspSettings Default { get; } = new();

    public bool IsIdentityBypass =>
        ColorLook == CameraColorLookPreset.NaturalTrueColor &&
        Math.Abs(TemperatureShift) < 0.05 &&
        Math.Abs(TintShift) < 0.05 &&
        Math.Abs(Vibrance) < 0.05 &&
        Math.Abs(ExposureLift) < 0.05 &&
        Math.Abs(HighlightGain - 1.0) < 0.005 &&
        Math.Abs(SoftwareGamma - 1.0) < 0.005 &&
        Math.Abs(RedChannelGain - 1.0) < 0.005 &&
        Math.Abs(GreenChannelGain - 1.0) < 0.005 &&
        Math.Abs(BlueChannelGain - 1.0) < 0.005 &&
        Math.Abs(VignetteStrength) < 0.05 &&
        DigitalZoomFactor <= 1.001 &&
        !SoftwareMirrorHorizontal &&
        !SoftwareFlipVertical &&
        MaskShape == CameraMaskShape.None &&
        !EnablePrivacyCensorZone &&
        GreenScreenMode == CameraGreenScreenKeyMode.Off &&
        !SplitBeforeAfterCompare;
}

public sealed record SavedCameraProfile(
    string Id,
    string ProfileName,
    string DeviceMatchKey,
    string DeviceName,
    string? SerialNumber,
    CameraResolutionTier PreferredResolution = CameraResolutionTier.P1440_2K,
    int FovDegrees = 95,
    CameraAntiFlickerMode AntiFlicker = CameraAntiFlickerMode.Hz60,
    int Brightness = 50,
    int Contrast = 50,
    int Saturation = 50,
    int Sharpness = 50,
    int Gamma = 400,
    int Hue = 0,
    int Gain = 0,
    int BacklightCompensation = 0,
    bool OptimizeBrightnessHdr = false,
    bool AutoWhiteBalance = true,
    int ManualWhiteBalanceKelvin = 4500,
    bool AutoFocus = false,
    int ManualFocusValue = 380,
    bool LockFocusGuardian = true,
    bool AutoExposure = true,
    int ManualExposureValue = -6,
    int HardwareZoom = 100,
    int HardwarePan = 0,
    int HardwareTilt = 0,
    bool HardwareHorizontalFlip = false,
    AnkerMicPickupMode MicPickupMode = AnkerMicPickupMode.Omni360,
    CameraIspSettings? IspSettings = null,
    bool SharedAcrossAllCameras = false,
    bool IsStartupDefault = false)
{
    [JsonIgnore]
    public CameraIspSettings SafeIsp => IspSettings ?? CameraIspSettings.Default;

    public bool BelongsToCamera(CameraDeviceInfo? cam)
    {
        if (cam is null) return false;
        if (!string.IsNullOrWhiteSpace(SerialNumber) &&
            !string.IsNullOrWhiteSpace(cam.SerialNumber) &&
            SerialNumber.Equals(cam.SerialNumber, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(DeviceMatchKey) &&
            !string.IsNullOrWhiteSpace(cam.DeviceId) &&
            DeviceMatchKey.Equals(cam.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(DeviceName) &&
               !string.IsNullOrWhiteSpace(cam.FriendlyName) &&
               DeviceName.Equals(cam.FriendlyName, StringComparison.OrdinalIgnoreCase);
    }

    public bool MatchesCameraForPresetList(CameraDeviceInfo? cam) =>
        cam is not null && (SharedAcrossAllCameras || BelongsToCamera(cam));
}

public sealed record RawXuRegisterOverride(
    int ControlSelector,
    string PayloadHex,
    string? Note = null);

/// <summary>
/// Safe, shareable, AI-authorable "Virtual Firmware Behavior Override" package (.waom-camfw.json).
/// Overrides volatile UVC &amp; Extension Unit registers on Windows boot, USB plug-in, and every time any app opens the camera,
/// providing custom firmware behavior (e.g. permanent anti-hunt manual focus + custom Kelvin/FOV curve) with 0% flash brick risk.
/// </summary>
public sealed record VirtualFirmwareOverridePackage(
    string SchemaVersion,
    string PackageName,
    string Author,
    string Description,
    string? TargetUsbVid,
    string? TargetUsbPid,
    string? TargetCameraNameContains,
    bool EnforceOnWindowsBoot,
    bool EnforceOnEveryAppStreamOpen,
    bool ForceManualFocusLock,
    int? LockedFocusValue,
    bool? ForceAutoWhiteBalance,
    int? LockedWhiteBalanceKelvin,
    bool? ForceAutoExposure,
    int? LockedExposureEv,
    int? Brightness,
    int? Contrast,
    int? Saturation,
    int? Sharpness,
    int? Gamma,
    int? AnkerFovDegrees,
    CameraAntiFlickerMode? AntiFlicker,
    bool? HardwareHorizontalFlip,
    bool? OptimizeBrightnessHdr,
    AnkerMicPickupMode? AnkerMicPickup,
    List<RawXuRegisterOverride>? CustomXuWrites = null);

public sealed record FirmwareBinaryAnalysisReport(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    string Sha256Hex,
    string Md5Hex,
    string Crc32Hex,
    int AnkerCdcFrameCount498,
    double ShannonEntropyBitsPerByte,
    string EntropyClassification,
    IReadOnlyList<string> DetectedStringsAndTags,
    bool MatchesAnkerCdcProtocol,
    bool PassedPreFlashSanityChecks,
    string VerdictSummary,
    IReadOnlyList<string> SafetyNotes);

public sealed record SavedCameraStudioState(
    List<SavedCameraProfile>? SavedProfiles = null,
    List<SavedCameraProfile>? LastActiveDeviceStates = null,
    List<VirtualFirmwareOverridePackage>? InstalledVirtualFirmwareOverrides = null,
    bool EnableFocusLockGuardianDaemon = true,
    int SchemaVersion = 0)
{
    public const int CurrentSchemaVersion = 2;

    [JsonIgnore]
    public List<SavedCameraProfile> SafePresets => SavedProfiles ?? [];

    [JsonIgnore]
    public List<SavedCameraProfile> SafeLastStates => SchemaVersion >= CurrentSchemaVersion ? (LastActiveDeviceStates ?? []) : [];

    [JsonIgnore]
    public List<VirtualFirmwareOverridePackage> SafeVirtualOverrides => InstalledVirtualFirmwareOverrides ?? [];

    public SavedCameraStudioState Normalize() => new(
        SavedProfiles: (SavedProfiles ?? []).Where(p => !string.IsNullOrWhiteSpace(p.ProfileName)).ToList(),
        LastActiveDeviceStates: SchemaVersion >= CurrentSchemaVersion ? (LastActiveDeviceStates ?? []).ToList() : [],
        InstalledVirtualFirmwareOverrides: (InstalledVirtualFirmwareOverrides ?? []).Where(o => !string.IsNullOrWhiteSpace(o.PackageName)).ToList(),
        EnableFocusLockGuardianDaemon: EnableFocusLockGuardianDaemon,
        SchemaVersion: CurrentSchemaVersion);
}
