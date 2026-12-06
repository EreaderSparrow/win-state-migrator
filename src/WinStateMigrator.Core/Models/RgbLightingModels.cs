namespace WinStateMigrator.Core.Models;

public enum RgbEffectKind
{
    Static,
    Breathing,
    RainbowWave,
    ColorCycle,
    LightsOut
}

public sealed record RgbModeInfo(
    int Index,
    string Name);

public sealed record RgbDeviceInfo(
    int Index,
    string Name,
    string DeviceType,
    string Vendor,
    int LedCount,
    int ActiveModeIndex,
    string ActiveModeName,
    string PrimaryColorHex,
    IReadOnlyList<RgbModeInfo> Modes);

public sealed record RgbLightingProfile(
    string Id,
    string Name,
    RgbEffectKind Effect,
    byte Red,
    byte Green,
    byte Blue,
    int EffectSpeedPercent,
    DateTimeOffset SavedUtc)
{
    public string ColorHex => $"#{Red:X2}{Green:X2}{Blue:X2}";
}
