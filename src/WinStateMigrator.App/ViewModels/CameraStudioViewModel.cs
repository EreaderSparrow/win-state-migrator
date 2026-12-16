using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class CameraResolutionChipViewModel : ObservableObject
{
    private bool _isSelected;

    public CameraResolutionChipViewModel(CameraResolutionOption option, bool isSelected = false)
    {
        Option = option;
        _isSelected = isSelected;
    }

    public CameraResolutionOption Option { get; }
    public string Label => Option.Label;
    public string Tooltip => Option.DisplayBadge;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class CameraColorLookChipViewModel : ObservableObject
{
    private bool _isSelected;

    public CameraColorLookChipViewModel(CameraColorLookPreset preset, string label, bool isSelected = false)
    {
        Preset = preset;
        Label = label;
        _isSelected = isSelected;
    }

    public CameraColorLookPreset Preset { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class CameraMaskShapeChipViewModel : ObservableObject
{
    private bool _isSelected;

    public CameraMaskShapeChipViewModel(CameraMaskShape shape, string label, bool isSelected = false)
    {
        Shape = shape;
        Label = label;
        _isSelected = isSelected;
    }

    public CameraMaskShape Shape { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed record CameraMaskOutsideChoice(CameraMaskOutsideMode Mode, string Label);
public sealed record CameraVirtualBgChoice(CameraVirtualBackgroundEffect Effect, string Label);

public sealed class CameraGreenScreenModeChipViewModel : ObservableObject
{
    private bool _isSelected;

    public CameraGreenScreenModeChipViewModel(CameraGreenScreenKeyMode mode, string label, bool isSelected = false)
    {
        Mode = mode;
        Label = label;
        _isSelected = isSelected;
    }

    public CameraGreenScreenKeyMode Mode { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SavedCameraPresetChipViewModel : ObservableObject
{
    private bool _isSelected;
    private readonly bool _isBootDefaultForCurrent;

    public SavedCameraPresetChipViewModel(SavedCameraProfile profile, bool isSelected = false, bool isBootDefaultForCurrent = false)
    {
        Profile = profile;
        _isSelected = isSelected;
        _isBootDefaultForCurrent = isBootDefaultForCurrent;
    }

    public SavedCameraProfile Profile { get; }
    public string Id => Profile.Id;
    public string ProfileName => Profile.ProfileName;
    public bool IsStartupDefault => _isBootDefaultForCurrent;

    public string DisplayChipLabel => _isBootDefaultForCurrent
        ? (Profile.SharedAcrossAllCameras ? $"⚡ {Profile.ProfileName} (All • Boot)" : $"⚡ {Profile.ProfileName} (Boot)")
        : (Profile.SharedAcrossAllCameras ? $"★ {Profile.ProfileName} (All)" : $"★ {Profile.ProfileName}");

    public string TooltipText => _isBootDefaultForCurrent
        ? $"⚡ Windows Boot Default camera preset '{Profile.ProfileName}' — applied automatically when Windows turns on"
        : $"Saved camera preset '{Profile.ProfileName}'";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class CameraStudioViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly CameraMediaFoundationCapture _capture = new();
    private readonly DispatcherTimer _diskSaveTimer;
    private readonly ConcurrentDictionary<string, Action> _pendingHwOps = new(StringComparer.OrdinalIgnoreCase);
    private int _hwWorkerRunning;
    private int _uiFrameRenderQueued;

    private SavedCameraStudioState _savedState;
    private CameraHardwareCapabilities _capabilities = CameraHardwareCapabilities.Empty;
    private bool _hasInitialized;
    private bool _isRefreshingCameras;
    private bool _suppressUpdates;
    private bool _stateDirty;

    private CameraDeviceInfo? _selectedCamera;
    private WriteableBitmap? _previewBitmap;
    private bool _isPreviewRunning;
    private bool _autoReleasePreviewOnTabExit = true;
    private bool _showFramingGrid;
    private double _liveFps;
    private string _liveStreamBadge = "Preview Standby (Camera Free for Discord / Zoom / OBS)";
    private string _statusMessage = "Universal UVC + Native Anker C200/C300/B600 Studio: Tune hardware ISP controls out-of-band, lock focus permanently, apply color grading & privacy masks, or inspect/override firmware.";

    // ── Presets State ─────────────────────────────────────────────────────────────
    private string _presetNameInput = string.Empty;
    private bool _sharePresetAcrossCameras;
    private string _activePresetName = "Live Hardware";
    private SavedCameraPresetChipViewModel? _selectedSavedPreset;

    // ── Hardware Lens, Focus & Anker XU State ─────────────────────────────────────
    private CameraResolutionTier _selectedResolutionTier = CameraResolutionTier.P1440_2K;
    private int _fovDegrees = 95;
    private CameraAntiFlickerMode _antiFlicker = CameraAntiFlickerMode.Hz60;
    private bool _autoFocus;
    private int _manualFocusValue = 380;
    private bool _lockFocusGuardian = true;
    private int _hardwareZoom = 100;
    private int _hardwarePan;
    private int _hardwareTilt;
    private bool _hardwareHorizontalFlip;
    private AnkerMicPickupMode _micPickupMode = AnkerMicPickupMode.Omni360;

    // ── Hardware Image & White Balance State ──────────────────────────────────────
    private int _brightness = 50;
    private int _contrast = 50;
    private int _saturation = 50;
    private int _sharpness = 50;
    private int _gamma = 400;
    private bool _optimizeBrightnessHdr;
    private bool _autoWhiteBalance = true;
    private int _manualWhiteBalanceKelvin = 4500;
    private bool _autoExposure = true;
    private int _manualExposureValue = -6;

    // ── Software ISP Color Grading, Masking & Privacy State ───────────────────────
    private CameraColorLookPreset _colorLook = CameraColorLookPreset.NaturalTrueColor;
    private double _temperatureShift;
    private double _tintShift;
    private double _vibrance;
    private double _exposureLift;
    private double _highlightGain = 1.0;
    private double _softwareGamma = 1.0;
    private double _redChannelGain = 1.0;
    private double _greenChannelGain = 1.0;
    private double _blueChannelGain = 1.0;
    private double _vignetteStrength;
    private double _digitalZoomFactor = 1.0;
    private double _digitalPanX;
    private double _digitalPanY;
    private bool _softwareMirrorHorizontal;
    private bool _softwareFlipVertical;
    private bool _splitBeforeAfterCompare;

    private CameraMaskShape _maskShape = CameraMaskShape.None;
    private CameraMaskOutsideChoice _selectedMaskOutsideChoice;
    private double _maskSizePercent = 82.0;
    private double _maskFeatherPercent = 18.0;
    private double _spotlightOutsideBrightness = 0.24;
    private int _maskPixelateBlockSize = 18;
    private bool _showMaskAccentBorder = true;
    private string _maskBorderColorHex = "#3B82F6";

    private bool _enablePrivacyCensorZone;
    private bool _privacyZoneSolidBlackout;
    private double _privacyZoneLeftPercent = 70.0;
    private double _privacyZoneTopPercent = 10.0;
    private double _privacyZoneWidthPercent = 25.0;
    private double _privacyZoneHeightPercent = 40.0;

    // ── Green Screen & Virtual Background State ───────────────────────────────────
    private CameraGreenScreenKeyMode _greenScreenMode = CameraGreenScreenKeyMode.Off;
    private CameraVirtualBgChoice _selectedVirtualBgChoice;
    private bool _ecoLowResourceAi = true;
    private string _chromaKeyColorHex = "#00B140";
    private double _greenScreenThreshold = 42.0;
    private double _greenScreenFeather = 20.0;
    private double _greenScreenSpillSuppression = 55.0;
    private double _backgroundBlurStrength = 65.0;
    private string _customBackgroundImagePath = string.Empty;

    // ── Firmware & Custom Override Lab State ──────────────────────────────────────
    private FirmwareBinaryAnalysisReport? _loadedFirmwareReport;
    private bool _confirmCustomFirmwareFlashRisk;
    private bool _isFlashingFirmware;
    private double _firmwareFlashPercent;
    private string _firmwareLabStatus = "Load any .bin / .fw / .pkg firmware image for deep forensics & CDC validation, or export/import a safe AI Virtual Firmware Override (.waom-camfw.json).";

    public static IReadOnlyList<CameraMaskOutsideChoice> MaskOutsideChoices { get; } =
    [
        new(CameraMaskOutsideMode.DimmedSpotlight, "Dimmed Studio Spotlight (Bright Face, Dark Room)"),
        new(CameraMaskOutsideMode.PrivacyPixelateRoom, "Privacy Mosaic Pixelate Outside Facecam"),
        new(CameraMaskOutsideMode.SolidBlackout, "Solid Blackout Frame"),
        new(CameraMaskOutsideMode.TransparentCutout, "Transparent Alpha Cutout (PNG Snapshots)")
    ];

    public static IReadOnlyList<CameraVirtualBgChoice> VirtualBgChoices { get; } =
    [
        new(CameraVirtualBackgroundEffect.VirtualGreenScreen, "🟩 Pure Broadcast Green Screen (#00FF00)"),
        new(CameraVirtualBackgroundEffect.StudioBokehBlur, "🌫 DSLR Portrait Bokeh Background Blur"),
        new(CameraVirtualBackgroundEffect.CyberNeonStudio, "🌌 Cyber Neon Studio Backdrop"),
        new(CameraVirtualBackgroundEffect.ExecutiveDarkLounge, "🎙 Warm Podcast Studio Backdrop"),
        new(CameraVirtualBackgroundEffect.CustomImage, "🖼 Custom Background Image (.png / .jpg / .webp)"),
        new(CameraVirtualBackgroundEffect.TransparentCutout, "⬛ Transparent Alpha Cutout (PNG Overlay)")
    ];

    public static IReadOnlyList<string> BorderColorSwatches { get; } =
        ["#3B82F6", "#10B981", "#F59E0B", "#EC4899", "#8B5CF6", "#FFFFFF"];

    public CameraStudioViewModel(MainViewModel main)
    {
        _main = main;
        _savedState = CameraStudioService.LoadState();
        _selectedMaskOutsideChoice = MaskOutsideChoices[0];
        _selectedVirtualBgChoice = VirtualBgChoices[0];

        Cameras = [];
        ResolutionChips = [];
        SavedPresets = [];
        InstalledVirtualOverrides = new ObservableCollection<VirtualFirmwareOverridePackage>(_savedState.SafeVirtualOverrides);

        GreenScreenModeChips =
        [
            new(CameraGreenScreenKeyMode.Off, "Off", isSelected: true),
            new(CameraGreenScreenKeyMode.AiPersonNoCloth, "✨ AI Person Cutout (No Cloth)"),
            new(CameraGreenScreenKeyMode.ChromaColorKey, "🟢 Chroma Key (Cloth / Wall)")
        ];

        ColorLookChips =
        [
            new(CameraColorLookPreset.NaturalTrueColor, "Natural TrueColor", isSelected: true),
            new(CameraColorLookPreset.WarmPodcastGlow, "Warm Podcast"),
            new(CameraColorLookPreset.CrispTechStudio, "Crisp Tech"),
            new(CameraColorLookPreset.TealAndOrangeCinema, "Teal & Orange"),
            new(CameraColorLookPreset.MoodyNoirMono, "Noir B&W"),
            new(CameraColorLookPreset.CyberpunkNeon, "Cyberpunk"),
            new(CameraColorLookPreset.HighKeyBright, "High-Key Bright")
        ];

        MaskShapeChips =
        [
            new(CameraMaskShape.None, "Full Frame", isSelected: true),
            new(CameraMaskShape.CircleFacecam, "Circle Facecam"),
            new(CameraMaskShape.RoundedStreamerCard, "Rounded Card"),
            new(CameraMaskShape.Portrait9x16, "Portrait 9:16"),
            new(CameraMaskShape.CinemaLetterbox239, "Cinema 2.39:1")
        ];

        _diskSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _diskSaveTimer.Tick += (_, _) =>
        {
            _diskSaveTimer.Stop();
            CameraFirmwareAndGuardianService.SetManualCalibrationSuppression(false);
            PersistActiveCameraStateInBackground();
        };

        RefreshCamerasCommand = new AsyncRelayCommand(RefreshCamerasAsync, () => !_isRefreshingCameras && !_isFlashingFirmware, _main.HandleUnhandledError);
        TogglePreviewCommand = new AsyncRelayCommand(TogglePreviewAsync, () => SelectedCamera is { IsCdcRecoveryBootloader: false } && !_isFlashingFirmware, _main.HandleUnhandledError);
        CaptureSnapshotCommand = new RelayCommand(CaptureSnapshotToFile, () => IsPreviewRunning);
        OpenSnapshotsFolderCommand = new RelayCommand(OpenSnapshotsFolder);
        ImportAnkerWorkCommand = new RelayCommand(ImportAnkerWorkProfile, () => SelectedCamera is not null && !_isFlashingFirmware);

        SavePresetCommand = new RelayCommand(SaveCurrentPreset, () => SelectedCamera is not null);
        ToggleStartupPresetCommand = new RelayCommand(ToggleStartupDefaultPreset, () => SelectedCamera is not null);
        ApplySavedPresetCommand = new RelayCommand(p =>
        {
            if (p is SavedCameraPresetChipViewModel chip) ApplySavedProfile(chip.Profile);
        });
        DeleteSavedPresetCommand = new RelayCommand(
            p => DeleteSavedPreset(p as SavedCameraPresetChipViewModel ?? _selectedSavedPreset),
            p => (p as SavedCameraPresetChipViewModel ?? _selectedSavedPreset) is not null);

        SelectResolutionCommand = new RelayCommand(p =>
        {
            if (p is CameraResolutionChipViewModel chip)
            {
                SetResolutionTier(chip.Option);
            }
        });

        SetFovCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int deg))
            {
                FovDegrees = deg;
            }
        });

        SetQuickFocusDistanceCommand = new RelayCommand(p =>
        {
            if (p is string pctStr && double.TryParse(pctStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ratio))
            {
                int min = FocusMin;
                int max = FocusMax;
                int target = min + (int)Math.Round((max - min) * Math.Clamp(ratio, 0.0, 1.0));
                AutoFocus = false;
                ManualFocusValue = target;
            }
        });

        CenterPtzCommand = new RelayCommand(() =>
        {
            HardwareZoom = _capabilities.Zoom.IsSupported ? _capabilities.Zoom.DefaultValue : 100;
            HardwarePan = 0;
            HardwareTilt = 0;
            DigitalZoomFactor = 1.0;
            DigitalPanX = 0.0;
            DigitalPanY = 0.0;
        });

        SetAntiFlickerCommand = new RelayCommand(p =>
        {
            if (p is string raw)
            {
                AntiFlicker = raw switch
                {
                    "50" => CameraAntiFlickerMode.Hz50,
                    "60" => CameraAntiFlickerMode.Hz60,
                    _ => CameraAntiFlickerMode.Off
                };
            }
        });

        SetMicPickupCommand = new RelayCommand(p =>
        {
            if (p is string raw)
            {
                MicPickupMode = raw == "90" ? AnkerMicPickupMode.Directional90 : AnkerMicPickupMode.Omni360;
            }
        });

        ResetHardwareImageCommand = new RelayCommand(ResetHardwareImageDefaults, () => SelectedCamera is not null);
        ResetSoftwareColorCommand = new RelayCommand(ResetSoftwareColorGrading);
        ResetMaskingCommand = new RelayCommand(ResetMaskingAndDigitalFraming);

        SelectColorLookCommand = new RelayCommand(p =>
        {
            if (p is CameraColorLookChipViewModel chip)
            {
                ColorLook = chip.Preset;
            }
        });

        SelectMaskShapeCommand = new RelayCommand(p =>
        {
            if (p is CameraMaskShapeChipViewModel chip)
            {
                MaskShape = chip.Shape;
            }
        });

        SelectBorderColorCommand = new RelayCommand(p =>
        {
            if (p is string hex && !string.IsNullOrWhiteSpace(hex))
            {
                MaskBorderColorHex = hex;
            }
        });

        SelectGreenScreenModeCommand = new RelayCommand(p =>
        {
            if (p is CameraGreenScreenModeChipViewModel chip)
            {
                GreenScreenMode = chip.Mode;
            }
        });

        SetChromaKeyPresetCommand = new RelayCommand(p =>
        {
            if (p is string cmd)
            {
                if (cmd.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
                {
                    ChromaKeyColorHex = _capture.LatestSampledCornerColorHex;
                    if (GreenScreenMode == CameraGreenScreenKeyMode.Off)
                    {
                        GreenScreenMode = CameraGreenScreenKeyMode.ChromaColorKey;
                    }
                    StatusMessage = $"🎯 Sampled background corner color {ChromaKeyColorHex} from live camera feed for Chroma Key!";
                }
                else if (cmd.StartsWith('#'))
                {
                    ChromaKeyColorHex = cmd;
                    if (GreenScreenMode == CameraGreenScreenKeyMode.Off)
                    {
                        GreenScreenMode = CameraGreenScreenKeyMode.ChromaColorKey;
                    }
                }
            }
        });

        BrowseCustomBackgroundCommand = new RelayCommand(BrowseCustomBackgroundImage);
        ClearCustomBackgroundCommand = new RelayCommand(() =>
        {
            CustomBackgroundImagePath = string.Empty;
            _capture.SetCustomBackgroundBgraFrame(null, 0, 0);
        });

        ExportAiOverrideTemplateCommand = new RelayCommand(ExportAiVirtualOverrideTemplate, () => SelectedCamera is not null);
        ImportVirtualOverrideCommand = new RelayCommand(ImportVirtualOverridePackage);
        RemoveVirtualOverrideCommand = new RelayCommand(p =>
        {
            if (p is VirtualFirmwareOverridePackage pkg)
            {
                RemoveVirtualOverride(pkg);
            }
        });

        BrowseFirmwareBinaryCommand = new RelayCommand(BrowseAndAnalyzeFirmwareBinary);
        RunDryRunFirmwareCheckCommand = new RelayCommand(RunDryRunFirmwareProtocolCheck, () => LoadedFirmwareReport is not null && !_isFlashingFirmware);
        FlashAnkerFirmwareCommand = new AsyncRelayCommand(
            ExecuteAnkerCdcFirmwareFlashAsync,
            () => SelectedCamera is not null &&
                  LoadedFirmwareReport is { MatchesAnkerCdcProtocol: true, PassedPreFlashSanityChecks: true } &&
                  ConfirmCustomFirmwareFlashRisk &&
                  !_isFlashingFirmware &&
                  !_main.IsBusy,
            _main.HandleUnhandledError);

        HardwareFactoryResetCommand = new AsyncRelayCommand(
            ExecuteHardwareFactoryResetAsync,
            () => SelectedCamera is { IsAnkerWebcam: true, IsCdcRecoveryBootloader: false } && !_isFlashingFirmware && !_main.IsBusy,
            _main.HandleUnhandledError);

        _main.PropertyChanged += OnMainPropertyChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnCameraSystemPowerModeChanged;
    }

    public ObservableCollection<CameraDeviceInfo> Cameras { get; }
    public ObservableCollection<CameraResolutionChipViewModel> ResolutionChips { get; }
    public ObservableCollection<SavedCameraPresetChipViewModel> SavedPresets { get; }
    public ObservableCollection<CameraColorLookChipViewModel> ColorLookChips { get; }
    public ObservableCollection<CameraMaskShapeChipViewModel> MaskShapeChips { get; }
    public ObservableCollection<CameraGreenScreenModeChipViewModel> GreenScreenModeChips { get; }
    public ObservableCollection<VirtualFirmwareOverridePackage> InstalledVirtualOverrides { get; }

    public AsyncRelayCommand RefreshCamerasCommand { get; }
    public AsyncRelayCommand TogglePreviewCommand { get; }
    public RelayCommand CaptureSnapshotCommand { get; }
    public RelayCommand OpenSnapshotsFolderCommand { get; }
    public RelayCommand ImportAnkerWorkCommand { get; }
    public RelayCommand SavePresetCommand { get; }
    public RelayCommand ToggleStartupPresetCommand { get; }
    public RelayCommand ApplySavedPresetCommand { get; }
    public RelayCommand DeleteSavedPresetCommand { get; }
    public RelayCommand SelectResolutionCommand { get; }
    public RelayCommand SetFovCommand { get; }
    public RelayCommand SetQuickFocusDistanceCommand { get; }
    public RelayCommand CenterPtzCommand { get; }
    public RelayCommand SetAntiFlickerCommand { get; }
    public RelayCommand SetMicPickupCommand { get; }
    public RelayCommand ResetHardwareImageCommand { get; }
    public RelayCommand ResetSoftwareColorCommand { get; }
    public RelayCommand ResetMaskingCommand { get; }
    public RelayCommand SelectColorLookCommand { get; }
    public RelayCommand SelectMaskShapeCommand { get; }
    public RelayCommand SelectBorderColorCommand { get; }
    public RelayCommand SelectGreenScreenModeCommand { get; }
    public RelayCommand SetChromaKeyPresetCommand { get; }
    public RelayCommand BrowseCustomBackgroundCommand { get; }
    public RelayCommand ClearCustomBackgroundCommand { get; }
    public RelayCommand ExportAiOverrideTemplateCommand { get; }
    public RelayCommand ImportVirtualOverrideCommand { get; }
    public RelayCommand RemoveVirtualOverrideCommand { get; }
    public RelayCommand BrowseFirmwareBinaryCommand { get; }
    public RelayCommand RunDryRunFirmwareCheckCommand { get; }
    public AsyncRelayCommand FlashAnkerFirmwareCommand { get; }
    public AsyncRelayCommand HardwareFactoryResetCommand { get; }

    // ── Top Bar & Viewport Properties ─────────────────────────────────────────────

    public CameraDeviceInfo? SelectedCamera
    {
        get => _selectedCamera;
        set
        {
            if (SetProperty(ref _selectedCamera, value))
            {
                _ = OnSelectedCameraChangedAsync(value);
            }
        }
    }

    public string SelectedCameraHardwareBadge => SelectedCamera?.HardwareIdentityBadge ?? "No Camera Selected";
    public string SelectedCameraNameLabel => SelectedCamera?.FriendlyName ?? "Selected Camera";
    public bool IsAnkerCameraSelected => SelectedCamera is { IsAnkerWebcam: true };
    public bool SupportsAnkerDirectionalMic => _capabilities.SupportsAnkerDirectionalMicPickup;
    public bool HasInstalledVirtualOverrides => InstalledVirtualOverrides.Count > 0;

    public WriteableBitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set => SetProperty(ref _previewBitmap, value);
    }

    public bool IsPreviewRunning
    {
        get => _isPreviewRunning;
        private set
        {
            if (SetProperty(ref _isPreviewRunning, value))
            {
                OnPropertyChanged(nameof(PreviewToggleButtonText));
                CaptureSnapshotCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string PreviewToggleButtonText => IsPreviewRunning ? "⏹ Release Stream" : "▶ Start Live Preview";

    public bool AutoReleasePreviewOnTabExit
    {
        get => _autoReleasePreviewOnTabExit;
        set => SetProperty(ref _autoReleasePreviewOnTabExit, value);
    }

    public bool ShowFramingGrid
    {
        get => _showFramingGrid;
        set => SetProperty(ref _showFramingGrid, value);
    }

    public string LiveStreamBadge
    {
        get => _liveStreamBadge;
        private set => SetProperty(ref _liveStreamBadge, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    // ── Saved Presets & Boot Default Properties ───────────────────────────────────

    public string PresetNameInput
    {
        get => _presetNameInput;
        set => SetProperty(ref _presetNameInput, value);
    }

    public bool SharePresetAcrossCameras
    {
        get => _sharePresetAcrossCameras;
        set => SetProperty(ref _sharePresetAcrossCameras, value);
    }

    public bool HasSavedPresets => SavedPresets.Count > 0;

    public SavedCameraPresetChipViewModel? SelectedSavedPreset
    {
        get => _selectedSavedPreset;
        private set
        {
            if (SetProperty(ref _selectedSavedPreset, value))
            {
                DeleteSavedPresetCommand?.RaiseCanExecuteChanged();
                NotifyBootDefaultBindings();
            }
        }
    }

    public bool IsSelectedPresetBootDefault => SelectedSavedPreset is { IsStartupDefault: true };
    public string StartupPresetButtonText => IsSelectedPresetBootDefault ? "✓ Boot Default" : "⚡ Set Boot Default";
    public bool HasCurrentCameraBootDefault => FindCurrentCameraBootPreset() is not null;
    public string CurrentCameraBootDefaultBadge => FindCurrentCameraBootPreset() is { } p ? $"⚡ Boot Default: {p.ProfileName}" : string.Empty;

    // ── Hardware Ranges & Controls ────────────────────────────────────────────────

    public int FocusMin => _capabilities.Focus.IsSupported ? _capabilities.Focus.Min : 0;
    public int FocusMax => _capabilities.Focus.IsSupported ? Math.Max(_capabilities.Focus.Min + 1, _capabilities.Focus.Max) : 650;
    public bool IsFocusSupported => !_capabilities.Focus.IsSupported || _capabilities.Focus.SupportsManual;

    public int ZoomMin => _capabilities.Zoom.IsSupported ? _capabilities.Zoom.Min : 100;
    public int ZoomMax => _capabilities.Zoom.IsSupported ? Math.Max(_capabilities.Zoom.Min + 1, _capabilities.Zoom.Max) : 400;
    public int PanMin => _capabilities.Pan.IsSupported ? _capabilities.Pan.Min : -10;
    public int PanMax => _capabilities.Pan.IsSupported ? Math.Max(_capabilities.Pan.Min + 1, _capabilities.Pan.Max) : 10;
    public int TiltMin => _capabilities.Tilt.IsSupported ? _capabilities.Tilt.Min : -10;
    public int TiltMax => _capabilities.Tilt.IsSupported ? Math.Max(_capabilities.Tilt.Min + 1, _capabilities.Tilt.Max) : 10;

    public int BrightnessMin => _capabilities.Brightness.IsSupported ? _capabilities.Brightness.Min : 0;
    public int BrightnessMax => _capabilities.Brightness.IsSupported ? Math.Max(_capabilities.Brightness.Min + 1, _capabilities.Brightness.Max) : 100;
    public int ContrastMin => _capabilities.Contrast.IsSupported ? _capabilities.Contrast.Min : 0;
    public int ContrastMax => _capabilities.Contrast.IsSupported ? Math.Max(_capabilities.Contrast.Min + 1, _capabilities.Contrast.Max) : 100;
    public int SaturationMin => _capabilities.Saturation.IsSupported ? _capabilities.Saturation.Min : 0;
    public int SaturationMax => _capabilities.Saturation.IsSupported ? Math.Max(_capabilities.Saturation.Min + 1, _capabilities.Saturation.Max) : 100;
    public int SharpnessMin => _capabilities.Sharpness.IsSupported ? _capabilities.Sharpness.Min : 0;
    public int SharpnessMax => _capabilities.Sharpness.IsSupported ? Math.Max(_capabilities.Sharpness.Min + 1, _capabilities.Sharpness.Max) : 100;
    public int GammaMin => _capabilities.Gamma.IsSupported ? _capabilities.Gamma.Min : 100;
    public int GammaMax => _capabilities.Gamma.IsSupported ? Math.Max(_capabilities.Gamma.Min + 1, _capabilities.Gamma.Max) : 800;
    public int WhiteBalanceMin => _capabilities.WhiteBalance.IsSupported ? _capabilities.WhiteBalance.Min : 2300;
    public int WhiteBalanceMax => _capabilities.WhiteBalance.IsSupported ? Math.Max(_capabilities.WhiteBalance.Min + 1, _capabilities.WhiteBalance.Max) : 6500;
    public int ExposureMin => _capabilities.Exposure.IsSupported ? _capabilities.Exposure.Min : -13;
    public int ExposureMax => _capabilities.Exposure.IsSupported ? Math.Max(_capabilities.Exposure.Min + 1, _capabilities.Exposure.Max) : -1;

    public bool IsFov65Selected => _fovDegrees == 65;
    public bool IsFov78Selected => _fovDegrees == 78;
    public bool IsFov95Selected => _fovDegrees == 95;

    public int FovDegrees
    {
        get => _fovDegrees;
        set
        {
            int valid = value <= 68 ? 65 : (value <= 85 ? 78 : 95);
            if (SetProperty(ref _fovDegrees, valid))
            {
                OnPropertyChanged(nameof(IsFov65Selected));
                OnPropertyChanged(nameof(IsFov78Selected));
                OnPropertyChanged(nameof(IsFov95Selected));
                if (!_suppressUpdates && SelectedCamera is { IsAnkerWebcam: true } cam)
                {
                    QueueHardwareOperation("fov", () => CameraDirectShowInterop.SetAnkerFovDegrees(cam, valid));
                    ScheduleStateSave();
                    StatusMessage = $"Set hardware Field of View to {valid}° on '{cam.FriendlyName}'.";
                }
            }
        }
    }

    public bool IsFlickerOffSelected => _antiFlicker == CameraAntiFlickerMode.Off;
    public bool IsFlicker50Selected => _antiFlicker == CameraAntiFlickerMode.Hz50;
    public bool IsFlicker60Selected => _antiFlicker == CameraAntiFlickerMode.Hz60;

    public CameraAntiFlickerMode AntiFlicker
    {
        get => _antiFlicker;
        set
        {
            if (SetProperty(ref _antiFlicker, value))
            {
                OnPropertyChanged(nameof(IsFlickerOffSelected));
                OnPropertyChanged(nameof(IsFlicker50Selected));
                OnPropertyChanged(nameof(IsFlicker60Selected));
                if (!_suppressUpdates && SelectedCamera is { } cam)
                {
                    QueueHardwareOperation("flicker", () => CameraDirectShowInterop.SetAntiFlicker(cam, value));
                    ScheduleStateSave();
                    StatusMessage = value == CameraAntiFlickerMode.Off
                        ? "Disabled hardware Anti-Flicker."
                        : $"Set hardware Anti-Flicker to {(int)value} Hz.";
                }
            }
        }
    }

    public bool AutoFocus
    {
        get => _autoFocus;
        set
        {
            if (SetProperty(ref _autoFocus, value))
            {
                OnPropertyChanged(nameof(IsManualFocusEnabled));
                if (!_suppressUpdates && SelectedCamera is { } cam)
                {
                    int focusVal = _manualFocusValue;
                    QueueHardwareOperation("focus", () =>
                        CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlFocus, focusVal, autoMode: value));
                    ScheduleStateSave();
                    EnsureGuardianStateMatchesUi();
                    StatusMessage = value
                        ? $"Enabled Auto Focus on '{cam.FriendlyName}'."
                        : $"Switched '{cam.FriendlyName}' to Manual Focus ({focusVal}){(LockFocusGuardian ? " • Permanent Anti-Hunt Focus Lock ACTIVE" : "")}!";
                }
            }
        }
    }

    public bool IsManualFocusEnabled => !_autoFocus;

    public int ManualFocusValue
    {
        get => _manualFocusValue;
        set
        {
            int clamped = Math.Clamp(value, FocusMin, FocusMax);
            if (SetProperty(ref _manualFocusValue, clamped) && !_suppressUpdates)
            {
                if (_autoFocus)
                {
                    _autoFocus = false;
                    OnPropertyChanged(nameof(AutoFocus));
                    OnPropertyChanged(nameof(IsManualFocusEnabled));
                }

                if (SelectedCamera is { } cam)
                {
                    CameraFirmwareAndGuardianService.SetManualCalibrationSuppression(true);
                    QueueHardwareOperation("focus", () =>
                        CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlFocus, clamped, autoMode: false));
                    ScheduleStateSave();
                }
            }
        }
    }

    public bool LockFocusGuardian
    {
        get => _lockFocusGuardian;
        set
        {
            if (SetProperty(ref _lockFocusGuardian, value) && !_suppressUpdates)
            {
                ScheduleStateSave();
                EnsureGuardianStateMatchesUi();
                StatusMessage = value
                    ? "🔒 Anti-Hunt Focus-Lock Guardian ENABLED — WAOM will enforce your exact Manual Focus across reboots, USB sleep, and whenever Discord/Zoom/OBS opens the camera!"
                    : "Anti-Hunt Focus-Lock Guardian paused.";
            }
        }
    }

    public int HardwareZoom
    {
        get => _hardwareZoom;
        set
        {
            int clamped = Math.Clamp(value, ZoomMin, ZoomMax);
            if (SetProperty(ref _hardwareZoom, clamped) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("zoom", () => CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlZoom, clamped));
                ScheduleStateSave();
            }
        }
    }

    public int HardwarePan
    {
        get => _hardwarePan;
        set
        {
            int clamped = Math.Clamp(value, PanMin, PanMax);
            if (SetProperty(ref _hardwarePan, clamped) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("pan", () => CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlPan, clamped));
                ScheduleStateSave();
            }
        }
    }

    public int HardwareTilt
    {
        get => _hardwareTilt;
        set
        {
            int clamped = Math.Clamp(value, TiltMin, TiltMax);
            if (SetProperty(ref _hardwareTilt, clamped) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("tilt", () => CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlTilt, clamped));
                ScheduleStateSave();
            }
        }
    }

    public bool HardwareHorizontalFlip
    {
        get => _hardwareHorizontalFlip;
        set
        {
            if (SetProperty(ref _hardwareHorizontalFlip, value) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                if (cam.IsAnkerWebcam)
                {
                    QueueHardwareOperation("mirror_hw", () => CameraDirectShowInterop.SetAnkerHorizontalFlip(cam, value));
                    StatusMessage = value
                        ? $"Enabled hardware ISP Horizontal Flip on '{cam.FriendlyName}' (applies inside camera across Discord/Zoom/OBS!)."
                        : $"Disabled hardware ISP Horizontal Flip on '{cam.FriendlyName}'.";
                }
                else
                {
                    SoftwareMirrorHorizontal = value;
                }
                ScheduleStateSave();
            }
        }
    }

    public bool IsPickup360Selected => _micPickupMode == AnkerMicPickupMode.Omni360;
    public bool IsPickup90Selected => _micPickupMode == AnkerMicPickupMode.Directional90;

    public AnkerMicPickupMode MicPickupMode
    {
        get => _micPickupMode;
        set
        {
            if (SetProperty(ref _micPickupMode, value))
            {
                OnPropertyChanged(nameof(IsPickup360Selected));
                OnPropertyChanged(nameof(IsPickup90Selected));
                if (!_suppressUpdates && SelectedCamera is { IsAnkerWebcam: true } cam)
                {
                    QueueHardwareOperation("pickup", () => CameraDirectShowInterop.SetAnkerDirectionalMicPickup(cam, value));
                    ScheduleStateSave();
                    StatusMessage = value == AnkerMicPickupMode.Directional90
                        ? $"Set '{cam.FriendlyName}' dual-mic array to 90° Solo Directional Beamforming."
                        : $"Set '{cam.FriendlyName}' dual-mic array to 360° Omnidirectional Room Pick-Up.";
                }
            }
        }
    }

    // ── Hardware Image Sliders ────────────────────────────────────────────────────

    public int Brightness
    {
        get => _brightness;
        set
        {
            int c = Math.Clamp(value, BrightnessMin, BrightnessMax);
            if (SetProperty(ref _brightness, c) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("brightness", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpBrightness, c));
                ScheduleStateSave();
            }
        }
    }

    public int Contrast
    {
        get => _contrast;
        set
        {
            int c = Math.Clamp(value, ContrastMin, ContrastMax);
            if (SetProperty(ref _contrast, c) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("contrast", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpContrast, c));
                ScheduleStateSave();
            }
        }
    }

    public int Saturation
    {
        get => _saturation;
        set
        {
            int c = Math.Clamp(value, SaturationMin, SaturationMax);
            if (SetProperty(ref _saturation, c) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("saturation", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpSaturation, c));
                ScheduleStateSave();
            }
        }
    }

    public int Sharpness
    {
        get => _sharpness;
        set
        {
            int c = Math.Clamp(value, SharpnessMin, SharpnessMax);
            if (SetProperty(ref _sharpness, c) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("sharpness", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpSharpness, c));
                ScheduleStateSave();
            }
        }
    }

    public int Gamma
    {
        get => _gamma;
        set
        {
            int c = Math.Clamp(value, GammaMin, GammaMax);
            if (SetProperty(ref _gamma, c) && !_suppressUpdates && SelectedCamera is { } cam)
            {
                QueueHardwareOperation("gamma", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpGamma, c));
                ScheduleStateSave();
            }
        }
    }

    public bool OptimizeBrightnessHdr
    {
        get => _optimizeBrightnessHdr;
        set
        {
            if (SetProperty(ref _optimizeBrightnessHdr, value) && !_suppressUpdates && SelectedCamera is { IsAnkerWebcam: true } cam)
            {
                QueueHardwareOperation("hdr", () => CameraDirectShowInterop.SetAnkerOptimizeBrightnessHdr(cam, value));
                ScheduleStateSave();
                StatusMessage = value
                    ? $"Enabled Optimize Brightness (Hardware HDR) on '{cam.FriendlyName}'."
                    : $"Disabled Optimize Brightness on '{cam.FriendlyName}'.";
            }
        }
    }

    public bool AutoWhiteBalance
    {
        get => _autoWhiteBalance;
        set
        {
            if (SetProperty(ref _autoWhiteBalance, value))
            {
                OnPropertyChanged(nameof(IsManualWhiteBalanceEnabled));
                if (!_suppressUpdates && SelectedCamera is { } cam)
                {
                    int k = _manualWhiteBalanceKelvin;
                    QueueHardwareOperation("wb", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpWhiteBalance, k, autoMode: value));
                    ScheduleStateSave();
                }
            }
        }
    }

    public bool IsManualWhiteBalanceEnabled => !_autoWhiteBalance;

    public int ManualWhiteBalanceKelvin
    {
        get => _manualWhiteBalanceKelvin;
        set
        {
            int c = Math.Clamp(value, WhiteBalanceMin, WhiteBalanceMax);
            if (SetProperty(ref _manualWhiteBalanceKelvin, c) && !_suppressUpdates)
            {
                if (_autoWhiteBalance)
                {
                    _autoWhiteBalance = false;
                    OnPropertyChanged(nameof(AutoWhiteBalance));
                    OnPropertyChanged(nameof(IsManualWhiteBalanceEnabled));
                }
                if (SelectedCamera is { } cam)
                {
                    QueueHardwareOperation("wb", () => CameraDirectShowInterop.SetVideoProcAmpProperty(cam, CameraDirectShowInterop.ProcAmpWhiteBalance, c, autoMode: false));
                    ScheduleStateSave();
                }
            }
        }
    }

    public bool AutoExposure
    {
        get => _autoExposure;
        set
        {
            if (SetProperty(ref _autoExposure, value))
            {
                OnPropertyChanged(nameof(IsManualExposureEnabled));
                if (!_suppressUpdates && SelectedCamera is { } cam)
                {
                    int ev = _manualExposureValue;
                    QueueHardwareOperation("exp", () => CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlExposure, ev, autoMode: value));
                    ScheduleStateSave();
                }
            }
        }
    }

    public bool IsManualExposureEnabled => !_autoExposure;

    public int ManualExposureValue
    {
        get => _manualExposureValue;
        set
        {
            int c = Math.Clamp(value, ExposureMin, ExposureMax);
            if (SetProperty(ref _manualExposureValue, c) && !_suppressUpdates)
            {
                if (_autoExposure)
                {
                    _autoExposure = false;
                    OnPropertyChanged(nameof(AutoExposure));
                    OnPropertyChanged(nameof(IsManualExposureEnabled));
                }
                if (SelectedCamera is { } cam)
                {
                    QueueHardwareOperation("exp", () => CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlExposure, c, autoMode: false));
                    ScheduleStateSave();
                }
            }
        }
    }

    // ── Software ISP Color Manipulation, Masking & Privacy Bindings ───────────────

    public CameraColorLookPreset ColorLook
    {
        get => _colorLook;
        set
        {
            if (SetProperty(ref _colorLook, value))
            {
                foreach (var c in ColorLookChips) c.IsSelected = c.Preset == value;
                PushLiveIspAndScheduleSave();
            }
        }
    }

    public double TemperatureShift
    {
        get => _temperatureShift;
        set { if (SetProperty(ref _temperatureShift, Math.Round(value, 1))) PushLiveIspAndScheduleSave(); }
    }

    public double TintShift
    {
        get => _tintShift;
        set { if (SetProperty(ref _tintShift, Math.Round(value, 1))) PushLiveIspAndScheduleSave(); }
    }

    public double Vibrance
    {
        get => _vibrance;
        set { if (SetProperty(ref _vibrance, Math.Round(value, 1))) PushLiveIspAndScheduleSave(); }
    }

    public double ExposureLift
    {
        get => _exposureLift;
        set { if (SetProperty(ref _exposureLift, Math.Round(value, 1))) PushLiveIspAndScheduleSave(); }
    }

    public double HighlightGain
    {
        get => _highlightGain;
        set { if (SetProperty(ref _highlightGain, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public double SoftwareGamma
    {
        get => _softwareGamma;
        set { if (SetProperty(ref _softwareGamma, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public double RedChannelGain
    {
        get => _redChannelGain;
        set { if (SetProperty(ref _redChannelGain, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public double GreenChannelGain
    {
        get => _greenChannelGain;
        set { if (SetProperty(ref _greenChannelGain, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public double BlueChannelGain
    {
        get => _blueChannelGain;
        set { if (SetProperty(ref _blueChannelGain, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public double VignetteStrength
    {
        get => _vignetteStrength;
        set { if (SetProperty(ref _vignetteStrength, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double DigitalZoomFactor
    {
        get => _digitalZoomFactor;
        set { if (SetProperty(ref _digitalZoomFactor, Math.Round(Math.Clamp(value, 1.0, 4.0), 2))) PushLiveIspAndScheduleSave(); }
    }

    public double DigitalPanX
    {
        get => _digitalPanX;
        set { if (SetProperty(ref _digitalPanX, Math.Round(Math.Clamp(value, -1.0, 1.0), 2))) PushLiveIspAndScheduleSave(); }
    }

    public double DigitalPanY
    {
        get => _digitalPanY;
        set { if (SetProperty(ref _digitalPanY, Math.Round(Math.Clamp(value, -1.0, 1.0), 2))) PushLiveIspAndScheduleSave(); }
    }

    public bool SoftwareMirrorHorizontal
    {
        get => _softwareMirrorHorizontal;
        set { if (SetProperty(ref _softwareMirrorHorizontal, value)) PushLiveIspAndScheduleSave(); }
    }

    public bool SoftwareFlipVertical
    {
        get => _softwareFlipVertical;
        set { if (SetProperty(ref _softwareFlipVertical, value)) PushLiveIspAndScheduleSave(); }
    }

    public bool SplitBeforeAfterCompare
    {
        get => _splitBeforeAfterCompare;
        set { if (SetProperty(ref _splitBeforeAfterCompare, value)) PushLiveIspAndScheduleSave(); }
    }

    public CameraMaskShape MaskShape
    {
        get => _maskShape;
        set
        {
            if (SetProperty(ref _maskShape, value))
            {
                foreach (var c in MaskShapeChips) c.IsSelected = c.Shape == value;
                OnPropertyChanged(nameof(IsMaskActive));
                PushLiveIspAndScheduleSave();
            }
        }
    }

    public bool IsMaskActive => _maskShape != CameraMaskShape.None;

    public CameraMaskOutsideChoice SelectedMaskOutsideChoice
    {
        get => _selectedMaskOutsideChoice;
        set
        {
            if (value is not null && SetProperty(ref _selectedMaskOutsideChoice, value))
            {
                PushLiveIspAndScheduleSave();
            }
        }
    }

    public double MaskSizePercent
    {
        get => _maskSizePercent;
        set { if (SetProperty(ref _maskSizePercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double MaskFeatherPercent
    {
        get => _maskFeatherPercent;
        set { if (SetProperty(ref _maskFeatherPercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double SpotlightOutsideBrightness
    {
        get => _spotlightOutsideBrightness;
        set { if (SetProperty(ref _spotlightOutsideBrightness, Math.Round(value, 2))) PushLiveIspAndScheduleSave(); }
    }

    public int MaskPixelateBlockSize
    {
        get => _maskPixelateBlockSize;
        set { if (SetProperty(ref _maskPixelateBlockSize, Math.Clamp(value, 8, 48))) PushLiveIspAndScheduleSave(); }
    }

    public bool ShowMaskAccentBorder
    {
        get => _showMaskAccentBorder;
        set { if (SetProperty(ref _showMaskAccentBorder, value)) PushLiveIspAndScheduleSave(); }
    }

    public string MaskBorderColorHex
    {
        get => _maskBorderColorHex;
        set { if (SetProperty(ref _maskBorderColorHex, value ?? "#3B82F6")) PushLiveIspAndScheduleSave(); }
    }

    public bool EnablePrivacyCensorZone
    {
        get => _enablePrivacyCensorZone;
        set { if (SetProperty(ref _enablePrivacyCensorZone, value)) PushLiveIspAndScheduleSave(); }
    }

    public bool PrivacyZoneSolidBlackout
    {
        get => _privacyZoneSolidBlackout;
        set { if (SetProperty(ref _privacyZoneSolidBlackout, value)) PushLiveIspAndScheduleSave(); }
    }

    public double PrivacyZoneLeftPercent
    {
        get => _privacyZoneLeftPercent;
        set { if (SetProperty(ref _privacyZoneLeftPercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double PrivacyZoneTopPercent
    {
        get => _privacyZoneTopPercent;
        set { if (SetProperty(ref _privacyZoneTopPercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double PrivacyZoneWidthPercent
    {
        get => _privacyZoneWidthPercent;
        set { if (SetProperty(ref _privacyZoneWidthPercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    public double PrivacyZoneHeightPercent
    {
        get => _privacyZoneHeightPercent;
        set { if (SetProperty(ref _privacyZoneHeightPercent, Math.Round(value, 0))) PushLiveIspAndScheduleSave(); }
    }

    // ── Green Screen & Virtual Background Properties ──────────────────────────────

    public CameraGreenScreenKeyMode GreenScreenMode
    {
        get => _greenScreenMode;
        set
        {
            if (SetProperty(ref _greenScreenMode, value))
            {
                foreach (var c in GreenScreenModeChips) c.IsSelected = c.Mode == value;
                OnPropertyChanged(nameof(IsGreenScreenActive));
                OnPropertyChanged(nameof(IsAiGreenScreenMode));
                OnPropertyChanged(nameof(IsChromaKeyMode));
                PushLiveIspAndScheduleSave();
                StatusMessage = value switch
                {
                    CameraGreenScreenKeyMode.AiPersonNoCloth => "✨ Enabled AI Person Cutout (No Green Cloth Needed • DirectML/SIMD Eco Engine)!",
                    CameraGreenScreenKeyMode.ChromaColorKey => $"🟢 Enabled Physical Chroma Key ({ChromaKeyColorHex}) with automatic edge Spill Suppression!",
                    _ => "Disabled Green Screen / Virtual Background."
                };
            }
        }
    }

    public bool IsGreenScreenActive => _greenScreenMode != CameraGreenScreenKeyMode.Off;
    public bool IsAiGreenScreenMode => _greenScreenMode == CameraGreenScreenKeyMode.AiPersonNoCloth;
    public bool IsChromaKeyMode => _greenScreenMode == CameraGreenScreenKeyMode.ChromaColorKey;

    public CameraVirtualBgChoice SelectedVirtualBgChoice
    {
        get => _selectedVirtualBgChoice;
        set
        {
            if (value is not null && SetProperty(ref _selectedVirtualBgChoice, value))
            {
                OnPropertyChanged(nameof(IsBokehBlurBgSelected));
                OnPropertyChanged(nameof(IsCustomImageBgSelected));
                PushLiveIspAndScheduleSave();
            }
        }
    }

    public bool IsBokehBlurBgSelected => _selectedVirtualBgChoice.Effect == CameraVirtualBackgroundEffect.StudioBokehBlur;
    public bool IsCustomImageBgSelected => _selectedVirtualBgChoice.Effect == CameraVirtualBackgroundEffect.CustomImage;

    public bool EcoLowResourceAi
    {
        get => _ecoLowResourceAi;
        set { if (SetProperty(ref _ecoLowResourceAi, value)) PushLiveIspAndScheduleSave(); }
    }

    public string ChromaKeyColorHex
    {
        get => _chromaKeyColorHex;
        set { if (SetProperty(ref _chromaKeyColorHex, string.IsNullOrWhiteSpace(value) ? "#00B140" : value.Trim())) PushLiveIspAndScheduleSave(); }
    }

    public double GreenScreenThreshold
    {
        get => _greenScreenThreshold;
        set { if (SetProperty(ref _greenScreenThreshold, Math.Round(Math.Clamp(value, 5, 95), 0))) PushLiveIspAndScheduleSave(); }
    }

    public double GreenScreenFeather
    {
        get => _greenScreenFeather;
        set { if (SetProperty(ref _greenScreenFeather, Math.Round(Math.Clamp(value, 1, 60), 0))) PushLiveIspAndScheduleSave(); }
    }

    public double GreenScreenSpillSuppression
    {
        get => _greenScreenSpillSuppression;
        set { if (SetProperty(ref _greenScreenSpillSuppression, Math.Round(Math.Clamp(value, 0, 100), 0))) PushLiveIspAndScheduleSave(); }
    }

    public double BackgroundBlurStrength
    {
        get => _backgroundBlurStrength;
        set { if (SetProperty(ref _backgroundBlurStrength, Math.Round(Math.Clamp(value, 15, 100), 0))) PushLiveIspAndScheduleSave(); }
    }

    public string CustomBackgroundImagePath
    {
        get => _customBackgroundImagePath;
        set
        {
            if (SetProperty(ref _customBackgroundImagePath, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(CustomBackgroundFileLabel));
                LoadCustomBackgroundPixelsIntoEngine(_customBackgroundImagePath);
                PushLiveIspAndScheduleSave();
            }
        }
    }

    public string CustomBackgroundFileLabel =>
        string.IsNullOrWhiteSpace(_customBackgroundImagePath)
            ? "No custom backdrop image selected"
            : Path.GetFileName(_customBackgroundImagePath);

    // ── Firmware & Custom Override Lab Properties ─────────────────────────────────

    public FirmwareBinaryAnalysisReport? LoadedFirmwareReport
    {
        get => _loadedFirmwareReport;
        private set
        {
            if (SetProperty(ref _loadedFirmwareReport, value))
            {
                OnPropertyChanged(nameof(HasLoadedFirmwareReport));
                RunDryRunFirmwareCheckCommand?.RaiseCanExecuteChanged();
                FlashAnkerFirmwareCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLoadedFirmwareReport => LoadedFirmwareReport is not null;

    public bool ConfirmCustomFirmwareFlashRisk
    {
        get => _confirmCustomFirmwareFlashRisk;
        set
        {
            if (SetProperty(ref _confirmCustomFirmwareFlashRisk, value))
            {
                FlashAnkerFirmwareCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsFlashingFirmware
    {
        get => _isFlashingFirmware;
        private set
        {
            if (SetProperty(ref _isFlashingFirmware, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public double FirmwareFlashPercent
    {
        get => _firmwareFlashPercent;
        private set => SetProperty(ref _firmwareFlashPercent, value);
    }

    public string FirmwareLabStatus
    {
        get => _firmwareLabStatus;
        private set => SetProperty(ref _firmwareLabStatus, value);
    }

    public string GuardianStatusBadge => CameraFirmwareAndGuardianService.IsGuardianRunning
        ? "✓ Focus-Lock Guardian Active (0% Idle CPU)"
        : "Guardian Standby";

    // =========================================================================
    // Lifecycle, Camera Discovery & Live Preview
    // =========================================================================

    public void OnSectionActivated()
    {
        if (!_hasInitialized)
        {
            _hasInitialized = true;
            _ = RefreshCamerasAsync();
        }
        OnPropertyChanged(nameof(GuardianStatusBadge));
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsCameraStudioView) &&
            !_main.IsCameraStudioView &&
            AutoReleasePreviewOnTabExit &&
            IsPreviewRunning)
        {
            StopPreviewCleanly("Preview auto-released so Discord/Zoom/OBS can use your camera (Hardware Focus Lock & ISP settings stay active!).");
        }
    }

    public void RefreshCommandStates()
    {
        RefreshCamerasCommand?.RaiseCanExecuteChanged();
        TogglePreviewCommand?.RaiseCanExecuteChanged();
        CaptureSnapshotCommand?.RaiseCanExecuteChanged();
        ImportAnkerWorkCommand?.RaiseCanExecuteChanged();
        SavePresetCommand?.RaiseCanExecuteChanged();
        ToggleStartupPresetCommand?.RaiseCanExecuteChanged();
        DeleteSavedPresetCommand?.RaiseCanExecuteChanged();
        ResetHardwareImageCommand?.RaiseCanExecuteChanged();
        ExportAiOverrideTemplateCommand?.RaiseCanExecuteChanged();
        RunDryRunFirmwareCheckCommand?.RaiseCanExecuteChanged();
        FlashAnkerFirmwareCommand?.RaiseCanExecuteChanged();
        HardwareFactoryResetCommand?.RaiseCanExecuteChanged();
    }

    public async Task RefreshCamerasAsync()
    {
        if (_isRefreshingCameras) return;
        _isRefreshingCameras = true;
        RefreshCamerasCommand?.RaiseCanExecuteChanged();

        try
        {
            var prevId = SelectedCamera?.DeviceId;
            var (diskState, list) = await Task.Run(() => (
                CameraStudioService.LoadState(),
                CameraStudioService.DiscoverAllCameras()));

            if (!_stateDirty)
            {
                _savedState = diskState;
                InstalledVirtualOverrides.Clear();
                foreach (var ov in _savedState.SafeVirtualOverrides) InstalledVirtualOverrides.Add(ov);
                OnPropertyChanged(nameof(HasInstalledVirtualOverrides));
            }

            Cameras.Clear();
            foreach (var c in list) Cameras.Add(c);

            SelectedCamera = Cameras.FirstOrDefault(c => c.DeviceId.Equals(prevId, StringComparison.OrdinalIgnoreCase))
                             ?? Cameras.FirstOrDefault();

            if (Cameras.Count == 0)
            {
                StatusMessage = "No USB or built-in cameras detected. Plug in a webcam and click 'Refresh Cameras'.";
            }
        }
        finally
        {
            _isRefreshingCameras = false;
            RefreshCommandStates();
        }
    }

    private async Task OnSelectedCameraChangedAsync(CameraDeviceInfo? cam)
    {
        if (IsPreviewRunning)
        {
            StopPreviewCleanly();
        }

        OnPropertyChanged(nameof(SelectedCameraHardwareBadge));
        OnPropertyChanged(nameof(SelectedCameraNameLabel));
        OnPropertyChanged(nameof(IsAnkerCameraSelected));
        RefreshCommandStates();

        if (cam is null)
        {
            _capabilities = CameraHardwareCapabilities.Empty;
            RefreshSavedPresetsForSelectedCamera();
            return;
        }

        if (cam.IsCdcRecoveryBootloader)
        {
            _capabilities = CameraHardwareCapabilities.Empty;
            StatusMessage = $"⚠ '{cam.FriendlyName}' detected in USB-CDC Bootloader Recovery Mode on {cam.CdcComPortName}! Open the 'Firmware & Override Lab' tab to flash recovery firmware.";
            return;
        }

        var caps = await Task.Run(() => CameraDirectShowInterop.QueryDeviceCapabilities(cam));
        _capabilities = caps;
        NotifyAllCapabilityRangeProperties();

        RebuildResolutionChips(caps);

        // If a Windows Boot Default preset exists for this camera, honor it;
        // otherwise read the camera's TRUE live hardware UVC/XU values directly from the sensor
        // while preserving any saved Software Studio (Grading / Green Screen / Masking / Resolution) preferences!
        var bootPreset = _savedState.SafePresets.FirstOrDefault(p => p.IsStartupDefault && p.BelongsToCamera(cam));
        var lastSaved = _savedState.SafeLastStates.FirstOrDefault(s => s.BelongsToCamera(cam));
        var liveHardware = CameraStudioService.CreateCurrentSnapshotProfile(cam, caps);

        SavedCameraProfile initialProfile;
        if (bootPreset is not null)
        {
            initialProfile = bootPreset;
        }
        else if (lastSaved is not null)
        {
            var bestRes = caps.SupportedResolutions.Any(r => r.Tier == lastSaved.PreferredResolution)
                ? lastSaved.PreferredResolution
                : liveHardware.PreferredResolution;

            initialProfile = liveHardware with
            {
                PreferredResolution = bestRes,
                LockFocusGuardian = lastSaved.LockFocusGuardian,
                IspSettings = lastSaved.SafeIsp
            };
        }
        else
        {
            initialProfile = liveHardware;
        }

        LoadProfileIntoUiSilent(initialProfile);
        RefreshSavedPresetsForSelectedCamera();
        EnsureGuardianStateMatchesUi();

        if (LoadedFirmwareReport is not null && File.Exists(LoadedFirmwareReport.FilePath))
        {
            LoadedFirmwareReport = CameraFirmwareAndGuardianService.AnalyzeFirmwareBinary(LoadedFirmwareReport.FilePath, cam);
        }

        StatusMessage = $"Connected to '{cam.FriendlyName}' ({cam.HardwareIdentityBadge}) — out-of-band UVC & {(cam.IsAnkerWebcam ? "Anker Extension Unit" : "ISP")} ready!";
    }

    private async Task TogglePreviewAsync()
    {
        if (IsPreviewRunning)
        {
            StopPreviewCleanly("Released live preview stream — camera is free for Discord/Zoom/OBS while all Hardware sliders stay live!");
            return;
        }

        await StartPreviewForCurrentResolutionAsync();
    }

    private async Task StartPreviewForCurrentResolutionAsync()
    {
        var cam = SelectedCamera;
        if (cam is null || cam.IsCdcRecoveryBootloader) return;

        var resOpt = _capabilities.SupportedResolutions.FirstOrDefault(r => r.Tier == _selectedResolutionTier)
                     ?? _capabilities.SupportedResolutions.LastOrDefault()
                     ?? new CameraResolutionOption(CameraResolutionTier.P1080, "1080P", 1920, 1080);

        LiveStreamBadge = $"Opening {resOpt.Width}×{resOpt.Height}...";
        var ispSnap = BuildCurrentIspSettings();

        var (ok, msg) = await Task.Run(() => _capture.StartPreview(
            cam,
            resOpt.Width,
            resOpt.Height,
            ispSnap,
            OnCaptureFrameReady,
            err => Application.Current?.Dispatcher?.BeginInvoke(() =>
            {
                IsPreviewRunning = false;
                LiveStreamBadge = "Preview Stream Closed";
                StatusMessage = err;
            })));

        IsPreviewRunning = ok && _capture.IsStreaming;
        StatusMessage = msg;
        if (IsPreviewRunning && !_autoFocus)
        {
            // Defeat Anker C200 firmware stream-open focus jump (+280ms after stream starts)
            int lockedFocus = _manualFocusValue;
            _ = Task.Run(async () =>
            {
                await Task.Delay(280).ConfigureAwait(false);
                CameraDirectShowInterop.SetCameraControlProperty(cam, CameraDirectShowInterop.CamCtrlFocus, lockedFocus, autoMode: false);
            });
        }
        if (!IsPreviewRunning)
        {
            LiveStreamBadge = "Preview Unavailable (Hardware Controls Still Active!)";
        }
    }

    private void StopPreviewCleanly(string? statusNote = null)
    {
        _capture.StopPreview();
        IsPreviewRunning = false;
        LiveStreamBadge = "Preview Standby (Camera Free for Discord / Zoom / OBS)";
        if (!string.IsNullOrWhiteSpace(statusNote))
        {
            StatusMessage = statusNote;
        }
    }

    private void OnCaptureFrameReady(nint bgraPtr, int width, int height, int strideBytes, double measuredFps)
    {
        _liveFps = measuredFps;
        if (Interlocked.CompareExchange(ref _uiFrameRenderQueued, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            Interlocked.Exchange(ref _uiFrameRenderQueued, 0);
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (!_capture.IsStreaming) return;

                int w = _capture.ActiveWidth;
                int h = _capture.ActiveHeight;
                if (w <= 0 || h <= 0) return;

                if (_previewBitmap is null || _previewBitmap.PixelWidth != w || _previewBitmap.PixelHeight != h)
                {
                    PreviewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                }

                var wb = _previewBitmap!;
                wb.Lock();
                try
                {
                    int cap = wb.BackBufferStride * wb.PixelHeight;
                    if (_capture.TryCopyLatestFrameToBuffer(wb.BackBuffer, cap, out int copiedW, out int copiedH))
                    {
                        wb.AddDirtyRect(new Int32Rect(0, 0, copiedW, copiedH));
                    }
                }
                finally
                {
                    wb.Unlock();
                }

                LiveStreamBadge = $"● LIVE  {w}×{h}  •  {_liveFps:0.0} FPS";
            }
            finally
            {
                Interlocked.Exchange(ref _uiFrameRenderQueued, 0);
            }
        });
    }

    private void SetResolutionTier(CameraResolutionOption option)
    {
        _selectedResolutionTier = option.Tier;
        foreach (var c in ResolutionChips) c.IsSelected = c.Option.Tier == option.Tier;
        ScheduleStateSave();

        if (IsPreviewRunning)
        {
            _ = StartPreviewForCurrentResolutionAsync();
        }
        else
        {
            StatusMessage = $"Set preferred studio resolution to {option.DisplayBadge}.";
        }
    }

    private void CaptureSnapshotToFile()
    {
        var (pixels, w, h) = _capture.CaptureSnapshotCopy();
        if (pixels is null || w <= 0 || h <= 0)
        {
            StatusMessage = "Start Live Preview first to capture an HD snapshot.";
            return;
        }

        try
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var folder = Path.Combine(pictures, "WAOM Camera Snapshots");
            Directory.CreateDirectory(folder);

            var filePath = Path.Combine(folder, $"WAOM_Cam_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(filePath))
            {
                encoder.Save(fs);
            }

            StatusMessage = $"📸 Saved {w}×{h} PNG snapshot to {filePath}";
            LiveTerminalBus.Success(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Snapshot error: {ex.Message}";
        }
    }

    private void OpenSnapshotsFolder()
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "WAOM Camera Snapshots");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch { }
    }

    // =========================================================================
    // Non-Blocking Hardware Queue, Presets, Boot Default & AnkerWork Import
    // =========================================================================

    private void QueueHardwareOperation(string key, Action hwAction)
    {
        _pendingHwOps[key] = hwAction;
        if (Interlocked.CompareExchange(ref _hwWorkerRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                while (!_pendingHwOps.IsEmpty)
                {
                    foreach (var k in _pendingHwOps.Keys.ToList())
                    {
                        if (_pendingHwOps.TryRemove(k, out var op))
                        {
                            try
                            {
                                op();
                            }
                            catch (Exception ex)
                            {
                                LiveTerminalBus.Warn($"Camera hardware control '{k}' write rejected: {ex.Message}");
                                Application.Current?.Dispatcher?.InvokeAsync(() =>
                                {
                                    StatusMessage = $"Camera rejected '{k}' change: {ex.Message}";
                                });
                            }
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _hwWorkerRunning, 0);
                if (!_pendingHwOps.IsEmpty && Interlocked.CompareExchange(ref _hwWorkerRunning, 1, 0) == 0)
                {
                    QueueHardwareOperation("_drain", static () => { });
                }
            }
        });
    }

    private void PushLiveIspAndScheduleSave()
    {
        if (_suppressUpdates) return;
        _capture.UpdateLiveIspSettings(BuildCurrentIspSettings());
        ScheduleStateSave();
    }

    private void ScheduleStateSave()
    {
        if (_suppressUpdates) return;
        _stateDirty = true;
        _diskSaveTimer.Stop();
        _diskSaveTimer.Start();
    }

    private void PersistActiveCameraStateInBackground()
    {
        if (SelectedCamera is null || SelectedCamera.IsCdcRecoveryBootloader) return;

        var currentSnap = BuildCurrentProfileSnapshot(_activePresetName);
        var nextLast = _savedState.SafeLastStates.Where(s => !s.BelongsToCamera(SelectedCamera)).ToList();
        nextLast.Add(currentSnap);

        _savedState = _savedState with { LastActiveDeviceStates = nextLast };
        _stateDirty = false;
        CameraStudioService.QueueSaveStateBackground(_savedState);
    }

    private void EnsureGuardianStateMatchesUi()
    {
        if (!_autoFocus && _lockFocusGuardian)
        {
            CameraFirmwareAndGuardianService.EnsureGuardianRunning();
        }
        OnPropertyChanged(nameof(GuardianStatusBadge));
    }

    private CameraIspSettings BuildCurrentIspSettings() => new(
        ColorLook: _colorLook,
        TemperatureShift: _temperatureShift,
        TintShift: _tintShift,
        Vibrance: _vibrance,
        ExposureLift: _exposureLift,
        HighlightGain: _highlightGain,
        SoftwareGamma: _softwareGamma,
        RedChannelGain: _redChannelGain,
        GreenChannelGain: _greenChannelGain,
        BlueChannelGain: _blueChannelGain,
        VignetteStrength: _vignetteStrength,
        DigitalZoomFactor: _digitalZoomFactor,
        DigitalPanX: _digitalPanX,
        DigitalPanY: _digitalPanY,
        SoftwareMirrorHorizontal: _softwareMirrorHorizontal,
        SoftwareFlipVertical: _softwareFlipVertical,
        MaskShape: _maskShape,
        MaskOutsideMode: _selectedMaskOutsideChoice.Mode,
        MaskSizePercent: _maskSizePercent,
        MaskFeatherPercent: _maskFeatherPercent,
        SpotlightOutsideBrightness: _spotlightOutsideBrightness,
        MaskPixelateBlockSize: _maskPixelateBlockSize,
        ShowMaskAccentBorder: _showMaskAccentBorder,
        MaskBorderColorHex: _maskBorderColorHex,
        EnablePrivacyCensorZone: _enablePrivacyCensorZone,
        PrivacyZoneSolidBlackout: _privacyZoneSolidBlackout,
        PrivacyZoneLeftPercent: _privacyZoneLeftPercent,
        PrivacyZoneTopPercent: _privacyZoneTopPercent,
        PrivacyZoneWidthPercent: _privacyZoneWidthPercent,
        PrivacyZoneHeightPercent: _privacyZoneHeightPercent,
        SplitBeforeAfterCompare: _splitBeforeAfterCompare,
        GreenScreenMode: _greenScreenMode,
        VirtualBackgroundEffect: _selectedVirtualBgChoice.Effect,
        EcoLowResourceAi: _ecoLowResourceAi,
        ChromaKeyColorHex: _chromaKeyColorHex,
        GreenScreenThreshold: _greenScreenThreshold,
        GreenScreenFeather: _greenScreenFeather,
        GreenScreenSpillSuppression: _greenScreenSpillSuppression,
        BackgroundBlurStrength: _backgroundBlurStrength,
        CustomBackgroundImagePath: _customBackgroundImagePath);

    private SavedCameraProfile BuildCurrentProfileSnapshot(string name, string? existingId = null, bool isStartup = false) => new(
        Id: existingId ?? Guid.NewGuid().ToString("N"),
        ProfileName: name,
        DeviceMatchKey: SelectedCamera?.DeviceId ?? string.Empty,
        DeviceName: SelectedCamera?.FriendlyName ?? string.Empty,
        SerialNumber: SelectedCamera?.SerialNumber,
        PreferredResolution: _selectedResolutionTier,
        FovDegrees: _fovDegrees,
        AntiFlicker: _antiFlicker,
        Brightness: _brightness,
        Contrast: _contrast,
        Saturation: _saturation,
        Sharpness: _sharpness,
        Gamma: _gamma,
        OptimizeBrightnessHdr: _optimizeBrightnessHdr,
        AutoWhiteBalance: _autoWhiteBalance,
        ManualWhiteBalanceKelvin: _manualWhiteBalanceKelvin,
        AutoFocus: _autoFocus,
        ManualFocusValue: _manualFocusValue,
        LockFocusGuardian: _lockFocusGuardian,
        AutoExposure: _autoExposure,
        ManualExposureValue: _manualExposureValue,
        HardwareZoom: _hardwareZoom,
        HardwarePan: _hardwarePan,
        HardwareTilt: _hardwareTilt,
        HardwareHorizontalFlip: _hardwareHorizontalFlip,
        MicPickupMode: _micPickupMode,
        IspSettings: BuildCurrentIspSettings(),
        SharedAcrossAllCameras: _sharePresetAcrossCameras,
        IsStartupDefault: isStartup);

    private void SaveCurrentPreset()
    {
        if (SelectedCamera is null) return;

        var rawName = (PresetNameInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            int idx = 1;
            while (SavedPresets.Any(p => p.ProfileName.Equals($"Studio Cam {idx}", StringComparison.OrdinalIgnoreCase))) idx++;
            rawName = $"Studio Cam {idx}";
            PresetNameInput = rawName;
        }

        var list = _savedState.SafePresets.ToList();
        int existingIdx = list.FindIndex(p =>
            p.ProfileName.Equals(rawName, StringComparison.OrdinalIgnoreCase) &&
            (p.MatchesCameraForPresetList(SelectedCamera) || _sharePresetAcrossCameras));

        bool preserveBoot = existingIdx >= 0 && list[existingIdx].IsStartupDefault;
        var updated = BuildCurrentProfileSnapshot(rawName, existingIdx >= 0 ? list[existingIdx].Id : null, preserveBoot);

        if (existingIdx >= 0) list[existingIdx] = updated;
        else list.Add(updated);

        _activePresetName = rawName;
        _savedState = _savedState with { SavedProfiles = list };
        RefreshSavedPresetsForSelectedCamera();
        PresetNameInput = rawName;
        PersistActiveCameraStateInBackground();

        StatusMessage = $"Saved camera preset '{rawName}' for '{SelectedCamera.FriendlyName}'.";
    }

    private void ToggleStartupDefaultPreset()
    {
        if (SelectedCamera is null) return;

        if (SelectedSavedPreset is { IsStartupDefault: true } currentBoot)
        {
            var cleared = _savedState.SafePresets
                .Select(p => p.Id.Equals(currentBoot.Id, StringComparison.OrdinalIgnoreCase) ? p with { IsStartupDefault = false } : p)
                .ToList();
            _savedState = _savedState with { SavedProfiles = cleared };
            RefreshSavedPresetsForSelectedCamera();
            PersistActiveCameraStateInBackground();
            StatusMessage = $"Cleared Windows Boot Default for '{SelectedCamera.FriendlyName}'.";
            return;
        }

        if (SelectedSavedPreset is null)
        {
            if (string.IsNullOrWhiteSpace(PresetNameInput))
            {
                PresetNameInput = "Boot Locked Studio";
            }
            SaveCurrentPreset();
        }

        var target = SelectedSavedPreset;
        if (target is null) return;

        var updatedList = _savedState.SafePresets
            .Select(p =>
            {
                if (p.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return p with
                    {
                        IsStartupDefault = true,
                        DeviceMatchKey = SelectedCamera.DeviceId,
                        DeviceName = SelectedCamera.FriendlyName,
                        SerialNumber = SelectedCamera.SerialNumber ?? p.SerialNumber
                    };
                }
                if (p.IsStartupDefault && p.BelongsToCamera(SelectedCamera))
                {
                    return p with { IsStartupDefault = false };
                }
                return p;
            })
            .ToList();

        _savedState = _savedState with { SavedProfiles = updatedList };
        RefreshSavedPresetsForSelectedCamera();
        PresetNameInput = target.ProfileName;
        PersistActiveCameraStateInBackground();

        _ = Task.Run(() =>
        {
            try
            {
                if (!StartupTaskService.IsRegistered())
                {
                    var (ok, _) = StartupTaskService.SetLaunchWithWindows(true);
                    if (ok)
                    {
                        var s = AppSettingsService.Load();
                        if (!s.LaunchWithWindows) AppSettingsService.Save(s with { LaunchWithWindows = true });
                    }
                }
            }
            catch { }
        });

        StatusMessage = $"⚡ Set '{target.ProfileName}' as Windows Boot Default for '{SelectedCamera.FriendlyName}' — applies automatically when Windows turns on!";
    }

    private void ApplySavedProfile(SavedCameraProfile profile)
    {
        _activePresetName = profile.ProfileName;
        LoadProfileIntoUiSilent(profile);
        RefreshSavedPresetsForSelectedCamera();
        PresetNameInput = profile.ProfileName;

        if (SelectedCamera is { IsCdcRecoveryBootloader: false } cam)
        {
            var caps = _capabilities;
            QueueHardwareOperation("apply_full_profile", () => CameraStudioService.ApplyHardwareProfileToCamera(cam, profile, caps));
            PersistActiveCameraStateInBackground();
            EnsureGuardianStateMatchesUi();

            if (IsPreviewRunning)
            {
                _ = StartPreviewForCurrentResolutionAsync();
            }
        }

        StatusMessage = $"Applied preset '{profile.ProfileName}' on '{SelectedCamera?.FriendlyName ?? "Camera"}'.";
    }

    private void DeleteSavedPreset(SavedCameraPresetChipViewModel? target)
    {
        if (target is null) return;
        var next = _savedState.SafePresets.Where(p => !p.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        _savedState = _savedState with { SavedProfiles = next };
        PresetNameInput = string.Empty;
        RefreshSavedPresetsForSelectedCamera();
        PersistActiveCameraStateInBackground();
        StatusMessage = $"Deleted camera preset '{target.ProfileName}'.";
    }

    private void ImportAnkerWorkProfile()
    {
        if (SelectedCamera is null) return;

        var iniPath = CameraStudioService.FindInstalledAnkerWorkIniPath(SelectedCamera.AnkerProductCode);
        if (string.IsNullOrWhiteSpace(iniPath))
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select AnkerWork Configuration File (datainfo_A3369.ini)",
                Filter = "AnkerWork INI (datainfo_*.ini;*.ini)|datainfo_*.ini;*.ini"
            };
            if (dlg.ShowDialog() != true) return;
            iniPath = dlg.FileName;
        }

        var imported = CameraStudioService.TryParseAnkerWorkIni(iniPath, SelectedCamera);
        if (imported is null)
        {
            StatusMessage = $"Could not parse camera settings from '{iniPath}'.";
            return;
        }

        PresetNameInput = "AnkerWork Imported";
        LoadProfileIntoUiSilent(imported);
        SaveCurrentPreset();
        if (SelectedSavedPreset is not null)
        {
            ApplySavedProfile(SelectedSavedPreset.Profile);
        }

        StatusMessage = $"📥 Imported your AnkerWork settings (Focus={imported.ManualFocusValue}, FOV={imported.FovDegrees}°, Brightness={imported.Brightness}) and enabled Permanent Focus Lock!";
    }

    private void ResetHardwareImageDefaults()
    {
        if (SelectedCamera is null) return;

        Brightness = _capabilities.Brightness.IsSupported ? _capabilities.Brightness.DefaultValue : 50;
        Contrast = _capabilities.Contrast.IsSupported ? _capabilities.Contrast.DefaultValue : 50;
        Saturation = _capabilities.Saturation.IsSupported ? _capabilities.Saturation.DefaultValue : 50;
        Sharpness = _capabilities.Sharpness.IsSupported ? _capabilities.Sharpness.DefaultValue : 50;
        Gamma = _capabilities.Gamma.IsSupported ? _capabilities.Gamma.DefaultValue : 400;
        OptimizeBrightnessHdr = false;
        AutoWhiteBalance = true;
        AutoExposure = true;
        AutoFocus = true;
        if (_capabilities.Zoom.IsSupported) HardwareZoom = _capabilities.Zoom.DefaultValue;
        if (_capabilities.Pan.IsSupported) HardwarePan = _capabilities.Pan.DefaultValue;
        if (_capabilities.Tilt.IsSupported) HardwareTilt = _capabilities.Tilt.DefaultValue;
        if (SelectedCamera.IsAnkerWebcam)
        {
            FovDegrees = 95;
        }
        AntiFlicker = CameraAntiFlickerMode.Hz60;
        StatusMessage = $"Reset all hardware sensor, focus, FOV, anti-flicker & PTZ controls to defaults on '{SelectedCamera.FriendlyName}'.";
    }

    private void ResetSoftwareColorGrading()
    {
        _suppressUpdates = true;
        try
        {
            _colorLook = CameraColorLookPreset.NaturalTrueColor;
            foreach (var c in ColorLookChips) c.IsSelected = c.Preset == _colorLook;
            _temperatureShift = 0;
            _tintShift = 0;
            _vibrance = 0;
            _exposureLift = 0;
            _highlightGain = 1.0;
            _softwareGamma = 1.0;
            _redChannelGain = 1.0;
            _greenChannelGain = 1.0;
            _blueChannelGain = 1.0;
            NotifyAllUiProperties();
        }
        finally
        {
            _suppressUpdates = false;
        }
        PushLiveIspAndScheduleSave();
        StatusMessage = "Reset software color manipulation & studio look to Natural TrueColor.";
    }

    private void ResetMaskingAndDigitalFraming()
    {
        _suppressUpdates = true;
        try
        {
            _maskShape = CameraMaskShape.None;
            foreach (var c in MaskShapeChips) c.IsSelected = c.Shape == _maskShape;
            _selectedMaskOutsideChoice = MaskOutsideChoices[0];
            _maskSizePercent = 82;
            _maskFeatherPercent = 18;
            _spotlightOutsideBrightness = 0.24;
            _maskPixelateBlockSize = 18;
            _enablePrivacyCensorZone = false;
            _greenScreenMode = CameraGreenScreenKeyMode.Off;
            foreach (var g in GreenScreenModeChips) g.IsSelected = g.Mode == _greenScreenMode;
            _selectedVirtualBgChoice = VirtualBgChoices[0];
            _ecoLowResourceAi = true;
            _chromaKeyColorHex = "#00B140";
            _greenScreenThreshold = 42;
            _greenScreenFeather = 20;
            _greenScreenSpillSuppression = 55;
            _backgroundBlurStrength = 65;
            _digitalZoomFactor = 1.0;
            _digitalPanX = 0;
            _digitalPanY = 0;
            _vignetteStrength = 0;
            _softwareMirrorHorizontal = false;
            _softwareFlipVertical = false;
            _splitBeforeAfterCompare = false;
            NotifyAllUiProperties();
        }
        finally
        {
            _suppressUpdates = false;
        }
        PushLiveIspAndScheduleSave();
        StatusMessage = "Cleared green screen, shape masking, privacy zones, and digital zoom.";
    }

    private void BrowseCustomBackgroundImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Custom Virtual Background Image",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        _selectedVirtualBgChoice = VirtualBgChoices.First(c => c.Effect == CameraVirtualBackgroundEffect.CustomImage);
        OnPropertyChanged(nameof(SelectedVirtualBgChoice));
        OnPropertyChanged(nameof(IsBokehBlurBgSelected));
        OnPropertyChanged(nameof(IsCustomImageBgSelected));

        if (_greenScreenMode == CameraGreenScreenKeyMode.Off)
        {
            GreenScreenMode = CameraGreenScreenKeyMode.AiPersonNoCloth;
        }

        CustomBackgroundImagePath = dlg.FileName;
        StatusMessage = $"🖼 Loaded custom virtual background '{Path.GetFileName(dlg.FileName)}'.";
    }

    private void LoadCustomBackgroundPixelsIntoEngine(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            _capture.SetCustomBackgroundBgraFrame(null, 0, 0);
            return;
        }

        try
        {
            var frames = AioLcdFrameRenderer.LoadRawMediaFrames(imagePath);
            if (frames.Count > 0)
            {
                var first = frames[0];
                _capture.SetCustomBackgroundBgraFrame(first.BgraPixels, first.Width, first.Height);
            }
        }
        catch
        {
            _capture.SetCustomBackgroundBgraFrame(null, 0, 0);
        }
    }

    // =========================================================================
    // Firmware & Custom Override Lab Actions
    // =========================================================================

    private void ExportAiVirtualOverrideTemplate()
    {
        if (SelectedCamera is null) return;

        var template = CameraFirmwareAndGuardianService.CreateAiReadyOverrideTemplate(
            SelectedCamera,
            BuildCurrentProfileSnapshot(_activePresetName));

        var dlg = new SaveFileDialog
        {
            Title = "Export AI-Editable Virtual Firmware Override Package",
            Filter = "WAOM Virtual Camera Firmware Override (*.waom-camfw.json)|*.waom-camfw.json|JSON (*.json)|*.json",
            FileName = $"{SelectedCamera.FriendlyName.Replace(' ', '_')}_CustomOverride.waom-camfw.json"
        };

        if (dlg.ShowDialog() != true) return;

        CameraFirmwareAndGuardianService.SaveVirtualOverrideToFile(template, dlg.FileName);
        FirmwareLabStatus = $"Exported AI-ready Virtual Firmware Override template to '{dlg.FileName}' — edit it (or customize with AI) and click 'Import .waom-camfw.json'!";
        StatusMessage = FirmwareLabStatus;
    }

    private void ImportVirtualOverridePackage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Custom / AI Virtual Camera Firmware Override (.waom-camfw.json)",
            Filter = "WAOM Virtual Camera Firmware Override (*.waom-camfw.json;*.json)|*.waom-camfw.json;*.json"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var pkg = CameraFirmwareAndGuardianService.LoadVirtualOverrideFromFile(dlg.FileName);
            var list = _savedState.SafeVirtualOverrides
                .Where(o => !o.PackageName.Equals(pkg.PackageName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.Add(pkg);

            _savedState = _savedState with { InstalledVirtualFirmwareOverrides = list };
            CameraStudioService.SaveState(_savedState);

            InstalledVirtualOverrides.Clear();
            foreach (var ov in list) InstalledVirtualOverrides.Add(ov);
            OnPropertyChanged(nameof(HasInstalledVirtualOverrides));

            if (SelectedCamera is { IsCdcRecoveryBootloader: false } cam &&
                CameraFirmwareAndGuardianService.VirtualOverrideMatchesCamera(pkg, cam))
            {
                QueueHardwareOperation("virtual_fw", () => CameraFirmwareAndGuardianService.ApplyVirtualFirmwareOverrideToHardware(cam, pkg));
            }

            if (pkg.EnforceOnEveryAppStreamOpen)
            {
                CameraFirmwareAndGuardianService.EnsureGuardianRunning();
                OnPropertyChanged(nameof(GuardianStatusBadge));
            }

            FirmwareLabStatus = $"✓ Installed & activated Virtual Firmware Override '{pkg.PackageName}' (0% flash brick risk)!";
            StatusMessage = FirmwareLabStatus;
        }
        catch (Exception ex)
        {
            FirmwareLabStatus = $"Could not load Virtual Firmware Override: {ex.Message}";
        }
    }

    private void RemoveVirtualOverride(VirtualFirmwareOverridePackage pkg)
    {
        var list = _savedState.SafeVirtualOverrides
            .Where(o => !o.PackageName.Equals(pkg.PackageName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _savedState = _savedState with { InstalledVirtualFirmwareOverrides = list };
        CameraStudioService.SaveState(_savedState);

        InstalledVirtualOverrides.Clear();
        foreach (var ov in list) InstalledVirtualOverrides.Add(ov);
        OnPropertyChanged(nameof(HasInstalledVirtualOverrides));

        FirmwareLabStatus = $"Removed Virtual Firmware Override '{pkg.PackageName}'.";
    }

    private void BrowseAndAnalyzeFirmwareBinary()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Custom or Official Camera Firmware Binary for Inspection",
            Filter = "Camera Firmware Binaries (*.bin;*.fw;*.img;*.dfu;*.pkg)|*.bin;*.fw;*.img;*.dfu;*.pkg|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            ConfirmCustomFirmwareFlashRisk = false;
            var report = CameraFirmwareAndGuardianService.AnalyzeFirmwareBinary(dlg.FileName, SelectedCamera);
            LoadedFirmwareReport = report;
            FirmwareLabStatus = report.VerdictSummary;
            StatusMessage = $"Analyzed firmware binary '{report.FileName}' ({report.FileSizeBytes:N0} B • SHA-256 {report.Sha256Hex[..12]}...).";
        }
        catch (Exception ex)
        {
            FirmwareLabStatus = $"Firmware analysis error: {ex.Message}";
        }
    }

    private void RunDryRunFirmwareProtocolCheck()
    {
        if (LoadedFirmwareReport is null) return;
        var (_, summary) = CameraFirmwareAndGuardianService.SimulateDryRunCdcPacketPlan(LoadedFirmwareReport.FilePath);
        FirmwareLabStatus = summary;
        StatusMessage = summary;
        LiveTerminalBus.Success(summary);
    }

    private async Task ExecuteAnkerCdcFirmwareFlashAsync()
    {
        if (SelectedCamera is null || LoadedFirmwareReport is null || !ConfirmCustomFirmwareFlashRisk) return;

        var cam = SelectedCamera;
        var report = LoadedFirmwareReport;

        var answer = MessageBox.Show(
            $"FLASH HARDWARE FIRMWARE TO '{cam.FriendlyName}'?\n\n" +
            $"File: {report.FileName} ({report.FileSizeBytes:N0} bytes, {report.AnkerCdcFrameCount498:N0} CDC frames)\n" +
            $"MD5: {report.Md5Hex}\n" +
            $"Entropy: {report.ShannonEntropyBitsPerByte:F2} bits/byte ({report.EntropyClassification})\n\n" +
            "CRITICAL WARNING:\n" +
            "• Do NOT unplug the USB cable during flashing.\n" +
            "• Unverified or AI-generated raw binary files that lack valid SoC bootloader headers/signatures will be rejected by the bootloader (or may require official firmware via WAOM CDC Recovery Mode).\n" +
            "• If you only want to fix Autofocus hunting, click 'No' and use WAOM's Permanent Focus-Lock Guardian or Virtual Firmware Overrides instead!\n\n" +
            "Proceed with USB-CDC Bootloader Flash now?",
            "Confirm Hardware Firmware Flash",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        StopPreviewCleanly();
        IsFlashingFirmware = true;
        FirmwareFlashPercent = 0;

        try
        {
            await _main.ExecuteManagedOperationAsync($"Flashing Firmware to {cam.FriendlyName}", async ct =>
            {
                var prog = new Progress<(double Percent, string Stage)>(p =>
                {
                    _main.RunOnUiThread(() =>
                    {
                        FirmwareFlashPercent = Math.Round(p.Percent, 1);
                        FirmwareLabStatus = p.Stage;
                        _main.SetStatusPhase("Camera Firmware Flash", p.Stage);
                    });
                });

                var (ok, msg) = await CameraFirmwareAndGuardianService.FlashAnkerCdcFirmwareAsync(cam, report.FilePath, prog, ct);
                _main.RunOnUiThread(() =>
                {
                    FirmwareLabStatus = msg;
                    StatusMessage = msg;
                });

                if (ok)
                {
                    LiveTerminalBus.Success(msg);
                }
                else
                {
                    LiveTerminalBus.Error(msg);
                }
            });
        }
        finally
        {
            IsFlashingFirmware = false;
            ConfirmCustomFirmwareFlashRisk = false;
            await RefreshCamerasAsync();
        }
    }

    private async Task ExecuteHardwareFactoryResetAsync()
    {
        if (SelectedCamera is not { IsAnkerWebcam: true } cam) return;

        var answer = MessageBox.Show(
            $"Send hardware factory reset (UVC XU CS=0x0D -> 0x0101) to '{cam.FriendlyName}'?\n\n" +
            "The camera will reboot its internal ISP settings (~5 seconds).",
            "Confirm Camera Factory Reset",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        StopPreviewCleanly();
        await _main.ExecuteManagedOperationAsync($"Factory Resetting {cam.FriendlyName}", async ct =>
        {
            bool sent = await Task.Run(() => CameraDirectShowInterop.SendAnkerFactoryReset(cam), ct);
            if (sent)
            {
                await Task.Delay(5200, ct);
            }
            _main.RunOnUiThread(() =>
            {
                StatusMessage = sent
                    ? $"Factory reset completed on '{cam.FriendlyName}'."
                    : $"Could not send factory reset to '{cam.FriendlyName}'.";
            });
        });

        await RefreshCamerasAsync();
    }

    // =========================================================================
    // UI State Loading & Binding Notification Helpers
    // =========================================================================

    private void RebuildResolutionChips(CameraHardwareCapabilities caps)
    {
        ResolutionChips.Clear();
        foreach (var r in caps.SupportedResolutions)
        {
            ResolutionChips.Add(new CameraResolutionChipViewModel(r, r.Tier == _selectedResolutionTier));
        }
    }

    private SavedCameraProfile? FindCurrentCameraBootPreset() =>
        SelectedCamera is null
            ? null
            : _savedState.SafePresets.FirstOrDefault(p => p.IsStartupDefault && p.BelongsToCamera(SelectedCamera));

    private void NotifyBootDefaultBindings()
    {
        OnPropertyChanged(nameof(IsSelectedPresetBootDefault));
        OnPropertyChanged(nameof(StartupPresetButtonText));
        OnPropertyChanged(nameof(HasCurrentCameraBootDefault));
        OnPropertyChanged(nameof(CurrentCameraBootDefaultBadge));
    }

    private void RefreshSavedPresetsForSelectedCamera()
    {
        SavedPresets.Clear();
        SelectedSavedPreset = null;

        if (SelectedCamera is null)
        {
            OnPropertyChanged(nameof(HasSavedPresets));
            NotifyBootDefaultBindings();
            return;
        }

        var matching = _savedState.SafePresets
            .Where(p => p.MatchesCameraForPresetList(SelectedCamera))
            .OrderByDescending(p => p.IsStartupDefault && p.BelongsToCamera(SelectedCamera))
            .ThenBy(p => p.ProfileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var p in matching)
        {
            bool isSel = p.ProfileName.Equals(_activePresetName, StringComparison.OrdinalIgnoreCase);
            bool isBoot = p.IsStartupDefault && p.BelongsToCamera(SelectedCamera);
            var chip = new SavedCameraPresetChipViewModel(p, isSel, isBoot);
            SavedPresets.Add(chip);
            if (isSel) SelectedSavedPreset = chip;
        }

        OnPropertyChanged(nameof(HasSavedPresets));
        NotifyBootDefaultBindings();
        DeleteSavedPresetCommand?.RaiseCanExecuteChanged();
    }

    private void LoadProfileIntoUiSilent(SavedCameraProfile p)
    {
        _suppressUpdates = true;
        try
        {
            _selectedResolutionTier = p.PreferredResolution;
            foreach (var r in ResolutionChips) r.IsSelected = r.Option.Tier == _selectedResolutionTier;
            if (ResolutionChips.Count > 0 && !ResolutionChips.Any(r => r.IsSelected))
            {
                ResolutionChips[^1].IsSelected = true;
                _selectedResolutionTier = ResolutionChips[^1].Option.Tier;
            }

            _fovDegrees = p.FovDegrees is 65 or 78 or 95 ? p.FovDegrees : 95;
            _antiFlicker = p.AntiFlicker;
            _brightness = Math.Clamp(p.Brightness, BrightnessMin, BrightnessMax);
            _contrast = Math.Clamp(p.Contrast, ContrastMin, ContrastMax);
            _saturation = Math.Clamp(p.Saturation, SaturationMin, SaturationMax);
            _sharpness = Math.Clamp(p.Sharpness, SharpnessMin, SharpnessMax);
            _gamma = Math.Clamp(p.Gamma, GammaMin, GammaMax);
            _optimizeBrightnessHdr = p.OptimizeBrightnessHdr;
            _autoWhiteBalance = p.AutoWhiteBalance;
            _manualWhiteBalanceKelvin = Math.Clamp(p.ManualWhiteBalanceKelvin, WhiteBalanceMin, WhiteBalanceMax);
            _autoFocus = p.AutoFocus;
            _manualFocusValue = Math.Clamp(p.ManualFocusValue, FocusMin, FocusMax);
            _lockFocusGuardian = p.LockFocusGuardian;
            _autoExposure = p.AutoExposure;
            _manualExposureValue = Math.Clamp(p.ManualExposureValue, ExposureMin, ExposureMax);
            _hardwareZoom = Math.Clamp(p.HardwareZoom, ZoomMin, ZoomMax);
            _hardwarePan = Math.Clamp(p.HardwarePan, PanMin, PanMax);
            _hardwareTilt = Math.Clamp(p.HardwareTilt, TiltMin, TiltMax);
            _hardwareHorizontalFlip = p.HardwareHorizontalFlip;
            _micPickupMode = p.MicPickupMode;

            var isp = p.SafeIsp;
            _colorLook = isp.ColorLook;
            foreach (var c in ColorLookChips) c.IsSelected = c.Preset == _colorLook;
            _temperatureShift = isp.TemperatureShift;
            _tintShift = isp.TintShift;
            _vibrance = isp.Vibrance;
            _exposureLift = isp.ExposureLift;
            _highlightGain = isp.HighlightGain;
            _softwareGamma = isp.SoftwareGamma;
            _redChannelGain = isp.RedChannelGain;
            _greenChannelGain = isp.GreenChannelGain;
            _blueChannelGain = isp.BlueChannelGain;
            _vignetteStrength = isp.VignetteStrength;
            _digitalZoomFactor = isp.DigitalZoomFactor;
            _digitalPanX = isp.DigitalPanX;
            _digitalPanY = isp.DigitalPanY;
            _softwareMirrorHorizontal = isp.SoftwareMirrorHorizontal;
            _softwareFlipVertical = isp.SoftwareFlipVertical;
            _splitBeforeAfterCompare = isp.SplitBeforeAfterCompare;

            _maskShape = isp.MaskShape;
            foreach (var m in MaskShapeChips) m.IsSelected = m.Shape == _maskShape;
            _selectedMaskOutsideChoice = MaskOutsideChoices.FirstOrDefault(c => c.Mode == isp.MaskOutsideMode) ?? MaskOutsideChoices[0];
            _maskSizePercent = isp.MaskSizePercent;
            _maskFeatherPercent = isp.MaskFeatherPercent;
            _spotlightOutsideBrightness = isp.SpotlightOutsideBrightness;
            _maskPixelateBlockSize = isp.MaskPixelateBlockSize;
            _showMaskAccentBorder = isp.ShowMaskAccentBorder;
            _maskBorderColorHex = isp.MaskBorderColorHex;

            _enablePrivacyCensorZone = isp.EnablePrivacyCensorZone;
            _privacyZoneSolidBlackout = isp.PrivacyZoneSolidBlackout;
            _privacyZoneLeftPercent = isp.PrivacyZoneLeftPercent;
            _privacyZoneTopPercent = isp.PrivacyZoneTopPercent;
            _privacyZoneWidthPercent = isp.PrivacyZoneWidthPercent;
            _privacyZoneHeightPercent = isp.PrivacyZoneHeightPercent;

            _greenScreenMode = isp.GreenScreenMode;
            foreach (var g in GreenScreenModeChips) g.IsSelected = g.Mode == _greenScreenMode;
            _selectedVirtualBgChoice = VirtualBgChoices.FirstOrDefault(c => c.Effect == isp.VirtualBackgroundEffect) ?? VirtualBgChoices[0];
            _ecoLowResourceAi = isp.EcoLowResourceAi;
            _chromaKeyColorHex = string.IsNullOrWhiteSpace(isp.ChromaKeyColorHex) ? "#00B140" : isp.ChromaKeyColorHex;
            _greenScreenThreshold = isp.GreenScreenThreshold;
            _greenScreenFeather = isp.GreenScreenFeather;
            _greenScreenSpillSuppression = isp.GreenScreenSpillSuppression;
            _backgroundBlurStrength = isp.BackgroundBlurStrength;
            _customBackgroundImagePath = isp.CustomBackgroundImagePath ?? string.Empty;
            LoadCustomBackgroundPixelsIntoEngine(_customBackgroundImagePath);

            _capture.UpdateLiveIspSettings(BuildCurrentIspSettings());
            NotifyAllUiProperties();
        }
        finally
        {
            _suppressUpdates = false;
        }
    }

    private void NotifyAllCapabilityRangeProperties()
    {
        OnPropertyChanged(nameof(SupportsAnkerDirectionalMic));
        OnPropertyChanged(nameof(FocusMin));
        OnPropertyChanged(nameof(FocusMax));
        OnPropertyChanged(nameof(IsFocusSupported));
        OnPropertyChanged(nameof(ZoomMin));
        OnPropertyChanged(nameof(ZoomMax));
        OnPropertyChanged(nameof(PanMin));
        OnPropertyChanged(nameof(PanMax));
        OnPropertyChanged(nameof(TiltMin));
        OnPropertyChanged(nameof(TiltMax));
        OnPropertyChanged(nameof(BrightnessMin));
        OnPropertyChanged(nameof(BrightnessMax));
        OnPropertyChanged(nameof(ContrastMin));
        OnPropertyChanged(nameof(ContrastMax));
        OnPropertyChanged(nameof(SaturationMin));
        OnPropertyChanged(nameof(SaturationMax));
        OnPropertyChanged(nameof(SharpnessMin));
        OnPropertyChanged(nameof(SharpnessMax));
        OnPropertyChanged(nameof(GammaMin));
        OnPropertyChanged(nameof(GammaMax));
        OnPropertyChanged(nameof(WhiteBalanceMin));
        OnPropertyChanged(nameof(WhiteBalanceMax));
        OnPropertyChanged(nameof(ExposureMin));
        OnPropertyChanged(nameof(ExposureMax));
    }

    private void NotifyAllUiProperties()
    {
        OnPropertyChanged(string.Empty);
    }

    private void OnCameraSystemPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume || SelectedCamera is null || SelectedCamera.IsCdcRecoveryBootloader)
        {
            return;
        }

        var cam = SelectedCamera;
        var profile = BuildCurrentProfileSnapshot(_activePresetName);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2600).ConfigureAwait(false);
                CameraStudioService.ApplyHardwareProfileToCamera(cam, profile);
                LiveTerminalBus.Info($"Re-applied Camera Studio profile to '{cam.FriendlyName}' after system wake.");
            }
            catch { }
        });
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnCameraSystemPowerModeChanged;
        _main.PropertyChanged -= OnMainPropertyChanged;
        bool dirty = _diskSaveTimer.IsEnabled || _stateDirty;
        _diskSaveTimer.Stop();
        CameraFirmwareAndGuardianService.SetManualCalibrationSuppression(false);
        if (dirty && SelectedCamera is not null && !SelectedCamera.IsCdcRecoveryBootloader)
        {
            try
            {
                var currentSnap = BuildCurrentProfileSnapshot(_activePresetName);
                var nextLast = _savedState.SafeLastStates.Where(s => !s.BelongsToCamera(SelectedCamera)).ToList();
                nextLast.Add(currentSnap);
                _savedState = _savedState with { LastActiveDeviceStates = nextLast };
                _stateDirty = false;
                CameraStudioService.SaveState(_savedState);
            }
            catch { }
        }
        _capture.Dispose();
    }
}
