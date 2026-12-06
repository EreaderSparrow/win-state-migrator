using System.Diagnostics;
using System.Globalization;
using System.Management;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Genuine, zero-snake-oil Windows Hardware &amp; Driver Update engine:
/// 1. Enumerates all physical hardware drivers (GPU, Sound/Audio, CPU &amp; Motherboard Chipset, Network/Wi-Fi/BT, Storage/USB)
///    while filtering out virtual miniports and OS software pseudo-devices.
/// 2. Queries Microsoft's official WHQL Windows Update Hardware Driver Catalog (Microsoft.Update.Session Type='Driver')
///    and downloads/installs verified hardware drivers directly in-app.
/// 3. Detects exact CPU, GPU &amp; Motherboard vendors to surface official Game-Ready / Chipset updaters (AMD, NVIDIA, Intel)
///    plus 1-click Driver Backup (pnputil /export-driver) and .INF folder installation.
/// </summary>
public sealed class DriverUpdateService
{
    private readonly object _wuLock = new();
    private readonly Dictionary<string, dynamic> _cachedWuObjects = new(StringComparer.OrdinalIgnoreCase);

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
            foreach (ManagementObject obj in cpuSearcher.Get())
            {
                cpu = obj["Name"]?.ToString()?.Trim() ?? cpu;
                break;
            }
        }
        catch { }

        try
        {
            using var mbSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject obj in mbSearcher.Get())
            {
                mbVendor = obj["Manufacturer"]?.ToString()?.Trim() ?? mbVendor;
                mbModel = obj["Product"]?.ToString()?.Trim() ?? mbModel;
                break;
            }
        }
        catch { }

        try
        {
            using var biosSearcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject obj in biosSearcher.Get())
            {
                bios = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? bios;
                break;
            }
        }
        catch { }

        try
        {
            using var gpuSearcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            foreach (ManagementObject obj in gpuSearcher.Get())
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
        catch { }

        return new HardwareSystemSummary(cpu, mbVendor, mbModel, bios, gpu, gpuVer);
    }

    public static List<InstalledHardwareDriverInfo> ScanInstalledHardwareDrivers(IReadOnlyList<PendingDriverUpdateInfo>? pendingUpdates = null)
    {
        var errorByDeviceId = new Dictionary<string, (uint ErrorCode, string Name)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var entitySearcher = new ManagementObjectSearcher("SELECT DeviceID, Name, ConfigManagerErrorCode FROM Win32_PnPEntity");
            foreach (ManagementObject ent in entitySearcher.Get())
            {
                var id = ent["DeviceID"]?.ToString();
                if (string.IsNullOrWhiteSpace(id)) continue;
                uint err = 0;
                if (ent["ConfigManagerErrorCode"] is uint u) err = u;
                var name = ent["Name"]?.ToString() ?? string.Empty;
                errorByDeviceId[id] = (err, name);
            }
        }
        catch { }

        var list = new List<InstalledHardwareDriverInfo>();
        var seenNamesAndIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var driverSearcher = new ManagementObjectSearcher(
                "SELECT DeviceID, DeviceName, DeviceClass, Manufacturer, DriverProviderName, DriverVersion, DriverDate, IsSigned FROM Win32_PnPSignedDriver");

            foreach (ManagementObject drv in driverSearcher.Get())
            {
                var deviceId = drv["DeviceID"]?.ToString()?.Trim() ?? string.Empty;
                var deviceName = drv["DeviceName"]?.ToString()?.Trim() ?? string.Empty;
                var deviceClass = drv["DeviceClass"]?.ToString()?.Trim() ?? string.Empty;
                var manufacturer = drv["Manufacturer"]?.ToString()?.Trim() ?? string.Empty;
                var provider = drv["DriverProviderName"]?.ToString()?.Trim() ?? string.Empty;
                var version = drv["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                var rawDate = drv["DriverDate"]?.ToString();
                var isSigned = drv["IsSigned"] is not bool b || b;

                if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(deviceName))
                {
                    continue;
                }

                if (ShouldExcludeVirtualOrNoiseDevice(deviceId, deviceName, deviceClass, provider))
                {
                    continue;
                }

                uint errCode = 0;
                if (errorByDeviceId.TryGetValue(deviceId, out var pnpInfo))
                {
                    errCode = pnpInfo.ErrorCode;
                    if (!string.IsNullOrWhiteSpace(pnpInfo.Name) && pnpInfo.Name.Length > deviceName.Length)
                    {
                        deviceName = pnpInfo.Name;
                    }
                }

                // Deduplicate multi-instance identical CPU cores (e.g. 28 logical cores of i7-14700KF)
                var dedupKey = deviceClass.Equals("PROCESSOR", StringComparison.OrdinalIgnoreCase)
                    ? $"CPU::{deviceName}"
                    : deviceId;
                if (!seenNamesAndIds.Add(dedupKey))
                {
                    continue;
                }

                var category = ClassifyHardware(deviceId, deviceName, deviceClass, manufacturer);
                var parsedDate = ParseWmiDate(rawDate);
                var isInbox = provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                              parsedDate is { Year: 2006, Month: 6 };

                var hasMatchingUpdate = pendingUpdates is not null && pendingUpdates.Any(u =>
                    (!string.IsNullOrWhiteSpace(u.DriverModel) &&
                     (deviceName.Contains(u.DriverModel, StringComparison.OrdinalIgnoreCase) ||
                      u.DriverModel.Contains(deviceName, StringComparison.OrdinalIgnoreCase))) ||
                    u.Title.Contains(deviceName, StringComparison.OrdinalIgnoreCase));

                DriverHealthStatus health;
                string statusText;

                if (errCode != 0 || deviceName.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase))
                {
                    health = DriverHealthStatus.ProblemOrMissing;
                    statusText = errCode != 0 ? $"Driver Error (Code {errCode})" : "Missing GPU Driver (Basic Adapter)";
                }
                else if (hasMatchingUpdate)
                {
                    health = DriverHealthStatus.UpdateAvailable;
                    statusText = "WHQL Update Available";
                }
                else
                {
                    health = DriverHealthStatus.Healthy;
                    statusText = isInbox ? "Windows Inbox Driver (OK)" : "Installed & Healthy";
                }

                list.Add(new InstalledHardwareDriverInfo(
                    DeviceId: deviceId,
                    DeviceName: deviceName,
                    Category: category,
                    CategoryLabel: GetCategoryLabel(category),
                    DeviceClass: deviceClass,
                    Manufacturer: string.IsNullOrWhiteSpace(manufacturer) ? provider : manufacturer,
                    DriverProvider: string.IsNullOrWhiteSpace(provider) ? "Microsoft" : provider,
                    DriverVersion: string.IsNullOrWhiteSpace(version) ? "Inbox" : version,
                    DriverDate: parsedDate,
                    IsSigned: isSigned,
                    IsMicrosoftInbox: isInbox,
                    ConfigErrorCode: errCode,
                    HealthStatus: health,
                    StatusText: statusText));
            }
        }
        catch { }

        // Also surface any physical PnP devices that have NO signed driver at all (Code 28 "Unknown Device" / PCI Simple Comms Controller)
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
                DeviceName: entName,
                Category: category,
                CategoryLabel: GetCategoryLabel(category),
                DeviceClass: "MISSING",
                Manufacturer: "Missing Driver",
                DriverProvider: "None",
                DriverVersion: "None",
                DriverDate: null,
                IsSigned: false,
                IsMicrosoftInbox: false,
                ConfigErrorCode: errCode,
                HealthStatus: DriverHealthStatus.ProblemOrMissing,
                StatusText: errCode == 28 ? "Missing Driver (Code 28)" : $"Hardware Error (Code {errCode})"));
        }

        return list
            .OrderByDescending(d => d.HealthStatus == DriverHealthStatus.ProblemOrMissing)
            .ThenByDescending(d => d.HealthStatus == DriverHealthStatus.UpdateAvailable)
            .ThenBy(d => d.Category)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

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
            var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (sessionType is null)
            {
                return found;
            }

            dynamic? session = Activator.CreateInstance(sessionType);
            if (session is null)
            {
                return found;
            }

            dynamic searcher = session.CreateUpdateSearcher();
            searcher.IncludePotentiallySupersededUpdates = false;
            dynamic searchResult = searcher.Search("IsInstalled=0 and Type='Driver'");

            lock (_wuLock)
            {
                _cachedWuObjects.Clear();
                int count = (int)searchResult.Updates.Count;
                for (var i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    dynamic u = searchResult.Updates.Item(i);

                    string id = TryReadString(() => (string)u.Identity.UpdateID, Guid.NewGuid().ToString("N"));
                    string title = TryReadString(() => (string)u.Title, "Hardware Driver Update");
                    string mfg = TryReadString(() => (string)u.DriverManufacturer, "Hardware Vendor");
                    string model = TryReadString(() => (string)u.DriverModel, title);
                    string drvClass = TryReadString(() => (string)u.DriverClass, "Hardware");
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

                    var cat = ClassifyHardware("", $"{title} {model}", drvClass, mfg);
                    _cachedWuObjects[id] = u;

                    found.Add(new PendingDriverUpdateInfo(
                        UpdateId: id,
                        Title: title,
                        Manufacturer: mfg,
                        DriverModel: model,
                        DriverClass: drvClass,
                        Category: cat,
                        CategoryLabel: GetCategoryLabel(cat),
                        DriverVerDate: verDate,
                        IsMandatory: mandatory,
                        RebootRequired: reboot));
                }
            }

            return found;
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads and installs selected official WHQL driver updates via Windows Update Agent COM API.
    /// Requires Administrator privileges.
    /// </summary>
    public async Task<DriverInstallBatchResult> InstallWhqlDriverUpdatesAsync(
        IReadOnlyList<string> updateIds,
        bool createRestorePoint,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (createRestorePoint)
        {
            progress?.Report("Creating pre-update System Restore Point...");
            await TryCreateSystemRestorePointAsync("WinState Migrator — Pre-Driver Update", cancellationToken);
        }

        return await Task.Run(() =>
        {
            var details = new List<string>();
            var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            var collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl");
            if (sessionType is null || collType is null)
            {
                return new DriverInstallBatchResult(0, updateIds.Count, false, ["Windows Update Agent COM service is unavailable."]);
            }

            dynamic? session = Activator.CreateInstance(sessionType);
            dynamic? toDownload = Activator.CreateInstance(collType);
            if (session is null || toDownload is null)
            {
                return new DriverInstallBatchResult(0, updateIds.Count, false, ["Failed to initialize Windows Update session."]);
            }

            lock (_wuLock)
            {
                foreach (var id in updateIds)
                {
                    if (_cachedWuObjects.TryGetValue(id, out var wuObj))
                    {
                        try
                        {
                            if (!(bool)wuObj.EulaAccepted)
                            {
                                wuObj.AcceptEula();
                            }
                        }
                        catch { }
                        toDownload.Add(wuObj);
                    }
                }
            }

            int selectedCount = (int)toDownload.Count;
            if (selectedCount == 0)
            {
                return new DriverInstallBatchResult(0, 0, false, ["No cached WHQL driver updates matched selection. Click 'Check for Driver Updates' first."]);
            }

            progress?.Report($"Downloading {selectedCount} official WHQL driver package(s) from Microsoft...");
            dynamic downloader = session.CreateUpdateDownloader();
            downloader.Updates = toDownload;
            downloader.Download();

            dynamic? toInstall = Activator.CreateInstance(collType);
            if (toInstall is null)
            {
                return new DriverInstallBatchResult(0, selectedCount, false, ["Failed to create installer collection."]);
            }

            for (var i = 0; i < selectedCount; i++)
            {
                dynamic u = toDownload.Item(i);
                if ((bool)u.IsDownloaded)
                {
                    toInstall.Add(u);
                }
                else
                {
                    details.Add($"Download incomplete for: {(string)u.Title}");
                }
            }

            int readyCount = (int)toInstall.Count;
            if (readyCount == 0)
            {
                return new DriverInstallBatchResult(0, selectedCount, false, details.Count > 0 ? details : ["No driver packages finished downloading."]);
            }

            progress?.Report($"Installing {readyCount} signed hardware driver(s)...");
            dynamic installer = session.CreateUpdateInstaller();
            installer.Updates = toInstall;
            dynamic installResult = installer.Install();

            bool rebootNeeded = false;
            try { rebootNeeded = (bool)installResult.RebootRequired; } catch { }

            int succeeded = 0;
            int failed = selectedCount - readyCount;

            for (var i = 0; i < readyCount; i++)
            {
                dynamic u = toInstall.Item(i);
                string title = (string)u.Title;
                int code = 0;
                try { code = (int)installResult.GetUpdateResult(i).ResultCode; } catch { }

                // OperationResultCode: 2 = Succeeded, 3 = SucceededWithErrors
                if (code is 2 or 3)
                {
                    succeeded++;
                    details.Add($"Installed: {title}");
                }
                else
                {
                    failed++;
                    details.Add($"Failed (Code {code}): {title}");
                }
            }

            return new DriverInstallBatchResult(succeeded, failed, rebootNeeded, details);
        }, cancellationToken);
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
                Process.Start(new ProcessStartInfo(tool.InstalledExePath) { UseShellExecute = true });
                return (true, $"Launched '{tool.Name}'.");
            }
            catch (Exception ex)
            {
                return (false, $"Could not launch '{tool.Name}': {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(tool.WingetPackageId))
        {
            return (false, $"Official updater executable was not found locally for {tool.Name}.");
        }

        progress?.Report($"Installing official '{tool.Name}' via winget...");
        var psi = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add(tool.WingetPackageId);
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");

        using var p = Process.Start(psi);
        if (p is null) return (false, "Failed to start winget.");
        await p.WaitForExitAsync(cancellationToken);

        if (p.ExitCode != 0)
        {
            return (false, $"Winget install returned exit code {p.ExitCode}.");
        }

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

        var psi = new ProcessStartInfo("pnputil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/export-driver");
        psi.ArgumentList.Add("*");
        psi.ArgumentList.Add(destinationFolder);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, "Failed to launch pnputil.exe.");
        }

        var stdout = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);

        var infCount = Directory.EnumerateFiles(destinationFolder, "*.inf", SearchOption.AllDirectories).Count();
        if (proc.ExitCode == 0 || infCount > 0)
        {
            return (true, $"Backed up {infCount} hardware driver package(s) to '{destinationFolder}'.");
        }

        return (false, $"Driver backup requires Administrator privileges (pnputil exit {proc.ExitCode}): {FirstNonEmptyLine(stdout)}");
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

        var psi = new ProcessStartInfo("pnputil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/add-driver");
        psi.ArgumentList.Add(Path.Combine(folderPath, "*.inf"));
        psi.ArgumentList.Add("/subdirs");
        psi.ArgumentList.Add("/install");

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, "Failed to start pnputil.exe.");
        }

        var stdout = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);

        return proc.ExitCode is 0 or 259 or 3010
            ? (true, proc.ExitCode == 3010
                ? "Driver package(s) installed successfully — Windows requests a reboot to finish loading."
                : "Driver package(s) installed and applied to matching hardware.")
            : (false, $"pnputil returned exit code {proc.ExitCode}: {FirstNonEmptyLine(stdout)} (Ensure app is running as Admin).");
    }

    public static async Task<(bool Ok, string Message)> RescanPlugAndPlayHardwareAsync(CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo("pnputil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/scan-devices");

        using var proc = Process.Start(psi);
        if (proc is null) return (false, "Could not start pnputil.exe.");
        await proc.WaitForExitAsync(cancellationToken);

        return proc.ExitCode == 0
            ? (true, "Triggered Windows Plug & Play hardware re-scan across all PCI, USB & Audio buses.")
            : (false, "Hardware bus re-scan requires Administrator privileges.");
    }

    private static async Task TryCreateSystemRestorePointAsync(string description, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"Checkpoint-Computer -Description '{description.Replace("'", "")}' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction SilentlyContinue");

            using var p = Process.Start(psi);
            if (p is not null)
            {
                await p.WaitForExitAsync(cancellationToken);
            }
        }
        catch { }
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
