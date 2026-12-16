using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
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
/// 100% Self-Sufficient Sound &amp; Microphone Customizer:
/// 1. Built-in embedded headless x64 Windows APO DSP runtime (auto-provisioned to Program Files\WAOM\AudioEngine
///    with zero external app installs, zero Qt GUI tools, and zero DeviceSelector.exe dependency).
/// 2. Safe native C# Child-APO v2 endpoint hooking &amp; typed factory FxProperties backup/restore for both
///    Speakers/Headphones EQ and optional Always-On System-Wide Microphone Studio EQ.
/// 3. 100% memory-safe managed C# WASAPI real-time Studio Mic Tuner, YIN Auto-Tune &amp; Local DirectML GPU RVC AI
///    Voice Changer with automatic signed "WinState Virtual Mic" provisioning and zero double-EQ protection.
/// </summary>
public sealed class SoundCustomizerService : IDisposable
{
    public const string LegacyEqualizerApoDir = @"C:\Program Files\EqualizerAPO";
    public const string LegacyEqualizerApoConfigDir = @"C:\Program Files\EqualizerAPO\config";
    public const string LegacyEqualizerApoVstDir = @"C:\Program Files\EqualizerAPO\VSTPlugins";
    public const string WinStateIncludeFileName = "winstate_audio.txt";
    public const string EmbeddedApoArchiveResourceName = "WinStateMigrator.Core.WaomApoEngine.zip";

    private const string WaomCleanConfigHeader = "# Managed by WAOM Built-In Audio Engine";
    private const string ApoPreMixClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
    private const string ApoPostMixClsid = "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}";
    private const string ApoInterfaceGuid = "{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}";
    private const string DefaultSignalProcessingMode = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";

