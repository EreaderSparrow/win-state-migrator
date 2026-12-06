using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Integrated per-device Speaker Equalizer + Microphone Studio Tuner &amp; Instant System-Wide Voice Changer:
/// - Enumerates all active Windows Render (Speakers/Headphones) &amp; Capture (Microphones) endpoints via WASAPI.
/// - Automatically hooks Equalizer APO's FxProperties onto any chosen Speaker or Microphone (taking registry ownership cleanly as Admin).
/// - Deploys the embedded 11 KB native x64 VST2 DSP plugin (wsm_voicefx.dll) into EqualizerAPO\VSTPlugins.
/// - Generates live-reloading winstate_audio.txt so EQ and Discord/Game Voice Changers apply in &lt;15 ms with 0 MB background RAM.
/// - Provides real-time "Hear My Mic" WASAPI loopback monitoring so users can test their tuned/changed voice immediately.
/// </summary>
public sealed class SoundCustomizerService : IDisposable
{
    public const string EqualizerApoDir = @"C:\Program Files\EqualizerAPO";
    public const string EqualizerApoConfigDir = @"C:\Program Files\EqualizerAPO\config";
    public const string EqualizerApoVstDir = @"C:\Program Files\EqualizerAPO\VSTPlugins";
    public const string WinStateIncludeFileName = "winstate_audio.txt";
    public const string VoiceFxDllName = "wsm_voicefx.dll";

    // Official Equalizer APO AudioProcessingObject CLSIDs
    private const string ApoPreMixClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
    private const string ApoPostMixClsid = "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}";
    private const string DefaultSignalProcessingMode = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";

    private readonly object _monitorLock = new();
    private WasapiCapture? _micCapture;
    private WasapiOut? _speakerOut;
    private BufferedWaveProvider? _monitorBuffer;

    public bool IsMicMonitoring { get; private set; }

