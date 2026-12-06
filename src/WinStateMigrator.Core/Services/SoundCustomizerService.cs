using System.Diagnostics;
using System.Globalization;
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
/// Safe, zero-risk Sound &amp; Microphone Customizer:
/// 1. Per-device 10-band Speaker EQ via Equalizer APO's pure GraphicEQ/Filter text config (delegating device
///    registration strictly to Equalizer APO's official DeviceSelector.exe so vendor Child APO chains stay intact).
/// 2. 100% memory-safe managed C# WASAPI real-time Studio Mic Tuner &amp; Voice Changer (Hear My Mic + Virtual Mic output
///    for Discord/Games via Voicemeeter / VB-Cable — zero kernel APO hooks or native DLLs in audiodg.exe).
/// 3. Automatic self-healing RepairBrokenApoEndpoints() that restores factory FxProperties if any endpoint ever had
///    EqualizerAPO written without a valid Child APOs chain.
/// </summary>
public sealed class SoundCustomizerService : IDisposable
{
    public const string EqualizerApoDir = @"C:\Program Files\EqualizerAPO";
    public const string EqualizerApoConfigDir = @"C:\Program Files\EqualizerAPO\config";
    public const string EqualizerApoVstDir = @"C:\Program Files\EqualizerAPO\VSTPlugins";
    public const string WinStateIncludeFileName = "winstate_audio.txt";

    private const string ApoPreMixClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
    private const string ApoPostMixClsid = "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}";

    private readonly object _voiceEngineLock = new();
    private WasapiCapture? _micCapture;
    private WasapiOut? _monitorOut;
    private WasapiOut? _discordVirtualOut;
    private BufferedWaveProvider? _monitorRawBuffer;
    private BufferedWaveProvider? _discordRawBuffer;
    private VoiceDspProcessor? _monitorDsp;
    private VoiceDspProcessor? _discordDsp;

    public bool IsMicMonitoring { get; private set; }
    public bool IsDiscordStreamActive { get; private set; }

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