    // Windows MMDevice FxProperties property keys (matching DeviceAPOInfo v2 specification)
    private const string PKeyLfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1";
    private const string PKeyGfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},2";
    private const string PKeySfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5";
    private const string PKeyMfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
    private const string PKeyEfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7";
    private const string PKeyCompositeSfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13";
    private const string PKeyCompositeEfx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
    private const string PKeySfxModes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},5";
    private const string PKeyEfxModes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},7";
    private const string PKeyDisableSysFxLegacy = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},3";
    private const string PKeyDisableSysFx = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    private const string MissingChildSentinel = "!VALUE";

    private const string EqualizerApoRegRoot = @"SOFTWARE\EqualizerAPO";
    private const string EqualizerApoChildRegRoot = @"SOFTWARE\EqualizerAPO\Child APOs";
    private const string WaomChildBackupRegRoot = @"SOFTWARE\WAOM\AudioEngine\ChildAPOs";

    private static readonly string[] RequiredEngineFiles =
    [
        "EqualizerAPO.dll",
        "fftw3f.dll",
        "sndfile.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "msvcp140_2.dll",
        "vcruntime140.dll",
        "vcruntime140_1.dll"
    ];

    private static readonly object _apoInstallLock = new();
    private static readonly object _saveFileLock = new();

    private static volatile bool _engineVerifiedThisSession;
    private static volatile string _cachedVerifiedEngineDir = string.Empty;
    private static volatile string[] _cachedConfigDirs = [];

    private sealed record PendingLiveConfigWrite(string ConfigContent, string[]? CustomConfigDirs);
    private static PendingLiveConfigWrite? _pendingLiveConfigWrite;
    private static int _liveWriterRunning;
    private static Task _activeLiveWriteTask = Task.CompletedTask;

    private sealed record PendingStateWrite(SavedAudioCustomizerState State, string? CustomPath);
    private static PendingStateWrite? _pendingStateWrite;
    private static int _stateSaverRunning;
    private static Task _activeStateSaveTask = Task.CompletedTask;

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

    public static string GetBuiltInApoEngineDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WAOM", "AudioEngine");

    public static string GetBuiltInApoConfigDir() =>
        Path.Combine(GetBuiltInApoEngineDir(), "config");

    public static string GetStateFilePath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "audio_customizer.json");

    /// <summary>
    /// Returns true whenever either WAOM's embedded APO engine resource is compiled in (always true in WAOM builds)
    /// or an active APO engine DLL is already deployed on disk.
    /// </summary>
    public static bool IsBuiltInOrSystemApoAvailable()
    {
        if (File.Exists(Path.Combine(GetBuiltInApoEngineDir(), "EqualizerAPO.dll")) ||
            File.Exists(Path.Combine(LegacyEqualizerApoDir, "EqualizerAPO.dll")))
        {
            return true;
        }

        using var stream = typeof(SoundCustomizerService).Assembly.GetManifestResourceStream(EmbeddedApoArchiveResourceName);
        return stream is not null;
    }

    public static bool IsEqualizerApoInstalled() => IsBuiltInOrSystemApoAvailable();

    public static SavedAudioCustomizerState LoadState(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new SavedAudioCustomizerState([], []).Normalize();
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<SavedAudioCustomizerState>(json, BackupManifest.JsonOptions);
            return (parsed ?? new SavedAudioCustomizerState([], [])).Normalize();
        }
        catch
        {
            return new SavedAudioCustomizerState([], []).Normalize();
        }
    }

    public static void SaveState(SavedAudioCustomizerState state, string? customPath = null)
    {
        var normalized = state.Normalize();
        var path = string.IsNullOrWhiteSpace(customPath) ? GetStateFilePath() : customPath;
        var serialized = JsonSerializer.Serialize(normalized, BackupManifest.JsonOptions);

        lock (_saveFileLock)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, serialized, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    /// <summary>
    /// Non-blocking coalesced state persistence so slider drags and UI toggles never perform disk I/O on the WPF UI thread.
    /// </summary>
    public static void QueueSaveStateBackground(SavedAudioCustomizerState state, string? customPath = null)
    {
        var snapshot = state.Normalize();
        Interlocked.Exchange(ref _pendingStateWrite, new PendingStateWrite(snapshot, customPath));
        EnsureStateSaverLoopRunning();
    }

    /// <summary>
    /// Non-blocking coalesced live APO config writer (&lt;0.03 ms on calling thread).
    /// Formats <c>winstate_audio.txt</c> in memory and writes asynchronously off the UI thread without acquiring install locks.
    /// </summary>
    public static void QueueLiveApoConfigWrite(SavedAudioCustomizerState state, IReadOnlyList<string>? customConfigDirs = null)
    {
        var configContent = BuildEqualizerApoConfigText(state);
        var customCopy = customConfigDirs is { Count: > 0 } ? customConfigDirs.ToArray() : null;
        Interlocked.Exchange(ref _pendingLiveConfigWrite, new PendingLiveConfigWrite(configContent, customCopy));
        EnsureLiveWriterLoopRunning();
    }

    public static async Task FlushPendingBackgroundWritesAsync()
    {
        for (int pass = 0; pass < 6; pass++)
        {
            var liveTask = _activeLiveWriteTask;
            var saveTask = _activeStateSaveTask;
            await Task.WhenAll(liveTask, saveTask).ConfigureAwait(false);

            if (Volatile.Read(ref _pendingLiveConfigWrite) is null &&
                Volatile.Read(ref _pendingStateWrite) is null &&
                Volatile.Read(ref _liveWriterRunning) == 0 &&
                Volatile.Read(ref _stateSaverRunning) == 0)
            {
                break;
            }
        }
    }

    private static void EnsureLiveWriterLoopRunning()
    {
        if (Interlocked.CompareExchange(ref _liveWriterRunning, 1, 0) != 0)
        {
            return;
        }

        _activeLiveWriteTask = Task.Run(DrainLiveConfigWritesCore);
    }

    private static void DrainLiveConfigWritesCore()
    {
        try
        {
            while (true)
            {
                var next = Interlocked.Exchange(ref _pendingLiveConfigWrite, null);
                if (next is null)
                {
                    break;
                }

                string[] dirs;
                if (next.CustomConfigDirs is { Length: > 0 })
                {
                    dirs = next.CustomConfigDirs;
                }
                else
                {
                    dirs = _cachedConfigDirs;
                    if (dirs.Length == 0)
                    {
                        EnsureBuiltInApoEngineReady();
                        dirs = _cachedConfigDirs;
                        if (dirs.Length == 0)
                        {
                            dirs = GetActiveApoConfigDirectories().ToArray();
                            _cachedConfigDirs = dirs;
                        }
                    }
                }

                WriteIncludeFileToConfigDirs(next.ConfigContent, dirs);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _liveWriterRunning, 0);
            if (Volatile.Read(ref _pendingLiveConfigWrite) is not null &&
                Interlocked.CompareExchange(ref _liveWriterRunning, 1, 0) == 0)
            {
                _activeLiveWriteTask = Task.Run(DrainLiveConfigWritesCore);
            }
        }
    }

    private static void WriteIncludeFileToConfigDirs(string configContent, IReadOnlyList<string> dirs)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var cfgDir in dirs)
        {
            try
            {
                File.WriteAllText(Path.Combine(cfgDir, WinStateIncludeFileName), configContent, utf8NoBom);
            }
            catch
            {
                try
                {
                    Directory.CreateDirectory(cfgDir);
                    EnsureCleanWaomMainConfig(Path.Combine(cfgDir, "config.txt"));
                    File.WriteAllText(Path.Combine(cfgDir, WinStateIncludeFileName), configContent, utf8NoBom);
                }
                catch { }
            }
        }
    }

    private static void EnsureStateSaverLoopRunning()
    {
        if (Interlocked.CompareExchange(ref _stateSaverRunning, 1, 0) != 0)
        {
            return;
        }

        _activeStateSaveTask = Task.Run(DrainStateSavesCore);
    }

    private static void DrainStateSavesCore()
    {
        try
        {
            while (true)
            {
                var next = Interlocked.Exchange(ref _pendingStateWrite, null);
                if (next is null)
                {
                    break;
                }

                try
                {
                    SaveState(next.State, next.CustomPath);
                }
                catch { }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _stateSaverRunning, 0);
            if (Volatile.Read(ref _pendingStateWrite) is not null &&
                Interlocked.CompareExchange(ref _stateSaverRunning, 1, 0) == 0)
            {
                _activeStateSaveTask = Task.Run(DrainStateSavesCore);
            }
        }
    }

    /// <summary>
    /// Ensures WAOM's self-contained headless x64 APO DSP runtime is extracted to Program Files\WAOM\AudioEngine,
    /// readable by NT AUTHORITY\LOCAL SERVICE (audiodg.exe), and registered in Windows COM + AudioEngine if no valid
    /// APO registration currently exists on disk (e.g. clean Windows PC or after Equalizer APO is uninstalled).
    /// </summary>
    public static (bool Ok, bool RegistrationChanged, string EngineDir, string Message) EnsureBuiltInApoEngineReady(bool forceReverify = false)
    {
        if (!forceReverify &&
            _engineVerifiedThisSession &&
            _cachedConfigDirs.Length > 0 &&
            !string.IsNullOrWhiteSpace(_cachedVerifiedEngineDir) &&
            File.Exists(Path.Combine(_cachedVerifiedEngineDir, "EqualizerAPO.dll")))
        {
            return (true, false, _cachedVerifiedEngineDir, $"WAOM Built-In Audio Engine active ({_cachedVerifiedEngineDir}).");
        }

        lock (_apoInstallLock)
        {
            if (!forceReverify &&
                _engineVerifiedThisSession &&
                _cachedConfigDirs.Length > 0 &&
                !string.IsNullOrWhiteSpace(_cachedVerifiedEngineDir) &&
                File.Exists(Path.Combine(_cachedVerifiedEngineDir, "EqualizerAPO.dll")))
            {
                return (true, false, _cachedVerifiedEngineDir, $"WAOM Built-In Audio Engine active ({_cachedVerifiedEngineDir}).");
            }
            var builtInDir = GetBuiltInApoEngineDir();
            var builtInCfgDir = GetBuiltInApoConfigDir();
            var builtInDll = Path.Combine(builtInDir, "EqualizerAPO.dll");
            bool registrationChanged = false;

            try
            {
                bool anyMissing = RequiredEngineFiles.Any(f => !File.Exists(Path.Combine(builtInDir, f)));
                if (anyMissing)
                {
                    Directory.CreateDirectory(builtInDir);
                    using var stream = typeof(SoundCustomizerService).Assembly.GetManifestResourceStream(EmbeddedApoArchiveResourceName);
                    if (stream is not null)
                    {
                        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                        foreach (var entry in archive.Entries)
                        {
                            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
                            var destFile = Path.Combine(builtInDir, entry.Name);
                            try
                            {
                                if (File.Exists(destFile) && new FileInfo(destFile).Length == entry.Length)
                                {
                                    continue;
                                }

                                using var entryStream = entry.Open();
                                using var outFs = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.Read);
                                entryStream.CopyTo(outFs);
                            }
                            catch (IOException) when (File.Exists(destFile))
                            {
                                // Already loaded in audiodg.exe — safe to keep existing binary
                            }
                        }
                    }
                }

                Directory.CreateDirectory(builtInCfgDir);
                EnsureAudioServiceReadPermissions(builtInDir);

                var mainBuiltInCfg = Path.Combine(builtInCfgDir, "config.txt");
                EnsureCleanWaomMainConfig(mainBuiltInCfg);

                // Inspect active COM registration; if missing or pointing to a deleted DLL, register WAOM's built-in engine
                string? registeredPreDll = ReadRegisteredInprocServerDll(ApoPreMixClsid);
                string? registeredPostDll = ReadRegisteredInprocServerDll(ApoPostMixClsid);
                bool preExists = !string.IsNullOrWhiteSpace(registeredPreDll) && File.Exists(registeredPreDll);
                bool postExists = !string.IsNullOrWhiteSpace(registeredPostDll) && File.Exists(registeredPostDll);
                bool preApoMetaOk = HasAudioProcessingObjectRegistration(ApoPreMixClsid);
                bool postApoMetaOk = HasAudioProcessingObjectRegistration(ApoPostMixClsid);

                string targetDll = (preExists && postExists)
                    ? registeredPreDll!
                    : (File.Exists(builtInDll)
                        ? builtInDll
                        : Path.Combine(LegacyEqualizerApoDir, "EqualizerAPO.dll"));

                if (!File.Exists(targetDll))
                {
                    return (false, false, builtInDir, "Built-in WAOM Audio Engine DLL could not be provisioned (check Administrator rights).");
                }

                string targetEngineDir = Path.GetDirectoryName(targetDll) ?? builtInDir;
                string targetConfigDir = Path.Combine(targetEngineDir, "config");
                Directory.CreateDirectory(targetConfigDir);

                if (!preExists || !postExists || !preApoMetaOk || !postApoMetaOk)
                {
                    RegisterApoComClass(ApoPreMixClsid, "EqualizerAPO Pre-Mix Class", targetDll);
                    RegisterApoComClass(ApoPostMixClsid, "EqualizerAPO Post-Mix Class", targetDll);
                    registrationChanged = true;
                }

                using (var apoRoot = Registry.LocalMachine.CreateSubKey(EqualizerApoRegRoot, writable: true))
                {
                    var curCfg = apoRoot.GetValue("ConfigPath")?.ToString();
                    if (string.IsNullOrWhiteSpace(curCfg) || !Directory.Exists(curCfg) || !preExists || !postExists)
                    {
                        apoRoot.SetValue("InstallPath", targetEngineDir, RegistryValueKind.String);
                        apoRoot.SetValue("ConfigPath", targetConfigDir, RegistryValueKind.String);
                        apoRoot.SetValue("EnableTrace", "false", RegistryValueKind.String);
                        registrationChanged = true;
                    }
                    else if (apoRoot.GetValue("EnableTrace") is null)
                    {
                        apoRoot.SetValue("EnableTrace", "false", RegistryValueKind.String);
                    }
                }

                using (var childRoot = Registry.LocalMachine.CreateSubKey(EqualizerApoChildRegRoot, writable: true))
                {
                    // Restore any WAOM-backed Child APO entries if EqualizerAPO's uninstaller ever wiped Child APOs
                    RestoreMirroredChildAposIfMissing(childRoot);
                }

                var activeDirs = GetActiveApoConfigDirectories();
                foreach (var dir in activeDirs)
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                        EnsureCleanWaomMainConfig(Path.Combine(dir, "config.txt"));
                    }
                    catch { }
                }

                _cachedConfigDirs = activeDirs.ToArray();
                _cachedVerifiedEngineDir = targetEngineDir;
                _engineVerifiedThisSession = true;

                return (true, registrationChanged, targetEngineDir, $"WAOM Built-In Audio Engine active ({targetEngineDir}).");
            }
            catch (Exception ex)
            {
                var warn = $"Audio engine provisioning warning: {ex.Message}";
                LiveTerminalBus.Warn(warn);
                return (File.Exists(builtInDll) || File.Exists(Path.Combine(LegacyEqualizerApoDir, "EqualizerAPO.dll")),
                    registrationChanged,
                    builtInDir,
                    warn);
            }
        }
    }

    /// <summary>
    /// Startup &amp; manual Audio Repair:
    /// - When <paramref name="forceCleanConfig"/> is false (normal startup): repairs broken unchained endpoints,
    ///   auto-provisions &amp; hooks any active connected device that has EQ enabled in saved state, and applies live EQ.
    /// - When <paramref name="forceCleanConfig"/> is true ("Repair / Restore Stock Audio" button): cleanly unhooks
    ///   all APO-hooked endpoints back to 100% stock factory driver FxProperties and restarts Windows Audio.
    /// </summary>
    public static (int RepairedCount, string Message) RepairBrokenApoEndpoints(bool forceCleanConfig = false)
    {
        RestoreStaleDefaultMicFromDiskIfNeeded();

        int repaired = 0;
        var repairedGuids = new List<string>();

        try
        {
            var oldVst = Path.Combine(LegacyEqualizerApoVstDir, "wsm_voicefx.dll");
            if (File.Exists(oldVst))
            {
                try { File.Delete(oldVst); } catch { }
            }

            EnableTakeOwnershipPrivilegesInternal();

            if (forceCleanConfig)
            {
                // Full factory reset requested by user: restore all hooked endpoints to stock driver FxProperties
                var savedDefaults = CaptureCurrentDefaultEndpoints();

                foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                {
                    var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
                    var flowRoot = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}";
                    using var rootKey = Registry.LocalMachine.OpenSubKey(flowRoot, writable: false);
                    if (rootKey is null) continue;

                    foreach (var guid in rootKey.GetSubKeyNames())
                    {
                        bool hasApo = CheckEndpointHasAnyApoClsidInFx(flow, guid);
                        using var childKey = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{guid}", writable: false);
                        if (!hasApo && childKey is null) continue;

                        if (UninstallNativeApoFromEndpointCore(flow, guid))
                        {
                            repaired++;
                            repairedGuids.Add(guid);
                        }
                    }
                }

                // Clear active winstate_audio.txt files and turn off active EQ flags so user starts from clean stock audio
                foreach (var cfgDir in GetActiveApoConfigDirectories())
                {
                    var incPath = Path.Combine(cfgDir, WinStateIncludeFileName);
                    if (File.Exists(incPath))
                    {
                        try { File.WriteAllText(incPath, "# Cleared by WAOM Stock Audio Restore" + Environment.NewLine, new UTF8Encoding(false)); } catch { }
                    }
                }

                try
                {
                    var state = LoadState();
                    var (activeSpks, _, _) = EnumerateActiveEndpoints(ensureVirtualMicBrandedAndUnmuted: false);
                    var optOutGuids = new HashSet<string>(state.SafeExplicitlyUnhookedGuids, StringComparer.OrdinalIgnoreCase);
                    foreach (var s in activeSpks)
                    {
                        if (!string.IsNullOrWhiteSpace(s.EndpointGuid))
                        {
                            optOutGuids.Add(s.EndpointGuid);
                        }
                    }

                    var resetSpeakers = state.SpeakerProfiles.Select(s => s with { IsEnabled = false }).ToList();
                    var resetMics = state.MicProfiles.Select(m => m with { UseSystemWideMicApo = false }).ToList();
                    SaveState(state with
                    {
                        SpeakerProfiles = resetSpeakers,
                        MicProfiles = resetMics,
                        ExplicitlyUnhookedEndpointGuids = optOutGuids.Count > 0 ? optOutGuids.ToList() : null
                    });
                }
                catch { }

                LiveTerminalBus.Command("Restart-Service Audiosrv -Force (restoring clean factory headset/speaker audio)");
                RestartWindowsAudioService();
                RestoreDefaultEndpoints(savedDefaults);

                var okMsg = repaired > 0
                    ? $"Restored clean factory driver audio on {repaired} device(s) and restarted Windows Audio."
                    : "Verified stock audio driver settings and restarted Windows Audio cleanly.";
                LiveTerminalBus.Success(okMsg);
                return (repaired, okMsg);
            }

            return ApplyStartupAudioProfilesOnBoot(preHookAllActiveSpeakers: true);
        }
        catch (Exception ex)
        {
            var err = $"Audio engine check note: {ex.Message}";
            LiveTerminalBus.Warn(err);
            return (repaired, err);
        }
    }

    /// <summary>
    /// Applies per-device <c>IsStartupDefault</c> Speaker &amp; Microphone presets into <paramref name="state"/>.
    /// Pure in-memory transformation (safe for deterministic unit tests and offline/wireless endpoints).
    /// </summary>
    public static (SavedAudioCustomizerState UpdatedState, int AppliedSpeakerDefaults, int AppliedMicDefaults) ApplyStartupDefaultsToState(
        SavedAudioCustomizerState state,
        IReadOnlyList<AudioEndpointInfo> activeSpeakers,
        IReadOnlyList<AudioEndpointInfo> activeMics)
    {
        var normalized = state.Normalize();
        var speakerProfiles = normalized.SpeakerProfiles.ToList();
        var micProfiles = normalized.MicProfiles.ToList();
        var unhookedSet = new HashSet<string>(normalized.SafeExplicitlyUnhookedGuids, StringComparer.OrdinalIgnoreCase);

        int appliedSpeakers = 0;
        int appliedMics = 0;

        foreach (var preset in normalized.SafeSpeakerPresets.Where(p => p.IsStartupDefault))
        {
            var matchingActive = activeSpeakers
                .Where(s => preset.BelongsToDevice(s.EndpointGuid, s.FriendlyName))
                .ToList();

            if (matchingActive.Count > 0)
            {
                foreach (var spk in matchingActive)
                {
                    speakerProfiles.RemoveAll(p =>
                        p.MatchesEndpointGuid(spk.EndpointGuid) ||
                        (string.IsNullOrWhiteSpace(p.EndpointGuid) && p.MatchesDeviceNameFallback(spk.FriendlyName)));

                    speakerProfiles.Add(new SpeakerEqProfile(
                        EndpointGuid: spk.EndpointGuid,
                        DeviceName: spk.FriendlyName,
                        IsEnabled: true,
                        PresetName: preset.PresetName,
                        PreampDb: preset.PreampDb,
                        BassBoostDb: preset.BassBoostDb,
                        ClarityDb: preset.ClarityDb,
                        Bands10Db: (double[])preset.Bands10Db.Clone()));

                    unhookedSet.Remove(spk.EndpointGuid);
                    appliedSpeakers++;
                }
            }
            else if (!string.IsNullOrWhiteSpace(preset.EndpointGuid))
            {
                speakerProfiles.RemoveAll(p => p.MatchesEndpointGuid(preset.EndpointGuid));
                speakerProfiles.Add(new SpeakerEqProfile(
                    EndpointGuid: preset.EndpointGuid,
                    DeviceName: preset.DeviceName,
                    IsEnabled: true,
                    PresetName: preset.PresetName,
                    PreampDb: preset.PreampDb,
                    BassBoostDb: preset.BassBoostDb,
                    ClarityDb: preset.ClarityDb,
                    Bands10Db: (double[])preset.Bands10Db.Clone()));

                unhookedSet.Remove(preset.EndpointGuid);
                appliedSpeakers++;
            }
        }

        foreach (var preset in normalized.SafeMicPresets.Where(p => p.IsStartupDefault))
        {
            var matchingActive = activeMics
                .Where(m => preset.BelongsToDevice(m.EndpointGuid, m.FriendlyName))
                .ToList();

            if (matchingActive.Count > 0)
            {
                foreach (var mic in matchingActive)
                {
                    micProfiles.RemoveAll(p =>
                        p.MatchesEndpointGuid(mic.EndpointGuid) ||
                        (string.IsNullOrWhiteSpace(p.EndpointGuid) && p.MatchesDeviceNameFallback(mic.FriendlyName)));

                    micProfiles.Add(CreateMicProfileFromSavedPreset(preset, mic.EndpointGuid, mic.FriendlyName));
                    if (preset.UseSystemWideMicApo)
                    {
                        unhookedSet.Remove(mic.EndpointGuid);
                    }
                    appliedMics++;
                }
            }
            else if (!string.IsNullOrWhiteSpace(preset.EndpointGuid))
            {
                micProfiles.RemoveAll(p => p.MatchesEndpointGuid(preset.EndpointGuid));
                micProfiles.Add(CreateMicProfileFromSavedPreset(preset, preset.EndpointGuid, preset.DeviceName));
                if (preset.UseSystemWideMicApo)
                {
                    unhookedSet.Remove(preset.EndpointGuid);
                }
                appliedMics++;
            }
        }

        var updated = normalized with
        {
            SpeakerProfiles = speakerProfiles,
            MicProfiles = micProfiles,
            ExplicitlyUnhookedEndpointGuids = unhookedSet.Count > 0 ? unhookedSet.ToList() : null
        };

        return (updated, appliedSpeakers, appliedMics);
    }

    private static MicTuningProfile CreateMicProfileFromSavedPreset(
        SavedMicDevicePreset preset,
        string endpointGuid,
        string deviceName) => new(
        EndpointGuid: endpointGuid,
        DeviceName: deviceName,
        IsEnabled: true,
        StudioPresetName: string.IsNullOrWhiteSpace(preset.StudioPresetName) ? "Custom Studio" : preset.StudioPresetName,
        MicGainDb: preset.MicGainDb,
        HighPassRumbleCut: preset.HighPassRumbleCut,
        WarmthDb: preset.WarmthDb,
        DeMudDb: preset.DeMudDb,
        PresenceDb: preset.PresenceDb,
        AirDb: preset.AirDb,
        VoiceEffect: preset.VoiceEffect,
        PitchSemitones: preset.PitchSemitones,
        RobotRingModPercent: preset.RobotRingModPercent,
        AlienVibratoPercent: preset.AlienVibratoPercent,
        RadioCrushPercent: preset.RadioCrushPercent,
        CaveEchoPercent: preset.CaveEchoPercent,
        AutoTuneSnapPercent: preset.AutoTuneSnapPercent,
        UseAiVoiceChanger: preset.UseAiVoiceChanger,
        SelectedAiVoiceId: string.IsNullOrWhiteSpace(preset.SelectedAiVoiceId) ? "lana" : preset.SelectedAiVoiceId,
        AiPitchShiftSemitones: preset.AiPitchShiftSemitones,
        AiNoiseGateDb: preset.AiNoiseGateDb,
        AiComputePreference: preset.AiComputePreference,
        AiStreamingMethod: preset.AiStreamingMethod,
        UseSystemWideMicApo: preset.UseSystemWideMicApo,
        SavedDevicePresetName: preset.PresetName);

    /// <summary>
    /// Windows Boot &amp; App Startup Audio Initialization:
    /// 1. Heals any broken/unchained APO endpoints.
    /// 2. Applies any saved per-device <c>IsStartupDefault</c> Speaker &amp; Microphone presets immediately.
    /// 3. Pre-hooks connected physical Speakers/Headphones once at startup (bit-transparent 0.0 dB pass-through when disabled)
    ///    so enabling or modifying EQ later while watching Firefox/YouTube NEVER restarts <c>Audiosrv</c> or interrupts browser audio.
    /// </summary>
    public static (int UpdatedCount, string Message) ApplyStartupAudioProfilesOnBoot(bool preHookAllActiveSpeakers = true)
    {
        RestoreStaleDefaultMicFromDiskIfNeeded();

        int repaired = 0;
        var repairedGuids = new List<string>();

        try
        {
            lock (_apoInstallLock)
            {
                var oldVst = Path.Combine(LegacyEqualizerApoVstDir, "wsm_voicefx.dll");
                if (File.Exists(oldVst))
                {
                    try { File.Delete(oldVst); } catch { }
                }

                EnableTakeOwnershipPrivilegesInternal();

                var (engineOk, regChanged, _, _) = EnsureBuiltInApoEngineReady(forceReverify: true);

                foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                {
                    var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
                    var flowRoot = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}";
                    using var rootKey = Registry.LocalMachine.OpenSubKey(flowRoot, writable: false);
                    if (rootKey is null) continue;

                    foreach (var guid in rootKey.GetSubKeyNames())
                    {
                        if (!CheckEndpointHasAnyApoClsidInFx(flow, guid)) continue;

                        using var childKey = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{guid}", writable: false);
                        if (childKey is not null) continue;

                        if (TryRestoreSingleMirroredChildApo(guid))
                        {
                            continue;
                        }

                        if (UninstallNativeApoFromEndpointCore(flow, guid))
                        {
                            repaired++;
                            repairedGuids.Add(guid);
                        }
                    }
                }

                var loadedState = LoadState();
                var (activeSpeakers, activeMics, _) = EnumerateActiveEndpoints(ensureVirtualMicBrandedAndUnmuted: false);
                var (savedState, appliedSpeakerDefaults, appliedMicDefaults) =
                    ApplyStartupDefaultsToState(loadedState, activeSpeakers, activeMics);

                var unhookedOptOuts = new HashSet<string>(savedState.SafeExplicitlyUnhookedGuids, StringComparer.OrdinalIgnoreCase);
                bool stateChanged = appliedSpeakerDefaults > 0 || appliedMicDefaults > 0;
                int newlyHooked = 0;

                foreach (var spk in activeSpeakers)
                {
                    var prof = FindBestMatchingSpeakerProfile(savedState.SpeakerProfiles, spk);
                    if (prof is { IsEnabled: true } &&
                        !prof.EndpointGuid.Equals(spk.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        var nextSpeakers = savedState.SpeakerProfiles
                            .Where(p => !p.EndpointGuid.Equals(spk.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        nextSpeakers.Add(prof with { EndpointGuid = spk.EndpointGuid, DeviceName = spk.FriendlyName });
                        savedState = savedState with { SpeakerProfiles = nextSpeakers };
                        stateChanged = true;
                    }

                    bool isEnabled = prof is { IsEnabled: true };
                    bool shouldHook = engineOk && (isEnabled || (preHookAllActiveSpeakers && !unhookedOptOuts.Contains(spk.EndpointGuid)));
                    if (shouldHook && !spk.IsApoHooked && InstallNativeApoOnEndpointCore(DataFlow.Render, spk.EndpointGuid))
                    {
                        newlyHooked++;
                    }
                }

                foreach (var mic in activeMics)
                {
                    var prof = FindBestMatchingMicProfile(savedState.MicProfiles, mic);
                    if (prof is not { UseSystemWideMicApo: true }) continue;

                    if (!prof.EndpointGuid.Equals(mic.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        var nextMics = savedState.MicProfiles
                            .Where(p => !p.EndpointGuid.Equals(mic.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        nextMics.Add(prof with { EndpointGuid = mic.EndpointGuid, DeviceName = mic.FriendlyName });
                        savedState = savedState with { MicProfiles = nextMics };
                        stateChanged = true;
                    }

                    if (engineOk && !mic.IsApoHooked && InstallNativeApoOnEndpointCore(DataFlow.Capture, mic.EndpointGuid))
                    {
                        newlyHooked++;
                    }
                }

                if (stateChanged)
                {
                    SaveState(savedState);
                }

                ApplyLiveApoConfig(savedState);

                if (repaired > 0 || newlyHooked > 0 || regChanged)
                {
                    var defaultsSnap = CaptureCurrentDefaultEndpoints();
                    RestartWindowsAudioService();
                    RestoreDefaultEndpoints(defaultsSnap);
                }

                if (appliedSpeakerDefaults > 0 || appliedMicDefaults > 0)
                {
                    var bootMsg = $"Applied Windows Startup Default audio profile(s) ({appliedSpeakerDefaults} speaker, {appliedMicDefaults} mic).";
                    LiveTerminalBus.Success(bootMsg);
                    return (appliedSpeakerDefaults + appliedMicDefaults + newlyHooked, bootMsg);
                }

                if (newlyHooked > 0)
                {
                    var hookMsg = $"Pre-activated WAOM Built-In EQ Engine on {newlyHooked} audio device(s) for zero-interruption live EQ.";
                    LiveTerminalBus.Success(hookMsg);
                    return (repaired + newlyHooked, hookMsg);
                }

                if (repaired > 0)
                {
                    var healMsg = $"Healed {repaired} unchained audio endpoint(s) ({string.Join(", ", repairedGuids)}).";
                    LiveTerminalBus.Success(healMsg);
                    return (repaired, healMsg);
                }

                return (0, "All audio endpoints and WAOM Built-In EQ Engine are healthy.");
            }
        }
        catch (Exception ex)
        {
            var err = $"Startup audio initialization note: {ex.Message}";
            LiveTerminalBus.Warn(err);
            return (repaired, err);
        }
    }

    public static SpeakerEqProfile? FindBestMatchingSpeakerProfile(
        IReadOnlyList<SpeakerEqProfile> profiles,
        AudioEndpointInfo speaker)
    {
        var exact = profiles.LastOrDefault(p => p.MatchesEndpointGuid(speaker.EndpointGuid));
        if (exact is not null) return exact;

        return profiles.LastOrDefault(p => p.IsEnabled && p.MatchesDeviceNameFallback(speaker.FriendlyName))
               ?? profiles.LastOrDefault(p => p.MatchesDeviceNameFallback(speaker.FriendlyName));
    }

    public static MicTuningProfile? FindBestMatchingMicProfile(
        IReadOnlyList<MicTuningProfile> profiles,
        AudioEndpointInfo mic)
    {
        var exact = profiles.LastOrDefault(p => p.MatchesEndpointGuid(mic.EndpointGuid));
        if (exact is not null) return exact;

        return profiles.LastOrDefault(p => p.UseSystemWideMicApo && p.MatchesDeviceNameFallback(mic.FriendlyName))
               ?? profiles.LastOrDefault(p => p.MatchesDeviceNameFallback(mic.FriendlyName));
    }

    /// <summary>
    /// Enables WAOM's 100% built-in native APO hook on a single Speaker or Microphone endpoint
    /// (preserving vendor Child APOs and typed factory FxProperties backups — zero external apps required).
    /// </summary>
    public static Task<(bool Ok, string Message)> EnableNativeApoOnEndpointAsync(
        AudioEndpointInfo endpoint,
        SavedAudioCustomizerState currentState,
        CancellationToken ct = default) =>
        ApplyNativeApoHookChangesAsync([endpoint], [], currentState, ct);

    /// <summary>
    /// Applies batch native APO hook installations and unhooks across any combination of Speakers &amp; Microphones,
    /// restarting Windows Audio at most ONCE when registry hooks actually change.
    /// </summary>
    public static async Task<(bool Ok, string Message)> ApplyNativeApoHookChangesAsync(
        IReadOnlyCollection<AudioEndpointInfo> endpointsToHook,
        IReadOnlyCollection<AudioEndpointInfo> endpointsToUnhook,
        SavedAudioCustomizerState currentState,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            lock (_apoInstallLock)
            {
                ct.ThrowIfCancellationRequested();

                var (engineOk, regChanged, _, engineMsg) = EnsureBuiltInApoEngineReady();
                if (!engineOk && endpointsToHook.Count > 0)
                {
                    return (false, engineMsg);
                }

                EnableTakeOwnershipPrivilegesInternal();
                ApplyLiveApoConfig(currentState);

                int hookedCount = 0;
                int unhookedCount = 0;
                var hookedNames = new List<string>();
                var unhookedNames = new List<string>();

                foreach (var ep in endpointsToHook)
                {
                    var flow = ep.Flow == AudioDeviceFlowKind.OutputSpeaker ? DataFlow.Render : DataFlow.Capture;
                    if (CheckEndpointProperlyHookedByEqualizerApo(flow, ep.EndpointGuid) &&
                        !IsEndpointEnhancementsDisabled(flow, ep.EndpointGuid))
                    {
                        continue;
                    }

                    if (InstallNativeApoOnEndpointCore(flow, ep.EndpointGuid))
                    {
                        hookedCount++;
                        hookedNames.Add(ep.FriendlyName);
                    }
                }

                foreach (var ep in endpointsToUnhook)
                {
                    var flow = ep.Flow == AudioDeviceFlowKind.OutputSpeaker ? DataFlow.Render : DataFlow.Capture;
                    bool hasApo = CheckEndpointHasAnyApoClsidInFx(flow, ep.EndpointGuid);
                    using var childKey = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{ep.EndpointGuid}", writable: false);
                    if (!hasApo && childKey is null)
                    {
                        continue;
                    }

                    if (UninstallNativeApoFromEndpointCore(flow, ep.EndpointGuid))
                    {
                        unhookedCount++;
                        unhookedNames.Add(ep.FriendlyName);
                    }
                }

                ApplyLiveApoConfig(currentState);

                if (hookedCount > 0 || unhookedCount > 0 || regChanged)
                {
                    var savedDefaults = CaptureCurrentDefaultEndpoints();
                    LiveTerminalBus.Command("Restart-Service Audiosrv (activating WAOM Built-In Native EQ Engine)");
                    RestartWindowsAudioService();
                    RestoreDefaultEndpoints(savedDefaults);
                }

                if (hookedCount > 0 && unhookedCount == 0)
                {
                    var msg = hookedCount == 1
                        ? $"Activated WAOM Built-In EQ Engine on '{hookedNames[0]}' — all EQ changes now apply live in <15 ms!"
                        : $"Activated WAOM Built-In EQ Engine on {hookedCount} devices ({string.Join(", ", hookedNames)}).";
                    LiveTerminalBus.Success(msg);
                    return (true, msg);
                }

                if (unhookedCount > 0 && hookedCount == 0)
                {
                    var msg = unhookedCount == 1
                        ? $"Restored stock driver pipeline on '{unhookedNames[0]}'."
                        : $"Restored stock driver pipeline on {unhookedCount} devices.";
                    LiveTerminalBus.Success(msg);
                    return (true, msg);
                }

                if (hookedCount > 0 && unhookedCount > 0)
                {
                    var msg = $"Updated WAOM Built-In EQ hooks ({hookedCount} enabled, {unhookedCount} restored to stock).";
                    LiveTerminalBus.Success(msg);
                    return (true, msg);
                }

                return (true, "WAOM Built-In EQ Engine is already active on the selected device(s).");
            }
        }, ct).ConfigureAwait(false);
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

    public static (List<AudioEndpointInfo> Speakers, List<AudioEndpointInfo> Microphones, VirtualLoopbackPair? VirtualMicPair) EnumerateActiveEndpoints(
        bool ensureVirtualMicBrandedAndUnmuted = true)
    {
        var speakers = new List<AudioEndpointInfo>();
        var mics = new List<AudioEndpointInfo>();
        var virtPair = VirtualMicProvisioningService.FindInstalledVirtualMicPair(ensureBrandedAndUnmuted: ensureVirtualMicBrandedAndUnmuted);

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
                    if (VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Render, guid, dev.FriendlyName))
                    {
                        continue;
                    }

                    var hooked = CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Render, guid) &&
                                 !IsEndpointEnhancementsDisabled(DataFlow.Render, guid);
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
                    if (VirtualMicProvisioningService.IsTrueLoopbackEndpoint(DataFlow.Capture, guid, dev.FriendlyName))
                    {
                        continue;
                    }

                    var hooked = CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Capture, guid) &&
                                 !IsEndpointEnhancementsDisabled(DataFlow.Capture, guid);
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
            // Also verify the registered APO COM DLL actually exists on disk
            var preDll = ReadRegisteredInprocServerDll(ApoPreMixClsid);
            if (string.IsNullOrWhiteSpace(preDll) || !File.Exists(preDll))
            {
                return false;
            }

            using var childKey = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{endpointGuid}", writable: false);
            if (childKey is null) return false;

            return CheckEndpointHasAnyApoClsidInFx(flow, endpointGuid);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string Message) ApplyLiveApoConfig(SavedAudioCustomizerState state)
    {
        try
        {
            var normalized = state.Normalize();
            bool hasAnyActiveEq =
                normalized.SpeakerProfiles.Any(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.EndpointGuid)) ||
                normalized.MicProfiles.Any(m => m.UseSystemWideMicApo && !string.IsNullOrWhiteSpace(m.EndpointGuid));

            if (hasAnyActiveEq)
            {
                EnsureBuiltInApoEngineReady();
            }

            IReadOnlyList<string> configDirs = _cachedConfigDirs;
            if (configDirs.Count == 0)
            {
                var found = GetActiveApoConfigDirectories();
                if (found.Count == 0)
                {
                    var (ok, _, _, msg) = EnsureBuiltInApoEngineReady();
                    if (!ok) return (false, msg);
                    found = GetActiveApoConfigDirectories();
                }
                _cachedConfigDirs = found.ToArray();
                configDirs = _cachedConfigDirs;
            }

            var configContent = BuildEqualizerApoConfigText(normalized);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            int writtenCount = 0;

            foreach (var cfgDir in configDirs)
            {
                try
                {
                    var mainCfg = Path.Combine(cfgDir, "config.txt");
                    if (!_engineVerifiedThisSession || !File.Exists(mainCfg))
                    {
                        Directory.CreateDirectory(cfgDir);
                        EnsureCleanWaomMainConfig(mainCfg);
                    }
                    File.WriteAllText(Path.Combine(cfgDir, WinStateIncludeFileName), configContent, utf8NoBom);
                    writtenCount++;
                }
                catch { }
            }

            return writtenCount > 0
                ? (true, "Live EQ updated (<15 ms).")
                : (false, "Could not write live EQ configuration (check Administrator permissions).");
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
        sb.AppendLine("# Auto-generated by WAOM Self-Contained Audio Engine — pure GraphicEQ & Biquad Filters");
        sb.AppendLine();

        // 1. Per-Device Speaker & Headphone 10-Band Equalizer Profiles
        foreach (var spk in (state.SpeakerProfiles ?? []).Where(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.EndpointGuid)))
        {
            sb.AppendLine($"# Speaker: {spk.DeviceName} ({spk.PresetName})");
            sb.AppendLine($"Device: {spk.EndpointGuid}");

            // Automatic anti-clipping preamp headroom guard: when EQ / Bass / Clarity push positive gain
            // above 0 dBFS without manual preamp attenuation, apply compensating negative preamp cleanly.
            var maxBandBoost = spk.Bands10Db is { Length: 10 } ? spk.Bands10Db.Max() : 0.0;
            var totalPositiveBoost = Math.Max(0.0, maxBandBoost)
                                     + Math.Max(0.0, spk.BassBoostDb) * 0.5
                                     + Math.Max(0.0, spk.ClarityDb) * 0.5;
            var effectivePreampDb = ComputeAntiClippingPreampDb(spk.PreampDb, totalPositiveBoost);

            if (Math.Abs(effectivePreampDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Preamp: {Math.Clamp(effectivePreampDb, -15, 12):0.0} dB"));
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

        // 2. Optional Always-On System-Wide Studio Microphone EQ Profiles (pure Biquad filters, zero VST)
        foreach (var mic in (state.MicProfiles ?? []).Where(m => m.UseSystemWideMicApo && !string.IsNullOrWhiteSpace(m.EndpointGuid)))
        {
            sb.AppendLine($"# Microphone Studio EQ: {mic.DeviceName} ({mic.StudioPresetName})");
            sb.AppendLine($"Device: {mic.EndpointGuid}");

            if (Math.Abs(mic.MicGainDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Preamp: {Math.Clamp(mic.MicGainDb, -18, 20):0.0} dB"));
            }

            if (mic.HighPassRumbleCut)
            {
                sb.AppendLine("Filter: ON HPQ Fc 80 Hz Q 0.71");
            }

            if (Math.Abs(mic.WarmthDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 155 Hz Gain {Math.Clamp(mic.WarmthDb, -12, 12):0.0} dB Q 0.85"));
            }

            if (Math.Abs(mic.DeMudDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 330 Hz Gain {Math.Clamp(mic.DeMudDb, -12, 12):0.0} dB Q 1.20"));
            }

            if (Math.Abs(mic.PresenceDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON PK Fc 3200 Hz Gain {Math.Clamp(mic.PresenceDb, -12, 12):0.0} dB Q 0.90"));
            }

            if (Math.Abs(mic.AirDb) > 0.04)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Filter: ON HSC Fc 7500 Hz Gain {Math.Clamp(mic.AirDb, -12, 12):0.0} dB Q 0.71"));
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

    /// <summary>
    /// Prevents double-applying Gain / Rumble Cut / Studio EQ when Always-On System-Wide Mic APO EQ
    /// is already actively processing the physical capture stream inside audiodg.exe.
    /// </summary>
    private static MicTuningProfile StripHardwareAppliedMicEqIfHooked(MicTuningProfile profile, string? micMmDeviceId)
    {
        if (!profile.UseSystemWideMicApo || string.IsNullOrWhiteSpace(micMmDeviceId))
        {
            return profile;
        }

        var guid = ExtractEndpointGuid(micMmDeviceId);
        if (!CheckEndpointProperlyHookedByEqualizerApo(DataFlow.Capture, guid) ||
            IsEndpointEnhancementsDisabled(DataFlow.Capture, guid))
        {
            return profile;
        }

        return profile with
        {
            MicGainDb = 0.0,
            HighPassRumbleCut = false,
            WarmthDb = 0.0,
            DeMudDb = 0.0,
            PresenceDb = 0.0,
            AirDb = 0.0
        };
    }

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

            var effectiveProfile = StripHardwareAppliedMicEqIfHooked(profile, _lastActiveMicDeviceId);
            _neuralEngine?.UpdateFromProfile(effectiveProfile);
            _monitorDsp?.UpdateFromProfile(effectiveProfile);
            _discordDsp?.UpdateFromProfile(effectiveProfile);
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

            var effectiveProfile = StripHardwareAppliedMicEqIfHooked(profile, micMmDeviceId);

            AiVoiceModelInfo? aiModelInfo = null;
            string contentVecPath = string.Empty;
            string? swiftPitchPath = null;
            bool useAiPipeline = effectiveProfile.UseAiVoiceChanger &&
                                 !string.IsNullOrWhiteSpace(effectiveProfile.SelectedAiVoiceId) &&
                                 _aiCatalog.TryResolveReadyModelPaths(
                                     effectiveProfile.SelectedAiVoiceId,
                                     out aiModelInfo,
                                     out contentVecPath,
                                     out swiftPitchPath,
                                     out _);

            bool canReuseWarmPipeline =
                useAiPipeline &&
                aiModelInfo is not null &&
                _neuralEngine is not null &&
                _neuralEngine.VoiceId.Equals(aiModelInfo.Id, StringComparison.OrdinalIgnoreCase) &&
                _neuralEngine.ComputePreference == effectiveProfile.AiComputePreference;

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
                    ? effectiveProfile.AiStreamingMethod switch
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
                        LiveTerminalBus.Info($"Switching RVC AI Voice '{aiModelInfo.DisplayName}' to {FormatStreamingMethodLabel(effectiveProfile.AiStreamingMethod)}...");
                        reusablePipeline.ConfigureStreamingMethod(effectiveProfile.AiStreamingMethod, runWarmup: true);
                        pipeline = reusablePipeline;
                        reusablePipeline = null;
                    }
                    else
                    {
                        LiveTerminalBus.Info($"Initializing RVC AI Voice '{aiModelInfo.DisplayName}' ({FormatStreamingMethodLabel(effectiveProfile.AiStreamingMethod)}, warming up ONNX shaders)...");
                        pipeline = RvcOnnxPipeline.Load(
                            contentVecPath,
                            aiModelInfo.LocalFilePath,
                            swiftPitchPath,
                            effectiveProfile.AiComputePreference,
                            effectiveProfile.AiStreamingMethod);
                    }

                    try
                    {
                        _neuralEngine = new NeuralVoiceStreamEngine(
                            aiModelInfo.Id,
                            effectiveProfile.AiComputePreference,
                            pipeline,
                            captureFmt,
                            effectiveProfile,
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
                    string methodTag = FormatStreamingMethodLabel(effectiveProfile.AiStreamingMethod);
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
                        _monitorDsp.UpdateFromProfile(effectiveProfile);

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
                    _discordDsp.UpdateFromProfile(effectiveProfile);

                    var virtMixFmt = virtOut.AudioClient.MixFormat;
                    var virtWaveOut = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(_discordDsp, virtMixFmt);

                    _discordVirtualOut = new WasapiOut(virtOut, AudioClientShareMode.Shared, true, 24);
                    _discordVirtualOut.Init(virtWaveOut);
                    _discordVirtualOut.Play();
                    IsDiscordStreamActive = true;

                    if (autoSwitchDefaultMicForDiscord)
                    {
                        _activeRealDefaultMicToRestore = micMmDeviceId;
                        _savedPerRoleDefaultMics = CaptureCurrentDefaultEndpoints();
                        try
                        {
                            var st = LoadState();
                            SaveState(st with { SavedRealDefaultMicId = micMmDeviceId });
                        }
                        catch { }

                        AudioPolicyConfig.SetDefaultEndpointAllRoles(discordVirtualPair.CaptureVirtualMicEndpoint.MmDeviceId);
                    }
                }

                var captureInstance = _micCapture;
                _micCapture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        _monitorRawBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        _discordRawBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                };

                _micCapture.RecordingStopped += (_, e) =>
                {
                    // Detect unexpected USB/Bluetooth headset unplug or audio engine fault while live
                    if (e.Exception is not null || (ReferenceEquals(_micCapture, captureInstance) && (IsDiscordStreamActive || IsMicMonitoring)))
                    {
                        _ = Task.Run(() =>
                        {
                            lock (_voiceEngineLock)
                            {
                                if (!ReferenceEquals(_micCapture, captureInstance))
                                {
                                    return;
                                }

                                var reason = e.Exception?.Message ?? "Microphone disconnected or stopped unexpectedly";
                                LiveTerminalBus.Warn($"Live Voice stream interrupted ({reason}) — restoring Windows default microphones safely.");
                                StopLiveVoiceEngineInternal();
                            }
                        });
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

        if (_savedPerRoleDefaultMics is not null || !string.IsNullOrWhiteSpace(_activeRealDefaultMicToRestore))
        {
            var perRoleSnap = _savedPerRoleDefaultMics;
            var fallbackId = _activeRealDefaultMicToRestore;
            _savedPerRoleDefaultMics = null;
            _activeRealDefaultMicToRestore = null;

            if (perRoleSnap is not null &&
                (!string.IsNullOrWhiteSpace(perRoleSnap.CaptureConsole) ||
                 !string.IsNullOrWhiteSpace(perRoleSnap.CaptureMultimedia) ||
                 !string.IsNullOrWhiteSpace(perRoleSnap.CaptureComms)))
            {
                AudioPolicyConfig.SetDefaultEndpointForRole(perRoleSnap.CaptureConsole, AudioPolicyConfig.ERole.eConsole);
                AudioPolicyConfig.SetDefaultEndpointForRole(perRoleSnap.CaptureMultimedia, AudioPolicyConfig.ERole.eMultimedia);
                AudioPolicyConfig.SetDefaultEndpointForRole(perRoleSnap.CaptureComms, AudioPolicyConfig.ERole.eCommunications);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackId))
            {
                AudioPolicyConfig.SetDefaultEndpointAllRoles(fallbackId);
            }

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

    // ── Native APO Registry & Endpoint Chaining Internals ─────────────────────────────────

    private sealed record TypedRegistryBackupEntry(
        RegistryValueKind Kind,
        string? StringValue = null,
        string[]? MultiStringValue = null,
        int? DWordValue = null,
        long? QWordValue = null,
        string? Base64BinaryValue = null);

    private static bool CheckEndpointHasAnyApoClsidInFx(DataFlow flow, string endpointGuid)
    {
        var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
        var subPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}\{endpointGuid}\FxProperties";

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subPath, writable: false);
            if (key is null) return false;

            foreach (var valName in key.GetValueNames())
            {
                var val = key.GetValue(valName);
                if (val is string s && IsApoClsid(s))
                {
                    return true;
                }
                if (val is string[] arr && arr.Any(IsApoClsid))
                {
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static bool IsEndpointEnhancementsDisabled(DataFlow flow, string endpointGuid)
    {
        var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
        var subPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}\{endpointGuid}\FxProperties";

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subPath, writable: false);
            if (key is null) return false;

            if (key.GetValue(PKeyDisableSysFx) is int d5 && d5 != 0) return true;
            if (key.GetValue(PKeyDisableSysFxLegacy) is int d3 && d3 != 0) return true;
        }
        catch { }

        return false;
    }

    private static bool IsApoClsid(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.Equals(ApoPreMixClsid, StringComparison.OrdinalIgnoreCase) ||
         value.Equals(ApoPostMixClsid, StringComparison.OrdinalIgnoreCase));

    private static bool InstallNativeApoOnEndpointCore(DataFlow flow, string endpointGuid)
    {
        if (string.IsNullOrWhiteSpace(endpointGuid)) return false;

        var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
        var endpointKeyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}\{endpointGuid}";
        var fxSubPath = $@"{endpointKeyPath}\FxProperties";

        try
        {
            using (var epCheck = Registry.LocalMachine.OpenSubKey(endpointKeyPath, writable: false))
            {
                if (epCheck is null) return false;
            }

            GrantAdministratorsFullControlOnRegistryKeyInternal(endpointKeyPath);
            GrantAdministratorsFullControlOnRegistryKeyInternal(fxSubPath);

            using var fxKey = Registry.LocalMachine.OpenSubKey(fxSubPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.FullControl)
                              ?? Registry.LocalMachine.CreateSubKey(fxSubPath, writable: true);
            if (fxKey is null) return false;

            // 1. Snapshot complete typed factory FxProperties if not already hooked
            bool currentlyHasApo = CheckEndpointHasAnyApoClsidInFx(flow, endpointGuid);
            if (!currentlyHasApo)
            {
                SaveTypedFxPropertiesBackup(endpointGuid, fxKey);
            }

            using var existingChild = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{endpointGuid}", writable: false)
                                      ?? Registry.LocalMachine.OpenSubKey($@"{WaomChildBackupRegRoot}\{endpointGuid}", writable: false);

            string orig1 = ReadOriginalClsidOrSentinel(fxKey, existingChild, PKeyLfx);
            string orig2 = ReadOriginalClsidOrSentinel(fxKey, existingChild, PKeyGfx);
            string orig5 = ReadOriginalClsidOrSentinel(fxKey, existingChild, PKeySfx);
            string orig6 = ReadOriginalClsidOrSentinel(fxKey, existingChild, PKeyMfx);
            string orig7 = ReadOriginalClsidOrSentinel(fxKey, existingChild, PKeyEfx);

            string? comp13First = ReadFirstNonApoCompositeClsid(fxKey, PKeyCompositeSfx);
            string? comp15First = ReadFirstNonApoCompositeClsid(fxKey, PKeyCompositeEfx);

            string preMixChild = orig5 != MissingChildSentinel
                ? orig5
                : (!string.IsNullOrWhiteSpace(comp13First)
                    ? comp13First!
                    : (orig1 != MissingChildSentinel ? orig1 : string.Empty));

            string postMixChild = string.Empty;
            if (flow == DataFlow.Render)
            {
                postMixChild = orig7 != MissingChildSentinel
                    ? orig7
                    : (!string.IsNullOrWhiteSpace(comp15First) ? comp15First! : string.Empty);
            }

            // 2. Write Child APOs v2 key BEFORE modifying FxProperties (and mirror to WAOM backup key)
            WriteChildApoSubKey($@"{EqualizerApoChildRegRoot}\{endpointGuid}", orig1, orig2, orig5, orig6, orig7, preMixChild, postMixChild);
            WriteChildApoSubKey($@"{WaomChildBackupRegRoot}\{endpointGuid}", orig1, orig2, orig5, orig6, orig7, preMixChild, postMixChild);

            // 3. Configure Windows 10/11 SFX/EFX hook in FxProperties while preserving MFX (,6) untouched
            try { fxKey.DeleteValue(PKeyLfx, throwOnMissingValue: false); } catch { }
            try { fxKey.DeleteValue(PKeyGfx, throwOnMissingValue: false); } catch { }
            try { fxKey.DeleteValue(PKeyCompositeSfx, throwOnMissingValue: false); } catch { }

            fxKey.SetValue(PKeySfx, ApoPreMixClsid, RegistryValueKind.String);
            fxKey.SetValue(PKeySfxModes, new[] { DefaultSignalProcessingMode }, RegistryValueKind.MultiString);

            if (flow == DataFlow.Render)
            {
                try { fxKey.DeleteValue(PKeyCompositeEfx, throwOnMissingValue: false); } catch { }
                fxKey.SetValue(PKeyEfx, ApoPostMixClsid, RegistryValueKind.String);
                fxKey.SetValue(PKeyEfxModes, new[] { DefaultSignalProcessingMode }, RegistryValueKind.MultiString);
            }

            // 4. Ensure Windows Audio Enhancements are enabled (0) on this endpoint
            if (fxKey.GetValue(PKeyDisableSysFx) is int d5 && d5 != 0)
            {
                fxKey.SetValue(PKeyDisableSysFx, 0, RegistryValueKind.DWord);
            }
            if (fxKey.GetValue(PKeyDisableSysFxLegacy) is int d3 && d3 != 0)
            {
                fxKey.SetValue(PKeyDisableSysFxLegacy, 0, RegistryValueKind.DWord);
            }

            return true;
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Native APO hook warning on {endpointGuid}: {ex.Message}");
            return false;
        }
    }

    private static bool UninstallNativeApoFromEndpointCore(DataFlow flow, string endpointGuid)
    {
        if (string.IsNullOrWhiteSpace(endpointGuid)) return false;

        var flowFolder = flow == DataFlow.Render ? "Render" : "Capture";
        var fxSubPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowFolder}\{endpointGuid}\FxProperties";

        try
        {
            GrantAdministratorsFullControlOnRegistryKeyInternal(fxSubPath);
            using var fxWrite = Registry.LocalMachine.OpenSubKey(fxSubPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.FullControl);

            if (fxWrite is not null)
            {
                var typedBackupPath = GetTypedBackupFilePath(endpointGuid);
                bool restoredFromTyped = false;

                if (File.Exists(typedBackupPath))
                {
                    try
                    {
                        var dict = JsonSerializer.Deserialize<Dictionary<string, TypedRegistryBackupEntry>>(
                            File.ReadAllText(typedBackupPath, Encoding.UTF8),
                            BackupManifest.JsonOptions);

                        if (dict is { Count: > 0 })
                        {
                            foreach (var curName in fxWrite.GetValueNames().ToList())
                            {
                                if (!dict.ContainsKey(curName))
                                {
                                    try { fxWrite.DeleteValue(curName, throwOnMissingValue: false); } catch { }
                                }
                            }

                            foreach (var (name, entry) in dict)
                            {
                                RestoreTypedRegistryValue(fxWrite, name, entry);
                            }

                            restoredFromTyped = true;
                        }
                    }
                    catch { }
                }

                if (!restoredFromTyped)
                {
                    using var childKey = Registry.LocalMachine.OpenSubKey($@"{EqualizerApoChildRegRoot}\{endpointGuid}", writable: false)
                                         ?? Registry.LocalMachine.OpenSubKey($@"{WaomChildBackupRegRoot}\{endpointGuid}", writable: false);

                    if (childKey is not null)
                    {
                        RestorePropertyFromChildKey(fxWrite, childKey, PKeyLfx);
                        RestorePropertyFromChildKey(fxWrite, childKey, PKeyGfx);
                        RestorePropertyFromChildKey(fxWrite, childKey, PKeySfx);
                        RestorePropertyFromChildKey(fxWrite, childKey, PKeyMfx);

                        var saved7 = childKey.GetValue(PKeyEfx)?.ToString();
                        RestorePropertyFromChildKey(fxWrite, childKey, PKeyEfx);
                        if (string.IsNullOrWhiteSpace(saved7) || saved7 == MissingChildSentinel)
                        {
                            try { fxWrite.DeleteValue(PKeyEfxModes, throwOnMissingValue: false); } catch { }
                        }
                    }

                    // Guarantee no residual EqualizerAPO CLSID remains in FxProperties
                    foreach (var vn in fxWrite.GetValueNames().ToList())
                    {
                        if (fxWrite.GetValue(vn) is string sv && IsApoClsid(sv))
                        {
                            try { fxWrite.DeleteValue(vn, throwOnMissingValue: false); } catch { }
                        }
                    }
                }
            }

            try { Registry.LocalMachine.DeleteSubKeyTree($@"{EqualizerApoChildRegRoot}\{endpointGuid}", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{WaomChildBackupRegRoot}\{endpointGuid}", throwOnMissingSubKey: false); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Native APO restore warning on {endpointGuid}: {ex.Message}");
            return false;
        }
    }

    private static string GetTypedBackupFilePath(string endpointGuid)
    {
        var backupDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "apo_backups");
        return Path.Combine(backupDir, $"{endpointGuid.Trim('{', '}')}.typed.json");
    }

    private static void SaveTypedFxPropertiesBackup(string endpointGuid, RegistryKey fxKey)
    {
        try
        {
            var path = GetTypedBackupFilePath(endpointGuid);
            if (File.Exists(path)) return;

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var snapshot = new Dictionary<string, TypedRegistryBackupEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in fxKey.GetValueNames())
            {
                var kind = fxKey.GetValueKind(name);
                var val = fxKey.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (val is null) continue;

                snapshot[name] = kind switch
                {
                    RegistryValueKind.MultiString when val is string[] arr => new(kind, MultiStringValue: arr),
                    RegistryValueKind.Binary when val is byte[] bytes => new(kind, Base64BinaryValue: Convert.ToBase64String(bytes)),
                    RegistryValueKind.DWord when val is int dw => new(kind, DWordValue: dw),
                    RegistryValueKind.QWord when val is long qw => new(kind, QWordValue: qw),
                    _ => new(kind, StringValue: val.ToString())
                };
            }

            File.WriteAllText(path, JsonSerializer.Serialize(snapshot, BackupManifest.JsonOptions), Encoding.UTF8);
        }
        catch { }
    }

    private static void RestoreTypedRegistryValue(RegistryKey key, string name, TypedRegistryBackupEntry entry)
    {
        switch (entry.Kind)
        {
            case RegistryValueKind.MultiString when entry.MultiStringValue is not null:
                key.SetValue(name, entry.MultiStringValue, RegistryValueKind.MultiString);
                break;
            case RegistryValueKind.Binary when !string.IsNullOrEmpty(entry.Base64BinaryValue):
                key.SetValue(name, Convert.FromBase64String(entry.Base64BinaryValue), RegistryValueKind.Binary);
                break;
            case RegistryValueKind.DWord when entry.DWordValue.HasValue:
                key.SetValue(name, entry.DWordValue.Value, RegistryValueKind.DWord);
                break;
            case RegistryValueKind.QWord when entry.QWordValue.HasValue:
                key.SetValue(name, entry.QWordValue.Value, RegistryValueKind.QWord);
                break;
            case RegistryValueKind.ExpandString when entry.StringValue is not null:
                key.SetValue(name, entry.StringValue, RegistryValueKind.ExpandString);
                break;
            default:
                if (entry.StringValue is not null && !IsApoClsid(entry.StringValue))
                {
                    key.SetValue(name, entry.StringValue, RegistryValueKind.String);
                }
                break;
        }
    }

    private static string ReadOriginalClsidOrSentinel(RegistryKey fxKey, RegistryKey? existingChild, string propName)
    {
        var raw = fxKey.GetValue(propName)?.ToString();
        if (!string.IsNullOrWhiteSpace(raw) && !IsApoClsid(raw))
        {
            return raw.Trim();
        }

        if (existingChild?.GetValue(propName)?.ToString() is string saved &&
            !string.IsNullOrWhiteSpace(saved) &&
            !IsApoClsid(saved))
        {
            return saved.Trim();
        }

        return MissingChildSentinel;
    }

    private static string? ReadFirstNonApoCompositeClsid(RegistryKey fxKey, string compositePropName)
    {
        if (fxKey.GetValue(compositePropName) is not string[] arr) return null;
        foreach (var raw in arr)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cleaned = raw.Trim();
            if (cleaned.StartsWith("{{", StringComparison.Ordinal) && cleaned.EndsWith("}}", StringComparison.Ordinal))
            {
                cleaned = cleaned[1..^1];
            }
            if (!IsApoClsid(cleaned))
            {
                return cleaned;
            }
        }
        return null;
    }

    private static void WriteChildApoSubKey(
        string subKeyPath,
        string orig1,
        string orig2,
        string orig5,
        string orig6,
        string orig7,
        string preMixChild,
        string postMixChild)
    {
        using var child = Registry.LocalMachine.CreateSubKey(subKeyPath, writable: true);
        child.SetValue(PKeyLfx, orig1, RegistryValueKind.String);
        child.SetValue(PKeyGfx, orig2, RegistryValueKind.String);
        child.SetValue(PKeySfx, orig5, RegistryValueKind.String);
        child.SetValue(PKeyMfx, orig6, RegistryValueKind.String);
        child.SetValue(PKeyEfx, orig7, RegistryValueKind.String);
        child.SetValue("PreMixChild", preMixChild, RegistryValueKind.String);
        child.SetValue("PostMixChild", postMixChild, RegistryValueKind.String);
        child.SetValue("AllowSilentBufferModification", "false", RegistryValueKind.String);
        child.SetValue("Version", "2", RegistryValueKind.String);
    }

    private static void RestorePropertyFromChildKey(RegistryKey fxWrite, RegistryKey childKey, string propName)
    {
        var saved = childKey.GetValue(propName)?.ToString();
        if (string.IsNullOrWhiteSpace(saved) || saved == MissingChildSentinel || IsApoClsid(saved))
        {
            try { fxWrite.DeleteValue(propName, throwOnMissingValue: false); } catch { }
        }
        else
        {
            fxWrite.SetValue(propName, saved, RegistryValueKind.String);
        }
    }

    private static void RestoreMirroredChildAposIfMissing(RegistryKey targetChildRoot)
    {
        try
        {
            using var mirrorRoot = Registry.LocalMachine.OpenSubKey(WaomChildBackupRegRoot, writable: false);
            if (mirrorRoot is null) return;

            var existing = new HashSet<string>(targetChildRoot.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
            foreach (var guid in mirrorRoot.GetSubKeyNames())
            {
                if (existing.Contains(guid)) continue;
                using var src = mirrorRoot.OpenSubKey(guid, writable: false);
                if (src is null) continue;

                using var dst = targetChildRoot.CreateSubKey(guid, writable: true);
                foreach (var vn in src.GetValueNames())
                {
                    if (src.GetValue(vn) is { } val)
                    {
                        dst.SetValue(vn, val, src.GetValueKind(vn));
                    }
                }
            }
        }
        catch { }
    }

    private static bool TryRestoreSingleMirroredChildApo(string endpointGuid)
    {
        try
        {
            using var src = Registry.LocalMachine.OpenSubKey($@"{WaomChildBackupRegRoot}\{endpointGuid}", writable: false);
            if (src is null) return false;

            using var dst = Registry.LocalMachine.CreateSubKey($@"{EqualizerApoChildRegRoot}\{endpointGuid}", writable: true);
            foreach (var vn in src.GetValueNames())
            {
                if (src.GetValue(vn) is { } val)
                {
                    dst.SetValue(vn, val, src.GetValueKind(vn));
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadRegisteredInprocServerDll(string clsid)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{clsid}\InprocServer32", writable: false);
            return key?.GetValue(null)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static bool HasAudioProcessingObjectRegistration(string clsid)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{clsid}", writable: false);
            return key?.GetValue("APOInterface0") is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void RegisterApoComClass(string clsid, string classDescription, string dllPath)
    {
        using (var clsidKey = Registry.LocalMachine.CreateSubKey($@"SOFTWARE\Classes\CLSID\{clsid}", writable: true))
        {
            clsidKey.SetValue(null, classDescription, RegistryValueKind.String);
            using var inproc = clsidKey.CreateSubKey("InprocServer32", writable: true);
            inproc.SetValue(null, dllPath, RegistryValueKind.String);
            inproc.SetValue("ThreadingModel", "Both", RegistryValueKind.String);
        }

        using (var apoKey = Registry.LocalMachine.CreateSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{clsid}", writable: true))
        {
            apoKey.SetValue("FriendlyName", "EqualizerAPO", RegistryValueKind.String);
            apoKey.SetValue("Copyright", "Copyright (C) 2015", RegistryValueKind.String);
            apoKey.SetValue("MajorVersion", 1, RegistryValueKind.DWord);
            apoKey.SetValue("MinorVersion", 0, RegistryValueKind.DWord);
            apoKey.SetValue("Flags", 13, RegistryValueKind.DWord);
            apoKey.SetValue("MinInputConnections", 1, RegistryValueKind.DWord);
            apoKey.SetValue("MaxInputConnections", 1, RegistryValueKind.DWord);
            apoKey.SetValue("MinOutputConnections", 1, RegistryValueKind.DWord);
            apoKey.SetValue("MaxOutputConnections", 1, RegistryValueKind.DWord);
            apoKey.SetValue("MaxInstances", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            apoKey.SetValue("NumAPOInterfaces", 1, RegistryValueKind.DWord);
            apoKey.SetValue("APOInterface0", ApoInterfaceGuid, RegistryValueKind.String);
        }
    }

    private static void EnsureAudioServiceReadPermissions(string directoryPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            var security = dirInfo.GetAccessControl();
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                localService,
                FileSystemRights.ReadAndExecute,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            security.AddAccessRule(new FileSystemAccessRule(
                users,
                FileSystemRights.ReadAndExecute,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
        }
        catch { }
    }

    private static List<string> GetActiveApoConfigDirectories()
    {
        var dirs = new List<string>();

        void TryAdd(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var full = Path.GetFullPath(dir);
            if (!dirs.Any(d => d.Equals(full, StringComparison.OrdinalIgnoreCase)))
            {
                dirs.Add(full);
            }
        }

        try
        {
            using var apoRoot = Registry.LocalMachine.OpenSubKey(EqualizerApoRegRoot, writable: false);
            var regCfg = apoRoot?.GetValue("ConfigPath")?.ToString();
            if (!string.IsNullOrWhiteSpace(regCfg))
            {
                var parent = Path.GetDirectoryName(regCfg);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    TryAdd(regCfg);
                }
            }
        }
        catch { }

        var builtInEngineDll = Path.Combine(GetBuiltInApoEngineDir(), "EqualizerAPO.dll");
        if (File.Exists(builtInEngineDll))
        {
            TryAdd(GetBuiltInApoConfigDir());
        }

        if (File.Exists(Path.Combine(LegacyEqualizerApoDir, "EqualizerAPO.dll")))
        {
            TryAdd(LegacyEqualizerApoConfigDir);
        }

        return dirs;
    }

    private DefaultEndpointsSnapshot? _savedPerRoleDefaultMics;

    /// <summary>
    /// Computes an automatic anti-clipping preamp value (dB) when the user has not already set
    /// negative preamp attenuation (PreampDb &gt;= 0) and positive EQ boosts push peak gain above 0 dBFS.
    /// </summary>
    public static double ComputeAntiClippingPreampDb(double userPreampDb, double maxPositiveBoostDb)
    {
        // Respect any explicit negative attenuation chosen by the user or preset
        if (userPreampDb < -0.04 || maxPositiveBoostDb <= 0.5)
        {
            return userPreampDb;
        }

        var predictedPeak = userPreampDb + maxPositiveBoostDb;
        if (predictedPeak <= 0.0)
        {
            return userPreampDb;
        }

        return Math.Clamp(-maxPositiveBoostDb, -15.0, 0.0);
    }

    internal static void EnsureCleanWaomMainConfig(string mainConfigPath)
    {
        var includeLine = $"Include: {WinStateIncludeFileName}";
        var desiredNew = WaomCleanConfigHeader + Environment.NewLine + includeLine + Environment.NewLine;

        if (!File.Exists(mainConfigPath))
        {
            File.WriteAllText(mainConfigPath, desiredNew, new UTF8Encoding(false));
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

        // Preserve any existing user/Peace Equalizer APO includes non-destructively!
        var preserved = existing.TrimEnd();
        var merged = string.IsNullOrWhiteSpace(preserved)
            ? desiredNew
            : preserved + Environment.NewLine + Environment.NewLine + WaomCleanConfigHeader + Environment.NewLine + includeLine + Environment.NewLine;

        File.WriteAllText(mainConfigPath, merged, new UTF8Encoding(false));
    }

    private static string FormatStreamingMethodLabel(AiVoiceStreamingMethod method) => method switch
    {
        AiVoiceStreamingMethod.MethodB_LookaheadContextHd => "Method B • HD Lookahead",
        AiVoiceStreamingMethod.MethodC_HybridConsonantExpander => "Method C • Crisp & Soft-Expander",
        _ => "Method A • Fast SOLA"
    };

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
