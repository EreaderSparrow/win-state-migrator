using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
    /// 3-tier topology match: (1) Exact layout + positions, (2) Same monitor count + resolution set,
    /// (3) Fallback to most recently saved/applied profile with the same monitor count.
    /// </summary>
    public static DisplayLayoutProfile? FindBestMatchingProfile(
        IReadOnlyList<DisplayLayoutProfile> profiles,
        IReadOnlyList<DisplayMonitorInfo> currentMonitors)
    {
        if (profiles.Count == 0 || currentMonitors.Count == 0)
        {
            return null;
        }

        var exactSig = BuildExactTopologySignature(currentMonitors);
        var resSig = BuildResolutionSignature(currentMonitors);
        var count = currentMonitors.Count;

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
        IReadOnlyList<DisplayMonitorInfo> currentMonitors)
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

            // Order icons: saved profile order first, then any new desktop icons alphabetically
            var orderedIndices = new List<int>(currentIcons.Count);
            var seen = new HashSet<int>();
            foreach (var saved in profile.Icons)
            {
                if (currentIndexByName.TryGetValue(saved.Name, out var idx) && seen.Add(idx))
                {
                    orderedIndices.Add(idx);
                }
            }

            for (var i = 0; i < currentIcons.Count; i++)
            {
                if (seen.Add(i))
                {
                    orderedIndices.Add(i);
                }
            }

            var spacing = (uint)SendMessageW(hLv, LVM_GETITEMSPACING, nint.Zero, nint.Zero);
            var dx = Math.Max(75, (int)(spacing & 0xFFFF));
            var dy = Math.Max(80, (int)((spacing >> 16) & 0xFFFF));

            var startX = targetMon.WorkLeft + 24;
            var startY = targetMon.WorkTop + 20;
            var maxY = targetMon.WorkTop + targetMon.WorkHeight - dy;
            var colX = startX;
            var curY = startY;

            foreach (var idx in orderedIndices)
            {
                targetPositionsByIndex[idx] = new POINT { X = colX, Y = curY };
                curY += dy;
                if (curY > maxY)
                {
                    curY = startY;
                    colX += dx;
                }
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

    public static (int Restored, int Matched) RestoreOpenWindows(DisplayLayoutProfile profile)
    {
        if (!OperatingSystem.IsWindows() || profile.Windows.Count == 0)
        {
            return (0, 0);
        }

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

            var wp = new WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<WINDOWPLACEMENT>(),
                flags = 0,
                showCmd = SW_SHOWNORMAL,
                rcNormalPosition = new RECT
                {
                    Left = saved.NormalLeft,
                    Top = saved.NormalTop,
                    Right = saved.NormalRight,
                    Bottom = saved.NormalBottom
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

    public static DisplayLayoutApplyResult ApplyProfile(
        DisplayLayoutProfile profile,
        IReadOnlyList<DisplayMonitorInfo>? monitors = null)
    {
        var currentMonitors = monitors ?? GetConnectedMonitors();
        var iconsMoved = 0;
        var iconsMatched = 0;
        var windowsRestored = 0;
        var windowsMatched = 0;

        if (profile.RestoreIcons)
        {
            (iconsMoved, iconsMatched) = RestoreDesktopIcons(profile, currentMonitors);
        }

        if (profile.RestoreWindows)
        {
            (windowsRestored, windowsMatched) = RestoreOpenWindows(profile);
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

    private static nint FindDesktopListViewHandle()
    {
        var progman = FindWindowW("Progman", null);
        if (progman != nint.Zero)
        {
            var defView = FindWindowExW(progman, nint.Zero, "SHELLDLL_DefView", null);
            if (defView != nint.Zero)
            {
                var lv = FindWindowExW(defView, nint.Zero, "SysListView32", "FolderView");
                if (lv != nint.Zero) return lv;
            }
        }

        nint foundLv = nint.Zero;
        EnumWindows((hwnd, _) =>
        {
            var defView = FindWindowExW(hwnd, nint.Zero, "SHELLDLL_DefView", null);
            if (defView != nint.Zero)
            {
                var lv = FindWindowExW(defView, nint.Zero, "SysListView32", "FolderView");
                if (lv != nint.Zero)
                {
                    foundLv = lv;
                    return false;
                }
            }
            return true;
        }, nint.Zero);

        return foundLv;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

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
