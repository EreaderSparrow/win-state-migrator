using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OpenRGB.NET;
using WinStateMigrator.Core.Models;
using ORgbColor = OpenRGB.NET.Color;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Universal multi-brand RGB &amp; Lighting controller powered by the open-source OpenRGB SDK (127.0.0.1:6742).
/// Supports 1,000+ devices across Gigabyte, Sapphire (TriXX/Nitro+), ASUS Aura, MSI Mystic Light,
/// PNY, Zotac, Razer, Logitech, Corsair, G.Skill, Kingston, and ARGB fans/strips — without vendor bloatware.
/// </summary>
public sealed class RgbLightingService : IDisposable
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 6742;
    public const int MaxSafeZoneLeds = 1024;

    private static readonly string[] ConflictingServiceNames =
    [
        "GigabyteUpdateService",
        "GBTECService",
        "LightingService",
        "CorsairDeviceControlService",
        "ArmouryCrateControlInterface",
        "MSI_Central_Service"
    ];

    private static readonly string[] ConflictingProcessNames =
    [
        "GCC",
        "LaunchGCC",
        "GbtCloudMatrix",
        "GigabyteControlCenter",
        "RGBFusion",
        "OLEDDisplayService",
        "LEDKeeper2",
        "iCUE",
        "ArmouryCrate",
        "TriXX",
        "SapphireTriXX"
    ];

    private readonly object _syncLock = new();
    private readonly object _liveParamsLock = new();
    private OpenRgbClient? _client;
    private byte _liveRed = 37;
    private byte _liveGreen = 99;
    private byte _liveBlue = 235;
    private int _liveBrightnessPercent = 100;
    private int _liveSpeedPercent = 50;
    private HashSet<string> _liveExcludedDeviceKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasExplicitExcludedKeys;
    private int _effectTargetsDirtyFlag;

    public bool IsConnected => _client is { Connected: true };

    public static string GetProfilesFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "rgb_profiles.json");
    }

    public static string GetHardwareConfigFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "rgb_config.json");
    }

    public static List<RgbLightingProfile> LoadProfiles(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<RgbLightingProfile>>(json, BackupManifest.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void SaveProfiles(IReadOnlyList<RgbLightingProfile> profiles, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(profiles, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Resolves the RGB profile that should be applied at Windows startup / wake-up:
    /// matches <see cref="AppSettings.StartupRgbProfileName"/> when set, or automatically falls back
    /// to the user's primary (most recently saved) profile in <c>rgb_profiles.json</c> when blank.
    /// </summary>
    public static RgbLightingProfile? ResolveStartupProfile(
        AppSettings settings,
        IReadOnlyList<RgbLightingProfile>? preloadedProfiles = null,
        bool persistResolvedFallbackToSettings = true)
    {
        if (!settings.ApplyStartupRgbProfile)
        {
            return null;
        }

        var profiles = preloadedProfiles ?? LoadProfiles();
        if (profiles.Count == 0)
        {
            return null;
        }

        RgbLightingProfile? resolved = null;
        if (!string.IsNullOrWhiteSpace(settings.StartupRgbProfileName))
        {
            resolved = profiles.FirstOrDefault(p =>
                p.Name.Equals(settings.StartupRgbProfileName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (resolved is null)
        {
            resolved = profiles[0];
            if (persistResolvedFallbackToSettings && string.IsNullOrWhiteSpace(settings.StartupRgbProfileName))
            {
                try
                {
                    AppSettingsService.Save(settings with { StartupRgbProfileName = resolved.Name });
                }
                catch { }
            }
        }

        return resolved;
    }

    public static RgbHardwareConfig LoadHardwareConfig(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetHardwareConfigFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new RgbHardwareConfig([]);
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<RgbHardwareConfig>(json, BackupManifest.JsonOptions);
            if (loaded is null)
            {
                return new RgbHardwareConfig([]);
            }

            var normalizedDevices = (loaded.DeviceConfigs ?? [])
                .Where(d => d is not null)
                .Select(d => d with { Zones = d.Zones ?? [] })
                .ToList();

            var normalizedDisabled = (loaded.DisabledDeviceKeys ?? [])
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return loaded with
            {
                DeviceConfigs = normalizedDevices,
                DisabledDeviceKeys = normalizedDisabled
            };
        }
        catch
        {
            return new RgbHardwareConfig([]);
        }
    }

    public static void SaveHardwareConfig(RgbHardwareConfig config, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetHardwareConfigFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Builds a deterministic normalized device identity key so saved per-zone LED sizes survive OpenRGB
    /// server restarts and device index reordering.
    /// </summary>
    public static string BuildStableDeviceKey(string? vendor, string? name, string? serial = null, string? location = null)
    {
        var normVendor = NormalizeKeyPart(string.IsNullOrWhiteSpace(vendor) ? "Generic" : vendor);
        var normName = NormalizeKeyPart(string.IsNullOrWhiteSpace(name) ? "UnknownDevice" : name);
        var normSerial = NormalizeKeyPart(serial);
        var normLocation = NormalizeKeyPart(location);

        if (!string.IsNullOrEmpty(normSerial))
        {
            return $"{normVendor}|{normName}|{normSerial}";
        }

        if (!string.IsNullOrEmpty(normLocation))
        {
            return $"{normVendor}|{normName}|{normLocation}";
        }

        return $"{normVendor}|{normName}";
    }

    private static string NormalizeKeyPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Regex.Replace(value.Trim(), @"\s+", " ").ToLowerInvariant();
    }

    public static int ClampZoneLedCount(int requested, int ledsMin, int ledsMax)
    {
        var min = Math.Clamp(ledsMin, 0, MaxSafeZoneLeds);
        var max = Math.Clamp(ledsMax, min, MaxSafeZoneLeds);
        return Math.Clamp(requested, min, max);
    }

    private static int ClampZoneLedCount(int requested, uint ledsMin, uint ledsMax)
    {
        var min = (int)Math.Min(ledsMin, (uint)MaxSafeZoneLeds);
        var max = (int)Math.Min(ledsMax, (uint)MaxSafeZoneLeds);
        if (max < min) max = min;
        return Math.Clamp(requested, min, max);
    }

    /// <summary>
    /// Upserts a single zone size into an <see cref="RgbHardwareConfig"/> while preserving all sibling zones
    /// configured on the same device.
    /// </summary>
    public static RgbHardwareConfig UpsertDeviceZoneConfig(
        RgbHardwareConfig config,
        string stableKey,
        string deviceName,
        string vendor,
        RgbZoneSizeSetting updatedZone,
        IReadOnlyList<RgbZoneInfo>? currentDeviceZones = null)
    {
        var deviceConfigs = (config.DeviceConfigs ?? []).ToList();
        var existingIdx = FindDeviceConfigIndex(deviceConfigs, stableKey, vendor, deviceName);
        var existing = existingIdx >= 0 ? deviceConfigs[existingIdx] : null;

        var mergedZones = (existing?.Zones ?? []).ToList();

        // Snapshot any already-sized resizable sibling zones from live hardware if not yet recorded
        if (currentDeviceZones is not null)
        {
            foreach (var liveZone in currentDeviceZones)
            {
                if (!liveZone.IsResizable || liveZone.LedCount <= 0 || liveZone.Index == updatedZone.ZoneIndex)
                {
                    continue;
                }

                var alreadyTracked = mergedZones.Any(z =>
                    z.ZoneIndex == liveZone.Index ||
                    (!string.IsNullOrWhiteSpace(liveZone.Name) && z.ZoneName.Equals(liveZone.Name, StringComparison.OrdinalIgnoreCase)));

                if (!alreadyTracked)
                {
                    mergedZones.Add(new RgbZoneSizeSetting(liveZone.Index, liveZone.Name, liveZone.LedCount));
                }
            }
        }

        var zoneIdx = mergedZones.FindIndex(z =>
            z.ZoneIndex == updatedZone.ZoneIndex ||
            (!string.IsNullOrWhiteSpace(updatedZone.ZoneName) && z.ZoneName.Equals(updatedZone.ZoneName, StringComparison.OrdinalIgnoreCase)));

        if (zoneIdx >= 0)
        {
            mergedZones[zoneIdx] = updatedZone;
        }
        else
        {
            mergedZones.Add(updatedZone);
        }

        mergedZones.Sort((a, b) => a.ZoneIndex.CompareTo(b.ZoneIndex));

        var updatedDeviceCfg = new RgbDeviceZoneConfig(
            StableKey: stableKey,
            DeviceName: deviceName,
            Vendor: vendor,
            Zones: mergedZones,
            DefaultAutoResizeLeds: existing?.DefaultAutoResizeLeds ?? 24);

        if (existingIdx >= 0)
        {
            deviceConfigs[existingIdx] = updatedDeviceCfg;
        }
        else
        {
            deviceConfigs.Add(updatedDeviceCfg);
        }

        return config with { DeviceConfigs = deviceConfigs };
    }

    private static int FindDeviceConfigIndex(IReadOnlyList<RgbDeviceZoneConfig> configs, string stableKey, string vendor, string deviceName)
    {
        for (var i = 0; i < configs.Count; i++)
        {
            if (configs[i].StableKey.Equals(stableKey, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        var normalizedVendor = string.IsNullOrWhiteSpace(vendor) ? "Generic" : vendor.Trim();
        for (var i = 0; i < configs.Count; i++)
        {
            var cfgVendor = string.IsNullOrWhiteSpace(configs[i].Vendor) ? "Generic" : configs[i].Vendor.Trim();
            if (cfgVendor.Equals(normalizedVendor, StringComparison.OrdinalIgnoreCase) &&
                configs[i].DeviceName.Trim().Equals(deviceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Selects the best mode index for software color control:
    /// PerLed (Direct / Custom) &gt; other PerLed modes &gt; Static (ModeSpecific) &gt; fallback 0.
    /// </summary>
    public static int SelectBestSoftwareModeIndex(IReadOnlyList<RgbModeInfo> modes)
    {
        if (modes is null || modes.Count == 0)
        {
            return -1;
        }

        // 1. PerLed Direct
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsPerLed(modes[i]) && modes[i].Name.Equals("Direct", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 2. PerLed Custom
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsPerLed(modes[i]) && modes[i].Name.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 3. PerLed Static
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsPerLed(modes[i]) && modes[i].Name.Equals("Static", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 4. Any other PerLed mode (excluding "Off")
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsPerLed(modes[i]) && !modes[i].Name.Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 5. Any PerLed mode at all
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsPerLed(modes[i]))
            {
                return modes[i].Index;
            }
        }

        // 6. ModeSpecific Static
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsModeSpecific(modes[i]) && modes[i].Name.Equals("Static", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 7. Any other ModeSpecific mode (excluding "Off")
        for (var i = 0; i < modes.Count; i++)
        {
            if (IsModeSpecific(modes[i]) && !modes[i].Name.Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        // 8. Name fallback if ColorModeName metadata was omitted
        for (var i = 0; i < modes.Count; i++)
        {
            if (modes[i].Name.Equals("Direct", StringComparison.OrdinalIgnoreCase) ||
                modes[i].Name.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        for (var i = 0; i < modes.Count; i++)
        {
            if (modes[i].Name.Equals("Static", StringComparison.OrdinalIgnoreCase))
            {
                return modes[i].Index;
            }
        }

        return modes[0].Index;
    }

    private static bool IsPerLed(RgbModeInfo mode) =>
        mode.ColorModeName.Equals("PerLed", StringComparison.OrdinalIgnoreCase);

    private static bool IsModeSpecific(RgbModeInfo mode) =>
        mode.ColorModeName.Equals("ModeSpecific", StringComparison.OrdinalIgnoreCase);

    public bool TryConnect(out string error) => TryConnect(DefaultHost, DefaultPort, out error);

    public bool TryConnect(string host, int port, out string error)
    {
        error = string.Empty;
        lock (_syncLock)
        {
            DisconnectInternal();
            try
            {
                var client = new OpenRgbClient(host, port, "WinState Migrator RGB", autoConnect: false, 2500);
                client.Connect();
                _client = client;
                ApplySavedZoneSizesLocked();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    public void Disconnect()
    {
        lock (_syncLock)
        {
            DisconnectInternal();
        }
    }

    private void DisconnectInternal()
    {
        if (_client is not null)
        {
            try { _client.Dispose(); } catch { }
            _client = null;
        }
    }

    public int ReapplySavedZoneSizes(string? customConfigPath = null)
    {
        lock (_syncLock)
        {
            return ApplySavedZoneSizesLocked(customConfigPath);
        }
    }

    private int ApplySavedZoneSizesLocked(string? customConfigPath = null)
    {
        if (_client is null || !_client.Connected)
        {
            return 0;
        }

        try
        {
            var config = LoadHardwareConfig(customConfigPath);
            if (!config.AutoApplyZoneSizesOnConnect || config.DeviceConfigs.Count == 0)
            {
                return 0;
            }

            var controllers = _client.GetAllControllerData();
            var resizedDevices = new Dictionary<int, List<(int ZoneIndex, int TargetCount)>>();
            var appliedCount = 0;

            for (var devIdx = 0; devIdx < controllers.Length; devIdx++)
            {
                var dev = controllers[devIdx];
                if (dev.Zones is null || dev.Zones.Length == 0)
                {
                    continue;
                }

                var vendor = string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor.Trim();
                var stableKey = BuildStableDeviceKey(vendor, dev.Name, dev.Serial, dev.Location);
                var cfgIdx = FindDeviceConfigIndex(config.DeviceConfigs, stableKey, vendor, dev.Name ?? string.Empty);
                if (cfgIdx < 0)
                {
                    continue;
                }

                var savedZones = config.DeviceConfigs[cfgIdx].Zones;
                foreach (var zCfg in savedZones)
                {
                    if (zCfg.LedCount <= 0)
                    {
                        continue;
                    }

                    var targetZoneIdx = ResolveZoneIndex(dev, zCfg);
                    if (targetZoneIdx < 0)
                    {
                        continue;
                    }

                    var zone = dev.Zones[targetZoneIdx];
                    if (zone.LedsMax <= zone.LedsMin)
                    {
                        continue;
                    }

                    var clamped = ClampZoneLedCount(zCfg.LedCount, zone.LedsMin, zone.LedsMax);
                    var currentCount = (int)Math.Min(zone.LedCount, int.MaxValue);
                    if (clamped <= 0 || clamped == currentCount)
                    {
                        continue;
                    }

                    try
                    {
                        _client.ResizeZone(devIdx, targetZoneIdx, clamped);
                        appliedCount++;
                        LiveTerminalBus.Info($"Auto-restored zone '{zone.Name}' on '{dev.Name}' to {clamped} LED(s).");

                        if (!resizedDevices.TryGetValue(devIdx, out var list))
                        {
                            list = [];
                            resizedDevices[devIdx] = list;
                        }
                        list.Add((targetZoneIdx, clamped));
                    }
                    catch (Exception ex)
                    {
                        LiveTerminalBus.Warn($"Failed to auto-resize zone '{zone.Name}' on '{dev.Name}': {ex.Message}");
                    }
                }
            }

            // ResizeZone is fire-and-forget; briefly poll updated controller data so GetDevices() immediately observes the new LED counts
            foreach (var (devIdx, expectedZones) in resizedDevices)
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    Thread.Sleep(40);
                    try
                    {
                        var refreshed = _client.GetControllerData(devIdx);
                        var allMatched = expectedZones.All(t =>
                            t.ZoneIndex < refreshed.Zones.Length &&
                            (int)Math.Min(refreshed.Zones[t.ZoneIndex].LedCount, int.MaxValue) == t.TargetCount);
                        if (allMatched)
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            }

            return appliedCount;
        }
        catch
        {
            return 0;
        }
    }

    private static int ResolveZoneIndex(Device dev, RgbZoneSizeSetting setting)
    {
        if (dev.Zones is null || dev.Zones.Length == 0)
        {
            return -1;
        }

        if (setting.ZoneIndex >= 0 && setting.ZoneIndex < dev.Zones.Length)
        {
            var byIdx = dev.Zones[setting.ZoneIndex];
            if (string.IsNullOrWhiteSpace(setting.ZoneName) ||
                (byIdx.Name ?? string.Empty).Equals(setting.ZoneName, StringComparison.OrdinalIgnoreCase))
            {
                return setting.ZoneIndex;
            }
        }

        if (!string.IsNullOrWhiteSpace(setting.ZoneName))
        {
            for (var i = 0; i < dev.Zones.Length; i++)
            {
                if ((dev.Zones[i].Name ?? string.Empty).Equals(setting.ZoneName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    public IReadOnlyList<RgbDeviceInfo> GetDevices()
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return [];
            }

            var controllers = _client.GetAllControllerData();
            var list = new List<RgbDeviceInfo>(controllers.Length);

            for (var i = 0; i < controllers.Length; i++)
            {
                list.Add(MapDevice(i, controllers[i]));
            }

            return list;
        }
    }

    private static RgbDeviceInfo MapDevice(int index, Device dev)
    {
        var vendor = string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor.Trim();
        var name = string.IsNullOrWhiteSpace(dev.Name) ? $"RGB Device {index}" : dev.Name;
        var description = dev.Description?.Trim() ?? string.Empty;
        var serial = dev.Serial?.Trim() ?? string.Empty;
        var location = dev.Location?.Trim() ?? string.Empty;
        var stableKey = BuildStableDeviceKey(vendor, name, serial, location);

        var modes = MapModes(dev.Modes);
        var zones = MapZones(index, dev.Zones);

        var activeModeName = dev.Modes is not null && dev.ActiveModeIndex >= 0 && dev.ActiveModeIndex < dev.Modes.Length
            ? dev.Modes[dev.ActiveModeIndex].Name ?? "Unknown"
            : "Unknown";

        var firstColor = dev.Colors is { Length: > 0 } ? dev.Colors[0] : new ORgbColor(0, 0, 0);
        var primaryHex = ToHex(firstColor.R, firstColor.G, firstColor.B);

        return new RgbDeviceInfo(
            Index: index,
            Name: name,
            DeviceType: dev.Type.ToString(),
            Vendor: vendor,
            LedCount: dev.Leds?.Length ?? 0,
            ActiveModeIndex: dev.ActiveModeIndex,
            ActiveModeName: activeModeName,
            PrimaryColorHex: primaryHex,
            Modes: modes,
            Description: description,
            Serial: serial,
            Location: location,
            StableKey: stableKey,
            Zones: zones);
    }

    private static IReadOnlyList<RgbModeInfo> MapModes(Mode[]? rawModes)
    {
        if (rawModes is null || rawModes.Length == 0)
        {
            return [];
        }

        var modes = new List<RgbModeInfo>(rawModes.Length);
        for (var idx = 0; idx < rawModes.Length; idx++)
        {
            var m = rawModes[idx];
            modes.Add(new RgbModeInfo(
                Index: idx,
                Name: string.IsNullOrWhiteSpace(m.Name) ? $"Mode {idx}" : m.Name,
                ColorModeName: m.ColorMode.ToString(),
                ColorCount: m.Colors?.Length ?? 0,
                SupportsBrightness: m.SupportsBrightness,
                SupportsSpeed: m.SupportsSpeed));
        }

        return modes;
    }

    private static IReadOnlyList<RgbZoneInfo> MapZones(int deviceIndex, Zone[]? rawZones)
    {
        if (rawZones is null || rawZones.Length == 0)
        {
            return [];
        }

        var zones = new List<RgbZoneInfo>(rawZones.Length);
        for (var zIdx = 0; zIdx < rawZones.Length; zIdx++)
        {
            var z = rawZones[zIdx];
            zones.Add(new RgbZoneInfo(
                Index: zIdx,
                DeviceIndex: deviceIndex,
                Name: string.IsNullOrWhiteSpace(z.Name) ? $"Zone {zIdx + 1}" : z.Name,
                ZoneType: z.Type.ToString(),
                LedCount: (int)Math.Min(z.LedCount, int.MaxValue),
                LedsMin: (int)Math.Min(z.LedsMin, int.MaxValue),
                LedsMax: (int)Math.Min(z.LedsMax, int.MaxValue)));
        }

        return zones;
    }

    /// <summary>
    /// Resizes a hardware RGB zone (e.g., Gigabyte D_LED1 / D_LED2 ARGB headers), verifies the updated LED count
    /// via controller polling, persists the size in <c>rgb_config.json</c>, and optionally illuminates the zone.
    /// </summary>
    public (bool Ok, RgbDeviceInfo? UpdatedDevice, string Message) ResizeDeviceZone(
        int deviceIndex,
        int zoneIndex,
        int newLedCount,
        (byte R, byte G, byte B)? previewColor = null,
        string? customConfigPath = null)
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return (false, null, "Not connected to RGB hardware engine.");
            }

            Device dev;
            try
            {
                dev = _client.GetControllerData(deviceIndex);
            }
            catch (Exception ex)
            {
                return (false, null, $"Could not query device #{deviceIndex}: {ex.Message}");
            }

            if (dev.Zones is null || zoneIndex < 0 || zoneIndex >= dev.Zones.Length)
            {
                return (false, MapDevice(deviceIndex, dev), $"Zone index {zoneIndex} is out of range for '{dev.Name}'.");
            }

            var zone = dev.Zones[zoneIndex];
            if (zone.LedsMax <= zone.LedsMin)
            {
                return (false, MapDevice(deviceIndex, dev), $"Zone '{zone.Name}' is fixed-size ({zone.LedCount} LEDs) and cannot be resized.");
            }

            var clampedCount = ClampZoneLedCount(newLedCount, zone.LedsMin, zone.LedsMax);

            try
            {
                LiveTerminalBus.Info($"Resizing zone '{zone.Name}' on '{dev.Name}' to {clampedCount} LED(s)...");
                _client.ResizeZone(deviceIndex, zoneIndex, clampedCount);
            }
            catch (Exception ex)
            {
                return (false, MapDevice(deviceIndex, dev), $"Failed to resize '{zone.Name}': {ex.Message}");
            }

            var updatedDev = dev;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                Thread.Sleep(40);
                try
                {
                    updatedDev = _client.GetControllerData(deviceIndex);
                    if (zoneIndex < updatedDev.Zones.Length &&
                        (int)Math.Min(updatedDev.Zones[zoneIndex].LedCount, int.MaxValue) == clampedCount)
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }

            var actualCount = zoneIndex < updatedDev.Zones.Length
                ? (int)Math.Min(updatedDev.Zones[zoneIndex].LedCount, int.MaxValue)
                : -1;

            if (actualCount != clampedCount)
            {
                var mappedMismatch = MapDevice(deviceIndex, updatedDev);
                return (false, mappedMismatch,
                    $"Hardware did not apply zone resize for '{zone.Name}' (requested {clampedCount}, reported {actualCount}). Ensure vendor RGB apps/services (GCC) are stopped.");
            }

            // Persist in rgb_config.json while preserving sibling zones on this device
            var mappedBeforePreview = MapDevice(deviceIndex, updatedDev);
            var hwConfig = LoadHardwareConfig(customConfigPath);
            var zoneName = string.IsNullOrWhiteSpace(zone.Name) ? $"Zone {zoneIndex + 1}" : zone.Name;
            var updatedCfg = UpsertDeviceZoneConfig(
                hwConfig,
                mappedBeforePreview.StableKey,
                mappedBeforePreview.Name,
                mappedBeforePreview.Vendor,
                new RgbZoneSizeSetting(zoneIndex, zoneName, clampedCount),
                mappedBeforePreview.Zones);
            SaveHardwareConfig(updatedCfg, customConfigPath);

            if (previewColor.HasValue && clampedCount > 0)
            {
                try
                {
                    var perLedIdx = FindBestPerLedModeIndex(updatedDev);
                    if (perLedIdx >= 0 && updatedDev.ActiveModeIndex != perLedIdx)
                    {
                        _client.UpdateMode(deviceIndex, perLedIdx);
                        updatedDev = _client.GetControllerData(deviceIndex);
                    }

                    var zoneColors = new ORgbColor[clampedCount];
                    Array.Fill(zoneColors, new ORgbColor(previewColor.Value.R, previewColor.Value.G, previewColor.Value.B));
                    _client.UpdateZoneLeds(deviceIndex, zoneIndex, zoneColors);
                    updatedDev = _client.GetControllerData(deviceIndex);
                }
                catch (Exception ex)
                {
                    LiveTerminalBus.Warn($"Zone resized to {clampedCount} LEDs, but preview illumination failed: {ex.Message}");
                }
            }

            var finalMapped = MapDevice(deviceIndex, updatedDev);
            InvalidateEffectTargets();
            LiveTerminalBus.Success($"Zone '{zoneName}' on '{finalMapped.Name}' configured to {clampedCount} LED(s) and saved.");
            return (true, finalMapped, $"Resized '{zoneName}' on '{finalMapped.Name}' to {clampedCount} LED(s) and saved.");
        }
    }

    public bool ApplyColorToZone(int deviceIndex, int zoneIndex, byte r, byte g, byte b, bool isolateZone = false, int brightnessPercent = 100)
    {
        var (sr, sg, sb) = ScaleRgbByBrightness(r, g, b, brightnessPercent);
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return false;
            }

            try
            {
                var dev = _client.GetControllerData(deviceIndex);
                if (dev.Zones is null || zoneIndex < 0 || zoneIndex >= dev.Zones.Length)
                {
                    return false;
                }

                var targetCount = (int)Math.Min(dev.Zones[zoneIndex].LedCount, int.MaxValue);
                if (targetCount <= 0)
                {
                    return false;
                }

                var perLedIdx = FindBestPerLedModeIndex(dev);
                if (perLedIdx >= 0 && dev.ActiveModeIndex != perLedIdx)
                {
                    _client.UpdateMode(deviceIndex, perLedIdx);
                    dev = _client.GetControllerData(deviceIndex);
                }
                else if (perLedIdx < 0 &&
                         (dev.ActiveModeIndex < 0 || dev.ActiveModeIndex >= dev.Modes.Length ||
                          dev.Modes[dev.ActiveModeIndex].ColorMode != ColorMode.PerLed))
                {
                    return false;
                }

                if (isolateZone)
                {
                    for (var sIdx = 0; sIdx < dev.Zones.Length; sIdx++)
                    {
                        if (sIdx == zoneIndex) continue;
                        var siblingCount = (int)Math.Min(dev.Zones[sIdx].LedCount, int.MaxValue);
                        if (siblingCount <= 0) continue;

                        var blackColors = new ORgbColor[siblingCount];
                        try { _client.UpdateZoneLeds(deviceIndex, sIdx, blackColors); } catch { }
                    }
                }

                var zoneColors = new ORgbColor[targetCount];
                Array.Fill(zoneColors, new ORgbColor(sr, sg, sb));
                _client.UpdateZoneLeds(deviceIndex, zoneIndex, zoneColors);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TestZone(int deviceIndex, int zoneIndex, byte r, byte g, byte b, bool isolateZone = true, int brightnessPercent = 100) =>
        ApplyColorToZone(deviceIndex, zoneIndex, r, g, b, isolateZone, brightnessPercent);

    /// <summary>
    /// Isolates a zone and runs a brief chase + pulse test across every LED so the user can visually confirm
    /// which physical ARGB header the fans are connected to and that all daisy-chained LEDs light up.
    /// </summary>
    public async Task FlashTestZoneAsync(int deviceIndex, int zoneIndex, byte r, byte g, byte b, CancellationToken ct = default, int brightnessPercent = 100)
    {
        var (sr, sg, sb) = ScaleRgbByBrightness(r, g, b, brightnessPercent);
        int ledCount;
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return;
            }

            var dev = _client.GetControllerData(deviceIndex);
            if (dev.Zones is null || zoneIndex < 0 || zoneIndex >= dev.Zones.Length)
            {
                return;
            }

            ledCount = (int)Math.Min(dev.Zones[zoneIndex].LedCount, int.MaxValue);
            if (ledCount <= 0)
            {
                return;
            }

            var perLedIdx = FindBestPerLedModeIndex(dev);
            if (perLedIdx >= 0 && dev.ActiveModeIndex != perLedIdx)
            {
                _client.UpdateMode(deviceIndex, perLedIdx);
                dev = _client.GetControllerData(deviceIndex);
            }

            for (var sIdx = 0; sIdx < dev.Zones.Length; sIdx++)
            {
                if (sIdx == zoneIndex) continue;
                var sibCount = (int)Math.Min(dev.Zones[sIdx].LedCount, int.MaxValue);
                if (sibCount <= 0) continue;
                try { _client.UpdateZoneLeds(deviceIndex, sIdx, new ORgbColor[sibCount]); } catch { }
            }
        }

        // Comet sweep along the zone's LEDs
        var step = ledCount <= 28 ? 1 : Math.Max(1, ledCount / 28);
        var delayMs = ledCount <= 12 ? 38 : 22;

        for (var head = 0; head < ledCount; head += step)
        {
            ct.ThrowIfCancellationRequested();
            var frame = new ORgbColor[ledCount];
            frame[head] = new ORgbColor(sr, sg, sb);
            if (head - 1 >= 0)
            {
                frame[head - 1] = new ORgbColor((byte)(sr * 0.45), (byte)(sg * 0.45), (byte)(sb * 0.45));
            }
            if (head - 2 >= 0)
            {
                frame[head - 2] = new ORgbColor((byte)(sr * 0.15), (byte)(sg * 0.15), (byte)(sb * 0.15));
            }

            lock (_syncLock)
            {
                if (_client is null || !_client.Connected) return;
                try { _client.UpdateZoneLeds(deviceIndex, zoneIndex, frame); } catch { return; }
            }

            await Task.Delay(delayMs, ct);
        }

        // Brief full-zone verification pulse, ending solid lit
        var full = new ORgbColor[ledCount];
        Array.Fill(full, new ORgbColor(sr, sg, sb));
        var dim = new ORgbColor[ledCount];
        Array.Fill(dim, new ORgbColor((byte)(sr / 6), (byte)(sg / 6), (byte)(sb / 6)));

        for (var pulse = 0; pulse < 2; pulse++)
        {
            ct.ThrowIfCancellationRequested();
            lock (_syncLock)
            {
                if (_client is null || !_client.Connected) return;
                try { _client.UpdateZoneLeds(deviceIndex, zoneIndex, full); } catch { return; }
            }
            await Task.Delay(130, ct);

            if (pulse == 0)
            {
                ct.ThrowIfCancellationRequested();
                lock (_syncLock)
                {
                    if (_client is null || !_client.Connected) return;
                    try { _client.UpdateZoneLeds(deviceIndex, zoneIndex, dim); } catch { return; }
                }
                await Task.Delay(110, ct);
            }
        }
    }

    public int ApplyStaticColorToAll(byte r, byte g, byte b, int brightnessPercent = 100) =>
        ApplyStaticColorToAllDetailed(r, g, b, brightnessPercent).UpdatedDevices;

    public RgbApplyResult ApplyStaticColorToAllDetailed(
        byte r,
        byte g,
        byte b,
        int brightnessPercent = 100,
        IReadOnlySet<string>? excludedDeviceKeys = null)
    {
        var (sr, sg, sb) = ScaleRgbByBrightness(r, g, b, brightnessPercent);
        var effectiveExcluded = excludedDeviceKeys ?? GetEffectiveExcludedDeviceKeysSnapshot();

        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return new RgbApplyResult(0, 0, Array.Empty<string>(), "Not connected to RGB hardware engine.");
            }

            var controllers = _client.GetAllControllerData();
            var updated = 0;
            var excludedCount = 0;
            var unconfigured = new List<string>();

            for (var i = 0; i < controllers.Length; i++)
            {
                var dev = controllers[i];
                var vendor = string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor.Trim();
                var stableKey = BuildStableDeviceKey(vendor, dev.Name, dev.Serial, dev.Location);
                if (effectiveExcluded.Contains(stableKey))
                {
                    excludedCount++;
                    continue;
                }

                var targetModeIdx = SelectBestSoftwareModeIndex(MapModes(dev.Modes));
                if (targetModeIdx < 0)
                {
                    continue;
                }

                var hasResizableZones = dev.Zones is not null && dev.Zones.Any(z => z.LedsMax > z.LedsMin);
                var targetMode = dev.Modes[targetModeIdx];

                if (dev.Colors.Length == 0 &&
                    (targetMode.ColorMode != ColorMode.ModeSpecific || (targetMode.Colors?.Length ?? 0) == 0))
                {
                    if (hasResizableZones)
                    {
                        unconfigured.Add(string.IsNullOrWhiteSpace(dev.Name) ? $"Device #{i}" : dev.Name);
                    }
                    continue;
                }

                try
                {
                    if (CommitDeviceModeAndColorLocked(i, dev, targetModeIdx, sr, sg, sb))
                    {
                        updated++;
                    }
                    else if (hasResizableZones && dev.Colors.Length == 0)
                    {
                        unconfigured.Add(string.IsNullOrWhiteSpace(dev.Name) ? $"Device #{i}" : dev.Name);
                    }
                }
                catch
                {
                    // Continue updating remaining controllers even if one rejects mode/LED update
                }
            }

            var hex = ToHex(sr, sg, sb);
            var exclNote = excludedCount > 0 ? $" (excluded {excludedCount} device(s))" : string.Empty;
            var summary = unconfigured.Count == 0
                ? $"Applied {hex} ({Math.Clamp(brightnessPercent, 0, 100)}%) to {updated} RGB device(s){exclNote}."
                : $"Applied {hex} ({Math.Clamp(brightnessPercent, 0, 100)}%) to {updated} RGB device(s){exclNote}; skipped {unconfigured.Count} unconfigured 0-LED device(s) ({string.Join(", ", unconfigured)}) — configure zone LED count.";

            return new RgbApplyResult(updated, unconfigured.Count, unconfigured, summary);
        }
    }

    public bool ApplyToSingleDevice(int deviceIndex, int? modeIndex, byte r, byte g, byte b, int brightnessPercent = 100) =>
        ApplyToSingleDeviceDetailed(deviceIndex, modeIndex, r, g, b, brightnessPercent).Ok;

    public (bool Ok, bool NeedsZoneResize, string Message) ApplyToSingleDeviceDetailed(
        int deviceIndex,
        int? modeIndex,
        byte r,
        byte g,
        byte b,
        int brightnessPercent = 100)
    {
        var (sr, sg, sb) = ScaleRgbByBrightness(r, g, b, brightnessPercent);
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return (false, false, "Not connected to RGB hardware engine.");
            }

            Device dev;
            try
            {
                dev = _client.GetControllerData(deviceIndex);
            }
            catch (Exception ex)
            {
                return (false, false, $"Could not query device #{deviceIndex}: {ex.Message}");
            }

            var targetModeIdx = modeIndex.HasValue && modeIndex.Value >= 0 && modeIndex.Value < dev.Modes.Length
                ? modeIndex.Value
                : SelectBestSoftwareModeIndex(MapModes(dev.Modes));

            if (targetModeIdx < 0)
            {
                return (false, false, $"Device '{dev.Name}' exposes no controllable lighting modes.");
            }

            var mode = dev.Modes[targetModeIdx];
            var hasUnconfiguredResizableZones = dev.Colors.Length == 0 &&
                dev.Zones is not null &&
                dev.Zones.Any(z => z.LedsMax > z.LedsMin && z.LedCount == 0);

            if (mode.ColorMode == ColorMode.PerLed && dev.Colors.Length == 0)
            {
                var msg = hasUnconfiguredResizableZones
                    ? $"'{dev.Name}' has 0 LEDs configured on its ARGB zone(s). Set zone LED count (e.g., 24) before applying {mode.Name}."
                    : $"'{dev.Name}' reports 0 addressable LEDs for mode '{mode.Name}'.";
                return (false, hasUnconfiguredResizableZones, msg);
            }

            try
            {
                var ok = CommitDeviceModeAndColorLocked(deviceIndex, dev, targetModeIdx, sr, sg, sb);
                if (!ok)
                {
                    return (false, hasUnconfiguredResizableZones,
                        hasUnconfiguredResizableZones
                            ? $"'{dev.Name}' needs zone LED sizing before applying '{mode.Name}'."
                            : $"Could not apply '{mode.Name}' to '{dev.Name}'.");
                }

                return (true, false, $"Updated '{dev.Name}' to {ToHex(sr, sg, sb)} ({mode.Name}, {Math.Clamp(brightnessPercent, 0, 100)}%).");
            }
            catch (Exception ex)
            {
                return (false, hasUnconfiguredResizableZones, $"Failed updating '{dev.Name}': {ex.Message}");
            }
        }
    }

    public (bool Ok, string Message) SaveDeviceMode(int deviceIndex, int? modeIndex = null)
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return (false, "Not connected to RGB hardware engine.");
            }

            try
            {
                var dev = _client.GetControllerData(deviceIndex);
                if (dev.Modes is null || dev.Modes.Length == 0)
                {
                    return (false, $"'{dev.Name}' exposes no modes to save.");
                }

                var targetModeIdx = modeIndex.HasValue && modeIndex.Value >= 0 && modeIndex.Value < dev.Modes.Length
                    ? modeIndex.Value
                    : dev.ActiveModeIndex;

                if (targetModeIdx < 0 || targetModeIdx >= dev.Modes.Length)
                {
                    return (false, $"'{dev.Name}' has no active mode to save.");
                }

                var modeName = string.IsNullOrWhiteSpace(dev.Modes[targetModeIdx].Name)
                    ? $"Mode #{targetModeIdx}"
                    : dev.Modes[targetModeIdx].Name;

                _client.SaveMode(deviceIndex, targetModeIdx);
                LiveTerminalBus.Success($"Saved mode '{modeName}' to device memory on '{dev.Name}'.");
                return (true, $"Saved '{modeName}' to onboard device memory on '{dev.Name}'.");
            }
            catch (Exception ex)
            {
                return (false, $"Device did not accept flash save (controller may be volatile/software-only): {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Wave 6: Turns off all OpenRGB devices (especially Motherboard / RAM / GPU ARGB zones)
    /// during Windows Shutdown / Sleep and optionally commits #000000 to onboard controller flash
    /// so motherboard RGB does not glow during S5 soft-off standby.
    /// </summary>
    public (int BlackedOutDevices, int SavedToControllerCount, string Summary) ApplyShutdownLightsOut(bool persistToControllerFlash = true)
    {
        if (!IsConnected && !TryConnect(out var connErr))
        {
            return (0, 0, $"OpenRGB not connected ({connErr}).");
        }

        var blackedOut = 0;
        var savedCount = 0;

        try
        {
            blackedOut = ApplyStaticColorToAll(0, 0, 0, brightnessPercent: 0);

            if (persistToControllerFlash)
            {
                var devices = GetDevices();
                foreach (var dev in devices)
                {
                    // Prioritize Motherboard, DRAM, LED Strip, Cooler, GPU onboard flash controllers
                    try
                    {
                        // Look for an explicit hardware "Off" mode first, otherwise save current #000000 static mode
                        var offMode = dev.Modes.FirstOrDefault(m =>
                            m.Name.Equals("Off", StringComparison.OrdinalIgnoreCase) ||
                            m.Name.Equals("Turn Off", StringComparison.OrdinalIgnoreCase));
                        if (offMode is not null)
                        {
                            ApplyToSingleDevice(dev.Index, offMode.Index, 0, 0, 0, brightnessPercent: 0);
                            var (ok, _) = SaveDeviceMode(dev.Index, offMode.Index);
                            if (ok) savedCount++;
                        }
                        else
                        {
                            var (ok, _) = SaveDeviceMode(dev.Index);
                            if (ok) savedCount++;
                        }
                    }
                    catch
                    {
                        // Best-effort per controller
                    }
                }

                // Final pass ensuring all direct LEDs remain #000000
                blackedOut = Math.Max(blackedOut, ApplyStaticColorToAll(0, 0, 0, brightnessPercent: 0));
            }

            var msg = $"Shutdown Lights-Out applied to {blackedOut} RGB device(s) ({savedCount} saved to onboard controller memory).";
            LiveTerminalBus.Info(msg);
            return (blackedOut, savedCount, msg);
        }
        catch (Exception ex)
        {
            var err = $"Shutdown Lights-Out error: {ex.Message}";
            LiveTerminalBus.Warn(err);
            return (blackedOut, savedCount, err);
        }
    }

    private bool CommitDeviceModeAndColorLocked(int deviceIndex, Device dev, int targetModeIdx, byte r, byte g, byte b)
    {
        if (_client is null || !_client.Connected || targetModeIdx < 0 || targetModeIdx >= dev.Modes.Length)
        {
            return false;
        }

        var mode = dev.Modes[targetModeIdx];
        var targetColor = new ORgbColor(r, g, b);

        // ModeSpecific modes (e.g., Gigabyte Static) hold color inside Mode.Colors rather than per-LED buffers
        if (mode.ColorMode == ColorMode.ModeSpecific && mode.Colors is { Length: > 0 })
        {
            var modeColors = new ORgbColor[mode.Colors.Length];
            Array.Fill(modeColors, targetColor);
            _client.UpdateMode(deviceIndex, targetModeIdx, colors: modeColors);

            if (dev.Colors.Length > 0)
            {
                var ledColors = new ORgbColor[dev.Colors.Length];
                Array.Fill(ledColors, targetColor);
                try { _client.UpdateLeds(deviceIndex, ledColors); } catch { }
            }

            return true;
        }

        // Hardware effect / Off modes that do not accept colors
        if (mode.ColorMode is ColorMode.None or ColorMode.Random)
        {
            if (dev.ActiveModeIndex != targetModeIdx)
            {
                _client.UpdateMode(deviceIndex, targetModeIdx);
            }
            return true;
        }

        // PerLed (Direct / Custom) — NEVER pass colors to UpdateMode or OpenRGB.NET throws ArgumentException
        if (dev.ActiveModeIndex != targetModeIdx)
        {
            _client.UpdateMode(deviceIndex, targetModeIdx);
            // Allow motherboard/HID microcontrollers (e.g., Gigabyte IT5701/IT5702 coming out of BIOS rainbow mode)
            // 60 ms to complete the USB feature-report mode transition before pushing Direct LED buffers.
            Thread.Sleep(60);
            dev = _client.GetControllerData(deviceIndex);
        }

        if (dev.Colors.Length == 0)
        {
            return false;
        }

        var colors = new ORgbColor[dev.Colors.Length];
        Array.Fill(colors, targetColor);
        _client.UpdateLeds(deviceIndex, colors);

        // Additional per-zone push for multi-zone resizable motherboard controllers (e.g., IT5701/IT5702 D_LED1 + D_LED2)
        if (dev.Zones is { Length: > 1 } && dev.Zones.Any(z => z.LedsMax > z.LedsMin))
        {
            for (var zIdx = 0; zIdx < dev.Zones.Length; zIdx++)
            {
                var zCount = (int)Math.Min(dev.Zones[zIdx].LedCount, int.MaxValue);
                if (zCount <= 0) continue;

                var zoneColors = new ORgbColor[zCount];
                Array.Fill(zoneColors, targetColor);
                try { _client.UpdateZoneLeds(deviceIndex, zIdx, zoneColors); } catch { }
            }
        }

        return true;
    }

    private sealed class EffectControllerTarget
    {
        public int DeviceIndex { get; init; }
        public int TotalColors { get; init; }
        public int[] ZoneLedCounts { get; init; } = [];
        public bool IsPerLed { get; init; }
        public int ModeIndex { get; init; }
        public int ModeColorCount { get; init; }
        public ORgbColor[] LedBuffer { get; init; } = [];
        public ORgbColor[] ModeColorBuffer { get; init; } = [];
        public bool HasLastSolidColor { get; set; }
        public ORgbColor LastSentSolidColor { get; set; }
    }

    public void UpdateLiveEffectParameters(byte r, byte g, byte b, int brightnessPercent, int speedPercent)
    {
        lock (_liveParamsLock)
        {
            _liveRed = r;
            _liveGreen = g;
            _liveBlue = b;
            _liveBrightnessPercent = Math.Clamp(brightnessPercent, 0, 100);
            _liveSpeedPercent = Math.Clamp(speedPercent, 10, 100);
        }
    }

    public void SetExcludedDeviceKeys(IEnumerable<string>? excludedKeys)
    {
        var next = excludedKeys is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(excludedKeys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase);

        lock (_liveParamsLock)
        {
            _liveExcludedDeviceKeys = next;
            _hasExplicitExcludedKeys = true;
        }
        InvalidateEffectTargets();
    }

    public void InvalidateEffectTargets() => Interlocked.Exchange(ref _effectTargetsDirtyFlag, 1);

    private HashSet<string> GetEffectiveExcludedDeviceKeysSnapshot()
    {
        lock (_liveParamsLock)
        {
            if (_hasExplicitExcludedKeys)
            {
                return new HashSet<string>(_liveExcludedDeviceKeys, StringComparer.OrdinalIgnoreCase);
            }
        }

        var cfg = LoadHardwareConfig();
        return cfg.DisabledDeviceKeys.Count > 0
            ? new HashSet<string>(cfg.DisabledDeviceKeys, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private List<EffectControllerTarget> RefreshEffectTargetsLocked(bool switchModes, IReadOnlySet<string> excludedKeys)
    {
        var targets = new List<EffectControllerTarget>();
        if (_client is null || !_client.Connected)
        {
            return targets;
        }

        var controllers = _client.GetAllControllerData();
        if (switchModes)
        {
            var switchedAny = false;
            for (var i = 0; i < controllers.Length; i++)
            {
                var dev = controllers[i];
                var vendor = string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor.Trim();
                var stableKey = BuildStableDeviceKey(vendor, dev.Name, dev.Serial, dev.Location);
                if (excludedKeys.Contains(stableKey))
                {
                    continue;
                }

                var modeIdx = SelectBestSoftwareModeIndex(MapModes(dev.Modes));
                if (modeIdx >= 0 &&
                    dev.Modes[modeIdx].ColorMode == ColorMode.PerLed &&
                    dev.ActiveModeIndex != modeIdx)
                {
                    try
                    {
                        _client.UpdateMode(i, modeIdx);
                        switchedAny = true;
                    }
                    catch { }
                }
            }

            if (switchedAny)
            {
                try { controllers = _client.GetAllControllerData(); } catch { }
            }
        }

        for (var i = 0; i < controllers.Length; i++)
        {
            var dev = controllers[i];
            var vendor = string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor.Trim();
            var stableKey = BuildStableDeviceKey(vendor, dev.Name, dev.Serial, dev.Location);
            if (excludedKeys.Contains(stableKey))
            {
                continue;
            }

            var modeIdx = SelectBestSoftwareModeIndex(MapModes(dev.Modes));
            if (modeIdx < 0) continue;

            var mode = dev.Modes[modeIdx];
            var isPerLed = mode.ColorMode == ColorMode.PerLed;
            var totalColors = dev.Colors?.Length ?? 0;
            var modeColorCount = mode.Colors?.Length ?? 0;
            var zoneCounts = (dev.Zones ?? [])
                .Select(z => (int)Math.Min(z.LedCount, int.MaxValue))
                .ToArray();

            targets.Add(new EffectControllerTarget
            {
                DeviceIndex = i,
                TotalColors = totalColors,
                ZoneLedCounts = zoneCounts,
                IsPerLed = isPerLed,
                ModeIndex = modeIdx,
                ModeColorCount = modeColorCount,
                LedBuffer = isPerLed && totalColors > 0 ? new ORgbColor[totalColors] : [],
                ModeColorBuffer = !isPerLed && modeColorCount > 0 ? new ORgbColor[modeColorCount] : []
            });
        }

        return targets;
    }

    /// <summary>
    /// Streams smooth software RGB effects (Breathing, RainbowWave, ColorCycle) to all included devices
    /// until cancelled, dynamically reflecting live color, brightness, speed, and zone/exclusion changes
    /// with reusable color buffers and zero unnecessary TCP polling.
    /// </summary>
    public async Task RunSoftwareEffectLoopAsync(
        RgbEffectKind effect,
        byte baseR,
        byte baseG,
        byte baseB,
        int speedPercent,
        CancellationToken cancellationToken,
        int brightnessPercent = 100,
        IReadOnlySet<string>? excludedDeviceKeys = null)
    {
        UpdateLiveEffectParameters(baseR, baseG, baseB, brightnessPercent, speedPercent);
        if (excludedDeviceKeys is not null)
        {
            SetExcludedDeviceKeys(excludedDeviceKeys);
        }

        if (effect == RgbEffectKind.LightsOut)
        {
            ApplyStaticColorToAllDetailed(0, 0, 0, 100, excludedDeviceKeys);
            return;
        }

        if (effect == RgbEffectKind.Static)
        {
            ApplyStaticColorToAllDetailed(baseR, baseG, baseB, brightnessPercent, excludedDeviceKeys);
            return;
        }

        HashSet<string> initialExcluded;
        lock (_liveParamsLock)
        {
            initialExcluded = _liveExcludedDeviceKeys.Count > 0
                ? new HashSet<string>(_liveExcludedDeviceKeys, StringComparer.OrdinalIgnoreCase)
                : GetEffectiveExcludedDeviceKeysSnapshot();
        }

        List<EffectControllerTarget> targets;
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected) return;
            targets = RefreshEffectTargetsLocked(switchModes: true, initialExcluded);
            Interlocked.Exchange(ref _effectTargetsDirtyFlag, 0);
        }

        var phase = 0.0;
        var tick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)); // 20 FPS smooth, minimal CPU

        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            byte curR;
            byte curG;
            byte curB;
            int curBrightness;
            int curSpeed;
            HashSet<string>? refreshExcluded = null;

            lock (_liveParamsLock)
            {
                curR = _liveRed;
                curG = _liveGreen;
                curB = _liveBlue;
                curBrightness = _liveBrightnessPercent;
                curSpeed = _liveSpeedPercent;
                if (Volatile.Read(ref _effectTargetsDirtyFlag) == 1)
                {
                    refreshExcluded = new HashSet<string>(_liveExcludedDeviceKeys, StringComparer.OrdinalIgnoreCase);
                }
            }

            var speedScale = Math.Clamp(curSpeed, 10, 100) / 50.0;
            var brightnessScale = Math.Clamp(curBrightness, 0, 100) / 100.0;
            phase += 0.06 * speedScale;
            tick++;

            lock (_syncLock)
            {
                if (_client is null || !_client.Connected) return;

                if (Interlocked.Exchange(ref _effectTargetsDirtyFlag, 0) == 1)
                {
                    try
                    {
                        targets = RefreshEffectTargetsLocked(switchModes: false, refreshExcluded ?? initialExcluded);
                    }
                    catch { }
                }

                foreach (var target in targets)
                {
                    if (target.IsPerLed)
                    {
                        if (target.TotalColors <= 0 || target.LedBuffer.Length == 0) continue;

                        if (effect == RgbEffectKind.RainbowWave)
                        {
                            target.HasLastSolidColor = false;
                            FillRainbowWaveColors(target.LedBuffer, target.ZoneLedCounts, phase, brightnessScale);
                            try { _client.UpdateLeds(target.DeviceIndex, target.LedBuffer); } catch { }
                            continue;
                        }

                        ORgbColor solidColor;
                        if (effect == RgbEffectKind.Breathing)
                        {
                            var factor = brightnessScale * (0.12 + 0.88 * (0.5 + 0.5 * Math.Sin(phase)));
                            solidColor = new ORgbColor(
                                (byte)Math.Clamp(Math.Round(curR * factor), 0, 255),
                                (byte)Math.Clamp(Math.Round(curG * factor), 0, 255),
                                (byte)Math.Clamp(Math.Round(curB * factor), 0, 255));
                        }
                        else // ColorCycle
                        {
                            var hue = (phase * 35.0) % 360.0;
                            var (cr, cg, cb) = HsvToRgb(hue, 1.0, brightnessScale);
                            solidColor = new ORgbColor(cr, cg, cb);
                        }

                        if (target.HasLastSolidColor && target.LastSentSolidColor.Equals(solidColor))
                        {
                            continue;
                        }

                        Array.Fill(target.LedBuffer, solidColor);
                        target.LastSentSolidColor = solidColor;
                        target.HasLastSolidColor = true;
                        try { _client.UpdateLeds(target.DeviceIndex, target.LedBuffer); } catch { }
                    }
                    else if (target.ModeColorCount > 0 && target.ModeColorBuffer.Length > 0 && tick % 4 == 0)
                    {
                        ORgbColor c;
                        if (effect == RgbEffectKind.Breathing)
                        {
                            var factor = brightnessScale * (0.12 + 0.88 * (0.5 + 0.5 * Math.Sin(phase)));
                            c = new ORgbColor(
                                (byte)Math.Clamp(Math.Round(curR * factor), 0, 255),
                                (byte)Math.Clamp(Math.Round(curG * factor), 0, 255),
                                (byte)Math.Clamp(Math.Round(curB * factor), 0, 255));
                        }
                        else
                        {
                            var hue = (phase * (effect == RgbEffectKind.RainbowWave ? 50.0 : 35.0)) % 360.0;
                            var (cr, cg, cb) = HsvToRgb(hue, 1.0, brightnessScale);
                            c = new ORgbColor(cr, cg, cb);
                        }

                        if (target.HasLastSolidColor && target.LastSentSolidColor.Equals(c))
                        {
                            continue;
                        }

                        Array.Fill(target.ModeColorBuffer, c);
                        target.LastSentSolidColor = c;
                        target.HasLastSolidColor = true;
                        try { _client.UpdateMode(target.DeviceIndex, target.ModeIndex, colors: target.ModeColorBuffer); } catch { }
                    }
                }
            }
        }
    }

    private static void FillRainbowWaveColors(ORgbColor[] colors, int[] zoneLedCounts, double phase, double brightnessScale)
    {
        var nonZeroZones = zoneLedCounts.Count(c => c > 0);
        if (nonZeroZones > 1 && zoneLedCounts.Sum() == colors.Length)
        {
            var offset = 0;
            foreach (var zCount in zoneLedCounts)
            {
                if (zCount <= 0) continue;
                var denom = Math.Max(zCount, 8);
                for (var led = 0; led < zCount; led++)
                {
                    var hue = (phase * 50.0 + (led * 360.0 / denom)) % 360.0;
                    var (cr, cg, cb) = HsvToRgb(hue, 1.0, brightnessScale);
                    colors[offset + led] = new ORgbColor(cr, cg, cb);
                }
                offset += zCount;
            }
            return;
        }

        var fallbackDenom = Math.Max(colors.Length, 8);
        for (var led = 0; led < colors.Length; led++)
        {
            var hue = (phase * 50.0 + (led * 360.0 / fallbackDenom)) % 360.0;
            var (cr, cg, cb) = HsvToRgb(hue, 1.0, brightnessScale);
            colors[led] = new ORgbColor(cr, cg, cb);
        }
    }

    private static int FindBestPerLedModeIndex(Device dev)
    {
        if (dev.Modes is null || dev.Modes.Length == 0)
        {
            return -1;
        }

        for (var i = 0; i < dev.Modes.Length; i++)
        {
            if (dev.Modes[i].ColorMode == ColorMode.PerLed &&
                (dev.Modes[i].Name ?? string.Empty).Equals("Direct", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        for (var i = 0; i < dev.Modes.Length; i++)
        {
            if (dev.Modes[i].ColorMode == ColorMode.PerLed &&
                (dev.Modes[i].Name ?? string.Empty).Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        for (var i = 0; i < dev.Modes.Length; i++)
        {
            if (dev.Modes[i].ColorMode == ColorMode.PerLed)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Detects running vendor services, background RGB utilities, and Windows Dynamic Lighting locks that contend
    /// for motherboard/peripheral HID &amp; SMBus interfaces (e.g., Gigabyte Control Center / IT5701-IT5702).
    /// </summary>
    public static List<RgbVendorConflict> DetectVendorConflicts()
    {
        var conflicts = new List<RgbVendorConflict>();

        // 1. Sub-millisecond Service Control Manager query via advapi32.dll
        using (var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT))
        {
            if (!scm.IsInvalid)
            {
                foreach (var svcName in ConflictingServiceNames)
                {
                    try
                    {
                        using var svc = OpenService(scm, svcName, SERVICE_QUERY_STATUS);
                        if (svc.IsInvalid) continue;

                        if (QueryServiceStatus(svc, out var status) &&
                            status.dwCurrentState is SERVICE_RUNNING or SERVICE_START_PENDING)
                        {
                            conflicts.Add(new RgbVendorConflict(
                                Name: svcName,
                                Kind: "Service",
                                Detail: $"Windows service '{svcName}' is running and may lock motherboard/RGB HID interfaces.",
                                RequiresAdmin: true));
                        }
                    }
                    catch { }
                }
            }
        }

        // 2. Conflicting vendor background/tray processes (single Process.GetProcesses() snapshot)
        var conflictingSet = new HashSet<string>(ConflictingProcessNames, StringComparer.OrdinalIgnoreCase);
        var procHits = new Dictionary<string, (int FirstPid, bool RequiresAdmin)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (!conflictingSet.Contains(p.ProcessName))
                    {
                        continue;
                    }

                    var pName = p.ProcessName;
                    var pid = p.Id;
                    var isAdmin = p.SessionId == 0;

                    if (procHits.TryGetValue(pName, out var existing))
                    {
                        procHits[pName] = (existing.FirstPid == 0 ? pid : existing.FirstPid, existing.RequiresAdmin || isAdmin);
                    }
                    else
                    {
                        procHits[pName] = (pid, isAdmin);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        foreach (var (procName, info) in procHits)
        {
            conflicts.Add(new RgbVendorConflict(
                Name: procName,
                Kind: "Process",
                Detail: $"Process '{procName}' (PID {info.FirstPid}) is running and may contend for RGB HID/SMBus access.",
                RequiresAdmin: info.RequiresAdmin));
        }

        // 3. Windows 11 Dynamic Lighting HID lock check
        try
        {
            using var lightingKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Lighting", writable: false);
            var rawVal = lightingKey?.GetValue("AmbientLightingEnabled");
            if (rawVal is not null && Convert.ToInt32(rawVal) == 1)
            {
                conflicts.Add(new RgbVendorConflict(
                    Name: "Windows Dynamic Lighting",
                    Kind: "WindowsDynamicLighting",
                    Detail: @"HKCU\Software\Microsoft\Lighting\AmbientLightingEnabled = 1 (Windows 11 HID lighting lock active).",
                    RequiresAdmin: false));
            }
        }
        catch { }

        return conflicts;
    }

    public Task<(int StoppedCount, string Summary)> IsolateVendorConflictsAndReconnectAsync(CancellationToken ct = default) =>
        IsolateVendorConflictsAndReconnectAsync(disableWindowsDynamicLighting: false, ct);

    /// <summary>
    /// Stops conflicting vendor Windows Services (e.g., GigabyteUpdateService, GBTECService) and processes
    /// (GCC, RGBFusion, etc.), restarts the headless OpenRGB SDK server cleanly, reconnects, and auto-restores
    /// saved <c>rgb_config.json</c> zone LED counts.
    /// </summary>
    public async Task<(int StoppedCount, string Summary)> IsolateVendorConflictsAndReconnectAsync(
        bool disableWindowsDynamicLighting,
        CancellationToken ct = default)
    {
        var conflicts = DetectVendorConflicts();
        var stoppedCount = 0;
        var failedAdminItems = new List<string>();
        var dynamicLightingWarning = false;

        // 1. Stop conflicting Windows Services first so watchdog services don't respawn vendor apps
        foreach (var c in conflicts.Where(c => c.Kind == "Service"))
        {
            ct.ThrowIfCancellationRequested();
            var (ok, output) = await TryStopWindowsServiceAsync(c.Name, ct);
            if (ok)
            {
                stoppedCount++;
                LiveTerminalBus.Success($"Stopped service '{c.Name}'.");
            }
            else
            {
                failedAdminItems.Add(c.Name);
                LiveTerminalBus.Warn($"Could not stop service '{c.Name}': {output}");
            }
        }

        // 2. Terminate conflicting vendor processes in a single snapshot (never touch OpenRGB until we explicitly restart it below)
        var targetProcessNames = conflicts
            .Where(c => c.Kind == "Process" && !c.Name.Equals("OpenRGB", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (targetProcessNames.Count > 0)
        {
            var killedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deniedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (!targetProcessNames.Contains(p.ProcessName))
                        {
                            continue;
                        }

                        var pName = p.ProcessName;
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(1500);
                            killedNames.Add(pName);
                        }
                        catch (Exception ex)
                        {
                            if (ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
                            {
                                deniedNames.Add(pName);
                            }
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            foreach (var name in killedNames)
            {
                stoppedCount++;
                LiveTerminalBus.Success($"Terminated conflicting process '{name}'.");
            }

            foreach (var name in deniedNames.Where(n => !killedNames.Contains(n)))
            {
                failedAdminItems.Add(name);
                LiveTerminalBus.Warn($"Access denied terminating '{name}' (run as Administrator).");
            }
        }

        // 3. Handle Windows 11 Dynamic Lighting lock
        if (conflicts.Any(c => c.Kind == "WindowsDynamicLighting"))
        {
            if (disableWindowsDynamicLighting)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Lighting", writable: true);
                    key?.SetValue("AmbientLightingEnabled", 0, RegistryValueKind.DWord);
                    stoppedCount++;
                    LiveTerminalBus.Success("Disabled Windows Dynamic Lighting (AmbientLightingEnabled = 0).");
                }
                catch (Exception ex)
                {
                    LiveTerminalBus.Warn($"Could not disable Windows Dynamic Lighting: {ex.Message}");
                    dynamicLightingWarning = true;
                }
            }
            else
            {
                dynamicLightingWarning = true;
            }
        }

        // 4. Restart OpenRGB SDK server cleanly so it reclaims freed HID/SMBus interfaces & reconnect
        Disconnect();
        var (provOk, _, provMsg) = await ProvisionManagedEngineAsync(cancellationToken: ct);
        if (!provOk)
        {
            return (stoppedCount, $"Stopped {stoppedCount} conflict(s), but RGB engine is unavailable: {provMsg}");
        }

        if (!TryStartOpenRgbServerHeadless(out var startMsg, restartIfRunningWithoutServer: true))
        {
            return (stoppedCount, $"Stopped {stoppedCount} conflict(s), but failed restarting RGB engine: {startMsg}");
        }

        var connected = false;
        for (var attempt = 1; attempt <= 24; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
            if (TryConnect(out _))
            {
                connected = true;
                break;
            }
        }

        var parts = new List<string>();
        parts.Add(stoppedCount > 0
            ? $"Isolated {stoppedCount} vendor conflict(s)"
            : "No active vendor bloatware processes/services were stopped");

        if (failedAdminItems.Count > 0)
        {
            parts.Add($"admin elevation needed to stop: {string.Join(", ", failedAdminItems)}");
        }

        if (dynamicLightingWarning)
        {
            parts.Add("Windows Dynamic Lighting is enabled in Settings > Personalization > Dynamic Lighting");
        }

        if (connected)
        {
            var devices = GetDevices();
            parts.Add($"reconnected RGB engine ({devices.Count} device(s) detected, saved zone sizes restored)");
        }
        else
        {
            parts.Add("RGB server restarted and is still enumerating — click Scan & Connect RGB shortly");
        }

        return (stoppedCount, string.Join("; ", parts) + ".");
    }

    private static async Task<(bool Ok, string Detail)> TryStopWindowsServiceAsync(string serviceName, CancellationToken ct)
    {
        try
        {
            LiveTerminalBus.Command($"sc.exe stop {serviceName}");
            var psi = new ProcessStartInfo("sc.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("stop");
            psi.ArgumentList.Add(serviceName);

            using var p = Process.Start(psi);
            if (p is null)
            {
                return (false, "Unable to launch sc.exe.");
            }

            // Drain stdout & stderr concurrently so sc.exe cannot deadlock on pipe buffers
            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await p.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "Timed out waiting for sc.exe stop.");
            }

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout} {stderr}".Trim();

            if (p.ExitCode == 0 || p.ExitCode == 1062) // 1062 = service already not started
            {
                // Poll SCM briefly up to 2s until service finishes stopping
                for (var wait = 0; wait < 10; wait++)
                {
                    if (!IsServiceActive(serviceName))
                    {
                        return (true, combined);
                    }
                    await Task.Delay(200, ct);
                }

                return (!IsServiceActive(serviceName), combined);
            }

            return (false, string.IsNullOrWhiteSpace(combined) ? $"exit code {p.ExitCode}" : combined);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool IsServiceActive(string serviceName)
    {
        try
        {
            using var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm.IsInvalid) return false;
            using var svc = OpenService(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc.IsInvalid) return false;
            return QueryServiceStatus(svc, out var status) &&
                   status.dwCurrentState is SERVICE_RUNNING or SERVICE_START_PENDING or SERVICE_STOP_PENDING;
        }
        catch
        {
            return false;
        }
    }

    public static string GetManagedEngineDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "engines", "openrgb");
    }

    public static string? FindInstalledOpenRgbExe()
    {
        // 1. Check our managed embedded engine folder first
        var managedDir = GetManagedEngineDirectory();
        if (Directory.Exists(managedDir))
        {
            try
            {
                var managedExe = Directory.EnumerateFiles(managedDir, "OpenRGB.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(managedExe) && File.Exists(managedExe))
                {
                    return managedExe;
                }
            }
            catch { }
        }

        // 2. Check any currently running OpenRGB process
        try
        {
            foreach (var proc in Process.GetProcessesByName("OpenRGB"))
            {
                try
                {
                    var path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        return path;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        // 3. Check Startup & Start Menu .lnk shortcuts
        foreach (var shortcutRoot in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        })
        {
            if (string.IsNullOrWhiteSpace(shortcutRoot) || !Directory.Exists(shortcutRoot)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(shortcutRoot, "*OpenRGB*.lnk", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 }))
                {
                    var target = TryResolveShortcutTarget(lnk);
                    if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
                    {
                        return target;
                    }
                }
            }
            catch { }
        }

        // 4. Check common install & portable locations (including Documents, Downloads, Desktop, C:\, D:\, E:\)
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>
        {
            @"C:\Program Files\OpenRGB\OpenRGB.exe",
            @"C:\Program Files (x86)\OpenRGB\OpenRGB.exe",
            @"C:\OpenRGB\OpenRGB.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenRGB", "OpenRGB.exe")
        };

        var searchRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "Downloads"),
            Path.Combine(userProfile, "Desktop"),
            userProfile,
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\",
            @"D:\",
            @"E:\"
        };

        foreach (var root in searchRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*OpenRGB*", new EnumerationOptions { IgnoreInaccessible = true }))
                {
                    candidates.Add(Path.Combine(dir, "OpenRGB.exe"));
                }
            }
            catch { }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            string? target = shortcut.TargetPath as string;
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Automatically downloads and extracts the portable OpenRGB hardware engine into WinState Migrator's
    /// internal engines folder so the user never has to install or open an external app.
    /// </summary>
    public static async Task<(bool Ok, string? ExePath, string Message)> ProvisionManagedEngineAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = FindInstalledOpenRgbExe();
        if (existing is not null)
        {
            return (true, existing, $"Found RGB hardware engine at '{existing}'.");
        }

        var engineDir = GetManagedEngineDirectory();
        Directory.CreateDirectory(engineDir);
        var zipPath = Path.Combine(engineDir, "openrgb_win64.zip");

        var downloadUrls = new List<string>
        {
            "https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.1/OpenRGB_1.1_Windows_64_8e16de2.zip",
            "https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.0/OpenRGB_1.0_Windows_64_81bbe18.zip"
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.3");

        // Dynamic fallback: scrape openrgb.org/releases.html in case future versions move URLs
        try
        {
            var html = await http.GetStringAsync("https://openrgb.org/releases.html", cancellationToken);
            foreach (Match m in Regex.Matches(html, @"https?://[^""'\s>]+Windows_64[^""'\s>]+\.zip", RegexOptions.IgnoreCase))
            {
                if (!downloadUrls.Contains(m.Value, StringComparer.OrdinalIgnoreCase))
                {
                    downloadUrls.Insert(0, m.Value);
                    break;
                }
            }
        }
        catch { }

        Exception? lastError = null;
        foreach (var url in downloadUrls)
        {
            try
            {
                progress?.Report("Downloading built-in RGB 1.1 hardware engine (one-time ~21 MB setup)...");
                LiveTerminalBus.Command($"GET {url}");
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                await using (var src = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await src.CopyToAsync(dst, cancellationToken);
                }

                progress?.Report("Extracting RGB hardware engine...");
                LiveTerminalBus.Info($"Extracting OpenRGB 1.1 engine to '{engineDir}'...");
                ZipFile.ExtractToDirectory(zipPath, engineDir, overwriteFiles: true);
                try { File.Delete(zipPath); } catch { }

                var extracted = FindInstalledOpenRgbExe();
                if (extracted is not null)
                {
                    LiveTerminalBus.Success($"Provisioned RGB hardware engine at '{extracted}'.");
                    return (true, extracted, "Built-in RGB 1.1 hardware engine provisioned and ready.");
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        return (false, null, $"Could not auto-download RGB engine: {lastError?.Message ?? "network unavailable"}.");
    }

    /// <summary>
    /// Ensures the WHQL-signed PawnIO SMBus driver is installed when elevated so OpenRGB 1.1 can control
    /// SMBus/I2C GPUs (e.g. Sapphire RX 9070 XT), DDR4/DDR5 RAM, and motherboard SMBus controllers.
    /// </summary>
    public static async Task EnsurePawnIoSmbusDriverAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(@"C:\Program Files\PawnIO"))
        {
            return;
        }

        var isElevated = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            isElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        if (!isElevated)
        {
            return;
        }

        try
        {
            progress?.Report("Installing signed PawnIO SMBus driver for GPU & RAM RGB support...");
            var psi = new ProcessStartInfo("winget.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("install");
            psi.ArgumentList.Add("--id");
            psi.ArgumentList.Add("namazso.PawnIO");
            psi.ArgumentList.Add("--silent");
            psi.ArgumentList.Add("--accept-package-agreements");
            psi.ArgumentList.Add("--accept-source-agreements");

            using var p = Process.Start(psi);
            if (p is not null)
            {
                var stdoutTask = p.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderrTask = p.StandardError.ReadToEndAsync(cancellationToken);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                await p.WaitForExitAsync(timeoutCts.Token);
                _ = await Task.WhenAll(stdoutTask, stderrTask);
            }
        }
        catch { }
    }

    private static readonly object OwnedServerLock = new();
    private static int? _ownedOpenRgbPid;

    public static bool TryStartOpenRgbServerHeadless(out string message, bool restartIfRunningWithoutServer = true)
    {
        var exe = FindInstalledOpenRgbExe();
        if (exe is null)
        {
            message = "RGB hardware engine not found locally.";
            return false;
        }

        try
        {
            if (restartIfRunningWithoutServer)
            {
                int? ownedPid;
                lock (OwnedServerLock) ownedPid = _ownedOpenRgbPid;

                foreach (var proc in Process.GetProcessesByName("OpenRGB"))
                {
                    try
                    {
                        // Only terminate our own previously spawned headless daemon (or a windowless background OpenRGB),
                        // never kill a user-opened OpenRGB GUI window!
                        var isOwned = ownedPid.HasValue && proc.Id == ownedPid.Value;
                        var isHeadless = proc.MainWindowHandle == nint.Zero;
                        if (isOwned || isHeadless)
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(1500);
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
            };
            psi.ArgumentList.Add("--server");
            psi.ArgumentList.Add("--noautoconnect");
            LiveTerminalBus.Command($"\"{exe}\" --server --noautoconnect");
            var started = Process.Start(psi);
            if (started is not null)
            {
                lock (OwnedServerLock) _ownedOpenRgbPid = started.Id;
                started.Dispose();
            }
            message = $"Started integrated RGB hardware engine ({Path.GetFileName(Path.GetDirectoryName(exe))}).";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to start RGB engine: {ex.Message}";
            return false;
        }
    }

    public static void StopOwnedOpenRgbServer()
    {
        int? pid;
        lock (OwnedServerLock)
        {
            pid = _ownedOpenRgbPid;
            _ownedOpenRgbPid = null;
        }

        if (!pid.HasValue) return;
        try
        {
            using var proc = Process.GetProcessById(pid.Value);
            if (!proc.HasExited && proc.ProcessName.Equals("OpenRGB", StringComparison.OrdinalIgnoreCase))
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch
        {
            // Already exited or inaccessible
        }
    }

    /// <summary>
    /// All-in-one integrated connect: tries connecting immediately; if not listening, auto-discovers or
    /// auto-provisions the headless RGB 1.1 engine + PawnIO SMBus driver, starts it silently, and connects.
    /// Automatically re-applies saved zone LED sizes from <c>rgb_config.json</c>.
    /// </summary>
    public async Task<(bool Ok, string Message)> EnsureConnectedAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (TryConnect(out _))
        {
            return (true, "Connected to RGB hardware engine.");
        }

        progress?.Report("Initializing integrated RGB hardware engine...");
        var (provOk, _, provMsg) = await ProvisionManagedEngineAsync(progress, cancellationToken);
        if (!provOk)
        {
            return (false, provMsg);
        }

        await EnsurePawnIoSmbusDriverAsync(progress, cancellationToken);

        progress?.Report("Starting background RGB hardware service...");
        if (!TryStartOpenRgbServerHeadless(out var startMsg, restartIfRunningWithoutServer: true))
        {
            return (false, startMsg);
        }

        // Poll up to 15 seconds while OpenRGB 1.1 enumerates motherboard IT5702, GPU I2C, RAM & USB RGB devices
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(500, cancellationToken);
            progress?.Report($"Scanning motherboard, GPU, RAM & peripheral RGB ({attempt}/30)...");
            if (TryConnect(out _))
            {
                return (true, "Connected to integrated RGB hardware engine.");
            }
        }

        return (false, "RGB hardware engine started, but is still scanning buses. Click 'Scan & Connect RGB' once more.");
    }

    /// <summary>
    /// Cold-boot / Windows Logon connect sequence: stops conflicting vendor RGB services if elevated,
    /// connects to the integrated OpenRGB server, waits for configured motherboard/SMBus controllers
    /// (from <c>rgb_config.json</c>) to finish enumerating, and restores all ARGB zone LED counts.
    /// </summary>
    public async Task<(bool Ok, string Message)> ConnectAndPrepareForStartupBootAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            bool isElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            if (isElevated)
            {
                var conflicts = DetectVendorConflicts();
                if (conflicts.Any(c => c.Kind is "Service" or "Process"))
                {
                    await IsolateVendorConflictsAndReconnectAsync(disableWindowsDynamicLighting: false, cancellationToken);
                }
            }
        }
        catch { }

        if (!IsConnected)
        {
            var (ok, msg) = await EnsureConnectedAsync(null, cancellationToken);
            if (!ok)
            {
                return (false, msg);
            }
        }

        var hwCfg = LoadHardwareConfig();
        SetExcludedDeviceKeys(hwCfg.DisabledDeviceKeys);

        // Wait up to 8 seconds for OpenRGB's background USB HID & PawnIO SMBus scan to finish enumerating
        // all known configured motherboard/ARGB devices (e.g. Gigabyte Z790 IT5701) right after Windows boot.
        int prevCount = -1;
        int stablePolls = 0;

        for (int poll = 0; poll < 16; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var devices = GetDevices();

            bool allConfiguredPresent = hwCfg.DeviceConfigs.Count == 0 ||
                hwCfg.DeviceConfigs.All(cfg =>
                    devices.Any(d =>
                        d.StableKey.Equals(cfg.StableKey, StringComparison.OrdinalIgnoreCase) ||
                        (d.Vendor.Equals(cfg.Vendor, StringComparison.OrdinalIgnoreCase) &&
                         d.Name.Equals(cfg.DeviceName, StringComparison.OrdinalIgnoreCase))));

            if (devices.Count > 0 && allConfiguredPresent)
            {
                if (devices.Count == prevCount)
                {
                    stablePolls++;
                    if (stablePolls >= 2) break;
                }
                else
                {
                    stablePolls = 0;
                }
            }

            prevCount = devices.Count;
            await Task.Delay(500, cancellationToken);
        }

        ReapplySavedZoneSizes();
        return (true, "Startup RGB hardware ready.");
    }

    public static async Task<bool> TryInstallOpenRgbViaWingetAsync(CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add("CalcProgrammer1.OpenRGB");
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");

        using var p = Process.Start(psi);
        if (p is null) return false;
        var stdoutTask = p.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = p.StandardError.ReadToEndAsync(cancellationToken);
        await p.WaitForExitAsync(cancellationToken);
        _ = await Task.WhenAll(stdoutTask, stderrTask);
        return p.ExitCode == 0;
    }

    public static bool TryParseHexColor(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6) return false;

        return byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out r) &&
               byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out g) &&
               byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static (byte R, byte G, byte B) ScaleRgbByBrightness(byte r, byte g, byte b, int brightnessPercent)
    {
        var scale = Math.Clamp(brightnessPercent, 0, 100) / 100.0;
        return (
            (byte)Math.Clamp(Math.Round(r * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(g * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(b * scale), 0, 255));
    }

    public static (byte R, byte G, byte B) HsvToRgb(double hueDegrees, double saturation, double value)
    {
        var h = ((hueDegrees % 360) + 360) % 360;
        var c = value * saturation;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = value - c;

        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp(Math.Round((r1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255), 0, 255));
    }

    public void Dispose()
    {
        Disconnect();
        StopOwnedOpenRgbServer();
    }

    // ── Win32 Service Control Manager (advapi32.dll) P/Invoke ────────────────────

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;

    private sealed class SafeScHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeScHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeScHandle OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeScHandle OpenService(SafeScHandle hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(SafeScHandle hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint hSCObject);
}
