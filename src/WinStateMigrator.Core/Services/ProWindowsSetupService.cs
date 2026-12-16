using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record ProSetupTweakSpec(
    string Id,
    string Title,
    string Category,
    string Description,
    bool RequiresAdmin,
    bool IsRecommendedDefault,
    bool RequiresExplorerRestart = false);

public sealed record ProSetupTweakLiveState(
    string Id,
    bool IsActive,
    string StatusBadgeText);

public sealed record ProSetupActionResult(
    string TweakId,
    string Title,
    bool Succeeded,
    bool IsNowActive,
    string Detail);

/// <summary>
/// Power-user / fresh-OS Windows 11 configuration engine:
/// - Live state detection from real Windows registry &amp; Win32 SystemParametersInfo
/// - Windows 11 22H2/23H2/24H2/25H2 per-icon <c>NotifyIconSettings\*\IsPromoted=1</c> promoter + zero-CPU
///   <c>RegNotifyChangeKeyValue</c> watcher so newly installed apps also appear in the system tray automatically
/// - Instant live 1:1 Raw Mouse Aim (<c>SPI_SETMOUSE</c>), Classic Win10 Right-Click Menu, File Extensions,
///   Hidden Files, Open Explorer to This PC, Taskbar End Task, Long Paths, 5x-Shift StickyKeys popup killer, and more.
/// </summary>
public static class ProWindowsSetupService
{
    public const string NotifyIconSettingsRegPath = @"Control Panel\NotifyIconSettings";
    private const string ExplorerRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string ExplorerAdvancedRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string TaskbarDevSettingsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings";
    private const string ClassicContextMenuClsidKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
    private const string ClassicContextMenuInprocKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";

    private static readonly object WatcherLock = new();
    private static CancellationTokenSource? _trayWatcherCts;

