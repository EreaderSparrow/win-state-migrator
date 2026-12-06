using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Threading;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record SpeakerPresetOption(
    string Name,
    double PreampDb,
    double BassBoostDb,
    double ClarityDb,
    double[] Bands10Db);

public sealed record MicStudioPresetOption(
    string Name,
    double GainDb,
    bool HighPass,
    double WarmthDb,
    double DeMudDb,
    double PresenceDb,
    double AirDb);

public sealed record VoiceEffectCardOption(
    string Label,
    string Subtitle,
    VoiceEffectPresetKind Kind,
    double PitchSemitones,
    double RingModPercent,
    double VibratoPercent,
    double CrushPercent,
    double EchoPercent);

public sealed class EqBandViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private double _gainDb;

    public EqBandViewModel(int index, int frequencyHz, string freqLabel, Action onChanged)
    {
        Index = index;
        FrequencyHz = frequencyHz;
        FrequencyLabel = freqLabel;
        _onChanged = onChanged;
    }

    public int Index { get; }
    public int FrequencyHz { get; }
    public string FrequencyLabel { get; }

    public double GainDb
    {
        get => _gainDb;
        set
        {
            var clamped = Math.Round(Math.Clamp(value, -12.0, 12.0), 1);
            if (SetProperty(ref _gainDb, clamped))
            {
                OnPropertyChanged(nameof(GainText));
                _onChanged();
            }
        }
    }

    public string GainText => _gainDb >= 0 ? $"+{_gainDb:0.0}" : $"{_gainDb:0.0}";

    public void SetGainSilent(double db)
    {
        _gainDb = Math.Round(Math.Clamp(db, -12.0, 12.0), 1);
        OnPropertyChanged(nameof(GainDb));
        OnPropertyChanged(nameof(GainText));
    }
}

