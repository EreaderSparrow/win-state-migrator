using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinStateMigrator.Core.Services;

public sealed record JunkCategoryScanResult(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<string> TargetPaths,
    bool IsRecycleBin,
    bool RequiresAdmin,
    bool SelectedByDefault,
    int FileCount,
    long TotalBytes);

public sealed record JunkCleanSummary(
    int FilesDeleted,
    int FilesSkippedLocked,
    long BytesFreed,
    bool RecycleBinEmptied);

public sealed record StartupAppEntry(
    string Id,
    string Name,
    string Command,
    string Scope, // "User", "Machine", "Startup Folder"
    string RegistryKeyPath,
    string? ShortcutFilePath,
    bool IsEnabled,
    bool RequiresAdmin);

public sealed record PerformanceTweakInfo(
    string Id,
    string Title,
    string Category,
    string Description,
    bool RequiresAdmin,
    bool IsRecommendedDefault);

public sealed record PerformanceTweakResult(
    string TweakId,
    string Title,
    bool Succeeded,
    string Detail);

/// <summary>
/// Safe, effective Windows 11 System Speed &amp; Cleaner engine:
/// 1. CCleaner-style Junk &amp; Cache Cleaner (Temp, GPU Shader Caches, Browser Caches, Crash Dumps, Update Cache, Recycle Bin)
/// 2. Startup Apps Manager (HKCU/HKLM Run + StartupApproved + Startup Folder — non-destructive enable/disable)
/// 3. Pro Windows Performance Boosters (Ultimate Performance plan, HAGS, MMCSS Gaming Priority, Power Throttling off,
///    NTFS Last-Access off, Raw Mouse 1:1, Snappier UI, DNS Flush) + Restore Defaults.
/// </summary>
public static class SystemSpeedService
{
    public static IReadOnlyList<PerformanceTweakInfo> AllPerformanceTweaks { get; } =
    [
        new("ultimate-power", "Unlock & Enable Ultimate Performance Power Plan", "Power & CPU",
            "Unlocks Windows' hidden Ultimate Performance scheme to eliminate micro-latencies and aggressive CPU parking.",
            RequiresAdmin: true, IsRecommendedDefault: true),
        new("hags", "Enable Hardware-Accelerated GPU Scheduling (HAGS)", "GPU & Gaming",
            "Lets your GPU manage its own video memory scheduling for lower latency and smoother frame pacing (reboot to apply).",
            RequiresAdmin: true, IsRecommendedDefault: true),
        new("game-mode", "Enable Windows Game Mode", "GPU & Gaming",
            "Prioritizes active games and pauses Windows Update background installs while gaming.",
            RequiresAdmin: false, IsRecommendedDefault: true),
        new("mmcss-gaming", "Pro Gaming & Audio Scheduler (MMCSS + No Network Throttling)", "Pro / Hidden",
            "Sets SystemResponsiveness=0, disables NetworkThrottlingIndex, and boosts GPU/CPU priority for Games in Multimedia SystemProfile.",
            RequiresAdmin: true, IsRecommendedDefault: true),
        new("no-power-throttling", "Disable Windows Power Throttling", "Power & CPU",
            "Stops Windows from artificially slowing down background renders, compiles, and workloads.",
            RequiresAdmin: true, IsRecommendedDefault: true),
        new("ntfs-no-lastaccess", "Disable NTFS Last-Access Timestamp Writes", "SSD & Storage",
            "Prevents Windows from writing a timestamp to your SSD every time a file is merely read (reduces SSD wear & boosts I/O).",
            RequiresAdmin: true, IsRecommendedDefault: true),
        new("snappy-ui", "Snappier Menus & Faster Shutdown", "UI & Responsiveness",
            "Reduces MenuShowDelay from 400ms to 20ms and trims WaitToKillAppTimeout for noticeably snappier menus and faster shutdowns.",
            RequiresAdmin: false, IsRecommendedDefault: true),
        new("raw-mouse", "Disable Mouse Acceleration (1:1 Raw Aim)", "GPU & Gaming",
            "Disables 'Enhance Pointer Precision' so cursor movement is 1:1 linear — essential for FPS gaming and precision editing.",
            RequiresAdmin: false, IsRecommendedDefault: false),
        new("flush-dns", "Flush DNS Resolver Cache", "Network",
            "Clears stale DNS entries to resolve sluggish page loads and connection hiccups.",
            RequiresAdmin: false, IsRecommendedDefault: true)
    ];

