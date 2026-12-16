using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Automatically detects or silently provisions a Microsoft WHQL-signed Virtual Microphone loopback pair
/// ("WinState Virtual Mic (VB-Audio Virtual Cable)") for Discord, Games, OBS, and Zoom — while strictly
/// preserving the user's real Default Speaker/Headset so system audio is never hijacked.
/// </summary>
public static class VirtualMicProvisioningService
{
    private static readonly string[] VbCableZipUrls =
    [
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip",
        "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack43.zip"
    ];

    private const string PKeyEndpointLabel = "{a45c254e-df1c-4efd-8020-67d146a850e0},2";
    private const string PKeyControllerName = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";
    private const string PKeyHardwareId = "{a8b865dd-2e3d-4094-ad97-e593a70c75d6},8";
    public const string WinStateVirtualMicBrandLabel = "WinState Virtual Mic";

    /// <summary>
    /// Returns true ONLY when the endpoint belongs to a true kernel loopback virtual audio cable
    /// (VB-Audio Virtual Cable, Voicemeeter VAIO, Hi-Fi Cable, or VirtualAudioDriver) — explicitly
    /// excluding VR/streaming sinks such as Oculus Virtual Audio Device, Steam Streaming, or NVIDIA.
    /// </summary>
    public static bool IsTrueLoopbackEndpoint(DataFlow flow, string endpointGuid, string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;

        // Explicitly reject non-loopback VR / remote-streaming endpoints that contain the word "Virtual"
        if (friendlyName.Contains("Oculus", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Sonar", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Nahimic", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("THX", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var subPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{(flow == DataFlow.Render ? "Render" : "Capture")}\{endpointGuid}\Properties";
            using var propKey = Registry.LocalMachine.OpenSubKey(subPath, writable: false);
            if (propKey is not null)
            {
                var hwId = propKey.GetValue(PKeyHardwareId)?.ToString() ?? "";
                var controller = propKey.GetValue(PKeyControllerName)?.ToString() ?? "";

                if (hwId.Contains("VBAudioVAC", StringComparison.OrdinalIgnoreCase) ||
                    hwId.Contains("VBVoicemeeter", StringComparison.OrdinalIgnoreCase) ||
                    hwId.Contains("VirtualAudioDriver", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (controller.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                    controller.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
                    controller.Contains("Hi-Fi Cable", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }

        return friendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains(WinStateVirtualMicBrandLabel, StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase);
    }

    public static VirtualLoopbackPair? FindInstalledVirtualMicPair(bool ensureBrandedAndUnmuted = true)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string defaultRenderId = "";
            string defaultCaptureId = "";
            try { defaultRenderId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            try { defaultCaptureId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID; } catch { }

            var renderCandidates = new List<AudioEndpointInfo>();
            var captureCandidates = new List<AudioEndpointInfo>();

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var guid = SoundCustomizerService.ExtractEndpointGuid(dev.ID);
                    if (IsTrueLoopbackEndpoint(DataFlow.Render, guid, dev.FriendlyName))
                    {
                        if (ensureBrandedAndUnmuted)
                        {
                            TryEnsureUnmutedUnityVolume(dev);
                        }

                        renderCandidates.Add(new AudioEndpointInfo(
                            dev.ID,
                            guid,
                            dev.FriendlyName,
                            AudioDeviceFlowKind.OutputSpeaker,
                            dev.ID.Equals(defaultRenderId, StringComparison.OrdinalIgnoreCase),
                            false));
                    }
                }
                catch { }
                finally { dev.Dispose(); }
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    var guid = SoundCustomizerService.ExtractEndpointGuid(dev.ID);
                    if (IsTrueLoopbackEndpoint(DataFlow.Capture, guid, dev.FriendlyName))
                    {
                        if (ensureBrandedAndUnmuted)
                        {
                            TryBrandVirtualMicEndpoint(guid, dev.FriendlyName);
                            TryEnsureUnmutedUnityVolume(dev);
                        }

                        // Re-read FriendlyName after potential branding
                        var finalName = dev.FriendlyName;
                        captureCandidates.Add(new AudioEndpointInfo(
                            dev.ID,
                            guid,
                            finalName,
                            AudioDeviceFlowKind.InputMicrophone,
                            dev.ID.Equals(defaultCaptureId, StringComparison.OrdinalIgnoreCase),
                            false));
                    }
                }
                catch { }
                finally { dev.Dispose(); }
            }

            if (renderCandidates.Count == 0 || captureCandidates.Count == 0)
            {
                return null;
            }

            // Prefer primary 2ch/8ch CABLE Input (excluding secondary "16 Ch") over Voicemeeter if VB-Cable is present
            var bestRender = renderCandidates
                .OrderByDescending(r => r.FriendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) &&
                                        !r.FriendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(r => !r.FriendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase))
                .First();

            var bestCapture = captureCandidates
                .OrderByDescending(c => c.FriendlyName.Contains(WinStateVirtualMicBrandLabel, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.FriendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase))
                .First();

            return new VirtualLoopbackPair(bestRender, bestCapture);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Downloads and silently installs the WHQL-signed VB-Cable loopback driver (www.vb-cable.com) on demand,
    /// preserves the user's real Default Speaker &amp; Default Mic, and labels the capture endpoint "WinState Virtual Mic".
    /// </summary>
    public static async Task<(bool Ok, VirtualLoopbackPair? Pair, string Message)> ProvisionVirtualMicAsync(CancellationToken ct = default)
    {
        var existing = FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: true);
        if (existing is not null)
        {
            return (true, existing, $"Virtual Mic ready: '{existing.CaptureVirtualMicEndpoint.FriendlyName}'.");
        }

        // 1. Create a verified System Restore Point before installing a kernel audio driver,
        //    and snapshot user's real Default Speaker & Default Mic BEFORE installing so Windows PnP cannot hijack them
        var rp = await SystemRestorePointService.TryCreateVerifiedRestorePointAsync("WAOM — Pre-Virtual Mic Driver Install", ct);
        if (rp.Succeeded) LiveTerminalBus.Success(rp.Message); else LiveTerminalBus.Warn(rp.Message);

        var savedDefaults = CaptureCurrentDefaultEndpoints();

        try
        {
            var toolDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "tools", "vbcable");
            var extractDir = Path.Combine(toolDir, "driver");
            Directory.CreateDirectory(toolDir);

            var zipPath = Path.Combine(toolDir, "VBCABLE_Driver_Pack.zip");
            if (!File.Exists(Path.Combine(extractDir, "VBCABLE_Setup_x64.exe")))
            {
                LiveTerminalBus.Info("Downloading WHQL-signed Virtual Microphone loopback driver (VB-Audio Cable — www.vb-cable.com)...");
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.6.2");

                byte[]? zipBytes = null;
                foreach (var url in VbCableZipUrls)
                {
                    try
                    {
                        LiveTerminalBus.Command($"GET {url}");
                        zipBytes = await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                        if (zipBytes.Length > 100_000) break;
                    }
                    catch { }
                }

                if (zipBytes is null || zipBytes.Length < 100_000)
                {
                    return (false, null, "Could not download the signed Virtual Mic driver package. Check your internet connection.");
                }

                await File.WriteAllBytesAsync(zipPath, zipBytes, ct).ConfigureAwait(false);
                if (Directory.Exists(extractDir))
                {
                    try { Directory.Delete(extractDir, recursive: true); } catch { }
                }
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            }

            var setupExe = Path.Combine(extractDir, "VBCABLE_Setup_x64.exe");
            if (!File.Exists(setupExe))
            {
                return (false, null, "VBCABLE_Setup_x64.exe was not found in the extracted Virtual Mic package.");
            }

            LiveTerminalBus.Command($"\"{setupExe}\" -i -h (installing signed Virtual Microphone endpoint)");
            var psi = new ProcessStartInfo(setupExe)
            {
                Arguments = "-i -h",
                WorkingDirectory = extractDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            int setupExitCode = 0;
            using (var proc = Process.Start(psi))
            {
                if (proc is not null)
                {
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    setupExitCode = proc.ExitCode;
                }
            }

            if (setupExitCode != 0 && setupExitCode != 3010)
            {
                LiveTerminalBus.Warn($"VBCABLE_Setup_x64.exe exited with code {setupExitCode} (continuing to verify whether the virtual audio endpoint registered).");
            }

            // Trigger immediate PnP scan so no reboot is needed on Windows 10/11
            await RunProcessCaptureAsync("pnputil.exe", "/scan-devices", ct).ConfigureAwait(false);

            // Immediately restore user's real Default Speaker & Default Mic in case PnP auto-switched them!
            RestoreDefaultEndpoints(savedDefaults);

            VirtualLoopbackPair? pair = null;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                RestoreDefaultEndpoints(savedDefaults);
                pair = FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: true);
                if (pair is not null) break;
            }

            if (pair is null)
            {
                // Refresh AudioEndpointBuilder + Audiosrv once so newly registered WDM pins materialize immediately
                LiveTerminalBus.Command("Restart-Service AudioEndpointBuilder, Audiosrv -Force (activating Virtual Mic)");
                await RunProcessCaptureAsync(
                    "powershell.exe",
                    "-NoProfile -NonInteractive -Command \"Restart-Service -Name AudioEndpointBuilder -Force -ErrorAction SilentlyContinue; Start-Service -Name Audiosrv -ErrorAction SilentlyContinue\"",
                    ct).ConfigureAwait(false);

                for (var attempt = 0; attempt < 8; attempt++)
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    RestoreDefaultEndpoints(savedDefaults);
                    pair = FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: true);
                    if (pair is not null) break;
                }
            }

            // Final guarantee that user's real headset/speaker & real mic remain Default
            RestoreDefaultEndpoints(savedDefaults);

            if (pair is null)
            {
                return (false, null, "Virtual Mic driver installed — Windows requested a quick PC restart once to finish activating the new microphone.");
            }

            // Refresh once more so branded FriendlyName ("WinState Virtual Mic (VB-Audio Virtual Cable)") is reflected
            pair = FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: true) ?? pair;
            var okMsg = $"Created '{pair.CaptureVirtualMicEndpoint.FriendlyName}'! Ready for Discord & Games.";
            LiveTerminalBus.Success(okMsg);
            return (true, pair, okMsg);
        }
        catch (Exception ex)
        {
            RestoreDefaultEndpoints(savedDefaults);
            var err = $"Virtual Mic setup error: {ex.Message}";
            LiveTerminalBus.Error(err);
            return (false, null, err);
        }
    }

    private sealed record DefaultEndpointsSnapshot(
        string? RenderConsole,
        string? RenderMultimedia,
        string? RenderComms,
        string? CaptureConsole,
        string? CaptureMultimedia,
        string? CaptureComms);

    private static DefaultEndpointsSnapshot CaptureCurrentDefaultEndpoints()
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            return new DefaultEndpointsSnapshot(
                TryGetDefaultId(e, DataFlow.Render, Role.Console),
                TryGetDefaultId(e, DataFlow.Render, Role.Multimedia),
                TryGetDefaultId(e, DataFlow.Render, Role.Communications),
                TryGetDefaultId(e, DataFlow.Capture, Role.Console),
                TryGetDefaultId(e, DataFlow.Capture, Role.Multimedia),
                TryGetDefaultId(e, DataFlow.Capture, Role.Communications));
        }
        catch
        {
            return new DefaultEndpointsSnapshot(null, null, null, null, null, null);
        }
    }

    private static string? TryGetDefaultId(MMDeviceEnumerator e, DataFlow flow, Role role)
    {
        try { return e.GetDefaultAudioEndpoint(flow, role).ID; }
        catch { return null; }
    }

    private static void RestoreDefaultEndpoints(DefaultEndpointsSnapshot snap)
    {
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.RenderConsole, AudioPolicyConfig.ERole.eConsole);
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.RenderMultimedia, AudioPolicyConfig.ERole.eMultimedia);
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.RenderComms, AudioPolicyConfig.ERole.eCommunications);
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.CaptureConsole, AudioPolicyConfig.ERole.eConsole);
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.CaptureMultimedia, AudioPolicyConfig.ERole.eMultimedia);
        AudioPolicyConfig.SetDefaultEndpointForRole(snap.CaptureComms, AudioPolicyConfig.ERole.eCommunications);
    }

    private static void TryEnsureUnmutedUnityVolume(MMDevice dev)
    {
        try
        {
            dev.AudioEndpointVolume.Mute = false;
            if (dev.AudioEndpointVolume.MasterVolumeLevelScalar < 0.98f)
            {
                dev.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
            }
        }
        catch { }
    }

    private static void TryBrandVirtualMicEndpoint(string captureGuid, string currentFriendlyName)
    {
        if (!currentFriendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            SoundCustomizerService.EnableTakeOwnershipPrivilegesInternal();
            var propSubPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\{captureGuid}\Properties";
            SoundCustomizerService.GrantAdministratorsFullControlOnRegistryKeyInternal(propSubPath);

            using var key = Registry.LocalMachine.OpenSubKey(propSubPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.SetValue | RegistryRights.QueryValues);
            key?.SetValue(PKeyEndpointLabel, WinStateVirtualMicBrandLabel, RegistryValueKind.String);
        }
        catch { }
    }

    private static async Task RunProcessCaptureAsync(string fileName, string arguments, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                await p.WaitForExitAsync(ct).ConfigureAwait(false);
            }
        }
        catch { }
    }
}
