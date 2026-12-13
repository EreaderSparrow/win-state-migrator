using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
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

public sealed record AiComputeBackendOption(
    string Label,
    AiComputeBackend Backend);

public sealed record AiStreamingMethodOption(
    AiVoiceStreamingMethod Method,
    string ShortTitle,
    string OptionTitle,
    string Description,
    string TargetLatencyBadge);

public sealed class AsyncRelayCommand<T> : ICommand
{
    private readonly Func<T?, Task> _executeAsync;
    private readonly Predicate<T?>? _canExecute;
    private readonly Action<Exception>? _onException;
    private bool _isExecuting;

    public AsyncRelayCommand(
        Func<T?, Task> executeAsync,
        Predicate<T?>? canExecute = null,
        Action<Exception>? onException = null)
    {
        _executeAsync = executeAsync;
        _canExecute = canExecute;
        _onException = onException;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        !_isExecuting && (_canExecute?.Invoke(parameter is T typed ? typed : default) ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _isExecuting = true;
        RaiseCanExecuteChanged();
        try
        {
            await _executeAsync(parameter is T typed ? typed : default);
        }
        catch (Exception ex)
        {
            _onException?.Invoke(ex);
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AiVoiceCardViewModel : ObservableObject
{
    private bool _isDownloaded;
    private bool _isSelected;

    public AiVoiceCardViewModel(AiVoiceModelInfo model, bool isSelected = false)
    {
        Model = model;
        _isDownloaded = model.IsDownloaded;
        _isSelected = isSelected;
    }

    public AiVoiceModelInfo Model { get; private set; }

    public string Id => Model.Id;
    public string DisplayName => Model.DisplayName;
    public string CategorySubtitle => Model.CategorySubtitle;
    public double RecommendedPitchSemitones => Model.RecommendedPitchSemitones;
    public bool IsBuiltIn => Model.IsBuiltIn;

    public string NativeSampleRateText =>
        Model.NativeSampleRateHz >= 48000
            ? "48 kHz HD"
            : $"{Model.NativeSampleRateHz / 1000} kHz";

    public string RecommendedPitchHint =>
        Math.Abs(RecommendedPitchSemitones) < 0.05
            ? "0 st"
            : $"{RecommendedPitchSemitones:+0;-0;0} st";

    public bool IsDownloaded
    {
        get => _isDownloaded;
        private set
        {
            if (SetProperty(ref _isDownloaded, value))
            {
                OnPropertyChanged(nameof(StatusBadgeText));
                OnPropertyChanged(nameof(CanDelete));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string StatusBadgeText =>
        IsDownloaded
            ? "✓ Ready (Offline)"
            : $"⬇ Download ({Model.SizeDisplayMb})";

    public bool CanDelete => IsDownloaded;

    public void RefreshFromModel(AiVoiceModelInfo updatedModel)
    {
        Model = updatedModel;
        IsDownloaded = updatedModel.IsDownloaded;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(CategorySubtitle));
        OnPropertyChanged(nameof(NativeSampleRateText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(CanDelete));
    }
}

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
    private readonly string _idleHardwareSummaryBadge;
    private SavedAudioCustomizerState _savedState;
    private bool _suppressUpdates;
    private bool _hasInitialized;

    private string _engineStatusBadge = "Audio DSP Engine Ready";
    private string _statusMessage = "Select any speaker/headphone for per-device 10-band EQ, or use Mic Tuning & Voice Changer for instant Discord & Local AI voice effects.";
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

    // ── Local AI Voice Changer (RVC v2 ONNX DirectML GPU) State ───────────────────
    private bool _useAiVoiceMode;
    private string _gpuHardwareBadge;
    private AiVoiceCardViewModel? _selectedAiVoiceCard;
    private double _aiPitchShiftSemitones = 12.0;
    private double _aiNoiseGateDb = -52.0;
    private AiComputeBackendOption _selectedComputeBackendOption;
    private AiVoiceStreamingMethod _selectedStreamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola;
    private AiStreamingMethodOption _selectedStreamingMethodOption;
    private int _selectedSubTabIndex;
    private bool _lastBadgeWasAiActive;
    private string _lastBadgeProvider = string.Empty;
    private string _lastBadgeDevice = string.Empty;
    private double _lastBadgeInferenceMs = -1.0;
    private double _lastBadgeHopBudgetMs = -1.0;
    private AiVoiceStreamingMethod? _lastBadgeStreamingMethod;
    private AiComputeBackend? _lastBadgeIdleBackend;
    private bool _isDownloadingAiModel;
    private double _aiDownloadPercent;
    private string _aiDownloadStatusText = string.Empty;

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

    public IReadOnlyList<AiComputeBackendOption> ComputeBackendOptions { get; } =
    [
        new("Auto GPU (NVIDIA / AMD DirectML)", AiComputeBackend.AutoGpu),
        new("Discrete GPU Only (DirectML)", AiComputeBackend.DirectMlDiscreteGpu),
        new("CPU Only (Low-VRAM Mode)", AiComputeBackend.CpuOnly)
    ];

    public IReadOnlyList<AiStreamingMethodOption> StreamingMethodOptions { get; } =
    [
        new(
            AiVoiceStreamingMethod.MethodA_LowLatencySola,
            "Method A",
            "Method A — Fast Low-Latency (~115 ms)",
            "60 ms causal SOLA + speech-gated fast AGC + 300 ms sentence-tail hangover — snappiest conversational latency.",
            "~115 ms"),
        new(
            AiVoiceStreamingMethod.MethodB_LookaheadContextHd,
            "Method B",
            "Method B — High-Context Lookahead (~210 ms)",
            "50 ms future-phoneme lookahead + 960 ms feature cache + F0 gap-bridging — smoothest natural vocal tone.",
            "~210 ms"),
        new(
            AiVoiceStreamingMethod.MethodC_HybridConsonantExpander,
            "Method C",
            "Method C — Crisp Consonants & Soft-Expander (~150 ms)",
            "Delay-aligned >3.2 kHz fricative clarity + 3:1 soft-knee downward expander — crispest 's/t/k' & breathy endings.",
            "~150 ms")
    ];

    public SoundCustomizerViewModel(MainViewModel main)
    {
        _main = main;
        _savedState = SoundCustomizerService.LoadState();
        _autoSwitchDefaultMicForDiscord = _savedState.AutoSwitchDefaultMicForDiscord;
        _isApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();

        _idleHardwareSummaryBadge = SafeGetHardwareSummaryBadge();
        _gpuHardwareBadge = _idleHardwareSummaryBadge;
        _selectedComputeBackendOption = ComputeBackendOptions[0];
        _selectedStreamingMethodOption = StreamingMethodOptions[0];
        _lastBadgeIdleBackend = _selectedComputeBackendOption.Backend;
        _main.PropertyChanged += OnMainPropertyChanged;

        Speakers = [];
        Microphones = [];
        AiVoiceCards = [];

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
            if (!ShouldRunMeterTimer())
            {
                _meterTimer.Stop();
                if (!IsMicMonitoring && !IsDiscordRoutingActive && LiveVoiceMeterPercent != 0.0)
                {
                    LiveVoiceMeterPercent = 0.0;
                }
                return;
            }

            float peak = _service.CurrentVoicePeakLevel;
            double nextPercent = peak < 1e-4f ? 0.0 : Math.Round(Math.Clamp(peak * 135.0, 0.0, 100.0), 1);
            if (Math.Abs(_liveVoiceMeterPercent - nextPercent) >= 0.05 || (nextPercent == 0.0 && _liveVoiceMeterPercent != 0.0))
            {
                LiveVoiceMeterPercent = nextPercent;
            }
            RefreshGpuHardwareBadge();
        };

        RefreshDevicesCommand = new RelayCommand(RefreshAudioDevices);
        RepairAudioCommand = new AsyncRelayCommand(RepairAudioAsync, () => !_main.IsBusy && !IsDownloadingAiModel, _main.HandleUnhandledError);
        CreateVirtualMicCommand = new AsyncRelayCommand(CreateVirtualMicOnlyAsync, () => !_main.IsBusy && !IsDownloadingAiModel && !IsVirtualMicInstalled, _main.HandleUnhandledError);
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

        SwitchToDspVoicesCommand = new RelayCommand(() => UseAiVoiceMode = false);
        SwitchToAiVoicesCommand = new RelayCommand(() => UseAiVoiceMode = true);
        SelectAiStreamingMethodCommand = new RelayCommand(p =>
        {
            if (p is AiStreamingMethodOption opt)
            {
                SelectedStreamingMethod = opt.Method;
            }
            else if (p is AiVoiceStreamingMethod method)
            {
                SelectedStreamingMethod = method;
            }
            else if (p is string raw)
            {
                if (Enum.TryParse<AiVoiceStreamingMethod>(raw, ignoreCase: true, out var parsedEnum))
                {
                    SelectedStreamingMethod = parsedEnum;
                }
                else if (raw.Equals("A", StringComparison.OrdinalIgnoreCase) || raw == "0")
                {
                    SelectedStreamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola;
                }
                else if (raw.Equals("B", StringComparison.OrdinalIgnoreCase) || raw == "1")
                {
                    SelectedStreamingMethod = AiVoiceStreamingMethod.MethodB_LookaheadContextHd;
                }
                else if (raw.Equals("C", StringComparison.OrdinalIgnoreCase) || raw == "2")
                {
                    SelectedStreamingMethod = AiVoiceStreamingMethod.MethodC_HybridConsonantExpander;
                }
            }
        });

        SelectOrDownloadAiVoiceCommand = new AsyncRelayCommand<AiVoiceCardViewModel>(
            SelectOrDownloadAiVoiceAsync,
            card => card is not null && !_main.IsBusy && !IsDownloadingAiModel,
            _main.HandleUnhandledError);

        SetQuickAiPitchCommand = new RelayCommand(p =>
        {
            if (p is string raw &&
                double.TryParse(raw.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out var st))
            {
                AiPitchShiftSemitones = st;
                StatusMessage = $"AI Vocal Pitch set to {AiPitchShiftSemitones:+0.0;-0.0;0.0} semitones.";
            }
        });

        ImportCustomAiModelCommand = new AsyncRelayCommand(
            ImportCustomAiModelAsync,
            () => !_main.IsBusy && !IsDownloadingAiModel,
            _main.HandleUnhandledError);

        DeleteSelectedAiModelCommand = new RelayCommand(
            DeleteSelectedAiModel,
            () => !_main.IsBusy && !IsDownloadingAiModel && SelectedAiVoiceCard is { CanDelete: true });

        OpenAiVoicesFolderCommand = new RelayCommand(OpenAiVoicesFolder);

        ToggleMicMonitorCommand = new AsyncRelayCommand(
            ToggleMicMonitorAsync,
            () => SelectedMic is not null && !_main.IsBusy && !IsDownloadingAiModel,
            _main.HandleUnhandledError);

        ToggleDiscordRouteCommand = new AsyncRelayCommand(
            ToggleDiscordRouteAsync,
            () => SelectedMic is not null && !_main.IsBusy && !IsDownloadingAiModel,
            _main.HandleUnhandledError);

        OpenEqualizerApoWebsiteCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("https://equalizerapo.com/") { UseShellExecute = true }); } catch { }
        });

        RefreshAiVoiceCards("lana");
    }

    public ObservableCollection<AudioEndpointInfo> Speakers { get; }
    public ObservableCollection<AudioEndpointInfo> Microphones { get; }
    public ObservableCollection<EqBandViewModel> EqBands { get; }
    public ObservableCollection<AiVoiceCardViewModel> AiVoiceCards { get; }

    public RelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand RepairAudioCommand { get; }
    public AsyncRelayCommand CreateVirtualMicCommand { get; }
    public RelayCommand OpenDeviceSelectorCommand { get; }
    public RelayCommand ResetSpeakerFlatCommand { get; }
    public RelayCommand ApplySpeakerPresetCommand { get; }
    public RelayCommand ApplyMicStudioPresetCommand { get; }
    public RelayCommand ApplyVoiceEffectCommand { get; }
    public RelayCommand SwitchToDspVoicesCommand { get; }
    public RelayCommand SwitchToAiVoicesCommand { get; }
    public RelayCommand SelectAiStreamingMethodCommand { get; }
    public AsyncRelayCommand<AiVoiceCardViewModel> SelectOrDownloadAiVoiceCommand { get; }
    public RelayCommand SetQuickAiPitchCommand { get; }
    public AsyncRelayCommand ImportCustomAiModelCommand { get; }
    public RelayCommand DeleteSelectedAiModelCommand { get; }
    public RelayCommand OpenAiVoicesFolderCommand { get; }
    public AsyncRelayCommand ToggleMicMonitorCommand { get; }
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

    // ── Local AI Voice Changer Bindings ───────────────────────────────────────────

    public bool UseAiVoiceMode
    {
        get => _useAiVoiceMode;
        set
        {
            if (SetProperty(ref _useAiVoiceMode, value) && !_suppressUpdates)
            {
                PushVoiceParamsAndSave();
                RefreshGpuHardwareBadge();

                if (value)
                {
                    if (SelectedAiVoiceCard is { } card)
                    {
                        bool ready = IsModelAndSharedBaseReadyOnDisk(card.Id);
                        StatusMessage = ready
                            ? (IsVoiceEngineRunning
                                ? $"Switched live stream to Local AI Voice '{card.DisplayName}'!"
                                : $"Local AI Voice '{card.DisplayName}' ready offline — click 'Hear My Mic' or 'Stream Voice to Discord'!")
                            : $"Local AI Voice mode selected — click '{card.DisplayName}' (or 'Hear My Mic') to download once ({card.Model.SizeDisplayMb} + shared base) for 100% offline GPU voice conversion.";
                    }
                }
                else
                {
                    StatusMessage = IsVoiceEngineRunning
                        ? $"Switched live stream to Instant C# DSP ('{ActiveVoiceEffectLabel}')."
                        : $"Instant C# DSP Voice Effects selected ('{ActiveVoiceEffectLabel}').";
                }
            }
        }
    }

    public string GpuHardwareBadge
    {
        get => _gpuHardwareBadge;
        private set => SetProperty(ref _gpuHardwareBadge, value);
    }

    public AiVoiceCardViewModel? SelectedAiVoiceCard
    {
        get => _selectedAiVoiceCard;
        set
        {
            if (SetProperty(ref _selectedAiVoiceCard, value))
            {
                foreach (var card in AiVoiceCards)
                {
                    card.IsSelected = ReferenceEquals(card, value);
                }

                DeleteSelectedAiModelCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public double AiPitchShiftSemitones
    {
        get => _aiPitchShiftSemitones;
        set
        {
            var snapped = Math.Round(Math.Clamp(value, -24.0, 24.0) * 2.0, MidpointRounding.AwayFromZero) / 2.0;
            if (SetProperty(ref _aiPitchShiftSemitones, snapped) && !_suppressUpdates)
            {
                PushVoiceParamsAndSave();
            }
        }
    }

    public double AiNoiseGateDb
    {
        get => _aiNoiseGateDb;
        set
        {
            var clamped = Math.Round(Math.Clamp(value, -65.0, -25.0), 1);
            if (SetProperty(ref _aiNoiseGateDb, clamped) && !_suppressUpdates)
            {
                PushVoiceParamsAndSave();
            }
        }
    }

    public AiComputeBackendOption SelectedComputeBackendOption
    {
        get => _selectedComputeBackendOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedComputeBackendOption, value) && !_suppressUpdates)
            {
                PushVoiceParamsAndSave();
                RefreshGpuHardwareBadge();
                StatusMessage = $"AI Compute Backend set to '{value.Label}'.";
            }
        }
    }

    public AiVoiceStreamingMethod SelectedStreamingMethod
    {
        get => _selectedStreamingMethod;
        set
        {
            if (SetProperty(ref _selectedStreamingMethod, value))
            {
                _selectedStreamingMethodOption = StreamingMethodOptions.FirstOrDefault(o => o.Method == value)
                                                 ?? StreamingMethodOptions[0];
                OnPropertyChanged(nameof(SelectedStreamingMethodOption));
                OnPropertyChanged(nameof(IsMethodASelected));
                OnPropertyChanged(nameof(IsMethodBSelected));
                OnPropertyChanged(nameof(IsMethodCSelected));

                if (!_suppressUpdates)
                {
                    PushVoiceParamsAndSave();
                    RefreshGpuHardwareBadge();
                    StatusMessage = IsVoiceEngineRunning
                        ? $"Live AI Streaming Engine hot-swapped to {_selectedStreamingMethodOption.OptionTitle}!"
                        : $"AI Streaming Engine set to {_selectedStreamingMethodOption.OptionTitle}.";
                }
            }
        }
    }

    public AiStreamingMethodOption SelectedStreamingMethodOption
    {
        get => _selectedStreamingMethodOption;
        set
        {
            if (value is not null)
            {
                SelectedStreamingMethod = value.Method;
            }
        }
    }

    public bool IsMethodASelected => _selectedStreamingMethod == AiVoiceStreamingMethod.MethodA_LowLatencySola;
    public bool IsMethodBSelected => _selectedStreamingMethod == AiVoiceStreamingMethod.MethodB_LookaheadContextHd;
    public bool IsMethodCSelected => _selectedStreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander;

    public int SelectedSubTabIndex
    {
        get => _selectedSubTabIndex;
        set
        {
            if (SetProperty(ref _selectedSubTabIndex, value))
            {
                UpdateMeterTimerState();
            }
        }
    }

    public bool IsDownloadingAiModel
    {
        get => _isDownloadingAiModel;
        private set
        {
            if (SetProperty(ref _isDownloadingAiModel, value))
            {
                RefreshCommandStates();
            }
        }
    }

    public double AiDownloadPercent
    {
        get => _aiDownloadPercent;
        private set => SetProperty(ref _aiDownloadPercent, value);
    }

    public string AiDownloadStatusText
    {
        get => _aiDownloadStatusText;
        private set => SetProperty(ref _aiDownloadStatusText, value);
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
        if (!_hasInitialized)
        {
            _hasInitialized = true;
            RefreshAudioDevices();
        }
        UpdateMeterTimerState();
    }

    public void RefreshCommandStates()
    {
        RepairAudioCommand.RaiseCanExecuteChanged();
        CreateVirtualMicCommand.RaiseCanExecuteChanged();
        ToggleMicMonitorCommand.RaiseCanExecuteChanged();
        ToggleDiscordRouteCommand.RaiseCanExecuteChanged();
        SelectOrDownloadAiVoiceCommand.RaiseCanExecuteChanged();
        ImportCustomAiModelCommand.RaiseCanExecuteChanged();
        DeleteSelectedAiModelCommand.RaiseCanExecuteChanged();
    }

    public void RefreshAudioDevices()
    {
        IsApoInstalled = SoundCustomizerService.IsEqualizerApoInstalled();
        var prevSpeakerGuid = SelectedSpeaker?.EndpointGuid;
        var prevMicGuid = SelectedMic?.EndpointGuid;

        RefreshAiVoiceCards(SelectedAiVoiceCard?.Id);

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
            : $"Live DSP & Local AI Voice Ready ({virtStatus}) • Speaker EQ requires Equalizer APO";
    }

    public void RefreshAiVoiceCards(string? preferredVoiceId = null)
    {
        var targetId = string.IsNullOrWhiteSpace(preferredVoiceId)
            ? (SelectedAiVoiceCard?.Id ?? "lana")
            : preferredVoiceId;

        var models = _service.AiVoiceCatalog.GetAllVoiceModels();
        AiVoiceCards.Clear();
        foreach (var m in models)
        {
            AiVoiceCards.Add(new AiVoiceCardViewModel(m));
        }

        SelectedAiVoiceCard = AiVoiceCards.FirstOrDefault(c => c.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase))
                              ?? AiVoiceCards.FirstOrDefault();

        DeleteSelectedAiModelCommand?.RaiseCanExecuteChanged();
    }

