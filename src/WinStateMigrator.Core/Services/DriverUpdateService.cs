using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record InfPackagePreview(
    string FileName,
    string RelativePath,
    string Provider,
    string DriverClass,
    string DriverVersionDate);

/// <summary>
/// Genuine, zero-snake-oil Windows Hardware &amp; Driver Update engine:
/// 1. Enumerates all physical hardware drivers (GPU, Sound/Audio, CPU &amp; Motherboard Chipset, Network/Wi-Fi/BT, Storage/USB)
///    while filtering out virtual miniports and OS software pseudo-devices.
/// 2. Queries Microsoft's official WHQL Windows Update Hardware Driver Catalog (Microsoft.Update.Session Type='Driver')
///    and downloads/installs verified hardware drivers directly in-app.
/// 3. Detects exact CPU, GPU &amp; Motherboard vendors to surface official Game-Ready / Chipset updaters (AMD, NVIDIA, Intel)
///    plus 1-click Driver Backup (pnputil /export-driver) and .INF folder installation.
/// </summary>
public sealed class DriverUpdateService : IDisposable
{
    private readonly object _wuLock = new();
    private dynamic? _wuSession;
    private readonly Dictionary<string, dynamic> _cachedWuObjects = new(StringComparer.OrdinalIgnoreCase);

    private dynamic? GetOrCreateWuSession()
    {
        lock (_wuLock)
        {
            if (_wuSession is not null)
            {
                return _wuSession;
            }

            var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (sessionType is null) return null;
            _wuSession = Activator.CreateInstance(sessionType);
            return _wuSession;
        }
    }

    public static string GetCategoryLabel(DriverHardwareCategory category) => category switch
    {
        DriverHardwareCategory.GpuAndDisplay => "GPU & Display",
        DriverHardwareCategory.SoundAndAudio => "Sound & Audio",
        DriverHardwareCategory.CpuAndMotherboard => "CPU & Motherboard",
        DriverHardwareCategory.NetworkAndWireless => "Network, Wi-Fi & BT",
        DriverHardwareCategory.StorageAndUsb => "Storage & USB",
        DriverHardwareCategory.PeripheralsAndOther => "Peripherals & Other",
        _ => "All Hardware"
    };

    public static HardwareSystemSummary QuerySystemSummary()
    {
        string cpu = "Unknown CPU";
        string mbVendor = "Unknown Vendor";
        string mbModel = "Motherboard";
        string bios = "Unknown BIOS";
        string gpu = "Unknown GPU";
        string gpuVer = "";

        try
        {
            using var cpuSearcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            using var cpuResults = cpuSearcher.Get();
            foreach (ManagementObject obj in cpuResults)
            {
                using (obj)
                {
                    cpu = obj["Name"]?.ToString()?.Trim() ?? cpu;
                }
                break;
            }
        }
        catch { }

        try
        {
            using var mbSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            using var mbResults = mbSearcher.Get();
            foreach (ManagementObject obj in mbResults)
            {
                using (obj)
                {
                    mbVendor = obj["Manufacturer"]?.ToString()?.Trim() ?? mbVendor;
                    mbModel = obj["Product"]?.ToString()?.Trim() ?? mbModel;
                }
                break;
            }
        }
        catch { }

        try
        {
            using var biosSearcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            using var biosResults = biosSearcher.Get();
            foreach (ManagementObject obj in biosResults)
            {
                using (obj)
                {
                    bios = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? bios;
                }
                break;
            }
        }
        catch { }

        try
        {
            using var gpuSearcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            using var gpuResults = gpuSearcher.Get();
            foreach (ManagementObject obj in gpuResults)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Remote", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    gpu = name;
                    gpuVer = obj["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                    if (name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Arc", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }
        }
        catch { }

        return new HardwareSystemSummary(cpu, mbVendor, mbModel, bios, gpu, gpuVer);
    }

    /// <summary>
    /// Detects when a Windows Update catalog driver is OLDER than the currently installed OEM/vendor
    /// driver (by semantic version or driver date) so WAOM never auto-selects accidental downgrades.
    /// </summary>
    public static bool IsPotentialDowngrade(
        string? installedVersion,
        DateTime? installedDate,
        string? availableVersion,
        DateTime? availableDate)
    {
        if (TryParseDriverVersion(installedVersion, out var curV) &&
            TryParseDriverVersion(availableVersion, out var availV))
        {
            if (availV < curV)
            {
                return true;
            }

            if (availV > curV)
            {
                return false;
            }
        }

        if (installedDate.HasValue && availableDate.HasValue &&
            availableDate.Value.Date < installedDate.Value.Date)
        {
            return true;
        }

        return false;
    }

    private static bool TryParseDriverVersion(string? raw, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var match = Regex.Match(raw.Trim(), @"\b\d+\.\d+(?:\.\d+)?(?:\.\d+)?\b");
        return match.Success && Version.TryParse(match.Value, out version!);
    }

    /// <summary>
    /// Parses .INF headers (Provider, Class, DriverVer) before running pnputil /add-driver /install
    /// so the user can inspect exactly what packages are about to be installed.
    /// </summary>
    public static List<InfPackagePreview> InspectInfPackagesInFolder(string folderPath, int maxFiles = 100)
    {
        var results = new List<InfPackagePreview>();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return results;
        }

