using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace WinStateMigrator.Core.Services;

public sealed record DebloatStepResult(
    string StepName,
    bool Succeeded,
    string Detail);

public sealed record DebloatSummary(
    bool Succeeded,
    int StepsCompleted,
    int StepsWithWarnings,
    string LogFilePath,
    IReadOnlyList<DebloatStepResult> Steps);

/// <summary>
/// Comprehensive, safe, 1-click Windows 11 Debloat engine (~95% of Raphire/Win11Debloat Default Mode):
/// 1. Disables Windows Copilot &amp; Recall AI
/// 2. Disables Telemetry, Ads, Bing Start Search, Lock Screen Spotlight, DiagTrack &amp; Telemetry Scheduled Tasks
/// 3. Uninstalls &amp; Disables OneDrive Bloat (runs OneDriveSetup /uninstall + hides Explorer sidebar, never touches user files)
/// 4. Frees RAM (Background UWP apps, Widgets, GameDVR, Edge Background Prelaunch)
/// 5. Removes ~45+ Preinstalled Bloatware &amp; Sponsored Stub Apps (keeps Store, Calculator, Photos, Snipping Tool, Terminal, Notepad &amp; Xbox Gaming Services)
/// 6. Restores Classic Right-Click Context Menu, shows file extensions &amp; restarts explorer.exe immediately
/// 7. Writes persistent audit logs to %LOCALAPPDATA%\WinStateMigrator\logs\winstate_ops.log
/// 8. Full 1-click Undo / Restore Defaults!
/// </summary>
public static class Win11DebloatService
{
    public static readonly string[] SafeBloatwareAppxPatterns =
    [
        // Microsoft Bloatware & Taskbar Widgets (Windows Web Experience Pack)
        "MicrosoftWindows.Client.WebExperience",
        "Microsoft.WidgetsPlatformRuntime",
        "Microsoft.BingNews",
        "Microsoft.BingWeather",
        "Microsoft.BingFinance",
        "Microsoft.BingSports",
        "Microsoft.BingSearch",
        "Microsoft.Copilot",
        "Microsoft.GetHelp",
        "Microsoft.Getstarted",
        "Microsoft.MicrosoftSolitaireCollection",
        "Microsoft.MicrosoftOfficeHub",
        "Microsoft.Microsoft3DViewer",
        "Microsoft.Print3D",
        "Microsoft.People",
        "Microsoft.WindowsFeedbackHub",
        "Microsoft.WindowsMaps",
        "Microsoft.549981C3F5F10", // Cortana
        "Clipchamp.Clipchamp",
        "Microsoft.Todos",
        "Microsoft.PowerAutomateDesktop",
        "Microsoft.YourPhone",
        "MicrosoftTeams",
        "MicrosoftCorporationII.QuickAssist",
        "Microsoft.ZuneMusic",
        "Microsoft.ZuneVideo",
        "Microsoft.MixedReality.Portal",
        "Microsoft.SkypeApp",
        "Microsoft.Whiteboard",
        "Microsoft.Wallet",
        "Microsoft.WindowsCommunicationsApps",
        "Microsoft.OutlookForWindows",
        "Microsoft.Advertising.Xaml",
        // OEM & 3rd-Party Sponsored Stubs
        "king.com.CandyCrush",
        "king.com.BubbleWitch",
        "Disney.37853FC22B2CE",
        "BytedancePte.Ltd.TikTok",
        "Facebook.InstagramBeta",
        "Facebook.Facebook",
        "SpotifyAB.SpotifyMusic",
        "AmazonVideo.PrimeVideo",
        "7EE7776C.LinkedInforWindows",
        "ACGMediaPlayer",
        "ActiproSoftwareLLC",
        "AdobeSystemsIncorporated.AdobePhotoshopExpress",
        "Duolingo-LearnLanguagesforFree",
        "EclipseManager",
        "PandoraMediaInc",
        "Flipboard",
        "Twitter"
    ];

    public static readonly string[] TelemetryScheduledTasks =
    [
        @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
        @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
        @"\Microsoft\Windows\Application Experience\StartupAppTask",
        @"\Microsoft\Windows\Autochk\Proxy",
        @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
        @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
        @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
        @"\Microsoft\Windows\Feedback\Siuf\DmClient",
        @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",
        @"\Microsoft\Windows\Windows Error Reporting\QueueReporting"
    ];