    /// <summary>
    /// Automatically detects and repairs any audio endpoint whose FxProperties received EqualizerAPO CLSIDs
    /// without a valid EqualizerAPO\Child APOs chain (which causes USB headsets like Razer / Alienware to buzz),
    /// restoring the exact factory vendor APO CLSIDs from backup and restarting Audiosrv cleanly.
    /// </summary>
    public static (int RepairedCount, string Message) RepairBrokenApoEndpoints(bool forceCleanConfig = false)
    {
        int repaired = 0;
        var repairedGuids = new List<string>();

        try
        {
            // Remove legacy native VST2 dll if present so audiodg.exe never loads it
            var oldVst = Path.Combine(EqualizerApoVstDir, "wsm_voicefx.dll");
            if (File.Exists(oldVst))
            {
                try { File.Delete(oldVst); } catch { }
            }

            if (forceCleanConfig)
            {
                var incPath = Path.Combine(EqualizerApoConfigDir, WinStateIncludeFileName);
                if (File.Exists(incPath))
                {
                    try { File.WriteAllText(incPath, "# Cleared by Audio Repair" + Environment.NewLine, new UTF8Encoding(false)); } catch { }
                }
            }
            else
            {
                // Strip any legacy VSTPlugin lines from winstate_audio.txt immediately
                var incPath = Path.Combine(EqualizerApoConfigDir, WinStateIncludeFileName);
                if (File.Exists(incPath))
                {
                    try
                    {
                        var lines = File.ReadAllLines(incPath, Encoding.UTF8)
                            .Where(l => !l.TrimStart().StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        File.WriteAllLines(incPath, lines, new UTF8Encoding(false));
                    }
                    catch { }
                }
            }

            EnableTakeOwnershipPrivileges();
            var backupDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "apo_backups");

            foreach (var flow in new[] { "Render", "Capture" })
            {
                var flowRoot = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}";
                using var rootKey = Registry.LocalMachine.OpenSubKey(flowRoot, writable: false);
                if (rootKey is null) continue;

                foreach (var guid in rootKey.GetSubKeyNames())
                {
                    var fxSubPath = $@"{flowRoot}\{guid}\FxProperties";
                    bool hasApoInFx = false;

                    using (var fxRead = Registry.LocalMachine.OpenSubKey(fxSubPath, writable: false))
                    {
                        if (fxRead is null) continue;
                        foreach (var vn in fxRead.GetValueNames())
                        {
                            if (fxRead.GetValue(vn)?.ToString() is string sv &&
                                (sv.Equals(ApoPreMixClsid, StringComparison.OrdinalIgnoreCase) ||
                                 sv.Equals(ApoPostMixClsid, StringComparison.OrdinalIgnoreCase)))
                            {
                                hasApoInFx = true;
                                break;
                            }
                        }
                    }

                    if (!hasApoInFx) continue;

                    // Check if Equalizer APO's official DeviceSelector created a valid Child APOs entry
                    using var childKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\EqualizerAPO\Child APOs\{guid}", writable: false);
                    if (childKey is not null)
                    {
                        // Properly chained by official Equalizer APO DeviceSelector — leave untouched!
                        continue;
                    }

                    // Broken un-chained endpoint found! Restore factory FxProperties from our backup JSON.
                    GrantAdministratorsFullControlOnRegistryKey(fxSubPath);
                    using var fxWrite = Registry.LocalMachine.OpenSubKey(fxSubPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.FullControl);
                    if (fxWrite is null) continue;

                    Dictionary<string, string>? backupDict = null;
                    var backupFile = Path.Combine(backupDir, $"{guid.Trim('{', '}')}.json");
                    if (File.Exists(backupFile))
                    {
                        try
                        {
                            backupDict = JsonSerializer.Deserialize<Dictionary<string, string>>(
                                File.ReadAllText(backupFile, Encoding.UTF8),
                                BackupManifest.JsonOptions);
                        }
                        catch { }
                    }

                    if (backupDict is not null)
                    {
                        // 1. Delete any value we added that wasn't in the original factory FxProperties
                        foreach (var currentValName in fxWrite.GetValueNames().ToList())
                        {
                            if (!backupDict.ContainsKey(currentValName))
                            {
                                try { fxWrite.DeleteValue(currentValName, throwOnMissingValue: false); } catch { }
                            }
                        }

                        // 2. Restore original string CLSID values (skipping binary/multi-string placeholders)
                        foreach (var (k, v) in backupDict)
                        {
                            if (v is "System.String[]" or "System.Byte[]") continue;

                            if (k.Equals("{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5", StringComparison.OrdinalIgnoreCase) &&
                                int.TryParse(v, out var dw))
                            {
                                fxWrite.SetValue(k, dw, RegistryValueKind.DWord);
                            }
                            else
                            {
                                fxWrite.SetValue(k, v, RegistryValueKind.String);
                            }
                        }
                    }
                    else
                    {
                        // No backup file existed — remove only the raw EqualizerAPO CLSID overrides
                        foreach (var vn in fxWrite.GetValueNames().ToList())
                        {
                            if (fxWrite.GetValue(vn)?.ToString() is string sv &&
                                (sv.Equals(ApoPreMixClsid, StringComparison.OrdinalIgnoreCase) ||
                                 sv.Equals(ApoPostMixClsid, StringComparison.OrdinalIgnoreCase)))
                            {
                                try { fxWrite.DeleteValue(vn, throwOnMissingValue: false); } catch { }
                            }
                        }
                    }

                    repaired++;
                    repairedGuids.Add(guid);
                }
            }

            if (repaired > 0 || forceCleanConfig)
            {
                LiveTerminalBus.Command("Restart-Service Audiosrv -Force (restoring clean factory headset/speaker audio)");
                RestartWindowsAudioService();
                var okMsg = repaired > 0
                    ? $"Restored clean factory driver audio on {repaired} endpoint(s) ({string.Join(", ", repairedGuids)}) and restarted Windows Audio."
                    : "Reset audio DSP config and restarted Windows Audio service cleanly.";
                LiveTerminalBus.Success(okMsg);
                return (repaired, okMsg);
            }

            return (0, "All audio endpoints have healthy driver configurations.");
        }
        catch (Exception ex)
        {
            var err = $"Audio repair note: {ex.Message}";
            LiveTerminalBus.Warn(err);
            return (repaired, err);
        }
    }

    public static (List<AudioEndpointInfo> Speakers, List<AudioEndpointInfo> Microphones, List<AudioEndpointInfo> VirtualCables) EnumerateActiveEndpoints()
    {
        var speakers = new List<AudioEndpointInfo>();
        var mics = new List<AudioEndpointInfo>();
        var virtualCables = new List<AudioEndpointInfo>();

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
                    var hooked = CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Render, guid);
                    var info = new AudioEndpointInfo(
                        dev.ID,
                        guid,
                        dev.FriendlyName,
                        AudioDeviceFlowKind.OutputSpeaker,
                        dev.ID.Equals(defaultRenderId, StringComparison.OrdinalIgnoreCase),
                        hooked);

                    speakers.Add(info);

                    if (dev.FriendlyName.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
                        dev.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
                        dev.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                        dev.FriendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                    {
                        virtualCables.Add(info);
                    }
                }
                catch { }
                finally { dev.Dispose(); }
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    var guid = ExtractEndpointGuid(dev.ID);
                    var hooked = CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Capture, guid);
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
            mics.OrderByDescending(m => m.IsDefault).ThenBy(m => m.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList(),
            virtualCables);
    }

    public static string ExtractEndpointGuid(string mmDeviceId)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId)) return string.Empty;
        var lastBrace = mmDeviceId.LastIndexOf('{');
        return lastBrace >= 0 ? mmDeviceId[lastBrace..].Trim() : mmDeviceId.Trim();
    }

    /// <summary>
    /// Returns true ONLY when EqualizerAPO is registered in FxProperties AND has a valid EqualizerAPO\Child APOs chain.
    /// </summary>
    public static bool CheckEndpointProperlyHookedByEqualizerApo(DataFlow flow, string endpointGuid)
    {
        if (string.IsNullOrWhiteSpace(endpointGuid)) return false;

        try
        {
            using var childKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\EqualizerAPO\Child APOs\{endpointGuid}", writable: false);
            if (childKey is null) return false;

            var subPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{(flow == DataFlow.Render ? "Render" : "Capture")}\{endpointGuid}\FxProperties";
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
    /// Opens Equalizer APO's official DeviceSelector.exe so vendor Child APO chains (Razer THX, Alienware Dolby, etc.)
    /// are preserved safely without ever risking audio format mismatches or buzzing.
    /// </summary>
    public static (bool Ok, string Message) LaunchOfficialDeviceSelector()
    {
        var selectorExe = Path.Combine(EqualizerApoDir, "DeviceSelector.exe");
        var configuratorExe = Path.Combine(EqualizerApoDir, "Configurator.exe");
        var target = File.Exists(selectorExe) ? selectorExe : (File.Exists(configuratorExe) ? configuratorExe : null);

        if (target is null)
        {
            return (false, "Equalizer APO DeviceSelector.exe not found in C:\\Program Files\\EqualizerAPO.");
        }

        try
        {
            LiveTerminalBus.Command($"\"{target}\"");
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return (true, "Opened Equalizer APO Device Selector — tick your speaker/headset there so vendor Child APOs stay safely chained.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to open DeviceSelector.exe: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes pure, safe Equalizer APO GraphicEQ &amp; Biquad Filter rules (NO native VST DLLs) to winstate_audio.txt.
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

            var mainConfigPath = Path.Combine(EqualizerApoConfigDir, "config.txt");
            var includeFilePath = Path.Combine(EqualizerApoConfigDir, WinStateIncludeFileName);

            EnsureMainConfigIncludesWinState(mainConfigPath);

            var configContent = BuildEqualizerApoConfigText(state);
            File.WriteAllText(includeFilePath, configContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return (true, "Live Speaker EQ updated.");
        }
        catch (Exception ex)
        {
            var err = $"Failed to write live EQ config: {ex.Message}";
            LiveTerminalBus.Error(err);
            return (false, err);
        }
    }

    public static string BuildEqualizerApoConfigText(SavedAudioCustomizerState state, string? _ = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Auto-generated by WinState Migrator Sound Customizer — pure GraphicEQ & Biquad Filters");
        sb.AppendLine();

        foreach (var spk in state.SpeakerProfiles.Where(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.EndpointGuid)))
        {
            sb.AppendLine($"# Speaker: {spk.DeviceName} ({spk.PresetName})");
            sb.AppendLine($"Device: {spk.EndpointGuid}");

            if (Math.Abs(spk.PreampDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Preamp: {Math.Clamp(spk.PreampDb, -15, 12):0.0} dB"));
            }

            if (Math.Abs(spk.BassBoostDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON LSC Fc 85 Hz Gain {Math.Clamp(spk.BassBoostDb, -12, 12):0.0} dB Q 0.71"));
            }

            if (Math.Abs(spk.ClarityDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON HSC Fc 6500 Hz Gain {Math.Clamp(spk.ClarityDb, -12, 12):0.0} dB Q 0.71"));
            }

            if (spk.Bands10Db is { Length: 10 } && spk.Bands10Db.Any(b => Math.Abs(b) > 0.04))
            {
                var pairs = new string[10];
                for (var i = 0; i < 10; i++)
                {
                    pairs[i] = string.Create(CultureInfo.InvariantCulture, $"{SpeakerEqProfile.StandardFrequenciesHz[i]} {Math.Clamp(spk.Bands10Db[i], -12, 12):0.0}");
                }
                sb.AppendLine($"GraphicEQ: {string.Join("; ", pairs)}");
            }

            sb.AppendLine();
        }

        // Reset device selector back to 'none' at end of include file so nothing leaks into subsequent lines
        sb.AppendLine("Device: none");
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

    // ── Safe User-Space WASAPI Voice Changer & Live Monitor ───────────────────────────────

    public void UpdateLiveVoiceParameters(MicTuningProfile profile)
    {
        lock (_voiceEngineLock)
        {
            _monitorDsp?.UpdateFromProfile(profile);
            _discordDsp?.UpdateFromProfile(profile);
        }
    }

    public (bool Ok, string Message) StartLiveVoiceEngine(
        string micMmDeviceId,
        MicTuningProfile profile,
        bool hearInHeadphones,
        string? discordVirtualOutputMmDeviceId)
    {
        lock (_voiceEngineLock)
        {
            StopLiveVoiceEngineInternal();

            if (!hearInHeadphones && string.IsNullOrWhiteSpace(discordVirtualOutputMmDeviceId))
            {
                return (true, "Voice monitor stopped.");
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var micDevice = enumerator.GetDevice(micMmDeviceId);

                _micCapture = new WasapiCapture(micDevice, true, 24);
                var captureFmt = _micCapture.WaveFormat;

                if (hearInHeadphones)
                {
                    var outDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    _monitorRawBuffer = new BufferedWaveProvider(captureFmt)
                    {
                        DiscardOnBufferOverflow = true,
                        BufferDuration = TimeSpan.FromMilliseconds(220)
                    };
                    _monitorDsp = new VoiceDspProcessor(_monitorRawBuffer.ToSampleProvider());
                    _monitorDsp.UpdateFromProfile(profile);

                    _monitorOut = new WasapiOut(outDevice, AudioClientShareMode.Shared, true, 25);
                    _monitorOut.Init(_monitorDsp);
                    _monitorOut.Play();
                    IsMicMonitoring = true;
                }

                if (!string.IsNullOrWhiteSpace(discordVirtualOutputMmDeviceId))
                {
                    var virtOut = enumerator.GetDevice(discordVirtualOutputMmDeviceId);
                    _discordRawBuffer = new BufferedWaveProvider(captureFmt)
                    {
                        DiscardOnBufferOverflow = true,
                        BufferDuration = TimeSpan.FromMilliseconds(220)
                    };
                    _discordDsp = new VoiceDspProcessor(_discordRawBuffer.ToSampleProvider());
                    _discordDsp.UpdateFromProfile(profile);

                    _discordVirtualOut = new WasapiOut(virtOut, AudioClientShareMode.Shared, true, 25);
                    _discordVirtualOut.Init(_discordDsp);
                    _discordVirtualOut.Play();
                    IsDiscordStreamActive = true;
                }

                _micCapture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        _monitorRawBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        _discordRawBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                };

                _micCapture.StartRecording();

                var msg = IsDiscordStreamActive
                    ? "Live Voice Changer active → streaming to Virtual Mic for Discord/Games" + (IsMicMonitoring ? " + Headphone Preview!" : "!")
                    : $"Live Mic Preview active on '{micDevice.FriendlyName}' — speak to hear your voice effects!";
                LiveTerminalBus.Success(msg);
                return (true, msg);
            }
            catch (Exception ex)
            {
                StopLiveVoiceEngineInternal();
                return (false, $"Could not start live voice stream: {ex.Message}");
            }
        }
    }

    public void StopLiveVoiceEngine()
    {
        lock (_voiceEngineLock)
        {
            StopLiveVoiceEngineInternal();
        }
    }

    private void StopLiveVoiceEngineInternal()
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        try { _monitorOut?.Stop(); } catch { }
        try { _monitorOut?.Dispose(); } catch { }
        try { _discordVirtualOut?.Stop(); } catch { }
        try { _discordVirtualOut?.Dispose(); } catch { }

        _micCapture = null;
        _monitorOut = null;
        _discordVirtualOut = null;
        _monitorRawBuffer = null;
        _discordRawBuffer = null;
        _monitorDsp = null;
        _discordDsp = null;
        IsMicMonitoring = false;
        IsDiscordStreamActive = false;
    }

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

        var backupPath = mainConfigPath + ".before_winstate.bak";
        if (!File.Exists(backupPath))
        {
            try { File.Copy(mainConfigPath, backupPath); } catch { }
        }

        var updated = existing.TrimEnd() + Environment.NewLine + includeLine + Environment.NewLine;
        File.WriteAllText(mainConfigPath, updated, new UTF8Encoding(false));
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

        using (var ownerKey = Registry.LocalMachine.OpenSubKey(hklmSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
        {
            if (ownerKey is not null)
            {
                var sec = new RegistrySecurity();
                sec.SetOwner(admins);
                ownerKey.SetAccessControl(sec);
            }
        }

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
        StopLiveVoiceEngine();
    }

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