    // =========================================================================
    // 1. JUNK & CACHE CLEANER (CCleaner-style)
    // =========================================================================

    public static IReadOnlyList<JunkCategoryScanResult> ScanJunkCategories(CancellationToken cancellationToken = default)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var userTemp = Path.GetTempPath();

        var specs = new (string Id, string Name, string Desc, string[] Paths, bool IsRecycleBin, bool Admin, bool DefaultOn)[]
        {
            ("user-temp", "User Temporary Files", "Safe temporary scratch files in %TEMP%", [userTemp], false, false, true),
            ("win-temp", "Windows Temp Folder", "System-wide temp files in C:\\Windows\\Temp", [Path.Combine(winDir, "Temp")], false, true, true),
            ("gpu-shaders", "DirectX & GPU Shader Caches", "Rebuilt automatically by games (D3DSCache, NVIDIA DXCache/GLCache, AMD DxCache)",
                [
                    Path.Combine(localAppData, "D3DSCache"),
                    Path.Combine(localAppData, "NVIDIA", "DXCache"),
                    Path.Combine(localAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localAppData, "AMD", "DxCache")
                ], false, false, true),
            ("crash-dumps", "Crash Dumps & Error Reports", "Old minidumps and Windows Error Reporting archives",
                [
                    Path.Combine(localAppData, "CrashDumps"),
                    Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportQueue")
                ], false, false, true),
            ("browser-cache", "Browser Disk Caches (Safe)", "Clears Chrome, Edge, Brave & Firefox caches ONLY — never touches passwords, history, or bookmarks",
                GetBrowserCachePaths(localAppData), false, false, true),
            ("win-update-cache", "Windows Update Download Cache", "Leftover installer packages in SoftwareDistribution\\Download",
                [Path.Combine(winDir, "SoftwareDistribution", "Download")], false, true, false),
            ("delivery-opt", "Delivery Optimization Cache", "Peer-to-peer Windows Update cache files",
                [Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache")], false, true, false),
            ("recycle-bin", "Windows Recycle Bin", "Permanently empties deleted files sitting in the Recycle Bin",
                [], true, false, false)
        };

        var results = new List<JunkCategoryScanResult>(specs.Length);
        foreach (var s in specs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (s.IsRecycleBin)
            {
                var (rbCount, rbBytes) = QueryRecycleBinSize();
                results.Add(new JunkCategoryScanResult(s.Id, s.Name, s.Desc, [], true, s.Admin, s.DefaultOn, (int)Math.Min(int.MaxValue, rbCount), rbBytes));
                continue;
            }

            var (count, bytes) = MeasurePaths(s.Paths, cancellationToken);
            results.Add(new JunkCategoryScanResult(s.Id, s.Name, s.Desc, s.Paths, false, s.Admin, s.DefaultOn, count, bytes));
        }

        return results;
    }

    public static JunkCleanSummary CleanJunkCategories(
        IEnumerable<JunkCategoryScanResult> selectedCategories,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        var deleted = 0;
        var skipped = 0;
        long bytesFreed = 0;
        var emptiedRecycleBin = false;

        foreach (var cat in selectedCategories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            statusProgress?.Report($"Cleaning {cat.Name}...");

            if (cat.IsRecycleBin)
            {
                if (OperatingSystem.IsWindows())
                {
                    var (_, rbBytes) = QueryRecycleBinSize();
                    if (SHEmptyRecycleBin(nint.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND) == 0)
                    {
                        emptiedRecycleBin = true;
                        bytesFreed += rbBytes;
                    }
                }
                continue;
            }

            foreach (var root in cat.TargetPaths)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                CleanDirectoryContentsSafe(root, ref deleted, ref skipped, ref bytesFreed, cancellationToken);
            }
        }

        var summary = new JunkCleanSummary(deleted, skipped, bytesFreed, emptiedRecycleBin);
        Win11DebloatService.AppendPersistentLog("System Speed — Junk Cleaner",
        [
            $"Deleted {deleted} file(s), skipped {skipped} in-use file(s), freed {bytesFreed:N0} bytes, recycleBinEmptied={emptiedRecycleBin}."
        ]);
        return summary;
    }

