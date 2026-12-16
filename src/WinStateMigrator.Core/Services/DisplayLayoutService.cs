using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Native x64 Windows 11 Multi-Monitor Desktop Icon &amp; Open App Window Layout Manager.
/// Captures &amp; restores desktop icon coordinates via cross-process SysListView32 IPC,
/// arranges icons neatly onto a chosen target monitor for 1/2/3+ monitor setups,
/// restores open app window placements across monitors, and matches monitor topologies automatically.
/// </summary>
public static class DisplayLayoutService
{
    public static string GetProfilesFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "display_layouts.json");
    }

    public static List<DisplayLayoutProfile> LoadProfiles(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<DisplayLayoutProfile>>(json, BackupManifest.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void SaveProfiles(IReadOnlyList<DisplayLayoutProfile> profiles, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(profiles, BackupManifest.JsonOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public static string GetFolderUndoFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "desktop_folder_undo.json");
    }

    public static string GetSettingsFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "display_layout_settings.json");
    }

    public static DisplayLayoutSettings LoadSettings(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetSettingsFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new DisplayLayoutSettings([], false, [], false);
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DisplayLayoutSettings>(json, BackupManifest.JsonOptions)
                   ?? new DisplayLayoutSettings([], false, [], false);
        }
        catch
        {
            return new DisplayLayoutSettings([], false, [], false);
        }
    }

    public static void SaveSettings(DisplayLayoutSettings settings, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetSettingsFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public const string DisplayLayoutTaskName = "WinStateMigrator_DisplayLayout";
    private const string StartupRunValueName = "WinStateMigratorDisplayLayout";
    private const string StartupRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsStartupAutoApplyEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var sysTaskPath = Path.Combine(Environment.SystemDirectory, "Tasks", DisplayLayoutTaskName);
            if (File.Exists(sysTaskPath)) return true;

            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is not null)
            {
                dynamic? service = Activator.CreateInstance(schedulerType);
                if (service is not null)
                {
                    service.Connect();
                    dynamic root = service.GetFolder("\\");
                    dynamic task = root.GetTask(DisplayLayoutTaskName);
                    if (task is not null && (bool)task.Enabled) return true;
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunSubKey, writable: false);
            var val = key?.GetValue(StartupRunValueName)?.ToString();
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    public static bool SetStartupAutoApplyEnabled(bool enable, string? exePath = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (enable)
        {
            var path = string.IsNullOrWhiteSpace(exePath) ? Environment.ProcessPath : exePath;
            if (string.IsNullOrWhiteSpace(path)) return false;
            var cmdLine = $"\"{path}\" --apply-display-layout";

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Create");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(DisplayLayoutTaskName);
                psi.ArgumentList.Add("/TR");
                psi.ArgumentList.Add(cmdLine);
                psi.ArgumentList.Add("/SC");
                psi.ArgumentList.Add("ONLOGON");
                psi.ArgumentList.Add("/RL");
                psi.ArgumentList.Add("HIGHEST");
                psi.ArgumentList.Add("/F");

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is not null)
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    proc.WaitForExit(5000);
                    Task.WaitAll([outTask, errTask], 1000);
                    if (proc.ExitCode == 0)
                    {
                        try
                        {
                            using var cleanKey = Registry.CurrentUser.OpenSubKey(StartupRunSubKey, writable: true);
                            cleanKey?.DeleteValue(StartupRunValueName, throwOnMissingValue: false);
                        }
                        catch { }
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(StartupRunSubKey, writable: true);
                if (key is null) return false;
                key.SetValue(StartupRunValueName, cmdLine, RegistryValueKind.String);
                return true;
            }
            catch { return false; }
        }
        else
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(DisplayLayoutTaskName);
                psi.ArgumentList.Add("/F");
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is not null)
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    proc.WaitForExit(4000);
                    Task.WaitAll([outTask, errTask], 1000);
                }
            }
            catch { }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(StartupRunSubKey, writable: true);
                key?.DeleteValue(StartupRunValueName, throwOnMissingValue: false);
                return true;
            }
            catch { return false; }
        }
    }

    public static bool IsTaskbarAutoHidden()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        var state = SHAppBarMessage(ABM_GETSTATE, ref abd);
        return ((uint)state & ABS_AUTOHIDE) != 0;
    }

    public static bool ApplyDesktopIconSize(DesktopIconSizePreset preset)
    {
        if (!OperatingSystem.IsWindows() || preset == DesktopIconSizePreset.KeepCurrent)
        {
            return true;
        }

        var defView = FindDesktopDefViewHandle();
        if (defView == nint.Zero)
        {
            return false;
        }

        nint cmd = preset switch
        {
            DesktopIconSizePreset.Large => 0x704D,
            DesktopIconSizePreset.Medium => 0x704E,
            DesktopIconSizePreset.Small => 0x704F,
            _ => nint.Zero
        };

        if (cmd == nint.Zero) return false;
        SendMessageW(defView, WM_COMMAND, cmd, nint.Zero);
        Thread.Sleep(150); // Allow SysListView32 to update its item spacing metrics
        return true;
    }

    /// <summary>
    /// Computes icon positions on the target monitor, using full monitor height when the Windows taskbar
    /// is auto-hidden and filling cleanly all the way down to the bottom edge.
    /// </summary>
    public static List<(int IconIndex, int ScreenX, int ScreenY)> ComputeArrangedIconGrid(
        IReadOnlyList<int> orderedIndices,
        IReadOnlyList<int> categoryOrderPerIcon,
        DisplayMonitorInfo targetMon,
        int dx,
        int dy,
        bool taskbarAutoHidden,
        bool newColumnPerCategory)
    {
        var usableLeft = taskbarAutoHidden ? targetMon.Left : targetMon.WorkLeft;
        var usableTop = taskbarAutoHidden ? targetMon.Top : targetMon.WorkTop;
        var usableBottom = taskbarAutoHidden
            ? targetMon.Top + targetMon.Height
            : targetMon.WorkTop + targetMon.WorkHeight;

        var startX = usableLeft + 16;
        var startY = usableTop + 12;
        // Allow icons to fill all the way down to the bottom edge (leave only a small 10px margin)
        var maxY = usableBottom - Math.Max(48, (int)(dy * 0.82)) - 10;

        var colX = startX;
        var curY = startY;
        var lastCategory = -1;
        var output = new List<(int, int, int)>(orderedIndices.Count);

        for (var k = 0; k < orderedIndices.Count; k++)
        {
            var idx = orderedIndices[k];
            var cat = k < categoryOrderPerIcon.Count ? categoryOrderPerIcon[k] : 0;

            if (newColumnPerCategory && lastCategory != -1 && cat != lastCategory && curY > startY)
            {
                curY = startY;
                colX += dx;
            }

            output.Add((idx, colX, curY));
            lastCategory = cat;

            curY += dy;
            if (curY > maxY)
            {
                curY = startY;
                colX += dx;
            }
        }

        return output;
    }

    public static bool AreDesktopIconsCurrentlyGrouped()
    {
        try
        {
            var undoPath = GetFolderUndoFilePath();
            if (!File.Exists(undoPath))
            {
                return false;
            }

            var records = JsonSerializer.Deserialize<List<DesktopFolderGroupRecord>>(File.ReadAllText(undoPath), BackupManifest.JsonOptions);
            return records is { Count: > 0 } && records.Any(r => File.Exists(r.MovedFullPath));
        }
        catch
        {
            return false;
        }
    }

    public static DesktopFolderGroupSummary GroupDesktopIconsIntoCategoryFolders()
    {
        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(userDesktop) || !Directory.Exists(userDesktop))
        {
            return new DesktopFolderGroupSummary(0, 0, "User Desktop directory not found.");
        }

        var fileIndex = DesktopIconClassifier.BuildDesktopFileIndex();
        var learnedCache = DesktopIconClassifier.LoadLearnedCategories();
        var ludusaviTitles = DesktopIconClassifier.LoadCachedLudusaviGameTitles();
        var movedRecords = new List<DesktopFolderGroupRecord>();
        var createdFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Load any existing undo records so repeated runs preserve full undo history
        var undoPath = GetFolderUndoFilePath();
        if (File.Exists(undoPath))
        {
            try
            {
                var prev = JsonSerializer.Deserialize<List<DesktopFolderGroupRecord>>(File.ReadAllText(undoPath), BackupManifest.JsonOptions);
                if (prev is not null) movedRecords.AddRange(prev);
            }
            catch { }
        }

        var movedCount = 0;
        foreach (var file in Directory.EnumerateFiles(userDesktop))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(fileName);
            var cls = DesktopIconClassifier.Classify(stem, fileIndex, learnedCache, ludusaviTitles);
            if (cls.CategoryOrder == 1) // Never move System items
            {
                continue;
            }

            var targetFolder = Path.Combine(userDesktop, cls.FolderName);
            if (!Directory.Exists(targetFolder))
            {
                Directory.CreateDirectory(targetFolder);
                createdFolders.Add(targetFolder);
            }

            var destPath = Path.Combine(targetFolder, fileName);
            if (File.Exists(destPath))
            {
                continue;
            }

            try
            {
                File.Move(file, destPath);
                movedRecords.Add(new DesktopFolderGroupRecord(file, destPath, cls.FolderName));
                movedCount++;
            }
            catch { }
        }

        var dir = Path.GetDirectoryName(undoPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(undoPath, JsonSerializer.Serialize(movedRecords, BackupManifest.JsonOptions), Encoding.UTF8);

        NotifyDesktopFolderChanged(userDesktop);

        var msg = $"Organized {movedCount} desktop shortcut(s)/file(s) into {createdFolders.Count} category folder(s). Click 'Ungroup Folders' anytime to undo.";
        Win11DebloatService.AppendPersistentLog("Desktop Folder Grouping", [msg]);
        return new DesktopFolderGroupSummary(movedCount, createdFolders.Count, msg);
    }

    public static DesktopFolderGroupSummary UngroupDesktopCategoryFolders()
    {
        var undoPath = GetFolderUndoFilePath();
        if (!File.Exists(undoPath))
        {
            return new DesktopFolderGroupSummary(0, 0, "No grouped desktop folders found to ungroup.");
        }

        var records = JsonSerializer.Deserialize<List<DesktopFolderGroupRecord>>(File.ReadAllText(undoPath), BackupManifest.JsonOptions) ?? [];
        var restored = 0;
        var touchedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in records)
        {
            if (File.Exists(rec.MovedFullPath) && !File.Exists(rec.OriginalFullPath))
            {
                try
                {
                    var parent = Path.GetDirectoryName(rec.MovedFullPath);
                    if (!string.IsNullOrEmpty(parent)) touchedFolders.Add(parent);
                    File.Move(rec.MovedFullPath, rec.OriginalFullPath);
                    restored++;
                }
                catch { }
            }
        }

        var removedFolders = 0;
        foreach (var folder in touchedFolders)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder, recursive: false);
                    removedFolders++;
                }
            }
            catch { }
        }

        try { File.Delete(undoPath); } catch { }
        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(userDesktop))
        {
            NotifyDesktopFolderChanged(userDesktop);
        }
        var msg = $"Restored {restored} shortcut(s)/file(s) back to the main Desktop and removed {removedFolders} empty category folder(s).";
        Win11DebloatService.AppendPersistentLog("Desktop Folder Ungroup", [msg]);
        return new DesktopFolderGroupSummary(restored, removedFolders, msg);
    }

    // =========================================================================
    // 1. MONITOR TOPOLOGY DETECTION & 3-TIER PROFILE MATCHING
    // =========================================================================

    public static IReadOnlyList<DisplayMonitorInfo> GetConnectedMonitors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var rawList = new List<(string Device, bool Primary, RECT Mon, RECT Work)>();
        EnumDisplayMonitors(nint.Zero, nint.Zero, (nint hMon, nint _, ref RECT _, nint _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref info))
            {
                rawList.Add((
                    info.szDevice.TrimEnd('\0'),
                    (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    info.rcMonitor,
                    info.rcWork));
            }
            return true;
        }, nint.Zero);

        var sorted = rawList
            .OrderBy(m => m.Mon.Left)
            .ThenBy(m => m.Mon.Top)
            .ThenByDescending(m => m.Mon.Right - m.Mon.Left)
            .ToList();

        var output = new List<DisplayMonitorInfo>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var m = sorted[i];
            output.Add(new DisplayMonitorInfo(
                Index: i + 1,
                DeviceName: m.Device,
                IsPrimary: m.Primary,
                Left: m.Mon.Left,
                Top: m.Mon.Top,
                Width: m.Mon.Right - m.Mon.Left,
                Height: m.Mon.Bottom - m.Mon.Top,
                WorkLeft: m.Work.Left,
                WorkTop: m.Work.Top,
                WorkWidth: m.Work.Right - m.Work.Left,
                WorkHeight: m.Work.Bottom - m.Work.Top));
        }

        return output;
    }

    public static string BuildExactTopologySignature(IReadOnlyList<DisplayMonitorInfo> monitors) =>
        $"{monitors.Count}|" + string.Join(";",
            monitors.OrderBy(m => m.Left).ThenBy(m => m.Top)
                .Select(m => $"{m.Width}x{m.Height}@{m.Left},{m.Top}:{(m.IsPrimary ? "P" : "S")}"));

    public static string BuildResolutionSignature(IReadOnlyList<DisplayMonitorInfo> monitors) =>
        $"{monitors.Count}|" + string.Join(";",
            monitors.Select(m => $"{m.Width}x{m.Height}")
                .OrderByDescending(s => s, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Priority: (0) Explicit user rule for N monitors in DisplayLayoutSettings,
    /// (1) Exact layout + positions, (2) Same monitor count + resolution set,
    /// (3) Fallback to most recently saved/applied profile with the same monitor count.
    /// </summary>
    public static DisplayLayoutProfile? FindBestMatchingProfile(
        IReadOnlyList<DisplayLayoutProfile> profiles,
        IReadOnlyList<DisplayMonitorInfo> currentMonitors,
        DisplayLayoutSettings? settings = null)
    {
        if (profiles.Count == 0 || currentMonitors.Count == 0)
        {
            return null;
        }

        var count = currentMonitors.Count;

        // Tier 0: Explicit user assignment for this monitor count (e.g. "When 2 screens are on -> Profile 2")
        if (settings?.ProfileIdByMonitorCount is not null &&
            settings.ProfileIdByMonitorCount.TryGetValue(count, out var assignedId) &&
            !string.IsNullOrWhiteSpace(assignedId))
        {
            var explicitMatch = profiles.FirstOrDefault(p => p.Id.Equals(assignedId, StringComparison.OrdinalIgnoreCase));
            if (explicitMatch is not null)
            {
                return explicitMatch;
            }
        }

        var exactSig = BuildExactTopologySignature(currentMonitors);
        var resSig = BuildResolutionSignature(currentMonitors);

        // Tier 1: Exact topology match
        var exact = profiles
            .Where(p => string.Equals(p.ExactTopologySignature, exactSig, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.LastAppliedUtc ?? p.SavedUtc)
            .FirstOrDefault();
        if (exact is not null) return exact;

        // Tier 2: Same monitor count + sorted resolution multiset
        var resMatch = profiles
            .Where(p => p.MonitorCount == count &&
                        string.Equals(p.ResolutionSignature, resSig, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.LastAppliedUtc ?? p.SavedUtc)
            .FirstOrDefault();
        if (resMatch is not null) return resMatch;

        // Tier 3: Monitor count match (e.g. "2 Monitors" rule)
        return profiles
            .Where(p => p.MonitorCount == count)
            .OrderByDescending(p => p.LastAppliedUtc ?? p.SavedUtc)
            .FirstOrDefault();
    }

    // =========================================================================
    // 2. DESKTOP ICONS CAPTURE & RESTORE (64-bit Cross-Process SysListView32)
    // =========================================================================

    public static IReadOnlyList<DesktopIconPosition> CaptureDesktopIcons()
    {
        var results = new List<DesktopIconPosition>();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            return results;
        }

        var hLv = FindDesktopListViewHandle();
        if (hLv == nint.Zero)
        {
            return results;
        }

        var itemCount = (int)SendMessageW(hLv, LVM_GETITEMCOUNT, nint.Zero, nint.Zero);
        if (itemCount <= 0)
        {
            return results;
        }

        GetWindowThreadProcessId(hLv, out var explorerPid);
        var hProcess = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, explorerPid);
        if (hProcess == nint.Zero)
        {
            return results;
        }

        const int lvItemSize = 88;
        const int maxChars = 512;
        const int textBytes = maxChars * 2;
        const int ptSize = 8;
        const int totalAlloc = lvItemSize + textBytes + ptSize;

        var remoteMem = VirtualAllocEx(hProcess, nint.Zero, (nuint)totalAlloc, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remoteMem == nint.Zero)
        {
            CloseHandle(hProcess);
            return results;
        }

        try
        {
            var remoteLvItem = remoteMem;
            var remoteText = remoteMem + lvItemSize;
            var remotePt = remoteMem + lvItemSize + textBytes;
            var localTextBuf = new byte[textBytes];
            var localPtBuf = new byte[ptSize];

            for (var i = 0; i < itemCount; i++)
            {
                var lvItem = new LVITEMW_X64
                {
                    mask = LVIF_TEXT,
                    iItem = i,
                    iSubItem = 0,
                    pszText = remoteText,
                    cchTextMax = maxChars
                };

                var lvBytes = StructToBytes(lvItem);
                if (!WriteProcessMemory(hProcess, remoteLvItem, lvBytes, (nuint)lvBytes.Length, out _))
                {
                    continue;
                }

                var charsCopied = (int)SendMessageW(hLv, LVM_GETITEMTEXTW, (nint)i, remoteLvItem);
                if (charsCopied <= 0)
                {
                    continue;
                }

                if (!ReadProcessMemory(hProcess, remoteText, localTextBuf, (nuint)Math.Min(textBytes, (charsCopied + 1) * 2), out _))
                {
                    continue;
                }

                var name = Encoding.Unicode.GetString(localTextBuf, 0, Math.Min(localTextBuf.Length, charsCopied * 2)).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (SendMessageW(hLv, LVM_GETITEMPOSITION, (nint)i, remotePt) == nint.Zero)
                {
                    continue;
                }

                if (!ReadProcessMemory(hProcess, remotePt, localPtBuf, (nuint)ptSize, out _))
                {
                    continue;
                }

                var pt = new POINT
                {
                    X = BitConverter.ToInt32(localPtBuf, 0),
                    Y = BitConverter.ToInt32(localPtBuf, 4)
                };

                // Convert ListView client coordinates to virtual-desktop screen coordinates
                ClientToScreen(hLv, ref pt);
                results.Add(new DesktopIconPosition(name, pt.X, pt.Y));
            }
        }
        finally
        {
            VirtualFreeEx(hProcess, remoteMem, nuint.Zero, MEM_RELEASE);
            CloseHandle(hProcess);
        }

        return results;
    }

    public static (int Moved, int Matched) RestoreDesktopIcons(
        DisplayLayoutProfile profile,
        IReadOnlyList<DisplayMonitorInfo> currentMonitors,
        DisplayLayoutSettings? settings = null)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || currentMonitors.Count == 0)
        {
            return (0, 0);
        }

        var hLv = FindDesktopListViewHandle();
        if (hLv == nint.Zero)
        {
            return (0, 0);
        }

        if (profile.IconSizePreset != DesktopIconSizePreset.KeepCurrent)
        {
            ApplyDesktopIconSize(profile.IconSizePreset);
        }

        var currentIcons = CaptureDesktopIcons();
        if (currentIcons.Count == 0)
        {
            return (0, 0);
        }

        // Map current icon names -> listview index (in current order)
        var currentIndexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < currentIcons.Count; i++)
        {
            currentIndexByName.TryAdd(currentIcons[i].Name, i);
        }

        // Compute target virtual-desktop coordinates for each icon
        var targetPositionsByIndex = new Dictionary<int, POINT>();

        if (profile.IconPlacementMode == IconPlacementMode.ArrangeOnTargetMonitor)
        {
            var targetMon = currentMonitors.FirstOrDefault(m => m.Index == profile.TargetMonitorIndex)
                            ?? currentMonitors.FirstOrDefault(m => m.IsPrimary)
                            ?? currentMonitors[0];

            var desktopFileIndex = DesktopIconClassifier.BuildDesktopFileIndex();
            var learnedCache = DesktopIconClassifier.LoadLearnedCategories();
            var ludusaviTitles = DesktopIconClassifier.LoadCachedLudusaviGameTitles();
            var classified = new List<(int Index, string Name, DesktopIconClassification Info, int SavedOrder)>(currentIcons.Count);

            var savedRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // Respect explicit sort choices (SmartCategories, ColumnPerGroup, Name, Date, Type);
            // only apply LockedMasterIconOrder when IconSortOrder is SavedOrder!
            var useLockedMasterOrder = profile.IconSortOrder == DesktopIconSortOrder.SavedOrder &&
                                       settings is { LockIconOrderAcrossMonitors: true, LockedMasterIconOrder.Count: > 0 };
            if (useLockedMasterOrder)
            {
                for (var s = 0; s < settings!.LockedMasterIconOrder.Count; s++)
                {
                    savedRank.TryAdd(settings.LockedMasterIconOrder[s], s);
                }
            }
            else
            {
                for (var s = 0; s < profile.Icons.Count; s++)
                {
                    savedRank.TryAdd(profile.Icons[s].Name, s);
                }
            }

            for (var i = 0; i < currentIcons.Count; i++)
            {
                var iconName = currentIcons[i].Name;
                var info = DesktopIconClassifier.Classify(iconName, desktopFileIndex, learnedCache, ludusaviTitles);
                var rank = savedRank.TryGetValue(iconName, out var r) ? r : int.MaxValue;
                classified.Add((i, iconName, info, rank));
            }

            IEnumerable<(int Index, string Name, DesktopIconClassification Info, int SavedOrder)> ordered = useLockedMasterOrder
                ? classified.OrderBy(c => c.SavedOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                : profile.IconSortOrder switch
                {
                    DesktopIconSortOrder.SavedOrder => classified
                        .OrderBy(c => c.SavedOrder)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase),

                    DesktopIconSortOrder.NameAscending => classified
                        .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase),

                    DesktopIconSortOrder.DateNewestFirst => classified
                        .OrderByDescending(c => c.Info.LastWriteUtc)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase),

                    DesktopIconSortOrder.TypeThenName => classified
                        .OrderBy(c => c.Info.Extension, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase),

                    _ => classified // SmartCategories & SmartCategoriesColumnPerGroup
                        .OrderBy(c => c.Info.CategoryOrder)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                };

            var orderedList = ordered.ToList();
            var orderedIndices = orderedList.Select(x => x.Index).ToList();
            var catOrders = orderedList.Select(x => x.Info.CategoryOrder).ToList();

            var spacing = (uint)SendMessageW(hLv, LVM_GETITEMSPACING, nint.Zero, nint.Zero);
            var dx = Math.Max(72, (int)(spacing & 0xFFFF));
            var dy = Math.Max(74, (int)((spacing >> 16) & 0xFFFF));

            var autoHidden = IsTaskbarAutoHidden();
            var newColPerCat = !useLockedMasterOrder &&
                               profile.IconSortOrder == DesktopIconSortOrder.SmartCategoriesColumnPerGroup;

            var gridPoints = ComputeArrangedIconGrid(
                orderedIndices,
                catOrders,
                targetMon,
                dx,
                dy,
                autoHidden,
                newColPerCat);

            foreach (var (idx, sx, sy) in gridPoints)
            {
                targetPositionsByIndex[idx] = new POINT { X = sx, Y = sy };
            }
        }
        else
        {
            foreach (var saved in profile.Icons)
            {
                if (currentIndexByName.TryGetValue(saved.Name, out var idx))
                {
                    targetPositionsByIndex[idx] = new POINT { X = saved.ScreenX, Y = saved.ScreenY };
                }
            }
        }

        if (targetPositionsByIndex.Count == 0)
        {
            return (0, 0);
        }

        GetWindowThreadProcessId(hLv, out var explorerPid);
        var hProcess = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, explorerPid);
        if (hProcess == nint.Zero)
        {
            return (0, 0);
        }

        var remotePt = VirtualAllocEx(hProcess, nint.Zero, 8, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remotePt == nint.Zero)
        {
            CloseHandle(hProcess);
            return (0, 0);
        }

        var style = GetWindowLongPtrW(hLv, GWL_STYLE);
        if ((style & LVS_AUTOARRANGE) != 0)
        {
            SetWindowLongPtrW(hLv, GWL_STYLE, style & ~LVS_AUTOARRANGE);
        }

        var exStyle = (int)SendMessageW(hLv, LVM_GETEXTENDEDLISTVIEWSTYLE, nint.Zero, nint.Zero);
        var hadSnapToGrid = (exStyle & LVS_EX_SNAPTOGRID) != 0;
        if (hadSnapToGrid)
        {
            SendMessageW(hLv, LVM_SETEXTENDEDLISTVIEWSTYLE, (nint)LVS_EX_SNAPTOGRID, nint.Zero);
        }

        var moved = 0;
        try
        {
            SendMessageW(hLv, WM_SETREDRAW, nint.Zero, nint.Zero);
            var ptBytes = new byte[8];

            foreach (var (idx, screenPt) in targetPositionsByIndex)
            {
                var clientPt = screenPt;
                ScreenToClient(hLv, ref clientPt);
                BitConverter.TryWriteBytes(ptBytes.AsSpan(0, 4), clientPt.X);
                BitConverter.TryWriteBytes(ptBytes.AsSpan(4, 4), clientPt.Y);

                if (WriteProcessMemory(hProcess, remotePt, ptBytes, 8, out _))
                {
                    SendMessageW(hLv, LVM_SETITEMPOSITION32, (nint)idx, remotePt);
                    moved++;
                }
            }
        }
        finally
        {
            if (hadSnapToGrid)
            {
                SendMessageW(hLv, LVM_SETEXTENDEDLISTVIEWSTYLE, (nint)LVS_EX_SNAPTOGRID, (nint)LVS_EX_SNAPTOGRID);
            }

            SendMessageW(hLv, WM_SETREDRAW, (nint)1, nint.Zero);
            InvalidateRect(hLv, nint.Zero, true);
            VirtualFreeEx(hProcess, remotePt, nuint.Zero, MEM_RELEASE);
            CloseHandle(hProcess);
        }

        return (moved, targetPositionsByIndex.Count);
    }

    // =========================================================================
    // 3. OPEN APP WINDOWS CAPTURE & RESTORE
    // =========================================================================

    public static IReadOnlyList<AppWindowLayoutEntry> CaptureOpenWindows()
    {
        var results = new List<AppWindowLayoutEntry>();
        if (!OperatingSystem.IsWindows())
        {
            return results;
        }

        foreach (var (hwnd, procName, title) in EnumerateManagedAppWindows())
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref wp))
            {
                results.Add(new AppWindowLayoutEntry(
                    ProcessName: procName,
                    WindowTitle: title,
                    NormalLeft: wp.rcNormalPosition.Left,
                    NormalTop: wp.rcNormalPosition.Top,
                    NormalRight: wp.rcNormalPosition.Right,
                    NormalBottom: wp.rcNormalPosition.Bottom,
                    ShowCmd: (int)wp.showCmd));
            }
        }

        return results;
    }

    /// <summary>
    /// Clamps a saved window rectangle into the nearest visible monitor work area (rcWork)
    /// so windows saved on a disconnected display or different DPI never restore off-screen.
    /// </summary>
    public static (int Left, int Top, int Right, int Bottom) ClampWindowRectToMonitors(
        int left,
        int top,
        int right,
        int bottom,
        IReadOnlyList<DisplayMonitorInfo> monitors)
    {
        if (monitors is null || monitors.Count == 0)
        {
            return (left, top, right, bottom);
        }

        var width = Math.Max(200, right - left);
        var height = Math.Max(150, bottom - top);
        var centerX = left + width / 2;
        var centerY = top + height / 2;

        // Check if at least part of the titlebar / center is already on a visible monitor
        var containing = monitors.FirstOrDefault(m =>
            centerX >= m.WorkLeft && centerX <= (m.WorkLeft + m.WorkWidth) &&
            top >= m.WorkTop - 8 && top <= (m.WorkTop + m.WorkHeight) - 40);

        var target = containing ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        var workW = Math.Max(320, target.WorkWidth);
        var workH = Math.Max(240, target.WorkHeight);
        var workRight = target.WorkLeft + workW;
        var workBottom = target.WorkTop + workH;

        var clampedW = Math.Min(width, workW);
        var clampedH = Math.Min(height, workH);
        var clampedLeft = Math.Clamp(left, target.WorkLeft, Math.Max(target.WorkLeft, workRight - clampedW));
        var clampedTop = Math.Clamp(top, target.WorkTop, Math.Max(target.WorkTop, workBottom - clampedH));

        return (clampedLeft, clampedTop, clampedLeft + clampedW, clampedTop + clampedH);
    }

    public static (int Restored, int Matched) RestoreOpenWindows(
        DisplayLayoutProfile profile,
        IReadOnlyList<DisplayMonitorInfo>? currentMonitors = null)
    {
        if (!OperatingSystem.IsWindows() || profile.Windows.Count == 0)
        {
            return (0, 0);
        }

        var monitors = currentMonitors ?? GetConnectedMonitors();
        var liveWindows = EnumerateManagedAppWindows().ToList();
        var usedLiveIndices = new HashSet<int>();
        var restored = 0;
        var matched = 0;

        foreach (var saved in profile.Windows)
        {
            var matchIdx = FindBestMatchingLiveWindow(saved, liveWindows, usedLiveIndices);
            if (matchIdx < 0)
            {
                continue;
            }

            usedLiveIndices.Add(matchIdx);
            matched++;

            var hwnd = liveWindows[matchIdx].Hwnd;
            if (!IsWindow(hwnd))
            {
                continue;
            }

            var (cLeft, cTop, cRight, cBottom) = ClampWindowRectToMonitors(
                saved.NormalLeft, saved.NormalTop, saved.NormalRight, saved.NormalBottom, monitors);

            var wp = new WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<WINDOWPLACEMENT>(),
                flags = 0,
                showCmd = SW_SHOWNORMAL,
                rcNormalPosition = new RECT
                {
                    Left = cLeft,
                    Top = cTop,
                    Right = cRight,
                    Bottom = cBottom
                }
            };

            // Move to target monitor in normal state first so maximized windows maximize on the right screen!
            if (SetWindowPlacement(hwnd, ref wp))
            {
                if (saved.ShowCmd == SW_SHOWMAXIMIZED)
                {
                    wp.showCmd = SW_SHOWMAXIMIZED;
                    SetWindowPlacement(hwnd, ref wp);
                }
                else if (saved.ShowCmd == SW_SHOWMINIMIZED)
                {
                    wp.showCmd = SW_SHOWMINIMIZED;
                    SetWindowPlacement(hwnd, ref wp);
                }
                restored++;
            }
        }

        return (restored, matched);
    }

    public static string GetBeforeLastApplyUndoPath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "undo", "display_layout_before_last_apply.json");

    public static DisplayLayoutProfile? TryLoadBeforeLastApplyUndo()
    {
        try
        {
            var path = GetBeforeLastApplyUndoPath();
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DisplayLayoutProfile>(json, BackupManifest.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveBeforeLastApplyUndo(IReadOnlyList<DisplayMonitorInfo>? currentMonitors = null)
    {
        try
        {
            var monitors = currentMonitors ?? GetConnectedMonitors();
            var icons = CaptureDesktopIcons();
            var windows = CaptureOpenWindows();
            var isGrouped = AreDesktopIconsCurrentlyGrouped();
            var snapshot = new DisplayLayoutProfile(
                Id: "undo_before_last_apply",
                Name: "Before Last Apply",
                MonitorCount: monitors.Count,
                ExactTopologySignature: BuildExactTopologySignature(monitors),
                ResolutionSignature: BuildResolutionSignature(monitors),
                IconPlacementMode: IconPlacementMode.ExactSavedPositions,
                TargetMonitorIndex: 1,
                RestoreIcons: icons.Count > 0,
                RestoreWindows: windows.Count > 0,
                Icons: icons,
                Windows: windows,
                SavedUtc: DateTimeOffset.UtcNow,
                LastAppliedUtc: null,
                AreIconsGroupedInFolders: isGrouped);

            var path = GetBeforeLastApplyUndoPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, BackupManifest.JsonOptions), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Best-effort undo capture
        }
    }

    private static void PersistLastAppliedUtc(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.StartsWith("adhoc", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var profiles = LoadProfiles();
            var idx = profiles.FindIndex(p => p.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                profiles[idx] = profiles[idx] with { LastAppliedUtc = DateTimeOffset.UtcNow };
                SaveProfiles(profiles);
            }
        }
        catch
        {
            // Non-fatal metadata update
        }
    }

    public static DisplayLayoutApplyResult ApplyProfile(
        DisplayLayoutProfile profile,
        IReadOnlyList<DisplayMonitorInfo>? monitors = null,
        DisplayLayoutSettings? settings = null,
        bool captureUndoBeforeApply = true)
    {
        var currentMonitors = monitors ?? GetConnectedMonitors();
        var effectiveSettings = settings ?? LoadSettings();
        var iconsMoved = 0;
        var iconsMatched = 0;
        var windowsRestored = 0;
        var windowsMatched = 0;

        if (captureUndoBeforeApply)
        {
            SaveBeforeLastApplyUndo(currentMonitors);
        }

        // Sync Grouped vs Ungrouped desktop folder state when switching profiles (or undoing!)
        if (profile.RestoreIcons)
        {
            var currentlyGrouped = AreDesktopIconsCurrentlyGrouped();
            var didToggleGrouping = false;
            HashSet<string>? preTransitionNames = null;

            if (profile.AreIconsGroupedInFolders && !currentlyGrouped)
            {
                preTransitionNames = CaptureDesktopIcons().Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                GroupDesktopIconsIntoCategoryFolders();
                didToggleGrouping = true;
            }
            else if (!profile.AreIconsGroupedInFolders && currentlyGrouped)
            {
                preTransitionNames = CaptureDesktopIcons().Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                UngroupDesktopCategoryFolders();
                didToggleGrouping = true;
            }

            if (didToggleGrouping)
            {
                // Poll until Windows Explorer's SysListView32 finishes materializing all moved/created desktop icons
                WaitForDesktopIconsToSettle(profile.Icons, preTransitionNames ?? [], maxWaitMs: 3500);
            }

            (iconsMoved, iconsMatched) = RestoreDesktopIcons(profile, currentMonitors, effectiveSettings);

            if (didToggleGrouping)
            {
                // Second settlement pass catches any trailing Explorer SHChangeNotify auto-placement
                // so switching Grouped <-> Ungrouped lands in exact profile order on the VERY FIRST click!
                Thread.Sleep(450);
                (iconsMoved, iconsMatched) = RestoreDesktopIcons(profile, currentMonitors, effectiveSettings);
            }
        }

        if (profile.RestoreWindows)
        {
            (windowsRestored, windowsMatched) = RestoreOpenWindows(profile, currentMonitors);
        }

        if (captureUndoBeforeApply)
        {
            PersistLastAppliedUtc(profile.Id);
        }

        var msg = $"Applied '{profile.Name}': {iconsMoved} desktop icon(s) positioned, {windowsRestored} app window(s) restored.";
        Win11DebloatService.AppendPersistentLog("Display Layouts", [msg]);
        return new DisplayLayoutApplyResult(true, iconsMoved, iconsMatched, windowsRestored, windowsMatched, msg);
    }

    private static int FindBestMatchingLiveWindow(
        AppWindowLayoutEntry saved,
        List<(nint Hwnd, string ProcessName, string Title)> liveWindows,
        HashSet<int> used)
    {
        // Pass 1: Exact ProcessName + Exact Title
        for (var i = 0; i < liveWindows.Count; i++)
        {
            if (used.Contains(i)) continue;
            if (liveWindows[i].ProcessName.Equals(saved.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                liveWindows[i].Title.Equals(saved.WindowTitle, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        // Pass 2: Same ProcessName + partial title match
        for (var i = 0; i < liveWindows.Count; i++)
        {
            if (used.Contains(i)) continue;
            if (liveWindows[i].ProcessName.Equals(saved.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                (liveWindows[i].Title.Contains(saved.WindowTitle, StringComparison.OrdinalIgnoreCase) ||
                 saved.WindowTitle.Contains(liveWindows[i].Title, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        // Pass 3: First available window of the same ProcessName
        for (var i = 0; i < liveWindows.Count; i++)
        {
            if (used.Contains(i)) continue;
            if (liveWindows[i].ProcessName.Equals(saved.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static IEnumerable<(nint Hwnd, string ProcessName, string Title)> EnumerateManagedAppWindows()
    {
        var list = new List<(nint, string, string)>();
        var ownPid = (uint)Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, GA_ROOT) != hwnd)
            {
                return true;
            }

            var len = GetWindowTextLengthW(hwnd);
            if (len <= 0)
            {
                return true;
            }

            var exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if ((exStyle & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0 && (exStyle & WS_EX_APPWINDOW) == 0)
            {
                return true;
            }

            // Skip cloaked UWP / other virtual-desktop windows
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0)
            {
                return true;
            }

            var clsSb = new StringBuilder(64);
            GetClassNameW(hwnd, clsSb, clsSb.Capacity);
            var cls = clsSb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow" or "ApplicationFrameWindow")
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid || pid == 0)
            {
                return true;
            }

            var titleSb = new StringBuilder(len + 1);
            GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
            var title = titleSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            var procName = TryGetProcessName(pid);
            if (!string.IsNullOrWhiteSpace(procName))
            {
                list.Add((hwnd, procName, title));
            }

            return true;
        }, nint.Zero);

        return list;
    }

    private static string? TryGetProcessName(uint pid)
    {
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == nint.Zero)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(512);
            var size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(hProc, 0, sb, ref size))
            {
                return Path.GetFileNameWithoutExtension(sb.ToString());
            }
            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static nint FindDesktopDefViewHandle()
    {
        var progman = FindWindowW("Progman", null);
        if (progman != nint.Zero)
        {
            var defView = FindWindowExW(progman, nint.Zero, "SHELLDLL_DefView", null);
            if (defView != nint.Zero) return defView;
        }

        nint foundDefView = nint.Zero;
        EnumWindows((hwnd, _) =>
        {
            var defView = FindWindowExW(hwnd, nint.Zero, "SHELLDLL_DefView", null);
            if (defView != nint.Zero)
            {
                foundDefView = defView;
                return false;
            }
            return true;
        }, nint.Zero);

        return foundDefView;
    }

    private static nint FindDesktopListViewHandle()
    {
        var defView = FindDesktopDefViewHandle();
        return defView != nint.Zero
            ? FindWindowExW(defView, nint.Zero, "SysListView32", "FolderView")
            : nint.Zero;
    }

    private static byte[] StructToBytes<T>(T value) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var bytes = new byte[size];
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, ptr, false);
            Marshal.Copy(ptr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // =========================================================================
    // WIN32 P/INVOKE DEFINITIONS (64-BIT ALIGNED)
    // =========================================================================

    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;

    private const uint LVM_GETITEMCOUNT = 0x1004;
    private const uint LVM_GETITEMPOSITION = 0x1010;
    private const uint LVM_SETITEMPOSITION32 = 0x1031;
    private const uint LVM_GETITEMSPACING = 0x1033;
    private const uint LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036;
    private const uint LVM_GETEXTENDEDLISTVIEWSTYLE = 0x1037;
    private const uint LVM_GETITEMTEXTW = 0x1073;
    private const uint LVIF_TEXT = 0x0001;
    private const uint WM_SETREDRAW = 0x000B;
    private const uint WM_COMMAND = 0x0111;
    private const uint ABM_GETSTATE = 0x00000004;
    private const uint ABS_AUTOHIDE = 0x00000001;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const nint LVS_AUTOARRANGE = 0x0100;
    private const int LVS_EX_SNAPTOGRID = 0x00080000;

    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_APPWINDOW = 0x00040000;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const uint GA_ROOT = 2;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITORINFOF_PRIMARY = 1;

    private const uint SW_SHOWNORMAL = 1;
    private const uint SW_SHOWMINIMIZED = 2;
    private const uint SW_SHOWMAXIMIZED = 3;

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public uint flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Explicit, Size = 88)]
    private struct LVITEMW_X64
    {
        [FieldOffset(0)] public uint mask;
        [FieldOffset(4)] public int iItem;
        [FieldOffset(8)] public int iSubItem;
        [FieldOffset(12)] public uint state;
        [FieldOffset(16)] public uint stateMask;
        [FieldOffset(24)] public nint pszText;
        [FieldOffset(32)] public int cchTextMax;
        [FieldOffset(36)] public int iImage;
        [FieldOffset(40)] public nint lParam;
        [FieldOffset(48)] public int iIndent;
        [FieldOffset(52)] public int iGroupId;
        [FieldOffset(56)] public uint cColumns;
        [FieldOffset(64)] public nint puColumns;
        [FieldOffset(72)] public nint piColFmt;
        [FieldOffset(80)] public int iGroup;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public nint hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public nint lParam;
    }

    private static void WaitForDesktopIconsToSettle(
        IReadOnlyList<DesktopIconPosition> expectedIcons,
        HashSet<string> preTransitionNames,
        int maxWaitMs = 3500)
    {
        if (!OperatingSystem.IsWindows()) return;

        var expectedSet = expectedIcons
            .Select(i => i.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sw = Stopwatch.StartNew();
        Thread.Sleep(350);

        HashSet<string>? lastSnapshot = null;
        var stableConsecutivePolls = 0;

        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            var currentNames = CaptureDesktopIcons()
                .Select(i => i.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var changedFromBefore = preTransitionNames.Count == 0 || !currentNames.SetEquals(preTransitionNames);
            var expectedCoverageOk = expectedSet.Count == 0 ||
                (expectedSet.Count(n => currentNames.Contains(n)) >= Math.Max(1, (int)(expectedSet.Count * 0.85)));

            if (lastSnapshot is not null && currentNames.SetEquals(lastSnapshot))
            {
                stableConsecutivePolls++;
            }
            else
            {
                stableConsecutivePolls = 0;
            }

            lastSnapshot = currentNames;

            if (changedFromBefore && expectedCoverageOk && stableConsecutivePolls >= 2)
            {
                break;
            }

            Thread.Sleep(200);
        }
    }

    private static void NotifyDesktopFolderChanged(string desktopPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(desktopPath)) return;
        try
        {
            // SHCNE_UPDATEDIR (0x00001000) | SHCNF_PATHW (0x0005) | SHCNF_FLUSH (0x1000)
            SHChangeNotify(0x00001000, 0x1005, desktopPath, null);
        }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, string? dwItem2);

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    private static nint SendMessageW(nint hWnd, uint Msg, nint wParam, nint lParam) =>
        SendMessageTimeoutW(hWnd, Msg, wParam, lParam, SMTO_ABORTIFHUNG, 2500, out var result) != nint.Zero
            ? result
            : nint.Zero;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint hProcess, nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(nint hProcess, nint lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint hProcess, nint lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint hProcess, nint lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
}
