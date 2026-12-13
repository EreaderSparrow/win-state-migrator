using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AioLcdSensorKind
{
    CpuTemp,
    CpuLoad,
    CpuPowerWatts,
    CpuClockGhz,
    GpuTemp,
    GpuLoad,
    GpuPowerWatts,
    GpuHotspotTemp,
    GpuFanRpm,
    RamUsagePercent,
    RamUsedGb,
    PumpRpm,
    FanRpm,
    LiveClock,
    LiveDate,
    CustomText
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AioLcdWidgetDisplayMode
{
    TextOnly,
    BoxedCard
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AioLcdImageFitMode
{
    Cover,
    Contain,
    Stretch
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AioLcdWirePixelFormat
{
    Auto,
    Rgb565BigEndian,
    Rgb565LittleEndian,
    Bgr565BigEndian,
    Bgr565LittleEndian
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AioLcdDitherMode
{
    OrderedBayer4x4,
    None,
    FloydSteinberg
}

public sealed class AioLcdCalibrationSettings
{
    public double Brightness { get; set; } = 0.0;
    public double Contrast { get; set; } = 0.0;
    public double Gamma { get; set; } = 1.0;
    public double Saturation { get; set; } = 1.0;
    public double BackgroundDimOpacity { get; set; } = 0.0;
    public AioLcdDitherMode DitherMode { get; set; } = AioLcdDitherMode.OrderedBayer4x4;
    public AioLcdWirePixelFormat WireFormatOverride { get; set; } = AioLcdWirePixelFormat.Auto;
    public int JpegQuality { get; set; } = 95;

    public AioLcdCalibrationSettings Clone() => new()
    {
        Brightness = Brightness,
        Contrast = Contrast,
        Gamma = Gamma,
        Saturation = Saturation,
        BackgroundDimOpacity = BackgroundDimOpacity,
        DitherMode = DitherMode,
        WireFormatOverride = WireFormatOverride,
        JpegQuality = JpegQuality
    };
}

public sealed class AioLcdMediaTransform
{
    public AioLcdImageFitMode FitMode { get; set; } = AioLcdImageFitMode.Cover;
    public double Zoom { get; set; } = 1.0;
    public double PanX { get; set; } = 0.0;
    public double PanY { get; set; } = 0.0;
    public string BackgroundFillHex { get; set; } = "#0B0F19";

    public AioLcdMediaTransform Clone() => new()
    {
        FitMode = FitMode,
        Zoom = Zoom,
        PanX = PanX,
        PanY = PanY,
        BackgroundFillHex = BackgroundFillHex
    };
}

public sealed class AioLcdWidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "CPU Temp";
    public AioLcdSensorKind SensorKind { get; set; } = AioLcdSensorKind.CpuTemp;
    public bool IsVisible { get; set; } = true;
    public int ZIndex { get; set; }

    // Logical coordinates in LCD pixels (e.g. 0..320 for 320x320 screen)
    public double X { get; set; } = 16.0;
    public double Y { get; set; } = 16.0;
    public double Width { get; set; } = 140.0;
    public double Height { get; set; } = 56.0;

    // Content & formatting
    public string CustomText { get; set; } = string.Empty;
    public string LabelPrefix { get; set; } = string.Empty;
    public bool ShowLabel { get; set; } = true;
    public bool ShowUnit { get; set; } = true;
    public bool Use24HourClock { get; set; } = true;
    public bool ShowSeconds { get; set; } = false;
    public string TextAlignment { get; set; } = "Center";

    // Styling: TextOnly vs BoxedCard
    public AioLcdWidgetDisplayMode DisplayMode { get; set; } = AioLcdWidgetDisplayMode.TextOnly;
    public string FontFamily { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 26.0;
    public string FontWeight { get; set; } = "Bold";
    public string TextColorHex { get; set; } = "#FFFFFF";
    public string LabelColorHex { get; set; } = "#93C5FD";

    // Text outline & drop shadow for crisp bare numbers over bright GIFs
    public bool EnableTextOutline { get; set; } = true;
    public string OutlineColorHex { get; set; } = "#000000";
    public double OutlineThickness { get; set; } = 2.0;
    public bool EnableTextShadow { get; set; } = true;
    public string ShadowColorHex { get; set; } = "#CC000000";
    public double ShadowBlur { get; set; } = 4.0;

    // Boxed card styling
    public string BackgroundColorHex { get; set; } = "#0F172A";
    public double BackgroundOpacity { get; set; } = 0.68;
    public double BorderWidth { get; set; } = 1.5;
    public string BorderColorHex { get; set; } = "#38BDF8";
    public double CornerRadius { get; set; } = 10.0;
    public double Padding { get; set; } = 6.0;

    public AioLcdWidgetConfig Clone() => new()
    {
        Id = Id,
        Title = Title,
        SensorKind = SensorKind,
        IsVisible = IsVisible,
        ZIndex = ZIndex,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        CustomText = CustomText,
        LabelPrefix = LabelPrefix,
        ShowLabel = ShowLabel,
        ShowUnit = ShowUnit,
        Use24HourClock = Use24HourClock,
        ShowSeconds = ShowSeconds,
        TextAlignment = TextAlignment,
        DisplayMode = DisplayMode,
        FontFamily = FontFamily,
        FontSize = FontSize,
        FontWeight = FontWeight,
        TextColorHex = TextColorHex,
        LabelColorHex = LabelColorHex,
        EnableTextOutline = EnableTextOutline,
        OutlineColorHex = OutlineColorHex,
        OutlineThickness = OutlineThickness,
        EnableTextShadow = EnableTextShadow,
        ShadowColorHex = ShadowColorHex,
        ShadowBlur = ShadowBlur,
        BackgroundColorHex = BackgroundColorHex,
        BackgroundOpacity = BackgroundOpacity,
        BorderWidth = BorderWidth,
        BorderColorHex = BorderColorHex,
        CornerRadius = CornerRadius,
        Padding = Padding
    };
}

public sealed class AioLcdLayoutPreset
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Untitled Layout";
    public int CanvasWidth { get; set; } = 320;
    public int CanvasHeight { get; set; } = 320;
    public int RotationDegrees { get; set; } = 0;
    public string? MediaPath { get; set; }
    public bool UseFahrenheit { get; set; } = false;
    public AioLcdMediaTransform MediaTransform { get; set; } = new();
    public AioLcdCalibrationSettings Calibration { get; set; } = new();
    public List<AioLcdWidgetConfig> Widgets { get; set; } = [];

    public AioLcdLayoutPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        CanvasWidth = CanvasWidth,
        CanvasHeight = CanvasHeight,
        RotationDegrees = RotationDegrees,
        MediaPath = MediaPath,
        UseFahrenheit = UseFahrenheit,
        MediaTransform = MediaTransform.Clone(),
        Calibration = Calibration.Clone(),
        Widgets = Widgets.Select(w => w.Clone()).ToList()
    };

    public static string GetDefaultLabelPrefix(AioLcdSensorKind kind) => kind switch
    {
        AioLcdSensorKind.CpuTemp => "CPU ",
        AioLcdSensorKind.CpuLoad => "CPU ",
        AioLcdSensorKind.CpuPowerWatts => "PKG ",
        AioLcdSensorKind.CpuClockGhz => "CLK ",
        AioLcdSensorKind.GpuTemp => "GPU ",
        AioLcdSensorKind.GpuLoad => "GPU ",
        AioLcdSensorKind.GpuPowerWatts => "GPU ",
        AioLcdSensorKind.GpuHotspotTemp => "HOT ",
        AioLcdSensorKind.GpuFanRpm => "GFAN ",
        AioLcdSensorKind.RamUsagePercent => "RAM ",
        AioLcdSensorKind.RamUsedGb => "RAM ",
        AioLcdSensorKind.PumpRpm => "PUMP ",
        AioLcdSensorKind.FanRpm => "FAN ",
        AioLcdSensorKind.LiveClock => string.Empty,
        AioLcdSensorKind.LiveDate => string.Empty,
        AioLcdSensorKind.CustomText => string.Empty,
        _ => string.Empty
    };

    /// <summary>
    /// Formats a widget's telemetry label, bare value, and combined text deterministically
    /// so both headless Core unit tests and the WPF preview/render pipeline match 1:1.
    /// </summary>
    public static (string Label, string ValueText, string FullText) FormatWidgetTelemetry(
        AioLcdWidgetConfig widget,
        HardwareTelemetrySnapshot telemetry,
        bool useFahrenheit,
        DateTime now)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(telemetry);

        var showUnit = widget.ShowUnit;
        var valueText = widget.SensorKind switch
        {
            AioLcdSensorKind.CpuTemp => FormatTemp(telemetry.CpuTempC, useFahrenheit, showUnit),
            AioLcdSensorKind.CpuLoad => FormatPercent(telemetry.CpuLoadPercent, showUnit),
            AioLcdSensorKind.CpuPowerWatts => FormatWatts(telemetry.CpuPowerWatts, showUnit),
            AioLcdSensorKind.CpuClockGhz => FormatClockGhz(telemetry.CpuClockGhz, showUnit),
            AioLcdSensorKind.GpuTemp => FormatTemp(telemetry.GpuTempC, useFahrenheit, showUnit),
            AioLcdSensorKind.GpuLoad => FormatPercent(telemetry.GpuLoadPercent, showUnit),
            AioLcdSensorKind.GpuPowerWatts => FormatWatts(telemetry.GpuPowerWatts, showUnit),
            AioLcdSensorKind.GpuHotspotTemp => FormatTemp(telemetry.GpuHotspotTempC, useFahrenheit, showUnit),
            AioLcdSensorKind.GpuFanRpm => FormatRpm(telemetry.GpuFanRpm, showUnit),
            AioLcdSensorKind.RamUsagePercent => FormatPercent(telemetry.RamUsedPercent, showUnit),
            AioLcdSensorKind.RamUsedGb => FormatRamGb(telemetry.RamUsedGb, showUnit),
            AioLcdSensorKind.PumpRpm => FormatRpm(telemetry.PumpRpm, showUnit),
            AioLcdSensorKind.FanRpm => FormatRpm(telemetry.FanRpm, showUnit),
            AioLcdSensorKind.LiveClock => now.ToString(
                widget.Use24HourClock
                    ? (widget.ShowSeconds ? "HH:mm:ss" : "HH:mm")
                    : (widget.ShowSeconds ? "h:mm:ss tt" : "h:mm tt"),
                CultureInfo.InvariantCulture),
            AioLcdSensorKind.LiveDate => now.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
            AioLcdSensorKind.CustomText => widget.CustomText ?? string.Empty,
            _ => string.Empty
        };

        if (!widget.ShowLabel)
        {
            return (string.Empty, valueText, valueText);
        }

        var rawPrefix = !string.IsNullOrEmpty(widget.LabelPrefix)
            ? widget.LabelPrefix
            : GetDefaultLabelPrefix(widget.SensorKind);

        if (string.IsNullOrWhiteSpace(rawPrefix))
        {
            return (string.Empty, valueText, valueText);
        }

        var trimmedLabel = rawPrefix.Trim();
        var fullText = char.IsWhiteSpace(rawPrefix[^1])
            ? string.Concat(rawPrefix, valueText)
            : string.Concat(rawPrefix, " ", valueText);

        return (trimmedLabel, valueText, fullText);
    }

    public static List<AioLcdLayoutPreset> CreateBuiltInPresets()
    {
        return
        [
            CreateCleanMinimalPreset(),
            CreateDualGlassCardsPreset(),
            CreateEnthusiastTelemetryPreset(),
            CreatePureShowcasePreset()
        ];
    }

    private static AioLcdLayoutPreset CreateCleanMinimalPreset() => new()
    {
        Id = "preset-clean-minimal",
        Name = "Clean Minimal (Bare Numbers + Outline)",
        CanvasWidth = 320,
        CanvasHeight = 320,
        MediaTransform = new AioLcdMediaTransform
        {
            FitMode = AioLcdImageFitMode.Cover
        },
        Calibration = new AioLcdCalibrationSettings
        {
            BackgroundDimOpacity = 0.0,
            DitherMode = AioLcdDitherMode.OrderedBayer4x4
        },
        Widgets =
        [
            new AioLcdWidgetConfig
            {
                Id = "clean-clock",
                Title = "Live Clock",
                SensorKind = AioLcdSensorKind.LiveClock,
                IsVisible = true,
                ZIndex = 1,
                X = 70,
                Y = 12,
                Width = 180,
                Height = 32,
                ShowLabel = false,
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 20,
                FontWeight = "SemiBold",
                TextColorHex = "#F8FAFC",
                EnableTextOutline = true,
                OutlineColorHex = "#000000",
                OutlineThickness = 2.0,
                EnableTextShadow = true,
                ShadowColorHex = "#CC000000",
                ShadowBlur = 4.0
            },
            new AioLcdWidgetConfig
            {
                Id = "clean-cpu-temp",
                Title = "CPU Temp",
                SensorKind = AioLcdSensorKind.CpuTemp,
                IsVisible = true,
                ZIndex = 2,
                X = 12,
                Y = 238,
                Width = 144,
                Height = 68,
                LabelPrefix = "CPU ",
                ShowLabel = true,
                ShowUnit = true,
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 30,
                FontWeight = "ExtraBold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#38BDF8",
                EnableTextOutline = true,
                OutlineColorHex = "#000000",
                OutlineThickness = 2.4,
                EnableTextShadow = true,
                ShadowColorHex = "#DD000000",
                ShadowBlur = 5.0
            },
            new AioLcdWidgetConfig
            {
                Id = "clean-gpu-temp",
                Title = "GPU Temp",
                SensorKind = AioLcdSensorKind.GpuTemp,
                IsVisible = true,
                ZIndex = 3,
                X = 164,
                Y = 238,
                Width = 144,
                Height = 68,
                LabelPrefix = "GPU ",
                ShowLabel = true,
                ShowUnit = true,
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 30,
                FontWeight = "ExtraBold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#34D399",
                EnableTextOutline = true,
                OutlineColorHex = "#000000",
                OutlineThickness = 2.4,
                EnableTextShadow = true,
                ShadowColorHex = "#DD000000",
                ShadowBlur = 5.0
            }
        ]
    };

    private static AioLcdLayoutPreset CreateDualGlassCardsPreset() => new()
    {
        Id = "preset-dual-glass",
        Name = "Dual Glass Cards (CPU + GPU + RAM)",
        CanvasWidth = 320,
        CanvasHeight = 320,
        MediaTransform = new AioLcdMediaTransform
        {
            FitMode = AioLcdImageFitMode.Cover
        },
        Calibration = new AioLcdCalibrationSettings
        {
            BackgroundDimOpacity = 0.15,
            DitherMode = AioLcdDitherMode.OrderedBayer4x4
        },
        Widgets =
        [
            new AioLcdWidgetConfig
            {
                Id = "glass-clock",
                Title = "Live Clock",
                SensorKind = AioLcdSensorKind.LiveClock,
                IsVisible = true,
                ZIndex = 1,
                X = 80,
                Y = 12,
                Width = 160,
                Height = 28,
                ShowLabel = false,
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 18,
                FontWeight = "SemiBold",
                TextColorHex = "#E2E8F0",
                EnableTextOutline = true,
                OutlineThickness = 1.6,
                EnableTextShadow = true
            },
            new AioLcdWidgetConfig
            {
                Id = "glass-cpu-temp",
                Title = "CPU Temp",
                SensorKind = AioLcdSensorKind.CpuTemp,
                IsVisible = true,
                ZIndex = 2,
                X = 14,
                Y = 204,
                Width = 140,
                Height = 68,
                LabelPrefix = "CPU ",
                ShowLabel = true,
                ShowUnit = true,
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 26,
                FontWeight = "Bold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#38BDF8",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#38BDF8",
                BorderWidth = 1.5,
                CornerRadius = 12.0,
                Padding = 6.0,
                EnableTextOutline = false,
                EnableTextShadow = true
            },
            new AioLcdWidgetConfig
            {
                Id = "glass-gpu-temp",
                Title = "GPU Temp",
                SensorKind = AioLcdSensorKind.GpuTemp,
                IsVisible = true,
                ZIndex = 3,
                X = 166,
                Y = 204,
                Width = 140,
                Height = 68,
                LabelPrefix = "GPU ",
                ShowLabel = true,
                ShowUnit = true,
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 26,
                FontWeight = "Bold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#34D399",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#34D399",
                BorderWidth = 1.5,
                CornerRadius = 12.0,
                Padding = 6.0,
                EnableTextOutline = false,
                EnableTextShadow = true
            },
            new AioLcdWidgetConfig
            {
                Id = "glass-ram",
                Title = "RAM Usage",
                SensorKind = AioLcdSensorKind.RamUsagePercent,
                IsVisible = true,
                ZIndex = 4,
                X = 14,
                Y = 280,
                Width = 292,
                Height = 28,
                LabelPrefix = "RAM ",
                ShowLabel = true,
                ShowUnit = true,
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 14,
                FontWeight = "SemiBold",
                TextColorHex = "#F1F5F9",
                LabelColorHex = "#A78BFA",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.62,
                BorderColorHex = "#A78BFA",
                BorderWidth = 1.2,
                CornerRadius = 8.0,
                Padding = 4.0,
                EnableTextOutline = false,
                EnableTextShadow = false
            }
        ]
    };

    private static AioLcdLayoutPreset CreateEnthusiastTelemetryPreset() => new()
    {
        Id = "preset-enthusiast-telemetry",
        Name = "Enthusiast Full Telemetry",
        CanvasWidth = 320,
        CanvasHeight = 320,
        MediaTransform = new AioLcdMediaTransform
        {
            FitMode = AioLcdImageFitMode.Cover
        },
        Calibration = new AioLcdCalibrationSettings
        {
            BackgroundDimOpacity = 0.25,
            DitherMode = AioLcdDitherMode.OrderedBayer4x4
        },
        Widgets =
        [
            new AioLcdWidgetConfig
            {
                Id = "enth-clock",
                Title = "Live Clock",
                SensorKind = AioLcdSensorKind.LiveClock,
                IsVisible = true,
                ZIndex = 1,
                X = 14,
                Y = 10,
                Width = 140,
                Height = 28,
                ShowLabel = false,
                TextAlignment = "Left",
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 16,
                FontWeight = "SemiBold",
                TextColorHex = "#F8FAFC",
                EnableTextOutline = true,
                OutlineThickness = 1.6
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-ram",
                Title = "RAM Usage",
                SensorKind = AioLcdSensorKind.RamUsagePercent,
                IsVisible = true,
                ZIndex = 2,
                X = 166,
                Y = 10,
                Width = 140,
                Height = 28,
                LabelPrefix = "RAM ",
                ShowLabel = true,
                ShowUnit = true,
                TextAlignment = "Right",
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 16,
                FontWeight = "SemiBold",
                TextColorHex = "#E2E8F0",
                LabelColorHex = "#A78BFA",
                EnableTextOutline = true,
                OutlineThickness = 1.6
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-cpu-temp",
                Title = "CPU Temp",
                SensorKind = AioLcdSensorKind.CpuTemp,
                IsVisible = true,
                ZIndex = 3,
                X = 14,
                Y = 46,
                Width = 142,
                Height = 82,
                LabelPrefix = "CPU ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 26,
                FontWeight = "Bold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#38BDF8",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.72,
                BorderColorHex = "#38BDF8",
                BorderWidth = 1.5,
                CornerRadius = 10.0,
                EnableTextOutline = false
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-cpu-power",
                Title = "CPU Power",
                SensorKind = AioLcdSensorKind.CpuPowerWatts,
                IsVisible = true,
                ZIndex = 4,
                X = 14,
                Y = 134,
                Width = 142,
                Height = 48,
                LabelPrefix = "CPU PWR ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 16,
                FontWeight = "SemiBold",
                TextColorHex = "#E0F2FE",
                LabelColorHex = "#7DD3FC",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#0284C7",
                BorderWidth = 1.2,
                CornerRadius = 9.0,
                EnableTextOutline = false
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-gpu-temp",
                Title = "GPU Temp",
                SensorKind = AioLcdSensorKind.GpuTemp,
                IsVisible = true,
                ZIndex = 5,
                X = 164,
                Y = 46,
                Width = 142,
                Height = 82,
                LabelPrefix = "GPU ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 26,
                FontWeight = "Bold",
                TextColorHex = "#FFFFFF",
                LabelColorHex = "#34D399",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.72,
                BorderColorHex = "#34D399",
                BorderWidth = 1.5,
                CornerRadius = 10.0,
                EnableTextOutline = false
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-gpu-power",
                Title = "GPU Power",
                SensorKind = AioLcdSensorKind.GpuPowerWatts,
                IsVisible = true,
                ZIndex = 6,
                X = 164,
                Y = 134,
                Width = 142,
                Height = 48,
                LabelPrefix = "GPU PWR ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 16,
                FontWeight = "SemiBold",
                TextColorHex = "#D1FAE5",
                LabelColorHex = "#6EE7B7",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#059669",
                BorderWidth = 1.2,
                CornerRadius = 9.0,
                EnableTextOutline = false
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-pump-rpm",
                Title = "Pump RPM",
                SensorKind = AioLcdSensorKind.PumpRpm,
                IsVisible = true,
                ZIndex = 7,
                X = 14,
                Y = 256,
                Width = 142,
                Height = 50,
                LabelPrefix = "PUMP ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 15,
                FontWeight = "SemiBold",
                TextColorHex = "#FEF3C7",
                LabelColorHex = "#FBBF24",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#F59E0B",
                BorderWidth = 1.2,
                CornerRadius = 9.0,
                EnableTextOutline = false
            },
            new AioLcdWidgetConfig
            {
                Id = "enth-fan-rpm",
                Title = "Fan RPM",
                SensorKind = AioLcdSensorKind.FanRpm,
                IsVisible = true,
                ZIndex = 8,
                X = 164,
                Y = 256,
                Width = 142,
                Height = 50,
                LabelPrefix = "FAN ",
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                FontSize = 15,
                FontWeight = "SemiBold",
                TextColorHex = "#FCE7F3",
                LabelColorHex = "#F472B6",
                BackgroundColorHex = "#0F172A",
                BackgroundOpacity = 0.68,
                BorderColorHex = "#EC4899",
                BorderWidth = 1.2,
                CornerRadius = 9.0,
                EnableTextOutline = false
            }
        ]
    };

    private static AioLcdLayoutPreset CreatePureShowcasePreset() => new()
    {
        Id = "preset-pure-showcase",
        Name = "Pure Wallpaper / GIF Showcase",
        CanvasWidth = 320,
        CanvasHeight = 320,
        MediaTransform = new AioLcdMediaTransform
        {
            FitMode = AioLcdImageFitMode.Cover
        },
        Calibration = new AioLcdCalibrationSettings
        {
            BackgroundDimOpacity = 0.0,
            DitherMode = AioLcdDitherMode.OrderedBayer4x4
        },
        Widgets =
        [
            new AioLcdWidgetConfig
            {
                Id = "pure-clock",
                Title = "Corner Clock",
                SensorKind = AioLcdSensorKind.LiveClock,
                IsVisible = false,
                ZIndex = 1,
                X = 212,
                Y = 284,
                Width = 96,
                Height = 26,
                ShowLabel = false,
                TextAlignment = "Right",
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 15,
                FontWeight = "SemiBold",
                TextColorHex = "#F8FAFC",
                EnableTextOutline = true,
                OutlineThickness = 1.8
            },
            new AioLcdWidgetConfig
            {
                Id = "pure-cpu-temp",
                Title = "CPU Temp",
                SensorKind = AioLcdSensorKind.CpuTemp,
                IsVisible = false,
                ZIndex = 2,
                X = 14,
                Y = 248,
                Width = 136,
                Height = 58,
                LabelPrefix = "CPU ",
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 26,
                LabelColorHex = "#38BDF8"
            },
            new AioLcdWidgetConfig
            {
                Id = "pure-gpu-temp",
                Title = "GPU Temp",
                SensorKind = AioLcdSensorKind.GpuTemp,
                IsVisible = false,
                ZIndex = 3,
                X = 170,
                Y = 248,
                Width = 136,
                Height = 58,
                LabelPrefix = "GPU ",
                DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                FontSize = 26,
                LabelColorHex = "#34D399"
            }
        ]
    };

    private static string FormatTemp(float? tempC, bool useFahrenheit, bool showUnit)
    {
        if (!tempC.HasValue || !float.IsFinite(tempC.Value))
        {
            return showUnit ? (useFahrenheit ? "--°F" : "--°C") : "--";
        }

        double val = useFahrenheit ? (tempC.Value * 9.0 / 5.0) + 32.0 : tempC.Value;
        var unit = showUnit ? (useFahrenheit ? "°F" : "°C") : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{val:0}{unit}");
    }

    private static string FormatTemp(double? tempC, bool useFahrenheit, bool showUnit)
    {
        if (!tempC.HasValue || !double.IsFinite(tempC.Value))
        {
            return showUnit ? (useFahrenheit ? "--°F" : "--°C") : "--";
        }

        double val = useFahrenheit ? (tempC.Value * 9.0 / 5.0) + 32.0 : tempC.Value;
        var unit = showUnit ? (useFahrenheit ? "°F" : "°C") : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{val:0}{unit}");
    }

    private static string FormatPercent(float? pct, bool showUnit)
    {
        if (!pct.HasValue || !float.IsFinite(pct.Value))
        {
            return showUnit ? "--%" : "--";
        }

        var unit = showUnit ? "%" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{pct.Value:0}{unit}");
    }

    private static string FormatWatts(double? watts, bool showUnit)
    {
        if (!watts.HasValue || !double.IsFinite(watts.Value))
        {
            return showUnit ? "--W" : "--";
        }

        var unit = showUnit ? "W" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{watts.Value:0}{unit}");
    }

    private static string FormatClockGhz(double? ghz, bool showUnit)
    {
        if (!ghz.HasValue || !double.IsFinite(ghz.Value))
        {
            return showUnit ? "-- GHz" : "--";
        }

        var unit = showUnit ? " GHz" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{ghz.Value:0.00}{unit}");
    }

    private static string FormatRamGb(double? gb, bool showUnit)
    {
        if (!gb.HasValue || !double.IsFinite(gb.Value))
        {
            return showUnit ? "-- GB" : "--";
        }

        var unit = showUnit ? " GB" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{gb.Value:0.0}{unit}");
    }

    private static string FormatRpm(double? rpm, bool showUnit)
    {
        if (!rpm.HasValue || !double.IsFinite(rpm.Value))
        {
            return showUnit ? "-- RPM" : "--";
        }

        var unit = showUnit ? " RPM" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{rpm.Value:0}{unit}");
    }
}
