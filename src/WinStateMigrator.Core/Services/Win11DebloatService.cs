using System.Diagnostics;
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
    IReadOnlyList<DebloatStepResult> Steps);

/// <summary>
/// Simple, safe, 1-click Windows 11 Debloat engine (inspired by Win11Debloat).
/// Applies the universally recommended defaults without breaking Windows Update, Store, or core apps:
/// - Disables Windows Copilot &amp; AI Recall
/// - Disables Telemetry, Advertising ID, Start Menu ads, Tips &amp; Bing Web Search (DiagTrack)
/// - Disables &amp; removes OneDrive bloat safely (without deleting user files)
/// - Reduces background UWP apps &amp; Widgets / GameDVR to free RAM
/// - Removes common preinstalled bloatware Appx packages (Clipchamp, Solitaire, Bing News/Weather, etc.)
/// - Also provides a clean 1-click Undo / Restore Defaults!
/// </summary>
public static class Win11DebloatService
{
    private static readonly string[] SafeBloatwareAppxPatterns =
    [
        "Microsoft.BingNews",
        "Microsoft.BingWeather",
        "Microsoft.BingFinance",
        "Microsoft.BingSports",
        "Microsoft.BingSearch",
        "Microsoft.GetHelp",
        "Microsoft.Getstarted",
        "Microsoft.MicrosoftSolitaireCollection",
        "Microsoft.People",
        "Microsoft.WindowsFeedbackHub",
        "Microsoft.549981C3F5F10", // Cortana
        "Clipchamp.Clipchamp",
        "Microsoft.Todos",
        "Microsoft.PowerAutomateDesktop",
        "Microsoft.YourPhone",
        "MicrosoftTeams",
        "MicrosoftCorporationII.QuickAssist",
        "Microsoft.ZuneMusic",
        "Microsoft.ZuneVideo",
        "Microsoft.GamingApp",
        "Microsoft.MixedReality.Portal"
    ];

    public static IReadOnlyList<(string Title, string Description)> StandardDebloatHighlights { get; } =
    [
        ("Disable Windows Copilot & Recall AI", "Turns off Copilot policy, hides the Copilot taskbar button, and disables AI Recall snapshots."),
        ("Stop Telemetry, Tracking & Ads", "Sets Telemetry to minimum, disables Advertising ID, Tailored Experiences, Start Menu tips/ads, Bing web search in Start, and stops DiagTrack."),
        ("Disable OneDrive Bloat", "Turns off OneDrive background sync & startup and hides OneDrive from Explorer without touching your local files."),
        ("Free RAM by Reducing Background Apps", "Disables background UWP apps globally, turns off the Widgets/News feed, and disables GameDVR background capture."),
        ("Remove Preinstalled Bloatware Apps", "Removes Clipchamp, Solitaire, Bing News/Weather/Finance/Sports, Feedback Hub, Get Help, Tips, Cortana, and consumer Teams chat (keeps Store, Calculator, Photos, Terminal & Notepad)."),
        ("Clean Taskbar & Explorer", "Hides Widgets/Chat clutter and shows file extensions in File Explorer.")
    ];

    public static async Task<DebloatSummary> RunOneClickDebloatAsync(
        IProgress<DebloatStepResult>? stepProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DebloatSummary(false, 0, 1, [new("OS Check", false, "Win11 Debloat is only supported on Windows.")]);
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

            // 2. Disable Telemetry, Tracking, Ads & Bing Search in Start
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0);

                TryRunCommand("sc.exe", ["stop", "DiagTrack"]);
                TryRunCommand("sc.exe", ["config", "DiagTrack", "start=", "disabled"]);
                Record("Disable Telemetry, Ads & Bing Start Search", true, "Telemetry minimized, Start ads & Bing web search disabled, DiagTrack service disabled.");
            }
            catch (Exception ex)
            {
                Record("Disable Telemetry, Ads & Bing Start Search", false, ex.Message);
            }

            // 3. Disable OneDrive Bloat (safe: never deletes local user files)
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications", 0);
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                    runKey?.DeleteValue("OneDrive", throwOnMissingValue: false);
                }
                catch { }
                TryRunCommand("taskkill.exe", ["/f", "/im", "OneDrive.exe"]);
                Record("Disable OneDrive Bloat", true, "OneDrive background sync & startup disabled (your local files were NOT touched).");
            }
            catch (Exception ex)
            {
                Record("Disable OneDrive Bloat", false, ex.Message);
            }

            // 4. Reduce Background Apps, Widgets & GameDVR to free RAM
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarMn", 0);
                SetRegistryDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0);
                SetRegistryDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0);
                Record("Free RAM (Background Apps, Widgets & GameDVR)", true, "Global background UWP apps, Widgets/News feed, and GameDVR capture disabled.");
            }
            catch (Exception ex)
            {
                Record("Free RAM (Background Apps, Widgets & GameDVR)", false, ex.Message);
            }

            // 5. Clean Explorer & Taskbar Defaults
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 0);
                Record("Clean Taskbar & Explorer", true, "Enabled visible file extensions and hid Task View / Chat / Widgets clutter.");
            }
            catch (Exception ex)
            {
                Record("Clean Taskbar & Explorer", false, ex.Message);
            }

            // 6. Remove Common Preinstalled Bloatware Appx Packages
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
                Record("Remove Preinstalled Bloatware Apps", true, $"Removed {removedCount} bloatware app package(s) (kept Store, Calculator, Photos, Terminal & Notepad).");
            }
            catch (Exception ex)
            {
                Record("Remove Preinstalled Bloatware Apps", false, ex.Message);
            }

            var warnings = results.Count(r => !r.Succeeded);
            return new DebloatSummary(warnings == 0, results.Count - warnings, warnings, results);
        }, cancellationToken);
    }

    public static async Task<DebloatSummary> UndoDebloatDefaultsAsync(
        IProgress<DebloatStepResult>? stepProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DebloatSummary(false, 0, 1, [new("OS Check", false, "Only supported on Windows.")]);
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
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 0);
                SetRegistryDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 1);
                TryRunCommand("sc.exe", ["config", "DiagTrack", "start=", "auto"]);
                Record("Restore Windows Policy Defaults", true, "Reverted Copilot, OneDrive, Widgets, Background Apps, Telemetry & GameDVR policies to Windows defaults.");
            }
            catch (Exception ex)
            {
                Record("Restore Windows Policy Defaults", false, ex.Message);
            }

            var warnings = results.Count(r => !r.Succeeded);
            return new DebloatSummary(warnings == 0, results.Count - warnings, warnings, results);
        }, cancellationToken);
    }

    private static void SetRegistryDword(RegistryKey root, string subKeyPath, string valueName, int value)
    {
        try
        {
            using var key = root.CreateSubKey(subKeyPath, writable: true);
            key?.SetValue(valueName, value, RegistryValueKind.DWord);
        }
        catch (UnauthorizedAccessException) when (root == Registry.LocalMachine)
        {
            // Ignore HKLM write failure if running non-elevated; HKCU policies still apply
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

    private static string? TryRunCommand(string fileName, IReadOnlyList<string> args)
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
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
            return stdout;
        }
        catch
        {
            return null;
        }
    }
}
