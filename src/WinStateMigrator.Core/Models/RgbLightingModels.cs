using System.Text.Json.Serialization;

namespace WinStateMigrator.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RgbEffectKind
{
    Static,
    Breathing,
    RainbowWave,
    ColorCycle,
    LightsOut
}

public sealed record RgbZoneInfo(
    int Index,
    int DeviceIndex,
    string Name,
    string ZoneType,
    int LedCount,
    int LedsMin,
    int LedsMax)
{
    public bool IsResizable => LedsMax > LedsMin;
    public bool NeedsConfiguration => IsResizable && LedCount == 0;
}

public sealed record RgbModeInfo(
    int Index,
    string Name,
    string ColorModeName = "PerLed",
    int ColorCount = 0,
    bool SupportsBrightness = false,
    bool SupportsSpeed = false);

public sealed record RgbDeviceInfo(
    int Index,
    string Name,
    string DeviceType,
    string Vendor,
    int LedCount,
    int ActiveModeIndex,
    string ActiveModeName,
    string PrimaryColorHex,
    IReadOnlyList<RgbModeInfo> Modes,
    string Description = "",
    string Serial = "",
    string Location = "",
    string StableKey = "",
    IReadOnlyList<RgbZoneInfo>? Zones = null)
{
    public IReadOnlyList<RgbZoneInfo> Zones { get; init; } = Zones ?? Array.Empty<RgbZoneInfo>();

    public bool HasResizableZones => Zones.Any(z => z.IsResizable);
    public bool HasUnconfiguredZones => Zones.Any(z => z.NeedsConfiguration) || (LedCount == 0 && HasResizableZones);
}

public sealed record RgbLightingProfile(
    string Id,
    string Name,
    RgbEffectKind Effect,
    byte Red,
    byte Green,
    byte Blue,
    int EffectSpeedPercent,
    DateTimeOffset SavedUtc,
    int BrightnessPercent = 100)
{
    public string ColorHex => $"#{Red:X2}{Green:X2}{Blue:X2}";
}

public sealed record RgbZoneSizeSetting(
    int ZoneIndex,
    string ZoneName,
    int LedCount);

public sealed record RgbDeviceZoneConfig(
    string StableKey,
    string DeviceName,
    string Vendor,
    List<RgbZoneSizeSetting> Zones,
    int DefaultAutoResizeLeds = 24);

public sealed record RgbHardwareConfig(
    List<RgbDeviceZoneConfig> DeviceConfigs,
    bool AutoApplyZoneSizesOnConnect = true,
    List<string>? DisabledDeviceKeys = null)
{
    public List<string> DisabledDeviceKeys { get; init; } = DisabledDeviceKeys ?? [];
}

public sealed record RgbVendorConflict(
    string Name,
    string Kind,
    string Detail,
    bool RequiresAdmin);

public sealed record RgbApplyResult(
    int UpdatedDevices,
    int SkippedUnconfiguredDevices,
    IReadOnlyList<string> UnconfiguredDeviceNames,
    string SummaryMessage);
