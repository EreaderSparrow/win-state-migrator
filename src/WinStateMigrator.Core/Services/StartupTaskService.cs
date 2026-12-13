using System.Diagnostics;
using System.Runtime.InteropServices;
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
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // Fast path 1 (<1 ms): check System32\Tasks file existence when accessible
        try
        {
            var taskXmlPath = Path.Combine(Environment.SystemDirectory, "Tasks", TaskName);
            if (File.Exists(taskXmlPath))
            {
                return true;
            }
        }
        catch { }

        // Fast path 2 (<5 ms): query Task Scheduler COM directly without spawning schtasks.exe
        var comResult = TryIsTaskRegisteredViaCom();
        if (comResult.HasValue)
        {
            return comResult.Value || IsRunRegistryRegistered();
        }

        // Fallback only if Schedule.Service COM was unavailable
        try
        {
            var (exitCode, _, _) = RunSchtasks(["/Query", "/TN", TaskName], timeoutMs: 3000);
            if (exitCode == 0)
            {
                return true;
            }
        }
        catch { }

        return IsRunRegistryRegistered();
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
                var (exitCode, _, err) = RunSchtasks(
                    ["/Create", "/TN", TaskName, "/TR", commandLine, "/SC", "ONLOGON", "/RL", "HIGHEST", "/F"],
                    timeoutMs: 5000);

                if (exitCode == 0)
                {
                    // Remove any legacy HKCU Run entry so it doesn't double-fire
                    TryRemoveRunRegistry();
                    const string okMsg = "Enabled Launch with Windows (Scheduled Task at logon with Admin rights — zero UAC prompt).";
                    LiveTerminalBus.Success(okMsg);
                    return (true, okMsg);
                }

                LiveTerminalBus.Warn($"schtasks exit {exitCode}: {err.Trim()} — falling back to HKCU Run.");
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
                RunSchtasks(["/Delete", "/TN", TaskName, "/F"], timeoutMs: 4000);
            }
            catch { }

            TryRemoveRunRegistry();
            const string offMsg = "Disabled Launch with Windows.";
            LiveTerminalBus.Info(offMsg);
            return (true, offMsg);
        }
    }

    private static bool? TryIsTaskRegisteredViaCom()
    {
        dynamic? service = null;
        dynamic? rootFolder = null;
        dynamic? task = null;
        try
        {
            var schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is null)
            {
                return null;
            }

            service = Activator.CreateInstance(schedType);
            if (service is null)
            {
                return null;
            }

            service.Connect();
            rootFolder = service.GetFolder("\\");
            task = rootFolder.GetTask(TaskName);
            return task is not null;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (COMException ex) when ((uint)ex.HResult is 0x80070002 or 0x80070003)
        {
            return false;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComObjectSafe(task);
            ReleaseComObjectSafe(rootFolder);
            ReleaseComObjectSafe(service);
        }
    }

    private static bool IsRunRegistryRegistered()
    {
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

    private static (int ExitCode, string StdOut, string StdErr) RunSchtasks(IReadOnlyList<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo("schtasks.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, string.Empty, "Failed to start schtasks.exe.");
        }

        // Drain stdout and stderr concurrently so child pipe buffers can never deadlock
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, $"schtasks.exe timed out after {timeoutMs}ms.");
        }

        Task.WaitAll([outTask, errTask], millisecondsTimeout: 2000);
        var stdOut = outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty;
        var stdErr = errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty;
        return (proc.ExitCode, stdOut, stdErr);
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch { }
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
