using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record AioLcdSensorOption(string Label, AioLcdSensorKind Kind);
public sealed record AioLcdFitModeOption(string Label, AioLcdImageFitMode Value);
public sealed record AioLcdWireFormatOption(string Label, AioLcdWirePixelFormat Value);
public sealed record AioLcdDitherOption(string Label, AioLcdDitherMode Value);

public sealed class AioLcdWidgetItemViewModel : ObservableObject
{
    private readonly AioLcdWidgetConfig _config;
    private readonly Action _onChanged;

    private bool _isSelected;
    private string _previewLabelText = string.Empty;
    private string _previewValueText = string.Empty;
    private string _previewText = string.Empty;

    private Brush _textBrush = Brushes.White;
    private Brush _labelBrush = Brushes.LightSkyBlue;
    private Brush _outlineBrush = Brushes.Black;
    private Brush _cardBackgroundBrush = Brushes.Transparent;
    private Brush _cardBorderBrush = Brushes.Transparent;

    public AioLcdWidgetItemViewModel(AioLcdWidgetConfig config, Action onChanged)
    {
        _config = config;
        _onChanged = onChanged;
        RebuildBrushes();
    }

    public AioLcdWidgetConfig Config => _config;
    public string Id => _config.Id;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string Title
    {
        get => _config.Title;
        set
        {
            if (_config.Title != value)
            {
                _config.Title = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public AioLcdSensorKind SensorKind
    {
        get => _config.SensorKind;
        set
        {
            if (_config.SensorKind != value)
            {
                _config.SensorKind = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SensorKindDisplayName));
                OnPropertyChanged(nameof(IsCustomTextSensor));
                _onChanged();
            }
        }
    }

    public string SensorKindDisplayName => AioLcdStudioViewModel.GetSensorDisplayName(_config.SensorKind);
    public bool IsCustomTextSensor => _config.SensorKind == AioLcdSensorKind.CustomText;

    public bool IsVisible
    {
        get => _config.IsVisible;
        set
        {
            if (_config.IsVisible != value)
            {
                _config.IsVisible = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public int ZIndex
    {
        get => _config.ZIndex;
        set
        {
            if (_config.ZIndex != value)
            {
                _config.ZIndex = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public double X
    {
        get => _config.X;
        set
        {
            double clamped = Math.Round(value, 1);
            if (Math.Abs(_config.X - clamped) > 0.01)
            {
                _config.X = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BoundsSummary));
                _onChanged();
            }
        }
    }

    public double Y
    {
        get => _config.Y;
        set
        {
            double clamped = Math.Round(value, 1);
            if (Math.Abs(_config.Y - clamped) > 0.01)
            {
                _config.Y = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BoundsSummary));
                _onChanged();
            }
        }
    }

    public double Width
    {
        get => _config.Width;
        set
        {
            double clamped = Math.Max(16.0, Math.Round(value, 1));
            if (Math.Abs(_config.Width - clamped) > 0.01)
            {
                _config.Width = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BoundsSummary));
                _onChanged();
            }
        }
    }

    public double Height
    {
        get => _config.Height;
        set
        {
            double clamped = Math.Max(14.0, Math.Round(value, 1));
            if (Math.Abs(_config.Height - clamped) > 0.01)
            {
                _config.Height = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BoundsSummary));
                _onChanged();
            }
        }
    }

    public string BoundsSummary => $"{_config.X:0}, {_config.Y:0}  •  {_config.Width:0}×{_config.Height:0}";

    public string CustomText
    {
        get => _config.CustomText;
        set
        {
            if (_config.CustomText != value)
            {
                _config.CustomText = value ?? string.Empty;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string LabelPrefix
    {
        get => _config.LabelPrefix;
        set
        {
            if (_config.LabelPrefix != value)
            {
                _config.LabelPrefix = value ?? string.Empty;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public bool ShowLabel
    {
        get => _config.ShowLabel;
        set
        {
            if (_config.ShowLabel != value)
            {
                _config.ShowLabel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PreviewLabelSpacer));
                _onChanged();
            }
        }
    }

    public bool ShowUnit
    {
        get => _config.ShowUnit;
        set
        {
            if (_config.ShowUnit != value)
            {
                _config.ShowUnit = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public bool Use24HourClock
    {
        get => _config.Use24HourClock;
        set
        {
            if (_config.Use24HourClock != value)
            {
                _config.Use24HourClock = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public bool ShowSeconds
    {
        get => _config.ShowSeconds;
        set
        {
            if (_config.ShowSeconds != value)
            {
                _config.ShowSeconds = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string TextAlignment
    {
        get => _config.TextAlignment;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "Center" : value;
            if (_config.TextAlignment != normalized)
            {
                _config.TextAlignment = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WpfTextAlignment));
                OnPropertyChanged(nameof(WpfHorizontalAlignment));
                _onChanged();
            }
        }
    }

    public TextAlignment WpfTextAlignment => _config.TextAlignment?.Trim().ToUpperInvariant() switch
    {
        "LEFT" => System.Windows.TextAlignment.Left,
        "RIGHT" => System.Windows.TextAlignment.Right,
        _ => System.Windows.TextAlignment.Center
    };

    public HorizontalAlignment WpfHorizontalAlignment => _config.TextAlignment?.Trim().ToUpperInvariant() switch
    {
        "LEFT" => HorizontalAlignment.Left,
        "RIGHT" => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Center
    };

    public AioLcdWidgetDisplayMode DisplayMode
    {
        get => _config.DisplayMode;
        set
        {
            if (_config.DisplayMode != value)
            {
                _config.DisplayMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsBoxedCard));
                OnPropertyChanged(nameof(IsTextOnly));
                RebuildBrushes();
                OnPropertyChanged(nameof(CardBorderThickness));
                OnPropertyChanged(nameof(WpfCornerRadius));
                _onChanged();
            }
        }
    }

    public bool IsBoxedCard
    {
        get => _config.DisplayMode == AioLcdWidgetDisplayMode.BoxedCard;
        set
        {
            if (value)
            {
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard;
            }
        }
    }

    public bool IsTextOnly
    {
        get => _config.DisplayMode == AioLcdWidgetDisplayMode.TextOnly;
        set
        {
            if (value)
            {
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly;
            }
        }
    }

    public string FontFamily
    {
        get => _config.FontFamily;
        set
        {
            if (_config.FontFamily != value && !string.IsNullOrWhiteSpace(value))
            {
                _config.FontFamily = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WpfFontFamily));
                _onChanged();
            }
        }
    }

    public FontFamily WpfFontFamily
    {
        get
        {
            try { return new FontFamily(_config.FontFamily); }
            catch { return new FontFamily("Segoe UI"); }
        }
    }

    public double FontSize
    {
        get => _config.FontSize;
        set
        {
            double clamped = Math.Clamp(value, 8.0, 120.0);
            if (Math.Abs(_config.FontSize - clamped) > 0.01)
            {
                _config.FontSize = clamped;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string FontWeight
    {
        get => _config.FontWeight;
        set
        {
            if (_config.FontWeight != value && !string.IsNullOrWhiteSpace(value))
            {
                _config.FontWeight = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WpfFontWeight));
                _onChanged();
            }
        }
    }

    public FontWeight WpfFontWeight => _config.FontWeight?.Trim().ToUpperInvariant() switch
    {
        "NORMAL" or "REGULAR" => FontWeights.Normal,
        "MEDIUM" => FontWeights.Medium,
        "SEMIBOLD" or "SEMI-BOLD" => FontWeights.SemiBold,
        "EXTRABOLD" or "EXTRA-BOLD" => FontWeights.ExtraBold,
        _ => FontWeights.Bold
    };

    public string TextColorHex
    {
        get => _config.TextColorHex;
        set
        {
            if (_config.TextColorHex != value)
            {
                _config.TextColorHex = value ?? "#FFFFFF";
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public string LabelColorHex
    {
        get => _config.LabelColorHex;
        set
        {
            if (_config.LabelColorHex != value)
            {
                _config.LabelColorHex = value ?? "#93C5FD";
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public bool EnableTextOutline
    {
        get => _config.EnableTextOutline;
        set
        {
            if (_config.EnableTextOutline != value)
            {
                _config.EnableTextOutline = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string OutlineColorHex
    {
        get => _config.OutlineColorHex;
        set
        {
            if (_config.OutlineColorHex != value)
            {
                _config.OutlineColorHex = value ?? "#000000";
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public double OutlineThickness
    {
        get => _config.OutlineThickness;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 8.0);
            if (Math.Abs(_config.OutlineThickness - clamped) > 0.01)
            {
                _config.OutlineThickness = clamped;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public bool EnableTextShadow
    {
        get => _config.EnableTextShadow;
        set
        {
            if (_config.EnableTextShadow != value)
            {
                _config.EnableTextShadow = value;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string ShadowColorHex
    {
        get => _config.ShadowColorHex;
        set
        {
            if (_config.ShadowColorHex != value)
            {
                _config.ShadowColorHex = value ?? "#CC000000";
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public double ShadowBlur
    {
        get => _config.ShadowBlur;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 16.0);
            if (Math.Abs(_config.ShadowBlur - clamped) > 0.01)
            {
                _config.ShadowBlur = clamped;
                OnPropertyChanged();
                _onChanged();
            }
        }
    }

    public string BackgroundColorHex
    {
        get => _config.BackgroundColorHex;
        set
        {
            if (_config.BackgroundColorHex != value)
            {
                _config.BackgroundColorHex = value ?? "#0F172A";
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public double BackgroundOpacity
    {
        get => _config.BackgroundOpacity;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_config.BackgroundOpacity - clamped) > 0.005)
            {
                _config.BackgroundOpacity = clamped;
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public double BorderWidth
    {
        get => _config.BorderWidth;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 8.0);
            if (Math.Abs(_config.BorderWidth - clamped) > 0.01)
            {
                _config.BorderWidth = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CardBorderThickness));
                _onChanged();
            }
        }
    }

    public string BorderColorHex
    {
        get => _config.BorderColorHex;
        set
        {
            if (_config.BorderColorHex != value)
            {
                _config.BorderColorHex = value ?? "#38BDF8";
                OnPropertyChanged();
                RebuildBrushes();
                _onChanged();
            }
        }
    }

    public double CornerRadius
    {
        get => _config.CornerRadius;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 48.0);
            if (Math.Abs(_config.CornerRadius - clamped) > 0.01)
            {
                _config.CornerRadius = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WpfCornerRadius));
                _onChanged();
            }
        }
    }

    public double Padding
    {
        get => _config.Padding;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 32.0);
            if (Math.Abs(_config.Padding - clamped) > 0.01)
            {
                _config.Padding = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WpfPadding));
                _onChanged();
            }
        }
    }

    public Thickness CardBorderThickness => IsBoxedCard ? new Thickness(_config.BorderWidth) : new Thickness(0);
    public CornerRadius WpfCornerRadius => IsBoxedCard ? new CornerRadius(_config.CornerRadius) : new CornerRadius(0);
    public Thickness WpfPadding => new(_config.Padding);

    public Brush TextBrush
    {
        get => _textBrush;
        private set => SetProperty(ref _textBrush, value);
    }

    public Brush LabelBrush
    {
        get => _labelBrush;
        private set => SetProperty(ref _labelBrush, value);
    }

    public Brush OutlineBrush
    {
        get => _outlineBrush;
        private set => SetProperty(ref _outlineBrush, value);
    }

    public Brush CardBackgroundBrush
    {
        get => _cardBackgroundBrush;
        private set => SetProperty(ref _cardBackgroundBrush, value);
    }

    public Brush CardBorderBrush
    {
        get => _cardBorderBrush;
        private set => SetProperty(ref _cardBorderBrush, value);
    }

    public string PreviewLabelText
    {
        get => _previewLabelText;
        private set
        {
            if (SetProperty(ref _previewLabelText, value))
            {
                OnPropertyChanged(nameof(PreviewLabelSpacer));
            }
        }
    }

    public string PreviewLabelSpacer => !string.IsNullOrEmpty(_previewLabelText) ? " " : string.Empty;

    public string PreviewValueText
    {
        get => _previewValueText;
        private set => SetProperty(ref _previewValueText, value);
    }

    public string PreviewText
    {
        get => _previewText;
        private set => SetProperty(ref _previewText, value);
    }

    public void UpdateTelemetryPreview(HardwareTelemetrySnapshot telemetry, bool useFahrenheit, DateTime now)
    {
        var (label, valueText, fullText) = AioLcdLayoutPreset.FormatWidgetTelemetry(
            _config,
            telemetry,
            useFahrenheit,
            now);

        PreviewLabelText = label;
        PreviewValueText = valueText;
        PreviewText = fullText;
    }

    private void RebuildBrushes()
    {
        TextBrush = MakeFrozenBrush(_config.TextColorHex, 1.0, Colors.White);
        LabelBrush = MakeFrozenBrush(_config.LabelColorHex, 1.0, Color.FromRgb(147, 197, 253));
        OutlineBrush = MakeFrozenBrush(_config.OutlineColorHex, 1.0, Colors.Black);

        if (IsBoxedCard)
        {
            CardBackgroundBrush = MakeFrozenBrush(_config.BackgroundColorHex, _config.BackgroundOpacity, Color.FromRgb(15, 23, 42));
            CardBorderBrush = MakeFrozenBrush(_config.BorderColorHex, 1.0, Color.FromRgb(56, 189, 248));
        }
        else
        {
            CardBackgroundBrush = Brushes.Transparent;
            CardBorderBrush = Brushes.Transparent;
        }
    }

    private static Brush MakeFrozenBrush(string? hex, double opacityMultiplier, Color fallback)
    {
        byte a = 255;
        byte r = fallback.R;
        byte g = fallback.G;
        byte b = fallback.B;

        if (AioLcdPixelPipeline.TryParseHexColor(hex, out byte pa, out byte pr, out byte pg, out byte pb))
        {
            a = pa;
            r = pr;
            g = pg;
            b = pb;
        }

        byte effectiveA = (byte)Math.Clamp(Math.Round(a * Math.Clamp(opacityMultiplier, 0.0, 1.0)), 0, 255);
        var brush = new SolidColorBrush(Color.FromArgb(effectiveA, r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class AioLcdStudioViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _shell;
    private readonly AioLcdService _lcdService;
    private readonly HardwareSensorService _sensorService;

    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly SemaphoreSlim _wakeupSignal = new(0, 1);
    private CancellationTokenSource? _resampleCts;
    private CancellationTokenSource? _streamCts;

    private AioLcdLayoutPreset _activePreset;
    private volatile AioLcdLayoutPreset _cachedRenderSnapshot;
    private volatile bool _renderSnapshotDirty = true;
    private AioLcdLayoutPreset? _selectedPreset;
    private AioLcdWidgetItemViewModel? _selectedWidget;
    private AioLcdSensorOption _selectedNewSensorKind;

    private volatile List<CompositedBgraFrame> _rawFrames = [];
    private volatile List<CompositedBgraFrame> _resampledFrames = [];
    private volatile byte[]? _cachedOverlayPbgra;
    private volatile bool _overlayDirty = true;
    private volatile bool _previewDirty = true;
    private volatile bool _isActiveView;
    private volatile bool _forceImmediateTelemetry;
    private volatile int _streamRefreshIntervalMs = 450;
    private string? _pendingMediaPath;
    private int _mediaLoadGeneration;
    private bool _disposed;

    private WriteableBitmap? _reusablePreviewBitmap;
    private byte[]? _previewScratchBgra;

    private HardwareTelemetrySnapshot _latestTelemetry;
    private string _lastOverlaySignature = string.Empty;

    private bool _isConnected;
    private bool _isStreaming;
    private bool _isHardwareBusy;
    private string _deviceTitle = "AIO LCD Not Connected";
    private string _hardwareSpecText = "Supports Thermalright / ChiZhu USB LCDs (VID_87AD:70DB) — 320×320 RGB565 & JPEG";
    private string _statusMessage = "Design your 320×320 layout, then click 'Detect LCD' to stream live over WinUSB.";
    private string _liveSensorReadoutText = "Reading live CPU / GPU / Pump sensors...";
    private int _canvasWidth = 320;
    private int _canvasHeight = 320;
    private BitmapSource? _backgroundMediaPreview;

    private bool _snapToGuides = true;
    private int _gridStep = 8;
    private bool _showCircularBezelGuide;
    private bool _showVerticalCenterGuide;
    private bool _showHorizontalCenterGuide;
    private bool _showWireAccuratePreview = true;
    private string _presetNameInput = string.Empty;
    private string _mediaFileLabel = "No background image/GIF (OLED dark fill)";
    private string _launchDefaultPresetSummary = "Launch Default: Not set";
    private bool _isCurrentPresetLaunchDefault;

    public static IReadOnlyList<AioLcdSensorOption> SensorKindOptions { get; } =
    [
        new("CPU Temp", AioLcdSensorKind.CpuTemp),
        new("CPU Load", AioLcdSensorKind.CpuLoad),
        new("CPU Package Power", AioLcdSensorKind.CpuPowerWatts),
        new("CPU Clock", AioLcdSensorKind.CpuClockGhz),
        new("GPU Temp", AioLcdSensorKind.GpuTemp),
        new("GPU Load", AioLcdSensorKind.GpuLoad),
        new("GPU Power", AioLcdSensorKind.GpuPowerWatts),
        new("GPU Hotspot", AioLcdSensorKind.GpuHotspotTemp),
        new("GPU Fan RPM", AioLcdSensorKind.GpuFanRpm),
        new("RAM Usage %", AioLcdSensorKind.RamUsagePercent),
        new("RAM Used GB", AioLcdSensorKind.RamUsedGb),
        new("Pump RPM", AioLcdSensorKind.PumpRpm),
        new("Fan RPM", AioLcdSensorKind.FanRpm),
        new("Live Clock", AioLcdSensorKind.LiveClock),
        new("Live Date", AioLcdSensorKind.LiveDate),
        new("Custom Text", AioLcdSensorKind.CustomText)
    ];

    public static IReadOnlyList<string> FontFamilyOptions { get; } =
    [
        "Segoe UI",
        "Cascadia Mono",
        "Consolas",
        "Bahnschrift",
        "Impact",
        "Trebuchet MS",
        "Arial",
        "Verdana"
    ];

    public static IReadOnlyList<string> FontWeightOptions { get; } =
    [
        "Normal",
        "Medium",
        "SemiBold",
        "Bold",
        "ExtraBold"
    ];

    public static IReadOnlyList<string> TextAlignmentOptions { get; } = ["Left", "Center", "Right"];

    public static IReadOnlyList<AioLcdFitModeOption> FitModeOptions { get; } =
    [
        new("Cover / Fill (Crop edges)", AioLcdImageFitMode.Cover),
        new("Contain / Fit (Show full)", AioLcdImageFitMode.Contain),
        new("Stretch to Screen", AioLcdImageFitMode.Stretch)
    ];

    public static IReadOnlyList<int> RotationOptions { get; } = [0, 90, 180, 270];

    public static IReadOnlyList<AioLcdWireFormatOption> WireFormatOptions { get; } =
    [
        new("Auto (Big-Endian PM=32)", AioLcdWirePixelFormat.Auto),
        new("RGB565 Big-Endian (>H)", AioLcdWirePixelFormat.Rgb565BigEndian),
        new("RGB565 Little-Endian (<H)", AioLcdWirePixelFormat.Rgb565LittleEndian),
        new("BGR565 Big-Endian", AioLcdWirePixelFormat.Bgr565BigEndian),
        new("BGR565 Little-Endian", AioLcdWirePixelFormat.Bgr565LittleEndian)
    ];

    public static IReadOnlyList<AioLcdDitherOption> DitherModeOptions { get; } =
    [
        new("Bayer 4×4 Ordered", AioLcdDitherMode.OrderedBayer4x4),
        new("Floyd-Steinberg", AioLcdDitherMode.FloydSteinberg),
        new("None (Nearest 565)", AioLcdDitherMode.None)
    ];

    public static IReadOnlyList<string> QuickColorSwatches { get; } =
    [
        "#FFFFFF",
        "#38BDF8",
        "#34D399",
        "#FBBF24",
        "#F87171",
        "#C084FC",
        "#F472B6",
        "#000000",
        "#0F172A"
    ];

    public AioLcdStudioViewModel(MainViewModel shell, AioLcdService lcdService, HardwareSensorService sensorService)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _lcdService = lcdService ?? throw new ArgumentNullException(nameof(lcdService));
        _sensorService = sensorService ?? throw new ArgumentNullException(nameof(sensorService));

        _selectedNewSensorKind = SensorKindOptions[0];
        _latestTelemetry = new HardwareTelemetrySnapshot("CPU", null, null, "GPU", null, null, null, DateTimeOffset.UtcNow);

        Widgets = [];
        SavedPresets = [];

        // Hardware & streaming commands
        ConnectLcdCommand = new AsyncRelayCommand(ConnectLcdAsync, () => !_isHardwareBusy, _shell.HandleUnhandledError);
        StartStreamCommand = new RelayCommand(StartStream, () => IsConnected && !IsStreaming);
        StopStreamCommand = new RelayCommand(() => StopStream(updateStatus: true), () => IsStreaming);
        PushSingleFrameCommand = new AsyncRelayCommand(PushSingleFrameAsync, () => IsConnected && !_isHardwareBusy, _shell.HandleUnhandledError);
        StopVendorBloatCommand = new AsyncRelayCommand(StopVendorBloatAsync, () => !_isHardwareBusy, _shell.HandleUnhandledError);

        // Widget management commands
        AddWidgetCommand = new RelayCommand(AddWidget);
        RemoveSelectedWidgetCommand = new RelayCommand(RemoveSelectedWidget, () => SelectedWidget is not null);
        DuplicateSelectedWidgetCommand = new RelayCommand(DuplicateSelectedWidget, () => SelectedWidget is not null);
        MoveLayerUpCommand = new RelayCommand(MoveLayerUp, () => SelectedWidget is not null);
        MoveLayerDownCommand = new RelayCommand(MoveLayerDown, () => SelectedWidget is not null);
        BringToFrontCommand = new RelayCommand(BringToFront, () => SelectedWidget is not null);
        SendToBackCommand = new RelayCommand(SendToBack, () => SelectedWidget is not null);
        CenterWidgetHorizontallyCommand = new RelayCommand(CenterWidgetHorizontally, () => SelectedWidget is not null);
        CenterWidgetVerticallyCommand = new RelayCommand(CenterWidgetVertically, () => SelectedWidget is not null);

        // Media, transform & calibration commands
        ChooseMediaCommand = new RelayCommand(ChooseMedia);
        ClearMediaCommand = new RelayCommand(ClearMedia, () => HasMedia);
        ResetTransformCommand = new RelayCommand(ResetTransform);
        ResetCalibrationCommand = new RelayCommand(ResetCalibration);

        // Quick color swatches
        SetTextColorSwatchCommand = new RelayCommand(p =>
        {
            if (SelectedWidget is not null && p is string hex) SelectedWidget.TextColorHex = hex;
        }, _ => SelectedWidget is not null);

        SetOutlineColorSwatchCommand = new RelayCommand(p =>
        {
            if (SelectedWidget is not null && p is string hex) SelectedWidget.OutlineColorHex = hex;
        }, _ => SelectedWidget is not null);

        SetBackgroundColorSwatchCommand = new RelayCommand(p =>
        {
            if (SelectedWidget is not null && p is string hex) SelectedWidget.BackgroundColorHex = hex;
        }, _ => SelectedWidget is not null);

        SetBorderColorSwatchCommand = new RelayCommand(p =>
        {
            if (SelectedWidget is not null && p is string hex) SelectedWidget.BorderColorHex = hex;
        }, _ => SelectedWidget is not null);

        // JSON Preset commands
        SavePresetCommand = new RelayCommand(SaveCurrentPreset);
        SaveAsNewPresetCommand = new RelayCommand(SaveAsNewPreset, () => !string.IsNullOrWhiteSpace(PresetNameInput));
        DeletePresetCommand = new RelayCommand(DeleteSelectedPreset, () => SelectedPreset is not null && SavedPresets.Count > 1);
        ExportPresetJsonCommand = new RelayCommand(ExportPresetJson);
        ImportPresetJsonCommand = new RelayCommand(ImportPresetJson);
        SetAsLaunchDefaultPresetCommand = new RelayCommand(SetAsLaunchDefaultPreset);

        // Load presets & initialize active layout
        var (loadedPresets, activeId) = AioLcdPresetStore.LoadPresets();
        foreach (var preset in loadedPresets)
        {
            SavedPresets.Add(preset);
        }

        var initial = SavedPresets.FirstOrDefault(p => p.Id.Equals(activeId, StringComparison.Ordinal))
                      ?? SavedPresets.FirstOrDefault()
                      ?? AioLcdLayoutPreset.CreateBuiltInPresets()[0];

        if (SavedPresets.Count == 0)
        {
            SavedPresets.Add(initial);
        }

        var appSettings = AppSettingsService.Load();
        _streamRefreshIntervalMs = Math.Clamp(appSettings.AioLcdRefreshIntervalMs, 150, 900);

        _activePreset = initial.Clone();
        _activePreset.UseFahrenheit = appSettings.UseFahrenheitTemps;
        _cachedRenderSnapshot = _activePreset.Clone();
        _renderSnapshotDirty = false;
        _selectedPreset = initial;
        _presetNameInput = initial.Name;
        ApplyPresetToUi(_activePreset, reloadMedia: true);
        UpdateLaunchDefaultDisplay(appSettings);

        AppSettingsService.SettingsChanged += OnAppSettingsChanged;

        StartStudioBackgroundLoop();
    }

    // ── Collections & Commands ──────────────────────────────────────────────────────────

    public ObservableCollection<AioLcdWidgetItemViewModel> Widgets { get; }
    public ObservableCollection<AioLcdLayoutPreset> SavedPresets { get; }

    public AsyncRelayCommand ConnectLcdCommand { get; }
    public RelayCommand StartStreamCommand { get; }
    public RelayCommand StopStreamCommand { get; }
    public AsyncRelayCommand PushSingleFrameCommand { get; }
    public AsyncRelayCommand StopVendorBloatCommand { get; }

    public RelayCommand AddWidgetCommand { get; }
    public RelayCommand RemoveSelectedWidgetCommand { get; }
    public RelayCommand DuplicateSelectedWidgetCommand { get; }
    public RelayCommand MoveLayerUpCommand { get; }
    public RelayCommand MoveLayerDownCommand { get; }
    public RelayCommand BringToFrontCommand { get; }
    public RelayCommand SendToBackCommand { get; }
    public RelayCommand CenterWidgetHorizontallyCommand { get; }
    public RelayCommand CenterWidgetVerticallyCommand { get; }

    public RelayCommand ChooseMediaCommand { get; }
    public RelayCommand ClearMediaCommand { get; }
    public RelayCommand ResetTransformCommand { get; }
    public RelayCommand ResetCalibrationCommand { get; }

    public RelayCommand SetTextColorSwatchCommand { get; }
    public RelayCommand SetOutlineColorSwatchCommand { get; }
    public RelayCommand SetBackgroundColorSwatchCommand { get; }
    public RelayCommand SetBorderColorSwatchCommand { get; }

    public RelayCommand SavePresetCommand { get; }
    public RelayCommand SaveAsNewPresetCommand { get; }
    public RelayCommand DeletePresetCommand { get; }
    public RelayCommand ExportPresetJsonCommand { get; }
    public RelayCommand ImportPresetJsonCommand { get; }
    public RelayCommand SetAsLaunchDefaultPresetCommand { get; }

    // ── Hardware & Live Stream State ────────────────────────────────────────────────────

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

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (SetProperty(ref _isStreaming, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public string DeviceTitle
    {
        get => _deviceTitle;
        private set => SetProperty(ref _deviceTitle, value);
    }

    public string HardwareSpecText
    {
        get => _hardwareSpecText;
        private set => SetProperty(ref _hardwareSpecText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string LiveSensorReadoutText
    {
        get => _liveSensorReadoutText;
        private set => SetProperty(ref _liveSensorReadoutText, value);
    }

    public int CanvasWidth
    {
        get => _canvasWidth;
        private set
        {
            if (SetProperty(ref _canvasWidth, value))
            {
                OnPropertyChanged(nameof(HalfCanvasWidth));
            }
        }
    }

    public int CanvasHeight
    {
        get => _canvasHeight;
        private set
        {
            if (SetProperty(ref _canvasHeight, value))
            {
                OnPropertyChanged(nameof(HalfCanvasHeight));
            }
        }
    }

    public double HalfCanvasWidth => _canvasWidth * 0.5;
    public double HalfCanvasHeight => _canvasHeight * 0.5;

    public BitmapSource? BackgroundMediaPreview
    {
        get => _backgroundMediaPreview;
        private set => SetProperty(ref _backgroundMediaPreview, value);
    }

    // ── Canvas Selection & Interactive Guides ───────────────────────────────────────────

    public AioLcdWidgetItemViewModel? SelectedWidget
    {
        get => _selectedWidget;
        set
        {
            if (ReferenceEquals(_selectedWidget, value)) return;

            if (_selectedWidget is not null)
            {
                _selectedWidget.IsSelected = false;
            }

            _selectedWidget = value;

            if (_selectedWidget is not null)
            {
                _selectedWidget.IsSelected = true;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedWidget));
            RefreshCommandStates();
        }
    }

    public bool HasSelectedWidget => _selectedWidget is not null;

    public AioLcdSensorOption SelectedNewSensorKind
    {
        get => _selectedNewSensorKind;
        set => SetProperty(ref _selectedNewSensorKind, value);
    }

    public bool SnapToGuides
    {
        get => _snapToGuides;
        set => SetProperty(ref _snapToGuides, value);
    }

    public int GridStep
    {
        get => _gridStep;
        set => SetProperty(ref _gridStep, Math.Clamp(value, 2, 32));
    }

    public bool ShowCircularBezelGuide
    {
        get => _showCircularBezelGuide;
        set => SetProperty(ref _showCircularBezelGuide, value);
    }

    public bool ShowVerticalCenterGuide
    {
        get => _showVerticalCenterGuide;
        set => SetProperty(ref _showVerticalCenterGuide, value);
    }

    public bool ShowHorizontalCenterGuide
    {
        get => _showHorizontalCenterGuide;
        set => SetProperty(ref _showHorizontalCenterGuide, value);
    }

    public bool ShowWireAccuratePreview
    {
        get => _showWireAccuratePreview;
        set
        {
            if (SetProperty(ref _showWireAccuratePreview, value))
            {
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public bool UseFahrenheit
    {
        get => _activePreset.UseFahrenheit;
        set
        {
            if (_activePreset.UseFahrenheit != value)
            {
                _activePreset.UseFahrenheit = value;
                OnPropertyChanged();
                RefreshWidgetTelemetryPreviews();
                MarkOverlayDirty();
                InvalidateRenderSnapshot();
            }
        }
    }

    // ── Media, Transform & Calibration Properties ───────────────────────────────────────

    public string MediaFileLabel
    {
        get => _mediaFileLabel;
        private set => SetProperty(ref _mediaFileLabel, value);
    }

    public bool HasMedia => _rawFrames.Count > 0 || !string.IsNullOrWhiteSpace(_pendingMediaPath);

    public string BackgroundFillHex
    {
        get => _activePreset.MediaTransform.BackgroundFillHex;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "#0B0F19" : value.Trim();
            if (!string.Equals(_activePreset.MediaTransform.BackgroundFillHex, next, StringComparison.Ordinal))
            {
                _activePreset.MediaTransform.BackgroundFillHex = next;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                ScheduleMediaResample();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public AioLcdImageFitMode SelectedFitMode
    {
        get => _activePreset.MediaTransform.FitMode;
        set
        {
            if (_activePreset.MediaTransform.FitMode != value)
            {
                _activePreset.MediaTransform.FitMode = value;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                ScheduleMediaResample();
            }
        }
    }

    public double Zoom
    {
        get => _activePreset.MediaTransform.Zoom;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.5, 3.0);
            if (Math.Abs(_activePreset.MediaTransform.Zoom - clamped) > 0.001)
            {
                _activePreset.MediaTransform.Zoom = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                ScheduleMediaResample();
            }
        }
    }

    public double PanX
    {
        get => _activePreset.MediaTransform.PanX;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), -1.0, 1.0);
            if (Math.Abs(_activePreset.MediaTransform.PanX - clamped) > 0.001)
            {
                _activePreset.MediaTransform.PanX = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                ScheduleMediaResample();
            }
        }
    }

    public double PanY
    {
        get => _activePreset.MediaTransform.PanY;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), -1.0, 1.0);
            if (Math.Abs(_activePreset.MediaTransform.PanY - clamped) > 0.001)
            {
                _activePreset.MediaTransform.PanY = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                ScheduleMediaResample();
            }
        }
    }

    public int SelectedRotation
    {
        get => _activePreset.RotationDegrees;
        set
        {
            int normalized = ((value % 360) + 360) % 360;
            if (_activePreset.RotationDegrees != normalized)
            {
                _activePreset.RotationDegrees = normalized;
                OnPropertyChanged();
                UpdateComposeDimensionsFromDevice();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public double Brightness
    {
        get => _activePreset.Calibration.Brightness;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 1), -100.0, 100.0);
            if (Math.Abs(_activePreset.Calibration.Brightness - clamped) > 0.01)
            {
                _activePreset.Calibration.Brightness = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public double Contrast
    {
        get => _activePreset.Calibration.Contrast;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 1), -100.0, 100.0);
            if (Math.Abs(_activePreset.Calibration.Contrast - clamped) > 0.01)
            {
                _activePreset.Calibration.Contrast = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public double Gamma
    {
        get => _activePreset.Calibration.Gamma;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.40, 2.40);
            if (Math.Abs(_activePreset.Calibration.Gamma - clamped) > 0.001)
            {
                _activePreset.Calibration.Gamma = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public double Saturation
    {
        get => _activePreset.Calibration.Saturation;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.0, 2.0);
            if (Math.Abs(_activePreset.Calibration.Saturation - clamped) > 0.001)
            {
                _activePreset.Calibration.Saturation = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public double BackgroundDimOpacity
    {
        get => _activePreset.Calibration.BackgroundDimOpacity;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.0, 0.85);
            if (Math.Abs(_activePreset.Calibration.BackgroundDimOpacity - clamped) > 0.001)
            {
                _activePreset.Calibration.BackgroundDimOpacity = clamped;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public AioLcdWirePixelFormat SelectedWireFormat
    {
        get => _activePreset.Calibration.WireFormatOverride;
        set
        {
            if (_activePreset.Calibration.WireFormatOverride != value)
            {
                _activePreset.Calibration.WireFormatOverride = value;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    public AioLcdDitherMode SelectedDitherMode
    {
        get => _activePreset.Calibration.DitherMode;
        set
        {
            if (_activePreset.Calibration.DitherMode != value)
            {
                _activePreset.Calibration.DitherMode = value;
                OnPropertyChanged();
                InvalidateRenderSnapshot();
                _previewDirty = true;
                SignalBackgroundLoop();
            }
        }
    }

    // ── Presets ─────────────────────────────────────────────────────────────────────────

    public AioLcdLayoutPreset? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (ReferenceEquals(_selectedPreset, value)) return;
            _selectedPreset = value;
            OnPropertyChanged();

            if (value is not null)
            {
                PresetNameInput = value.Name;
                var prevMedia = _activePreset.MediaPath;
                _activePreset = value.Clone();
                _activePreset.UseFahrenheit = UseFahrenheit;

                // Preserve loaded media across preset switches if the preset itself doesn't specify one
                if (string.IsNullOrWhiteSpace(_activePreset.MediaPath) && !string.IsNullOrWhiteSpace(prevMedia))
                {
                    _activePreset.MediaPath = prevMedia;
                }

                ApplyPresetToUi(_activePreset, reloadMedia: !string.Equals(prevMedia, _activePreset.MediaPath, StringComparison.OrdinalIgnoreCase));
                PersistPresetStore();
                StatusMessage = $"Loaded layout preset '{value.Name}'.";
            }

            RefreshCommandStates();
        }
    }

    public string PresetNameInput
    {
        get => _presetNameInput;
        set
        {
            if (SetProperty(ref _presetNameInput, value))
            {
                SaveAsNewPresetCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LaunchDefaultPresetSummary
    {
        get => _launchDefaultPresetSummary;
        private set => SetProperty(ref _launchDefaultPresetSummary, value);
    }

    public bool IsCurrentPresetLaunchDefault
    {
        get => _isCurrentPresetLaunchDefault;
        private set => SetProperty(ref _isCurrentPresetLaunchDefault, value);
    }

    // ── Public Lifecycle & Helper APIs ──────────────────────────────────────────────────

    public void SetActiveViewVisibility(bool isVisible)
    {
        _isActiveView = isVisible;
        if (isVisible)
        {
            _forceImmediateTelemetry = true;
            _previewDirty = true;
            SignalBackgroundLoop();

            if (!string.IsNullOrWhiteSpace(_pendingMediaPath))
            {
                var pending = _pendingMediaPath;
                _pendingMediaPath = null;
                if (File.Exists(pending))
                {
                    _ = LoadMediaFromFileAsync(pending, announce: false);
                }
            }
        }
    }

    public async Task LoadPresetByIdOrNameAsync(string? presetId, string? presetName)
    {
        await InvokeOnDispatcherAsync(() =>
        {
            AioLcdLayoutPreset? match = null;
            if (!string.IsNullOrWhiteSpace(presetId))
            {
                match = SavedPresets.FirstOrDefault(p => p.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
            }

            if (match is null && !string.IsNullOrWhiteSpace(presetName))
            {
                match = SavedPresets.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
            }

            if (match is not null)
            {
                SelectedPreset = match;
            }
        });
    }

    public async Task AutoConnectAndStartAsync(string? defaultMediaPath)
    {
        await EnsurePendingMediaLoadedAsync();

        if (!string.IsNullOrWhiteSpace(defaultMediaPath) &&
            File.Exists(defaultMediaPath) &&
            (string.IsNullOrWhiteSpace(_activePreset.MediaPath) || !File.Exists(_activePreset.MediaPath)))
        {
            await LoadMediaFromFileAsync(defaultMediaPath, announce: false);
        }

        await ConnectLcdAsync();
    }

    public void NudgeSelectedWidget(double dx, double dy)
    {
        if (SelectedWidget is null) return;
        SelectedWidget.X = Math.Clamp(SelectedWidget.X + dx, 0.0, Math.Max(0.0, CanvasWidth - SelectedWidget.Width));
        SelectedWidget.Y = Math.Clamp(SelectedWidget.Y + dy, 0.0, Math.Max(0.0, CanvasHeight - SelectedWidget.Height));
    }

    public void NotifyWidgetGeometryCommitted()
    {
        ShowVerticalCenterGuide = false;
        ShowHorizontalCenterGuide = false;
        MarkOverlayDirty();
    }

    public static string GetSensorDisplayName(AioLcdSensorKind kind) =>
        SensorKindOptions.FirstOrDefault(o => o.Kind == kind)?.Label ?? kind.ToString();

    // ── Hardware Connection & Streaming ─────────────────────────────────────────────────

    private async Task ConnectLcdAsync()
    {
        if (_isHardwareBusy) return;
        _isHardwareBusy = true;
        RefreshCommandStates();

        try
        {
            StatusMessage = "Scanning WinUSB endpoints for AIO Watercooler LCD...";
            var (ok, msg, dev) = await Task.Run(() =>
            {
                var connected = _lcdService.TryConnect(out var status);
                return (connected, status, _lcdService.ConnectedDevice);
            });

            IsConnected = ok;
            StatusMessage = msg;

            if (ok && dev is not null)
            {
                DeviceTitle = dev.FriendlyName;
                var fmt = dev.UseRgb565 ? (dev.BigEndianRgb565 ? "RGB565-BE" : "RGB565-LE") : "JPEG";
                HardwareSpecText = $"{dev.Width}×{dev.Height} • {fmt} • PM={dev.PanelMode} SUB={dev.SubMode} • {dev.Protocol}";

                UpdateComposeDimensionsFromDevice();
                await EnsurePendingMediaLoadedAsync();

                if (_rawFrames.Count > 0)
                {
                    await ScheduleMediaResampleAsync(immediate: true);
                }

                if (!IsStreaming)
                {
                    StartStream();
                }
            }
            else
            {
                DeviceTitle = "AIO LCD Not Connected";
                HardwareSpecText = "Supports Thermalright / ChiZhu USB LCDs (VID_87AD:70DB) — 320×320 RGB565 & JPEG";
            }

            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                ok ? AuditSeverity.Success : AuditSeverity.Warning,
                "AIO LCD",
                msg));
        }
        finally
        {
            _isHardwareBusy = false;
            RefreshCommandStates();
        }
    }

    private async Task StopVendorBloatAsync()
    {
        if (_isHardwareBusy) return;
        _isHardwareBusy = true;
        RefreshCommandStates();

        try
        {
            var stopped = await Task.Run(AioLcdService.StopConflictingVendorProcesses);
            StatusMessage = stopped.Count > 0
                ? $"Stopped conflicting vendor app(s): {string.Join(", ", stopped)}. Now click 'Detect LCD'."
                : "No conflicting vendor RGB/LCD apps (TRCC, GCC, TriXX, iCUE) were running.";

            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "AIO LCD", StatusMessage));
        }
        finally
        {
            _isHardwareBusy = false;
            RefreshCommandStates();
        }
    }

    private async Task PushSingleFrameAsync()
    {
        if (!IsConnected || _isHardwareBusy) return;
        _isHardwareBusy = true;
        RefreshCommandStates();

        try
        {
            var dev = _lcdService.ConnectedDevice;
            if (dev is null) return;

            await EnsurePendingMediaLoadedAsync();

            var telemetry = await Task.Run(() => _sensorService.Capture(0));
            _latestTelemetry = telemetry;
            RefreshWidgetTelemetryPreviews();
            LiveSensorReadoutText = FormatTelemetryTicker(telemetry, UseFahrenheit);

            int composeW = CanvasWidth;
            int composeH = CanvasHeight;
            EnsureRenderSnapshotOnUi();
            var presetSnap = _cachedRenderSnapshot;
            var overlayPbgra = AioLcdFrameRenderer.RenderWidgetsOverlayPbgra(_activePreset, telemetry, composeW, composeH);
            _cachedOverlayPbgra = overlayPbgra;
            _overlayDirty = false;

            var resampled = _resampledFrames;
            byte[]? bgBgra = resampled.Count > 0 ? resampled[0].BgraPixels : null;
            int totalRot = (dev.BaseRotationDegrees + presetSnap.RotationDegrees) % 360;

            var (wirePayload, wireW, wireH) = await Task.Run(() =>
                AioLcdFrameRenderer.ComposeWirePayloadOffThread(
                    bgBgra,
                    overlayPbgra,
                    composeW,
                    composeH,
                    presetSnap,
                    dev.UseRgb565,
                    dev.BigEndianRgb565,
                    totalRot));

            var (ok, err) = await Task.Run(() =>
            {
                var sent = _lcdService.SendFrame(wirePayload, wireW, wireH, dev.UseRgb565, out var e);
                return (sent, e);
            });

            var fmt = dev.UseRgb565 ? "RGB565" : "JPEG";
            StatusMessage = ok
                ? $"Pushed 1 frame ({wirePayload.Length / 1024.0:0.0} KB {fmt}, {wireW}×{wireH}). Enable Live Stream for continuous keepalive."
                : $"Frame push failed: {err}";
        }
        finally
        {
            _isHardwareBusy = false;
            RefreshCommandStates();
        }
    }

    private void StartStream()
    {
        if (!IsConnected) return;
        StopStream(updateStatus: false);

        _streamCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);
        var ct = _streamCts.Token;
        IsStreaming = true;
        _forceImmediateTelemetry = true;
        SignalBackgroundLoop();
        StatusMessage = "Streaming live WYSIWYG layout & telemetry to AIO LCD...";

        _ = Task.Run(async () =>
        {
            int frameIdx = 0;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var dev = _lcdService.ConnectedDevice;
                    if (dev is null || !_lcdService.IsConnected)
                    {
                        RunOnDispatcher(() =>
                        {
                            IsConnected = false;
                            IsStreaming = false;
                            StatusMessage = "AIO LCD disconnected.";
                        });
                        break;
                    }

                    int composeW = CanvasWidth;
                    int composeH = CanvasHeight;

                    // Ensure widget overlay Pbgra buffer & immutable render snapshot are up-to-date on UI Dispatcher only when dirty
                    if (_overlayDirty || _renderSnapshotDirty || _cachedOverlayPbgra is null || _cachedOverlayPbgra.Length != composeW * composeH * 4)
                    {
                        await InvokeOnDispatcherAsync(() =>
                        {
                            EnsureRenderSnapshotOnUi();
                            if (_overlayDirty || _cachedOverlayPbgra is null || _cachedOverlayPbgra.Length != composeW * composeH * 4)
                            {
                                _cachedOverlayPbgra = AioLcdFrameRenderer.RenderWidgetsOverlayPbgra(
                                    _activePreset,
                                    _latestTelemetry,
                                    composeW,
                                    composeH);
                                _overlayDirty = false;
                            }
                        }, ct);
                    }

                    var frames = _resampledFrames;
                    byte[]? bgBgra = null;
                    int delayMs = _streamRefreshIntervalMs;

                    if (frames.Count > 0)
                    {
                        var frame = frames[frameIdx % frames.Count];
                        bgBgra = frame.BgraPixels;
                        delayMs = frames.Count > 1 ? Math.Clamp(frame.DelayMs, 25, 1000) : delayMs;
                        frameIdx++;
                    }

                    var presetSnap = _cachedRenderSnapshot;
                    var overlay = _cachedOverlayPbgra;
                    int totalRot = (dev.BaseRotationDegrees + presetSnap.RotationDegrees) % 360;

                    var (wirePayload, wireW, wireH) = AioLcdFrameRenderer.ComposeWirePayloadOffThread(
                        bgBgra,
                        overlay,
                        composeW,
                        composeH,
                        presetSnap,
                        dev.UseRgb565,
                        dev.BigEndianRgb565,
                        totalRot);

                    if (!_lcdService.SendFrame(wirePayload, wireW, wireH, dev.UseRgb565, out var err))
                    {
                        RunOnDispatcher(() =>
                        {
                            StatusMessage = $"Stream interrupted: {err}";
                            IsStreaming = false;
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
                    RunOnDispatcher(() =>
                    {
                        StatusMessage = $"Stream error: {ex.Message}";
                        IsStreaming = false;
                    });
                    break;
                }
            }
        }, ct);
    }

    private void StopStream(bool updateStatus)
    {
        try
        {
            _streamCts?.Cancel();
            _streamCts?.Dispose();
        }
        catch { }
        _streamCts = null;
        IsStreaming = false;

        if (updateStatus)
        {
            StatusMessage = "Stopped live AIO LCD stream.";
        }
    }

    // ── Background Preview & Telemetry Loop (0.0% Idle CPU + Zero Frame Churn) ──────────

    private void StartStudioBackgroundLoop()
    {
        var ct = _lifecycleCts.Token;

        _ = Task.Run(async () =>
        {
            int mediaFrameIdx = 0;
            long lastTelemetryMs = 0;
            long lastFrameAdvanceMs = 0;
            int currentFrameDelayMs = 100;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // True 0.0% idle sleep when AIO LCD Studio is hidden and not streaming
                    if (!_isActiveView && !IsStreaming)
                    {
                        await _wakeupSignal.WaitAsync(ct);
                        continue;
                    }

                    long nowMs = Environment.TickCount64;

                    // 1. Poll hardware telemetry once every ~800 ms ONLY while view is active or streaming
                    if (_forceImmediateTelemetry || nowMs - lastTelemetryMs >= 800)
                    {
                        _forceImmediateTelemetry = false;
                        lastTelemetryMs = nowMs;
                        var snapshot = _sensorService.Capture(700);
                        _latestTelemetry = snapshot;

                        bool activeOrStreaming = _isActiveView || IsStreaming;
                        if (activeOrStreaming)
                        {
                            bool viewVisible = _isActiveView;
                            var ticker = viewVisible ? FormatTelemetryTicker(snapshot, UseFahrenheit) : null;
                            await InvokeOnDispatcherAsync(() =>
                            {
                                if (viewVisible && ticker is not null)
                                {
                                    LiveSensorReadoutText = ticker;
                                }

                                RefreshWidgetTelemetryPreviews();
                                string sig = BuildOverlayTelemetrySignature();
                                if (!string.Equals(sig, _lastOverlaySignature, StringComparison.Ordinal))
                                {
                                    _lastOverlaySignature = sig;
                                    _overlayDirty = true;
                                }
                            }, ct);
                        }
                    }

                    // 2. Render calibrated (and optionally RGB565-simulated) canvas preview into a single reusable WriteableBitmap
                    if (_isActiveView)
                    {
                        var frames = _resampledFrames;
                        bool shouldAdvance = frames.Count > 1 && (nowMs - lastFrameAdvanceMs >= currentFrameDelayMs);
                        if (_previewDirty || shouldAdvance)
                        {
                            _previewDirty = false;
                            if (shouldAdvance)
                            {
                                mediaFrameIdx = (mediaFrameIdx + 1) % frames.Count;
                                lastFrameAdvanceMs = nowMs;
                            }

                            byte[]? bgBgra = null;
                            if (frames.Count > 0)
                            {
                                var f = frames[mediaFrameIdx % frames.Count];
                                bgBgra = f.BgraPixels;
                                currentFrameDelayMs = Math.Clamp(f.DelayMs, 25, 2000);
                            }

                            if (_renderSnapshotDirty)
                            {
                                await InvokeOnDispatcherAsync(EnsureRenderSnapshotOnUi, ct);
                            }

                            var presetSnap = _cachedRenderSnapshot;
                            int w = CanvasWidth;
                            int h = CanvasHeight;
                            int requiredBytes = checked(w * h * 4);
                            if (_previewScratchBgra is null || _previewScratchBgra.Length != requiredBytes)
                            {
                                _previewScratchBgra = new byte[requiredBytes];
                            }

                            var dev = _lcdService.ConnectedDevice;
                            bool simRgb565 = ShowWireAccuratePreview && (dev?.UseRgb565 ?? true);

                            AioLcdFrameRenderer.ComposePreviewIntoBuffer(
                                bgBgra,
                                w,
                                h,
                                presetSnap,
                                simRgb565,
                                _previewScratchBgra);

                            await InvokeOnDispatcherAsync(() => UpdateReusablePreviewBitmapOnUi(_previewScratchBgra, w, h), ct);
                        }
                    }

                    // Compute smart wakeup delay: tight GIF cadence when animating on active view, otherwise telemetry cadence (800ms)
                    int waitMs;
                    if (_isActiveView && _resampledFrames.Count > 1)
                    {
                        long elapsedFrame = Environment.TickCount64 - lastFrameAdvanceMs;
                        long remainingFrame = Math.Max(16, currentFrameDelayMs - elapsedFrame);
                        long elapsedTel = Environment.TickCount64 - lastTelemetryMs;
                        long remainingTel = Math.Max(16, 800 - elapsedTel);
                        waitMs = (int)Math.Clamp(Math.Min(remainingFrame, remainingTel), 16, 120);
                    }
                    else
                    {
                        long elapsedTel = Environment.TickCount64 - lastTelemetryMs;
                        waitMs = (int)Math.Clamp(800 - elapsedTel, 40, 800);
                    }

                    await _wakeupSignal.WaitAsync(waitMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(300, ct); } catch { break; }
                }
            }
        }, ct);
    }

    private void SignalBackgroundLoop()
    {
        if (_disposed) return;
        try
        {
            if (_wakeupSignal.CurrentCount == 0)
            {
                _wakeupSignal.Release();
            }
        }
        catch { }
    }

    private void UpdateReusablePreviewBitmapOnUi(byte[] bgraBuffer, int width, int height)
    {
        if (_reusablePreviewBitmap is null ||
            _reusablePreviewBitmap.PixelWidth != width ||
            _reusablePreviewBitmap.PixelHeight != height)
        {
            _reusablePreviewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            BackgroundMediaPreview = _reusablePreviewBitmap;
        }

        _reusablePreviewBitmap.WritePixels(new Int32Rect(0, 0, width, height), bgraBuffer, width * 4, 0);
    }

    // ── Media Loading & Debounced Lanczos-3 Resampling ──────────────────────────────────

    private void ChooseMedia()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Image or Animated GIF for AIO LCD",
            Filter = "Images & Animated GIFs (*.gif;*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp;*.webp|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _ = LoadMediaFromFileAsync(dialog.FileName, announce: true);
        }
    }

    private async Task EnsurePendingMediaLoadedAsync()
    {
        if (_rawFrames.Count == 0 && !string.IsNullOrWhiteSpace(_pendingMediaPath))
        {
            var pending = _pendingMediaPath;
            _pendingMediaPath = null;
            if (File.Exists(pending))
            {
                await LoadMediaFromFileAsync(pending, announce: false);
            }
        }
    }

    private async Task LoadMediaFromFileAsync(string filePath, bool announce)
    {
        int generation = Interlocked.Increment(ref _mediaLoadGeneration);
        try
        {
            var raw = await Task.Run(() => AioLcdFrameRenderer.LoadRawMediaFrames(filePath));
            if (generation != _mediaLoadGeneration)
            {
                return;
            }

            if (raw.Count == 0)
            {
                StatusMessage = "Could not decode any image or GIF frames from that file.";
                return;
            }

            bool hadMultiFrame = _rawFrames.Count > 1 || _resampledFrames.Count > 1;
            _pendingMediaPath = null;
            _activePreset.MediaPath = filePath;
            _rawFrames = raw;
            MediaFileLabel = $"{Path.GetFileName(filePath)} ({raw.Count} frame{(raw.Count == 1 ? "" : "s")})";
            OnPropertyChanged(nameof(HasMedia));
            ClearMediaCommand.RaiseCanExecuteChanged();
            InvalidateRenderSnapshot();

            await ScheduleMediaResampleAsync(immediate: true);

            if (hadMultiFrame)
            {
                ScheduleGentleLohCompaction();
            }

            if (announce)
            {
                StatusMessage = $"Loaded '{Path.GetFileName(filePath)}' ({raw.Count} frame{(raw.Count == 1 ? "" : "s")}).";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to load media: {ex.Message}";
        }
    }

    private void ClearMedia()
    {
        Interlocked.Increment(ref _mediaLoadGeneration);
        _resampleCts?.Cancel();
        bool hadMultiFrame = _rawFrames.Count > 1 || _resampledFrames.Count > 1;
        _pendingMediaPath = null;
        _activePreset.MediaPath = null;
        _rawFrames = [];
        _resampledFrames = [];
        MediaFileLabel = "No background image/GIF (OLED dark fill)";
        OnPropertyChanged(nameof(HasMedia));
        ClearMediaCommand.RaiseCanExecuteChanged();
        InvalidateRenderSnapshot();
        _previewDirty = true;
        SignalBackgroundLoop();
        StatusMessage = "Cleared background media.";

        if (hadMultiFrame)
        {
            ScheduleGentleLohCompaction();
        }
    }

    private void ScheduleMediaResample(bool immediate = false) =>
        _ = ScheduleMediaResampleAsync(immediate);

    private async Task ScheduleMediaResampleAsync(bool immediate = false)
    {
        try
        {
            _resampleCts?.Cancel();
            _resampleCts?.Dispose();
        }
        catch { }

        var raw = _rawFrames;
        if (raw.Count == 0)
        {
            _resampledFrames = [];
            _previewDirty = true;
            SignalBackgroundLoop();
            return;
        }

        _resampleCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);
        var ct = _resampleCts.Token;
        int dstW = CanvasWidth;
        int dstH = CanvasHeight;
        var transform = _activePreset.MediaTransform.Clone();

        await Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                {
                    await Task.Delay(45, ct);
                }

                bool hadMultiFrame = _resampledFrames.Count > 1;
                var resampled = AioLcdPixelPipeline.ResampleBatchLanczos3(raw, dstW, dstH, transform, ct);

                if (!ct.IsCancellationRequested)
                {
                    _resampledFrames = resampled;
                    _previewDirty = true;
                    SignalBackgroundLoop();
                    if (hadMultiFrame)
                    {
                        ScheduleGentleLohCompaction();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer slider change
            }
        }, ct);
    }

    private static void ScheduleGentleLohCompaction()
    {
        _ = Task.Run(() =>
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            }
            catch { }
        });
    }

    private void ResetTransform()
    {
        _activePreset.MediaTransform = new AioLcdMediaTransform();
        OnPropertyChanged(nameof(SelectedFitMode));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(BackgroundFillHex));
        SelectedRotation = 0;
        InvalidateRenderSnapshot();
        ScheduleMediaResample(immediate: true);
    }

    private void ResetCalibration()
    {
        _activePreset.Calibration = new AioLcdCalibrationSettings();
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(Gamma));
        OnPropertyChanged(nameof(Saturation));
        OnPropertyChanged(nameof(BackgroundDimOpacity));
        OnPropertyChanged(nameof(SelectedWireFormat));
        OnPropertyChanged(nameof(SelectedDitherMode));
        InvalidateRenderSnapshot();
        _previewDirty = true;
        SignalBackgroundLoop();
    }

    // ── Widget Management ───────────────────────────────────────────────────────────────

    private void AddWidget(object? param)
    {
        var kind = param is AioLcdSensorKind sk ? sk : SelectedNewSensorKind.Kind;
        int nextZ = Widgets.Count > 0 ? Widgets.Max(w => w.ZIndex) + 1 : 1;
        int offset = (Widgets.Count % 5) * 10;

        var config = new AioLcdWidgetConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = GetSensorDisplayName(kind),
            SensorKind = kind,
            IsVisible = true,
            ZIndex = nextZ,
            X = Math.Clamp((CanvasWidth - 140) * 0.5 + offset - 20, 4, Math.Max(4, CanvasWidth - 140)),
            Y = Math.Clamp((CanvasHeight - 56) * 0.5 + offset - 20, 4, Math.Max(4, CanvasHeight - 56)),
            Width = kind == AioLcdSensorKind.CustomText ? 180 : 140,
            Height = 52,
            LabelPrefix = AioLcdLayoutPreset.GetDefaultLabelPrefix(kind),
            ShowLabel = kind is not (AioLcdSensorKind.LiveClock or AioLcdSensorKind.LiveDate or AioLcdSensorKind.CustomText),
            CustomText = kind == AioLcdSensorKind.CustomText ? "WINSTATE" : string.Empty,
            DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
            FontSize = 24,
            FontWeight = "Bold",
            TextColorHex = "#FFFFFF",
            LabelColorHex = GetDefaultAccentForSensor(kind),
            BorderColorHex = GetDefaultAccentForSensor(kind),
            EnableTextOutline = true,
            OutlineColorHex = "#000000",
            OutlineThickness = 2.0,
            EnableTextShadow = true
        };

        _activePreset.Widgets.Add(config);
        var vm = new AioLcdWidgetItemViewModel(config, MarkOverlayDirty);
        vm.UpdateTelemetryPreview(_latestTelemetry, UseFahrenheit, DateTime.Now);
        Widgets.Add(vm);
        SelectedWidget = vm;
        MarkOverlayDirty();
    }

    private void RemoveSelectedWidget()
    {
        if (SelectedWidget is null) return;
        var target = SelectedWidget;
        int idx = Widgets.IndexOf(target);
        _activePreset.Widgets.Remove(target.Config);
        Widgets.Remove(target);
        SelectedWidget = Widgets.Count > 0 ? Widgets[Math.Clamp(idx, 0, Widgets.Count - 1)] : null;
        MarkOverlayDirty();
    }

    private void DuplicateSelectedWidget()
    {
        if (SelectedWidget is null) return;
        var clone = SelectedWidget.Config.Clone();
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Title = $"{clone.Title} Copy";
        clone.X = Math.Min(clone.X + 12, Math.Max(0, CanvasWidth - clone.Width));
        clone.Y = Math.Min(clone.Y + 12, Math.Max(0, CanvasHeight - clone.Height));
        clone.ZIndex = (Widgets.Count > 0 ? Widgets.Max(w => w.ZIndex) : 0) + 1;

        _activePreset.Widgets.Add(clone);
        var vm = new AioLcdWidgetItemViewModel(clone, MarkOverlayDirty);
        vm.UpdateTelemetryPreview(_latestTelemetry, UseFahrenheit, DateTime.Now);
        Widgets.Add(vm);
        SelectedWidget = vm;
        MarkOverlayDirty();
    }

    private void MoveLayerUp()
    {
        if (SelectedWidget is null) return;
        SelectedWidget.ZIndex++;
        MarkOverlayDirty();
    }

    private void MoveLayerDown()
    {
        if (SelectedWidget is null) return;
        SelectedWidget.ZIndex = Math.Max(0, SelectedWidget.ZIndex - 1);
        MarkOverlayDirty();
    }

    private void BringToFront()
    {
        if (SelectedWidget is null) return;
        int maxZ = Widgets.Count > 0 ? Widgets.Max(w => w.ZIndex) : 0;
        SelectedWidget.ZIndex = maxZ + 1;
        MarkOverlayDirty();
    }

    private void SendToBack()
    {
        if (SelectedWidget is null) return;
        int minZ = Widgets.Count > 0 ? Widgets.Min(w => w.ZIndex) : 0;
        SelectedWidget.ZIndex = Math.Max(0, minZ - 1);
        foreach (var w in Widgets.Where(x => !ReferenceEquals(x, SelectedWidget) && x.ZIndex <= SelectedWidget.ZIndex))
        {
            w.ZIndex++;
        }
        MarkOverlayDirty();
    }

    private void CenterWidgetHorizontally()
    {
        if (SelectedWidget is null) return;
        SelectedWidget.X = Math.Max(0.0, (CanvasWidth - SelectedWidget.Width) * 0.5);
        MarkOverlayDirty();
    }

    private void CenterWidgetVertically()
    {
        if (SelectedWidget is null) return;
        SelectedWidget.Y = Math.Max(0.0, (CanvasHeight - SelectedWidget.Height) * 0.5);
        MarkOverlayDirty();
    }

    // ── Presets Persistence & JSON Import/Export ────────────────────────────────────────

    private void SaveCurrentPreset()
    {
        if (!string.IsNullOrWhiteSpace(PresetNameInput))
        {
            _activePreset.Name = PresetNameInput.Trim();
        }

        var snapshot = _activePreset.Clone();
        int idx = -1;
        for (int i = 0; i < SavedPresets.Count; i++)
        {
            if (SavedPresets[i].Id.Equals(snapshot.Id, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }

        if (idx >= 0)
        {
            SavedPresets[idx] = snapshot;
        }
        else
        {
            SavedPresets.Add(snapshot);
        }

        _selectedPreset = snapshot;
        OnPropertyChanged(nameof(SelectedPreset));
        PersistPresetStore();
        UpdateLaunchDefaultDisplay(AppSettingsService.Load());
        StatusMessage = $"Saved preset '{snapshot.Name}'.";
    }

    private void SetAsLaunchDefaultPreset()
    {
        SaveCurrentPreset();

        var targetId = _activePreset.Id;
        var targetName = _activePreset.Name;
        var current = AppSettingsService.Load();
        var updated = current with
        {
            AutoStartAioLcdOnLaunch = true,
            StartupAioLcdPresetId = targetId,
            StartupAioLcdPresetName = targetName
        };
        AppSettingsService.Save(updated);

        UpdateLaunchDefaultDisplay(updated);
        StatusMessage = $"Set '{targetName}' as Windows/App Launch Default (auto-start AIO LCD enabled).";
        _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "AIO LCD", StatusMessage));
    }

    private void OnAppSettingsChanged(AppSettings settings)
    {
        RunOnDispatcher(() =>
        {
            _streamRefreshIntervalMs = Math.Clamp(settings.AioLcdRefreshIntervalMs, 150, 900);
            UseFahrenheit = settings.UseFahrenheitTemps;
            UpdateLaunchDefaultDisplay(settings);
        });
    }

    private void UpdateLaunchDefaultDisplay(AppSettings settings)
    {
        var defaultName = settings.StartupAioLcdPresetName;
        if (string.IsNullOrWhiteSpace(defaultName) && !string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetId))
        {
            defaultName = SavedPresets.FirstOrDefault(p => p.Id.Equals(settings.StartupAioLcdPresetId, StringComparison.OrdinalIgnoreCase))?.Name
                          ?? settings.StartupAioLcdPresetId;
        }

        bool matchesCurrent = settings.AutoStartAioLcdOnLaunch &&
                              !string.IsNullOrWhiteSpace(settings.StartupAioLcdPresetId) &&
                              settings.StartupAioLcdPresetId.Equals(_activePreset.Id, StringComparison.OrdinalIgnoreCase);

        IsCurrentPresetLaunchDefault = matchesCurrent;

        if (!settings.AutoStartAioLcdOnLaunch)
        {
            LaunchDefaultPresetSummary = string.IsNullOrWhiteSpace(defaultName)
                ? "Launch Default: Auto-start disabled (click ★ Set as Launch Default to enable)"
                : $"Launch Default: {defaultName} (Auto-start paused in Settings)";
            return;
        }

        LaunchDefaultPresetSummary = string.IsNullOrWhiteSpace(defaultName)
            ? "★ Launch Default: Last Active Preset (Auto-Start Enabled)"
            : $"★ Launch Default: {defaultName} (Auto-Start Enabled)";
    }

    private void SaveAsNewPreset()
    {
        var name = string.IsNullOrWhiteSpace(PresetNameInput) ? "Custom Layout" : PresetNameInput.Trim();
        var newPreset = _activePreset.Clone();
        newPreset.Id = Guid.NewGuid().ToString("N");
        newPreset.Name = name;

        _activePreset = newPreset.Clone();
        SavedPresets.Add(newPreset);
        _selectedPreset = newPreset;
        OnPropertyChanged(nameof(SelectedPreset));
        PersistPresetStore();
        DeletePresetCommand.RaiseCanExecuteChanged();
        StatusMessage = $"Created new preset '{name}'.";
    }

    private void DeleteSelectedPreset()
    {
        if (SelectedPreset is null || SavedPresets.Count <= 1) return;
        var toRemove = SelectedPreset;
        int idx = SavedPresets.IndexOf(toRemove);
        SavedPresets.Remove(toRemove);
        SelectedPreset = SavedPresets[Math.Clamp(idx, 0, SavedPresets.Count - 1)];
        PersistPresetStore();
        DeletePresetCommand.RaiseCanExecuteChanged();
        StatusMessage = $"Deleted preset '{toRemove.Name}'.";
    }

    private void ExportPresetJson()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export AIO LCD Layout Preset",
            Filter = "JSON Layout Preset (*.json)|*.json",
            FileName = $"{SanitizeFileName(_activePreset.Name)}.json"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        AioLcdPresetStore.ExportPresetToFile(_activePreset, dialog.FileName);
        StatusMessage = $"Exported layout preset to '{Path.GetFileName(dialog.FileName)}'.";
    }

    private void ImportPresetJson()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import AIO LCD Layout Preset",
            Filter = "JSON Layout Preset (*.json)|*.json|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        var imported = AioLcdPresetStore.ImportPresetFromFile(dialog.FileName);
        if (imported is null)
        {
            StatusMessage = "Could not import preset — invalid JSON format.";
            return;
        }

        // Ensure unique ID if importing an existing preset
        if (SavedPresets.Any(p => p.Id.Equals(imported.Id, StringComparison.Ordinal)))
        {
            imported.Id = Guid.NewGuid().ToString("N");
        }

        SavedPresets.Add(imported);
        SelectedPreset = imported;
        PersistPresetStore();
        StatusMessage = $"Imported preset '{imported.Name}'.";
    }

    private void PersistPresetStore()
    {
        try
        {
            AioLcdPresetStore.SavePresets(SavedPresets.ToList(), _activePreset.Id);
        }
        catch { }
    }

    // ── Internal Helpers ────────────────────────────────────────────────────────────────

    private void ApplyPresetToUi(AioLcdLayoutPreset preset, bool reloadMedia)
    {
        UpdateComposeDimensionsFromDevice();

        Widgets.Clear();
        foreach (var wc in preset.Widgets.OrderBy(w => w.ZIndex))
        {
            var item = new AioLcdWidgetItemViewModel(wc, MarkOverlayDirty);
            item.UpdateTelemetryPreview(_latestTelemetry, UseFahrenheit, DateTime.Now);
            Widgets.Add(item);
        }

        SelectedWidget = Widgets.FirstOrDefault();

        OnPropertyChanged(nameof(UseFahrenheit));
        OnPropertyChanged(nameof(SelectedFitMode));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(BackgroundFillHex));
        OnPropertyChanged(nameof(SelectedRotation));
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(Gamma));
        OnPropertyChanged(nameof(Saturation));
        OnPropertyChanged(nameof(BackgroundDimOpacity));
        OnPropertyChanged(nameof(SelectedWireFormat));
        OnPropertyChanged(nameof(SelectedDitherMode));

        if (reloadMedia)
        {
            Interlocked.Increment(ref _mediaLoadGeneration);
            bool hadMultiFrame = _rawFrames.Count > 1 || _resampledFrames.Count > 1;

            if (!string.IsNullOrWhiteSpace(preset.MediaPath) && File.Exists(preset.MediaPath))
            {
                if (!_isActiveView && !IsStreaming)
                {
                    _pendingMediaPath = preset.MediaPath;
                    _rawFrames = [];
                    _resampledFrames = [];
                    MediaFileLabel = $"{Path.GetFileName(preset.MediaPath)} (Ready — loads on open/stream)";
                    OnPropertyChanged(nameof(HasMedia));
                    ClearMediaCommand.RaiseCanExecuteChanged();
                }
                else
                {
                    _pendingMediaPath = null;
                    _ = LoadMediaFromFileAsync(preset.MediaPath, announce: false);
                }
            }
            else
            {
                _pendingMediaPath = null;
                _rawFrames = [];
                _resampledFrames = [];
                MediaFileLabel = "No background image/GIF (OLED dark fill)";
                OnPropertyChanged(nameof(HasMedia));
                ClearMediaCommand.RaiseCanExecuteChanged();
            }

            if (hadMultiFrame)
            {
                ScheduleGentleLohCompaction();
            }
        }
        else if (_rawFrames.Count > 0)
        {
            ScheduleMediaResample(immediate: true);
        }

        UpdateLaunchDefaultDisplay(AppSettingsService.Load());
        InvalidateRenderSnapshot();
        EnsureRenderSnapshotOnUi();
        MarkOverlayDirty();
        _previewDirty = true;
        SignalBackgroundLoop();
    }

    private void UpdateComposeDimensionsFromDevice()
    {
        var dev = _lcdService.ConnectedDevice;
        int wireW = dev?.Width ?? _activePreset.CanvasWidth;
        int wireH = dev?.Height ?? _activePreset.CanvasHeight;
        int totalRot = (((dev?.BaseRotationDegrees ?? 0) + _activePreset.RotationDegrees) % 360 + 360) % 360;

        int composeW = totalRot is 90 or 270 ? wireH : wireW;
        int composeH = totalRot is 90 or 270 ? wireW : wireH;

        composeW = Math.Clamp(composeW, 128, 1920);
        composeH = Math.Clamp(composeH, 128, 1920);

        bool changed = CanvasWidth != composeW || CanvasHeight != composeH;
        CanvasWidth = composeW;
        CanvasHeight = composeH;
        _activePreset.CanvasWidth = composeW;
        _activePreset.CanvasHeight = composeH;

        if (changed && _rawFrames.Count > 0)
        {
            ScheduleMediaResample(immediate: true);
        }
    }

    private void MarkOverlayDirty()
    {
        _overlayDirty = true;
        InvalidateRenderSnapshot();
        RefreshWidgetTelemetryPreviews();
    }

    private void InvalidateRenderSnapshot() => _renderSnapshotDirty = true;

    private void EnsureRenderSnapshotOnUi()
    {
        if (_renderSnapshotDirty)
        {
            _cachedRenderSnapshot = _activePreset.Clone();
            _renderSnapshotDirty = false;
        }
    }

    private void RefreshWidgetTelemetryPreviews()
    {
        var now = DateTime.Now;
        var telemetry = _latestTelemetry;
        bool useF = UseFahrenheit;
        foreach (var w in Widgets)
        {
            w.UpdateTelemetryPreview(telemetry, useF, now);
        }
    }

    private string BuildOverlayTelemetrySignature()
    {
        if (Widgets.Count == 0) return string.Empty;
        return string.Join("|", Widgets.Where(w => w.IsVisible).Select(w => w.PreviewText));
    }

    private void RefreshCommandStates()
    {
        ConnectLcdCommand.RaiseCanExecuteChanged();
        StartStreamCommand.RaiseCanExecuteChanged();
        StopStreamCommand.RaiseCanExecuteChanged();
        PushSingleFrameCommand.RaiseCanExecuteChanged();
        StopVendorBloatCommand.RaiseCanExecuteChanged();
        RemoveSelectedWidgetCommand.RaiseCanExecuteChanged();
        DuplicateSelectedWidgetCommand.RaiseCanExecuteChanged();
        MoveLayerUpCommand.RaiseCanExecuteChanged();
        MoveLayerDownCommand.RaiseCanExecuteChanged();
        BringToFrontCommand.RaiseCanExecuteChanged();
        SendToBackCommand.RaiseCanExecuteChanged();
        CenterWidgetHorizontallyCommand.RaiseCanExecuteChanged();
        CenterWidgetVerticallyCommand.RaiseCanExecuteChanged();
        SetTextColorSwatchCommand.RaiseCanExecuteChanged();
        SetOutlineColorSwatchCommand.RaiseCanExecuteChanged();
        SetBackgroundColorSwatchCommand.RaiseCanExecuteChanged();
        SetBorderColorSwatchCommand.RaiseCanExecuteChanged();
        DeletePresetCommand.RaiseCanExecuteChanged();
    }

    private static string FormatTelemetryTicker(HardwareTelemetrySnapshot t, bool useFahrenheit)
    {
        string cpuT = FormatTempShort(t.CpuTempC, useFahrenheit);
        string cpuW = t.CpuPowerWatts.HasValue ? $"{t.CpuPowerWatts.Value:0}W" : "--W";
        string gpuT = FormatTempShort(t.GpuTempC, useFahrenheit);
        string gpuW = t.GpuPowerWatts.HasValue ? $"{t.GpuPowerWatts.Value:0}W" : "--W";
        string pump = t.PumpRpm.HasValue ? $"{t.PumpRpm.Value:0} RPM" : "-- RPM";
        string ram = t.RamUsedPercent.HasValue ? $"{t.RamUsedPercent.Value:0}%" : "--%";

        return $"CPU {cpuT} • {cpuW}  |  GPU {gpuT} • {gpuW}  |  Pump {pump}  |  RAM {ram}";
    }

    private static string FormatTempShort(float? tempC, bool useFahrenheit)
    {
        if (!tempC.HasValue || !float.IsFinite(tempC.Value))
        {
            return useFahrenheit ? "--°F" : "--°C";
        }
        double val = useFahrenheit ? (tempC.Value * 9.0 / 5.0) + 32.0 : tempC.Value;
        return string.Create(CultureInfo.InvariantCulture, $"{val:0}{(useFahrenheit ? "°F" : "°C")}");
    }

    private static string GetDefaultAccentForSensor(AioLcdSensorKind kind) => kind switch
    {
        AioLcdSensorKind.CpuTemp or AioLcdSensorKind.CpuLoad or AioLcdSensorKind.CpuPowerWatts or AioLcdSensorKind.CpuClockGhz => "#38BDF8",
        AioLcdSensorKind.GpuTemp or AioLcdSensorKind.GpuLoad or AioLcdSensorKind.GpuPowerWatts or AioLcdSensorKind.GpuHotspotTemp or AioLcdSensorKind.GpuFanRpm => "#34D399",
        AioLcdSensorKind.RamUsagePercent or AioLcdSensorKind.RamUsedGb => "#C084FC",
        AioLcdSensorKind.PumpRpm => "#FBBF24",
        AioLcdSensorKind.FanRpm => "#F472B6",
        _ => "#FFFFFF"
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "aio_lcd_preset" : cleaned;
    }

    private static void RunOnDispatcher(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            dispatcher.BeginInvoke(action);
        }
        catch { }
    }

    private static Task InvokeOnDispatcherAsync(Action action, CancellationToken ct = default)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || ct.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        try
        {
            return dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task;
        }
        catch
        {
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        AppSettingsService.SettingsChanged -= OnAppSettingsChanged;
        StopStream(updateStatus: false);
        try { _resampleCts?.Cancel(); _resampleCts?.Dispose(); } catch { }
        try { _lifecycleCts.Cancel(); _lifecycleCts.Dispose(); } catch { }
        try { _wakeupSignal.Dispose(); } catch { }
    }
}