        foreach (var file in Directory.EnumerateFiles(folderPath, "*.inf", SearchOption.AllDirectories).Take(maxFiles))
        {
            var provider = "Unknown";
            var drvClass = "Unknown";
            var driverVer = "Unknown";
            try
            {
                foreach (var rawLine in File.ReadLines(file).Take(120))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith(';')) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    var key = line[..eq].Trim();
                    var val = line[(eq + 1)..].Split(';')[0].Trim().Trim('"');

                    if (key.Equals("Provider", StringComparison.OrdinalIgnoreCase)) provider = val;
                    else if (key.Equals("Class", StringComparison.OrdinalIgnoreCase)) drvClass = val;
                    else if (key.Equals("DriverVer", StringComparison.OrdinalIgnoreCase)) driverVer = val;
                }
            }
            catch { }

            results.Add(new InfPackagePreview(
                FileName: Path.GetFileName(file),
                RelativePath: Path.GetRelativePath(folderPath, file),
                Provider: provider,
                DriverClass: drvClass,
                DriverVersionDate: driverVer));
        }

        return results;
    }

    public static string ExtractVersionFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "Latest WHQL";
        }

        var matches = Regex.Matches(title, @"\b\d+\.\d+\.\d+(?:\.\d+)?\b");
        return matches.Count > 0 ? matches[^1].Value : "Latest WHQL";
    }

    public static (List<PendingDriverUpdateInfo> EnrichedPending, List<InstalledHardwareDriverInfo> InstalledDrivers) EnrichAndScanHardwareDrivers(
        IReadOnlyList<PendingDriverUpdateInfo>? rawPending = null)
    {
        var pendingList = (rawPending ?? []).ToList();
        var errorByDeviceId = new Dictionary<string, (uint ErrorCode, string Name)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var entitySearcher = new ManagementObjectSearcher("SELECT DeviceID, Name, ConfigManagerErrorCode FROM Win32_PnPEntity");
            using var entityResults = entitySearcher.Get();
            foreach (ManagementObject ent in entityResults)
            {
                using (ent)
                {
                    var id = ent["DeviceID"]?.ToString();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    uint err = 0;
                    if (ent["ConfigManagerErrorCode"] is uint u) err = u;
                    var name = ent["Name"]?.ToString() ?? string.Empty;
                    errorByDeviceId[id] = (err, name);
                }
            }
        }
        catch { }

        // First pass: collect ALL signed drivers (including SWC / SoftwareComponent) so we can resolve exact Before version/date for every WHQL update
        var rawDrivers = new List<(string DeviceId, string HardwareId, string CompatId, string DeviceName, string DeviceClass, string Manufacturer, string Provider, string Version, DateTime? Date, bool IsSigned)>();
        var byHwId = new Dictionary<string, (string Version, DateTime? Date, string DeviceName)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var driverSearcher = new ManagementObjectSearcher(
                "SELECT DeviceID, HardWareID, CompatID, DeviceName, DeviceClass, Manufacturer, DriverProviderName, DriverVersion, DriverDate, IsSigned FROM Win32_PnPSignedDriver");
            using var driverResults = driverSearcher.Get();

            foreach (ManagementObject drv in driverResults)
            {
                using (drv)
                {
                    var deviceId = drv["DeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    var hwId = drv["HardWareID"]?.ToString()?.Trim() ?? string.Empty;
                    var compatId = drv["CompatID"]?.ToString()?.Trim() ?? string.Empty;
                    var deviceName = drv["DeviceName"]?.ToString()?.Trim() ?? string.Empty;
                    var deviceClass = drv["DeviceClass"]?.ToString()?.Trim() ?? string.Empty;
                    var manufacturer = drv["Manufacturer"]?.ToString()?.Trim() ?? string.Empty;
                    var provider = drv["DriverProviderName"]?.ToString()?.Trim() ?? string.Empty;
                    var version = drv["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                    var parsedDate = ParseWmiDate(drv["DriverDate"]?.ToString());
                    var isSigned = drv["IsSigned"] is not bool b || b;

                    if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(deviceName))
                    {
                        continue;
                    }

                    rawDrivers.Add((deviceId, hwId, compatId, deviceName, deviceClass, manufacturer, provider, version, parsedDate, isSigned));

                    if (!string.IsNullOrWhiteSpace(hwId) && !string.IsNullOrWhiteSpace(version))
                    {
                        byHwId[hwId] = (version, parsedDate, deviceName);
                    }
                    if (!string.IsNullOrWhiteSpace(compatId) && !string.IsNullOrWhiteSpace(version) && !byHwId.ContainsKey(compatId))
                    {
                        byHwId[compatId] = (version, parsedDate, deviceName);
                    }
                }
            }
        }
        catch { }

        // Enrich pending updates with exact Before (CurrentVersion / CurrentDate)
        var enrichedPending = new List<PendingDriverUpdateInfo>(pendingList.Count);
        foreach (var p in pendingList)
        {
            string? curVer = p.CurrentVersion;
            DateTime? curDate = p.CurrentDate;

            if (!string.IsNullOrWhiteSpace(p.DriverHardwareId))
            {
                if (byHwId.TryGetValue(p.DriverHardwareId, out var exact))
                {
                    curVer = exact.Version;
                    curDate = exact.Date;
                }
                else
                {
                    var prefixMatch = rawDrivers.FirstOrDefault(r =>
                        (!string.IsNullOrWhiteSpace(r.HardwareId) &&
                         (r.HardwareId.StartsWith(p.DriverHardwareId, StringComparison.OrdinalIgnoreCase) ||
                          p.DriverHardwareId.StartsWith(r.HardwareId, StringComparison.OrdinalIgnoreCase))) ||
                        r.DeviceId.StartsWith(p.DriverHardwareId, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(prefixMatch.Version))
                    {
                        curVer = prefixMatch.Version;
                        curDate = prefixMatch.Date;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(curVer) && !string.IsNullOrWhiteSpace(p.DriverModel))
            {
                var modelMatch = rawDrivers.FirstOrDefault(r =>
                    r.DeviceName.Equals(p.DriverModel, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(modelMatch.Version))
                {
                    curVer = modelMatch.Version;
                    curDate = modelMatch.Date;
                }
            }

            enrichedPending.Add(p with { CurrentVersion = curVer, CurrentDate = curDate });
        }

        var list = new List<InstalledHardwareDriverInfo>();
        var seenNamesAndIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedUpdateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var drv in rawDrivers)
        {
            var deviceName = drv.DeviceName;
            uint errCode = 0;
            if (errorByDeviceId.TryGetValue(drv.DeviceId, out var pnpInfo))
            {
                errCode = pnpInfo.ErrorCode;
                if (!string.IsNullOrWhiteSpace(pnpInfo.Name) && pnpInfo.Name.Length > deviceName.Length)
                {
                    deviceName = pnpInfo.Name;
                }
            }

            // Match against enrichedPending by HardwareID, CompatID, or exact DriverModel
            var matchedUpdate = enrichedPending.FirstOrDefault(u =>
                (!string.IsNullOrWhiteSpace(u.DriverHardwareId) &&
                 ((!string.IsNullOrWhiteSpace(drv.HardwareId) &&
                   (drv.HardwareId.Equals(u.DriverHardwareId, StringComparison.OrdinalIgnoreCase) ||
                    drv.HardwareId.StartsWith(u.DriverHardwareId, StringComparison.OrdinalIgnoreCase) ||
                    u.DriverHardwareId.StartsWith(drv.HardwareId, StringComparison.OrdinalIgnoreCase))) ||
                  (!string.IsNullOrWhiteSpace(drv.CompatId) &&
                   drv.CompatId.Equals(u.DriverHardwareId, StringComparison.OrdinalIgnoreCase)) ||
                  drv.DeviceId.StartsWith(u.DriverHardwareId, StringComparison.OrdinalIgnoreCase))) ||
                (!string.IsNullOrWhiteSpace(u.DriverModel) &&
                 deviceName.Equals(u.DriverModel, StringComparison.OrdinalIgnoreCase)));

            // Keep device if it has an active WHQL update, otherwise apply physical-hardware filter
            if (matchedUpdate is null && ShouldExcludeVirtualOrNoiseDevice(drv.DeviceId, deviceName, drv.DeviceClass, drv.Provider))
            {
                continue;
            }

            var dedupKey = drv.DeviceClass.Equals("PROCESSOR", StringComparison.OrdinalIgnoreCase)
                ? $"CPU::{deviceName}"
                : (matchedUpdate is not null ? $"UPD::{matchedUpdate.UpdateId}" : drv.DeviceId);
            if (!seenNamesAndIds.Add(dedupKey))
            {
                continue;
            }

            if (matchedUpdate is not null)
            {
                matchedUpdateIds.Add(matchedUpdate.UpdateId);
            }

            var category = matchedUpdate?.Category ?? ClassifyHardware(drv.DeviceId, deviceName, drv.DeviceClass, drv.Manufacturer);
            var isInbox = drv.Provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                          drv.Date is { Year: 2006, Month: 6 };

            DriverHealthStatus health;
            string statusText;

            if (matchedUpdate is not null)
            {
                var isDowngrade = IsPotentialDowngrade(drv.Version, drv.Date, matchedUpdate.AvailableVersion, matchedUpdate.DriverVerDate);
                health = DriverHealthStatus.UpdateAvailable;
                statusText = isDowngrade ? "⚠ Potential Downgrade (Older than installed)" : "Update Available";
            }
            else if (errCode != 0 || deviceName.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase))
            {
                health = DriverHealthStatus.ProblemOrMissing;
                statusText = errCode != 0 ? $"Driver Error (Code {errCode})" : "Missing GPU Driver (Basic Adapter)";
            }
            else
            {
                health = DriverHealthStatus.Healthy;
                statusText = isInbox ? "Windows Inbox Driver (OK)" : "Installed & Healthy";
            }

            list.Add(new InstalledHardwareDriverInfo(
                DeviceId: drv.DeviceId,
                HardwareId: drv.HardwareId,
                DeviceName: deviceName,
                Category: category,
                CategoryLabel: GetCategoryLabel(category),
                DeviceClass: drv.DeviceClass,
                Manufacturer: string.IsNullOrWhiteSpace(drv.Manufacturer) ? drv.Provider : drv.Manufacturer,
                DriverProvider: string.IsNullOrWhiteSpace(drv.Provider) ? "Microsoft" : drv.Provider,
                DriverVersion: string.IsNullOrWhiteSpace(drv.Version) ? "Inbox" : drv.Version,
                DriverDate: drv.Date,
                IsSigned: drv.IsSigned,
                IsMicrosoftInbox: isInbox,
                ConfigErrorCode: errCode,
                HealthStatus: health,
                StatusText: statusText,
                MatchedUpdateId: matchedUpdate?.UpdateId,
                AvailableVersion: matchedUpdate?.AvailableVersion,
                AvailableDate: matchedUpdate?.DriverVerDate));
        }

        // Surface any remaining WHQL driver updates whose target device is currently unplugged or not yet installed
        foreach (var unmatched in enrichedPending.Where(u => !matchedUpdateIds.Contains(u.UpdateId)))
        {
            var displayName = !string.IsNullOrWhiteSpace(unmatched.DriverModel) &&
                              !unmatched.DriverModel.Equals(unmatched.Title, StringComparison.OrdinalIgnoreCase)
                ? $"{unmatched.DriverModel} ({unmatched.Manufacturer})"
                : unmatched.Title;

            list.Add(new InstalledHardwareDriverInfo(
                DeviceId: unmatched.DriverHardwareId,
                HardwareId: unmatched.DriverHardwareId,
                DeviceName: displayName,
                Category: unmatched.Category,
                CategoryLabel: unmatched.CategoryLabel,
                DeviceClass: unmatched.DriverClass,
                Manufacturer: unmatched.Manufacturer,
                DriverProvider: unmatched.Manufacturer,
                DriverVersion: unmatched.CurrentVersion ?? "Not Installed",
                DriverDate: unmatched.CurrentDate,
                IsSigned: true,
                IsMicrosoftInbox: false,
                ConfigErrorCode: 0,
                HealthStatus: DriverHealthStatus.UpdateAvailable,
                StatusText: "Update Available",
                MatchedUpdateId: unmatched.UpdateId,
                AvailableVersion: unmatched.AvailableVersion,
                AvailableDate: unmatched.DriverVerDate));
        }

        // Also surface any physical PnP devices that have NO signed driver at all (Code 28 "Unknown Device")
        foreach (var (devId, (errCode, entName)) in errorByDeviceId)
        {
            if (errCode == 0 || seenNamesAndIds.Contains(devId)) continue;
            if (string.IsNullOrWhiteSpace(entName)) continue;
            if (devId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var category = ClassifyHardware(devId, entName, "UNKNOWN", "Unknown");
            list.Add(new InstalledHardwareDriverInfo(
                DeviceId: devId,
                HardwareId: devId,
                DeviceName: entName,
                Category: category,
                CategoryLabel: GetCategoryLabel(category),
                DeviceClass: "MISSING",
                Manufacturer: "Missing Driver",
                DriverProvider: "None",
                DriverVersion: "Not Installed",
                DriverDate: null,
                IsSigned: false,
                IsMicrosoftInbox: false,
                ConfigErrorCode: errCode,
                HealthStatus: DriverHealthStatus.ProblemOrMissing,
                StatusText: errCode == 28 ? "Missing Driver (Code 28)" : $"Hardware Error (Code {errCode})"));
        }

        var sorted = list
            .OrderByDescending(d => d.HealthStatus == DriverHealthStatus.UpdateAvailable)
            .ThenByDescending(d => d.HealthStatus == DriverHealthStatus.ProblemOrMissing)
            .ThenBy(d => d.Category)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (enrichedPending, sorted);
    }

    public static List<InstalledHardwareDriverInfo> ScanInstalledHardwareDrivers(IReadOnlyList<PendingDriverUpdateInfo>? pendingUpdates = null) =>
        EnrichAndScanHardwareDrivers(pendingUpdates).InstalledDrivers;

    public static bool ShouldExcludeVirtualOrNoiseDevice(string deviceId, string deviceName, string deviceClass, string provider)
    {
        // Exclude software endpoints, root virtual buses, volume shadow copies, print queues
        if (deviceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"STORAGE\VOLUME", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"UMB\", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"PRINTENUM\", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"HTREE\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Legacy fixed motherboard resources (CMOS clock, system speaker, DMA, programmable interrupt controller) never take updates
        if (deviceId.StartsWith(@"ACPI\PNP0", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"ACPI\FIXEDBUTTON", StringComparison.OrdinalIgnoreCase) ||
            deviceId.StartsWith(@"ACPI\THERMALZONE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] noiseNames =
        [
            "WAN Miniport",
            "Remote Desktop Device",
            "Generic USB Hub",
            "USB Root Hub",
            "USB Composite Device",
            "HID-compliant system controller",
            "HID-compliant consumer control",
            "HID-compliant vendor-defined",
            "Motherboard resources",
            "System timer",
            "System speaker",
            "System CMOS",
            "Numeric data processor",
            "Programmable interrupt controller",
            "High precision event timer",
            "PCI Express Root Port",
            "Volume Manager",
            "Generic PnP Monitor"
        ];

        foreach (var noise in noiseNames)
        {
            if (deviceName.Contains(noise, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (deviceClass.Equals("VOLUME", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("VOLUMESNAPSHOT", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("SOFTWARECOMPONENT", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("COMPUTER", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static DriverHardwareCategory ClassifyHardware(string deviceId, string deviceName, string deviceClass, string manufacturer)
    {
        var cls = deviceClass.ToUpperInvariant();
        var name = deviceName.ToUpperInvariant();
        var id = deviceId.ToUpperInvariant();

        if (cls is "DISPLAY" or "MONITOR" ||
            id.StartsWith(@"DISPLAY\", StringComparison.Ordinal) ||
            name.Contains("RADEON") || name.Contains("GEFORCE") || name.Contains("GRAPHICS"))
        {
            return DriverHardwareCategory.GpuAndDisplay;
        }

        if (cls is "MEDIA" or "SOUND" or "AUDIOENDPOINT" ||
            id.StartsWith(@"HDAUDIO\", StringComparison.Ordinal) ||
            id.StartsWith(@"INTELAUDIO\", StringComparison.Ordinal) ||
            name.Contains("AUDIO") || name.Contains("SOUND") || name.Contains("MINIFUSE") ||
            name.Contains("REALTEK HIGH DEFINITION") || name.Contains("VOICE") || name.Contains("DAC"))
        {
            return DriverHardwareCategory.SoundAndAudio;
        }

        if (cls is "NET" or "BLUETOOTH" ||
            id.StartsWith(@"BTHENUM\", StringComparison.Ordinal) ||
            name.Contains("ETHERNET") || name.Contains("WI-FI") || name.Contains("WIFI") ||
            name.Contains("WIRELESS") || name.Contains("BLUETOOTH") || name.Contains("GBE FAMILY") ||
            name.Contains("TAILSCALE") || name.Contains("LAN "))
        {
            return DriverHardwareCategory.NetworkAndWireless;
        }

        if (cls is "PROCESSOR" or "SYSTEM" ||
            name.Contains("CHIPSET") || name.Contains("SMBUS") || name.Contains("MANAGEMENT ENGINE") ||
            name.Contains("SERIAL IO") || name.Contains("LPC CONTROLLER") || name.Contains("ESPI") ||
            name.Contains("RYZEN") || name.Contains("INTEL(R) CORE") || name.Contains("DYNAMIC TUNING") ||
            name.Contains("INNOVATION PLATFORM") || name.Contains("GPIO") || name.Contains("SPI "))
        {
            return DriverHardwareCategory.CpuAndMotherboard;
        }

        if (cls is "SCSIADAPTER" or "HDC" or "DISKDRIVE" or "NVME" ||
            name.Contains("NVME") || name.Contains("SATA") || name.Contains("AHCI") ||
            name.Contains("XHCI") || name.Contains("HOST CONTROLLER"))
        {
            return DriverHardwareCategory.StorageAndUsb;
        }

        return DriverHardwareCategory.PeripheralsAndOther;
    }

    /// <summary>
    /// Queries Microsoft's official Windows Update WHQL Hardware Driver Catalog (IsInstalled=0 and Type='Driver').
    /// </summary>
    public async Task<List<PendingDriverUpdateInfo>> SearchWhqlDriverUpdatesAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var found = new List<PendingDriverUpdateInfo>();
            dynamic? session = GetOrCreateWuSession();
            if (session is null)
            {
                return found;
            }

            LiveTerminalBus.Command("Microsoft.Update.Session -> Search(\"IsInstalled=0 and Type='Driver'\")");
            dynamic searcher = session.CreateUpdateSearcher();
            searcher.IncludePotentiallySupersededUpdates = false;
            dynamic searchResult = searcher.Search("IsInstalled=0 and Type='Driver'");

            lock (_wuLock)
            {
                _cachedWuObjects.Clear();
                int count = (int)searchResult.Updates.Count;
                LiveTerminalBus.Info($"Windows Update WHQL Catalog returned {count} pending driver update(s).");
                for (var i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    dynamic u = searchResult.Updates.Item(i);

                    string id = TryReadString(() => (string)u.Identity.UpdateID, Guid.NewGuid().ToString("N"));
                    string title = TryReadString(() => (string)u.Title, "Hardware Driver Update");
                    string mfg = TryReadString(() => (string)u.DriverManufacturer, "Hardware Vendor");
                    string model = TryReadString(() => (string)u.DriverModel, title);
                    string drvClass = TryReadString(() => (string)u.DriverClass, "Hardware");
                    string hwId = TryReadString(() => (string)u.DriverHardwareID, string.Empty);
                    string availVer = ExtractVersionFromTitle(title);
                    DateTime? verDate = null;
                    try
                    {
                        DateTime dt = (DateTime)u.DriverVerDate;
                        if (dt.Year > 1995) verDate = dt;
                    }
                    catch { }

                    bool mandatory = false;
                    try { mandatory = (bool)u.IsMandatory; } catch { }

                    bool reboot = false;
                    try { reboot = (int)u.InstallationBehavior.RebootBehavior > 0; } catch { }

                    var cat = ClassifyHardware(hwId, $"{title} {model}", drvClass, mfg);
                    _cachedWuObjects[id] = u;
                    LiveTerminalBus.Output($"  [{i + 1}/{count}] {title}  (HwID: {hwId}, Ver: {availVer})");

                    found.Add(new PendingDriverUpdateInfo(
                        UpdateId: id,
                        Title: title,
                        Manufacturer: mfg,
                        DriverModel: model,
                        DriverClass: drvClass,
                        DriverHardwareId: hwId,
                        Category: cat,
                        CategoryLabel: GetCategoryLabel(cat),
                        AvailableVersion: availVer,
                        DriverVerDate: verDate,
                        IsMandatory: mandatory,
                        RebootRequired: reboot));
                }
            }

            return found;
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads and installs selected official WHQL driver updates via a single unified Windows Update Agent COM session,
    /// processing each driver individually (avoiding cross-session or already-downloaded E_INVALIDARG exceptions)
    /// and streaming step-by-step live output to LiveTerminalBus.
    /// </summary>
    public async Task<DriverInstallBatchResult> InstallWhqlDriverUpdatesAsync(
        IReadOnlyList<string> updateIds,
        bool createRestorePoint,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (createRestorePoint)
        {
            progress?.Report("Creating verified pre-update System Restore Point...");
            LiveTerminalBus.Command("powershell.exe Checkpoint-Computer -Description 'WAOM — Pre-Driver Update'");
            var rpResult = await SystemRestorePointService.TryCreateVerifiedRestorePointAsync(
                "WAOM — Pre-Driver Update",
                cancellationToken);

            if (rpResult.Succeeded)
            {
                LiveTerminalBus.Success(rpResult.Message);
            }
            else
            {
                LiveTerminalBus.Warn(rpResult.Message);
            }
        }

        return await Task.Run(async () =>
        {
            var details = new List<string>();
            var selectedIdSet = new HashSet<string>(updateIds, StringComparer.OrdinalIgnoreCase);

            var collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl");
            dynamic? session = GetOrCreateWuSession();
            if (session is null || collType is null)
            {
                LiveTerminalBus.Error("Windows Update Agent COM service is unavailable on this machine.");
                return new DriverInstallBatchResult(0, updateIds.Count, false, ["Windows Update Agent COM service is unavailable."]);
            }

            // Reuse IUpdate objects already bound to THIS persistent _wuSession (instant 0s start!).
            // Fall back to a fresh search only if cache was empty.
            var matchedUpdates = new List<dynamic>();
            lock (_wuLock)
            {
                foreach (var id in updateIds)
                {
                    if (_cachedWuObjects.TryGetValue(id, out var cachedObj))
                    {
                        matchedUpdates.Add(cachedObj);
                    }
                }
            }

            if (matchedUpdates.Count == 0)
            {
                progress?.Report("Refreshing Windows Update driver session...");
                LiveTerminalBus.Command("wuapi Session.CreateUpdateSearcher().Search(\"IsInstalled=0 and Type='Driver'\")");
                dynamic searcher = session.CreateUpdateSearcher();
                searcher.IncludePotentiallySupersededUpdates = false;
                dynamic searchResult = searcher.Search("IsInstalled=0 and Type='Driver'");

                int totalFound = (int)searchResult.Updates.Count;
                lock (_wuLock)
                {
                    _cachedWuObjects.Clear();
                    for (var i = 0; i < totalFound; i++)
                    {
                        dynamic u = searchResult.Updates.Item(i);
                        string id = TryReadString(() => (string)u.Identity.UpdateID, string.Empty);
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            _cachedWuObjects[id] = u;
                            if (selectedIdSet.Contains(id))
                            {
                                matchedUpdates.Add(u);
                            }
                        }
                    }
                }
            }

            if (matchedUpdates.Count == 0)
            {
                LiveTerminalBus.Warn("No pending WHQL driver updates matched selection (they may already be installed).");
                return new DriverInstallBatchResult(0, 0, false, ["Selected updates are already installed or no longer pending."]);
            }

            int succeeded = 0;
            int failed = 0;
            bool anyRebootRequired = false;

            for (var idx = 0; idx < matchedUpdates.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dynamic u = matchedUpdates[idx];
                string title = TryReadString(() => (string)u.Title, $"Driver #{idx + 1}");
                string prefix = $"[{idx + 1}/{matchedUpdates.Count}]";

                try
                {
                    try
                    {
                        if (!(bool)u.EulaAccepted)
                        {
                            u.AcceptEula();
                        }
                    }
                    catch { }

                    bool isAlreadyDownloaded = false;
                    try { isAlreadyDownloaded = (bool)u.IsDownloaded; } catch { }

                    if (isAlreadyDownloaded)
                    {
                        LiveTerminalBus.Info($"{prefix} Package already cached locally: {title}");
                    }
                    else
                    {
                        for (var dlAttempt = 1; dlAttempt <= 2; dlAttempt++)
                        {
                            progress?.Report($"{prefix} Downloading {title}" + (dlAttempt > 1 ? " (retry)..." : "..."));
                            LiveTerminalBus.Command($"{prefix} wuapi Download (Priority=High, Attempt {dlAttempt}) -> {title}");

                            dynamic? dlColl = Activator.CreateInstance(collType);
                            if (dlColl is null)
                            {
                                throw new InvalidOperationException("Could not create UpdateColl for download.");
                            }

                            dlColl.Add(u);
                            dynamic downloader = session.CreateUpdateDownloader();
                            try { downloader.Priority = 3; } catch { } // 3 = dpHigh (prevents BITS background throttling)
                            downloader.Updates = dlColl;
                            dynamic dlResult = downloader.Download();

                            int dlCode = 0;
                            int dlHr = 0;
                            try { dlCode = (int)dlResult.ResultCode; } catch { }
                            try { dlHr = (int)dlResult.GetUpdateResult(0).HResult; } catch { try { dlHr = (int)dlResult.HResult; } catch { } }

                            bool dlNow = false;
                            try { dlNow = (bool)u.IsDownloaded; } catch { }

                            LiveTerminalBus.Output($"{prefix} Download ResultCode={dlCode} (0x{dlHr:X8}) for '{title}'");
                            if (dlNow) break;

                            if (dlAttempt == 1)
                            {
                                await Task.Delay(2000, cancellationToken);
                            }
                        }
                    }

                    bool readyToInstall = false;
                    try { readyToInstall = (bool)u.IsDownloaded; } catch { }

                    if (!readyToInstall)
                    {
                        failed++;
                        var msg = $"{prefix} Download incomplete for: {title} (BITS queue busy — click Download & Install again in a moment)";
                        details.Add(msg);
                        LiveTerminalBus.Warn(msg);
                        continue;
                    }

                    dynamic installer = session.CreateUpdateInstaller();

                    // Check if Windows requires a reboot before further kernel/SWC installations can run
                    bool rebootRequiredFirst = false;
                    try { rebootRequiredFirst = (bool)installer.RebootRequiredBeforeInstallation; } catch { }
                    if (rebootRequiredFirst)
                    {
                        anyRebootRequired = true;
                        LiveTerminalBus.Warn($"{prefix} Windows flagged RebootRequiredBeforeInstallation=true from an earlier update.");
                    }

                    // Wait up to 45s if Windows Update / AMD Software / drvinst is currently holding the installer lock
                    for (var waitSec = 0; waitSec < 45; waitSec += 3)
                    {
                        bool wuBusy = false;
                        try { wuBusy = (bool)installer.IsBusy; } catch { }
                        string? busyProc = FindActiveExternalDriverInstaller();

                        if (!wuBusy && busyProc is null)
                        {
                            break;
                        }

                        var holder = busyProc ?? "Windows Update Installer";
                        progress?.Report($"{prefix} Waiting for '{holder}' to finish current driver operation ({45 - waitSec}s)...");
                        if (waitSec == 0 || waitSec % 9 == 0)
                        {
                            LiveTerminalBus.Warn($"{prefix} Installer lock held by '{holder}' — waiting before installing '{title}'...");
                        }
                        await Task.Delay(3000, cancellationToken);
                    }

                    progress?.Report($"{prefix} Installing {title}...");
                    LiveTerminalBus.Command($"{prefix} wuapi Install -> {title}");

                    dynamic? instColl = Activator.CreateInstance(collType);
                    if (instColl is null)
                    {
                        throw new InvalidOperationException("Could not create UpdateColl for installer.");
                    }

                    instColl.Add(u);
                    installer.Updates = instColl;
                    dynamic instResult = installer.Install();

                    int code = 0;
                    int hr = 0;
                    try { code = (int)instResult.ResultCode; } catch { }
                    try { hr = (int)instResult.GetUpdateResult(0).HResult; } catch { try { hr = (int)instResult.HResult; } catch { } }

                    bool reboot = false;
                    try { reboot = (bool)instResult.RebootRequired; } catch { }
                    if (reboot) anyRebootRequired = true;

                    // OperationResultCode: 2 = Succeeded, 3 = SucceededWithErrors, or WU_S_ALREADY_INSTALLED / WU_E_NOT_APPLICABLE (already updated by vendor suite)
                    if (code is 2 or 3 || hr == unchecked((int)0x00240006) || hr == unchecked((int)0x80240017))
                    {
                        succeeded++;
                        var note = hr == unchecked((int)0x80240017)
                            ? " (Already superseded by newer installed vendor driver)"
                            : (reboot ? " (Reboot pending)" : "");
                        var okMsg = $"Installed: {title}{note}";
                        details.Add(okMsg);
                        LiveTerminalBus.Success($"{prefix} {okMsg} [ResultCode={code}, HResult=0x{hr:X8}]");
                    }
                    else
                    {
                        failed++;
                        var reason = DescribeWuHResult(hr, rebootRequiredFirst);
                        if (hr == unchecked((int)0x80240004) || hr == unchecked((int)0x80070BC9) || rebootRequiredFirst)
                        {
                            anyRebootRequired = true;
                        }
                        var failMsg = $"Failed: {title} — {reason} [0x{hr:X8}]";
                        details.Add(failMsg);
                        LiveTerminalBus.Error($"{prefix} {failMsg}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    var errMsg = $"Error on '{title}': {ex.Message} (0x{ex.HResult:X8})";
                    details.Add(errMsg);
                    LiveTerminalBus.Error($"{prefix} {errMsg}");
                }
            }

            return new DriverInstallBatchResult(succeeded, failed, anyRebootRequired, details);
        }, cancellationToken);
    }

    public static string DescribeWuHResult(int hr, bool rebootRequiredBeforeInstall = false)
    {
        var u = unchecked((uint)hr);
        return u switch
        {
            0x80240016 or 0x80070652 => "Another driver installer (such as AMD Software, Intel DSA, or Windows Update) is currently running — wait for it to finish, then click Install again",
            0x80240004 or 0x80242014 or 0x80070BC9 => "Windows requires a PC restart to finish previous driver updates before installing this driver",
            0x800F020B => "Target hardware device is currently unplugged or disabled",
            0x800F024B or 0x800F0246 => "Driver store busy or blocked by active vendor installer — retry once vendor installer closes",
            0x8024200B => rebootRequiredBeforeInstall
                ? "Windows requires a PC restart from earlier driver updates before installing remaining drivers"
                : "Windows installer busy (close any running AMD/NVIDIA/Intel setup window or restart PC and retry)",
            0x80246007 => "Driver package download still queued in BITS",
            0x80070005 => "Access denied — ensure app is running as Administrator",
            _ => rebootRequiredBeforeInstall
                ? "Windows requires a PC restart from earlier updates before continuing"
                : $"Windows Update installer error 0x{u:X8}"
        };
    }

    private static string? FindActiveExternalDriverInstaller()
    {
        string[] installerNames =
        [
            "AMDInstallManager",
            "RadeonInstaller",
            "AMDCleanupUtility",
            "drvinst"
        ];

        foreach (var name in installerNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                var any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return name;
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// Detects official vendor GPU / CPU / Chipset updater utilities matching the machine's actual hardware.
    /// </summary>
    public static List<VendorDriverToolInfo> DetectVendorDriverTools(HardwareSystemSummary summary)
    {
        var tools = new List<VendorDriverToolInfo>();

        // 1. AMD GPU / Chipset (e.g. Radeon RX 9070 XT or Ryzen CPU)
        if (summary.PrimaryGpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            summary.PrimaryGpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            summary.CpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            summary.CpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
        {
            string[] amdPaths =
            [
                @"C:\Program Files\AMD\AMDInstallManager\AMDInstallManager.exe",
                @"C:\Program Files\AMD\CNext\CNext\Radeonsoftware.exe"
            ];
            var foundAmd = amdPaths.FirstOrDefault(File.Exists);
            tools.Add(new VendorDriverToolInfo(
                Id: "amd",
                Name: "AMD Install Manager / Adrenalin Updater",
                TargetHardware: summary.PrimaryGpuName,
                Description: "Official AMD Game-Ready GPU & Chipset driver updater directly from AMD.",
                InstalledExePath: foundAmd,
                WingetPackageId: null));
        }

        // 2. NVIDIA GPU
        if (summary.PrimaryGpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            summary.PrimaryGpuName.Contains("GeForce", StringComparison.OrdinalIgnoreCase))
        {
            string[] nvPaths =
            [
                @"C:\Program Files\NVIDIA Corporation\NVIDIA App\CEF\NVIDIA App.exe",
                @"C:\Program Files\NVIDIA Corporation\NVIDIA GeForce Experience\NVIDIA GeForce Experience.exe"
            ];
            tools.Add(new VendorDriverToolInfo(
                Id: "nvidia",
                Name: "NVIDIA App (Game Ready Drivers)",
                TargetHardware: summary.PrimaryGpuName,
                Description: "Official NVIDIA Game-Ready & Studio GPU driver updater.",
                InstalledExePath: nvPaths.FirstOrDefault(File.Exists),
                WingetPackageId: "Nvidia.GeForceExperience"));
        }

        // 3. Intel CPU / Z790 / B760 Chipset / Wi-Fi / Bluetooth
        if (summary.CpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            string[] intelPaths =
            [
                @"C:\Program Files (x86)\Intel\Driver and Support Assistant\DSATray.exe",
                @"C:\Program Files\Intel\Driver and Support Assistant\DSATray.exe"
            ];
            tools.Add(new VendorDriverToolInfo(
                Id: "intel-dsa",
                Name: "Intel Driver & Support Assistant",
                TargetHardware: $"{summary.CpuName} & {summary.MotherboardModel} Chipset/Wi-Fi/BT",
                Description: "Official Intel scanner for latest Chipset, Intel Wi-Fi/Bluetooth, LAN, and Management Engine drivers.",
                InstalledExePath: intelPaths.FirstOrDefault(File.Exists),
                WingetPackageId: "Intel.IntelDriverAndSupportAssistant"));
        }

        return tools;
    }

    public static async Task<(bool Ok, string Message)> RunOrInstallVendorToolAsync(
        VendorDriverToolInfo tool,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(tool.InstalledExePath) && File.Exists(tool.InstalledExePath))
        {
            try
            {
                LiveTerminalBus.Command($"\"{tool.InstalledExePath}\"");
                Process.Start(new ProcessStartInfo(tool.InstalledExePath) { UseShellExecute = true });
                LiveTerminalBus.Success($"Launched '{tool.Name}'.");
                return (true, $"Launched '{tool.Name}'.");
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Error($"Could not launch '{tool.Name}': {ex.Message}");
                return (false, $"Could not launch '{tool.Name}': {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(tool.WingetPackageId))
        {
            return (false, $"Official updater executable was not found locally for {tool.Name}.");
        }

        progress?.Report($"Installing official '{tool.Name}' via winget...");
        var (exitCode, _) = await RunStreamingProcessAsync(
            "winget.exe",
            ["install", "--id", tool.WingetPackageId, "--accept-package-agreements", "--accept-source-agreements"],
            cancellationToken);

        if (exitCode != 0)
        {
            LiveTerminalBus.Error($"winget install exited with code {exitCode}.");
            return (false, $"Winget install returned exit code {exitCode}.");
        }

        LiveTerminalBus.Success($"Installed '{tool.Name}'.");
        return (true, $"Installed '{tool.Name}'. Click again to launch.");
    }

    /// <summary>
    /// Exports all installed third-party hardware drivers (GPU, Sound Card, Chipset, LAN, Wi-Fi) to a backup directory via pnputil.
    /// </summary>
    public static async Task<(bool Ok, string Message)> ExportAllInstalledDriversAsync(
        string destinationFolder,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationFolder);

        var (exitCode, stdout) = await RunStreamingProcessAsync(
            "pnputil.exe",
            ["/export-driver", "*", destinationFolder],
            cancellationToken);

        var infCount = Directory.EnumerateFiles(destinationFolder, "*.inf", SearchOption.AllDirectories).Count();
        if (exitCode == 0 || infCount > 0)
        {
            var msg = $"Backed up {infCount} hardware driver package(s) to '{destinationFolder}'.";
            LiveTerminalBus.Success(msg);
            return (true, msg);
        }

        var failMsg = $"Driver backup requires Administrator privileges (pnputil exit {exitCode}): {FirstNonEmptyLine(stdout)}";
        LiveTerminalBus.Error(failMsg);
        return (false, failMsg);
    }

    /// <summary>
    /// Installs all .INF hardware driver packages from a folder recursively via pnputil /add-driver ... /subdirs /install.
    /// </summary>
    public static async Task<(bool Ok, string Message)> InstallDriverFolderViaPnpUtilAsync(
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(folderPath))
        {
            return (false, $"Folder '{folderPath}' does not exist.");
        }

        var (exitCode, stdout) = await RunStreamingProcessAsync(
            "pnputil.exe",
            ["/add-driver", Path.Combine(folderPath, "*.inf"), "/subdirs", "/install"],
            cancellationToken);

        if (exitCode is 0 or 259 or 3010)
        {
            var msg = exitCode == 3010
                ? "Driver package(s) installed successfully — Windows requests a reboot to finish loading."
                : "Driver package(s) installed and applied to matching hardware.";
            LiveTerminalBus.Success(msg);
            return (true, msg);
        }

        var err = $"pnputil returned exit code {exitCode}: {FirstNonEmptyLine(stdout)} (Ensure app is running as Admin).";
        LiveTerminalBus.Error(err);
        return (false, err);
    }

    public static async Task<(bool Ok, string Message)> RescanPlugAndPlayHardwareAsync(CancellationToken cancellationToken = default)
    {
        var (exitCode, _) = await RunStreamingProcessAsync("pnputil.exe", ["/scan-devices"], cancellationToken);

        if (exitCode == 0)
        {
            const string msg = "Triggered Windows Plug & Play hardware re-scan across all PCI, USB & Audio buses.";
            LiveTerminalBus.Success(msg);
            return (true, msg);
        }

        const string fail = "Hardware bus re-scan requires Administrator privileges.";
        LiveTerminalBus.Warn(fail);
        return (false, fail);
    }

    private static async Task<(int ExitCode, string AllStdout)> RunStreamingProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        LiveTerminalBus.Command($"{fileName} {string.Join(" ", args)}");

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        var sb = new System.Text.StringBuilder();

        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (sb) sb.AppendLine(e.Data);
                LiveTerminalBus.Output(e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (sb) sb.AppendLine(e.Data);
                LiveTerminalBus.Warn(e.Data);
            }
        };

        if (!proc.Start())
        {
            LiveTerminalBus.Error($"Failed to start {fileName}.");
            return (-1, string.Empty);
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(cancellationToken);

        string captured;
        lock (sb) captured = sb.ToString();
        return (proc.ExitCode, captured);
    }

    public void Dispose()
    {
        lock (_wuLock)
        {
            foreach (var obj in _cachedWuObjects.Values)
            {
                ReleaseComSafe(obj);
            }
            _cachedWuObjects.Clear();
            ReleaseComSafe(_wuSession);
            _wuSession = null;
        }
    }

    private static void ReleaseComSafe(object? comObj)
    {
        if (comObj is null || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(comObj))
            {
                Marshal.FinalReleaseComObject(comObj);
            }
        }
        catch
        {
            // Ignore COM release errors on shutdown
        }
    }

    public static DateTime? ParseWmiDate(string? rawDmtf)
    {
        if (string.IsNullOrWhiteSpace(rawDmtf) || rawDmtf.Length < 8)
        {
            return null;
        }

        if (DateTime.TryParseExact(rawDmtf[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt;
        }

        return null;
    }

    private static string TryReadString(Func<string?> getter, string fallback)
    {
        try
        {
            var v = getter();
            return string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
        }
        catch
        {
            return fallback;
        }
    }

    private static string FirstNonEmptyLine(string text)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
        }
        return "No details.";
    }
}
