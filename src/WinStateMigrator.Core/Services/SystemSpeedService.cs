using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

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

public enum StartupSourceType
{
    Registry,
    UwpStore,
    StartupFolder,
    ScheduledTask
}

public static class StartupSourceTypeExtensions
{
    public static string ToDisplayLabel(this StartupSourceType sourceType) => sourceType switch
    {
        StartupSourceType.Registry => "Registry",
        StartupSourceType.UwpStore => "UWP / Store",
        StartupSourceType.StartupFolder => "Startup Folder",
        StartupSourceType.ScheduledTask => "Scheduled Task",
        _ => "Registry"
    };
}

public enum StartupRegistrationLocation
{
    CurrentUserRun,
    LocalMachineRun,
    CurrentUserStartupFolder
}

public sealed record StartupAppEntry(
    string Id,
    string Name,
    string Command,
    string Scope, // "User", "Machine", "Startup Folder", "All Users Startup", etc.
    string RegistryKeyPath,
    string? ShortcutFilePath,
    bool IsEnabled,
    bool RequiresAdmin,
    StartupSourceType SourceType = StartupSourceType.Registry,
    string SourceBadge = "",
    string Publisher = "Unknown Publisher",
    string RawEntryName = "",
    string? TargetFilePath = null,
    bool IsWow6432 = false,
    bool IsRunOnce = false,
    bool IsPolicyLocked = false,
    string? PackageFamilyName = null,
    string? UwpTaskId = null)
{
    public string SourceBadge { get; init; } = string.IsNullOrWhiteSpace(SourceBadge)
        ? SourceType.ToDisplayLabel()
        : SourceBadge;

    public string RawEntryName { get; init; } = string.IsNullOrEmpty(RawEntryName)
        ? Name
        : RawEntryName;
}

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
/// 2. Task Manager-parity Startup Apps Manager (UWP StartupTasks, 64/32-bit Run/RunOnce/Policies, User &amp; All-Users Startup Folders,
///    Logon Scheduled Tasks — non-destructive enable/disable, add/delete, publisher resolution, and native properties dialog)
/// 3. Pro Windows Performance Boosters (Ultimate Performance plan, HAGS, MMCSS Gaming Priority, Power Throttling off,
///    NTFS Last-Access off, Raw Mouse 1:1, Snappier UI, DNS Flush) + Restore Defaults.
/// </summary>
public static partial class SystemSpeedService
{
    private const string HkcuRunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string HkcuRunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string HkcuPolicyRunPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";
    private const string HkcuWowRunPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string HkcuWowRunOncePath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string HklmRunPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string HklmRunOncePath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string HklmPolicyRunPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";
    private const string HklmWowRunPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string HklmWowRunOncePath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string HklmWowPolicyRunPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";

    private const string ApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRun32Path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string ApprovedStartupFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string ApprovedStartupIdPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupId";