    private void RefreshGpuHardwareBadge()
    {
        if (_service.IsAiVoiceActive && _service.CurrentAiDiagnostics is { } diag)
        {
            double roundedMs = Math.Round(diag.LastInferenceMs, 0);
            double roundedBudgetMs = Math.Round(diag.HopBudgetMs, 0);

            if (_lastBadgeWasAiActive &&
                _lastBadgeStreamingMethod == diag.StreamingMethod &&
                string.Equals(_lastBadgeProvider, diag.ActiveExecutionProvider, StringComparison.Ordinal) &&
                string.Equals(_lastBadgeDevice, diag.ActiveDeviceName, StringComparison.Ordinal) &&
                _lastBadgeInferenceMs == roundedMs &&
                _lastBadgeHopBudgetMs == roundedBudgetMs)
            {
                return;
            }

            _lastBadgeWasAiActive = true;
            _lastBadgeStreamingMethod = diag.StreamingMethod;
            _lastBadgeProvider = diag.ActiveExecutionProvider;
            _lastBadgeDevice = diag.ActiveDeviceName;
            _lastBadgeInferenceMs = roundedMs;
            _lastBadgeHopBudgetMs = roundedBudgetMs;
            _lastBadgeIdleBackend = null;

            GpuHardwareBadge = $"{diag.ActiveExecutionProvider}: {diag.ActiveDeviceName} • {roundedMs:0} ms / {roundedBudgetMs:0} ms hop";
            return;
        }

        var idleBackend = SelectedComputeBackendOption.Backend;
        if (!_lastBadgeWasAiActive && _lastBadgeIdleBackend == idleBackend)
        {
            return;
        }

        _lastBadgeWasAiActive = false;
        _lastBadgeStreamingMethod = null;
        _lastBadgeIdleBackend = idleBackend;
        _lastBadgeProvider = string.Empty;
        _lastBadgeDevice = string.Empty;
        _lastBadgeInferenceMs = -1.0;
        _lastBadgeHopBudgetMs = -1.0;

        GpuHardwareBadge = idleBackend == AiComputeBackend.CpuOnly
            ? "CPU Mode Selected (Low-VRAM ONNX)"
            : _idleHardwareSummaryBadge;
    }