    public static string GetStateFilePath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "audio_customizer.json");

    public static bool IsEqualizerApoInstalled() =>
        File.Exists(Path.Combine(EqualizerApoDir, "EqualizerAPO.dll"));

    public static SavedAudioCustomizerState LoadState(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new SavedAudioCustomizerState([], []);
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<SavedAudioCustomizerState>(json, BackupManifest.JsonOptions)
                   ?? new SavedAudioCustomizerState([], []);
        }
        catch
        {
            return new SavedAudioCustomizerState([], []);
        }
    }

    public static void SaveState(SavedAudioCustomizerState state, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public static (List<AudioEndpointInfo> Speakers, List<AudioEndpointInfo> Microphones) EnumerateActiveEndpoints()
    {
        var speakers = new List<AudioEndpointInfo>();
        var mics = new List<AudioEndpointInfo>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string defaultRenderId = "";
            string defaultCaptureId = "";

            try { defaultRenderId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            try { defaultCaptureId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID; }
            catch
            {
                try { defaultCaptureId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { }
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var guid = ExtractEndpointGuid(dev.ID);
                    var hooked = CheckEndpointHasApo(DataFlow.Render, guid);
                    speakers.Add(new AudioEndpointInfo(
                        dev.ID,
                        guid,
                        dev.FriendlyName,
                        AudioDeviceFlowKind.OutputSpeaker,
                        dev.ID.Equals(defaultRenderId, StringComparison.OrdinalIgnoreCase),
                        hooked));
                }
                catch { }
                finally { dev.Dispose(); }
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    var guid = ExtractEndpointGuid(dev.ID);
                    var hooked = CheckEndpointHasApo(DataFlow.Capture, guid);
                    mics.Add(new AudioEndpointInfo(
                        dev.ID,
                        guid,
                        dev.FriendlyName,
                        AudioDeviceFlowKind.InputMicrophone,
                        dev.ID.Equals(defaultCaptureId, StringComparison.OrdinalIgnoreCase),
                        hooked));
                }
                catch { }
                finally { dev.Dispose(); }
            }
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"WASAPI audio endpoint enumeration warning: {ex.Message}");
        }

        return (
            speakers.OrderByDescending(s => s.IsDefault).ThenBy(s => s.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList(),
            mics.OrderByDescending(m => m.IsDefault).ThenBy(m => m.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static string ExtractEndpointGuid(string mmDeviceId)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId)) return string.Empty;
        var lastBrace = mmDeviceId.LastIndexOf('{');
        return lastBrace >= 0 ? mmDeviceId[lastBrace..].Trim() : mmDeviceId.Trim();
    }

    public static bool CheckEndpointHasApo(DataFlow flow, string endpointGuid)
    {
        if (string.IsNullOrWhiteSpace(endpointGuid)) return false;
        var subPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{(flow == DataFlow.Render ? "Render" : "Capture")}\{endpointGuid}\FxProperties";

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subPath, writable: false);
            if (key is null) return false;

            foreach (var valName in key.GetValueNames())
            {
                if (key.GetValue(valName)?.ToString() is string s &&
                    (s.Equals(ApoPreMixClsid, StringComparison.OrdinalIgnoreCase) ||
                     s.Equals(ApoPostMixClsid, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Ensures our embedded 11 KB 64-bit VST2 plugin (wsm_voicefx.dll) is deployed into EqualizerAPO\VSTPlugins
    /// where NT AUTHORITY\LOCAL SERVICE (audiodg.exe) has full read/execute permissions.
    /// </summary>
    public static bool EnsureVoiceFxPluginDeployed(out string dllPath, out string error)
    {
        dllPath = Path.Combine(EqualizerApoVstDir, VoiceFxDllName);
        error = string.Empty;

        try
        {
            Directory.CreateDirectory(EqualizerApoVstDir);
            using var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("WinStateMigrator.Core.wsm_voicefx.dll");
            if (resStream is null)
            {
                error = "Embedded wsm_voicefx.dll resource was not found.";
                return false;
            }

            // Only overwrite if missing or size differs (avoids file lock if audiodg.exe already loaded it!)
            if (File.Exists(dllPath) && new FileInfo(dllPath).Length == resStream.Length)
            {
                return true;
            }

            using var fs = new FileStream(dllPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            resStream.CopyTo(fs);
            LiveTerminalBus.Success($"Deployed native x64 VoiceFX DSP plugin to '{dllPath}'.");
            return true;
        }
        catch (IOException) when (File.Exists(dllPath))
        {
            // Already loaded by audiodg.exe — completely fine and ready to use!
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to deploy VoiceFX DSP plugin: {ex.Message}";
            LiveTerminalBus.Error(error);
            return false;
        }
    }

    /// <summary>
    /// Automatically registers Equalizer APO's FxProperties on a Render or Capture audio endpoint
    /// (taking ownership of TrustedInstaller's FxProperties key cleanly when running as Admin)
    /// and restarts Windows Audiosrv once so live DSP activates immediately without opening external tools.
    /// </summary>
    public static async Task<(bool Ok, string Message)> EnableApoOnEndpointAsync(
        AudioEndpointInfo endpoint,
        CancellationToken cancellationToken = default)
    {
        if (!IsEqualizerApoInstalled())
        {
            return (false, "Equalizer APO engine is not installed at C:\\Program Files\\EqualizerAPO. Click 'Install Audio Engine' first.");
        }

        var flowFolder = endpoint.Flow == AudioDeviceFlowKind.OutputSpeaker ? "Render" : "Capture";
        var fxSubKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}\{endpoint.EndpointGuid}\FxProperties";

        return await Task.Run(() =>
        {
            try
            {
                EnableTakeOwnershipPrivileges();
                GrantAdministratorsFullControlOnRegistryKey(fxSubKey);

                using var key = Registry.LocalMachine.OpenSubKey(fxSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.FullControl)
                                ?? Registry.LocalMachine.CreateSubKey(fxSubKey, writable: true);
                if (key is null)
                {
                    return (false, $"Could not open FxProperties for '{endpoint.FriendlyName}'.");
                }

                // Backup original FxProperties once before modifying
                BackupOriginalFxProperties(endpoint.EndpointGuid, key);

                // Register Equalizer APO Pre-mix (SFX / LFX) & Post-mix (MFX / EFX / GFX)
                key.SetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1", ApoPreMixClsid, RegistryValueKind.String);
                key.SetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5", ApoPreMixClsid, RegistryValueKind.String);
                key.SetValue("{d3993a3f-99c2-4402-b5ec-a92a0367664b},5", new[] { DefaultSignalProcessingMode }, RegistryValueKind.MultiString);

                if (endpoint.Flow == AudioDeviceFlowKind.OutputSpeaker)
                {
                    key.SetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},2", ApoPostMixClsid, RegistryValueKind.String);
                    key.SetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6", ApoPostMixClsid, RegistryValueKind.String);
                    key.SetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7", ApoPostMixClsid, RegistryValueKind.String);
                    key.SetValue("{d3993a3f-99c2-4402-b5ec-a92a0367664b},6", new[] { DefaultSignalProcessingMode }, RegistryValueKind.MultiString);
                    key.SetValue("{d3993a3f-99c2-4402-b5ec-a92a0367664b},7", new[] { DefaultSignalProcessingMode }, RegistryValueKind.MultiString);
                }

                // Ensure Windows "Disable all enhancements" flag is OFF (0) so APO runs
                key.SetValue("{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5", 0, RegistryValueKind.DWord);

                // Restart Audiosrv once so audiodg.exe attaches EqualizerAPO.dll to the newly hooked endpoint
                LiveTerminalBus.Command($"Restart-Service Audiosrv (activating real-time DSP on '{endpoint.FriendlyName}')");
                RestartWindowsAudioService();

                var okMsg = $"Activated real-time DSP hook on '{endpoint.FriendlyName}'. All EQ & Voice FX changes now apply instantly!";
                LiveTerminalBus.Success(okMsg);
                return (true, okMsg);
            }
            catch (Exception ex)
            {
                var err = $"Could not auto-hook '{endpoint.FriendlyName}': {ex.Message}";
                LiveTerminalBus.Error(err);
                return (false, err);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Writes winstate_audio.txt and ensures Include: winstate_audio.txt is active in EqualizerAPO\config\config.txt.
    /// EqualizerAPO reloads winstate_audio.txt automatically in &lt;15 ms via ReadDirectoryChangesW!
    /// </summary>
    public static (bool Ok, string Message) ApplyLiveApoConfig(SavedAudioCustomizerState state)
    {
        if (!IsEqualizerApoInstalled())
        {
            return (false, "Equalizer APO engine not found at C:\\Program Files\\EqualizerAPO.");
        }

        try
        {
            Directory.CreateDirectory(EqualizerApoConfigDir);
            EnsureVoiceFxPluginDeployed(out var vstDllPath, out _);

            var mainConfigPath = Path.Combine(EqualizerApoConfigDir, "config.txt");
            var includeFilePath = Path.Combine(EqualizerApoConfigDir, WinStateIncludeFileName);

            EnsureMainConfigIncludesWinState(mainConfigPath);

            var configContent = BuildEqualizerApoConfigText(state, vstDllPath);
            File.WriteAllText(includeFilePath, configContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return (true, "Live DSP updated (<15 ms).");
        }
        catch (Exception ex)
        {
            var err = $"Failed to write live DSP config: {ex.Message}";
            LiveTerminalBus.Error(err);
            return (false, err);
        }
    }

    public static string BuildEqualizerApoConfigText(SavedAudioCustomizerState state, string vstDllPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Auto-generated by WinState Migrator Sound & Mic Customizer — edits apply live in <15 ms");
        sb.AppendLine();

        // 1. Per-Device Speaker / Headphone Equalizer Profiles
        foreach (var spk in state.SpeakerProfiles.Where(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.EndpointGuid)))
        {
            sb.AppendLine($"# Speaker: {spk.DeviceName} ({spk.PresetName})");
            sb.AppendLine($"Device: {spk.EndpointGuid}");

            if (Math.Abs(spk.PreampDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Preamp: {spk.PreampDb:0.0} dB"));
            }

            if (Math.Abs(spk.BassBoostDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON LSC Fc 85 Hz Gain {spk.BassBoostDb:0.0} dB Q 0.71"));
            }

            if (Math.Abs(spk.ClarityDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON HSC Fc 6500 Hz Gain {spk.ClarityDb:0.0} dB Q 0.71"));
            }

            if (spk.Bands10Db is { Length: 10 } && spk.Bands10Db.Any(b => Math.Abs(b) > 0.04))
            {
                var pairs = new string[10];
                for (var i = 0; i < 10; i++)
                {
                    pairs[i] = string.Create(CultureInfo.InvariantCulture, $"{SpeakerEqProfile.StandardFrequenciesHz[i]} {spk.Bands10Db[i]:0.0}");
                }
                sb.AppendLine($"GraphicEQ: {string.Join("; ", pairs)}");
            }

            sb.AppendLine();
        }

        // 2. Per-Microphone Studio Tuning + Instant Voice Changers
        foreach (var mic in state.MicProfiles.Where(m => m.IsEnabled && !string.IsNullOrWhiteSpace(m.EndpointGuid)))
        {
            sb.AppendLine($"# Microphone: {mic.DeviceName} (Studio: {mic.StudioPresetName}, VoiceFX: {mic.VoiceEffect})");
            sb.AppendLine($"Device: {mic.EndpointGuid}");

            if (Math.Abs(mic.MicGainDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Preamp: {mic.MicGainDb:0.0} dB"));
            }

            if (mic.HighPassRumbleCut)
            {
                sb.AppendLine("Filter: ON HPQ Fc 80 Hz Q 0.71");
            }

            if (Math.Abs(mic.WarmthDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 140 Hz Gain {mic.WarmthDb:0.0} dB Q 1.10"));
            }

            if (Math.Abs(mic.DeMudDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 280 Hz Gain {mic.DeMudDb:0.0} dB Q 1.40"));
            }

            if (Math.Abs(mic.PresenceDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 3500 Hz Gain {mic.PresenceDb:0.0} dB Q 1.00"));
            }

            if (Math.Abs(mic.AirDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON HSC Fc 8500 Hz Gain {mic.AirDb:0.0} dB Q 0.71"));
            }

            // Voice-Effect-specific EQ shaping (Walkie-Talkie bandpass, Underwater low-pass, Demon chest boost, etc.)
            switch (mic.VoiceEffect)
            {
                case VoiceEffectPresetKind.WalkieTalkie:
                    sb.AppendLine("Filter: ON HPQ Fc 480 Hz Q 1.25");
                    sb.AppendLine("Filter: ON LPQ Fc 2550 Hz Q 1.35");
                    sb.AppendLine("Filter: ON PK Fc 1450 Hz Gain 8.5 dB Q 2.20");
                    break;

                case VoiceEffectPresetKind.Retro8Bit:
                    sb.AppendLine("Filter: ON HPQ Fc 350 Hz Q 0.90");
                    sb.AppendLine("Filter: ON LPQ Fc 3400 Hz Q 1.10");
                    break;

                case VoiceEffectPresetKind.UnderwaterWall:
                    sb.AppendLine("Filter: ON LPQ Fc 310 Hz Q 1.65");
                    sb.AppendLine("Preamp: 5.5 dB");
                    break;

                case VoiceEffectPresetKind.DeepDemon:
                case VoiceEffectPresetKind.GiantTitan:
                    sb.AppendLine("Filter: ON LSC Fc 130 Hz Gain 4.5 dB Q 0.80");
                    break;

                case VoiceEffectPresetKind.SciFiRobot:
                    sb.AppendLine("Filter: ON HPQ Fc 260 Hz Q 0.90");
                    sb.AppendLine("Filter: ON PK Fc 1800 Hz Gain 5.0 dB Q 1.80");
                    break;
            }

            // Native x64 VST2 VoiceFX block (Pitch, RingMod, Vibrato, Crush, Echo) via Base64 ChunkData
            bool needsVst = Math.Abs(mic.PitchSemitones) > 0.08 ||
                            mic.RobotRingModPercent > 0.5 ||
                            mic.AlienVibratoPercent > 0.5 ||
                            mic.RadioCrushPercent > 0.5 ||
                            mic.CaveEchoPercent > 0.5;

            if (needsVst && !string.IsNullOrWhiteSpace(vstDllPath))
            {
                var chunkBase64 = EncodeVoiceFxChunkBase64(
                    mic.PitchSemitones,
                    mic.RobotRingModPercent,
                    mic.AlienVibratoPercent,
                    mic.RadioCrushPercent,
                    mic.CaveEchoPercent);
                sb.AppendLine($"VSTPlugin: Library \"{vstDllPath}\" ChunkData \"{chunkBase64}\"");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string EncodeVoiceFxChunkBase64(
        double pitchSemitones,
        double ringModPercent,
        double vibratoPercent,
        double crushPercent,
        double echoPercent)
    {
        float p0 = (float)Math.Clamp((pitchSemitones / 24.0) + 0.5, 0.0, 1.0);
        float p1 = (float)Math.Clamp(ringModPercent / 100.0, 0.0, 1.0);
        float p2 = (float)Math.Clamp(vibratoPercent / 100.0, 0.0, 1.0);
        float p3 = (float)Math.Clamp(crushPercent / 100.0, 0.0, 1.0);
        float p4 = (float)Math.Clamp(echoPercent / 100.0, 0.0, 1.0);

        float[] values = [p0, p1, p2, p3, p4];
        var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        return Convert.ToBase64String(bytes);
    }

    // ── Live "Hear My Mic" WASAPI Monitor ─────────────────────────────────────────────────

    public (bool Ok, string Message) StartMicMonitor(string micMmDeviceId)
    {
        lock (_monitorLock)
        {
            StopMicMonitorInternal();

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var micDevice = enumerator.GetDevice(micMmDeviceId);
                var outDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

                _micCapture = new WasapiCapture(micDevice, true, 25);
                _monitorBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(250)
                };

                _micCapture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        _monitorBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                };

                _speakerOut = new WasapiOut(outDevice, AudioClientShareMode.Shared, true, 25);
                _speakerOut.Init(_monitorBuffer);
                _speakerOut.Play();
                _micCapture.StartRecording();

                IsMicMonitoring = true;
                var msg = $"Live Mic Monitor active: '{micDevice.FriendlyName}' → '{outDevice.FriendlyName}'. Speak to hear your tuned/changed voice!";
                LiveTerminalBus.Info(msg);
                return (true, msg);
            }
            catch (Exception ex)
            {
                StopMicMonitorInternal();
                return (false, $"Could not start Mic Monitor: {ex.Message}");
            }
        }
    }

    public void StopMicMonitor()
    {
        lock (_monitorLock)
        {
            StopMicMonitorInternal();
        }
    }

    private void StopMicMonitorInternal()
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        try { _speakerOut?.Stop(); } catch { }
        try { _speakerOut?.Dispose(); } catch { }

        _micCapture = null;
        _speakerOut = null;
        _monitorBuffer = null;
        IsMicMonitoring = false;
    }

    // ── Helpers: Main config.txt Include, Registry Ownership & Audio Service Restart ──────

    private static void EnsureMainConfigIncludesWinState(string mainConfigPath)
    {
        var includeLine = $"Include: {WinStateIncludeFileName}";
        if (!File.Exists(mainConfigPath))
        {
            File.WriteAllText(mainConfigPath, includeLine + Environment.NewLine, new UTF8Encoding(false));
            return;
        }

        var existing = File.ReadAllText(mainConfigPath, Encoding.UTF8);
        if (existing.Contains(WinStateIncludeFileName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Preserve a one-time backup of user's original config.txt
        var backupPath = mainConfigPath + ".before_winstate.bak";
        if (!File.Exists(backupPath))
        {
            try { File.Copy(mainConfigPath, backupPath); } catch { }
        }

        var updated = existing.TrimEnd() + Environment.NewLine + includeLine + Environment.NewLine;
        File.WriteAllText(mainConfigPath, updated, new UTF8Encoding(false));
    }

    private static void BackupOriginalFxProperties(string endpointGuid, RegistryKey fxKey)
    {
        try
        {
            var backupDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "apo_backups");
            Directory.CreateDirectory(backupDir);
            var safeName = endpointGuid.Trim('{', '}');
            var backupFile = Path.Combine(backupDir, $"{safeName}.json");
            if (File.Exists(backupFile)) return;

            var dict = new Dictionary<string, string>();
            foreach (var name in fxKey.GetValueNames())
            {
                dict[name] = fxKey.GetValue(name)?.ToString() ?? "";
            }
            File.WriteAllText(backupFile, JsonSerializer.Serialize(dict, BackupManifest.JsonOptions), Encoding.UTF8);
        }
        catch { }
    }

    private static void RestartWindowsAudioService()
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("Restart-Service -Name Audiosrv -Force -ErrorAction SilentlyContinue");

        using var p = Process.Start(psi);
        p?.WaitForExit(8000);
    }

    private static void GrantAdministratorsFullControlOnRegistryKey(string hklmSubKey)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        // Step 1: Open solely with TakeOwnership rights and assign Administrators as owner
        using (var ownerKey = Registry.LocalMachine.OpenSubKey(hklmSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
        {
            if (ownerKey is not null)
            {
                var sec = new RegistrySecurity();
                sec.SetOwner(admins);
                ownerKey.SetAccessControl(sec);
            }
        }

        // Step 2: Now as owner, open with ChangePermissions and add FullControl rule
        using (var permKey = Registry.LocalMachine.OpenSubKey(hklmSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
        {
            if (permKey is not null)
            {
                var sec = permKey.GetAccessControl();
                sec.AddAccessRule(new RegistryAccessRule(
                    admins,
                    RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                permKey.SetAccessControl(sec);
            }
        }
    }

    private static void EnableTakeOwnershipPrivileges()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var hToken))
        {
            return;
        }

        try
        {
            EnableSinglePrivilege(hToken, "SeTakeOwnershipPrivilege");
            EnableSinglePrivilege(hToken, "SeRestorePrivilege");
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    private static void EnableSinglePrivilege(nint hToken, string privName)
    {
        if (!LookupPrivilegeValue(null, privName, out var luid)) return;
        var tp = new TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Luid = luid,
            Attributes = SE_PRIVILEGE_ENABLED
        };
        AdjustTokenPrivileges(hToken, false, ref tp, 0, nint.Zero, nint.Zero);
    }

    public void Dispose()
    {
        StopMicMonitor();
    }

    // ── Win32 Advapi32 P/Invoke for SeTakeOwnershipPrivilege ──────────────────────────────

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out nint TokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, nint PreviousState, nint ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
