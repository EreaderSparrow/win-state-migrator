using System.Diagnostics;
using Microsoft.Win32;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Registers WinState Migrator to launch automatically at Windows logon with Administrator rights
/// via Windows Task Scheduler (/SC ONLOGON /RL HIGHEST), avoiding Windows's block on requireAdministrator
/// binaries in HKCU\...\Run and avoiding boot-time UAC prompts.
/// </summary>
public static class StartupTaskService
{
    public const string TaskName = "WinStateMigrator_AutoStart";
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "WinStateMigrator";

    public static bool IsRegistered()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/Query");
            psi.ArgumentList.Add("/TN");
            psi.ArgumentList.Add(TaskName);

            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                proc.WaitForExit(3000);
                if (proc.ExitCode == 0) return true;
            }
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string Message) SetLaunchWithWindows(bool enable, string? exePathOverride = null)
    {
        var exePath = string.IsNullOrWhiteSpace(exePathOverride) ? Environment.ProcessPath : exePathOverride;
        if (enable && (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)))
        {
            return (false, "Could not resolve executable path for Windows startup registration.");
        }

        if (enable)
        {
            var commandLine = $"\"{exePath}\" --autostart";
            LiveTerminalBus.Command($"schtasks.exe /Create /TN \"{TaskName}\" /TR \"{commandLine}\" /SC ONLOGON /RL HIGHEST /F");

            try
            {
                var psi = new ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Create");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(TaskName);
                psi.ArgumentList.Add("/TR");
                psi.ArgumentList.Add(commandLine);
                psi.ArgumentList.Add("/SC");
                psi.ArgumentList.Add("ONLOGON");
                psi.ArgumentList.Add("/RL");
                psi.ArgumentList.Add("HIGHEST");
                psi.ArgumentList.Add("/F");

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var err = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(5000);
                    if (proc.ExitCode == 0)
                    {
                        // Remove any legacy HKCU Run entry so it doesn't double-fire
                        TryRemoveRunRegistry();
                        const string okMsg = "Enabled Launch with Windows (Scheduled Task at logon with Admin rights — zero UAC prompt).";
                        LiveTerminalBus.Success(okMsg);
                        return (true, okMsg);
                    }

                    LiveTerminalBus.Warn($"schtasks exit {proc.ExitCode}: {err.Trim()} — falling back to HKCU Run.");
                }
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Warn($"schtasks warning: {ex.Message}");
            }

            // Fallback if running unelevated in a restricted environment
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
                key.SetValue(RunValueName, commandLine);
                const string fallbackMsg = "Enabled Launch with Windows via HKCU Startup registry.";
                LiveTerminalBus.Success(fallbackMsg);
                return (true, fallbackMsg);
            }
            catch (Exception ex)
            {
                return (false, $"Failed to enable Windows startup: {ex.Message}");
            }
        }
        else
        {
            LiveTerminalBus.Command($"schtasks.exe /Delete /TN \"{TaskName}\" /F");
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(TaskName);
                psi.ArgumentList.Add("/F");

                using var proc = Process.Start(psi);
                proc?.WaitForExit(4000);
            }
            catch { }

            TryRemoveRunRegistry();
            const string offMsg = "Disabled Launch with Windows.";
            LiveTerminalBus.Info(offMsg);
            return (true, offMsg);
        }
    }

    private static void TryRemoveRunRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }
    }
}