    private static string SafeGetHardwareSummaryBadge()
    {
        try
        {
            return DxgiAdapterHelper.GetHardwareSummaryBadge();
        }
        catch
        {
            return "CPU Mode (Multi-Thread ONNX)";
        }
    }

    private bool IsModelAndSharedBaseReadyOnDisk(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            return false;
        }

        return _service.AiVoiceCatalog.TryResolveReadyModelPaths(
                   voiceId,
                   out _,
                   out _,
                   out var swiftPath,
                   out _) &&
               !string.IsNullOrWhiteSpace(swiftPath);
    }

    private async Task<bool> EnsureAiModelDownloadedIfNeededAsync(string voiceId, string displayName)
    {
        if (IsModelAndSharedBaseReadyOnDisk(voiceId))
        {
            RefreshAiVoiceCards(voiceId);
            return true;
        }

        bool succeeded = false;
        IsDownloadingAiModel = true;
        AiDownloadPercent = 0;
        AiDownloadStatusText = $"Preparing download for '{displayName}'...";

        try
        {
            await _main.ExecuteManagedOperationAsync($"Downloading Local AI Voice '{displayName}'", async ct =>
            {
                var progress = new Progress<AiVoiceDownloadProgress>(p =>
                {
                    _main.RunOnUiThread(() =>
                    {
                        AiDownloadPercent = Math.Round(p.Percent, 1);
                        double mbDone = p.BytesReceived / (1024.0 * 1024.0);
                        double mbTotal = p.TotalBytes / (1024.0 * 1024.0);
                        AiDownloadStatusText = p.TotalBytes > 0
                            ? $"{p.StageLabel} — {p.Percent:0}% ({mbDone:0.0} / {mbTotal:0.0} MB)"
                            : p.StageLabel;
                        _main.SetStatusPhase(p.StageLabel, AiDownloadStatusText);
                    });
                });

                await _service.AiVoiceCatalog.EnsureModelAndBaseReadyAsync(voiceId, progress, ct);
                succeeded = true;
            });
        }
        finally
        {
            IsDownloadingAiModel = false;
            RefreshAiVoiceCards(voiceId);
            RefreshCommandStates();
        }

        return succeeded && _service.AiVoiceCatalog.TryResolveReadyModelPaths(voiceId, out _, out _, out _, out _);
    }

    private async Task<bool> EnsureSelectedAiVoiceReadyBeforeStreamAsync()
    {
        var card = SelectedAiVoiceCard ?? AiVoiceCards.FirstOrDefault();
        if (card is null)
        {
            StatusMessage = "No AI voice model available in catalog.";
            return false;
        }

        if (SelectedAiVoiceCard is null)
        {
            SelectedAiVoiceCard = card;
        }

        if (IsModelAndSharedBaseReadyOnDisk(card.Id))
        {
            return true;
        }

        bool ok = await EnsureAiModelDownloadedIfNeededAsync(card.Id, card.DisplayName);
        if (!ok)
        {
            StatusMessage = $"AI Voice '{card.DisplayName}' download was cancelled or incomplete.";
        }
        return ok;
    }

    private async Task SelectOrDownloadAiVoiceAsync(AiVoiceCardViewModel? card)
    {
        if (card is null || _main.IsBusy || IsDownloadingAiModel)
        {
            return;
        }

        bool isDifferentVoice = SelectedAiVoiceCard is null ||
                                !SelectedAiVoiceCard.Id.Equals(card.Id, StringComparison.OrdinalIgnoreCase);

        _suppressUpdates = true;
        try
        {
            _useAiVoiceMode = true;
            SelectedAiVoiceCard = card;
            if (isDifferentVoice)
            {
                _aiPitchShiftSemitones = Math.Round(
                    Math.Clamp(card.RecommendedPitchSemitones, -24.0, 24.0) * 2.0,
                    MidpointRounding.AwayFromZero) / 2.0;
                OnPropertyChanged(nameof(AiPitchShiftSemitones));
            }
            OnPropertyChanged(nameof(UseAiVoiceMode));
        }
        finally
        {
            _suppressUpdates = false;
        }

        ScheduleLiveApply();

        if (!card.IsDownloaded || !IsModelAndSharedBaseReadyOnDisk(card.Id))
        {
            bool downloaded = await EnsureAiModelDownloadedIfNeededAsync(card.Id, card.DisplayName);
            if (!downloaded)
            {
                StatusMessage = $"Could not finish downloading '{card.DisplayName}'.";
                return;
            }
        }

        var activeCard = SelectedAiVoiceCard ?? card;
        ScheduleLiveApply();

        if (IsMicMonitoring || IsDiscordRoutingActive)
        {
            RestartOrStopVoiceStream(IsMicMonitoring, IsDiscordRoutingActive);
        }
        else
        {
            StatusMessage = $"AI Voice '{activeCard.DisplayName}' ready offline ({activeCard.NativeSampleRateText}, pitch {AiPitchShiftSemitones:+0.0;-0.0;0.0} st) — click 'Hear My Mic' or 'Stream Voice to Discord'!";
        }
    }

    private async Task ImportCustomAiModelAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Custom RVC ONNX Voice Model",
            Filter = "ONNX RVC Voice Model (*.onnx)|*.onnx",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return;
        }

        var imported = _service.AiVoiceCatalog.ImportCustomOnnxModel(dlg.FileName);

        _suppressUpdates = true;
        try
        {
            _useAiVoiceMode = true;
            RefreshAiVoiceCards(imported.Id);
            _aiPitchShiftSemitones = imported.RecommendedPitchSemitones;
            OnPropertyChanged(nameof(UseAiVoiceMode));
            OnPropertyChanged(nameof(AiPitchShiftSemitones));
        }
        finally
        {
            _suppressUpdates = false;
        }

        bool ready = await EnsureAiModelDownloadedIfNeededAsync(imported.Id, imported.DisplayName);
        ScheduleLiveApply();

        if (!ready)
        {
            StatusMessage = $"Imported '{imported.DisplayName}', but required shared ContentVec base model download did not finish.";
            return;
        }

        if (IsMicMonitoring || IsDiscordRoutingActive)
        {
            RestartOrStopVoiceStream(IsMicMonitoring, IsDiscordRoutingActive);
        }
        else
        {
            StatusMessage = $"Imported & verified '{imported.DisplayName}' — ready for 100% offline GPU voice conversion!";
        }
    }

    private void DeleteSelectedAiModel()
    {
        var target = SelectedAiVoiceCard;
        if (target is null || !target.CanDelete)
        {
            return;
        }

        if ((IsMicMonitoring || IsDiscordRoutingActive) && UseAiVoiceMode)
        {
            StopAllVoiceStreaming();
        }

        bool deleted = _service.AiVoiceCatalog.DeleteVoiceModel(target.Id);
        RefreshAiVoiceCards(target.IsBuiltIn ? target.Id : null);
        ScheduleLiveApply();

        StatusMessage = deleted
            ? $"Deleted downloaded model file for '{target.DisplayName}'."
            : $"Model file for '{target.DisplayName}' was already removed.";
    }

    private void OpenAiVoicesFolder()
    {
        try
        {
            var root = AiVoiceModelCatalogService.GetDefaultRootDirectory();
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open AI voices folder: {ex.Message}";
        }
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
            _useAiVoiceMode = false;
            _activeVoiceEffect = fx.Kind;
            _voicePitchSemitones = fx.PitchSemitones;
            _voiceAutoTunePercent = fx.AutoTunePercent;
            _voiceRingModPercent = fx.RingModPercent;
            _voiceVibratoPercent = fx.VibratoPercent;
            _voiceCrushPercent = fx.CrushPercent;
            _voiceEchoPercent = fx.EchoPercent;

            OnPropertyChanged(nameof(UseAiVoiceMode));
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
        RefreshGpuHardwareBadge();
        StatusMessage = IsMicMonitoring || IsDiscordRoutingActive
            ? $"Switched live voice effect to '{fx.Label}'!"
            : $"Selected '{fx.Label}' — click 'Hear My Mic' to listen or 'Stream Voice to Discord' to go live!";
    }

    private async Task ToggleMicMonitorAsync()
    {
        if (SelectedMic is null) return;
        var wantMonitor = !IsMicMonitoring;

        if (wantMonitor && UseAiVoiceMode)
        {
            if (!await EnsureSelectedAiVoiceReadyBeforeStreamAsync())
            {
                return;
            }
        }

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

        if (UseAiVoiceMode)
        {
            if (!await EnsureSelectedAiVoiceReadyBeforeStreamAsync())
            {
                return;
            }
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
        RefreshGpuHardwareBadge();
        StatusMessage = msg;
    }

    private void StopAllVoiceStreaming()
    {
        _service.StopLiveVoiceEngine();
        IsMicMonitoring = false;
        IsDiscordRoutingActive = false;
        LiveVoiceMeterPercent = 0;
        RefreshGpuHardwareBadge();
    }

    private bool ShouldRunMeterTimer() =>
        (IsMicMonitoring || IsDiscordRoutingActive) &&
        _main.IsSoundCustomizerView &&
        _selectedSubTabIndex == 1;

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSoundCustomizerView))
        {
            UpdateMeterTimerState();
        }
    }

    private void UpdateMeterTimerState()
    {
        if (ShouldRunMeterTimer())
        {
            RefreshGpuHardwareBadge();
            if (!_meterTimer.IsEnabled) _meterTimer.Start();
        }
        else
        {
            _meterTimer.Stop();
            if (!IsMicMonitoring && !IsDiscordRoutingActive)
            {
                if (LiveVoiceMeterPercent != 0.0)
                {
                    LiveVoiceMeterPercent = 0.0;
                }
                RefreshGpuHardwareBadge();
            }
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
        AutoTuneSnapPercent: VoiceAutoTunePercent,
        UseAiVoiceChanger: UseAiVoiceMode,
        SelectedAiVoiceId: SelectedAiVoiceCard?.Id ?? "lana",
        AiPitchShiftSemitones: AiPitchShiftSemitones,
        AiNoiseGateDb: AiNoiseGateDb,
        AiComputePreference: SelectedComputeBackendOption.Backend,
        AiStreamingMethod: SelectedStreamingMethod);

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

            _useAiVoiceMode = prof.UseAiVoiceChanger;
            _aiPitchShiftSemitones = Math.Round(
                Math.Clamp(prof.AiPitchShiftSemitones, -24.0, 24.0) * 2.0,
                MidpointRounding.AwayFromZero) / 2.0;
            _aiNoiseGateDb = Math.Round(Math.Clamp(prof.AiNoiseGateDb, -65.0, -25.0), 1);
            _selectedComputeBackendOption = ComputeBackendOptions.FirstOrDefault(o => o.Backend == prof.AiComputePreference)
                                            ?? ComputeBackendOptions[0];
            _selectedStreamingMethod = prof.AiStreamingMethod;
            _selectedStreamingMethodOption = StreamingMethodOptions.FirstOrDefault(o => o.Method == _selectedStreamingMethod)
                                             ?? StreamingMethodOptions[0];

            var targetAiId = string.IsNullOrWhiteSpace(prof.SelectedAiVoiceId) ? "lana" : prof.SelectedAiVoiceId;
            SelectedAiVoiceCard = AiVoiceCards.FirstOrDefault(c => c.Id.Equals(targetAiId, StringComparison.OrdinalIgnoreCase))
                                  ?? AiVoiceCards.FirstOrDefault();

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
            OnPropertyChanged(nameof(UseAiVoiceMode));
            OnPropertyChanged(nameof(AiPitchShiftSemitones));
            OnPropertyChanged(nameof(AiNoiseGateDb));
            OnPropertyChanged(nameof(SelectedComputeBackendOption));
            OnPropertyChanged(nameof(SelectedStreamingMethod));
            OnPropertyChanged(nameof(SelectedStreamingMethodOption));
            OnPropertyChanged(nameof(IsMethodASelected));
            OnPropertyChanged(nameof(IsMethodBSelected));
            OnPropertyChanged(nameof(IsMethodCSelected));
            RefreshGpuHardwareBadge();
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
        _main.PropertyChanged -= OnMainPropertyChanged;
        _applyDebounceTimer.Stop();
        _meterTimer.Stop();
        _service.Dispose();
    }
}
