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
/// 2. 100% memory-safe managed C# WASAPI real-time Studio Mic Tuner &amp; Voice Changer with automatic
///    "WinState Virtual Mic" provisioning, XLR mono-centering, and exact MixFormat adaptation for Discord &amp; Games.
/// 3. Automatic self-healing RepairBrokenApoEndpoints() + stale Default-Mic restoration on startup.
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
    private readonly AiVoiceModelCatalogService _aiCatalog;
    private WasapiCapture? _micCapture;
    private WasapiOut? _monitorOut;
    private WasapiOut? _discordVirtualOut;
    private BufferedWaveProvider? _monitorRawBuffer;
    private BufferedWaveProvider? _discordRawBuffer;
    private VoiceDspProcessor? _monitorDsp;
    private VoiceDspProcessor? _discordDsp;
    private NeuralVoiceStreamEngine? _neuralEngine;
    private string? _activeRealDefaultMicToRestore;
    private string? _lastActiveMicDeviceId;
    private bool _lastHearInHeadphones;
    private VirtualLoopbackPair? _lastDiscordVirtualPair;
    private bool _lastAutoSwitchDefaultMic;

    public SoundCustomizerService(AiVoiceModelCatalogService? aiCatalog = null)
    {
        _aiCatalog = aiCatalog ?? new AiVoiceModelCatalogService();
    }

    public AiVoiceModelCatalogService AiVoiceCatalog => _aiCatalog;

    public bool IsMicMonitoring { get; private set; }
    public bool IsDiscordStreamActive { get; private set; }
    public bool IsAiVoiceActive => _neuralEngine is not null;

    public AiVoiceEngineDiagnostics? CurrentAiDiagnostics => _neuralEngine?.CurrentDiagnostics;

    public float CurrentVoicePeakLevel =>
        Math.Clamp(
            Math.Max(
                _neuralEngine?.PeakLevel ?? 0f,
                Math.Max(_monitorDsp?.PeakLevel ?? 0f, _discordDsp?.PeakLevel ?? 0f)),
            0f,
            1f);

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
    /// without a valid EqualizerAPO\Child APOs chain, and restores the user's real Default Mic if a prior session
    /// exited while "WinState Virtual Mic" was temporarily set as Default Mic.
    /// </summary>
    public static (int RepairedCount, string Message) RepairBrokenApoEndpoints(bool forceCleanConfig = false)
    {
        RestoreStaleDefaultMicFromDiskIfNeeded();

        int repaired = 0;
        var repairedGuids = new List<string>();

        try
        {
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

            EnableTakeOwnershipPrivilegesInternal();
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

                    using var childKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\EqualizerAPO\Child APOs\{guid}", writable: false);
                    if (childKey is not null)
                    {
                        continue;
                    }

                    GrantAdministratorsFullControlOnRegistryKeyInternal(fxSubPath);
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
                        foreach (var currentValName in fxWrite.GetValueNames().ToList())
                        {
                            if (!backupDict.ContainsKey(currentValName))
                            {
                                try { fxWrite.DeleteValue(currentValName, throwOnMissingValue: false); } catch { }
                            }
                        }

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

    public static void RestoreStaleDefaultMicFromDiskIfNeeded()
    {
        try
        {
            var state = LoadState();
            if (string.IsNullOrWhiteSpace(state.SavedRealDefaultMicId)) return;

            using var enumerator = new MMDeviceEnumerator();
            var currentDefaultCap = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            var currentGuid = ExtractEndpointGuid(currentDefaultCap.ID);

            if (VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Capture, currentGuid, currentDefaultCap.FriendlyName))
            {
                AudioPolicyConfig.SetDefaultEndpointAllRoles(state.SavedRealDefaultMicId);
            }

            SaveState(state with { SavedRealDefaultMicId = null });
        }
        catch { }
    }

    public static (List<AudioEndpointInfo> Speakers, List<AudioEndpointInfo> Microphones, VirtualLoopbackPair? VirtualMicPair) EnumerateActiveEndpoints()
    {
        var speakers = new List<AudioEndpointInfo>();
        var mics = new List<AudioEndpointInfo>();
        var virtPair = VirtualMicProvisioningService.FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: true);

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
                    // Hide internal loopback cable sinks from the physical Speakers EQ list
                    if (VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Render, guid, dev.FriendlyName))
                    {
                        continue;
                    }

                    var hooked = CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Render, guid);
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
                    // Exclude the Virtual Mic itself from the physical source Mic dropdown so it can never feedback-loop
                    if (VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Capture, guid, dev.FriendlyName))
                    {
                        continue;
                    }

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
            virtPair);
    }

    public static string ExtractEndpointGuid(string mmDeviceId)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId)) return string.Empty;
        var lastBrace = mmDeviceId.LastIndexOf('{');
        return lastBrace >= 0 ? mmDeviceId[lastBrace..].Trim() : mmDeviceId.Trim();
    }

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

    // ── Safe User-Space WASAPI Voice Changer & Virtual Mic Streamer ───────────────────────

    public void UpdateLiveVoiceParameters(MicTuningProfile profile)
    {
        lock (_voiceEngineLock)
        {
            bool isStreaming = IsMicMonitoring || IsDiscordStreamActive;
            if (!isStreaming)
            {
                return;
            }

            bool wantsAi = profile.UseAiVoiceChanger &&
                           !string.IsNullOrWhiteSpace(profile.SelectedAiVoiceId) &&
                           _aiCatalog.TryResolveReadyModelPaths(profile.SelectedAiVoiceId, out _, out _, out _, out _);

            bool currentlyAi = _neuralEngine is not null;
            bool needHotSwap = wantsAi != currentlyAi ||
                               (wantsAi && _neuralEngine is not null &&
                                (!_neuralEngine.VoiceId.Equals(profile.SelectedAiVoiceId, StringComparison.OrdinalIgnoreCase) ||
                                 _neuralEngine.ComputePreference != profile.AiComputePreference ||
                                 _neuralEngine.StreamingMethod != profile.AiStreamingMethod));

            if (needHotSwap && !string.IsNullOrWhiteSpace(_lastActiveMicDeviceId))
            {
                StartLiveVoiceEngine(
                    _lastActiveMicDeviceId,
                    profile,
                    _lastHearInHeadphones,
                    _lastDiscordVirtualPair,
                    _lastAutoSwitchDefaultMic);
                return;
            }

            _neuralEngine?.UpdateFromProfile(profile);
            _monitorDsp?.UpdateFromProfile(profile);
            _discordDsp?.UpdateFromProfile(profile);
        }
    }

    public (bool Ok, string Message) StartLiveVoiceEngine(
        string micMmDeviceId,
        MicTuningProfile profile,
        bool hearInHeadphones,
        VirtualLoopbackPair? discordVirtualPair,
        bool autoSwitchDefaultMicForDiscord)
    {
        lock (_voiceEngineLock)
        {
            if (!hearInHeadphones && discordVirtualPair is null)
            {
                StopLiveVoiceEngineInternal();
                _lastActiveMicDeviceId = null;
                _lastHearInHeadphones = false;
                _lastDiscordVirtualPair = null;
                return (true, "Voice stream stopped.");
            }

            AiVoiceModelInfo? aiModelInfo = null;
            string contentVecPath = string.Empty;
            string? swiftPitchPath = null;
            bool useAiPipeline = profile.UseAiVoiceChanger &&
                                 !string.IsNullOrWhiteSpace(profile.SelectedAiVoiceId) &&
                                 _aiCatalog.TryResolveReadyModelPaths(
                                     profile.SelectedAiVoiceId,
                                     out aiModelInfo,
                                     out contentVecPath,
                                     out swiftPitchPath,
                                     out _);

            bool canReuseWarmPipeline =
                useAiPipeline &&
                aiModelInfo is not null &&
                _neuralEngine is not null &&
                _neuralEngine.VoiceId.Equals(aiModelInfo.Id, StringComparison.OrdinalIgnoreCase) &&
                _neuralEngine.ComputePreference == profile.AiComputePreference;

            RvcOnnxPipeline? reusablePipeline = StopLiveVoiceEngineInternal(detachPipeline: canReuseWarmPipeline);

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var micDevice = enumerator.GetDevice(micMmDeviceId);

                try
                {
                    micDevice.AudioEndpointVolume.Mute = false;
                }
                catch { }

                (int capturePeriodMs, int outputPeriodMs) = useAiPipeline
                    ? profile.AiStreamingMethod switch
                    {
                        AiVoiceStreamingMethod.MethodB_LookaheadContextHd => (12, 16),
                        AiVoiceStreamingMethod.MethodC_HybridConsonantExpander => (10, 14),
                        _ => (10, 12)
                    }
                    : (22, 24);

                _micCapture = new WasapiCapture(micDevice, true, capturePeriodMs);
                var captureFmt = _micCapture.WaveFormat;

                if (useAiPipeline && aiModelInfo is not null)
                {
                    MMDevice? outDevice = hearInHeadphones ? ResolveRealHeadphoneOutputDevice(enumerator) : null;
                    MMDevice? virtOut = null;

                    if (discordVirtualPair is not null)
                    {
                        virtOut = enumerator.GetDevice(discordVirtualPair.RenderFeedEndpoint.MmDeviceId);
                        var virtCap = enumerator.GetDevice(discordVirtualPair.CaptureVirtualMicEndpoint.MmDeviceId);

                        try
                        {
                            virtOut.AudioEndpointVolume.Mute = false;
                            virtOut.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
                            virtCap.AudioEndpointVolume.Mute = false;
                            virtCap.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
                        }
                        catch { }
                    }

                    RvcOnnxPipeline pipeline;
                    if (reusablePipeline is not null)
                    {
                        LiveTerminalBus.Info($"Switching RVC AI Voice '{aiModelInfo.DisplayName}' to {FormatStreamingMethodLabel(profile.AiStreamingMethod)}...");
                        reusablePipeline.ConfigureStreamingMethod(profile.AiStreamingMethod, runWarmup: true);
                        pipeline = reusablePipeline;
                        reusablePipeline = null;
                    }
                    else
                    {
                        LiveTerminalBus.Info($"Initializing RVC AI Voice '{aiModelInfo.DisplayName}' ({FormatStreamingMethodLabel(profile.AiStreamingMethod)}, warming up ONNX shaders)...");
                        pipeline = RvcOnnxPipeline.Load(
                            contentVecPath,
                            aiModelInfo.LocalFilePath,
                            swiftPitchPath,
                            profile.AiComputePreference,
                            profile.AiStreamingMethod);
                    }

                    try
                    {
                        _neuralEngine = new NeuralVoiceStreamEngine(
                            aiModelInfo.Id,
                            profile.AiComputePreference,
                            pipeline,
                            captureFmt,
                            profile,
                            outDevice?.AudioClient.MixFormat,
                            virtOut?.AudioClient.MixFormat);
                    }
                    catch
                    {
                        pipeline.Dispose();
                        throw;
                    }

                    if (outDevice is not null && _neuralEngine.MonitorWaveOutput is not null)
                    {
                        _monitorOut = new WasapiOut(outDevice, AudioClientShareMode.Shared, true, outputPeriodMs);
                        _monitorOut.Init(_neuralEngine.MonitorWaveOutput);
                        _monitorOut.Play();
                        IsMicMonitoring = true;
                    }

                    if (discordVirtualPair is not null && virtOut is not null && _neuralEngine.DiscordWaveOutput is not null)
                    {
                        _discordVirtualOut = new WasapiOut(virtOut, AudioClientShareMode.Shared, true, outputPeriodMs);
                        _discordVirtualOut.Init(_neuralEngine.DiscordWaveOutput);
                        _discordVirtualOut.Play();
                        IsDiscordStreamActive = true;

                        if (autoSwitchDefaultMicForDiscord)
                        {
                            _activeRealDefaultMicToRestore = micMmDeviceId;
                            try
                            {
                                var st = LoadState();
                                SaveState(st with { SavedRealDefaultMicId = micMmDeviceId });
                            }
                            catch { }

                            AudioPolicyConfig.SetDefaultEndpointAllRoles(discordVirtualPair.CaptureVirtualMicEndpoint.MmDeviceId);
                        }
                    }

                    _micCapture.DataAvailable += (_, e) =>
                    {
                        if (e.BytesRecorded > 0)
                        {
                            _neuralEngine?.PushCaptureBytes(e.Buffer, 0, e.BytesRecorded);
                        }
                    };

                    _neuralEngine.Start();
                    _micCapture.StartRecording();

                    _lastActiveMicDeviceId = micMmDeviceId;
                    _lastHearInHeadphones = hearInHeadphones;
                    _lastDiscordVirtualPair = discordVirtualPair;
                    _lastAutoSwitchDefaultMic = autoSwitchDefaultMicForDiscord;

                    string accelTag = $"{pipeline.ActiveExecutionProvider}: {pipeline.ActiveDeviceName}";
                    string methodTag = FormatStreamingMethodLabel(profile.AiStreamingMethod);
                    if (IsDiscordStreamActive && discordVirtualPair is not null)
                    {
                        var virtMicName = discordVirtualPair.CaptureVirtualMicEndpoint.FriendlyName;
                        var msg = $"AI LIVE on Discord! '{aiModelInfo.DisplayName}' [{methodTag}] ({accelTag}) → '{virtMicName}'.";
                        LiveTerminalBus.Success(msg);
                        return (true, msg);
                    }
                    else
                    {
                        var msg = $"AI Mic Preview active: '{aiModelInfo.DisplayName}' [{methodTag}] ({accelTag}, {pipeline.OutputSampleRateHz / 1000} kHz)!";
                        LiveTerminalBus.Success(msg);
                        return (true, msg);
                    }
                }

                if (hearInHeadphones)
                {
                    var outDevice = ResolveRealHeadphoneOutputDevice(enumerator);
                    if (outDevice is not null)
                    {
                        _monitorRawBuffer = new BufferedWaveProvider(captureFmt)
                        {
                            DiscardOnBufferOverflow = true,
                            BufferDuration = TimeSpan.FromMilliseconds(240)
                        };
                        var centeredMonitor = VoiceDspProcessor.EnsureCenteredStereo(_monitorRawBuffer.ToSampleProvider());
                        _monitorDsp = new VoiceDspProcessor(centeredMonitor);
                        _monitorDsp.UpdateFromProfile(profile);

                        var monitorMixFmt = outDevice.AudioClient.MixFormat;
                        var monitorWaveOut = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(_monitorDsp, monitorMixFmt);

                        _monitorOut = new WasapiOut(outDevice, AudioClientShareMode.Shared, true, 24);
                        _monitorOut.Init(monitorWaveOut);
                        _monitorOut.Play();
                        IsMicMonitoring = true;
                    }
                }

                if (discordVirtualPair is not null)
                {
                    var virtOut = enumerator.GetDevice(discordVirtualPair.RenderFeedEndpoint.MmDeviceId);
                    var virtCap = enumerator.GetDevice(discordVirtualPair.CaptureVirtualMicEndpoint.MmDeviceId);

                    try
                    {
                        virtOut.AudioEndpointVolume.Mute = false;
                        virtOut.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
                        virtCap.AudioEndpointVolume.Mute = false;
                        virtCap.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
                    }
                    catch { }

                    _discordRawBuffer = new BufferedWaveProvider(captureFmt)
                    {
                        DiscardOnBufferOverflow = true,
                        BufferDuration = TimeSpan.FromMilliseconds(240)
                    };
                    var centeredDiscord = VoiceDspProcessor.EnsureCenteredStereo(_discordRawBuffer.ToSampleProvider());
                    _discordDsp = new VoiceDspProcessor(centeredDiscord);
                    _discordDsp.UpdateFromProfile(profile);

                    var virtMixFmt = virtOut.AudioClient.MixFormat;
                    var virtWaveOut = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(_discordDsp, virtMixFmt);

                    _discordVirtualOut = new WasapiOut(virtOut, AudioClientShareMode.Shared, true, 24);
                    _discordVirtualOut.Init(virtWaveOut);
                    _discordVirtualOut.Play();
                    IsDiscordStreamActive = true;

                    if (autoSwitchDefaultMicForDiscord)
                    {
                        // Save real physical mic so Stop/Close/Startup restores it automatically!
                        _activeRealDefaultMicToRestore = micMmDeviceId;
                        try
                        {
                            var st = LoadState();
                            SaveState(st with { SavedRealDefaultMicId = micMmDeviceId });
                        }
                        catch { }

                        AudioPolicyConfig.SetDefaultEndpointAllRoles(discordVirtualPair.CaptureVirtualMicEndpoint.MmDeviceId);
                    }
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

                _lastActiveMicDeviceId = micMmDeviceId;
                _lastHearInHeadphones = hearInHeadphones;
                _lastDiscordVirtualPair = discordVirtualPair;
                _lastAutoSwitchDefaultMic = autoSwitchDefaultMicForDiscord;

                if (IsDiscordStreamActive && discordVirtualPair is not null)
                {
                    var virtMicName = discordVirtualPair.CaptureVirtualMicEndpoint.FriendlyName;
                    var msg = autoSwitchDefaultMicForDiscord
                        ? $"LIVE on Discord! Streaming '{micDevice.FriendlyName}' → '{virtMicName}' (auto-selected as Default Mic — or choose '{virtMicName}' in Discord)."
                        : $"LIVE! Streaming '{micDevice.FriendlyName}' → '{virtMicName}' — select '{virtMicName}' as Input Device in Discord.";
                    LiveTerminalBus.Success(msg);
                    return (true, msg);
                }
                else
                {
                    var msg = $"Live Mic Preview active on '{micDevice.FriendlyName}' — speak to hear your voice effects!";
                    LiveTerminalBus.Success(msg);
                    return (true, msg);
                }
            }
            catch (Exception ex)
            {
                try { reusablePipeline?.Dispose(); } catch { }
                StopLiveVoiceEngineInternal();
                var err = $"Could not start live voice stream: {ex.Message}";
                LiveTerminalBus.Error(err);
                return (false, err);
            }
        }
    }

    private static MMDevice? ResolveRealHeadphoneOutputDevice(MMDeviceEnumerator enumerator)
    {
        try
        {
            var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var defGuid = ExtractEndpointGuid(def.ID);
            if (!VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Render, defGuid, def.FriendlyName))
            {
                return def;
            }
        }
        catch { }

        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var guid = ExtractEndpointGuid(dev.ID);
            if (!VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Render, guid, dev.FriendlyName))
            {
                return dev;
            }
            dev.Dispose();
        }

        return null;
    }

    public void StopLiveVoiceEngine()
    {
        lock (_voiceEngineLock)
        {
            StopLiveVoiceEngineInternal();
        }
    }

    private RvcOnnxPipeline? StopLiveVoiceEngineInternal(bool detachPipeline = false)
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        try { _monitorOut?.Stop(); } catch { }
        try { _monitorOut?.Dispose(); } catch { }
        try { _discordVirtualOut?.Stop(); } catch { }
        try { _discordVirtualOut?.Dispose(); } catch { }

        RvcOnnxPipeline? detached = null;
        if (detachPipeline && _neuralEngine is not null)
        {
            try { detached = _neuralEngine.DetachPipelineAndStop(); } catch { }
        }
        else
        {
            try { _neuralEngine?.Dispose(); } catch { }
        }

        _micCapture = null;
        _monitorOut = null;
        _discordVirtualOut = null;
        _monitorRawBuffer = null;
        _discordRawBuffer = null;
        _monitorDsp = null;
        _discordDsp = null;
        _neuralEngine = null;
        IsMicMonitoring = false;
        IsDiscordStreamActive = false;

        if (!string.IsNullOrWhiteSpace(_activeRealDefaultMicToRestore))
        {
            var restoreId = _activeRealDefaultMicToRestore;
            _activeRealDefaultMicToRestore = null;
            AudioPolicyConfig.SetDefaultEndpointAllRoles(restoreId);
            try
            {
                var st = LoadState();
                if (st.SavedRealDefaultMicId is not null)
                {
                    SaveState(st with { SavedRealDefaultMicId = null });
                }
            }
            catch { }
        }

        return detached;
    }

    private static string FormatStreamingMethodLabel(AiVoiceStreamingMethod method) => method switch
    {
        AiVoiceStreamingMethod.MethodB_LookaheadContextHd => "Method B • HD Lookahead",
        AiVoiceStreamingMethod.MethodC_HybridConsonantExpander => "Method C • Crisp & Soft-Expander",
        _ => "Method A • Fast SOLA"
    };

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

    internal static void GrantAdministratorsFullControlOnRegistryKeyInternal(string hklmSubKey)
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

    internal static void EnableTakeOwnershipPrivilegesInternal()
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