    private const string SystemAppDataPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private const string RepositoryPackagesPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static readonly ConcurrentDictionary<string, (string Publisher, string? FriendlyName)> PublisherCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> IndirectStringCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GenericExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Update", "Squirrel", "Launcher", "Bootstrap", "Bootstrapper",
        "Windows PowerShell", "PowerShell", "Command Processor", "Windows Command Processor",
        "Windows Host Process (Rundll32)", "Microsoft Windows Based Script Host",
        "Console Window Host", "Host Process", "Setup", "Installer"
    };

    private static readonly string[] ExecutableExtensions =
        [".exe", ".com", ".bat", ".cmd", ".msi", ".vbs", ".ps1", ".lnk"];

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
        new("show-all-tray-icons", "Always Show All System Tray Icons (No Hidden '^' Overflow)", "UI & Taskbar",
            "Promotes every Windows 11 taskbar tray icon out of the hidden '^' overflow menu immediately — and auto-promotes new apps automatically without manual ticking.",
            RequiresAdmin: false, IsRecommendedDefault: true),
        new("raw-mouse", "Disable Mouse Acceleration (1:1 Raw Aim)", "GPU & Gaming",
            "Disables 'Enhance Pointer Precision' live (zero sign-out required) so cursor movement is 1:1 linear — essential for FPS gaming and precision editing.",
            RequiresAdmin: false, IsRecommendedDefault: true),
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

        var specs = new (string Id, string Name, string Desc, string[] Paths, bool IsRecycleBin, bool Admin, bool DefaultOn, TimeSpan? MinAge)[]
        {
            ("user-temp", "User Temporary Files", "Safe temporary scratch files in %TEMP% (24h safety grace — skips recent/in-flight installer files)", [userTemp], false, false, true, TimeSpan.FromHours(24)),
            ("win-temp", "Windows Temp Folder", "System-wide temp files in C:\\Windows\\Temp (24h safety grace — skips recent/in-flight files)", [Path.Combine(winDir, "Temp")], false, true, true, TimeSpan.FromHours(24)),
            ("gpu-shaders", "DirectX & GPU Shader Caches", "Rebuilt automatically by games (D3DSCache, NVIDIA DXCache/GLCache, AMD DxCache)",
                [
                    Path.Combine(localAppData, "D3DSCache"),
                    Path.Combine(localAppData, "NVIDIA", "DXCache"),
                    Path.Combine(localAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localAppData, "AMD", "DxCache")
                ], false, false, true, null),
            ("crash-dumps", "Crash Dumps & Error Reports", "Old minidumps and Windows Error Reporting archives",
                [
                    Path.Combine(localAppData, "CrashDumps"),
                    Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportQueue")
                ], false, false, true, null),
            ("browser-cache", "Browser Disk Caches (Safe)", "Clears Chrome, Edge, Brave & Firefox caches ONLY — never touches passwords, history, or bookmarks",
                GetBrowserCachePaths(localAppData), false, false, true, null),
            ("win-update-cache", "Windows Update Download Cache", "Leftover installer packages in SoftwareDistribution\\Download",
                [Path.Combine(winDir, "SoftwareDistribution", "Download")], false, true, false, null),
            ("delivery-opt", "Delivery Optimization Cache", "Peer-to-peer Windows Update cache files",
                [Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache")], false, true, false, null),
            ("recycle-bin", "Windows Recycle Bin", "Permanently empties deleted files sitting in the Recycle Bin",
                [], true, false, false, null)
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

            var (count, bytes) = MeasurePaths(s.Paths, cancellationToken, s.MinAge);
            results.Add(new JunkCategoryScanResult(s.Id, s.Name, s.Desc, s.Paths, false, s.Admin, s.DefaultOn, count, bytes));
        }

        return results;
    }

    public static List<string> DetectRunningBrowsers()
    {
        var found = new List<string>();
        var browserMap = new (string ProcName, string Label)[]
        {
            ("chrome", "Google Chrome"),
            ("msedge", "Microsoft Edge"),
            ("firefox", "Mozilla Firefox"),
            ("brave", "Brave"),
            ("opera", "Opera"),
            ("vivaldi", "Vivaldi")
        };

        foreach (var (procName, label) in browserMap)
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                var running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (running) found.Add(label);
            }
            catch { }
        }

        return found;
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

            // Enforce 24h safety grace period on User Temp & Windows Temp to protect active installers & pending-reboot payloads
            TimeSpan? minAge = cat.Id is "user-temp" or "win-temp" ? TimeSpan.FromHours(24) : null;

            foreach (var root in cat.TargetPaths)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                CleanDirectoryContentsSafe(root, ref deleted, ref skipped, ref bytesFreed, cancellationToken, minAge);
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

    public static (int FileCount, long TotalBytes) MeasurePaths(
        IEnumerable<string> directories,
        CancellationToken cancellationToken = default,
        TimeSpan? minFileAge = null)
    {
        var count = 0;
        long totalBytes = 0;
        var cutoffUtc = minFileAge.HasValue ? DateTimeOffset.UtcNow - minFileAge.Value : (DateTimeOffset?)null;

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
                    var enumerable = new FileSystemEnumerable<(long Size, bool IsDir, string? SubPath, DateTimeOffset LastWriteUtc)>(
                        current,
                        (ref FileSystemEntry e) => e.IsDirectory
                            ? (0L, true, e.ToFullPath(), DateTimeOffset.MinValue)
                            : (e.Length, false, null, e.LastWriteTimeUtc),
                        enumOpts);

                    foreach (var item in enumerable)
                    {
                        if (item.IsDir)
                        {
                            if (item.SubPath is not null) stack.Push(item.SubPath);
                        }
                        else
                        {
                            if (cutoffUtc.HasValue && item.LastWriteUtc > cutoffUtc.Value)
                            {
                                continue;
                            }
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
        CancellationToken cancellationToken = default,
        TimeSpan? minFileAge = null)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        var cutoffUtc = minFileAge.HasValue ? DateTime.UtcNow - minFileAge.Value : (DateTime?)null;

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
                var fi = new FileInfo(file);
                if (cutoffUtc.HasValue && fi.LastWriteTimeUtc > cutoffUtc.Value)
                {
                    filesSkipped++;
                    continue;
                }

                var len = fi.Length;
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
            CleanDirectoryContentsSafe(sub, ref filesDeleted, ref filesSkipped, ref bytesFreed, cancellationToken, minFileAge);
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
    // 2. TASK MANAGER-PARITY STARTUP APPS MANAGER
    // =========================================================================

    public static IReadOnlyList<StartupAppEntry> ListStartupApps()
    {
        var results = new List<StartupAppEntry>();
        if (!OperatingSystem.IsWindows())
        {
            return results;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        EnumerateUwpStartupApps(results, seenIds);
        EnumerateRegistryStartupApps(results, seenIds);
        EnumerateStartupFolderApps(results, seenIds);
        EnumerateScheduledTaskStartupApps(results, seenIds);

        return results
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.SourceType)
            .ThenBy(a => a.RawEntryName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool SetStartupAppEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Only supported on Windows.";
            return false;
        }

        if (app.IsPolicyLocked)
        {
            error = "This startup item is managed by Group Policy and cannot be toggled.";
            return false;
        }

        try
        {
            return app.SourceType switch
            {
                StartupSourceType.UwpStore => SetUwpStartupEnabled(app, enable, out error),
                StartupSourceType.Registry => SetRegistryStartupEnabled(app, enable, out error),
                StartupSourceType.StartupFolder => SetStartupFolderEnabled(app, enable, out error),
                StartupSourceType.ScheduledTask => SetScheduledTaskStartupEnabled(app, enable, out error),
                _ => SetRegistryStartupEnabled(app, enable, out error)
            };
        }
        catch (UnauthorizedAccessException)
        {
            error = "Administrator privileges are required to modify this startup item.";
            return false;
        }
        catch (SecurityException)
        {
            error = "Administrator privileges are required to modify this startup item.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static (bool Ok, string Message) AddStartupAppEntry(
        string name,
        string targetPath,
        string? arguments,
        StartupRegistrationLocation location)
    {
        var ok = AddStartupAppEntry(name, targetPath, arguments, location, out var error);
        return (ok, ok ? $"Added '{name.Trim()}' to Windows startup." : error);
    }

    public static bool AddStartupAppEntry(
        string name,
        string targetPath,
        string? arguments,
        StartupRegistrationLocation location,
        out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Only supported on Windows.";
            return false;
        }

        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            error = "Please provide a name for the startup entry.";
            return false;
        }

        var cleanTarget = targetPath?.Trim().Trim('"') ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanTarget))
        {
            error = "Please provide a target application or file path.";
            return false;
        }

        var expandedTarget = Environment.ExpandEnvironmentVariables(cleanTarget);
        if (!File.Exists(expandedTarget))
        {
            error = $"Target file does not exist: {expandedTarget}";
            return false;
        }

        var trimmedArgs = string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim();

        try
        {
            switch (location)
            {
                case StartupRegistrationLocation.CurrentUserRun:
                case StartupRegistrationLocation.LocalMachineRun:
                {
                    var isMachine = location == StartupRegistrationLocation.LocalMachineRun;
                    var command = string.IsNullOrWhiteSpace(trimmedArgs)
                        ? $"\"{expandedTarget}\""
                        : $"\"{expandedTarget}\" {trimmedArgs}";

                    using var baseKey = RegistryKey.OpenBaseKey(
                        isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                        RegistryView.Registry64);

                    using var runKey = baseKey.CreateSubKey(HkcuRunPath, writable: true);
                    if (runKey is null)
                    {
                        error = "Could not open the Windows Run registry key.";
                        return false;
                    }

                    runKey.SetValue(trimmedName, command, RegistryValueKind.String);

                    using var approvedKey = baseKey.CreateSubKey(ApprovedRunPath, writable: true);
                    if (approvedKey is not null)
                    {
                        WriteStartupApprovedPayload(approvedKey, trimmedName, enable: true);
                    }

                    return true;
                }

                case StartupRegistrationLocation.CurrentUserStartupFolder:
                {
                    if (trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        error = "Startup shortcut name contains invalid filename characters.";
                        return false;
                    }

                    var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                    if (string.IsNullOrWhiteSpace(startupDir))
                    {
                        error = "Could not locate the User Startup folder.";
                        return false;
                    }

                    Directory.CreateDirectory(startupDir);
                    var lnkFileName = trimmedName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                        ? trimmedName
                        : trimmedName + ".lnk";
                    var lnkPath = Path.Combine(startupDir, lnkFileName);

                    if (!TryCreateShortcut(lnkPath, expandedTarget, trimmedArgs, out error))
                    {
                        return false;
                    }

                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                    using var approvedKey = baseKey.CreateSubKey(ApprovedStartupFolderPath, writable: true);
                    if (approvedKey is not null)
                    {
                        WriteStartupApprovedPayload(approvedKey, lnkFileName, enable: true);
                    }

                    return true;
                }

                default:
                    error = "Unsupported startup registration location.";
                    return false;
            }
        }
        catch (UnauthorizedAccessException)
        {
            error = "Administrator privileges are required to register a machine-wide startup entry.";
            return false;
        }
        catch (SecurityException)
        {
            error = "Administrator privileges are required to register a machine-wide startup entry.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static (bool Ok, string Message) DeleteStartupAppEntry(StartupAppEntry app)
    {
        var ok = DeleteStartupAppEntry(app, out var error);
        return (ok, ok ? $"Deleted startup entry '{app.Name}'." : error);
    }

    public static bool DeleteStartupAppEntry(StartupAppEntry app, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Only supported on Windows.";
            return false;
        }

        if (app.IsPolicyLocked)
        {
            error = "This startup item is managed by Group Policy and cannot be deleted.";
            return false;
        }

        try
        {
            // Snapshot deleted startup entry to %LOCALAPPDATA%\WinStateMigrator\undo\ before removal so it can be recovered
            SaveStartupDeleteUndoBackup(app);

            switch (app.SourceType)
            {
                case StartupSourceType.UwpStore:
                    error = "Microsoft Store / UWP startup entries are managed by their app package and cannot be deleted. Toggle the switch off to disable it instead.";
                    return false;

                case StartupSourceType.Registry:
                {
                    var isMachine = IsMachineScope(app);
                    var regView = app.IsWow6432 && !app.RegistryKeyPath.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase)
                        ? RegistryView.Registry32
                        : RegistryView.Registry64;

                    var valueName = !string.IsNullOrEmpty(app.RawEntryName) ? app.RawEntryName : app.Name;

                    using var runBase = RegistryKey.OpenBaseKey(
                        isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                        regView);
                    using var runKey = runBase.OpenSubKey(app.RegistryKeyPath, writable: true);
                    runKey?.DeleteValue(valueName, throwOnMissingValue: false);

                    if (!app.IsRunOnce)
                    {
                        try
                        {
                            using var approvedBase = RegistryKey.OpenBaseKey(
                                isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                                RegistryView.Registry64);
                            var approvedPath = app.IsWow6432 ? ApprovedRun32Path : ApprovedRunPath;
                            using var approvedKey = approvedBase.OpenSubKey(approvedPath, writable: true);
                            approvedKey?.DeleteValue(valueName, throwOnMissingValue: false);
                        }
                        catch { }
                    }

                    return true;
                }

                case StartupSourceType.StartupFolder:
                {
                    if (!string.IsNullOrWhiteSpace(app.ShortcutFilePath) && File.Exists(app.ShortcutFilePath))
                    {
                        File.Delete(app.ShortcutFilePath);
                    }

                    var isMachine = IsMachineScope(app);
                    var valueName = !string.IsNullOrEmpty(app.RawEntryName)
                        ? app.RawEntryName
                        : (!string.IsNullOrWhiteSpace(app.ShortcutFilePath) ? Path.GetFileName(app.ShortcutFilePath) : app.Name);

                    try
                    {
                        using var approvedBase = RegistryKey.OpenBaseKey(
                            isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                            RegistryView.Registry64);
                        using var approvedKey = approvedBase.OpenSubKey(ApprovedStartupFolderPath, writable: true);
                        approvedKey?.DeleteValue(valueName, throwOnMissingValue: false);
                    }
                    catch { }

                    return true;
                }

                case StartupSourceType.ScheduledTask:
                {
                    var taskPath = !string.IsNullOrEmpty(app.RawEntryName) ? app.RawEntryName : app.Name;
                    return DeleteScheduledTask(taskPath, out error);
                }

                default:
                    error = "Unsupported startup entry type.";
                    return false;
            }
        }
        catch (UnauthorizedAccessException)
        {
            error = "Administrator privileges are required to delete this startup entry.";
            return false;
        }
        catch (SecurityException)
        {
            error = "Administrator privileges are required to delete this startup entry.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool ShowNativeFilePropertiesDialog(string filePath) =>
        ShowNativeFilePropertiesDialog(filePath, out _);

    public static bool ShowNativeFilePropertiesDialog(string filePath, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Only supported on Windows.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "No file path was provided.";
            return false;
        }

        var expanded = Environment.ExpandEnvironmentVariables(filePath.Trim().Trim('"'));
        if (!File.Exists(expanded) && !Directory.Exists(expanded))
        {
            error = $"Target path not found on disk: {expanded}";
            return false;
        }

        try
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                lpVerb = "properties",
                lpFile = expanded,
                nShow = SW_SHOW
            };

            if (!ShellExecuteEx(ref sei))
            {
                var win32Err = Marshal.GetLastWin32Error();
                error = $"Windows could not open properties for '{expanded}' (Win32 error {win32Err}).";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string? ExtractExecutablePathFromCommand(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return null;
        }

        string? candidate = null;
        if (expanded[0] is '"' or '\'')
        {
            var quote = expanded[0];
            var closeIdx = expanded.IndexOf(quote, 1);
            if (closeIdx > 1)
            {
                candidate = expanded[1..closeIdx].Trim();
            }
        }
        else
        {
            if (File.Exists(expanded))
            {
                candidate = expanded;
            }
            else
            {
                candidate = ExtractUnquotedExecutableToken(expanded);
                if (candidate is null)
                {
                    var spaceIdx = expanded.IndexOfAny([' ', '\t']);
                    candidate = spaceIdx > 0 ? expanded[..spaceIdx] : expanded;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        candidate = candidate.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (!Path.IsPathRooted(candidate))
        {
            var resolved = ResolveBareExecutableOnPath(candidate);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        try
        {
            return Path.GetFullPath(candidate);
        }
        catch
        {
            return candidate;
        }
    }

    public static (string Publisher, string? FriendlyName) ResolvePublisherAndFriendlyName(string? targetFilePath)
    {
        if (string.IsNullOrWhiteSpace(targetFilePath))
        {
            return ("Unknown Publisher", null);
        }

        var expanded = Environment.ExpandEnvironmentVariables(targetFilePath.Trim().Trim('"'));
        string cacheKey;
        try
        {
            cacheKey = Path.GetFullPath(expanded);
        }
        catch
        {
            cacheKey = expanded;
        }

        if (PublisherCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        if (!File.Exists(cacheKey))
        {
            return ("Unknown Publisher", null);
        }

        string? peCompany = null;
        string? friendlyName = null;

        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(cacheKey);
            peCompany = CleanMetadataString(fvi.CompanyName);
            var product = CleanMetadataString(fvi.ProductName);
            var description = CleanMetadataString(fvi.FileDescription);
            friendlyName = !string.IsNullOrWhiteSpace(product) && !GenericExecutableNames.Contains(product)
                ? product
                : description ?? product;
        }
        catch { }

        // Security-first: verify Authenticode signature via WinVerifyTrust BEFORE trusting spoofable PE CompanyName!
        string publisher;
        if (VerifyAuthenticodeSignature(cacheKey, out var verifiedSigner) && !string.IsNullOrWhiteSpace(verifiedSigner))
        {
            publisher = verifiedSigner;
        }
        else if (!string.IsNullOrWhiteSpace(peCompany))
        {
            publisher = $"{peCompany} (Unsigned)";
        }
        else
        {
            publisher = "Unsigned / Unknown";
        }

        var resolved = (publisher, friendlyName);
        if (PublisherCache.Count > 512)
        {
            PublisherCache.Clear();
        }
        PublisherCache.TryAdd(cacheKey, resolved);
        return resolved;
    }

    // -------------------------------------------------------------------------
    // Source 1: UWP / MSIX StartupTask Enumeration
    // -------------------------------------------------------------------------

    private sealed record UwpPackageMetadata(
        string PackageFullName,
        string? RegistryDisplayName,
        string? PackageRootFolder,
        UwpManifestMetadata? Manifest);

    private sealed record UwpManifestMetadata(
        string? PropertiesDisplayName,
        string? PublisherDisplayName,
        string? FirstAppId,
        string? FirstAppExecutable,
        Dictionary<string, UwpManifestTaskInfo> TasksById);

    private sealed record UwpManifestTaskInfo(
        string TaskId,
        string? TaskDisplayName,
        string? Executable,
        string? ApplicationId,
        string? VisualDisplayName);

    private static void EnumerateUwpStartupApps(List<StartupAppEntry> results, HashSet<string> seenIds)
    {
        try
        {
            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var sysAppData = hkcu.OpenSubKey(SystemAppDataPath, writable: false);
            if (sysAppData is null)
            {
                return;
            }

            var startupIdApprovedMap = ReadStartupApprovedMap(hkcu, ApprovedStartupIdPath);
            var packageMap = BuildUwpPackageIndex();
            var manifestCache = new Dictionary<string, UwpManifestMetadata?>(StringComparer.OrdinalIgnoreCase);

            foreach (var pfn in sysAppData.GetSubKeyNames())
            {
                if (string.IsNullOrWhiteSpace(pfn)) continue;

                try
                {
                    using var pfnKey = sysAppData.OpenSubKey(pfn, writable: false);
                    if (pfnKey is null) continue;

                    var candidateTaskKeys = new List<(string TaskId, int State, string? StartupId)>();
                    foreach (var taskId in pfnKey.GetSubKeyNames())
                    {
                        if (string.IsNullOrWhiteSpace(taskId)) continue;
                        try
                        {
                            using var taskKey = pfnKey.OpenSubKey(taskId, writable: false);
                            if (taskKey is null) continue;

                            if (!TryReadUwpState(taskKey.GetValue("State"), out var state))
                            {
                                continue;
                            }

                            var startupId = taskKey.GetValue("StartupId")?.ToString();
                            candidateTaskKeys.Add((taskId, state, startupId));
                        }
                        catch { }
                    }

                    if (candidateTaskKeys.Count == 0) continue;

                    var (pkgName, pubId) = SplitPackageFamilyName(pfn);
                    packageMap.TryGetValue($"{pkgName}\0{pubId}", out var pkgMeta);

                    UwpManifestMetadata? manifest = null;
                    if (pkgMeta is not null && !string.IsNullOrWhiteSpace(pkgMeta.PackageRootFolder))
                    {
                        if (!manifestCache.TryGetValue(pkgMeta.PackageRootFolder, out manifest))
                        {
                            manifest = TryParseAppxManifest(pkgMeta.PackageRootFolder);
                            manifestCache[pkgMeta.PackageRootFolder] = manifest;
                        }
                    }

                    foreach (var (taskId, state, startupId) in candidateTaskKeys)
                    {
                        var id = $"uwp:{pfn}\\{taskId}";
                        if (!seenIds.Add(id)) continue;

                        var isPolicyLocked = state is 3 or 4;
                        var isEnabled = state is 2 or 4;
                        if (!isPolicyLocked && !string.IsNullOrWhiteSpace(startupId) &&
                            startupIdApprovedMap.TryGetValue(startupId, out var approvedEnabled))
                        {
                            isEnabled = approvedEnabled;
                        }

                        UwpManifestTaskInfo? taskManifest = null;
                        manifest?.TasksById.TryGetValue(taskId, out taskManifest);

                        var relExe = !string.IsNullOrWhiteSpace(taskManifest?.Executable)
                            ? taskManifest.Executable
                            : manifest?.FirstAppExecutable;

                        string? targetFilePath = null;
                        if (!string.IsNullOrWhiteSpace(relExe) && !string.IsNullOrWhiteSpace(pkgMeta?.PackageRootFolder))
                        {
                            try
                            {
                                var combined = Path.GetFullPath(Path.Combine(pkgMeta.PackageRootFolder, relExe));
                                if (File.Exists(combined))
                                {
                                    targetFilePath = combined;
                                }
                            }
                            catch { }
                        }

                        var pkgFullName = pkgMeta?.PackageFullName;
                        var resolvedPkgDisplay = ResolveUwpString(pkgMeta?.RegistryDisplayName, pkgFullName, pkgName)
                            ?? ResolveUwpString(manifest?.PropertiesDisplayName, pkgFullName, pkgName);
                        var resolvedTaskDisplay = ResolveUwpString(taskManifest?.TaskDisplayName, pkgFullName, pkgName);
                        var resolvedVisualDisplay = ResolveUwpString(taskManifest?.VisualDisplayName, pkgFullName, pkgName);

                        string friendlyName;
                        if (candidateTaskKeys.Count > 1 &&
                            !string.IsNullOrWhiteSpace(resolvedTaskDisplay) &&
                            !string.Equals(resolvedTaskDisplay, resolvedPkgDisplay, StringComparison.OrdinalIgnoreCase))
                        {
                            friendlyName = string.IsNullOrWhiteSpace(resolvedPkgDisplay)
                                ? resolvedTaskDisplay
                                : $"{resolvedPkgDisplay} ({resolvedTaskDisplay})";
                        }
                        else
                        {
                            friendlyName = resolvedPkgDisplay
                                ?? resolvedTaskDisplay
                                ?? resolvedVisualDisplay
                                ?? BeautifyUwpFallbackName(pkgName, taskId);
                        }

                        var publisher = ResolveUwpString(manifest?.PublisherDisplayName, pkgFullName, pkgName);
                        if (string.IsNullOrWhiteSpace(publisher))
                        {
                            var binaryPub = ResolvePublisherAndFriendlyName(targetFilePath).Publisher;
                            if (!string.Equals(binaryPub, "Unknown Publisher", StringComparison.Ordinal))
                            {
                                publisher = binaryPub;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(publisher))
                        {
                            publisher = pkgName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                                        pkgName.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase) ||
                                        pkgName.StartsWith("MicrosoftCorporationII.", StringComparison.OrdinalIgnoreCase)
                                ? "Microsoft Corporation"
                                : "Unknown Publisher";
                        }

                        var appId = taskManifest?.ApplicationId ?? manifest?.FirstAppId ?? taskId;
                        var command = targetFilePath ?? $"shell:AppsFolder\\{pfn}!{appId}";

                        results.Add(new StartupAppEntry(
                            Id: id,
                            Name: friendlyName,
                            Command: command,
                            Scope: "User",
                            RegistryKeyPath: $@"{SystemAppDataPath}\{pfn}\{taskId}",
                            ShortcutFilePath: null,
                            IsEnabled: isEnabled,
                            RequiresAdmin: false,
                            SourceType: StartupSourceType.UwpStore,
                            SourceBadge: StartupSourceType.UwpStore.ToDisplayLabel(),
                            Publisher: publisher,
                            RawEntryName: $@"{pfn}\{taskId}",
                            TargetFilePath: targetFilePath,
                            IsWow6432: false,
                            IsRunOnce: false,
                            IsPolicyLocked: isPolicyLocked,
                            PackageFamilyName: pfn,
                            UwpTaskId: taskId));
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static Dictionary<string, UwpPackageMetadata> BuildUwpPackageIndex()
    {
        var map = new Dictionary<string, UwpPackageMetadata>(StringComparer.OrdinalIgnoreCase);

        IndexPackagesFromRoot(RegistryHive.CurrentUser, map);
        IndexPackagesFromRoot(RegistryHive.LocalMachine, map);

        return map;
    }

    private static void IndexPackagesFromRoot(RegistryHive hive, Dictionary<string, UwpPackageMetadata> map)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var repo = root.OpenSubKey(RepositoryPackagesPath, writable: false);
            if (repo is null) return;

            foreach (var fullName in repo.GetSubKeyNames())
            {
                var firstSep = fullName.IndexOf('_');
                var lastSep = fullName.LastIndexOf('_');
                if (firstSep <= 0 || lastSep <= firstSep || lastSep >= fullName.Length - 1)
                {
                    continue;
                }

                var pkgName = fullName[..firstSep];
                var pubId = fullName[(lastSep + 1)..];
                var lookupKey = $"{pkgName}\0{pubId}";

                try
                {
                    using var pkgKey = repo.OpenSubKey(fullName, writable: false);
                    if (pkgKey is null) continue;

                    var rootFolder = pkgKey.GetValue("PackageRootFolder")?.ToString();
                    var displayName = pkgKey.GetValue("DisplayName")?.ToString();

                    var hasManifest = !string.IsNullOrWhiteSpace(rootFolder) &&
                                      File.Exists(Path.Combine(rootFolder, "AppxManifest.xml"));

                    if (!map.TryGetValue(lookupKey, out var existing) ||
                        (hasManifest && string.IsNullOrWhiteSpace(existing.PackageRootFolder)))
                    {
                        map[lookupKey] = new UwpPackageMetadata(fullName, displayName, rootFolder, null);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static UwpManifestMetadata? TryParseAppxManifest(string packageRootFolder)
    {
        try
        {
            var manifestPath = Path.Combine(packageRootFolder, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            var doc = XDocument.Load(manifestPath, LoadOptions.None);
            var root = doc.Root;
            if (root is null)
            {
                return null;
            }

            var props = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
            var propsDisplayName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value?.Trim();
            var publisherDisplayName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value?.Trim();

            var appsElement = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Applications");
            var firstApp = appsElement?.Elements().FirstOrDefault(e => e.Name.LocalName == "Application");
            var firstAppId = firstApp?.Attribute("Id")?.Value?.Trim();
            var firstAppExe = firstApp?.Attribute("Executable")?.Value?.Trim();

            var tasksById = new Dictionary<string, UwpManifestTaskInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var st in doc.Descendants().Where(e => e.Name.LocalName == "StartupTask"))
            {
                var taskId = st.Attribute("TaskId")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(taskId)) continue;

                var appElem = st.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Application");
                var appId = appElem?.Attribute("Id")?.Value?.Trim();
                var exe = st.Attribute("Executable")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(exe))
                {
                    exe = appElem?.Attribute("Executable")?.Value?.Trim();
                }

                var visualDisplay = appElem?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "VisualElements")
                    ?.Attribute("DisplayName")?.Value?.Trim();

                tasksById[taskId] = new UwpManifestTaskInfo(
                    TaskId: taskId,
                    TaskDisplayName: st.Attribute("DisplayName")?.Value?.Trim(),
                    Executable: exe,
                    ApplicationId: appId,
                    VisualDisplayName: visualDisplay);
            }

            return new UwpManifestMetadata(propsDisplayName, publisherDisplayName, firstAppId, firstAppExe, tasksById);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveUwpString(string? rawValue, string? packageFullName, string packageName)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var trimmed = rawValue.Trim();
        if (trimmed.StartsWith("@{", StringComparison.Ordinal))
        {
            return LoadIndirectStringCached(trimmed);
        }

        if (!trimmed.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (string.IsNullOrWhiteSpace(packageFullName))
        {
            return null;
        }

        var candidates = new List<string>(4);
        if (trimmed.StartsWith("ms-resource://", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add($"@{{{packageFullName}?{trimmed}}}");
            var lastSlash = trimmed.LastIndexOf('/');
            if (lastSlash > 0 && lastSlash < trimmed.Length - 1)
            {
                var leaf = trimmed[(lastSlash + 1)..];
                candidates.Add($"@{{{packageFullName}?ms-resource://{packageName}/Resources/{leaf}}}");
            }
        }
        else
        {
            var rel = trimmed["ms-resource:".Length..].TrimStart('/');
            if (!string.IsNullOrWhiteSpace(rel))
            {
                if (rel.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add($"@{{{packageFullName}?ms-resource://{packageName}/{rel}}}");
                }
                else
                {
                    candidates.Add($"@{{{packageFullName}?ms-resource://{packageName}/Resources/{rel}}}");
                    candidates.Add($"@{{{packageFullName}?ms-resource://{packageName}/{rel}}}");
                }
            }
            candidates.Add($"@{{{packageFullName}?{trimmed}}}");
        }

        foreach (var candidate in candidates)
        {
            var resolved = LoadIndirectStringCached(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) &&
                !resolved.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) &&
                !resolved.StartsWith("@{", StringComparison.Ordinal))
            {
                return resolved;
            }
        }

        return null;
    }

    private static string? LoadIndirectStringCached(string indirectUri)
    {
        if (IndirectStringCache.TryGetValue(indirectUri, out var cached))
        {
            return string.IsNullOrEmpty(cached) ? null : cached;
        }

        var buf = new char[512];
        var hr = SHLoadIndirectString(indirectUri, buf, buf.Length, nint.Zero);
        if (hr == 0)
        {
            var nul = Array.IndexOf(buf, '\0');
            var len = nul >= 0 ? nul : buf.Length;
            var result = new string(buf, 0, len).Trim();
            if (!string.IsNullOrWhiteSpace(result))
            {
                if (IndirectStringCache.Count > 512) IndirectStringCache.Clear();
                IndirectStringCache.TryAdd(indirectUri, result);
                return result;
            }
        }

        if (IndirectStringCache.Count > 512) IndirectStringCache.Clear();
        IndirectStringCache.TryAdd(indirectUri, string.Empty);
        return null;
    }

    private static bool TryReadUwpState(object? rawVal, out int state)
    {
        switch (rawVal)
        {
            case int i when i is >= 0 and <= 4:
                state = i;
                return true;
            case long l when l is >= 0 and <= 4:
                state = (int)l;
                return true;
            default:
                state = 0;
                return false;
        }
    }

    private static (string PackageName, string PublisherId) SplitPackageFamilyName(string pfn)
    {
        var idx = pfn.LastIndexOf('_');
        return idx > 0 && idx < pfn.Length - 1
            ? (pfn[..idx], pfn[(idx + 1)..])
            : (pfn, string.Empty);
    }

    private static string BeautifyUwpFallbackName(string packageName, string taskId)
    {
        var clean = packageName;
        foreach (var prefix in new[] { "MicrosoftWindows.", "MicrosoftCorporationII.", "Microsoft." })
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && clean.Length > prefix.Length)
            {
                clean = clean[prefix.Length..];
                break;
            }
        }

        // If opaque hex Store ID (e.g. 6365217CE6EB4 for Defender), prefer readable TaskId if non-empty
        if (IsMostlyHexOrDigits(clean) && !string.IsNullOrWhiteSpace(taskId))
        {
            if (taskId.Equals("microsoftdefender", StringComparison.OrdinalIgnoreCase))
            {
                return "Microsoft Defender";
            }
            clean = taskId;
        }

        clean = SplitPascalCase(clean.Replace('.', ' ').Replace('_', ' '));
        return string.IsNullOrWhiteSpace(clean) ? packageName : clean;
    }

    // -------------------------------------------------------------------------
    // Source 2: 64-bit & 32-bit Registry Hives (Run / RunOnce / Policies)
    // -------------------------------------------------------------------------

    private sealed record RegistryRunSourceSpec(
        RegistryHive Hive,
        RegistryView OpenView,
        string SubKey,
        string DisplaySubKey,
        string? ApprovedSubKey,
        string Scope,
        bool RequiresAdmin,
        bool IsWow6432,
        bool IsRunOnce,
        bool IsPolicyLocked,
        string IdTag);

    private static void EnumerateRegistryStartupApps(List<StartupAppEntry> results, HashSet<string> seenIds)
    {
        var specs = new List<RegistryRunSourceSpec>
        {
            new(RegistryHive.CurrentUser, RegistryView.Registry64, HkcuRunPath, HkcuRunPath, ApprovedRunPath, "User", false, false, false, false, "run"),
            new(RegistryHive.CurrentUser, RegistryView.Registry64, HkcuRunOncePath, HkcuRunOncePath, null, "User (RunOnce)", false, false, true, false, "runonce"),
            new(RegistryHive.CurrentUser, RegistryView.Registry64, HkcuPolicyRunPath, HkcuPolicyRunPath, null, "Policy (User)", false, false, false, true, "policy"),

            new(RegistryHive.LocalMachine, RegistryView.Registry64, HklmRunPath, HklmRunPath, ApprovedRunPath, "Machine", true, false, false, false, "run"),
            new(RegistryHive.LocalMachine, RegistryView.Registry64, HklmRunOncePath, HklmRunOncePath, null, "Machine (RunOnce)", true, false, true, false, "runonce"),
            new(RegistryHive.LocalMachine, RegistryView.Registry64, HklmPolicyRunPath, HklmPolicyRunPath, null, "Policy (Machine)", true, false, false, true, "policy"),
        };

        if (Environment.Is64BitOperatingSystem)
        {
            // On HKCU, open explicit WOW6432Node under Registry64 view so shared HKCU\Software\...\Run is not duplicated.
            specs.Add(new(RegistryHive.CurrentUser, RegistryView.Registry64, HkcuWowRunPath, HkcuWowRunPath, ApprovedRun32Path, "User (32-bit)", false, true, false, false, "run"));
            specs.Add(new(RegistryHive.CurrentUser, RegistryView.Registry64, HkcuWowRunOncePath, HkcuWowRunOncePath, null, "User (32-bit RunOnce)", false, true, true, false, "runonce"));

            // On HKLM, open standard Run/RunOnce/Policies via RegistryView.Registry32 (which maps to WOW6432Node),
            // while StartupApproved\Run32 lives in RegistryView.Registry64.
            specs.Add(new(RegistryHive.LocalMachine, RegistryView.Registry32, HklmRunPath, HklmWowRunPath, ApprovedRun32Path, "Machine (32-bit)", true, true, false, false, "run"));
            specs.Add(new(RegistryHive.LocalMachine, RegistryView.Registry32, HklmRunOncePath, HklmWowRunOncePath, null, "Machine (32-bit RunOnce)", true, true, true, false, "runonce"));
            specs.Add(new(RegistryHive.LocalMachine, RegistryView.Registry32, HklmPolicyRunPath, HklmWowPolicyRunPath, null, "Policy (Machine 32-bit)", true, true, false, true, "policy"));
        }

        foreach (var spec in specs)
        {
            ReadRegistryRunSpec(spec, results, seenIds);
        }
    }

    private static void ReadRegistryRunSpec(
        RegistryRunSourceSpec spec,
        List<StartupAppEntry> target,
        HashSet<string> seenIds)
    {
        try
        {
            using var approvedBase = RegistryKey.OpenBaseKey(spec.Hive, RegistryView.Registry64);
            var approvedMap = spec.ApprovedSubKey is not null
                ? ReadStartupApprovedMap(approvedBase, spec.ApprovedSubKey)
                : null;

            using var keyBase = spec.OpenView == RegistryView.Registry64
                ? approvedBase
                : RegistryKey.OpenBaseKey(spec.Hive, spec.OpenView);

            using var key = keyBase.OpenSubKey(spec.SubKey, writable: false);
            if (key is null) return;

            var hiveTag = spec.Hive == RegistryHive.LocalMachine ? "hklm" : "hkcu";
            var archTag = spec.IsWow6432 ? "wow32" : "64";

            foreach (var rawName in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;

                var id = $"reg:{hiveTag}:{archTag}:{spec.IdTag}:{rawName}";
                if (!seenIds.Add(id)) continue;

                var cmd = key.GetValue(rawName)?.ToString() ?? string.Empty;
                var extractedExe = ExtractExecutablePathFromCommand(cmd);
                var targetFilePath = !string.IsNullOrWhiteSpace(extractedExe) && File.Exists(extractedExe)
                    ? extractedExe
                    : null;

                var (publisher, friendlyName) = ResolvePublisherAndFriendlyName(targetFilePath);
                var displayName = BeautifyRegistryEntryName(rawName, friendlyName);
                var isEnabled = approvedMap is null || !approvedMap.TryGetValue(rawName, out var enabled) || enabled;

                target.Add(new StartupAppEntry(
                    Id: id,
                    Name: displayName,
                    Command: cmd,
                    Scope: spec.Scope,
                    RegistryKeyPath: spec.DisplaySubKey,
                    ShortcutFilePath: null,
                    IsEnabled: isEnabled,
                    RequiresAdmin: spec.RequiresAdmin,
                    SourceType: StartupSourceType.Registry,
                    SourceBadge: StartupSourceType.Registry.ToDisplayLabel(),
                    Publisher: publisher,
                    RawEntryName: rawName,
                    TargetFilePath: targetFilePath,
                    IsWow6432: spec.IsWow6432,
                    IsRunOnce: spec.IsRunOnce,
                    IsPolicyLocked: spec.IsPolicyLocked));
            }
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // Source 3: User & All-Users Startup Folders (IShellLinkW + IPersistFile)
    // -------------------------------------------------------------------------

    private static void EnumerateStartupFolderApps(List<StartupAppEntry> results, HashSet<string> seenIds)
    {
        var folders = new (Environment.SpecialFolder Folder, RegistryHive Hive, string Scope, bool RequiresAdmin, string Tag)[]
        {
            (Environment.SpecialFolder.Startup, RegistryHive.CurrentUser, "Startup Folder", false, "user"),
            (Environment.SpecialFolder.CommonStartup, RegistryHive.LocalMachine, "All Users Startup", true, "machine")
        };

        foreach (var (folder, hive, scope, requiresAdmin, tag) in folders)
        {
            var dir = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                var approvedMap = ReadStartupApprovedMap(baseKey, ApprovedStartupFolderPath);

                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var fileName = Path.GetFileName(file);
                    if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var id = $"folder:{tag}:{fileName}";
                    if (!seenIds.Add(id)) continue;

                    string command = file;
                    string? targetFilePath = null;

                    if (Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        var (lnkTarget, lnkArgs) = ResolveShortcutInfo(file);
                        if (!string.IsNullOrWhiteSpace(lnkTarget))
                        {
                            var expandedTarget = Environment.ExpandEnvironmentVariables(lnkTarget);
                            targetFilePath = File.Exists(expandedTarget) ? expandedTarget : null;
                            command = string.IsNullOrWhiteSpace(lnkArgs)
                                ? $"\"{expandedTarget}\""
                                : $"\"{expandedTarget}\" {lnkArgs}";
                        }
                    }
                    else
                    {
                        targetFilePath = File.Exists(file) ? file : null;
                    }

                    var (publisher, _) = ResolvePublisherAndFriendlyName(targetFilePath);
                    var isEnabled = !approvedMap.TryGetValue(fileName, out var enabled) || enabled;

                    results.Add(new StartupAppEntry(
                        Id: id,
                        Name: Path.GetFileNameWithoutExtension(fileName),
                        Command: command,
                        Scope: scope,
                        RegistryKeyPath: ApprovedStartupFolderPath,
                        ShortcutFilePath: file,
                        IsEnabled: isEnabled,
                        RequiresAdmin: requiresAdmin,
                        SourceType: StartupSourceType.StartupFolder,
                        SourceBadge: StartupSourceType.StartupFolder.ToDisplayLabel(),
                        Publisher: publisher,
                        RawEntryName: fileName,
                        TargetFilePath: targetFilePath));
                }
            }
            catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Source 4: Logon Scheduled Tasks (Schedule.Service COM)
    // -------------------------------------------------------------------------

    private static void EnumerateScheduledTaskStartupApps(List<StartupAppEntry> results, HashSet<string> seenIds)
    {
        dynamic? service = null;
        dynamic? rootFolder = null;
        try
        {
            var schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is null)
            {
                return;
            }

            service = Activator.CreateInstance(schedType);
            if (service is null)
            {
                return;
            }

            service.Connect();
            rootFolder = service.GetFolder("\\");
            WalkScheduledTaskFolder(rootFolder, results, seenIds);
        }
        catch { }
        finally
        {
            ReleaseComObjectSafe(rootFolder);
            ReleaseComObjectSafe(service);
        }
    }

    private static void WalkScheduledTaskFolder(
        dynamic folder,
        List<StartupAppEntry> results,
        HashSet<string> seenIds)
    {
        dynamic? tasks = null;
        dynamic? subFolders = null;

        try
        {
            tasks = folder.GetTasks(1); // TASK_ENUM_HIDDEN
            foreach (dynamic task in tasks)
            {
                try
                {
                    string taskPath = task.Path;
                    if (string.IsNullOrWhiteSpace(taskPath) || IsSystemWindowsTaskPath(taskPath))
                    {
                        continue;
                    }

                    string xml = task.Xml;
                    if (string.IsNullOrWhiteSpace(xml) || !xml.Contains("LogonTrigger", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var id = $"task:{taskPath}";
                    if (!seenIds.Add(id))
                    {
                        continue;
                    }

                    string taskName = (string?)task.Name ?? string.Empty;
                    bool taskEnabled = (bool)task.Enabled;

                    var parsed = TryParseScheduledTaskXml(xml);
                    if (parsed is null)
                    {
                        continue;
                    }

                    var (execCommand, execArgs, logonTriggerEnabled, author, isHighestPrivilege, isSystemPrincipal) = parsed.Value;
                    var isEnabled = taskEnabled && logonTriggerEnabled;
                    var fullCommand = string.IsNullOrWhiteSpace(execArgs)
                        ? execCommand
                        : $"{execCommand} {execArgs}";

                    var extractedExe = ExtractExecutablePathFromCommand(execCommand);
                    var targetFilePath = !string.IsNullOrWhiteSpace(extractedExe) && File.Exists(extractedExe)
                        ? extractedExe
                        : null;

                    var (publisher, friendlyName) = ResolvePublisherAndFriendlyName(targetFilePath);
                    if (string.Equals(publisher, "Unknown Publisher", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(author) &&
                        !author.Contains('\\') &&
                        !author.StartsWith("S-1-5-", StringComparison.OrdinalIgnoreCase) &&
                        !author.Equals("Author", StringComparison.OrdinalIgnoreCase))
                    {
                        publisher = author;
                    }

                    var requiresAdmin = isHighestPrivilege || isSystemPrincipal ||
                                        taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);

                    results.Add(new StartupAppEntry(
                        Id: id,
                        Name: BeautifyScheduledTaskName(taskName, friendlyName),
                        Command: fullCommand,
                        Scope: requiresAdmin ? "Machine / Admin" : "User",
                        RegistryKeyPath: string.Empty,
                        ShortcutFilePath: null,
                        IsEnabled: isEnabled,
                        RequiresAdmin: requiresAdmin,
                        SourceType: StartupSourceType.ScheduledTask,
                        SourceBadge: StartupSourceType.ScheduledTask.ToDisplayLabel(),
                        Publisher: publisher,
                        RawEntryName: taskPath,
                        TargetFilePath: targetFilePath));
                }
                catch { }
                finally
                {
                    ReleaseComObjectSafe(task);
                }
            }

            subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                try
                {
                    string? subPath = sub.Path;
                    if (!IsSystemWindowsTaskPath(subPath))
                    {
                        WalkScheduledTaskFolder(sub, results, seenIds);
                    }
                }
                catch { }
                finally
                {
                    ReleaseComObjectSafe(sub);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseComObjectSafe(tasks);
            ReleaseComObjectSafe(subFolders);
        }
    }

    private static bool IsSystemWindowsTaskPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Command, string? Arguments, bool LogonTriggerEnabled, string? Author, bool IsHighestPrivilege, bool IsSystemPrincipal)?
        TryParseScheduledTaskXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var logonTriggers = doc.Descendants().Where(e => e.Name.LocalName == "LogonTrigger").ToList();
            if (logonTriggers.Count == 0)
            {
                return null;
            }

            string? execCmd = null;
            string? execArgs = null;
            foreach (var exec in doc.Descendants().Where(e => e.Name.LocalName == "Exec"))
            {
                var cmd = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    execCmd = cmd;
                    execArgs = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value?.Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(execCmd))
            {
                return null;
            }

            var triggerEnabled = logonTriggers.Any(t =>
            {
                var enVal = t.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value?.Trim();
                return !string.Equals(enVal, "false", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(enVal, "0", StringComparison.Ordinal);
            });

            var author = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "RegistrationInfo")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Author")?.Value?.Trim();

            var principals = doc.Descendants().Where(e => e.Name.LocalName == "Principal").ToList();
            var isHighest = principals.Any(p =>
                string.Equals(
                    p.Elements().FirstOrDefault(e => e.Name.LocalName == "RunLevel")?.Value?.Trim(),
                    "HighestAvailable",
                    StringComparison.OrdinalIgnoreCase));

            var isSystem = principals.Any(p =>
            {
                var uid = p.Elements().FirstOrDefault(e => e.Name.LocalName == "UserId")?.Value?.Trim();
                return string.Equals(uid, "SYSTEM", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(uid, "S-1-5-18", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(uid, "S-1-5-32-544", StringComparison.OrdinalIgnoreCase);
            });

            return (execCmd, execArgs, triggerEnabled, author, isHighest, isSystem);
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Toggle & Deletion Helpers
    // -------------------------------------------------------------------------

    private static bool SetUwpStartupEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        var pfn = app.PackageFamilyName;
        var taskId = app.UwpTaskId;

        if (string.IsNullOrWhiteSpace(pfn) || string.IsNullOrWhiteSpace(taskId))
        {
            var raw = app.RawEntryName;
            var sep = raw.IndexOf('\\');
            if (sep <= 0 || sep >= raw.Length - 1)
            {
                error = "Invalid UWP startup task identifier.";
                return false;
            }
            pfn = raw[..sep];
            taskId = raw[(sep + 1)..];
        }

        using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var subKeyPath = $@"{SystemAppDataPath}\{pfn}\{taskId}";
        using var taskKey = hkcu.OpenSubKey(subKeyPath, writable: true);
        if (taskKey is null)
        {
            error = "Could not open UWP SystemAppData registry key.";
            return false;
        }

        if (TryReadUwpState(taskKey.GetValue("State"), out var currentState) && currentState is 3 or 4)
        {
            error = "This startup item is managed by Group Policy and cannot be toggled.";
            return false;
        }

        if (enable)
        {
            taskKey.SetValue("State", 2, RegistryValueKind.DWord);
            taskKey.SetValue("UserEnabledStartupOnce", 1, RegistryValueKind.DWord);
        }
        else
        {
            taskKey.SetValue("State", 1, RegistryValueKind.DWord);
            taskKey.SetValue("LastDisabledTime", DateTime.UtcNow.ToFileTime(), RegistryValueKind.QWord);
        }

        if (taskKey.GetValue("StartupId") is string startupId && !string.IsNullOrWhiteSpace(startupId))
        {
            try
            {
                using var approvedKey = hkcu.CreateSubKey(ApprovedStartupIdPath, writable: true);
                if (approvedKey is not null)
                {
                    WriteStartupApprovedPayload(approvedKey, startupId, enable);
                }
            }
            catch { }
        }

        return true;
    }

    private static bool SetRegistryStartupEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        if (app.IsRunOnce)
        {
            error = "RunOnce entries execute once on next sign-in and cannot be toggled via Windows StartupApproved. Use Delete if you want to remove it.";
            return false;
        }

        var isMachine = IsMachineScope(app);
        var approvedSubKey = app.IsWow6432 ? ApprovedRun32Path : ApprovedRunPath;
        var valueName = !string.IsNullOrEmpty(app.RawEntryName) ? app.RawEntryName : app.Name;

        using var baseKey = RegistryKey.OpenBaseKey(
            isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            RegistryView.Registry64);

        using var key = baseKey.CreateSubKey(approvedSubKey, writable: true);
        if (key is null)
        {
            error = "Could not open StartupApproved registry key.";
            return false;
        }

        WriteStartupApprovedPayload(key, valueName, enable);
        return true;
    }

    private static bool SetStartupFolderEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        var isMachine = IsMachineScope(app);
        var valueName = !string.IsNullOrEmpty(app.RawEntryName)
            ? app.RawEntryName
            : (!string.IsNullOrWhiteSpace(app.ShortcutFilePath) ? Path.GetFileName(app.ShortcutFilePath) : app.Name);

        using var baseKey = RegistryKey.OpenBaseKey(
            isMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            RegistryView.Registry64);

        using var key = baseKey.CreateSubKey(ApprovedStartupFolderPath, writable: true);
        if (key is null)
        {
            error = "Could not open StartupApproved\\StartupFolder registry key.";
            return false;
        }

        WriteStartupApprovedPayload(key, valueName, enable);
        return true;
    }

    private static bool SetScheduledTaskStartupEnabled(StartupAppEntry app, bool enable, out string error)
    {
        error = string.Empty;
        var taskPath = !string.IsNullOrEmpty(app.RawEntryName) ? app.RawEntryName : app.Name;

        dynamic? service = null;
        dynamic? rootFolder = null;
        dynamic? task = null;
        var comAccessDenied = false;

        try
        {
            var schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is not null)
            {
                service = Activator.CreateInstance(schedType);
                if (service is not null)
                {
                    service.Connect();
                    rootFolder = service.GetFolder("\\");
                    task = rootFolder.GetTask(taskPath);
                    if (task is not null)
                    {
                        task.Enabled = enable;
                        if (enable)
                        {
                            // Also re-enable any disabled Logon (9) or Boot (8) triggers so the task truly starts at logon again
                            try
                            {
                                dynamic def = task.Definition;
                                dynamic triggers = def.Triggers;
                                int trigCount = (int)triggers.Count;
                                var modified = false;
                                for (var t = 1; t <= trigCount; t++)
                                {
                                    dynamic trig = triggers[t];
                                    int trigType = (int)trig.Type;
                                    if ((trigType == 9 || trigType == 8) && !(bool)trig.Enabled)
                                    {
                                        trig.Enabled = true;
                                        modified = true;
                                    }
                                }
                                if (modified)
                                {
                                    // TASK_UPDATE = 4
                                    rootFolder.RegisterTaskDefinition(taskPath, def, 4, null, null, 0, null);
                                }
                            }
                            catch
                            {
                                // Non-fatal if trigger update requires elevated principal
                            }
                        }
                        return true;
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            comAccessDenied = true;
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) // E_ACCESSDENIED
        {
            comAccessDenied = true;
        }
        catch { }
        finally
        {
            ReleaseComObjectSafe(task);
            ReleaseComObjectSafe(rootFolder);
            ReleaseComObjectSafe(service);
        }

        if (comAccessDenied)
        {
            error = "Administrator privileges are required to toggle this scheduled task.";
            return false;
        }

        var flag = enable ? "/ENABLE" : "/DISABLE";
        var (exitCode, _, errText) = RunProcessCapture("schtasks.exe", ["/Change", "/TN", taskPath, flag], timeoutMs: 8000);
        if (exitCode == 0)
        {
            return true;
        }

        error = string.IsNullOrWhiteSpace(errText)
            ? $"schtasks.exe failed with exit code {exitCode}."
            : errText.Trim();
        return false;
    }

    private static bool DeleteScheduledTask(string taskPath, out string error)
    {
        error = string.Empty;
        dynamic? service = null;
        dynamic? targetFolder = null;
        var comAccessDenied = false;

        try
        {
            var schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is not null)
            {
                service = Activator.CreateInstance(schedType);
                if (service is not null)
                {
                    service.Connect();
                    var trimmed = taskPath.TrimStart('\\');
                    var lastSlash = trimmed.LastIndexOf('\\');
                    var folderPath = lastSlash > 0 ? "\\" + trimmed[..lastSlash] : "\\";
                    var leafName = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;

                    targetFolder = service.GetFolder(folderPath);
                    targetFolder.DeleteTask(leafName, 0);
                    return true;
                }
            }
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (COMException ex) when ((uint)ex.HResult is 0x80070002 or 0x80070003)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            comAccessDenied = true;
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005)
        {
            comAccessDenied = true;
        }
        catch { }
        finally
        {
            ReleaseComObjectSafe(targetFolder);
            ReleaseComObjectSafe(service);
        }

        if (comAccessDenied)
        {
            error = "Administrator privileges are required to delete this scheduled task.";
            return false;
        }

        var (exitCode, _, errText) = RunProcessCapture("schtasks.exe", ["/Delete", "/TN", taskPath, "/F"], timeoutMs: 8000);
        if (exitCode == 0)
        {
            return true;
        }

        error = string.IsNullOrWhiteSpace(errText)
            ? $"schtasks.exe failed with exit code {exitCode}."
            : errText.Trim();
        return false;
    }

    private static bool IsMachineScope(StartupAppEntry app) =>
        app.RequiresAdmin ||
        app.Scope.StartsWith("Machine", StringComparison.OrdinalIgnoreCase) ||
        app.Scope.Contains("All Users", StringComparison.OrdinalIgnoreCase);

    private static void WriteStartupApprovedPayload(RegistryKey approvedKey, string valueName, bool enable)
    {
        // Windows StartupApproved binary format (12 bytes):
        // Byte 0: 0x02 = Enabled, 0x03 = Disabled
        // Bytes 4..11: 64-bit little-endian FILETIME when disabled (0 when enabled)
        var data = new byte[12];
        data[0] = enable ? (byte)0x02 : (byte)0x03;
        if (!enable)
        {
            var fileTime = DateTime.UtcNow.ToFileTime();
            BitConverter.TryWriteBytes(data.AsSpan(4, 8), fileTime);
        }
        approvedKey.SetValue(valueName, data, RegistryValueKind.Binary);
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

    // -------------------------------------------------------------------------
    // Native Shell Link (IShellLinkW + IPersistFile), Extraction & Metadata
    // -------------------------------------------------------------------------

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    private static unsafe (string? TargetPath, string? Arguments) ResolveShortcutInfo(string lnkPath)
    {
        object? comObj = null;
        try
        {
            var shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink, throwOnError: false);
            if (shellLinkType is null) return (null, null);

            comObj = Activator.CreateInstance(shellLinkType);
            if (comObj is not IShellLinkW link || comObj is not IPersistFile persist)
            {
                return (null, null);
            }

            if (persist.Load(lnkPath, 0) != 0) // STGM_READ = 0
            {
                return (null, null);
            }

            const int bufLen = 1024;
            char* buf = stackalloc char[bufLen];

            string? targetPath = null;
            buf[0] = '\0';
            if (link.GetPath((nint)buf, bufLen, nint.Zero, 0) == 0 && buf[0] != '\0')
            {
                buf[bufLen - 1] = '\0';
                targetPath = new string(buf).Trim();
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                buf[0] = '\0';
                if (link.GetPath((nint)buf, bufLen, nint.Zero, 4 /* SLGP_RAWPATH */) == 0 && buf[0] != '\0')
                {
                    buf[bufLen - 1] = '\0';
                    targetPath = new string(buf).Trim();
                }
            }

            string? args = null;
            buf[0] = '\0';
            if (link.GetArguments((nint)buf, bufLen) == 0 && buf[0] != '\0')
            {
                buf[bufLen - 1] = '\0';
                args = new string(buf).Trim();
            }

            return (string.IsNullOrWhiteSpace(targetPath) ? null : targetPath,
                    string.IsNullOrWhiteSpace(args) ? null : args);
        }
        catch
        {
            return (null, null);
        }
        finally
        {
            ReleaseComObjectSafe(comObj);
        }
    }

    private static bool TryCreateShortcut(string lnkPath, string targetPath, string? arguments, out string error)
    {
        error = string.Empty;
        object? comObj = null;
        try
        {
            var shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink, throwOnError: false);
            if (shellLinkType is null)
            {
                error = "Windows ShellLink COM class is unavailable.";
                return false;
            }

            comObj = Activator.CreateInstance(shellLinkType);
            if (comObj is not IShellLinkW link || comObj is not IPersistFile persist)
            {
                error = "Could not initialize Windows ShellLink COM interface.";
                return false;
            }

            link.SetPath(targetPath);
            if (!string.IsNullOrWhiteSpace(arguments))
            {
                link.SetArguments(arguments);
            }

            var workDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(workDir))
            {
                link.SetWorkingDirectory(workDir);
            }

            link.SetIconLocation(targetPath, 0);

            var hr = persist.Save(lnkPath, fRemember: true);
            if (hr != 0)
            {
                error = $"Could not save startup shortcut (HRESULT 0x{hr:X8}).";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            ReleaseComObjectSafe(comObj);
        }
    }

    private static string? ExtractUnquotedExecutableToken(string command)
    {
        foreach (var ext in ExecutableExtensions)
        {
            var start = 0;
            string? firstMatch = null;
            while (start < command.Length)
            {
                var idx = command.IndexOf(ext, start, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;

                var endIdx = idx + ext.Length;
                var isBoundary = endIdx == command.Length || command[endIdx] is ' ' or '\t';
                if (isBoundary)
                {
                    var candidate = command[..endIdx].Trim();
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                    firstMatch ??= candidate;
                }

                start = endIdx;
            }

            if (firstMatch is not null)
            {
                return firstMatch;
            }
        }

        return null;
    }

    private static string? ResolveBareExecutableOnPath(string fileName)
    {
        if (fileName.IndexOfAny(['\\', '/']) >= 0)
        {
            return null;
        }

        var searchDirs = new List<string>
        {
            Environment.SystemDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        };

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }

        foreach (var dir in searchDirs)
        {
            try
            {
                var full = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(full))
                {
                    return Path.GetFullPath(full);
                }
            }
            catch { }
        }

        return null;
    }

    private static void SaveStartupDeleteUndoBackup(StartupAppEntry app)
    {
        try
        {
            var undoDir = TweakUndoSnapshotService.GetUndoDirectory();
            var safeName = string.Concat((app.Name ?? "startup").Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var backupPath = Path.Combine(undoDir, $"startup_deleted_{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            var json = JsonSerializer.Serialize(app, BackupManifest.JsonOptions);
            File.WriteAllText(backupPath, json, Encoding.UTF8);

            if (app.SourceType == StartupSourceType.StartupFolder &&
                !string.IsNullOrWhiteSpace(app.ShortcutFilePath) &&
                File.Exists(app.ShortcutFilePath))
            {
                File.Copy(app.ShortcutFilePath, backupPath + ".lnk.bak", overwrite: true);
            }
        }
        catch
        {
            // Best-effort undo backup
        }
    }

    public static bool VerifyAuthenticodeSignature(string filePath, out string? verifiedPublisher)
    {
        verifiedPublisher = null;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        // 1. Direct embedded PE Authenticode signature verification (third-party apps & signed installers)
        if (VerifyFileWithWinTrust(filePath))
        {
            verifiedPublisher = TryExtractAuthenticodePublisher(filePath);
            if (!string.IsNullOrWhiteSpace(verifiedPublisher))
            {
                return true;
            }
        }

        // 2. Windows Catalog signature verification (inbox Windows 10/11 binaries like SecurityHealthSystray, notepad, explorer)
        if (TryVerifyViaWindowsCatalog(filePath, out var catalogSigner))
        {
            verifiedPublisher = catalogSigner;
            return !string.IsNullOrWhiteSpace(verifiedPublisher);
        }

        return false;
    }

    private static bool VerifyFileWithWinTrust(string filePath)
    {
        var filePtr = nint.Zero;
        var fileInfoPtr = nint.Zero;
        try
        {
            filePtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePtr,
                hFile = nint.Zero,
                pgKnownSubject = nint.Zero
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE (fast & offline-safe)
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 0,          // WTD_STATEACTION_IGNORE
                dwProvFlags = 0x00001000    // WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            var action = WinTrustActionGenericVerifyV2;
            return WinVerifyTrust(nint.Zero, ref action, ref data) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fileInfoPtr != nint.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePtr != nint.Zero) Marshal.FreeCoTaskMem(filePtr);
        }
    }

    private static bool TryVerifyViaWindowsCatalog(string filePath, out string? catalogPublisher)
    {
        catalogPublisher = null;
        nint hCatAdmin = nint.Zero;
        nint hCatInfo = nint.Zero;
        try
        {
            // Try SHA-256 catalog context first (modern Windows 10/11), fall back to SHA-1
            if (!CryptCATAdminAcquireContext2(out hCatAdmin, nint.Zero, "SHA256", nint.Zero, 0))
            {
                if (!CryptCATAdminAcquireContext(out hCatAdmin, nint.Zero, 0))
                {
                    return false;
                }
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var handle = fs.SafeFileHandle.DangerousGetHandle();

            uint hashSize = 0;
            CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, handle, ref hashSize, null, 0);
            if (hashSize == 0)
            {
                return false;
            }

            var hashBytes = new byte[hashSize];
            if (!CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, handle, ref hashSize, hashBytes, 0))
            {
                return false;
            }

            hCatInfo = CryptCATAdminEnumCatalogFromHash(hCatAdmin, hashBytes, hashSize, 0, nint.Zero);
            if (hCatInfo == nint.Zero)
            {
                return false;
            }

            var catInfo = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>() };
            if (!CryptCATCatalogInfoFromContext(hCatInfo, ref catInfo, 0) ||
                string.IsNullOrWhiteSpace(catInfo.wszCatalogFile))
            {
                return false;
            }

            // Verify the catalog file itself with WinVerifyTrust before trusting its publisher
            if (!VerifyFileWithWinTrust(catInfo.wszCatalogFile))
            {
                return false;
            }

            catalogPublisher = TryExtractAuthenticodePublisher(catInfo.wszCatalogFile);
            return !string.IsNullOrWhiteSpace(catalogPublisher);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hCatInfo != nint.Zero && hCatAdmin != nint.Zero)
            {
                try { CryptCATAdminReleaseCatalogContext(hCatAdmin, hCatInfo, 0); } catch { }
            }
            if (hCatAdmin != nint.Zero)
            {
                try { CryptCATAdminReleaseContext(hCatAdmin, 0); } catch { }
            }
        }
    }

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string wszCatalogFile;
    }

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(
        out nint phCatAdmin,
        nint pgSubsystem,
        string pwszHashAlgorithm,
        nint pStrongHashPolicy,
        uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext(out nint phCatAdmin, nint pgSubsystem, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(
        nint hCatAdmin,
        nint hFile,
        ref uint pcbHash,
        [Out] byte[]? pbHash,
        uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern nint CryptCATAdminEnumCatalogFromHash(
        nint hCatAdmin,
        [In] byte[] pbHash,
        uint cbHash,
        uint dwFlags,
        nint phPrevCatInfo);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(
        nint hCatInfo,
        ref CATALOG_INFO psCatInfo,
        uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(nint hCatAdmin, nint hCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(nint hCatAdmin, uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public nint pcwszFilePath;
        public nint hFile;
        public nint pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public nint pPolicyCallbackData;
        public nint pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public nint pFile;
        public uint dwStateAction;
        public nint hWVTStateData;
        public nint pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public nint pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(nint hwnd, [In] ref Guid pgActionID, [In] ref WINTRUST_DATA pWVTData);

    private static string? TryExtractAuthenticodePublisher(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Authenticode PE signature extraction has no X509CertificateLoader equivalent in .NET 9
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            return ParsePublisherFromSubject(cert.Subject);
        }
        catch
        {
            return null;
        }
    }

    private static string? ParsePublisherFromSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        try
        {
            var dn = new X500DistinguishedName(subject);
            var formatted = dn.Format(multiLine: true);
            string? org = null;
            string? cn = null;

            foreach (var rawLine in formatted.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("O=", StringComparison.OrdinalIgnoreCase))
                {
                    org ??= line[2..].Trim().Trim('"');
                }
                else if (line.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                {
                    cn ??= line[3..].Trim().Trim('"');
                }
            }

            if (!string.IsNullOrWhiteSpace(org) && !org.Equals("Private Organization", StringComparison.OrdinalIgnoreCase))
            {
                return org;
            }
            if (!string.IsNullOrWhiteSpace(cn))
            {
                return cn;
            }
        }
        catch { }

        return null;
    }

    private static string? CleanMetadataString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().Trim('\0');
        if (trimmed.Length == 0) return null;

        if (trimmed.StartsWith("TODO:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("<Company name>", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
            trimmed == "-")
        {
            return null;
        }

        return trimmed;
    }

    private static string BeautifyRegistryEntryName(string rawName, string? friendlyName)
    {
        var trimmed = rawName.Trim();
        if (!string.IsNullOrWhiteSpace(friendlyName) &&
            !GenericExecutableNames.Contains(friendlyName) &&
            LooksOpaqueOrGeneratedName(trimmed))
        {
            return friendlyName;
        }

        return string.IsNullOrWhiteSpace(trimmed) ? rawName : trimmed;
    }

    private static string BeautifyScheduledTaskName(string taskName, string? friendlyName)
    {
        var cleaned = TrailingGuidRegex().Replace(taskName.Trim(), string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(friendlyName) &&
            !GenericExecutableNames.Contains(friendlyName) &&
            (LooksOpaqueOrGeneratedName(cleaned) || cleaned != taskName.Trim()))
        {
            return friendlyName;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? taskName : cleaned;
    }

    private static bool LooksOpaqueOrGeneratedName(string name)
    {
        if (name.Length == 0) return true;
        if (name.StartsWith('{') && name.EndsWith('}')) return true;
        if (OpaqueHexSuffixRegex().IsMatch(name)) return true;
        if (VersionSuffixRegex().IsMatch(name)) return true;
        if (ReverseDnsRegex().IsMatch(name)) return true;
        return false;
    }

    private static bool IsMostlyHexOrDigits(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var hexCount = 0;
        foreach (var ch in text)
        {
            if (Uri.IsHexDigit(ch)) hexCount++;
        }
        return hexCount == text.Length && text.Length >= 8;
    }

    private static string SplitPascalCase(string input) =>
        PascalCaseBoundaryRegex().Replace(input.Trim(), " ").Trim();

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch { }
        }
    }

    [GeneratedRegex(@"(\{[0-9a-fA-F\-]{32,36}\})$")]
    private static partial Regex TrailingGuidRegex();

    [GeneratedRegex(@"[_\-][0-9a-fA-F]{8,}$")]
    private static partial Regex OpaqueHexSuffixRegex();

    [GeneratedRegex(@"\d+\.\d+\.\d+\.\d+")]
    private static partial Regex VersionSuffixRegex();

    [GeneratedRegex(@"^(com|org|net|io)\.[a-z0-9_.\-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ReverseDnsRegex();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex PascalCaseBoundaryRegex();

    // =========================================================================
    // 3. PRO WINDOWS PERFORMANCE BOOSTERS
    // =========================================================================

    private static readonly RegistryValueSpec[] PerformanceUndoSpecs =
    [
        new("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode"),
        new("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category"),
        new("HKLM", @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff"),
        new("HKCU", @"Control Panel\Desktop", "MenuShowDelay"),
        new("HKCU", @"Control Panel\Desktop", "WaitToKillAppTimeout"),
        new("HKCU", @"Control Panel\Desktop", "HungAppTimeout")
    ];

    public static async Task<IReadOnlyList<PerformanceTweakResult>> ApplyPerformanceTweaksAsync(
        IEnumerable<string> tweakIds,
        IProgress<PerformanceTweakResult>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var idList = tweakIds.ToList();
        return await Task.Run(() =>
        {
            // Capture real pre-tweak registry values before modifying anything so Revert restores exact prior state
            var undoPath = TweakUndoSnapshotService.CaptureAndSave("SystemSpeed_Performance", PerformanceUndoSpecs);
            if (!string.IsNullOrWhiteSpace(undoPath))
            {
                LiveTerminalBus.Info($"Saved pre-tweak registry undo snapshot to '{undoPath}'.");
            }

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
                // Always restore Balanced Power Plan, NTFS system-managed last-access, and mouse precision
                TryRun("powercfg.exe", ["/setactive", "381b4222-f694-41f0-9685-ff5bb260df2e"]);
                TryRun("fsutil.exe", ["behavior", "set", "disablelastaccess", "2"]);
                ProWindowsSetupService.SetRawMouseInput(disableAcceleration: false);

                var snapshot = TweakUndoSnapshotService.TryLoadLatest("SystemSpeed_Performance");
                if (snapshot is not null)
                {
                    var (restored, failed) = TweakUndoSnapshotService.RestoreSnapshot(snapshot);
                    return new PerformanceTweakResult("restore", "Restore Performance Defaults", failed == 0,
                        $"Restored your exact pre-tweak registry snapshot ({restored} value(s)), Balanced Power Plan, NTFS Last-Access (System Managed), and mouse precision.");
                }

                // Fallback when no prior snapshot exists: revert ALL performance tweak keys to Windows defaults
                SetRegDwordSafe(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1);
                SetRegDwordSafe(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
                SetRegDwordSafe(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 0);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 20);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", 2);
                SetRegDwordSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", 2);
                SetRegStringSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "Medium");
                SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "400");
                SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "WaitToKillAppTimeout", "5000");
                SetRegStringSafe(Registry.CurrentUser, @"Control Panel\Desktop", "HungAppTimeout", "5000");

                return new PerformanceTweakResult("restore", "Restore Performance Defaults", true,
                    "Reverted power plan to Balanced, NTFS Last-Access, HAGS, Game Mode, MMCSS & Tasks\\Games, Power Throttling, menu/shutdown timeouts, and mouse precision.");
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

                case "show-all-tray-icons":
                {
                    var detail = ProWindowsSetupService.SetAlwaysShowAllTrayIcons(enable: true);
                    return new PerformanceTweakResult(tweakId, "Always Show All System Tray Icons", true, detail);
                }

                case "raw-mouse":
                    ProWindowsSetupService.SetRawMouseInput(disableAcceleration: true);
                    return new PerformanceTweakResult(tweakId, "Disable Mouse Acceleration (1:1 Raw)", true, "Disabled Enhance Pointer Precision live via SPI_SETMOUSE (active immediately!).");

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
        var (exitCode, stdOut, _) = RunProcessCapture(exe, args, timeoutMs: 15_000);
        return exitCode == -1 && string.IsNullOrEmpty(stdOut) ? null : stdOut;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(
        string exe,
        IReadOnlyList<string> args,
        int timeoutMs = 15_000)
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
        if (p is null) return (-1, string.Empty, "Failed to start process.");

        // Drain stdout and stderr concurrently to avoid pipe-buffer deadlock
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, $"Timed out after {timeoutMs}ms.");
        }

        Task.WaitAll([outTask, errTask], millisecondsTimeout: 2000);
        var outText = outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty;
        var errText = errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty;
        return (p.ExitCode, outText, errText);
    }

    private static string? ExtractGuid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = GuidRegex().Match(text);
        return match.Success ? match.Value : null;
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    private static (long Count, long Bytes) QueryRecycleBinSize()
    {
        if (!OperatingSystem.IsWindows()) return (0, 0);
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBin(null, ref info) == 0 ? (info.i64NumItems, info.i64Size) : (0, 0);
    }

    // =========================================================================
    // P/Invoke & COM Interop Declarations
    // =========================================================================

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(nint hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(
        string pszSource,
        [Out] char[] pszOutBuf,
        int cchOutBuf,
        nint ppvReserved);

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath(nint pszFile, int cch, nint pfd, uint fFlags);
        [PreserveSig] int GetIDList(out nint ppidl);
        [PreserveSig] int SetIDList(nint pidl);
        [PreserveSig] int GetDescription(nint pszName, int cch);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory(nint pszDir, int cch);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments(nint pszArgs, int cch);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out short pwHotkey);
        [PreserveSig] int SetHotkey(short wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation(nint pszIconPath, int cch, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(nint hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        [PreserveSig] int Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig] int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig] int GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
