using System.Diagnostics;
using System.Security.Principal;

namespace WinStateMigrator.Core.Services;

public sealed record RestorePointResult(
    bool Succeeded,
    bool SkippedDueToCooldown,
    bool SystemProtectionDisabled,
    bool RequiresAdmin,
    string Message);

/// <summary>
/// Shared, verified Windows System Restore Point helper used by Driver Updates, Win11 Debloat,
/// Pro OS Setup, and Virtual Mic driver provisioning. Never reports false-positive success when
/// System Protection is disabled, elevation is missing, or the 24-hour cooldown throttles creation.
/// </summary>
public static class SystemRestorePointService
{
    public static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<RestorePointResult> TryCreateVerifiedRestorePointAsync(
        string description,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RestorePointResult(false, false, false, false, "System Restore Points are only supported on Windows.");
        }

        if (!IsRunningAsAdministrator())
        {
            return new RestorePointResult(
                Succeeded: false,
                SkippedDueToCooldown: false,
                SystemProtectionDisabled: false,
                RequiresAdmin: true,
                Message: "System Restore Point NOT created: Administrator privileges are required.");
        }

        var safeDesc = string.IsNullOrWhiteSpace(description)
            ? "WAOM Safety Checkpoint"
            : description.Replace("'", "''", StringComparison.Ordinal).Trim();

        // Check actual Checkpoint-Computer result & surface Warning/Error streams faithfully
        var psScript =
            "$ErrorActionPreference = 'Stop'; " +
            "$warn = $null; " +
            $"Checkpoint-Computer -Description '{safeDesc}' -RestorePointType 'MODIFY_SETTINGS' -WarningVariable warn; " +
            "if ($warn) { Write-Output ('WAOM_WARN:' + ($warn -join ' ')) }";

        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psScript);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new RestorePointResult(false, false, false, false, "Failed to start PowerShell to create System Restore Point.");
            }

            // Drain stdout & stderr concurrently to prevent pipe deadlocks
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new RestorePointResult(false, false, false, false, "System Restore Point creation timed out after 45 seconds.");
            }

            var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            return InterpretCheckpointOutput(proc.ExitCode, stdout, stderr, description);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RestorePointResult(false, false, false, false, $"System Restore Point failed: {ex.Message}");
        }
    }

    internal static RestorePointResult InterpretCheckpointOutput(int exitCode, string stdout, string stderr, string description)
    {
        var combined = $"{stdout} {stderr}";

        if (combined.Contains("1440", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("frequency", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("already been created", StringComparison.OrdinalIgnoreCase))
        {
            return new RestorePointResult(
                Succeeded: false,
                SkippedDueToCooldown: true,
                SystemProtectionDisabled: false,
                RequiresAdmin: false,
                Message: "Skipped System Restore Point: Windows 24-hour cooldown is active (a restore point was already created recently).");
        }

        if (combined.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("0x80042306", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("cannot be started", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("system protection", StringComparison.OrdinalIgnoreCase))
        {
            return new RestorePointResult(
                Succeeded: false,
                SkippedDueToCooldown: false,
                SystemProtectionDisabled: true,
                RequiresAdmin: false,
                Message: "System Restore Point NOT created: System Protection is disabled on this PC (enable it under Control Panel → System Protection).");
        }

        if (exitCode == 0)
        {
            return new RestorePointResult(
                Succeeded: true,
                SkippedDueToCooldown: false,
                SystemProtectionDisabled: false,
                RequiresAdmin: false,
                Message: $"Verified System Restore Point created: '{description}'.");
        }

        var reason = !string.IsNullOrWhiteSpace(stderr)
            ? stderr.Split('\n')[0].Trim()
            : !string.IsNullOrWhiteSpace(stdout)
                ? stdout.Split('\n')[0].Trim()
                : $"Exit code {exitCode}";

        return new RestorePointResult(
            Succeeded: false,
            SkippedDueToCooldown: false,
            SystemProtectionDisabled: false,
            RequiresAdmin: false,
            Message: $"System Restore Point NOT created: {reason}");
    }
}