    public static IReadOnlyList<ProSetupTweakSpec> AllTweaks { get; } =
    [
        // 1. Taskbar & Context Menu Essentials
        new("show-all-tray-icons",
            "Always Show All System Tray Icons (No Hidden '^' Overflow)",
            "Taskbar & Menus",
            "Promotes every Windows 11 tray icon out of the hidden '^' overflow popup immediately — and automatically promotes newly installed apps in the background so you never have to tick icons one by one.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("classic-context-menu",
            "Classic Full Right-Click Context Menu (Skip 'Show More Options')",
            "Taskbar & Menus",
            "Restores the fast, complete Windows right-click menu immediately on first click instead of hiding 7-Zip, VS Code, Notepad++, and properties behind 'Show more options'.",
            RequiresAdmin: false,
            IsRecommendedDefault: true,
            RequiresExplorerRestart: true),

        new("end-task-on-taskbar",
            "Enable 'End Task' Right-Click Option on Taskbar Icons",
            "Taskbar & Menus",
            "Adds a direct 'End task' button when right-clicking any app icon on the Windows 11 taskbar — kill frozen games or apps instantly without opening Task Manager.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        // 2. File Explorer Power-User Essentials
        new("show-file-extensions",
            "Always Show File Extensions (.exe, .zip, .json, .mp4)",
            "File Explorer",
            "Never hides known file extensions in File Explorer — prevents disguised '.pdf.exe' files and makes renaming extensions effortless.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("show-hidden-files",
            "Show Hidden Files & Folders (AppData, .git, .config)",
            "File Explorer",
            "Makes hidden folders like AppData, ProgramData, and dotfiles visible in File Explorer (while keeping critical OS boot files safely protected).",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("explorer-open-this-pc",
            "Open File Explorer (Win + E) to 'This PC' Drives Instead of 'Home'",
            "File Explorer",
            "Opens File Explorer straight to your SSDs & drives ('This PC') instead of the cluttered 'Home / Recent' feed.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("enable-long-paths",
            "Unlock Win32 Long File Paths (> 260 Characters)",
            "File Explorer",
            "Removes the legacy 260-character MAX_PATH limit across Windows for deep game mods, Git repositories, Node/Python packages, and backups.",
            RequiresAdmin: true,
            IsRecommendedDefault: true),

        // 3. Gaming & Input Precision
        new("raw-mouse",
            "Disable Mouse Acceleration (1:1 Raw Aim — No Pointer Precision)",
            "Gaming & Input",
            "Turns off Windows 'Enhance Pointer Precision' live via Win32 SPI_SETMOUSE (zero sign-out required) for true 1:1 linear muscle-memory mouse movement.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("disable-sticky-keys-hotkey",
            "Disable '5x Shift' Sticky Keys & Filter Keys Game Tab-Out Popup",
            "Gaming & Input",
            "Stops pressing Shift 5 times (or holding Right Shift) from beeping and minimizing your game to desktop, while keeping Accessibility options available in Settings.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        // 4. Boot & OS Quality-of-Life Polish
        new("local-only-start-search",
            "Instant Local-Only Start Menu Search (Disable Slow Bing Web Results)",
            "Boot & OS Polish",
            "Restricts Windows Start Menu search to your local apps and files so search results appear instantaneously with zero Bing web lag.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("disable-setup-nags-ads",
            "Disable 'Let's Finish Setting Up Your PC' Full-Screen Nags & Start Ads",
            "Boot & OS Polish",
            "Blocks Windows 11's post-update blue nag screens ('Finish setting up your device') and Start Menu promoted app recommendations.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("clipboard-history",
            "Enable Multi-Item Clipboard History (Win + V)",
            "Boot & OS Polish",
            "Enables Windows' built-in Win + V multi-item clipboard history right out of the box.",
            RequiresAdmin: false,
            IsRecommendedDefault: true),

        new("verbose-boot-messages",
            "Detailed Verbose Windows Boot, Login & Update Status Messages",
            "Boot & OS Polish",
            "Displays exact service and stage names during Windows startup, sign-in, shutdown, and updates instead of a generic spinner.",
            RequiresAdmin: true,
            IsRecommendedDefault: true),

        // 5. Optional Personal Style Preferences (Unchecked by default so 1-Click keeps user's theme/alignment)
        new("dark-mode-everywhere",
            "Force Full Dark Mode for Both Windows System UI & Apps",
            "Taskbar & Menus",
            "Switches both Windows 11 taskbar/menus and desktop apps to Dark Mode in one click (ideal for fresh unactivated or newly installed PCs).",
            RequiresAdmin: false,
            IsRecommendedDefault: false),

        new("taskbar-align-left",
            "Classic Left-Aligned Start Button & Taskbar Icons",
            "Taskbar & Menus",
            "Moves the Windows 11 Start button and pinned taskbar icons to the classic bottom-left corner instead of centered.",
            RequiresAdmin: false,
            IsRecommendedDefault: false)
    ];

    public static IReadOnlyList<ProSetupTweakLiveState> QueryAllLiveStates() =>
        AllTweaks.Select(QuerySingleLiveState).ToList();

    public static ProSetupTweakLiveState QuerySingleLiveState(ProSetupTweakSpec spec) =>
        QuerySingleLiveState(spec.Id);

    public static ProSetupTweakLiveState QuerySingleLiveState(string tweakId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ProSetupTweakLiveState(tweakId, false, "Windows Only");
        }

        try
        {
            switch (tweakId)
            {
                case "show-all-tray-icons":
                {
                    var (promoted, total) = CountPromotedTrayIcons();
                    var autoOn = AppSettingsService.Load().AlwaysPromoteNewTrayIcons;
                    if (total > 0)
                    {
                        int hidden = total - promoted;
                        bool allVisible = hidden == 0;
                        string badge = allVisible
                            ? (autoOn ? $"✓ Active ({total}/{total} visible • Auto)" : $"✓ Active ({total}/{total} visible)")
                            : $"{hidden} of {total} hidden in ^";
                        return new ProSetupTweakLiveState(tweakId, allVisible, badge);
                    }

                    bool legacyAutoOff = ReadRegDword(Registry.CurrentUser, ExplorerRegPath, "EnableAutoTray") == 0;
                    return new ProSetupTweakLiveState(tweakId, legacyAutoOff || autoOn, legacyAutoOff || autoOn ? "✓ Active" : "Stock Overflow");
                }

                case "classic-context-menu":
                {
                    using var key = Registry.CurrentUser.OpenSubKey(ClassicContextMenuInprocKey, writable: false);
                    bool active = key is not null && (key.GetValue(null)?.ToString() ?? string.Empty).Length == 0;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Classic Menu Active" : "Win11 Compact Menu");
                }

                case "end-task-on-taskbar":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, TaskbarDevSettingsRegPath, "TaskbarEndTask") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Active on Taskbar" : "Off (Stock)");
                }

                case "show-file-extensions":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "HideFileExt") == 0;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Extensions Visible" : "Hidden (Stock)");
                }

                case "show-hidden-files":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "Hidden") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Hidden Files Visible" : "Hidden (Stock)");
                }

                case "explorer-open-this-pc":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "LaunchTo") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Opens 'This PC'" : "Opens 'Home'");
                }

                case "enable-long-paths":
                {
                    bool active = ReadRegDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ >260 Chars Enabled" : "260-Char Limit");
                }

                case "raw-mouse":
                {
                    bool active = IsRawMouseCurrentlyActive();
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ 1:1 Raw Aim Active" : "Accel On (Stock)");
                }

                case "disable-sticky-keys-hotkey":
                {
                    var flagsStr = ReadRegString(Registry.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags");
                    bool active = int.TryParse(flagsStr, out int flags) && (flags & 0x00000004) == 0;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ 5x-Shift Blocked" : "Hotkey Enabled");
                }

                case "local-only-start-search":
                {
                    bool polOff = ReadRegDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions") == 1;
                    bool bingOff = ReadRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled") == 0;
                    bool active = polOff || bingOff;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Local Search Only" : "Bing Web Enabled");
                }

                case "disable-setup-nags-ads":
                {
                    bool scoobeOff = ReadRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled") == 0;
                    bool irisOff = ReadRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "Start_IrisRecommendations") == 0;
                    bool active = scoobeOff && irisOff;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Nags & Ads Blocked" : "Stock Prompts");
                }

                case "clipboard-history":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, @"Software\Microsoft\Clipboard", "EnableClipboardHistory") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Win+V Enabled" : "Off (Stock)");
                }

                case "verbose-boot-messages":
                {
                    bool active = ReadRegDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus") == 1;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Verbose Status On" : "Off (Stock)");
                }

                case "dark-mode-everywhere":
                {
                    bool appsDark = ReadRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme") == 0;
                    bool sysDark = ReadRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme") == 0;
                    bool active = appsDark && sysDark;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Full Dark Mode" : "Light / Mixed");
                }

                case "taskbar-align-left":
                {
                    bool active = ReadRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "TaskbarAl") == 0;
                    return new ProSetupTweakLiveState(tweakId, active, active ? "✓ Left-Aligned" : "Centered (Win11)");
                }

                default:
                    return new ProSetupTweakLiveState(tweakId, false, "Unknown");
            }
        }
        catch
        {
            return new ProSetupTweakLiveState(tweakId, false, "Stock");
        }
    }

    private static readonly RegistryValueSpec[] ProSetupUndoSpecs =
    [
        new("HKCU", ExplorerAdvancedRegPath, "HideFileExt"),
        new("HKCU", ExplorerAdvancedRegPath, "Hidden"),
        new("HKCU", ExplorerAdvancedRegPath, "LaunchTo"),
        new("HKCU", ExplorerAdvancedRegPath, "TaskbarAl"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme"),
        new("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus")
    ];

    public static void EnsureInitialBaselineCaptured()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (TweakUndoSnapshotService.TryLoadLatest("ProWindowsSetup_Baseline") is null)
        {
            TweakUndoSnapshotService.CaptureAndSave("ProWindowsSetup_Baseline", ProSetupUndoSpecs);
        }
    }

    public static async Task<IReadOnlyList<ProSetupActionResult>> ApplyTweaksAsync(
        IEnumerable<string> tweakIds,
        bool enable,
        bool restartExplorerIfNeeded = false,
        IProgress<ProSetupActionResult>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var ids = tweakIds.ToList();
        return await Task.Run(() =>
        {
            EnsureInitialBaselineCaptured();

            if (enable)
            {
                // Capture exact pre-tweak registry values before modifying so Revert restores prior theme/settings accurately
                var undoPath = TweakUndoSnapshotService.CaptureAndSave("ProWindowsSetup", ProSetupUndoSpecs);
                if (!string.IsNullOrWhiteSpace(undoPath))
                {
                    LiveTerminalBus.Info($"Saved Pro Setup pre-tweak undo snapshot to '{undoPath}'.");
                }
            }

            var results = new List<ProSetupActionResult>(ids.Count);
            bool anyExplorerRestartTweakChanged = false;

            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var spec = AllTweaks.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                bool wasActive = QuerySingleLiveState(id).IsActive;

                var res = SetSingleTweakState(id, enable);
                results.Add(res);
                progress?.Report(res);

                if (res.Succeeded && spec is { RequiresExplorerRestart: true } && wasActive != enable)
                {
                    anyExplorerRestartTweakChanged = true;
                }
            }

            BroadcastShellRefresh();

            if (restartExplorerIfNeeded && anyExplorerRestartTweakChanged)
            {
                RestartWindowsExplorerCleanly();
            }

            Win11DebloatService.AppendPersistentLog(
                enable ? "Pro Windows Setup — Apply" : "Pro Windows Setup — Revert",
                results.Select(r => $"[{(r.Succeeded ? "OK" : "WARN")}] {r.Title}: {r.Detail}"));

            return (IReadOnlyList<ProSetupActionResult>)results;
        }, cancellationToken);
    }

    public static ProSetupActionResult SetSingleTweakState(string tweakId, bool enable)
    {
        var spec = AllTweaks.FirstOrDefault(t => t.Id.Equals(tweakId, StringComparison.OrdinalIgnoreCase));
        var title = spec?.Title ?? tweakId;

        if (!OperatingSystem.IsWindows())
        {
            return new ProSetupActionResult(tweakId, title, false, false, "Only supported on Windows.");
        }

        try
        {
            switch (tweakId)
            {
                case "show-all-tray-icons":
                {
                    var detail = SetAlwaysShowAllTrayIcons(enable);
                    return new ProSetupActionResult(tweakId, title, true, enable, detail);
                }

                case "classic-context-menu":
                {
                    if (enable)
                    {
                        using var key = Registry.CurrentUser.CreateSubKey(ClassicContextMenuInprocKey, writable: true)
                            ?? throw new UnauthorizedAccessException("Cannot create Classic Context Menu CLSID key.");
                        key.SetValue(null, string.Empty, RegistryValueKind.String);
                        return new ProSetupActionResult(tweakId, title, true, true, "Enabled classic full right-click context menu.");
                    }
                    else
                    {
                        Registry.CurrentUser.DeleteSubKeyTree(ClassicContextMenuClsidKey, throwOnMissingSubKey: false);
                        return new ProSetupActionResult(tweakId, title, true, false, "Restored modern Windows 11 compact right-click menu.");
                    }
                }

                case "end-task-on-taskbar":
                {
                    WriteRegDword(Registry.CurrentUser, TaskbarDevSettingsRegPath, "TaskbarEndTask", enable ? 1 : 0);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Enabled 'End task' on taskbar right-click menus (live immediately)." : "Disabled taskbar 'End task' menu item.");
                }

                case "show-file-extensions":
                {
                    WriteRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "HideFileExt", enable ? 0 : 1);
                    BroadcastShellRefresh();
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "File extensions are now always shown in File Explorer." : "Restored Windows default (hide known file extensions).");
                }

                case "show-hidden-files":
                {
                    WriteRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "Hidden", enable ? 1 : 2);
                    BroadcastShellRefresh();
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Hidden files & folders (AppData, .git, etc.) are now visible." : "Hidden files & folders set back to hidden.");
                }

                case "explorer-open-this-pc":
                {
                    WriteRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "LaunchTo", enable ? 1 : 2);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "File Explorer (Win+E) now opens directly to 'This PC' drives." : "File Explorer now opens to 'Home'.");
                }

                case "enable-long-paths":
                {
                    WriteRegDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", enable ? 1 : 0);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Unlocked Win32 file paths longer than 260 characters." : "Restored legacy 260-character path limit.");
                }

                case "raw-mouse":
                {
                    SetRawMouseInput(disableAcceleration: enable);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Disabled Mouse Acceleration live via SPI_SETMOUSE (1:1 Raw Aim active immediately!)." : "Restored stock Windows Enhance Pointer Precision.");
                }

                case "disable-sticky-keys-hotkey":
                {
                    SetStickyAndFilterKeysHotkeysDisabled(disablePopupHotkeys: enable);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Disabled 5x-Shift Sticky Keys & Filter Keys popup hotkeys live." : "Re-enabled stock Sticky Keys & Filter Keys hotkeys.");
                }

                case "local-only-start-search":
                {
                    if (enable)
                    {
                        WriteRegDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
                        WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0);
                        return new ProSetupActionResult(tweakId, title, true, true, "Disabled Bing web results in Start Menu for instant local search.");
                    }
                    else
                    {
                        DeleteRegValueSafe(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions");
                        WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 1);
                        return new ProSetupActionResult(tweakId, title, true, false, "Re-enabled Bing web search suggestions in Start Menu.");
                    }
                }

                case "disable-setup-nags-ads":
                {
                    int val = enable ? 0 : 1;
                    WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", val);
                    WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", val);
                    WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", val);
                    WriteRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "Start_IrisRecommendations", val);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Disabled post-update 'Finish setting up your PC' nag screens & Start Menu ads." : "Restored stock Windows welcome tips & recommendations.");
                }

                case "clipboard-history":
                {
                    WriteRegDword(Registry.CurrentUser, @"Software\Microsoft\Clipboard", "EnableClipboardHistory", enable ? 1 : 0);
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Enabled multi-item Clipboard History (Win + V)." : "Disabled multi-item Clipboard History.");
                }

                case "verbose-boot-messages":
                {
                    if (enable)
                    {
                        WriteRegDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus", 1);
                        return new ProSetupActionResult(tweakId, title, true, true, "Enabled verbose Windows boot, sign-in, and update status messages.");
                    }
                    else
                    {
                        DeleteRegValueSafe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus");
                        return new ProSetupActionResult(tweakId, title, true, false, "Restored compact Windows boot/update spinner.");
                    }
                }

                case "dark-mode-everywhere":
                {
                    EnsureInitialBaselineCaptured();
                    const string themeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

                    if (enable)
                    {
                        // Capture exact pre-enable theme state right before enabling Dark Mode Everywhere
                        TweakUndoSnapshotService.CaptureAndSave("ProWindowsSetup_dark_mode",
                        [
                            new RegistryValueSpec("HKCU", themeSubKey, "AppsUseLightTheme"),
                            new RegistryValueSpec("HKCU", themeSubKey, "SystemUsesLightTheme")
                        ]);

                        WriteRegDword(Registry.CurrentUser, themeSubKey, "AppsUseLightTheme", 0);
                        WriteRegDword(Registry.CurrentUser, themeSubKey, "SystemUsesLightTheme", 0);
                        BroadcastShellRefresh();
                        return new ProSetupActionResult(tweakId, title, true, true,
                            "Enabled Dark Mode across Windows System UI and Apps.");
                    }

                    // Reverting: restore user's exact pre-tweak theme (never blindly force Light Mode if Dark Mode was already active!)
                    var priorSnap = TweakUndoSnapshotService.TryLoadLatest("ProWindowsSetup_dark_mode")
                                    ?? TweakUndoSnapshotService.TryLoadLatest("ProWindowsSetup")
                                    ?? TweakUndoSnapshotService.TryLoadLatest("ProWindowsSetup_Baseline");

                    var themeEntries = priorSnap?.Entries
                        .Where(e => e.SubKeyPath.Equals(themeSubKey, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (themeEntries is { Count: > 0 })
                    {
                        TweakUndoSnapshotService.RestoreSnapshot(new TweakUndoSnapshot("ProWindowsSetup_dark_mode", priorSnap!.CapturedUtc, themeEntries));
                        BroadcastShellRefresh();
                        var nowDark = QuerySingleLiveState(tweakId).IsActive;
                        return new ProSetupActionResult(tweakId, title, true, nowDark,
                            nowDark
                                ? "Preserved Dark Mode — Dark Mode was already enabled on Windows before WAOM applied this tweak."
                                : "Restored your original pre-tweak Windows theme.");
                    }

                    WriteRegDword(Registry.CurrentUser, themeSubKey, "AppsUseLightTheme", 1);
                    WriteRegDword(Registry.CurrentUser, themeSubKey, "SystemUsesLightTheme", 1);
                    BroadcastShellRefresh();
                    return new ProSetupActionResult(tweakId, title, true, false,
                        "Switched Windows System UI and Apps to Light Mode.");
                }

                case "taskbar-align-left":
                {
                    WriteRegDword(Registry.CurrentUser, ExplorerAdvancedRegPath, "TaskbarAl", enable ? 0 : 1);
                    BroadcastShellRefresh();
                    return new ProSetupActionResult(tweakId, title, true, enable,
                        enable ? "Aligned Start button and taskbar icons to the left." : "Centered Start button and taskbar icons.");
                }

                default:
                    return new ProSetupActionResult(tweakId, title, false, false, "Unknown tweak ID.");
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new ProSetupActionResult(tweakId, title, false, QuerySingleLiveState(tweakId).IsActive,
                "Requires Administrator privileges (click 'Admin' in sidebar).");
        }
        catch (Exception ex)
        {
            return new ProSetupActionResult(tweakId, title, false, QuerySingleLiveState(tweakId).IsActive, ex.Message);
        }
    }

    // =========================================================================
    // Windows 11 NotifyIconSettings Tray Promoter & Zero-CPU Auto-Watcher
    // =========================================================================

    public static string GetTrayBackupFilePath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "tray_icons_backup.json");

    public static void InitializeFromSettingsOnStartup(AppSettings? settings = null)
    {
        if (!OperatingSystem.IsWindows()) return;

        var cfg = settings ?? AppSettingsService.Load();
        if (!cfg.AlwaysPromoteNewTrayIcons)
        {
            return;
        }

        try
        {
            WriteRegDword(Registry.CurrentUser, ExplorerRegPath, "EnableAutoTray", 0);
            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: true);
            if (root is not null)
            {
                PromoteIconsInRegistryKey(root);
            }

            EnsureLiveTrayAutoPromoterRunning();
        }
        catch { }
    }

    public static string SetAlwaysShowAllTrayIcons(bool enable)
    {
        if (enable)
        {
            WriteRegDword(Registry.CurrentUser, ExplorerRegPath, "EnableAutoTray", 0);

            int promotedNow = 0;
            int total = 0;
            using (var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: true))
            {
                if (root is not null)
                {
                    var (p, t, originals) = PromoteIconsInRegistryKey(root);
                    promotedNow = p;
                    total = t;
                    SaveTrayBackupIfNotExists(originals);
                }
            }

            var curSettings = AppSettingsService.Load();
            if (!curSettings.AlwaysPromoteNewTrayIcons)
            {
                AppSettingsService.Save(curSettings with { AlwaysPromoteNewTrayIcons = true });
            }

            EnsureLiveTrayAutoPromoterRunning();
            return total > 0
                ? $"Promoted {promotedNow} hidden tray icon(s) ({total}/{total} tray icons now visible on taskbar + auto-promoting new apps)!"
                : "Enabled Always Show All System Tray Icons (auto-promoting new apps).";
        }
        else
        {
            StopLiveTrayAutoPromoter();

            var curSettings = AppSettingsService.Load();
            if (curSettings.AlwaysPromoteNewTrayIcons)
            {
                AppSettingsService.Save(curSettings with { AlwaysPromoteNewTrayIcons = false });
            }

            WriteRegDword(Registry.CurrentUser, ExplorerRegPath, "EnableAutoTray", 1);

            int restored = RestoreTrayIconsFromBackup();
            if (curSettings.CloseButtonMinimizesToTray)
            {
                PromoteOwnTrayIconInWindows11();
            }

            return restored > 0
                ? $"Restored original per-icon overflow visibility across {restored} tray icon(s)."
                : "Restored Windows default tray overflow behavior.";
        }
    }

    /// <summary>
    /// Promotes all subkeys inside a <c>NotifyIconSettings</c>-shaped registry key to <c>IsPromoted = 1</c>
    /// and returns the pre-modification map for non-destructive undo. Public for isolated registry unit testing.
    /// </summary>
    public static (int PromotedNow, int TotalIcons, Dictionary<string, int> OriginalValues) PromoteIconsInRegistryKey(RegistryKey notifyIconsRoot)
    {
        int promotedNow = 0;
        int total = 0;
        var originals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var subName in notifyIconsRoot.GetSubKeyNames())
        {
            try
            {
                using var sub = notifyIconsRoot.OpenSubKey(subName, writable: true);
                if (sub is null) continue;

                total++;
                int cur = sub.GetValue("IsPromoted") is int iv ? iv : 0;
                originals[subName] = cur;

                if (cur != 1)
                {
                    sub.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                    promotedNow++;
                }
            }
            catch { }
        }

        return (promotedNow, total, originals);
    }

    public static int RestoreIconsInRegistryKey(RegistryKey notifyIconsRoot, IReadOnlyDictionary<string, int> backupMap)
    {
        int restored = 0;
        foreach (var subName in notifyIconsRoot.GetSubKeyNames())
        {
            try
            {
                using var sub = notifyIconsRoot.OpenSubKey(subName, writable: true);
                if (sub is null) continue;

                int targetVal = backupMap.TryGetValue(subName, out int saved) ? saved : 0;
                sub.SetValue("IsPromoted", targetVal, RegistryValueKind.DWord);
                restored++;
            }
            catch { }
        }
        return restored;
    }

    public static (int PromotedCount, int TotalCount) CountPromotedTrayIcons()
    {
        int promoted = 0;
        int total = 0;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: false);
            if (root is null) return (0, 0);

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var sub = root.OpenSubKey(subName, writable: false);
                    if (sub is null) continue;
                    total++;
                    if (sub.GetValue("IsPromoted") is int iv && iv == 1)
                    {
                        promoted++;
                    }
                }
                catch { }
            }
        }
        catch { }

        return (promoted, total);
    }

    /// <summary>
    /// Ensures WAOM's own system tray icon is visible directly on the Windows 11 taskbar (never hidden inside '^').
    /// </summary>
    public static void PromoteOwnTrayIconInWindows11(string executableFileName = "WAOM.exe")
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            var currentExeName = Path.GetFileName(Environment.ProcessPath);
            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: false);
            if (root is null) return;

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var subRead = root.OpenSubKey(subName, writable: false);
                    var exePath = subRead?.GetValue("ExecutablePath")?.ToString();
                    if (string.IsNullOrWhiteSpace(exePath)) continue;

                    bool matches = exePath.EndsWith("\\" + executableFileName, StringComparison.OrdinalIgnoreCase) ||
                                   exePath.Equals(executableFileName, StringComparison.OrdinalIgnoreCase) ||
                                   (!string.IsNullOrWhiteSpace(currentExeName) &&
                                    exePath.EndsWith("\\" + currentExeName, StringComparison.OrdinalIgnoreCase));

                    if (!matches) continue;

                    if (subRead?.GetValue("IsPromoted") is int cur && cur == 1)
                    {
                        continue;
                    }

                    using var subWrite = Registry.CurrentUser.OpenSubKey($@"{NotifyIconSettingsRegPath}\{subName}", writable: true);
                    subWrite?.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                }
                catch { }
            }
        }
        catch { }
    }

    public static void EnsureLiveTrayAutoPromoterRunning()
    {
        if (!OperatingSystem.IsWindows()) return;

        lock (WatcherLock)
        {
            if (_trayWatcherCts is not null) return;
            var cts = new CancellationTokenSource();
            _trayWatcherCts = cts;
            _ = Task.Run(() => RunTraySubkeyNotifyLoopAsync(cts.Token), cts.Token);
        }
    }

    public static void StopLiveTrayAutoPromoter()
    {
        lock (WatcherLock)
        {
            if (_trayWatcherCts is null) return;
            try { _trayWatcherCts.Cancel(); } catch { }
            try { _trayWatcherCts.Dispose(); } catch { }
            _trayWatcherCts = null;
        }
    }

    private static async Task RunTraySubkeyNotifyLoopAsync(CancellationToken ct)
    {
        if (RegOpenKeyExW(HKEY_CURRENT_USER, NotifyIconSettingsRegPath, 0, KEY_NOTIFY | KEY_READ, out nint hKey) != 0 || hKey == nint.Zero)
        {
            return;
        }

        using var regEvent = new AutoResetEvent(false);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int rc = RegNotifyChangeKeyValue(
                    hKey,
                    bWatchSubtree: false,
                    dwNotifyFilter: REG_NOTIFY_CHANGE_NAME,
                    hEvent: regEvent.SafeWaitHandle.DangerousGetHandle(),
                    fAsynchronous: true);

                if (rc != 0)
                {
                    break;
                }

                int signaled = WaitHandle.WaitAny([regEvent, ct.WaitHandle]);
                if (signaled != 0 || ct.IsCancellationRequested)
                {
                    break;
                }

                // Wait 350ms so Explorer finishes writing ExecutablePath & initial IsPromoted=0 on the new subkey
                await Task.Delay(350, ct).ConfigureAwait(false);

                using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: true);
                if (root is not null)
                {
                    PromoteIconsInRegistryKey(root);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static void SaveTrayBackupIfNotExists(Dictionary<string, int> originals)
    {
        try
        {
            if (originals.Count == 0) return;
            var path = GetTrayBackupFilePath();
            if (File.Exists(path)) return;

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(originals, BackupManifest.JsonOptions), Encoding.UTF8);
        }
        catch { }
    }

    private static int RestoreTrayIconsFromBackup()
    {
        try
        {
            var path = GetTrayBackupFilePath();
            Dictionary<string, int> backup = [];
            if (File.Exists(path))
            {
                backup = JsonSerializer.Deserialize<Dictionary<string, int>>(
                    File.ReadAllText(path, Encoding.UTF8),
                    BackupManifest.JsonOptions) ?? [];
                try { File.Delete(path); } catch { }
            }

            using var root = Registry.CurrentUser.OpenSubKey(NotifyIconSettingsRegPath, writable: true);
            if (root is null) return 0;

            return RestoreIconsInRegistryKey(root, backup);
        }
        catch
        {
            return 0;
        }
    }

    // =========================================================================
    // Live Win32 Input, Accessibility & Shell Helpers
    // =========================================================================

    public static bool IsRawMouseCurrentlyActive()
    {
        var speed = ReadRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed");
        var t1 = ReadRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1");
        var t2 = ReadRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2");
        return speed == "0" && t1 == "0" && t2 == "0";
    }

    public static void SetRawMouseInput(bool disableAcceleration)
    {
        string speed = disableAcceleration ? "0" : "1";
        string t1 = disableAcceleration ? "0" : "6";
        string t2 = disableAcceleration ? "0" : "10";

        WriteRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", speed);
        WriteRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", t1);
        WriteRegString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", t2);

        int[] mouseParams = disableAcceleration ? [0, 0, 0] : [6, 10, 1];
        SystemParametersInfoMouse(SPI_SETMOUSE, 0, mouseParams, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
    }

    public static void SetStickyAndFilterKeysHotkeysDisabled(bool disablePopupHotkeys)
    {
        uint stickyFlags = disablePopupHotkeys ? 506u : 510u;
        uint filterFlags = disablePopupHotkeys ? 122u : 126u;
        uint toggleFlags = disablePopupHotkeys ? 58u : 62u;

        WriteRegString(Registry.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags", stickyFlags.ToString());
        WriteRegString(Registry.CurrentUser, @"Control Panel\Accessibility\Keyboard Response", "Flags", filterFlags.ToString());
        WriteRegString(Registry.CurrentUser, @"Control Panel\Accessibility\ToggleKeys", "Flags", toggleFlags.ToString());

        var sk = new STICKYKEYS { cbSize = (uint)Marshal.SizeOf<STICKYKEYS>(), dwFlags = stickyFlags };
        SystemParametersInfoStickyKeys(SPI_SETSTICKYKEYS, sk.cbSize, ref sk, SPIF_SENDCHANGE);
    }

    public static void BroadcastShellRefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nint.Zero, nint.Zero);
            SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, nint.Zero, "ShellState", SMTO_ABORTIFHUNG, 1000, out _);
            SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, nint.Zero, "ImmersiveColorSet", SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch { }
    }

    public static void RestartWindowsExplorerCleanly()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            LiveTerminalBus.Command("Restarting explorer.exe to activate Windows shell/context-menu changes...");
            foreach (var proc in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(2500);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            Thread.Sleep(350);
            if (Process.GetProcessesByName("explorer").Length == 0)
            {
                var winExplorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(winExplorer) { UseShellExecute = true });
            }
            LiveTerminalBus.Success("Windows Explorer restarted cleanly.");
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Explorer refresh warning: {ex.Message}");
        }
    }

    private static int? ReadRegDword(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) is int iv ? iv : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadRegString(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static void WriteRegDword(RegistryKey root, string subKey, string valueName, int value)
    {
        using var key = root.CreateSubKey(subKey, writable: true)
            ?? throw new UnauthorizedAccessException($"Cannot write to {subKey}");
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }

    private static void WriteRegString(RegistryKey root, string subKey, string valueName, string value)
    {
        using var key = root.CreateSubKey(subKey, writable: true)
            ?? throw new UnauthorizedAccessException($"Cannot write to {subKey}");
        key.SetValue(valueName, value, RegistryValueKind.String);
    }

    private static void DeleteRegValueSafe(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch { }
    }

    // =========================================================================
    // Win32 Interop
    // =========================================================================

    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    private static readonly nint HWND_BROADCAST = new(0xFFFF);

    private const uint KEY_NOTIFY = 0x0010;
    private const uint KEY_READ = 0x20019;
    private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;

    private const uint SPI_SETMOUSE = 0x0004;
    private const uint SPI_SETSTICKYKEYS = 0x003B;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct STICKYKEYS
    {
        public uint cbSize;
        public uint dwFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(nint hKey, [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree, uint dwNotifyFilter, nint hEvent, [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoMouse(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoStickyKeys(uint uiAction, uint uiParam, ref STICKYKEYS pvParam, uint fWinIni);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, nint dwItem1, nint dwItem2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint Msg, nint wParam, string lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);
}
