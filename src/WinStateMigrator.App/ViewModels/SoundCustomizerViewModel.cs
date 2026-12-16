using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.App.Views;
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

public sealed class SpeakerPresetChipViewModel : ObservableObject
{
    private bool _isSelected;

    public SpeakerPresetChipViewModel(SpeakerPresetOption option, bool isSelected = false)
    {
        Option = option;
        _isSelected = isSelected;
    }

    public SpeakerPresetOption Option { get; }
    public string Name => Option.Name;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SavedSpeakerPresetChipViewModel : ObservableObject
{
    private bool _isSelected;
    private readonly bool _isStartupForCurrentDevice;

    public SavedSpeakerPresetChipViewModel(
        SavedSpeakerDevicePreset preset,
        bool isSelected = false,
        bool isStartupForCurrentDevice = false)
    {
        Preset = preset;
        _isSelected = isSelected;
        _isStartupForCurrentDevice = isStartupForCurrentDevice;
    }

    public SavedSpeakerDevicePreset Preset { get; }
    public string Id => Preset.Id;
    public string PresetName => Preset.PresetName;
    public bool IsShared => Preset.SharedAcrossAllSpeakers;
    public bool IsStartupDefault => _isStartupForCurrentDevice;

    public string DisplayChipLabel => _isStartupForCurrentDevice
        ? (Preset.SharedAcrossAllSpeakers ? $"⚡ {Preset.PresetName} (All • Boot)" : $"⚡ {Preset.PresetName} (Boot)")
        : (Preset.SharedAcrossAllSpeakers ? $"★ {Preset.PresetName} (All)" : $"★ {Preset.PresetName}");

    public string TooltipText
    {
        get
        {
            var scope = Preset.SharedAcrossAllSpeakers
                ? "shared across all speakers"
                : $"for {Preset.DeviceName}";
            return _isStartupForCurrentDevice
                ? $"⚡ Windows Boot Default preset '{Preset.PresetName}' ({scope}) — applied automatically when Windows turns on"
                : $"Saved preset '{Preset.PresetName}' ({scope})";
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class MicStudioPresetChipViewModel : ObservableObject
{
    private bool _isSelected;

    public MicStudioPresetChipViewModel(MicStudioPresetOption option, bool isSelected = false)
    {
        Option = option;
        _isSelected = isSelected;
    }

    public MicStudioPresetOption Option { get; }
    public string Name => Option.Name;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class VoiceEffectChipViewModel : ObservableObject
{
    private bool _isSelected;

    public VoiceEffectChipViewModel(VoiceEffectCardOption option, bool isSelected = false)
    {
        Option = option;
        _isSelected = isSelected;
    }

    public VoiceEffectCardOption Option { get; }
    public string Label => Option.Label;
    public string Subtitle => Option.Subtitle;
    public VoiceEffectPresetKind Kind => Option.Kind;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SavedMicPresetChipViewModel : ObservableObject
{
    private bool _isSelected;
    private readonly bool _isStartupForCurrentDevice;

    public SavedMicPresetChipViewModel(
        SavedMicDevicePreset preset,
        bool isSelected = false,
        bool isStartupForCurrentDevice = false)
    {
        Preset = preset;
        _isSelected = isSelected;
        _isStartupForCurrentDevice = isStartupForCurrentDevice;
    }

    public SavedMicDevicePreset Preset { get; }
    public string Id => Preset.Id;
    public string PresetName => Preset.PresetName;
    public bool IsShared => Preset.SharedAcrossAllMics;
    public bool IsStartupDefault => _isStartupForCurrentDevice;

    public string DisplayChipLabel => _isStartupForCurrentDevice
        ? (Preset.SharedAcrossAllMics ? $"⚡ {Preset.PresetName} (All • Boot)" : $"⚡ {Preset.PresetName} (Boot)")
        : (Preset.SharedAcrossAllMics ? $"★ {Preset.PresetName} (All)" : $"★ {Preset.PresetName}");

    public string TooltipText
    {
        get
        {
            var mode = Preset.UseAiVoiceChanger
                ? $"AI Voice ({Preset.SelectedAiVoiceId ?? "lana"}, {Preset.AiPitchShiftSemitones:+0.0;-0.0;0.0} st)"
                : $"DSP FX ({Preset.VoiceEffect})";
            var scope = Preset.SharedAcrossAllMics ? "All Microphones" : Preset.DeviceName;
            var prefix = _isStartupForCurrentDevice ? "⚡ Windows Boot Default mic preset" : "Saved mic preset";
            return $"{prefix} '{Preset.PresetName}' for {scope} • Studio: {Preset.StudioPresetName} • {mode}";
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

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
    private readonly DispatcherTimer _liveDspDebounceTimer;
    private readonly DispatcherTimer _diskSaveDebounceTimer;
    private readonly DispatcherTimer _meterTimer;
    private readonly string _idleHardwareSummaryBadge;
    private SavedAudioCustomizerState _savedState;
    private bool _suppressUpdates;
    private bool _hasInitialized;
    private bool _isAutoHooking;
    private bool _isRefreshingDevices;
    private bool _stateSaveDirty;

    private string _engineStatusBadge = "WAOM Built-In Audio Engine Ready";
    private string _statusMessage = "100% Self-Contained Audio Studio: Select any Speaker or Microphone to tune EQ, save custom per-device presets, or stream DSP & Local AI voices.";
    private bool _isApoInstalled;

    // ── Speaker State & Per-Device Saved Presets ──────────────────────────────────
    private AudioEndpointInfo? _selectedSpeaker;
    private bool _isSpeakerEqEnabled;
    private string _activeSpeakerPresetName = "Flat (Pure)";
    private double _speakerPreampDb;
    private double _speakerBassBoostDb;
    private double _speakerClarityDb;
    private string _speakerPresetNameInput = string.Empty;
    private bool _shareSpeakerPresetAcrossDevices;
    private SavedSpeakerPresetChipViewModel? _selectedSavedSpeakerPreset;

    // ── Microphone, Per-Device Saved Presets & Safe C# Voice Changer State ────────
    private AudioEndpointInfo? _selectedMic;
    private VirtualLoopbackPair? _virtualMicPair;
    private bool _autoSwitchDefaultMicForDiscord = true;
    private bool _isMicTuningEnabled;
    private bool _useSystemWideMicApo;
    private string _activeMicStudioPresetName = "Natural Clean";
    private string? _activeSavedMicPresetName;
    private string _micPresetNameInput = string.Empty;
    private bool _shareMicPresetAcrossDevices;
    private SavedMicPresetChipViewModel? _selectedSavedMicPreset;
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
        _isApoInstalled = SoundCustomizerService.IsBuiltInOrSystemApoAvailable();

        _idleHardwareSummaryBadge = SafeGetHardwareSummaryBadge();
        _gpuHardwareBadge = _idleHardwareSummaryBadge;
        _selectedComputeBackendOption = ComputeBackendOptions[0];
        _selectedStreamingMethodOption = StreamingMethodOptions[0];
        _lastBadgeIdleBackend = _selectedComputeBackendOption.Backend;
        _main.PropertyChanged += OnMainPropertyChanged;

        Speakers = [];
        Microphones = [];
        AiVoiceCards = [];
        CurrentSpeakerSavedPresets = [];
        CurrentMicSavedPresets = [];

        BuiltInSpeakerPresetChips = new ObservableCollection<SpeakerPresetChipViewModel>(
            SpeakerPresets.Select(p => new SpeakerPresetChipViewModel(p, p.Name == _activeSpeakerPresetName)));

        BuiltInMicStudioPresetChips = new ObservableCollection<MicStudioPresetChipViewModel>(
            MicStudioPresets.Select(p => new MicStudioPresetChipViewModel(p, p.Name == _activeMicStudioPresetName)));

        VoiceEffectCards = new ObservableCollection<VoiceEffectChipViewModel>(
            VoiceEffectPresets.Select(v => new VoiceEffectChipViewModel(v, v.Kind == _activeVoiceEffect)));

        string[] labels = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        EqBands = new ObservableCollection<EqBandViewModel>(
            SpeakerEqProfile.StandardFrequenciesHz.Select((hz, idx) =>
                new EqBandViewModel(idx, hz, labels[idx], OnSpeakerCurveEdited)));

        _liveDspDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _liveDspDebounceTimer.Tick += (_, _) =>
        {
            _liveDspDebounceTimer.Stop();
            SyncUiProfilesIntoInMemoryState();
            SoundCustomizerService.QueueLiveApoConfigWrite(_savedState);
        };

        _diskSaveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _diskSaveDebounceTimer.Tick += (_, _) =>
        {
            _diskSaveDebounceTimer.Stop();
            _stateSaveDirty = false;
            SyncUiProfilesIntoInMemoryState();
            SoundCustomizerService.QueueSaveStateBackground(_savedState);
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

        RefreshDevicesCommand = new AsyncRelayCommand(
            () => RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: true),
            () => !_isRefreshingDevices,
            _main.HandleUnhandledError);
        RepairAudioCommand = new AsyncRelayCommand(RepairAudioAsync, () => !_main.IsBusy && !IsDownloadingAiModel, _main.HandleUnhandledError);
        CreateVirtualMicCommand = new AsyncRelayCommand(CreateVirtualMicOnlyAsync, () => !_main.IsBusy && !IsDownloadingAiModel && !IsVirtualMicInstalled, _main.HandleUnhandledError);

        ManageEqDevicesCommand = new AsyncRelayCommand(
            OpenManageEqDevicesDialogAsync,
            () => !_main.IsBusy && !IsDownloadingAiModel,
            _main.HandleUnhandledError);
        OpenDeviceSelectorCommand = ManageEqDevicesCommand;

        ResetSpeakerFlatCommand = new RelayCommand(() => ApplySpeakerPreset(SpeakerPresets[0]));
        ApplySpeakerPresetCommand = new RelayCommand(p =>
        {
            if (p is SpeakerPresetChipViewModel chip) ApplySpeakerPreset(chip.Option);
            else if (p is SpeakerPresetOption preset) ApplySpeakerPreset(preset);
        });

        SaveSpeakerDevicePresetCommand = new RelayCommand(
            SaveSpeakerDevicePreset,
            () => SelectedSpeaker is not null);

        ToggleSpeakerStartupPresetCommand = new RelayCommand(
            ToggleSpeakerStartupPreset,
            () => SelectedSpeaker is not null);

        ApplySavedSpeakerPresetCommand = new RelayCommand(p =>
        {
            if (p is SavedSpeakerPresetChipViewModel chip) ApplySavedSpeakerPreset(chip.Preset);
            else if (p is SavedSpeakerDevicePreset preset) ApplySavedSpeakerPreset(preset);
        });

        DeleteSpeakerDevicePresetCommand = new RelayCommand(
            p => DeleteSpeakerDevicePreset(p as SavedSpeakerPresetChipViewModel ?? _selectedSavedSpeakerPreset),
            p => (p as SavedSpeakerPresetChipViewModel ?? _selectedSavedSpeakerPreset) is not null);

        ApplyMicStudioPresetCommand = new RelayCommand(p =>
        {
            if (p is MicStudioPresetChipViewModel chip) ApplyMicStudioPreset(chip.Option);
            else if (p is MicStudioPresetOption preset) ApplyMicStudioPreset(preset);
        });

        ApplyVoiceEffectCommand = new RelayCommand(p =>
        {
            if (p is VoiceEffectChipViewModel chip) ApplyVoiceEffectCard(chip.Option);
            else if (p is VoiceEffectCardOption fx) ApplyVoiceEffectCard(fx);
        });

        SaveMicDevicePresetCommand = new RelayCommand(
            SaveMicDevicePreset,
            () => SelectedMic is not null);

        ToggleMicStartupPresetCommand = new RelayCommand(
            ToggleMicStartupPreset,
            () => SelectedMic is not null);

        ApplySavedMicPresetCommand = new RelayCommand(p =>
        {
            if (p is SavedMicPresetChipViewModel chip) ApplySavedMicPreset(chip.Preset);
            else if (p is SavedMicDevicePreset preset) ApplySavedMicPreset(preset);
        });

        DeleteMicDevicePresetCommand = new RelayCommand(
            p => DeleteMicDevicePreset(p as SavedMicPresetChipViewModel ?? _selectedSavedMicPreset),
            p => (p as SavedMicPresetChipViewModel ?? _selectedSavedMicPreset) is not null);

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

        RefreshAiVoiceCards("lana");
    }

    public ObservableCollection<AudioEndpointInfo> Speakers { get; }
    public ObservableCollection<AudioEndpointInfo> Microphones { get; }
    public ObservableCollection<EqBandViewModel> EqBands { get; }
    public ObservableCollection<AiVoiceCardViewModel> AiVoiceCards { get; }

    public ObservableCollection<SpeakerPresetChipViewModel> BuiltInSpeakerPresetChips { get; }
    public ObservableCollection<SavedSpeakerPresetChipViewModel> CurrentSpeakerSavedPresets { get; }
    public ObservableCollection<MicStudioPresetChipViewModel> BuiltInMicStudioPresetChips { get; }
    public ObservableCollection<VoiceEffectChipViewModel> VoiceEffectCards { get; }
    public ObservableCollection<SavedMicPresetChipViewModel> CurrentMicSavedPresets { get; }

    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand RepairAudioCommand { get; }
    public AsyncRelayCommand CreateVirtualMicCommand { get; }
    public AsyncRelayCommand ManageEqDevicesCommand { get; }
    public AsyncRelayCommand OpenDeviceSelectorCommand { get; }
    public RelayCommand ResetSpeakerFlatCommand { get; }
    public RelayCommand ApplySpeakerPresetCommand { get; }
    public RelayCommand SaveSpeakerDevicePresetCommand { get; }
    public RelayCommand ToggleSpeakerStartupPresetCommand { get; }
    public RelayCommand ApplySavedSpeakerPresetCommand { get; }
    public RelayCommand DeleteSpeakerDevicePresetCommand { get; }
    public RelayCommand ApplyMicStudioPresetCommand { get; }
    public RelayCommand ApplyVoiceEffectCommand { get; }
    public RelayCommand SaveMicDevicePresetCommand { get; }
    public RelayCommand ToggleMicStartupPresetCommand { get; }
    public RelayCommand ApplySavedMicPresetCommand { get; }
    public RelayCommand DeleteMicDevicePresetCommand { get; }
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

    // ── Speaker & Per-Device Saved Preset Bindings ────────────────────────────────

    public AudioEndpointInfo? SelectedSpeaker
    {
        get => _selectedSpeaker;
        set
        {
            if (SetProperty(ref _selectedSpeaker, value))
            {
                LoadSpeakerProfileIntoUi(value);
                RefreshCurrentSpeakerSavedPresets();
                SaveSpeakerDevicePresetCommand?.RaiseCanExecuteChanged();
                ToggleSpeakerStartupPresetCommand?.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
                OnPropertyChanged(nameof(IsSelectedSpeakerHooked));
                OnPropertyChanged(nameof(SelectedSpeakerNameLabel));
            }
        }
    }

    public string SelectedSpeakerNameLabel => SelectedSpeaker?.FriendlyName ?? "Selected Speaker";

    public bool IsSelectedSpeakerHooked => SelectedSpeaker is { IsApoHooked: true };

    public string SelectedSpeakerHookBadge => SelectedSpeaker switch
    {
        null => "No Speaker Selected",
        { IsApoHooked: true } when IsSpeakerEqEnabled => "✓ Built-In EQ Active",
        { IsApoHooked: true } => "✓ Built-In Engine Ready",
        _ => "⚡ Auto-Activates on Enable"
    };

    public bool IsSpeakerEqEnabled
    {
        get => _isSpeakerEqEnabled;
        set
        {
            if (SetProperty(ref _isSpeakerEqEnabled, value))
            {
                OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
                if (!_suppressUpdates)
                {
                    SaveAndPushLiveConfig();
                    if (value && SelectedSpeaker is { IsApoHooked: false } spk)
                    {
                        _ = EnsureEndpointHookedAutomaticallyAsync(spk);
                    }
                    else
                    {
                        StatusMessage = value
                            ? $"Enabled live EQ ('{ActiveSpeakerPresetName}') on '{SelectedSpeaker?.FriendlyName ?? "Speaker"}'."
                            : $"Bypassed EQ on '{SelectedSpeaker?.FriendlyName ?? "Speaker"}' (profile preserved).";
                    }
                }
            }
        }
    }

    public string ActiveSpeakerPresetName
    {
        get => _activeSpeakerPresetName;
        private set
        {
            if (SetProperty(ref _activeSpeakerPresetName, value))
            {
                UpdateSpeakerPresetChipHighlights();
            }
        }
    }

    public string SpeakerPresetNameInput
    {
        get => _speakerPresetNameInput;
        set => SetProperty(ref _speakerPresetNameInput, value);
    }

    public bool ShareSpeakerPresetAcrossDevices
    {
        get => _shareSpeakerPresetAcrossDevices;
        set => SetProperty(ref _shareSpeakerPresetAcrossDevices, value);
    }

    public bool HasCurrentSpeakerSavedPresets => CurrentSpeakerSavedPresets.Count > 0;

    public SavedSpeakerPresetChipViewModel? SelectedSavedSpeakerPreset
    {
        get => _selectedSavedSpeakerPreset;
        private set
        {
            if (SetProperty(ref _selectedSavedSpeakerPreset, value))
            {
                DeleteSpeakerDevicePresetCommand?.RaiseCanExecuteChanged();
                ToggleSpeakerStartupPresetCommand?.RaiseCanExecuteChanged();
                NotifySpeakerBootDefaultBindings();
            }
        }
    }

    public bool IsSelectedSpeakerPresetBootDefault => SelectedSavedSpeakerPreset is { IsStartupDefault: true };

    public string SpeakerStartupButtonText => IsSelectedSpeakerPresetBootDefault
        ? "✓ Boot Default"
        : "⚡ Set Boot Default";

    public string SpeakerStartupButtonTooltip => IsSelectedSpeakerPresetBootDefault
        ? "This preset is set to apply automatically when Windows turns on. Click to clear Boot Default for this speaker."
        : "Sets this profile as the default EQ for this speaker/headset the moment Windows turns on";

    public bool HasCurrentSpeakerBootDefault => FindCurrentSpeakerBootPreset() is not null;

    public string CurrentSpeakerBootDefaultBadge => FindCurrentSpeakerBootPreset() is { } p
        ? $"⚡ Boot Default: {p.PresetName}"
        : string.Empty;

    public double SpeakerPreampDb
    {
        get => _speakerPreampDb;
        set
        {
            if (SetProperty(ref _speakerPreampDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                OnSpeakerCurveEdited();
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
                OnSpeakerCurveEdited();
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
                OnSpeakerCurveEdited();
            }
        }
    }

    // ── Microphone, Per-Device Saved Presets & Safe C# Voice Changer Bindings ─────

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
                RefreshCurrentMicSavedPresets();
                SaveMicDevicePresetCommand?.RaiseCanExecuteChanged();
                ToggleMicStartupPresetCommand?.RaiseCanExecuteChanged();
                ToggleMicMonitorCommand?.RaiseCanExecuteChanged();
                ToggleDiscordRouteCommand?.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedMicNameLabel));
                OnPropertyChanged(nameof(SelectedMicHookBadge));
            }
        }
    }

    public string SelectedMicNameLabel => SelectedMic?.FriendlyName ?? "Selected Microphone";

    public string SelectedMicHookBadge => SelectedMic switch
    {
        null => "No Mic Selected",
        { IsApoHooked: true } when UseSystemWideMicApo => "✓ 24/7 Hardware Mic EQ Active",
        { IsApoHooked: true } => "✓ Hardware Hook Ready",
        _ => "WASAPI Live Studio Mode"
    };

    public string MicPresetNameInput
    {
        get => _micPresetNameInput;
        set => SetProperty(ref _micPresetNameInput, value);
    }

    public bool ShareMicPresetAcrossDevices
    {
        get => _shareMicPresetAcrossDevices;
        set => SetProperty(ref _shareMicPresetAcrossDevices, value);
    }

    public bool HasCurrentMicSavedPresets => CurrentMicSavedPresets.Count > 0;

    public SavedMicPresetChipViewModel? SelectedSavedMicPreset
    {
        get => _selectedSavedMicPreset;
        private set
        {
            if (SetProperty(ref _selectedSavedMicPreset, value))
            {
                DeleteMicDevicePresetCommand?.RaiseCanExecuteChanged();
                ToggleMicStartupPresetCommand?.RaiseCanExecuteChanged();
                NotifyMicBootDefaultBindings();
            }
        }
    }

    public bool IsSelectedMicPresetBootDefault => SelectedSavedMicPreset is { IsStartupDefault: true };

    public string MicStartupButtonText => IsSelectedMicPresetBootDefault
        ? "✓ Boot Default"
        : "⚡ Set Boot Default";

    public string MicStartupButtonTooltip => IsSelectedMicPresetBootDefault
        ? "This preset is set to load automatically when Windows turns on. Click to clear Boot Default for this microphone."
        : "Sets this profile as the default preset for this microphone the moment Windows turns on";

    public bool HasCurrentMicBootDefault => FindCurrentMicBootPreset() is not null;

    public string CurrentMicBootDefaultBadge => FindCurrentMicBootPreset() is { } p
        ? $"⚡ Boot Default: {p.PresetName}"
        : string.Empty;

    public string ActiveMicPresetSummaryBadge =>
        !string.IsNullOrWhiteSpace(_activeSavedMicPresetName)
            ? $"★ {_activeSavedMicPresetName}"
            : $"{ActiveMicStudioPresetName} • {(UseAiVoiceMode ? (SelectedAiVoiceCard?.DisplayName ?? "AI Voice") : ActiveVoiceEffectLabel)}";

    public bool UseSystemWideMicApo
    {
        get => _useSystemWideMicApo;
        set
        {
            if (SetProperty(ref _useSystemWideMicApo, value))
            {
                OnPropertyChanged(nameof(SelectedMicHookBadge));
                if (!_suppressUpdates)
                {
                    SaveAndPushLiveConfig();
                    _service.UpdateLiveVoiceParameters(BuildCurrentMicProfile());

                    if (value && SelectedMic is { IsApoHooked: false } mic)
                    {
                        _ = EnsureEndpointHookedAutomaticallyAsync(mic);
                    }
                    else
                    {
                        StatusMessage = value
                            ? $"Enabled Always-On System-Wide Studio EQ on '{SelectedMic?.FriendlyName ?? "Microphone"}' across all apps!"
                            : $"Switched '{SelectedMic?.FriendlyName ?? "Microphone"}' to on-demand Live Stream Studio EQ.";
                    }
                }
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
        private set
        {
            if (SetProperty(ref _activeMicStudioPresetName, value))
            {
                UpdateMicStudioChipHighlights();
                OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
            }
        }
    }

    public double MicGainDb
    {
        get => _micGainDb;
        set
        {
            if (SetProperty(ref _micGainDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
    }

    public bool MicHighPass
    {
        get => _micHighPass;
        set
        {
            if (SetProperty(ref _micHighPass, value) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
    }

    public double MicWarmthDb
    {
        get => _micWarmthDb;
        set
        {
            if (SetProperty(ref _micWarmthDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
    }

    public double MicDeMudDb
    {
        get => _micDeMudDb;
        set
        {
            if (SetProperty(ref _micDeMudDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
    }

    public double MicPresenceDb
    {
        get => _micPresenceDb;
        set
        {
            if (SetProperty(ref _micPresenceDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
    }

    public double MicAirDb
    {
        get => _micAirDb;
        set
        {
            if (SetProperty(ref _micAirDb, Math.Round(value, 1)) && !_suppressUpdates)
            {
                MarkMicEditedManual(studioChanged: true);
                PushVoiceParamsAndSave();
            }
        }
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
        MarkMicEditedManual(studioChanged: false);
        UpdateVoiceEffectCardHighlights();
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
            if (SetProperty(ref _useAiVoiceMode, value))
            {
                OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
                if (!_suppressUpdates)
                {
                    MarkMicEditedManual(studioChanged: false);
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
                OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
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
                MarkMicEditedManual(studioChanged: false);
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
                MarkMicEditedManual(studioChanged: false);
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
                MarkMicEditedManual(studioChanged: false);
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
                    MarkMicEditedManual(studioChanged: false);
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
            _ = InitializeSectionOnFirstActivationAsync();
        }
        UpdateMeterTimerState();
    }

    private async Task InitializeSectionOnFirstActivationAsync()
    {
        try
        {
            var diskState = await Task.Run(() => SoundCustomizerService.LoadState());
            if (!_stateSaveDirty)
            {
                _savedState = diskState;
            }

            await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: true);

            if (SelectedSpeaker is { IsApoHooked: false } spk && IsSpeakerEqEnabled)
            {
                _ = EnsureEndpointHookedAutomaticallyAsync(spk);
            }
            else if (SelectedMic is { IsApoHooked: false } mic && UseSystemWideMicApo)
            {
                _ = EnsureEndpointHookedAutomaticallyAsync(mic);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Audio device discovery note: {ex.Message}";
        }
    }

    public async Task ReloadAfterStartupBootInitAsync()
    {
        try
        {
            var diskState = await Task.Run(() => SoundCustomizerService.LoadState());
            if (_stateSaveDirty)
            {
                return;
            }

            _savedState = diskState;
            if (_hasInitialized)
            {
                await RefreshEndpointHookFlagsAsync();
                if (SelectedSpeaker is not null)
                {
                    LoadSpeakerProfileIntoUi(SelectedSpeaker);
                    RefreshCurrentSpeakerSavedPresets();
                }
                if (SelectedMic is not null)
                {
                    LoadMicProfileIntoUi(SelectedMic);
                    RefreshCurrentMicSavedPresets();
                }
            }
        }
        catch { }
    }

    public void RefreshCommandStates()
    {
        RefreshDevicesCommand?.RaiseCanExecuteChanged();
        RepairAudioCommand?.RaiseCanExecuteChanged();
        CreateVirtualMicCommand?.RaiseCanExecuteChanged();
        ManageEqDevicesCommand?.RaiseCanExecuteChanged();
        ToggleMicMonitorCommand?.RaiseCanExecuteChanged();
        ToggleDiscordRouteCommand?.RaiseCanExecuteChanged();
        SelectOrDownloadAiVoiceCommand?.RaiseCanExecuteChanged();
        ImportCustomAiModelCommand?.RaiseCanExecuteChanged();
        DeleteSelectedAiModelCommand?.RaiseCanExecuteChanged();
        SaveSpeakerDevicePresetCommand?.RaiseCanExecuteChanged();
        ToggleSpeakerStartupPresetCommand?.RaiseCanExecuteChanged();
        DeleteSpeakerDevicePresetCommand?.RaiseCanExecuteChanged();
        SaveMicDevicePresetCommand?.RaiseCanExecuteChanged();
        ToggleMicStartupPresetCommand?.RaiseCanExecuteChanged();
        DeleteMicDevicePresetCommand?.RaiseCanExecuteChanged();
    }

    public async Task RefreshAudioDevicesAsync(bool ensureVirtualMicBrandedAndUnmuted = true)
    {
        if (_isRefreshingDevices) return;
        _isRefreshingDevices = true;
        RefreshDevicesCommand?.RaiseCanExecuteChanged();

        try
        {
            var prevSpeakerGuid = SelectedSpeaker?.EndpointGuid;
            var prevMicGuid = SelectedMic?.EndpointGuid;

            var (apoAvailable, enumerated) = await Task.Run(() => (
                SoundCustomizerService.IsBuiltInOrSystemApoAvailable(),
                SoundCustomizerService.EnumerateActiveEndpoints(ensureVirtualMicBrandedAndUnmuted)));

            IsApoInstalled = apoAvailable;
            RefreshAiVoiceCards(SelectedAiVoiceCard?.Id);

            var (spkList, micList, virtPair) = enumerated;
            _virtualMicPair = virtPair;

            Speakers.Clear();
            foreach (var s in spkList) Speakers.Add(s);

            Microphones.Clear();
            foreach (var m in micList) Microphones.Add(m);

            OnPropertyChanged(nameof(IsVirtualMicInstalled));
            OnPropertyChanged(nameof(VirtualMicStatusBadge));
            CreateVirtualMicCommand?.RaiseCanExecuteChanged();

            SelectedSpeaker = Speakers.FirstOrDefault(s => s.EndpointGuid.Equals(prevSpeakerGuid, StringComparison.OrdinalIgnoreCase))
                              ?? Speakers.FirstOrDefault();

            SelectedMic = Microphones.FirstOrDefault(m => m.EndpointGuid.Equals(prevMicGuid, StringComparison.OrdinalIgnoreCase))
                          ?? Microphones.FirstOrDefault();

            OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
            OnPropertyChanged(nameof(IsSelectedSpeakerHooked));
            OnPropertyChanged(nameof(SelectedMicHookBadge));
            NotifySpeakerBootDefaultBindings();
            NotifyMicBootDefaultBindings();

            int hookedSpeakers = Speakers.Count(s => s.IsApoHooked);
            var virtStatus = _virtualMicPair is not null ? "Virtual Mic Ready" : "1-Click Virtual Mic";
            EngineStatusBadge = $"WAOM Self-Contained Audio Engine • {Speakers.Count} Output(s) ({hookedSpeakers} EQ-Hooked), {Microphones.Count} Mic(s) • {virtStatus}";
        }
        finally
        {
            _isRefreshingDevices = false;
            RefreshDevicesCommand?.RaiseCanExecuteChanged();
        }
    }

    private async Task OpenManageEqDevicesDialogAsync()
    {
        await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: false);

        var dlg = new ManageEqDevicesWindow(
            Speakers.ToList(),
            Microphones.ToList(),
            SelectedSpeaker?.EndpointGuid);

        if (Application.Current?.MainWindow is { IsLoaded: true } owner && !ReferenceEquals(owner, dlg))
        {
            dlg.Owner = owner;
        }

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        var toHook = dlg.EndpointsToHook;
        var toUnhook = dlg.EndpointsToUnhook;

        var optOuts = new HashSet<string>(_savedState.SafeExplicitlyUnhookedGuids, StringComparer.OrdinalIgnoreCase);
        foreach (var h in toHook) optOuts.Remove(h.EndpointGuid);
        foreach (var u in toUnhook)
        {
            if (!string.IsNullOrWhiteSpace(u.EndpointGuid))
            {
                optOuts.Add(u.EndpointGuid);
            }
        }
        _savedState = _savedState with { ExplicitlyUnhookedEndpointGuids = optOuts.Count > 0 ? optOuts.ToList() : null };
        SoundCustomizerService.QueueSaveStateBackground(_savedState);

        var snapshot = _savedState;
        await _main.ExecuteManagedOperationAsync("Updating WAOM Built-In Native EQ Device Hooks", async ct =>
        {
            var (_, msg) = await SoundCustomizerService.ApplyNativeApoHookChangesAsync(toHook, toUnhook, snapshot, ct);
            StatusMessage = msg;
        });

        await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: false);
    }

    private async Task EnsureEndpointHookedAutomaticallyAsync(AudioEndpointInfo endpoint)
    {
        if (_isAutoHooking) return;
        _isAutoHooking = true;

        try
        {
            StatusMessage = $"Activating WAOM Built-In EQ Engine on '{endpoint.FriendlyName}'...";
            SyncUiProfilesIntoInMemoryState();
            var (ok, msg) = await SoundCustomizerService.EnableNativeApoOnEndpointAsync(endpoint, _savedState);
            await RefreshEndpointHookFlagsAsync();
            StatusMessage = msg;

            if (ok)
            {
                SyncUiProfilesIntoInMemoryState();
                SoundCustomizerService.QueueLiveApoConfigWrite(_savedState);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not auto-activate EQ hook on '{endpoint.FriendlyName}': {ex.Message}";
        }
        finally
        {
            _isAutoHooking = false;
        }
    }

    private async Task RefreshEndpointHookFlagsAsync()
    {
        var (spkList, micList, virtPair) = await Task.Run(() =>
            SoundCustomizerService.EnumerateActiveEndpoints(ensureVirtualMicBrandedAndUnmuted: false));
        _virtualMicPair = virtPair;

        var curSpkGuid = SelectedSpeaker?.EndpointGuid;
        var curMicGuid = SelectedMic?.EndpointGuid;

        _suppressUpdates = true;
        try
        {
            for (int i = 0; i < Speakers.Count; i++)
            {
                var updated = spkList.FirstOrDefault(s => s.EndpointGuid.Equals(Speakers[i].EndpointGuid, StringComparison.OrdinalIgnoreCase));
                if (updated is not null && updated.IsApoHooked != Speakers[i].IsApoHooked)
                {
                    Speakers[i] = updated;
                    if (updated.EndpointGuid.Equals(curSpkGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        _selectedSpeaker = updated;
                        OnPropertyChanged(nameof(SelectedSpeaker));
                    }
                }
            }

            for (int i = 0; i < Microphones.Count; i++)
            {
                var updated = micList.FirstOrDefault(m => m.EndpointGuid.Equals(Microphones[i].EndpointGuid, StringComparison.OrdinalIgnoreCase));
                if (updated is not null && updated.IsApoHooked != Microphones[i].IsApoHooked)
                {
                    Microphones[i] = updated;
                    if (updated.EndpointGuid.Equals(curMicGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        _selectedMic = updated;
                        OnPropertyChanged(nameof(SelectedMic));
                    }
                }
            }
        }
        finally
        {
            _suppressUpdates = false;
        }

        OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
        OnPropertyChanged(nameof(IsSelectedSpeakerHooked));
        OnPropertyChanged(nameof(SelectedMicHookBadge));

        int hookedSpeakers = Speakers.Count(s => s.IsApoHooked);
        var virtStatus = _virtualMicPair is not null ? "Virtual Mic Ready" : "1-Click Virtual Mic";
        EngineStatusBadge = $"WAOM Self-Contained Audio Engine • {Speakers.Count} Output(s) ({hookedSpeakers} EQ-Hooked), {Microphones.Count} Mic(s) • {virtStatus}";
    }

    // ── Per-Device Saved Presets Management (Speakers & Microphones) ──────────────

    private SavedSpeakerDevicePreset? FindCurrentSpeakerBootPreset()
    {
        if (SelectedSpeaker is null) return null;
        return _savedState.SafeSpeakerPresets.FirstOrDefault(p =>
            p.IsStartupDefault &&
            p.BelongsToDevice(SelectedSpeaker.EndpointGuid, SelectedSpeaker.FriendlyName));
    }

    private SavedMicDevicePreset? FindCurrentMicBootPreset()
    {
        if (SelectedMic is null) return null;
        return _savedState.SafeMicPresets.FirstOrDefault(p =>
            p.IsStartupDefault &&
            p.BelongsToDevice(SelectedMic.EndpointGuid, SelectedMic.FriendlyName));
    }

    private void NotifySpeakerBootDefaultBindings()
    {
        OnPropertyChanged(nameof(IsSelectedSpeakerPresetBootDefault));
        OnPropertyChanged(nameof(SpeakerStartupButtonText));
        OnPropertyChanged(nameof(SpeakerStartupButtonTooltip));
        OnPropertyChanged(nameof(HasCurrentSpeakerBootDefault));
        OnPropertyChanged(nameof(CurrentSpeakerBootDefaultBadge));
    }

    private void NotifyMicBootDefaultBindings()
    {
        OnPropertyChanged(nameof(IsSelectedMicPresetBootDefault));
        OnPropertyChanged(nameof(MicStartupButtonText));
        OnPropertyChanged(nameof(MicStartupButtonTooltip));
        OnPropertyChanged(nameof(HasCurrentMicBootDefault));
        OnPropertyChanged(nameof(CurrentMicBootDefaultBadge));
    }

    private static void EnsureWindowsStartupTaskRegisteredInBackground()
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (!StartupTaskService.IsRegistered())
                {
                    var (ok, _) = StartupTaskService.SetLaunchWithWindows(true);
                    if (ok)
                    {
                        var settings = AppSettingsService.Load();
                        if (!settings.LaunchWithWindows)
                        {
                            AppSettingsService.Save(settings with { LaunchWithWindows = true });
                        }
                    }
                }
            }
            catch { }
        });
    }

    private void RefreshCurrentSpeakerSavedPresets()
    {
        CurrentSpeakerSavedPresets.Clear();
        SelectedSavedSpeakerPreset = null;

        if (SelectedSpeaker is null)
        {
            OnPropertyChanged(nameof(HasCurrentSpeakerSavedPresets));
            NotifySpeakerBootDefaultBindings();
            return;
        }

        var matching = _savedState.SafeSpeakerPresets
            .Where(p => p.MatchesSpeaker(SelectedSpeaker))
            .OrderByDescending(p => p.IsStartupDefault && p.BelongsToDevice(SelectedSpeaker.EndpointGuid, SelectedSpeaker.FriendlyName))
            .ThenBy(p => p.SharedAcrossAllSpeakers ? 1 : 0)
            .ThenBy(p => p.PresetName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var p in matching)
        {
            bool isActive = p.PresetName.Equals(_activeSpeakerPresetName, StringComparison.OrdinalIgnoreCase);
            bool isBoot = p.IsStartupDefault && p.BelongsToDevice(SelectedSpeaker.EndpointGuid, SelectedSpeaker.FriendlyName);
            var chip = new SavedSpeakerPresetChipViewModel(p, isActive, isBoot);
            CurrentSpeakerSavedPresets.Add(chip);
            if (isActive)
            {
                SelectedSavedSpeakerPreset = chip;
            }
        }

        SpeakerPresetNameInput = SelectedSavedSpeakerPreset?.PresetName ?? string.Empty;
        OnPropertyChanged(nameof(HasCurrentSpeakerSavedPresets));
        NotifySpeakerBootDefaultBindings();
        DeleteSpeakerDevicePresetCommand?.RaiseCanExecuteChanged();
        ToggleSpeakerStartupPresetCommand?.RaiseCanExecuteChanged();
    }

    private void UpdateSpeakerPresetChipHighlights()
    {
        foreach (var b in BuiltInSpeakerPresetChips)
        {
            b.IsSelected = b.Name.Equals(_activeSpeakerPresetName, StringComparison.OrdinalIgnoreCase);
        }

        SavedSpeakerPresetChipViewModel? matchedCustom = null;
        foreach (var c in CurrentSpeakerSavedPresets)
        {
            bool match = c.PresetName.Equals(_activeSpeakerPresetName, StringComparison.OrdinalIgnoreCase);
            c.IsSelected = match;
            if (match) matchedCustom = c;
        }
        SelectedSavedSpeakerPreset = matchedCustom;
    }

    private void SaveSpeakerDevicePreset()
    {
        if (SelectedSpeaker is null) return;

        var rawName = (SpeakerPresetNameInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            int idx = 1;
            while (CurrentSpeakerSavedPresets.Any(p => p.PresetName.Equals($"Custom EQ {idx}", StringComparison.OrdinalIgnoreCase)))
            {
                idx++;
            }
            rawName = $"Custom EQ {idx}";
            SpeakerPresetNameInput = rawName;
        }

        var list = _savedState.SafeSpeakerPresets.ToList();
        var existingIdx = list.FindIndex(p =>
            p.PresetName.Equals(rawName, StringComparison.OrdinalIgnoreCase) &&
            (p.MatchesSpeaker(SelectedSpeaker) || ShareSpeakerPresetAcrossDevices));

        var bands = EqBands.Select(b => b.GainDb).ToArray();
        var updatedPreset = new SavedSpeakerDevicePreset(
            Id: existingIdx >= 0 ? list[existingIdx].Id : Guid.NewGuid().ToString("N"),
            PresetName: rawName,
            EndpointGuid: SelectedSpeaker.EndpointGuid,
            DeviceName: SelectedSpeaker.FriendlyName,
            PreampDb: SpeakerPreampDb,
            BassBoostDb: SpeakerBassBoostDb,
            ClarityDb: SpeakerClarityDb,
            Bands10Db: bands,
            SharedAcrossAllSpeakers: ShareSpeakerPresetAcrossDevices,
            IsStartupDefault: existingIdx >= 0 && list[existingIdx].IsStartupDefault);

        if (existingIdx >= 0)
        {
            list[existingIdx] = updatedPreset;
        }
        else
        {
            list.Add(updatedPreset);
        }

        _savedState = _savedState with { SavedSpeakerPresets = list };
        ActiveSpeakerPresetName = rawName;

        if (!_isSpeakerEqEnabled)
        {
            _suppressUpdates = true;
            _isSpeakerEqEnabled = true;
            _suppressUpdates = false;
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
        }

        RefreshCurrentSpeakerSavedPresets();
        SpeakerPresetNameInput = rawName;
        SaveAndPushLiveConfig();

        if (SelectedSpeaker is { IsApoHooked: false } spk)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(spk);
        }

        StatusMessage = ShareSpeakerPresetAcrossDevices
            ? $"Saved speaker preset '{rawName}' (shared across all speakers)."
            : $"Saved preset '{rawName}' for '{SelectedSpeaker.FriendlyName}'.";
    }

    private void ApplySavedSpeakerPreset(SavedSpeakerDevicePreset preset)
    {
        _suppressUpdates = true;
        try
        {
            _activeSpeakerPresetName = preset.PresetName;
            _speakerPreampDb = preset.PreampDb;
            _speakerBassBoostDb = preset.BassBoostDb;
            _speakerClarityDb = preset.ClarityDb;
            for (var i = 0; i < 10; i++)
            {
                var db = preset.Bands10Db is { Length: 10 } ? preset.Bands10Db[i] : 0.0;
                EqBands[i].SetGainSilent(db);
            }
            _isSpeakerEqEnabled = true;
            _speakerPresetNameInput = preset.PresetName;
            _shareSpeakerPresetAcrossDevices = preset.SharedAcrossAllSpeakers;

            OnPropertyChanged(nameof(ActiveSpeakerPresetName));
            OnPropertyChanged(nameof(SpeakerPreampDb));
            OnPropertyChanged(nameof(SpeakerBassBoostDb));
            OnPropertyChanged(nameof(SpeakerClarityDb));
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
            OnPropertyChanged(nameof(SpeakerPresetNameInput));
            OnPropertyChanged(nameof(ShareSpeakerPresetAcrossDevices));
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateSpeakerPresetChipHighlights();
        SaveAndPushLiveConfig();

        if (SelectedSpeaker is { IsApoHooked: false } spk)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(spk);
        }
        else
        {
            StatusMessage = $"Loaded saved preset '{preset.PresetName}' on '{SelectedSpeaker?.FriendlyName ?? "Speaker"}'.";
        }
    }

    private void ToggleSpeakerStartupPreset()
    {
        if (SelectedSpeaker is null) return;

        if (SelectedSavedSpeakerPreset is { IsStartupDefault: true } currentBootChip)
        {
            var clearedList = _savedState.SafeSpeakerPresets
                .Select(p => p.Id.Equals(currentBootChip.Id, StringComparison.OrdinalIgnoreCase)
                    ? p with { IsStartupDefault = false }
                    : p)
                .ToList();

            _savedState = _savedState with { SavedSpeakerPresets = clearedList };
            RefreshCurrentSpeakerSavedPresets();
            SaveAndPushLiveConfig();
            StatusMessage = $"Cleared Windows Boot Default for '{SelectedSpeaker.FriendlyName}'.";
            return;
        }

        if (SelectedSavedSpeakerPreset is null)
        {
            if (string.IsNullOrWhiteSpace(SpeakerPresetNameInput))
            {
                bool hasNamedBuiltIn = !string.IsNullOrWhiteSpace(_activeSpeakerPresetName) &&
                                       !_activeSpeakerPresetName.Equals("Custom EQ", StringComparison.OrdinalIgnoreCase) &&
                                       !_activeSpeakerPresetName.StartsWith("Flat", StringComparison.OrdinalIgnoreCase);
                if (hasNamedBuiltIn)
                {
                    SpeakerPresetNameInput = _activeSpeakerPresetName;
                }
                else
                {
                    string candidate = "Boot Default EQ";
                    int suffix = 2;
                    while (CurrentSpeakerSavedPresets.Any(p => p.PresetName.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                    {
                        candidate = $"Boot Default EQ {suffix++}";
                    }
                    SpeakerPresetNameInput = candidate;
                }
            }

            SaveSpeakerDevicePreset();
        }

        var targetChip = SelectedSavedSpeakerPreset;
        if (targetChip is null) return;

        var updatedList = _savedState.SafeSpeakerPresets
            .Select(p =>
            {
                if (p.Id.Equals(targetChip.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return p with
                    {
                        IsStartupDefault = true,
                        EndpointGuid = SelectedSpeaker.EndpointGuid,
                        DeviceName = SelectedSpeaker.FriendlyName
                    };
                }

                if (p.IsStartupDefault && p.BelongsToDevice(SelectedSpeaker.EndpointGuid, SelectedSpeaker.FriendlyName))
                {
                    return p with { IsStartupDefault = false };
                }

                return p;
            })
            .ToList();

        _savedState = _savedState with { SavedSpeakerPresets = updatedList };

        if (!_isSpeakerEqEnabled)
        {
            _suppressUpdates = true;
            _isSpeakerEqEnabled = true;
            _suppressUpdates = false;
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
        }

        RefreshCurrentSpeakerSavedPresets();
        SpeakerPresetNameInput = targetChip.PresetName;
        SaveAndPushLiveConfig();
        EnsureWindowsStartupTaskRegisteredInBackground();

        if (SelectedSpeaker is { IsApoHooked: false } spk)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(spk);
        }

        StatusMessage = $"⚡ Set '{targetChip.PresetName}' as Windows Boot Default for '{SelectedSpeaker.FriendlyName}' — applies automatically the moment Windows turns on!";
    }

    private void DeleteSpeakerDevicePreset(SavedSpeakerPresetChipViewModel? target)
    {
        if (target is null) return;

        var list = _savedState.SafeSpeakerPresets
            .Where(p => !p.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _savedState = _savedState with { SavedSpeakerPresets = list };
        if (_activeSpeakerPresetName.Equals(target.PresetName, StringComparison.OrdinalIgnoreCase))
        {
            ActiveSpeakerPresetName = "Custom EQ";
        }
        SpeakerPresetNameInput = string.Empty;

        RefreshCurrentSpeakerSavedPresets();
        UpdateSpeakerPresetChipHighlights();
        SaveAndPushLiveConfig();
        StatusMessage = $"Deleted saved speaker preset '{target.PresetName}'.";
    }

    private void RefreshCurrentMicSavedPresets()
    {
        CurrentMicSavedPresets.Clear();
        SelectedSavedMicPreset = null;

        if (SelectedMic is null)
        {
            OnPropertyChanged(nameof(HasCurrentMicSavedPresets));
            NotifyMicBootDefaultBindings();
            return;
        }

        var matching = _savedState.SafeMicPresets
            .Where(p => p.MatchesMic(SelectedMic))
            .OrderByDescending(p => p.IsStartupDefault && p.BelongsToDevice(SelectedMic.EndpointGuid, SelectedMic.FriendlyName))
            .ThenBy(p => p.SharedAcrossAllMics ? 1 : 0)
            .ThenBy(p => p.PresetName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var p in matching)
        {
            bool isActive = !string.IsNullOrWhiteSpace(_activeSavedMicPresetName) &&
                            p.PresetName.Equals(_activeSavedMicPresetName, StringComparison.OrdinalIgnoreCase);
            bool isBoot = p.IsStartupDefault && p.BelongsToDevice(SelectedMic.EndpointGuid, SelectedMic.FriendlyName);
            var chip = new SavedMicPresetChipViewModel(p, isActive, isBoot);
            CurrentMicSavedPresets.Add(chip);
            if (isActive)
            {
                SelectedSavedMicPreset = chip;
            }
        }

        MicPresetNameInput = SelectedSavedMicPreset?.PresetName ?? string.Empty;
        OnPropertyChanged(nameof(HasCurrentMicSavedPresets));
        OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
        NotifyMicBootDefaultBindings();
        DeleteMicDevicePresetCommand?.RaiseCanExecuteChanged();
        ToggleMicStartupPresetCommand?.RaiseCanExecuteChanged();
    }

    private void UpdateMicStudioChipHighlights()
    {
        foreach (var chip in BuiltInMicStudioPresetChips)
        {
            chip.IsSelected = chip.Name.Equals(_activeMicStudioPresetName, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void UpdateVoiceEffectCardHighlights()
    {
        foreach (var card in VoiceEffectCards)
        {
            card.IsSelected = card.Kind == _activeVoiceEffect;
        }
    }

    private void UpdateSavedMicChipHighlights()
    {
        SavedMicPresetChipViewModel? matched = null;
        foreach (var c in CurrentMicSavedPresets)
        {
            bool match = !string.IsNullOrWhiteSpace(_activeSavedMicPresetName) &&
                         c.PresetName.Equals(_activeSavedMicPresetName, StringComparison.OrdinalIgnoreCase);
            c.IsSelected = match;
            if (match) matched = c;
        }
        SelectedSavedMicPreset = matched;
        OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
    }

    private void MarkMicEditedManual(bool studioChanged)
    {
        if (studioChanged && !_activeMicStudioPresetName.Equals("Custom Studio", StringComparison.OrdinalIgnoreCase))
        {
            _activeMicStudioPresetName = "Custom Studio";
            OnPropertyChanged(nameof(ActiveMicStudioPresetName));
            UpdateMicStudioChipHighlights();
        }

        if (_activeSavedMicPresetName is not null)
        {
            _activeSavedMicPresetName = null;
            UpdateSavedMicChipHighlights();
        }
        else
        {
            OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
        }
    }

    private void SaveMicDevicePreset()
    {
        if (SelectedMic is null) return;

        var rawName = (MicPresetNameInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            int idx = 1;
            while (CurrentMicSavedPresets.Any(p => p.PresetName.Equals($"Mic Preset {idx}", StringComparison.OrdinalIgnoreCase)))
            {
                idx++;
            }
            rawName = $"Mic Preset {idx}";
            MicPresetNameInput = rawName;
        }

        var list = _savedState.SafeMicPresets.ToList();
        var existingIdx = list.FindIndex(p =>
            p.PresetName.Equals(rawName, StringComparison.OrdinalIgnoreCase) &&
            (p.MatchesMic(SelectedMic) || ShareMicPresetAcrossDevices));

        var updated = new SavedMicDevicePreset(
            Id: existingIdx >= 0 ? list[existingIdx].Id : Guid.NewGuid().ToString("N"),
            PresetName: rawName,
            EndpointGuid: SelectedMic.EndpointGuid,
            DeviceName: SelectedMic.FriendlyName,
            StudioPresetName: ActiveMicStudioPresetName,
            MicGainDb: MicGainDb,
            HighPassRumbleCut: MicHighPass,
            WarmthDb: MicWarmthDb,
            DeMudDb: MicDeMudDb,
            PresenceDb: MicPresenceDb,
            AirDb: MicAirDb,
            UseSystemWideMicApo: UseSystemWideMicApo,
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
            AiStreamingMethod: SelectedStreamingMethod,
            SharedAcrossAllMics: ShareMicPresetAcrossDevices,
            IsStartupDefault: existingIdx >= 0 && list[existingIdx].IsStartupDefault);

        if (existingIdx >= 0)
        {
            list[existingIdx] = updated;
        }
        else
        {
            list.Add(updated);
        }

        _savedState = _savedState with { SavedMicPresets = list };
        _activeSavedMicPresetName = rawName;

        RefreshCurrentMicSavedPresets();
        MicPresetNameInput = rawName;
        SaveAndPushLiveConfig();

        StatusMessage = ShareMicPresetAcrossDevices
            ? $"Saved mic preset '{rawName}' (shared across all microphones)."
            : $"Saved preset '{rawName}' for '{SelectedMic.FriendlyName}'.";
    }

    private void ApplySavedMicPreset(SavedMicDevicePreset preset)
    {
        _suppressUpdates = true;
        try
        {
            _activeSavedMicPresetName = preset.PresetName;
            _micPresetNameInput = preset.PresetName;
            _shareMicPresetAcrossDevices = preset.SharedAcrossAllMics;

            _activeMicStudioPresetName = string.IsNullOrWhiteSpace(preset.StudioPresetName) ? "Custom Studio" : preset.StudioPresetName;
            _micGainDb = preset.MicGainDb;
            _micHighPass = preset.HighPassRumbleCut;
            _micWarmthDb = preset.WarmthDb;
            _micDeMudDb = preset.DeMudDb;
            _micPresenceDb = preset.PresenceDb;
            _micAirDb = preset.AirDb;
            _useSystemWideMicApo = preset.UseSystemWideMicApo;

            _activeVoiceEffect = preset.VoiceEffect;
            _voicePitchSemitones = preset.PitchSemitones;
            _voiceAutoTunePercent = preset.AutoTuneSnapPercent;
            _voiceRingModPercent = preset.RobotRingModPercent;
            _voiceVibratoPercent = preset.AlienVibratoPercent;
            _voiceCrushPercent = preset.RadioCrushPercent;
            _voiceEchoPercent = preset.CaveEchoPercent;

            _useAiVoiceMode = preset.UseAiVoiceChanger;
            _aiPitchShiftSemitones = Math.Round(
                Math.Clamp(preset.AiPitchShiftSemitones, -24.0, 24.0) * 2.0,
                MidpointRounding.AwayFromZero) / 2.0;
            _aiNoiseGateDb = Math.Round(Math.Clamp(preset.AiNoiseGateDb, -65.0, -25.0), 1);
            _selectedComputeBackendOption = ComputeBackendOptions.FirstOrDefault(o => o.Backend == preset.AiComputePreference)
                                            ?? ComputeBackendOptions[0];
            _selectedStreamingMethod = preset.AiStreamingMethod;
            _selectedStreamingMethodOption = StreamingMethodOptions.FirstOrDefault(o => o.Method == _selectedStreamingMethod)
                                             ?? StreamingMethodOptions[0];

            var targetAiId = string.IsNullOrWhiteSpace(preset.SelectedAiVoiceId) ? "lana" : preset.SelectedAiVoiceId;
            SelectedAiVoiceCard = AiVoiceCards.FirstOrDefault(c => c.Id.Equals(targetAiId, StringComparison.OrdinalIgnoreCase))
                                  ?? AiVoiceCards.FirstOrDefault();

            NotifyAllMicBindingsChanged();
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateMicStudioChipHighlights();
        UpdateVoiceEffectCardHighlights();
        UpdateSavedMicChipHighlights();
        RefreshGpuHardwareBadge();
        PushVoiceParamsAndSave();

        if (UseSystemWideMicApo && SelectedMic is { IsApoHooked: false } mic)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(mic);
        }
        else
        {
            StatusMessage = $"Loaded saved mic preset '{preset.PresetName}' on '{SelectedMic?.FriendlyName ?? "Microphone"}'.";
        }
    }

    private void ToggleMicStartupPreset()
    {
        if (SelectedMic is null) return;

        if (SelectedSavedMicPreset is { IsStartupDefault: true } currentBootChip)
        {
            var clearedList = _savedState.SafeMicPresets
                .Select(p => p.Id.Equals(currentBootChip.Id, StringComparison.OrdinalIgnoreCase)
                    ? p with { IsStartupDefault = false }
                    : p)
                .ToList();

            _savedState = _savedState with { SavedMicPresets = clearedList };
            RefreshCurrentMicSavedPresets();
            SaveAndPushLiveConfig();
            StatusMessage = $"Cleared Windows Boot Default for '{SelectedMic.FriendlyName}'.";
            return;
        }

        if (SelectedSavedMicPreset is null)
        {
            if (string.IsNullOrWhiteSpace(MicPresetNameInput))
            {
                bool hasNamedStudio = !string.IsNullOrWhiteSpace(_activeMicStudioPresetName) &&
                                      !_activeMicStudioPresetName.Equals("Natural Clean", StringComparison.OrdinalIgnoreCase) &&
                                      !_activeMicStudioPresetName.Equals("Custom Studio", StringComparison.OrdinalIgnoreCase);
                if (hasNamedStudio)
                {
                    MicPresetNameInput = _activeMicStudioPresetName;
                }
                else
                {
                    string candidate = "Boot Default Mic";
                    int suffix = 2;
                    while (CurrentMicSavedPresets.Any(p => p.PresetName.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                    {
                        candidate = $"Boot Default Mic {suffix++}";
                    }
                    MicPresetNameInput = candidate;
                }
            }

            SaveMicDevicePreset();
        }

        var targetChip = SelectedSavedMicPreset;
        if (targetChip is null) return;

        var updatedList = _savedState.SafeMicPresets
            .Select(p =>
            {
                if (p.Id.Equals(targetChip.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return p with
                    {
                        IsStartupDefault = true,
                        EndpointGuid = SelectedMic.EndpointGuid,
                        DeviceName = SelectedMic.FriendlyName
                    };
                }

                if (p.IsStartupDefault && p.BelongsToDevice(SelectedMic.EndpointGuid, SelectedMic.FriendlyName))
                {
                    return p with { IsStartupDefault = false };
                }

                return p;
            })
            .ToList();

        _savedState = _savedState with { SavedMicPresets = updatedList };
        RefreshCurrentMicSavedPresets();
        MicPresetNameInput = targetChip.PresetName;
        SaveAndPushLiveConfig();
        EnsureWindowsStartupTaskRegisteredInBackground();

        if (UseSystemWideMicApo && SelectedMic is { IsApoHooked: false } mic)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(mic);
        }

        StatusMessage = UseSystemWideMicApo
            ? $"⚡ Set '{targetChip.PresetName}' as Windows Boot Default for '{SelectedMic.FriendlyName}' (24/7 system-wide Mic EQ applies automatically when Windows turns on)!"
            : $"⚡ Set '{targetChip.PresetName}' as Windows Boot Default for '{SelectedMic.FriendlyName}' — loaded automatically when Windows turns on!";
    }

    private void DeleteMicDevicePreset(SavedMicPresetChipViewModel? target)
    {
        if (target is null) return;

        var list = _savedState.SafeMicPresets
            .Where(p => !p.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _savedState = _savedState with { SavedMicPresets = list };
        if (string.Equals(_activeSavedMicPresetName, target.PresetName, StringComparison.OrdinalIgnoreCase))
        {
            _activeSavedMicPresetName = null;
        }
        MicPresetNameInput = string.Empty;

        RefreshCurrentMicSavedPresets();
        SaveAndPushLiveConfig();
        StatusMessage = $"Deleted saved mic preset '{target.PresetName}'.";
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
            _activeSavedMicPresetName = null;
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

        UpdateSavedMicChipHighlights();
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
            _activeSavedMicPresetName = null;
            RefreshAiVoiceCards(imported.Id);
            _aiPitchShiftSemitones = imported.RecommendedPitchSemitones;
            OnPropertyChanged(nameof(UseAiVoiceMode));
            OnPropertyChanged(nameof(AiPitchShiftSemitones));
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateSavedMicChipHighlights();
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
        var confirm = System.Windows.MessageBox.Show(
            "Repairing headset audio endpoints will briefly restart the Windows Audio service (Audiosrv).\n\n" +
            "Active Discord / VoIP calls or media playback will briefly disconnect for 2–3 seconds.\n\n" +
            "Proceed with audio repair?",
            "Confirm Windows Audio Service Restart",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);

        if (confirm != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        StopAllVoiceStreaming();

        await _main.ExecuteManagedOperationAsync("Repairing & Restoring Stock Headset Audio", async _ =>
        {
            var (_, msg) = await Task.Run(() => SoundCustomizerService.RepairBrokenApoEndpoints(forceCleanConfig: true));
            StatusMessage = msg;
        });

        _savedState = await Task.Run(() => SoundCustomizerService.LoadState());
        await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: true);
    }

    private async Task CreateVirtualMicOnlyAsync()
    {
        await _main.ExecuteManagedOperationAsync("Creating Signed WinState Virtual Microphone", async ct =>
        {
            var (_, pair, msg) = await VirtualMicProvisioningService.ProvisionVirtualMicAsync(ct);
            _virtualMicPair = pair;
            StatusMessage = msg;
        });

        await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: true);
    }

    private void ApplySpeakerPreset(SpeakerPresetOption preset)
    {
        _suppressUpdates = true;
        try
        {
            _activeSpeakerPresetName = preset.Name;
            _speakerPreampDb = preset.PreampDb;
            _speakerBassBoostDb = preset.BassBoostDb;
            _speakerClarityDb = preset.ClarityDb;
            for (var i = 0; i < 10; i++)
            {
                EqBands[i].SetGainSilent(preset.Bands10Db[i]);
            }
            if (!preset.Name.StartsWith("Flat", StringComparison.OrdinalIgnoreCase))
            {
                _isSpeakerEqEnabled = true;
                OnPropertyChanged(nameof(IsSpeakerEqEnabled));
                OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
            }
            OnPropertyChanged(nameof(ActiveSpeakerPresetName));
            OnPropertyChanged(nameof(SpeakerPreampDb));
            OnPropertyChanged(nameof(SpeakerBassBoostDb));
            OnPropertyChanged(nameof(SpeakerClarityDb));
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateSpeakerPresetChipHighlights();
        SaveAndPushLiveConfig();

        if (_isSpeakerEqEnabled && SelectedSpeaker is { IsApoHooked: false } spk)
        {
            _ = EnsureEndpointHookedAutomaticallyAsync(spk);
        }
        else
        {
            StatusMessage = $"Applied '{preset.Name}' EQ to '{SelectedSpeaker?.FriendlyName ?? "Speaker"}'.";
        }
    }

    private void ApplyMicStudioPreset(MicStudioPresetOption preset)
    {
        _suppressUpdates = true;
        try
        {
            _activeMicStudioPresetName = preset.Name;
            _activeSavedMicPresetName = null;
            _micGainDb = preset.GainDb;
            _micHighPass = preset.HighPass;
            _micWarmthDb = preset.WarmthDb;
            _micDeMudDb = preset.DeMudDb;
            _micPresenceDb = preset.PresenceDb;
            _micAirDb = preset.AirDb;

            OnPropertyChanged(nameof(ActiveMicStudioPresetName));
            OnPropertyChanged(nameof(MicGainDb));
            OnPropertyChanged(nameof(MicHighPass));
            OnPropertyChanged(nameof(MicWarmthDb));
            OnPropertyChanged(nameof(MicDeMudDb));
            OnPropertyChanged(nameof(MicPresenceDb));
            OnPropertyChanged(nameof(MicAirDb));
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateMicStudioChipHighlights();
        UpdateSavedMicChipHighlights();
        StatusMessage = $"Applied '{preset.Name}' studio tuning on '{SelectedMic?.FriendlyName ?? "Microphone"}'.";
        PushVoiceParamsAndSave();
    }

    private void ApplyVoiceEffectCard(VoiceEffectCardOption fx)
    {
        _suppressUpdates = true;
        try
        {
            _useAiVoiceMode = false;
            _activeSavedMicPresetName = null;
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

        UpdateVoiceEffectCardHighlights();
        UpdateSavedMicChipHighlights();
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

            await RefreshAudioDevicesAsync(ensureVirtualMicBrandedAndUnmuted: true);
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
        AiStreamingMethod: SelectedStreamingMethod,
        UseSystemWideMicApo: UseSystemWideMicApo,
        SavedDevicePresetName: _activeSavedMicPresetName);

    private void OnSpeakerCurveEdited()
    {
        if (_suppressUpdates) return;
        ActiveSpeakerPresetName = "Custom EQ";
        bool newlyEnabled = false;
        if (!_isSpeakerEqEnabled)
        {
            _isSpeakerEqEnabled = true;
            newlyEnabled = true;
            OnPropertyChanged(nameof(IsSpeakerEqEnabled));
            OnPropertyChanged(nameof(SelectedSpeakerHookBadge));
        }

        if (newlyEnabled && SelectedSpeaker is { IsApoHooked: false } spk)
        {
            SaveAndPushLiveConfig();
            _ = EnsureEndpointHookedAutomaticallyAsync(spk);
        }
        else
        {
            ScheduleLiveApply();
        }
    }

    private void LoadSpeakerProfileIntoUi(AudioEndpointInfo? speaker)
    {
        _suppressUpdates = true;
        try
        {
            var prof = speaker is not null
                ? SoundCustomizerService.FindBestMatchingSpeakerProfile(_savedState.SpeakerProfiles, speaker)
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

        UpdateSpeakerPresetChipHighlights();
    }

    private void LoadMicProfileIntoUi(AudioEndpointInfo? mic)
    {
        _suppressUpdates = true;
        try
        {
            var prof = mic is not null
                ? SoundCustomizerService.FindBestMatchingMicProfile(_savedState.MicProfiles, mic)
                  ?? MicTuningProfile.CreateDefault(mic.EndpointGuid, mic.FriendlyName)
                : MicTuningProfile.CreateDefault("", "");

            _isMicTuningEnabled = prof.IsEnabled;
            _useSystemWideMicApo = prof.UseSystemWideMicApo;
            _activeMicStudioPresetName = prof.StudioPresetName;
            _activeSavedMicPresetName = prof.SavedDevicePresetName;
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

            NotifyAllMicBindingsChanged();
        }
        finally
        {
            _suppressUpdates = false;
        }

        UpdateMicStudioChipHighlights();
        UpdateVoiceEffectCardHighlights();
        RefreshGpuHardwareBadge();
    }

    private void NotifyAllMicBindingsChanged()
    {
        OnPropertyChanged(nameof(IsMicTuningEnabled));
        OnPropertyChanged(nameof(UseSystemWideMicApo));
        OnPropertyChanged(nameof(SelectedMicHookBadge));
        OnPropertyChanged(nameof(ActiveMicStudioPresetName));
        OnPropertyChanged(nameof(ActiveMicPresetSummaryBadge));
        OnPropertyChanged(nameof(MicPresetNameInput));
        OnPropertyChanged(nameof(ShareMicPresetAcrossDevices));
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
    }

    private void ScheduleLiveApply()
    {
        _stateSaveDirty = true;
        if (!_liveDspDebounceTimer.IsEnabled)
        {
            _liveDspDebounceTimer.Start();
        }

        _diskSaveDebounceTimer.Stop();
        _diskSaveDebounceTimer.Start();
    }

    private void SyncUiProfilesIntoInMemoryState()
    {
        var nextSpeakers = _savedState.SpeakerProfiles.ToList();
        var nextMics = _savedState.MicProfiles.ToList();
        var optOuts = new HashSet<string>(_savedState.SafeExplicitlyUnhookedGuids, StringComparer.OrdinalIgnoreCase);

        if (SelectedSpeaker is not null)
        {
            nextSpeakers.RemoveAll(p => p.EndpointGuid.Equals(SelectedSpeaker.EndpointGuid, StringComparison.OrdinalIgnoreCase));
            nextSpeakers.Add(new SpeakerEqProfile(
                EndpointGuid: SelectedSpeaker.EndpointGuid,
                DeviceName: SelectedSpeaker.FriendlyName,
                IsEnabled: IsSpeakerEqEnabled,
                PresetName: ActiveSpeakerPresetName,
                PreampDb: SpeakerPreampDb,
                BassBoostDb: SpeakerBassBoostDb,
                ClarityDb: SpeakerClarityDb,
                Bands10Db: EqBands.Select(b => b.GainDb).ToArray()));

            if (IsSpeakerEqEnabled)
            {
                optOuts.Remove(SelectedSpeaker.EndpointGuid);
            }
        }

        if (SelectedMic is not null)
        {
            nextMics.RemoveAll(p => p.EndpointGuid.Equals(SelectedMic.EndpointGuid, StringComparison.OrdinalIgnoreCase));
            nextMics.Add(BuildCurrentMicProfile());

            if (UseSystemWideMicApo)
            {
                optOuts.Remove(SelectedMic.EndpointGuid);
            }
        }

        _savedState = _savedState with
        {
            SpeakerProfiles = nextSpeakers,
            MicProfiles = nextMics,
            ExplicitlyUnhookedEndpointGuids = optOuts.Count > 0 ? optOuts.ToList() : null
        };
    }

    private void SaveAndPushLiveConfig()
    {
        _liveDspDebounceTimer.Stop();
        _diskSaveDebounceTimer.Stop();
        _stateSaveDirty = false;

        SyncUiProfilesIntoInMemoryState();
        SoundCustomizerService.QueueLiveApoConfigWrite(_savedState);
        SoundCustomizerService.QueueSaveStateBackground(_savedState);
    }

    public void Dispose()
    {
        _main.PropertyChanged -= OnMainPropertyChanged;
        bool hadPendingLive = _liveDspDebounceTimer.IsEnabled;
        bool hadPendingSave = _diskSaveDebounceTimer.IsEnabled || _stateSaveDirty;
        _liveDspDebounceTimer.Stop();
        _diskSaveDebounceTimer.Stop();
        _meterTimer.Stop();

        if (hadPendingLive || hadPendingSave)
        {
            SyncUiProfilesIntoInMemoryState();
            if (hadPendingLive) SoundCustomizerService.QueueLiveApoConfigWrite(_savedState);
            if (hadPendingSave) SoundCustomizerService.QueueSaveStateBackground(_savedState);
        }

        _service.Dispose();
    }
}