public sealed class SoundCustomizerViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly SoundCustomizerService _service = new();
    private readonly DispatcherTimer _applyDebounceTimer;
    private SavedAudioCustomizerState _savedState;
    private bool _suppressUpdates;
    private bool _hasInitialized;

    private string _engineStatusBadge = "Audio DSP Engine Ready";
    private string _statusMessage = "Select any speaker/headphone for per-device 10-band EQ, or switch to Mic Studio & Voice Changer for live Discord/Game effects.";
    private bool _isApoInstalled;

    // ── Speaker State ─────────────────────────────────────────────────────────────
    private AudioEndpointInfo? _selectedSpeaker;
    private bool _isSpeakerEqEnabled;
    private string _activeSpeakerPresetName = "Flat (Pure)";
    private double _speakerPreampDb;
    private double _speakerBassBoostDb;
    private double _speakerClarityDb;

    // ── Microphone State ──────────────────────────────────────────────────────────
    private AudioEndpointInfo? _selectedMic;
    private bool _isMicTuningEnabled;
    private string _activeMicStudioPresetName = "Natural Clean";
    private double _micGainDb;
    private bool _micHighPass = true;
    private double _micWarmthDb;
    private double _micDeMudDb;
    private double _micPresenceDb;
    private double _micAirDb;

    private VoiceEffectPresetKind _activeVoiceEffect = VoiceEffectPresetKind.None;
    private double _voicePitchSemitones;
    private double _voiceRingModPercent;
    private double _voiceVibratoPercent;
    private double _voiceCrushPercent;
    private double _voiceEchoPercent;
    private bool _isMicMonitoring;

    public static IReadOnlyList<SpeakerPresetOption> SpeakerPresets { get; } =
    [
        new("Flat (Pure)", 0.0, 0.0, 0.0, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        new("Bass Boost", -3.5, 4.5, 0.5, [6.5, 5.5, 3.5, 1.0, 0.0, 0.0, 0.5, 1.0, 1.5, 1.5]),
        new("FPS Footsteps", -2.5, -2.0, 2.5, [-4.0, -3.5, -2.0, -1.0, 1.0, 3.0, 5.0, 4.5, 2.5, 1.0]),
        new("Cinema & Rich Music", -3.5, 3.0, 2.5, [4.5, 3.8, 1.8, -0.5, -1.0, 0.5, 2.0, 3.2, 3.8, 4.0]),
        new("Crisp Vocals", -2.0, -1.0, 2.0, [-2.5, -2.0, -1.0, 0.5, 2.5, 3.8, 3.5, 2.5, 1.5, 1.0]),
        new("Treble & Air", -2.5, 0.0, 4.0, [0, 0, 0, 0, 0.5, 1.2, 2.5, 4.0, 5.0, 5.5]),
        new("Night Mode", -1.5, -4.0, 1.0, [-6.0, -5.0, -3.0, 0.0, 1.5, 2.5, 2.0, 1.0, 0.0, -1.0])
    ];

    public static IReadOnlyList<MicStudioPresetOption> MicStudioPresets { get; } =
    [
        new("Natural Clean", 0.0, true, 0.0, 0.0, 0.0, 0.0),
        new("Podcast Broadcast", 3.5, true, 3.5, -3.5, 3.0, 2.5),
        new("Crisp Discord Comms", 4.0, true, 1.0, -4.0, 4.5, 3.5),
        new("Boomy Radio Host", 4.0, true, 6.0, -2.5, 2.5, 2.0),
        new("Whisper / Quiet Mic Boost", 11.0, true, 2.0, -3.0, 3.5, 2.5)
    ];

    public static IReadOnlyList<VoiceEffectCardOption> VoiceEffectPresets { get; } =
    [
        new("Normal Voice", "Clean / Studio EQ only", VoiceEffectPresetKind.None, 0, 0, 0, 0, 0),
        new("Chipmunk / Helium", "+7 semitones squeaky", VoiceEffectPresetKind.Chipmunk, 7.0, 0, 0, 0, 0),
        new("Anime / Smol", "+4 semitones bright", VoiceEffectPresetKind.AnimeSmol, 4.0, 0, 0, 0, 0),
        new("Deep Demon", "-5 semitones dark villain", VoiceEffectPresetKind.DeepDemon, -5.0, 0, 0, 0, 12),
        new("Giant Final Boss", "-8 semitones + doom echo", VoiceEffectPresetKind.GiantTitan, -8.0, 0, 0, 8, 42),
        new("Sci-Fi Robot", "Metallic cyborg ring-mod", VoiceEffectPresetKind.SciFiRobot, 0.0, 82, 0, 10, 0),
        new("UFO Alien", "+3 st + alien wobble", VoiceEffectPresetKind.UfoAlien, 3.0, 26, 78, 0, 18),
        new("Walkie-Talkie", "Gritty radio comms", VoiceEffectPresetKind.WalkieTalkie, 0.0, 0, 0, 46, 0),
        new("8-Bit Retro Mic", "Crunchy arcade bitcrush", VoiceEffectPresetKind.Retro8Bit, 0.0, 0, 0, 80, 0),
        new("Cave Announcer", "Big stadium/cave echo", VoiceEffectPresetKind.CaveEcho, 0.0, 0, 0, 0, 75),
        new("Through the Wall", "Muffled / underwater", VoiceEffectPresetKind.UnderwaterWall, 0.0, 0, 0, 0, 0)
    ];

    public SoundCustomizerViewModel(MainViewModel main)
    {
        _main = main;
        _savedState = SoundCustomizerService.LoadState();
        _isApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();

        Speakers = [];
        Microphones = [];

        string[] labels = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        EqBands = new ObservableCollection<EqBandViewModel>(
            SpeakerEqProfile.StandardFrequenciesHz.Select((hz, idx) =>
                new EqBandViewModel(idx, hz, labels[idx], OnSpeakerCurveEdited)));

        _applyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _applyDebounceTimer.Tick += (_, _) =>
        {
            _applyDebounceTimer.Stop();
            SaveAndPushLiveConfig();
        };

        RefreshDevicesCommand = new RelayCommand(RefreshAudioDevices);
        HookSelectedSpeakerCommand = new AsyncRelayCommand(HookSelectedSpeakerAsync, () => SelectedSpeaker is not null && !_main.IsBusy, _main.HandleUnhandledError);
        HookSelectedMicCommand = new AsyncRelayCommand(HookSelectedMicAsync, () => SelectedMic is not null && !_main.IsBusy, _main.HandleUnhandledError);
        ResetSpeakerFlatCommand = new RelayCommand(() => ApplySpeakerPreset(SpeakerPresets[0]));
        ApplySpeakerPresetCommand = new RelayCommand(p =>
        {
            if (p is SpeakerPresetOption preset)
            {
                ApplySpeakerPreset(preset);
            }
        });
        ApplyMicStudioPresetCommand = new RelayCommand(p =>
        {
            if (p is MicStudioPresetOption preset)
            {
                ApplyMicStudioPreset(preset);
            }
        });
        ApplyVoiceEffectCommand = new RelayCommand(p =>
        {
            if (p is VoiceEffectCardOption fx)
            {
                ApplyVoiceEffectCard(fx);
            }
        });
        ToggleMicMonitorCommand = new RelayCommand(ToggleMicMonitor, () => SelectedMic is not null);
        OpenEqualizerApoWebsiteCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("https://equalizerapo.com/") { UseShellExecute = true }); } catch { }
        });
    }

    public ObservableCollection<AudioEndpointInfo> Speakers { get; }
    public ObservableCollection<AudioEndpointInfo> Microphones { get; }
    public ObservableCollection<EqBandViewModel> EqBands { get; }

    public RelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand HookSelectedSpeakerCommand { get; }
    public AsyncRelayCommand HookSelectedMicCommand { get; }
    public RelayCommand ResetSpeakerFlatCommand { get; }
    public RelayCommand ApplySpeakerPresetCommand { get; }
    public RelayCommand ApplyMicStudioPresetCommand { get; }
    public RelayCommand ApplyVoiceEffectCommand { get; }
    public RelayCommand ToggleMicMonitorCommand { get; }
    public RelayCommand OpenEqualizerApoWebsiteCommand { get; }

    public bool IsApoInstalled
    {
        get => _isApoInstalled;
        private set => SetProperty(ref _isApoInstalled, value);
    }

    public string EngineStatusBadge
    {
        get => _engineStatusBadge;
        private set => SetProperty(ref _engineStatusBadge, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    // ── Speaker Bindings ──────────────────────────────────────────────────────────

    public AudioEndpointInfo? SelectedSpeaker
    {
        get => _selectedSpeaker;
        set
        {
            if (SetProperty(ref _selectedSpeaker, value))
            {
                LoadSpeakerProfileIntoUi(value);
                HookSelectedSpeakerCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
                OnPropertyChanged(nameof(NeedsSpeakerHook));
            }
        }
    }

    public bool NeedsSpeakerHook => SelectedSpeaker is { IsApoHooked: false };

    public string SelectedSpeakerHookBadge => SelectedSpeaker switch
    {
        null => "No Speaker Selected",
        { IsApoHooked: true } => "✓ Real-Time DSP Active",
        _ => "⚡ Click 'Activate DSP' (1-time)"
    };

    public bool IsSpeakerEqEnabled
    {
        get => _isSpeakerEqEnabled;
        set
        {
            if (SetProperty(ref _isSpeakerEqEnabled, value) && !_suppressUpdates)
            {
                if (value && SelectedSpeaker is { IsApoHooked: false })
                {
                    _ = HookSelectedSpeakerAsync();
                }
                ScheduleLiveApply();
            }
        }
    }

    public string ActiveSpeakerPresetName
    {
        get => _activeSpeakerPresetName;
        private set => SetProperty(ref _activeSpeakerPresetName, value);
    }

    public double SpeakerPreampDb
    {
        get => _speakerPreampDb;
        set
        {
            if (SetProperty(ref _speakerPreampDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                ScheduleLiveApply();
            }
        }
    }

    public double SpeakerBassBoostDb
    {
        get => _speakerBassBoostDb;
        set
        {
            if (SetProperty(ref _speakerBassBoostDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                ScheduleLiveApply();
            }
        }
    }

    public double SpeakerClarityDb
    {
        get => _speakerClarityDb;
        set
        {
            if (SetProperty(ref _speakerClarityDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                ScheduleLiveApply();
            }
        }
    }

    // ── Microphone & Voice Changer Bindings ───────────────────────────────────────

    public AudioEndpointInfo? SelectedMic
    {
        get => _selectedMic;
        set
        {
            if (SetProperty(ref _selectedMic, value))
            {
                if (IsMicMonitoring)
                {
                    _service.StopMicMonitor();
                    IsMicMonitoring = false;
                }
                LoadMicProfileIntoUi(value);
                HookSelectedMicCommand.RaiseCanExecuteChanged();
                ToggleMicMonitorCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedMicHookBadge));
                OnPropertyChanged(nameof(NeedsMicHook));
            }
        }
    }

    public bool NeedsMicHook => SelectedMic is { IsApoHooked: false };

    public string SelectedMicHookBadge => SelectedMic switch
    {
        null => "No Microphone Selected",
        { IsApoHooked: true } => "✓ System-Wide Mic DSP Active",
        _ => "⚡ Click 'Activate Mic DSP' (1-time)"
    };

    public bool IsMicTuningEnabled
    {
        get => _isMicTuningEnabled;
        set
        {
            if (SetProperty(ref _isMicTuningEnabled, value) && !_suppressUpdates)
            {
                if (value && SelectedMic is { IsApoHooked: false })
                {
                    _ = HookSelectedMicAsync();
                }
                ScheduleLiveApply();
            }
        }
    }

    public string ActiveMicStudioPresetName
    {
        get => _activeMicStudioPresetName;
        private set => SetProperty(ref _activeMicStudioPresetName, value);
    }

    public double MicGainDb
    {
        get => _micGainDb;
        set { if (SetProperty(ref _micGainDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public bool MicHighPass
    {
        get => _micHighPass;
        set { if (SetProperty(ref _micHighPass, value) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double MicWarmthDb
    {
        get => _micWarmthDb;
        set { if (SetProperty(ref _micWarmthDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double MicDeMudDb
    {
        get => _micDeMudDb;
        set { if (SetProperty(ref _micDeMudDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double MicPresenceDb
    {
        get => _micPresenceDb;
        set { if (SetProperty(ref _micPresenceDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double MicAirDb
    {
        get => _micAirDb;
        set { if (SetProperty(ref _micAirDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public string ActiveVoiceEffectLabel =>
        VoiceEffectPresets.FirstOrDefault(v => v.Kind == _activeVoiceEffect)?.Label ?? "Custom Voice FX";

    public double VoicePitchSemitones
    {
        get => _voicePitchSemitones;
        set
        {
            if (SetProperty(ref _voicePitchSemitones, Math.Round(value, 1)) && !_suppressUpdates)
            {
                _activeVoiceEffect = VoiceEffectPresetKind.Custom;
                OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
                EnsureMicEnabledOnVoiceChange();
                ScheduleLiveApply();
            }
        }
    }

    public double VoiceRingModPercent
    {
        get => _voiceRingModPercent;
        set
        {
            if (SetProperty(ref _voiceRingModPercent, Math.Round(value, 0)) && !_suppressUpdates)
            {
                _activeVoiceEffect = VoiceEffectPresetKind.Custom;
                OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
                EnsureMicEnabledOnVoiceChange();
                ScheduleLiveApply();
            }
        }
    }

    public double VoiceVibratoPercent
    {
        get => _voiceVibratoPercent;
        set
        {
            if (SetProperty(ref _voiceVibratoPercent, Math.Round(value, 0)) && !_suppressUpdates)
            {
                _activeVoiceEffect = VoiceEffectPresetKind.Custom;
                OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
                EnsureMicEnabledOnVoiceChange();
                ScheduleLiveApply();
            }
        }
    }

    public double VoiceCrushPercent
    {
        get => _voiceCrushPercent;
        set
        {
            if (SetProperty(ref _voiceCrushPercent, Math.Round(value, 0)) && !_suppressUpdates)
            {
                _activeVoiceEffect = VoiceEffectPresetKind.Custom;
                OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
                EnsureMicEnabledOnVoiceChange();
                ScheduleLiveApply();
            }
        }
    }

    public double VoiceEchoPercent
    {
        get => _voiceEchoPercent;
        set
        {
            if (SetProperty(ref _voiceEchoPercent, Math.Round(value, 0)) && !_suppressUpdates)
            {
                _activeVoiceEffect = VoiceEffectPresetKind.Custom;
                OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
                EnsureMicEnabledOnVoiceChange();
                ScheduleLiveApply();
            }
        }
    }

    public bool IsMicMonitoring
    {
        get => _isMicMonitoring;
        private set
        {
            if (SetProperty(ref _isMicMonitoring, value))
            {
                OnPropertyChanged(nameof(MicMonitorButtonText));
            }
        }
    }

    public string MicMonitorButtonText => IsMicMonitoring ? "🔇 Stop Hearing Mic" : "🔊 Hear My Mic (Live Test)";

    public void OnSectionActivated()
    {
        if (_hasInitialized) return;
        _hasInitialized = true;
        RefreshAudioDevices();
    }

    public void RefreshCommandStates()
    {
        HookSelectedSpeakerCommand.RaiseCanExecuteChanged();
        HookSelectedMicCommand.RaiseCanExecuteChanged();
        ToggleMicMonitorCommand.RaiseCanExecuteChanged();
    }

    public void RefreshAudioDevices()
    {
        IsApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();
        var prevSpeakerGuid = SelectedSpeaker?.EndpointGuid;
        var prevMicGuid = SelectedMic?.EndpointGuid;

        var (spkList, micList) = SoundCustomizerService.EnumerateActiveEndpoints();

        Speakers.Clear();
        foreach (var s in spkList) Speakers.Add(s);

        Microphones.Clear();
        foreach (var m in micList) Microphones.Add(m);

        SelectedSpeaker = Speakers.FirstOrDefault(s => s.EndpointGuid.Equals(prevSpeakerGuid, StringComparison.OrdinalIgnoreCase))
                          ?? Speakers.FirstOrDefault();

        SelectedMic = Microphones.FirstOrDefault(m => m.EndpointGuid.Equals(prevMicGuid, StringComparison.OrdinalIgnoreCase))
                      ?? Microphones.FirstOrDefault();

        EngineStatusBadge = IsApoInstalled
            ? $"Equalizer APO Engine Active • {Speakers.Count} Output(s), {Microphones.Count} Mic(s)"
            : "Equalizer APO Not Found — Click 'Get Equalizer APO' to enable system-wide DSP";
    }

    private async Task HookSelectedSpeakerAsync()
    {
        if (SelectedSpeaker is null) return;
        var target = SelectedSpeaker;

        await _main.ExecuteManagedOperationAsync($"Activating DSP on {target.FriendlyName}", async ct =>
        {
            var (ok, msg) = await SoundCustomizerService.EnableApoOnEndpointAsync(target, ct);
            StatusMessage = msg;
            if (ok)
            {
                RefreshAudioDevices();
                SaveAndPushLiveConfig();
            }
        });
    }

    private async Task HookSelectedMicAsync()
    {
        if (SelectedMic is null) return;
        var target = SelectedMic;

        await _main.ExecuteManagedOperationAsync($"Activating Mic DSP on {target.FriendlyName}", async ct =>
        {
            var (ok, msg) = await SoundCustomizerService.EnableApoOnEndpointAsync(target, ct);
            StatusMessage = msg;
            if (ok)
            {
                RefreshAudioDevices();
                SaveAndPushLiveConfig();
            }
        });
    }

    private void ApplySpeakerPreset(SpeakerPresetOption preset)
    {
        _suppressUpdates = true;
        try
        {
            ActiveSpeakerPresetName = preset.Name;
            SpeakerPreampDb = preset.PreampDb;
            SpeakerBassBoostDb = preset.BassBoostDb;
            SpeakerClarityDb = preset.ClarityDb;
            for (var i = 0; i < 10; i++)
            {
                EqBands[i].SetGainSilent(preset.Bands10Db[i]);
            }
            if (!preset.Name.StartsWith("Flat", StringComparison.OrdinalIgnoreCase))
            {
                _isSpeakerEqEnabled = true;
                OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            }
        }
        finally
        {
            _suppressUpdates = false;
        }

        if (IsSpeakerEqEnabled && SelectedSpeaker is { IsApoHooked: false })
        {
            _ = HookSelectedSpeakerAsync();
        }

        StatusMessage = $"Applied '{preset.Name}' EQ to '{SelectedSpeaker?.FriendlyName ?? "Speaker"}'.";
        ScheduleLiveApply();
    }

    private void ApplyMicStudioPreset(MicStudioPresetOption preset)
    {
        _suppressUpdates = true;
        try
        {
            ActiveMicStudioPresetName = preset.Name;
            MicGainDb = preset.GainDb;
            MicHighPass = preset.HighPass;
            MicWarmthDb = preset.WarmthDb;
            MicDeMudDb = preset.DeMudDb;
            MicPresenceDb = preset.PresenceDb;
            MicAirDb = preset.AirDb;
            _isMicTuningEnabled = true;
            OnPropertyChanged(nameof(IsMicTuningEnabled));
        }
        finally
        {
            _suppressUpdates = false;
        }

        if (SelectedMic is { IsApoHooked: false })
        {
            _ = HookSelectedMicAsync();
        }

        StatusMessage = $"Applied '{preset.Name}' studio tuning to '{SelectedMic?.FriendlyName ?? "Microphone"}'.";
        ScheduleLiveApply();
    }

    private void ApplyVoiceEffectCard(VoiceEffectCardOption fx)
    {
        _suppressUpdates = true;
        try
        {
            _activeVoiceEffect = fx.Kind;
            _voicePitchSemitones = fx.PitchSemitones;
            _voiceRingModPercent = fx.RingModPercent;
            _voiceVibratoPercent = fx.VibratoPercent;
            _voiceCrushPercent = fx.CrushPercent;
            _voiceEchoPercent = fx.EchoPercent;

            if (fx.Kind != VoiceEffectPresetKind.None)
            {
                _isMicTuningEnabled = true;
            }

            OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
            OnPropertyChanged(nameof(VoicePitchSemitones));
            OnPropertyChanged(nameof(VoiceRingModPercent));
            OnPropertyChanged(nameof(VoiceVibratoPercent));
            OnPropertyChanged(nameof(VoiceCrushPercent));
            OnPropertyChanged(nameof(VoiceEchoPercent));
            OnPropertyChanged(nameof(IsMicTuningEnabled));
        }
        finally
        {
            _suppressUpdates = false;
        }

        if (IsMicTuningEnabled && SelectedMic is { IsApoHooked: false })
        {
            _ = HookSelectedMicAsync();
        }

        StatusMessage = fx.Kind == VoiceEffectPresetKind.None
            ? $"Voice Changer turned OFF on '{SelectedMic?.FriendlyName ?? "Microphone"}' (Studio EQ kept)."
            : $"Voice Changer '{fx.Label}' LIVE on '{SelectedMic?.FriendlyName ?? "Microphone"}' — speak in Discord or click 'Hear My Mic'!";
        ScheduleLiveApply();
    }

    private void EnsureMicEnabledOnVoiceChange()
    {
        if (!_isMicTuningEnabled)
        {
            _isMicTuningEnabled = true;
            OnPropertyChanged(nameof(IsMicTuningEnabled));
            if (SelectedMic is { IsApoHooked: false })
            {
                _ = HookSelectedMicAsync();
            }
        }
    }

    private void ToggleMicMonitor()
    {
        if (IsMicMonitoring)
        {
            _service.StopMicMonitor();
            IsMicMonitoring = false;
            StatusMessage = "Stopped live Mic Monitor.";
            return;
        }

        if (SelectedMic is null) return;
        var (ok, msg) = _service.StartMicMonitor(SelectedMic.MmDeviceId);
        IsMicMonitoring = ok;
        StatusMessage = msg;
    }

    private void OnSpeakerCurveEdited()
    {
        if (_suppressUpdates) return;
        ActiveSpeakerPresetName = "Custom EQ";
        if (!_isSpeakerEqEnabled)
        {
            _isSpeakerEqEnabled = true;
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            if (SelectedSpeaker is { IsApoHooked: false })
            {
                _ = HookSelectedSpeakerAsync();
            }
        }
        ScheduleLiveApply();
    }

    private void LoadSpeakerProfileIntoUi(AudioEndpointInfo? speaker)
    {
        _suppressUpdates = true;
        try
        {
            var prof = speaker is not null
                ? _savedState.SpeakerProfiles.FirstOrDefault(p => p.EndpointGuid.Equals(speaker.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                  ?? SpeakerEqProfile.CreateFlat(speaker.EndpointGuid, speaker.FriendlyName)
                : SpeakerEqProfile.CreateFlat("", "");

            _isSpeakerEqEnabled = prof.IsEnabled;
            _activeSpeakerPresetName = prof.PresetName;
            _speakerPreampDb = prof.PreampDb;
            _speakerBassBoostDb = prof.BassBoostDb;
            _speakerClarityDb = prof.ClarityDb;

            for (var i = 0; i < 10; i++)
            {
                var db = prof.Bands10Db is { Length: 10 } ? prof.Bands10Db[i] : 0.0;
                EqBands[i].SetGainSilent(db);
            }

            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            OnPropertyChanged(nameof(ActiveSpeakerPresetName));
            OnPropertyChanged(nameof(SpeakerPreampDb));
            OnPropertyChanged(nameof(SpeakerBassBoostDb));
            OnPropertyChanged(nameof(SpeakerClarityDb));
        }
        finally
        {
            _suppressUpdates = false;
        }
    }

    private void LoadMicProfileIntoUi(AudioEndpointInfo? mic)
    {
        _suppressUpdates = true;
        try
        {
            var prof = mic is not null
                ? _savedState.MicProfiles.FirstOrDefault(p => p.EndpointGuid.Equals(mic.EndpointGuid, StringComparison.OrdinalIgnoreCase))
                  ?? MicTuningProfile.CreateDefault(mic.EndpointGuid, mic.FriendlyName)
                : MicTuningProfile.CreateDefault("", "");

            _isMicTuningEnabled = prof.IsEnabled;
            _activeMicStudioPresetName = prof.StudioPresetName;
            _micGainDb = prof.MicGainDb;
            _micHighPass = prof.HighPassRumbleCut;
            _micWarmthDb = prof.WarmthDb;
            _micDeMudDb = prof.DeMudDb;
            _micPresenceDb = prof.PresenceDb;
            _micAirDb = prof.AirDb;
            _activeVoiceEffect = prof.VoiceEffect;
            _voicePitchSemitones = prof.PitchSemitones;
            _voiceRingModPercent = prof.RobotRingModPercent;
            _voiceVibratoPercent = prof.AlienVibratoPercent;
            _voiceCrushPercent = prof.RadioCrushPercent;
            _voiceEchoPercent = prof.CaveEchoPercent;

            OnPropertyChanged(nameof(IsMicTuningEnabled));
            OnPropertyChanged(nameof(ActiveMicStudioPresetName));
            OnPropertyChanged(nameof(MicGainDb));
            OnPropertyChanged(nameof(MicHighPass));
            OnPropertyChanged(nameof(MicWarmthDb));
            OnPropertyChanged(nameof(MicDeMudDb));
            OnPropertyChanged(nameof(MicPresenceDb));
            OnPropertyChanged(nameof(MicAirDb));
            OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
            OnPropertyChanged(nameof(VoicePitchSemitones));
            OnPropertyChanged(nameof(VoiceRingModPercent));
            OnPropertyChanged(nameof(VoiceVibratoPercent));
            OnPropertyChanged(nameof(VoiceCrushPercent));
            OnPropertyChanged(nameof(VoiceEchoPercent));
        }
        finally
        {
            _suppressUpdates = false;
        }
    }

    private void ScheduleLiveApply()
    {
        _applyDebounceTimer.Stop();
        _applyDebounceTimer.Start();
    }

    private void SaveAndPushLiveConfig()
    {
        if (SelectedSpeaker is not null)
        {
            _savedState.SpeakerProfiles.RemoveAll(p => p.EndpointGuid.Equals(SelectedSpeaker.EndpointGuid, StringComparison.OrdinalIgnoreCase));
            _savedState.SpeakerProfiles.Add(new SpeakerEqProfile(
                EndpointGuid: SelectedSpeaker.EndpointGuid,
                DeviceName: SelectedSpeaker.FriendlyName,
                IsEnabled: IsSpeakerEqEnabled,
                PresetName: ActiveSpeakerPresetName,
                PreampDb: SpeakerPreampDb,
                BassBoostDb: SpeakerBassBoostDb,
                ClarityDb: SpeakerClarityDb,
                Bands10Db: EqBands.Select(b => b.GainDb).ToArray()));
        }

        if (SelectedMic is not null)
        {
            _savedState.MicProfiles.RemoveAll(p => p.EndpointGuid.Equals(SelectedMic.EndpointGuid, StringComparison.OrdinalIgnoreCase));
            _savedState.MicProfiles.Add(new MicTuningProfile(
                EndpointGuid: SelectedMic.EndpointGuid,
                DeviceName: SelectedMic.FriendlyName,
                IsEnabled: IsMicTuningEnabled,
                StudioPresetName: ActiveMicStudioPresetName,
                MicGainDb: MicGainDb,
                HighPassRumbleCut: MicHighPass,
                WarmthDb: MicWarmthDb,
                DeMudDb: MicDeMudDb,
                PresenceDb: MicPresenceDb,
                AirDb: MicAirDb,
                VoiceEffect: _activeVoiceEffect,
                PitchSemitones: VoicePitchSemitones,
                RobotRingModPercent: VoiceRingModPercent,
                AlienVibratoPercent: VoiceVibratoPercent,
                RadioCrushPercent: VoiceCrushPercent,
                CaveEchoPercent: VoiceEchoPercent));
        }

        SoundCustomizerService.SaveState(_savedState);
        var (ok, msg) = SoundCustomizerService.ApplyLiveApoConfig(_savedState);
        if (!ok)
        {
            StatusMessage = msg;
        }
    }

    public void Dispose()
    {
        _applyDebounceTimer.Stop();
        _service.Dispose();
    }
}