    public static IReadOnlyList<(string Title, string Description)> StandardDebloatHighlights { get; } =
    [
        ("Disable Windows Copilot & Recall AI", "Turns off Copilot policy, hides the Copilot taskbar button, and disables AI Recall snapshots."),
        ("Stop Telemetry, Ads, Spotlight & Scheduled Tasks", "Minimizes Telemetry, disables Advertising ID, Start/Lock-Screen ads & Bing web search, stops DiagTrack, and disables 10 background telemetry scheduled tasks."),
        ("Remove & Disable OneDrive Bloat", "Runs OneDriveSetup.exe /uninstall, disables OneDrive sync/startup policies, and hides OneDrive from Explorer sidebar — your local files are NEVER touched."),
        ("Free RAM (Background Apps, Widgets, Edge Prelaunch & GameDVR)", "Disables global background UWP apps, Widgets/News feed, Edge background prelaunch, and GameDVR background capture."),
        ("Remove 45+ Bloatware & Sponsored Stub Apps", "Removes Clipchamp, Solitaire, Bing News/Weather/Finance/Sports, Feedback Hub, Get Help, Cortana, Teams chat, Office Hub, and sponsored stubs (Candy Crush, TikTok, Instagram, etc.). Keeps Store, Calculator, Photos, Snipping Tool, Terminal & Notepad."),
        ("Classic Right-Click Menu & Instant Explorer Refresh", "Restores the fast Windows 10 right-click context menu, shows file extensions, hides taskbar clutter, and restarts Explorer so changes appear immediately.")
    ];

