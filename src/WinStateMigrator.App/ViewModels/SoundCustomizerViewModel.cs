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
    double EchoPercent,
    double AutoTunePercent = 0);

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
    private readonly DispatcherTimer _meterTimer;
    private SavedAudioCustomizerState _savedState;
    private bool _suppressUpdates;
    private bool _hasInitialized;

    private string _engineStatusBadge = "Audio DSP Engine Ready";
    private string _statusMessage = "Select any speaker/headphone for per-device 10-band EQ, or use Mic Tuning & Voice Changer for instant Discord effects.";
    private bool _isApoInstalled;

    // ── Speaker State ─────────────────────────────────────────────────────────────
    private AudioEndpointInfo? _selectedSpeaker;
    private bool _isSpeakerEqEnabled;
    private string _activeSpeakerPresetName = "Flat (Pure)";
    private double _speakerPreampDb;
    private double _speakerBassBoostDb;
    private double _speakerClarityDb;

    // ── Microphone & Safe C# Voice Changer State ──────────────────────────────────
    private AudioEndpointInfo? _selectedMic;
    private VirtualLoopbackPair? _virtualMicPair;
    private bool _autoSwitchDefaultMicForDiscord = true;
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
    private double _voiceAutoTunePercent;
    private double _voiceRingModPercent;
    private double _voiceVibratoPercent;
    private double _voiceCrushPercent;
    private double _voiceEchoPercent;
    private bool _isMicMonitoring;
    private bool _isDiscordRoutingActive;
    private double _liveVoiceMeterPercent;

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
        new("Normal Voice", "Clean / Studio EQ only", VoiceEffectPresetKind.None, 0, 0, 0, 0, 0, 0),
        new("Sexy Feminine", "Warm breathy + formant feminine", VoiceEffectPresetKind.SultryFeminine, 4.2, 0, 0, 0, 0, 0),
        new("Female Anime", "Bright kawaii anime heroine", VoiceEffectPresetKind.FemaleAnime, 6.4, 0, 0, 0, 0, 0),
        new("Afro Baritone", "Deep warm chest & resonant voice", VoiceEffectPresetKind.AfroBaritone, -2.8, 0, 0, 0, 0, 0),
        new("Hard Auto-Tune", "Instant T-Pain / Rap pitch snap", VoiceEffectPresetKind.HardAutoTune, 0.0, 0, 0, 0, 14, 100),
        new("Chipmunk / Helium", "+7 semitones squeaky", VoiceEffectPresetKind.Chipmunk, 7.0, 0, 0, 0, 0, 0),
        new("Deep Demon", "-5 semitones dark villain", VoiceEffectPresetKind.DeepDemon, -5.0, 0, 0, 0, 12, 0),
        new("Giant Final Boss", "-8 semitones + doom echo", VoiceEffectPresetKind.GiantTitan, -8.0, 0, 0, 8, 42, 0),
        new("Sci-Fi Robot", "Metallic cyborg ring-mod", VoiceEffectPresetKind.SciFiRobot, 0.0, 82, 0, 10, 0, 0),
        new("UFO Alien", "+3 st + alien wobble", VoiceEffectPresetKind.UfoAlien, 3.0, 26, 78, 0, 18, 0),
        new("Walkie-Talkie", "Gritty radio comms", VoiceEffectPresetKind.WalkieTalkie, 0.0, 0, 0, 46, 0, 0),
        new("8-Bit Retro Mic", "Crunchy arcade bitcrush", VoiceEffectPresetKind.Retro8Bit, 0.0, 0, 0, 80, 0, 0),
        new("Cave Announcer", "Big stadium/cave echo", VoiceEffectPresetKind.CaveEcho, 0.0, 0, 0, 0, 75, 0),
        new("Through the Wall", "Muffled / underwater", VoiceEffectPresetKind.UnderwaterWall, 0.0, 0, 0, 0, 0, 0)
    ];

    public SoundCustomizerViewModel(MainViewModel main)
    {
        _main = main;
        _savedState = SoundCustomizerService.LoadState();
        _autoSwitchDefaultMicForDiscord = _savedState.AutoSwitchDefaultMicForDiscord;
        _isApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();

        Speakers = [];
        Microphones = [];

        string[] labels = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        EqBands = new ObservableCollection<EqBandViewModel>(
            SpeakerEqProfile.StandardFrequenciesHz.Select((hz, idx) =>
                new EqBandViewModel(idx, hz, labels[idx], OnSpeakerCurveEdited)));

        _applyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _applyDebounceTimer.Tick += (_, _) =>
        {
            _applyDebounceTimer.Stop();
            SaveAndPushLiveConfig();
        };

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _meterTimer.Tick += (_, _) =>
        {
            if (IsMicMonitoring || IsDiscordRoutingActive)
            {
                LiveVoiceMeterPercent = Math.Clamp(_service.CurrentVoicePeakLevel * 135.0, 0.0, 100.0);
            }
            else if (LiveVoiceMeterPercent > 0)
            {
                LiveVoiceMeterPercent = 0;
            }
        };

        RefreshDevicesCommand = new RelayCommand(RefreshAudioDevices);
        RepairAudioCommand = new AsyncRelayCommand(RepairAudioAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        CreateVirtualMicCommand = new AsyncRelayCommand(CreateVirtualMicOnlyAsync, () => !_main.IsBusy && !IsVirtualMicInstalled, _main.HandleUnhandledError);
        OpenDeviceSelectorCommand = new RelayCommand(() =>
        {
            var (_, msg) = SoundCustomizerService.LaunchOfficialDeviceSelector();
            StatusMessage = msg;
        });
        ResetSpeakerFlatCommand = new RelayCommand(() => ApplySpeakerPreset(SpeakerPresets[0]));
        ApplySpeakerPresetCommand = new RelayCommand(p =>
        {
            if (p is SpeakerPresetOption preset) ApplySpeakerPreset(preset);
        });
        ApplyMicStudioPresetCommand = new RelayCommand(p =>
        {
            if (p is MicStudioPresetOption preset) ApplyMicStudioPreset(preset);
        });
        ApplyVoiceEffectCommand = new RelayCommand(p =>
        {
            if (p is VoiceEffectCardOption fx) ApplyVoiceEffectCard(fx);
        });
        ToggleMicMonitorCommand = new RelayCommand(ToggleMicMonitor, () => SelectedMic is not null && !_main.IsBusy);
        ToggleDiscordRouteCommand = new AsyncRelayCommand(ToggleDiscordRouteAsync, () => SelectedMic is not null && !_main.IsBusy, _main.HandleUnhandledError);
        OpenEqualizerApoWebsiteCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("https://equalizerapo.com/") { UseShellExecute = true }); } catch { }
        });
    }

    public ObservableCollection<AudioEndpointInfo> Speakers { get; }
    public ObservableCollection<AudioEndpointInfo> Microphones { get; }
    public ObservableCollection<EqBandViewModel> EqBands { get; }

    public RelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand RepairAudioCommand { get; }
    public AsyncRelayCommand CreateVirtualMicCommand { get; }
    public RelayCommand OpenDeviceSelectorCommand { get; }
    public RelayCommand ResetSpeakerFlatCommand { get; }
    public RelayCommand ApplySpeakerPresetCommand { get; }
    public RelayCommand ApplyMicStudioPresetCommand { get; }
    public RelayCommand ApplyVoiceEffectCommand { get; }
    public RelayCommand ToggleMicMonitorCommand { get; }
    public AsyncRelayCommand ToggleDiscordRouteCommand { get; }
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
                OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
                OnPropertyChanged(nameof(NeedsSpeakerHook));
            }
        }
    }

    public bool NeedsSpeakerHook => SelectedSpeaker is { IsApoHooked: false };

    public string SelectedSpeakerHookBadge => SelectedSpeaker switch
    {
        null => "No Speaker Selected",
        { IsApoHooked: true } => "✓ Equalizer APO Ready",
        _ => "Enable via APO Device Selector →"
    };

    public bool IsSpeakerEqEnabled
    {
        get => _isSpeakerEqEnabled;
        set
        {
            if (SetProperty(ref _isSpeakerEqEnabled, value) && !_suppressUpdates)
            {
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
        set { if (SetProperty(ref _speakerPreampDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double SpeakerBassBoostDb
    {
        get => _speakerBassBoostDb;
        set { if (SetProperty(ref _speakerBassBoostDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    public double SpeakerClarityDb
    {
        get => _speakerClarityDb;
        set { if (SetProperty(ref _speakerClarityDb, Math.Round(value, 1)) && !_suppressUpdates) ScheduleLiveApply(); }
    }

    // ── Microphone & Safe C# Voice Changer Bindings ───────────────────────────────

    public AudioEndpointInfo? SelectedMic
    {
        get => _selectedMic;
        set
        {
            if (SetProperty(ref _selectedMic, value))
            {
                if (IsMicMonitoring || IsDiscordRoutingActive)
                {
                    StopAllVoiceStreaming();
                }
                LoadMicProfileIntoUi(value);
                ToggleMicMonitorCommand.RaiseCanExecuteChanged();
                ToggleDiscordRouteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsVirtualMicInstalled => _virtualMicPair is not null;

    public string VirtualMicStatusBadge => _virtualMicPair is not null
        ? $"✓ {_virtualMicPair.CaptureVirtualMicEndpoint.FriendlyName}"
        : "⚡ Auto-Creates Virtual Mic on 1st Click";

    public bool AutoSwitchDefaultMicForDiscord
    {
        get => _autoSwitchDefaultMicForDiscord;
        set
        {
            if (SetProperty(ref _autoSwitchDefaultMicForDiscord, value))
            {
                _savedState = _savedState with { AutoSwitchDefaultMicForDiscord = value };
                ScheduleLiveApply();
                if (IsDiscordRoutingActive)
                {
                    RestartOrStopVoiceStream(IsMicMonitoring, routeToDiscordCable: true);
                }
            }
        }
    }

    public double LiveVoiceMeterPercent
    {
        get => _liveVoiceMeterPercent;
        private set => SetProperty(ref _liveVoiceMeterPercent, value);
    }

    public bool IsVoiceEngineRunning => IsMicMonitoring || IsDiscordRoutingActive;

    public bool IsMicTuningEnabled
    {
        get => _isMicTuningEnabled;
        set
        {
            if (SetProperty(ref _isMicTuningEnabled, value) && !_suppressUpdates)
            {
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
        set { if (SetProperty(ref _micGainDb, Math.Round(value, 1)) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public bool MicHighPass
    {
        get => _micHighPass;
        set { if (SetProperty(ref _micHighPass, value) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public double MicWarmthDb
    {
        get => _micWarmthDb;
        set { if (SetProperty(ref _micWarmthDb, Math.Round(value, 1)) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public double MicDeMudDb
    {
        get => _micDeMudDb;
        set { if (SetProperty(ref _micDeMudDb, Math.Round(value, 1)) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public double MicPresenceDb
    {
        get => _micPresenceDb;
        set { if (SetProperty(ref _micPresenceDb, Math.Round(value, 1)) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public double MicAirDb
    {
        get => _micAirDb;
        set { if (SetProperty(ref _micAirDb, Math.Round(value, 1)) && !_suppressUpdates) PushVoiceParamsAndSave(); }
    }

    public string ActiveVoiceEffectLabel =>
        VoiceEffectPresets.FirstOrDefault(v => v.Kind == _activeVoiceEffect)?.Label ?? "Custom Voice FX";

    private void PromoteNoneToCustomOnSliderEdit()
    {
        if (_activeVoiceEffect == VoiceEffectPresetKind.None)
        {
            _activeVoiceEffect = VoiceEffectPresetKind.Custom;
            OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
        }
    }

    public double VoicePitchSemitones
    {
        get => _voicePitchSemitones;
        set
        {
            if (SetProperty(ref _voicePitchSemitones, Math.Round(value, 1)) && !_suppressUpdates)
            {
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
            }
        }
    }

    public double VoiceAutoTunePercent
    {
        get => _voiceAutoTunePercent;
        set
        {
            if (SetProperty(ref _voiceAutoTunePercent, Math.Round(value, 0)) && !_suppressUpdates)
            {
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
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
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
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
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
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
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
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
                PromoteNoneToCustomOnSliderEdit();
                PushVoiceParamsAndSave();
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
                OnPropertyChanged(nameof(IsVoiceEngineRunning));
                UpdateMeterTimerState();
            }
        }
    }

    public bool IsDiscordRoutingActive
    {
        get => _isDiscordRoutingActive;
        private set
        {
            if (SetProperty(ref _isDiscordRoutingActive, value))
            {
                OnPropertyChanged(nameof(DiscordRouteButtonText));
                OnPropertyChanged(nameof(IsVoiceEngineRunning));
                UpdateMeterTimerState();
            }
        }
    }

    public string MicMonitorButtonText => IsMicMonitoring ? "🔇 Stop Hearing Mic" : "🔊 Hear My Mic (Live Test)";
    public string DiscordRouteButtonText => IsDiscordRoutingActive ? "⏹ Stop Discord Voice Stream" : "🎙️ Stream Voice to Discord";

    public void OnSectionActivated()
    {
        if (_hasInitialized) return;
        _hasInitialized = true;
        RefreshAudioDevices();
    }

    public void RefreshCommandStates()
    {
        RepairAudioCommand.RaiseCanExecuteChanged();
        CreateVirtualMicCommand.RaiseCanExecuteChanged();
        ToggleMicMonitorCommand.RaiseCanExecuteChanged();
        ToggleDiscordRouteCommand.RaiseCanExecuteChanged();
    }

    public void RefreshAudioDevices()
    {
        IsApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();
        var prevSpeakerGuid = SelectedSpeaker?.EndpointGuid;
        var prevMicGuid = SelectedMic?.EndpointGuid;

        var (spkList, micList, virtPair) = SoundCustomizerService.EnumerateActiveEndpoints();
        _virtualMicPair = virtPair;

        Speakers.Clear();
        foreach (var s in spkList) Speakers.Add(s);

        Microphones.Clear();
        foreach (var m in micList) Microphones.Add(m);

        OnPropertyChanged(nameof(IsVirtualMicInstalled));
        OnPropertyChanged(nameof(VirtualMicStatusBadge));
        CreateVirtualMicCommand.RaiseCanExecuteChanged();

        SelectedSpeaker = Speakers.FirstOrDefault(s => s.EndpointGuid.Equals(prevSpeakerGuid, StringComparison.OrdinalIgnoreCase))
                          ?? Speakers.FirstOrDefault();

        SelectedMic = Microphones.FirstOrDefault(m => m.EndpointGuid.Equals(prevMicGuid, StringComparison.OrdinalIgnoreCase))
                      ?? Microphones.FirstOrDefault();

        var virtStatus = _virtualMicPair is not null ? "Virtual Mic Ready" : "1-Click Virtual Mic";
        EngineStatusBadge = IsApoInstalled
            ? $"Audio Engine Active • {Speakers.Count} Output(s), {Microphones.Count} Mic(s) • {virtStatus}"
            : $"C# Live Voice Changer Ready ({virtStatus}) • Speaker EQ requires Equalizer APO";
    }

    private async Task RepairAudioAsync()
    {
        StopAllVoiceStreaming();

        await _main.ExecuteManagedOperationAsync("Repairing & Restoring Stock Headset Audio", async _ =>
        {
            var (_, msg) = await Task.Run(() => SoundCustomizerService.RepairBrokenApoEndpoints(forceCleanConfig: true));
            StatusMessage = msg;
        });

        RefreshAudioDevices();
    }

    private async Task CreateVirtualMicOnlyAsync()
    {
        await _main.ExecuteManagedOperationAsync("Creating Signed WinState Virtual Microphone", async ct =>
        {
            var (_, pair, msg) = await VirtualMicProvisioningService.ProvisionVirtualMicAsync(ct);
            _virtualMicPair = pair;
            StatusMessage = msg;
        });

        RefreshAudioDevices();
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

        StatusMessage = SelectedSpeaker is { IsApoHooked: false }
            ? $"Selected '{preset.Name}' — click 'Configure APO Devices' once to enable Equalizer APO safely on '{SelectedSpeaker.FriendlyName}'."
            : $"Applied '{preset.Name}' EQ to '{SelectedSpeaker?.FriendlyName ?? "Speaker"}'.";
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
        }
        finally
        {
            _suppressUpdates = false;
        }

        StatusMessage = $"Applied '{preset.Name}' studio tuning.";
        PushVoiceParamsAndSave();
    }

    private void ApplyVoiceEffectCard(VoiceEffectCardOption fx)
    {
        _suppressUpdates = true;
        try
        {
            _activeVoiceEffect = fx.Kind;
            _voicePitchSemitones = fx.PitchSemitones;
            _voiceAutoTunePercent = fx.AutoTunePercent;
            _voiceRingModPercent = fx.RingModPercent;
            _voiceVibratoPercent = fx.VibratoPercent;
            _voiceCrushPercent = fx.CrushPercent;
            _voiceEchoPercent = fx.EchoPercent;

            OnPropertyChanged(nameof(ActiveVoiceEffectLabel));
            OnPropertyChanged(nameof(VoicePitchSemitones));
            OnPropertyChanged(nameof(VoiceAutoTunePercent));
            OnPropertyChanged(nameof(VoiceRingModPercent));
            OnPropertyChanged(nameof(VoiceVibratoPercent));
            OnPropertyChanged(nameof(VoiceCrushPercent));
            OnPropertyChanged(nameof(VoiceEchoPercent));
        }
        finally
        {
            _suppressUpdates = false;
        }

        PushVoiceParamsAndSave();
        StatusMessage = IsMicMonitoring || IsDiscordRoutingActive
            ? $"Switched live voice effect to '{fx.Label}'!"
            : $"Selected '{fx.Label}' — click 'Hear My Mic' to listen or 'Stream Voice to Discord' to go live!";
    }

    private void ToggleMicMonitor()
    {
        if (SelectedMic is null) return;
        var wantMonitor = !IsMicMonitoring;
        RestartOrStopVoiceStream(wantMonitor, IsDiscordRoutingActive);
    }

    private async Task ToggleDiscordRouteAsync()
    {
        if (SelectedMic is null) return;

        if (IsDiscordRoutingActive)
        {
            RestartOrStopVoiceStream(IsMicMonitoring, routeToDiscordCable: false);
            return;
        }

        if (_virtualMicPair is null)
        {
            var prevMicGuid = SelectedMic.EndpointGuid;
            bool provisionedOk = false;

            await _main.ExecuteManagedOperationAsync("Creating Signed WinState Virtual Microphone for Discord", async ct =>
            {
                var (ok, pair, msg) = await VirtualMicProvisioningService.ProvisionVirtualMicAsync(ct);
                provisionedOk = ok && pair is not null;
                _virtualMicPair = pair;
                StatusMessage = msg;
            });

            RefreshAudioDevices();
            SelectedMic = Microphones.FirstOrDefault(m => m.EndpointGuid.Equals(prevMicGuid, StringComparison.OrdinalIgnoreCase))
                          ?? Microphones.FirstOrDefault();

            if (!provisionedOk || _virtualMicPair is null)
            {
                return;
            }
        }

        RestartOrStopVoiceStream(IsMicMonitoring, routeToDiscordCable: true);
    }

    private void RestartOrStopVoiceStream(bool monitorInHeadphones, bool routeToDiscordCable)
    {
        if (SelectedMic is null || (!monitorInHeadphones && !routeToDiscordCable))
        {
            StopAllVoiceStreaming();
            StatusMessage = "Stopped live voice stream (real Default Mic restored).";
            return;
        }

        var profile = BuildCurrentMicProfile();
        var virtPair = routeToDiscordCable ? _virtualMicPair : null;
        var (ok, msg) = _service.StartLiveVoiceEngine(
            SelectedMic.MmDeviceId,
            profile,
            monitorInHeadphones,
            virtPair,
            AutoSwitchDefaultMicForDiscord);

        IsMicMonitoring = ok && _service.IsMicMonitoring;
        IsDiscordRoutingActive = ok && _service.IsDiscordStreamActive;
        StatusMessage = msg;
    }

    private void StopAllVoiceStreaming()
    {
        _service.StopLiveVoiceEngine();
        IsMicMonitoring = false;
        IsDiscordRoutingActive = false;
        LiveVoiceMeterPercent = 0;
    }

    private void UpdateMeterTimerState()
    {
        if (IsMicMonitoring || IsDiscordRoutingActive)
        {
            if (!_meterTimer.IsEnabled) _meterTimer.Start();
        }
        else
        {
            _meterTimer.Stop();
            LiveVoiceMeterPercent = 0;
        }
    }

    private void PushVoiceParamsAndSave()
    {
        _service.UpdateLiveVoiceParameters(BuildCurrentMicProfile());
        ScheduleLiveApply();
    }

    private MicTuningProfile BuildCurrentMicProfile() => new(
        EndpointGuid: SelectedMic?.EndpointGuid ?? "",
        DeviceName: SelectedMic?.FriendlyName ?? "",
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
        CaveEchoPercent: VoiceEchoPercent,
        AutoTuneSnapPercent: VoiceAutoTunePercent);

    private void OnSpeakerCurveEdited()
    {
        if (_suppressUpdates) return;
        ActiveSpeakerPresetName = "Custom EQ";
        if (!_isSpeakerEqEnabled)
        {
            _isSpeakerEqEnabled = true;
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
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
            _voiceAutoTunePercent = prof.AutoTuneSnapPercent;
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
            OnPropertyChanged(nameof(VoiceAutoTunePercent));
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
            _savedState.MicProfiles.Add(BuildCurrentMicProfile());
        }

        SoundCustomizerService.SaveState(_savedState);
        SoundCustomizerService.ApplyLiveApoConfig(_savedState);
    }

    public void Dispose()
    {
        _applyDebounceTimer.Stop();
        _meterTimer.Stop();
        _service.Dispose();
    }
}