    private static string[] GetBrowserCachePaths(string localAppData)
    {
        var paths = new List<string>
        {
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Cache"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Code Cache"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "GPUCache"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Cache"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Code Cache"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "GPUCache"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Cache"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Code Cache"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "GPUCache")
        };

        var ffProfiles = Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(ffProfiles))
        {
            try
            {
                foreach (var prof in Directory.EnumerateDirectories(ffProfiles))
                {
                    paths.Add(Path.Combine(prof, "cache2"));
                }
            }
            catch { }
        }

        return paths.ToArray();
    }

    public static (int FileCount, long TotalBytes) MeasurePaths(IEnumerable<string> directories, CancellationToken cancellationToken = default)
    {
        var count = 0;
        long totalBytes = 0;

        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            var stack = new Stack<string>();
            stack.Push(dir);

            var enumOpts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = false
            };

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = stack.Pop();
                try
                {
                    var enumerable = new FileSystemEnumerable<(long Size, bool IsDir, string? SubPath)>(
                        current,
                        (ref FileSystemEntry e) => e.IsDirectory
                            ? (0L, true, e.ToFullPath())
                            : (e.Length, false, null),
                        enumOpts);

                    foreach (var item in enumerable)
                    {
                        if (item.IsDir)
                        {
                            if (item.SubPath is not null) stack.Push(item.SubPath);
                        }
                        else
                        {
                            count++;
                            totalBytes += item.Size;
                        }
                    }
                }
                catch { }
            }
        }

        return (count, totalBytes);
    }

    public static void CleanDirectoryContentsSafe(
        string directoryPath,
        ref int filesDeleted,
        ref int filesSkipped,
        ref long bytesFreed,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false
        };

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directoryPath, "*", opts); }
        catch { return; }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var len = new FileInfo(file).Length;
                File.Delete(file);
                filesDeleted++;
                bytesFreed += len;
            }
            catch
            {
                filesSkipped++;
            }
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(directoryPath, "*", opts); }
        catch { return; }

        foreach (var sub in subDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CleanDirectoryContentsSafe(sub, ref filesDeleted, ref filesSkipped, ref bytesFreed, cancellationToken);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub, recursive: false);
                }
            }
            catch { }
        }
    }

    // =========================================================================
    // 2. STARTUP APPS MANAGER (Non-Destructive StartupApproved Toggle)
    // =========================================================================

    public static IReadOnlyList<StartupAppEntry> ListStartupApps()
    {
        var results = new List<StartupAppEntry>();
        if (!OperatingSystem.IsWindows())
        {
            return results;
        }

        ReadRunKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "User", false, results);

        ReadRunKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "Machine", true, results);

        var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (!string.IsNullOrWhiteSpace(startupDir) && Directory.Exists(startupDir))
        {
            var approvedMap = ReadStartupApprovedMap(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");
            try
            {
                foreach (var file in Directory.EnumerateFiles(startupDir))
                {
                    var fileName = Path.GetFileName(file);
                    if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isEnabled = !approvedMap.TryGetValue(fileName, out var enabled) || enabled;
                    results.Add(new StartupAppEntry(
                        Id: $"folder:{fileName}",
                        Name: Path.GetFileNameWithoutExtension(fileName),
                        Command: file,
                        Scope: "Startup Folder",
                        RegistryKeyPath: @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
                        ShortcutFilePath: file,
                        IsEnabled: isEnabled,
                        RequiresAdmin: false));
                }
            }
            catch { }
        }

        return results.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool SetStartupAppEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Only supported on Windows.";
            return false;
        }

        try
        {
            var root = app.Scope == "Machine" ? Registry.LocalMachine : Registry.CurrentUser;
            var approvedSubKey = app.Scope == "Startup Folder"
                ? @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"
                : @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

            var valueName = app.Scope == "Startup Folder" && app.ShortcutFilePath is not null
                ? Path.GetFileName(app.ShortcutFilePath)
                : app.Name;

            using var key = root.CreateSubKey(approvedSubKey, writable: true);
            if (key is null)
            {
                error = "Could not open StartupApproved registry key.";
                return false;
            }

            // Windows StartupApproved binary format (12 bytes):
            // Byte 0: 0x02 = Enabled, 0x03 = Disabled
            var data = new byte[12];
            data[0] = enable ? (byte)0x02 : (byte)0x03;
            key.SetValue(valueName, data, RegistryValueKind.Binary);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void ReadRunKey(
        RegistryKey root,
        string runSubKey,
        string approvedSubKey,
        string scope,
        bool requiresAdmin,
        List<StartupAppEntry> target)
    {
        var approvedMap = ReadStartupApprovedMap(root, approvedSubKey);
        try
        {
            using var key = root.OpenSubKey(runSubKey, writable: false);
            if (key is null) return;

            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var cmd = key.GetValue(name)?.ToString() ?? string.Empty;
                var isEnabled = !approvedMap.TryGetValue(name, out var enabled) || enabled;
                target.Add(new StartupAppEntry(
                    Id: $"{scope.ToLowerInvariant()}:{name}",
                    Name: name,
                    Command: cmd,
                    Scope: scope,
                    RegistryKeyPath: runSubKey,
                    ShortcutFilePath: null,
                    IsEnabled: isEnabled,
                    RequiresAdmin: requiresAdmin));
            }
        }
        catch { }
    }

    private static Dictionary<string, bool> ReadStartupApprovedMap(RegistryKey root, string subKey)
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            if (key is null) return map;

            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is byte[] bytes && bytes.Length > 0)
                {
                    // Even first byte (0x02 / 0x06) = Enabled; odd (0x03 / 0x07) = Disabled
                    map[name] = (bytes[0] & 1) == 0;
                }
            }
        }
        catch { }
        return map;
    }

    // =========================================================================
    // 3. PRO WINDOWS PERFORMANCE BOOSTERS
    // =========================================================================

    public static async Task<IReadOnlyList<PerformanceTweakResult>> ApplyPerformanceTweaksAsync(
        IEnumerable<string> tweakIds,
        IProgress<PerformanceTweakResult>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var idList = tweakIds.ToList();
        return await Task.Run(() =>
        {
            var results = new List<PerformanceTweakResult>();
            foreach (var id in idList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var res = ApplySingleTweak(id);
                results.Add(res);
                progress?.Report(res);
            }
            Win11DebloatService.AppendPersistentLog("System Speed — Performance Boosts",
                results.Select(r => $"[{(r.Succeeded ? "OK" : "WARN")}] {r.Title}: {r.Detail}"));
            return (IReadOnlyList<PerformanceTweakResult>)results;
        }, cancellationToken);
    }

    public static async Task<PerformanceTweakResult> RestorePerformanceDefaultsAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows())
            {
                return new PerformanceTweakResult("restore", "Restore Defaults", false, "Only supported on Windows.");
            }

            try
            {
                // Balanced Power Plan
                TryRun("powercfg.exe", ["/setactive", "381b4222-f694-41f0-9685-ff5bb260df2e"]);
                SetRegDwordSafe(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 0);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 20);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10);
                SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "400");
                SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "1");
                return new PerformanceTweakResult("restore", "Restore Performance Defaults", true,
                    "Reverted power plan to Balanced, restored MMCSS defaults, Power Throttling, menu delay, and mouse precision.");
            }
            catch (Exception ex)
            {
                return new PerformanceTweakResult("restore", "Restore Performance Defaults", false, ex.Message);
            }
        }, cancellationToken);
    }

    private static PerformanceTweakResult ApplySingleTweak(string tweakId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PerformanceTweakResult(tweakId, tweakId, false, "Only supported on Windows.");
        }

        try
        {
            switch (tweakId)
            {
                case "ultimate-power":
                {
                    var output = TryRun("powercfg.exe", ["-duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"]);
                    var guid = ExtractGuid(output) ?? "e9a42b02-d5df-448d-aa00-03f14749eb61";
                    TryRun("powercfg.exe", ["/setactive", guid]);
                    return new PerformanceTweakResult(tweakId, "Ultimate Performance Power Plan", true, $"Activated power scheme {guid}.");
                }
                case "hags":
                    SetRegDwordSafe(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2);
                    return new PerformanceTweakResult(tweakId, "Hardware-Accelerated GPU Scheduling", true, "Set HwSchMode=2 (takes effect after reboot).");

                case "game-mode":
                    SetRegDwordSafe(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
                    return new PerformanceTweakResult(tweakId, "Windows Game Mode", true, "Enabled Windows Game Mode.");

                case "mmcss-gaming":
                    SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 0);
                    SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF));
                    SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", 8);
                    SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", 6);
                    SetRegStringSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "High");
                    return new PerformanceTweakResult(tweakId, "Pro Gaming & Audio Scheduler (MMCSS)", true, "Disabled network throttling and boosted Games GPU/CPU priority.");

                case "no-power-throttling":
                    SetRegDwordSafe(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1);
                    return new PerformanceTweakResult(tweakId, "Disable Power Throttling", true, "Disabled Windows background Power Throttling.");

                case "ntfs-no-lastaccess":
                    TryRun("fsutil.exe", ["behavior", "set", "disablelastaccess", "1"]);
                    return new PerformanceTweakResult(tweakId, "Disable NTFS Last-Access Writes", true, "Disabled unnecessary SSD last-access timestamp writes.");

                case "snappy-ui":
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "20");
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "WaitToKillAppTimeout", "2000");
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "HungAppTimeout", "1000");
                    return new PerformanceTweakResult(tweakId, "Snappier Menus & Faster Shutdown", true, "Set MenuShowDelay=20ms and faster shutdown timeouts.");

                case "raw-mouse":
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "0");
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "0");
                    SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "0");
                    return new PerformanceTweakResult(tweakId, "Disable Mouse Acceleration (1:1 Raw)", true, "Disabled Enhance Pointer Precision (takes effect on next sign-in).");

                case "flush-dns":
                    TryRun("ipconfig.exe", ["/flushdns"]);
                    return new PerformanceTweakResult(tweakId, "Flush DNS Resolver Cache", true, "Cleared Windows DNS resolver cache.");

                default:
                    return new PerformanceTweakResult(tweakId, tweakId, false, "Unknown tweak ID.");
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new PerformanceTweakResult(tweakId, tweakId, false, "Requires Administrator privileges (click 'Admin' in sidebar).");
        }
        catch (Exception ex)
        {
            return new PerformanceTweakResult(tweakId, tweakId, false, ex.Message);
        }
    }

    private static void SetRegDwordSafe(RegistryKey root, string subKey, string name, int value)
    {
        using var key = root.CreateSubKey(subKey, writable: true)
            ?? throw new UnauthorizedAccessException($"Cannot write to {subKey}");
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void SetRegStringSafe(RegistryKey root, string subKey, string name, string value)
    {
        using var key = root.CreateSubKey(subKey, writable: true)
            ?? throw new UnauthorizedAccessException($"Cannot write to {subKey}");
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static string? TryRun(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p is null) return null;
        var outText = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15_000);
        return outText;
    }

    private static string? ExtractGuid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}");
        return match.Success ? match.Value : null;
    }

    private static (long Count, long Bytes) QueryRecycleBinSize()
    {
        if (!OperatingSystem.IsWindows()) return (0, 0);
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBin(null, ref info) == 0 ? (info.i64NumItems, info.i64Size) : (0, 0);
    }

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(nint hwnd, string? pszRootPath, uint dwFlags);
}