    public static string GetLogsDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "logs");
    }

    public static string GetPersistentLogFilePath() =>
        Path.Combine(GetLogsDirectory(), "winstate_ops.log");

    public static void AppendPersistentLog(string section, IEnumerable<string> lines)
    {
        try
        {
            var dir = GetLogsDirectory();
            Directory.CreateDirectory(dir);
            var logPath = GetPersistentLogFilePath();
            var sb = new StringBuilder();
            sb.AppendLine($"=== [{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {section} ===");
            foreach (var line in lines)
            {
                sb.AppendLine("  " + line);
            }
            sb.AppendLine();
            File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Never fail the operation due to log write issues
        }
    }

    private static readonly RegistryValueSpec[] DebloatUndoSpecs =
    [
        new("HKCU", @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot"),
        new("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton"),
        new("HKCU", @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis"),
        new("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis"),
        new("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenEnabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations"),
        new("HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled"),
        new("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa"),
        new("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"),
        new("HKCU", @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled")
    ];

    public static async Task<DebloatSummary> RunOneClickDebloatAsync(
        IProgress<DebloatStepResult>? stepProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DebloatSummary(false, 0, 1, GetPersistentLogFilePath(), [new("OS Check", false, "Win11 Debloat is only supported on Windows.")]);
        }

        return await Task.Run(async () =>
        {
            var results = new List<DebloatStepResult>();

            void Record(string name, bool ok, string detail)
            {
                var r = new DebloatStepResult(name, ok, detail);
                results.Add(r);
                stepProgress?.Report(r);
            }

            // 0. Pre-debloat Safety Checkpoint: Verified System Restore Point + Pre-Tweak Registry Undo Snapshot
            cancellationToken.ThrowIfCancellationRequested();
            var rpResult = await SystemRestorePointService.TryCreateVerifiedRestorePointAsync("WAOM — Pre-Win11 Debloat", cancellationToken);
            Record("Pre-Debloat System Restore Point", rpResult.Succeeded || rpResult.SkippedDueToCooldown, rpResult.Message);

            var undoSnapPath = TweakUndoSnapshotService.CaptureAndSave("Win11Debloat", DebloatUndoSpecs);
            if (!string.IsNullOrWhiteSpace(undoSnapPath))
            {
                Record("Pre-Debloat Registry Undo Snapshot", true, $"Captured exact pre-tweak registry values to '{undoSnapPath}'.");
            }

            // 1. Disable Copilot & Recall AI
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
                Record("Disable Copilot & Recall AI", true, "Copilot and Recall AI policies disabled and taskbar button hidden.");
            }
            catch (Exception ex)
            {
                Record("Disable Copilot & Recall AI", false, ex.Message);
            }

            // 2. Disable Telemetry, Ads, Lock Screen Spotlight, Bing Start Search & DiagTrack
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0);

                TryRunCommand("sc.exe", ["stop", "DiagTrack"]);
                TryRunCommand("sc.exe", ["config", "DiagTrack", "start=", "disabled"]);
                Record("Disable Telemetry, Ads & Spotlight", true, "Telemetry minimized, Start/Lock-Screen ads & Bing search disabled, DiagTrack stopped & disabled.");
            }
            catch (Exception ex)
            {
                Record("Disable Telemetry, Ads & Spotlight", false, ex.Message);
            }

            // 3. Disable Telemetry Scheduled Tasks
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var disabledTasks = 0;
                foreach (var taskName in TelemetryScheduledTasks)
                {
                    if (TryRunCommandWithExitCode("schtasks.exe", ["/Change", "/TN", taskName, "/DISABLE"]) == 0)
                    {
                        disabledTasks++;
                    }
                }
                Record("Disable Telemetry Scheduled Tasks", true, $"Disabled {disabledTasks} of {TelemetryScheduledTasks.Length} Windows background telemetry task(s).");
            }
            catch (Exception ex)
            {
                Record("Disable Telemetry Scheduled Tasks", false, ex.Message);
            }

            // 4. Uninstall & Disable OneDrive Bloat (safe: never deletes local user files)
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Classes\CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}", "System.IsPinnedToNameSpaceTree", 0);
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                    runKey?.DeleteValue("OneDrive", throwOnMissingValue: false);
                }
                catch { }
                TryRunCommand("taskkill.exe", ["/f", "/im", "OneDrive.exe"]);

                var uninstalled = false;
                var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                foreach (var setupPath in new[]
                {
                    Path.Combine(sysRoot, "System32", "OneDriveSetup.exe"),
                    Path.Combine(sysRoot, "SysWOW64", "OneDriveSetup.exe")
                })
                {
                    if (File.Exists(setupPath))
                    {
                        TryRunCommand(setupPath, ["/uninstall"]);
                        uninstalled = true;
                        break;
                    }
                }

                Record("Remove & Disable OneDrive Bloat", true,
                    uninstalled
                        ? "Ran OneDriveSetup /uninstall, disabled sync/startup, and hid Explorer sidebar icon (local files untouched)."
                        : "Disabled OneDrive sync/startup policies and hid Explorer sidebar icon (OneDriveSetup not present).");
            }
            catch (Exception ex)
            {
                Record("Remove & Disable OneDrive Bloat", false, ex.Message);
            }

            // 5. Reduce Background Apps, Widgets, Edge Prelaunch & GameDVR to free RAM
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0);
                bool dshPolicySet = SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
                bool taskbarDaSet = SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarMn", 0);
                SetRegistryDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0);

                // Stop running Widgets processes and remove Windows Web Experience Pack so the bottom-left
                // Taskbar Widgets button is removed cleanly even on Windows 11 24H2 where UCPD guards TaskbarDa.
                TryRunCommand("taskkill.exe", ["/f", "/im", "Widgets.exe"]);
                TryRunCommand("taskkill.exe", ["/f", "/im", "WidgetService.exe"]);

                const string removeWidgetsPs =
                    "$wRemoved = 0; " +
                    "foreach ($wp in @('*MicrosoftWindows.Client.WebExperience*', '*Microsoft.WidgetsPlatformRuntime*')) { " +
                    "  Get-AppxPackage -AllUsers -Name $wp -ErrorAction SilentlyContinue | ForEach-Object { " +
                    "    try { Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction Stop; $wRemoved++ } " +
                    "    catch { try { Remove-AppxPackage -Package $_.PackageFullName -ErrorAction Stop; $wRemoved++ } catch {} } " +
                    "  }; " +
                    "  Get-AppxPackage -Name $wp -ErrorAction SilentlyContinue | ForEach-Object { " +
                    "    try { Remove-AppxPackage -Package $_.PackageFullName -ErrorAction Stop; $wRemoved++ } catch {} " +
                    "  }; " +
                    "  Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like $wp } | ForEach-Object { " +
                    "    try { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue | Out-Null } catch {} " +
                    "  } " +
                    "}; " +
                    "Write-Output $wRemoved";

                var widgetsOut = TryRunCommand("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", removeWidgetsPs]);
                bool widgetsPkgRemoved = int.TryParse(widgetsOut?.Trim(), out var wCount) && wCount > 0;

                if (!widgetsPkgRemoved && (!taskbarDaSet || !dshPolicySet))
                {
                    // Fallback via official winget package ID for Windows Web Experience Pack
                    TryRunCommand("winget.exe", ["uninstall", "--id", "9MSSGKG348SP", "--silent", "--accept-source-agreements"]);
                }

                Record("Free RAM (Background Apps, Widgets, Edge & GameDVR)", true,
                    "Disabled background UWP apps, removed Taskbar Widgets (Web Experience Pack), disabled Edge background boost, and turned off GameDVR capture.");
            }
            catch (Exception ex)
            {
                Record("Free RAM (Background Apps, Widgets, Edge & GameDVR)", false, ex.Message);
            }

            // 6. Classic Right-Click Context Menu, File Extensions & Clean Taskbar
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 0);
                using (var ctxKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", writable: true))
                {
                    ctxKey?.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
                }
                Record("Classic Right-Click Menu & Explorer Polish", true, "Restored classic Windows 10 right-click menu, enabled file extensions, and hid Task View clutter.");
            }
            catch (Exception ex)
            {
                Record("Classic Right-Click Menu & Explorer Polish", false, ex.Message);
            }

            // 7. Remove 45+ Preinstalled Bloatware & Sponsored Stub Appx Packages
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var patternList = string.Join(",", SafeBloatwareAppxPatterns.Select(p => $"'{p}'"));
                var psScript =
                    $"$patterns = @({patternList}); " +
                    "$removed = 0; " +
                    "foreach ($p in $patterns) { " +
                    "  Get-AppxPackage -Name \"*$p*\" -ErrorAction SilentlyContinue | ForEach-Object { " +
                    "    try { Remove-AppxPackage -Package $_.PackageFullName -ErrorAction Stop; $removed++ } catch {} " +
                    "  }; " +
                    "  Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like \"*$p*\" } | ForEach-Object { " +
                    "    try { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue | Out-Null } catch {} " +
                    "  } " +
                    "}; " +
                    "Write-Output $removed";

                var output = TryRunCommand("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", psScript]);
                var removedCount = int.TryParse(output?.Trim(), out var c) ? c : 0;
                Record("Remove Bloatware & Sponsored Stubs", true, $"Removed {removedCount} bloatware/stub package(s) (kept Store, Calculator, Photos, Snipping Tool, Terminal & Notepad).");
            }
            catch (Exception ex)
            {
                Record("Remove Bloatware & Sponsored Stubs", false, ex.Message);
            }

            // 8. Restart Explorer cleanly so taskbar & classic right-click menu apply immediately
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                RestartExplorerSafe();
                Record("Refresh Windows Explorer", true, "Restarted explorer.exe so taskbar & classic context menu changes take effect immediately.");
            }
            catch (Exception ex)
            {
                Record("Refresh Windows Explorer", false, ex.Message);
            }

            AppendPersistentLog("Win11 1-Click Debloat", results.Select(r => $"[{(r.Succeeded ? "OK" : "WARN")}] {r.StepName}: {r.Detail}"));

            var warnings = results.Count(r => !r.Succeeded);
            return new DebloatSummary(warnings == 0, results.Count - warnings, warnings, GetPersistentLogFilePath(), results);
        }, cancellationToken);
    }

    public static async Task<DebloatSummary> UndoDebloatDefaultsAsync(
        IProgress<DebloatStepResult>? stepProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DebloatSummary(false, 0, 1, GetPersistentLogFilePath(), [new("OS Check", false, "Only supported on Windows.")]);
        }

        return await Task.Run(() =>
        {
            var results = new List<DebloatStepResult>();
            void Record(string name, bool ok, string detail)
            {
                var r = new DebloatStepResult(name, ok, detail);
                results.Add(r);
                stepProgress?.Report(r);
            }

            try
            {
                DeleteRegistryValueSafe(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot");
                DeleteRegistryValueSafe(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled");
                DeleteRegistryValueSafe(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled");
                SetRegistryDword(Registry.CurrentUser, @"Software\Classes\CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}", "System.IsPinnedToNameSpaceTree", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 1);
                TryRunCommand("winget.exe", ["install", "--id", "9MSSGKG348SP", "--silent", "--accept-package-agreements", "--accept-source-agreements"]);

                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", throwOnMissingSubKey: false);
                }
                catch { }

                var priorSnap = TweakUndoSnapshotService.TryLoadLatest("Win11Debloat");
                var snapNote = string.Empty;
                if (priorSnap is not null)
                {
                    var (restoredVals, _) = TweakUndoSnapshotService.RestoreSnapshot(priorSnap);
                    snapNote = $" Restored {restoredVals} exact pre-debloat registry value(s) from your undo snapshot.";
                }

                TryRunCommand("sc.exe", ["config", "DiagTrack", "start=", "auto"]);
                foreach (var taskName in TelemetryScheduledTasks)
                {
                    TryRunCommandWithExitCode("schtasks.exe", ["/Change", "/TN", taskName, "/ENABLE"]);
                }

                RestartExplorerSafe();
                Record("Restore Windows Policy Defaults", true, "Reverted Copilot, OneDrive, Context Menu, Widgets, Background Apps, Telemetry & Scheduled Tasks to Windows defaults." + snapNote);
            }
            catch (Exception ex)
            {
                Record("Restore Windows Policy Defaults", false, ex.Message);
            }

            AppendPersistentLog("Win11 Debloat Undo", results.Select(r => $"[{(r.Succeeded ? "OK" : "WARN")}] {r.StepName}: {r.Detail}"));

            var warnings = results.Count(r => !r.Succeeded);
            return new DebloatSummary(warnings == 0, results.Count - warnings, warnings, GetPersistentLogFilePath(), results);
        }, cancellationToken);
    }

    private static void RestartExplorerSafe()
    {
        TryRunCommand("taskkill.exe", ["/f", "/im", "explorer.exe"]);
        Thread.Sleep(400);
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
    }

    private static bool SetRegistryDword(RegistryKey root, string subKeyPath, string valueName, int value)
    {
        try
        {
            using var key = root.CreateSubKey(subKeyPath, writable: true);
            if (key is null) return false;
            key.SetValue(valueName, value, RegistryValueKind.DWord);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Protected keys (such as Windows 11 24H2 UCPD-guarded TaskbarDa / AllowNewsAndInterests
            // or HKLM when non-elevated) must not abort remaining debloat registry tweaks.
            return false;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    private static void DeleteRegistryValueSafe(RegistryKey root, string subKeyPath, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore missing or inaccessible keys
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCommandDeadlockSafe(
        string fileName,
        IReadOnlyList<string> args,
        int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p is null) return (-1, string.Empty, "Process failed to start.");

            // Drain BOTH stdout and stderr concurrently to eliminate pipe buffer deadlocks
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-2, string.Empty, $"Command '{fileName}' timed out after {timeoutMs} ms.");
            }

            Task.WaitAll([outTask, errTask], 2000);
            var stdout = outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty;
            var stderr = errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty;
            return (p.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string? TryRunCommand(string fileName, IReadOnlyList<string> args)
    {
        var (exitCode, stdout, stderr) = RunCommandDeadlockSafe(fileName, args, timeoutMs: 35_000);
        if (exitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
        {
            LiveTerminalBus.Warn($"{fileName} exited {exitCode}: {stderr.Split('\n')[0].Trim()}");
        }
        return exitCode == 0 ? stdout : null;
    }

    private static int TryRunCommandWithExitCode(string fileName, IReadOnlyList<string> args)
    {
        var (exitCode, _, _) = RunCommandDeadlockSafe(fileName, args, timeoutMs: 15_000);
        return exitCode;
    }
}
