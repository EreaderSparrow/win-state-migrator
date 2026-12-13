namespace WinStateMigrator.Core.Models;

public enum AudioDeviceFlowKind
{
    OutputSpeaker,
    InputMicrophone
}

public enum VoiceEffectPresetKind
{
    None,
    SultryFeminine,
    FemaleAnime,
    AfroBaritone,
    HardAutoTune,
    Chipmunk,
    AnimeSmol,
    DeepDemon,
    GiantTitan,
    SciFiRobot,
    UfoAlien,
    WalkieTalkie,
    Retro8Bit,
    CaveEcho,
    UnderwaterWall,
    Custom
}

public sealed record AudioEndpointInfo(
    string MmDeviceId,
    string EndpointGuid,
    string FriendlyName,
    AudioDeviceFlowKind Flow,
    bool IsDefault,
    bool IsApoHooked)
{
    public string DisplayLabel => IsDefault ? $"★ {FriendlyName} (Default)" : FriendlyName;
}

public sealed record SpeakerEqProfile(
    string EndpointGuid,
    string DeviceName,
    bool IsEnabled,
    string PresetName,
    double PreampDb,
    double BassBoostDb,
    double ClarityDb,
    double[] Bands10Db) // 31, 62, 125, 250, 500, 1k, 2k, 4k, 8k, 16k Hz
{
    public static readonly int[] StandardFrequenciesHz = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public static SpeakerEqProfile CreateFlat(string endpointGuid, string deviceName) => new(
        EndpointGuid: endpointGuid,
        DeviceName: deviceName,
        IsEnabled: false,
        PresetName: "Flat (Pure)",
        PreampDb: 0.0,
        BassBoostDb: 0.0,
        ClarityDb: 0.0,
        Bands10Db: new double[10]);
}

public sealed record MicTuningProfile(
    string EndpointGuid,
    string DeviceName,
    bool IsEnabled,
    string StudioPresetName,
    double MicGainDb,
    bool HighPassRumbleCut,
    double WarmthDb,
    double DeMudDb,
    double PresenceDb,
    double AirDb,
    VoiceEffectPresetKind VoiceEffect,
    double PitchSemitones,
    double RobotRingModPercent,
    double AlienVibratoPercent,
    double RadioCrushPercent,
    double CaveEchoPercent,
    double AutoTuneSnapPercent = 0.0,
    bool UseAiVoiceChanger = false,
    string? SelectedAiVoiceId = null,
    double AiPitchShiftSemitones = 12.0,
    double AiNoiseGateDb = -52.0,
    AiComputeBackend AiComputePreference = AiComputeBackend.AutoGpu,
    AiVoiceStreamingMethod AiStreamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola)
{
    public static MicTuningProfile CreateDefault(string endpointGuid, string deviceName) => new(
        EndpointGuid: endpointGuid,
        DeviceName: deviceName,
        IsEnabled: false,
        StudioPresetName: "Natural Clean",
        MicGainDb: 0.0,
        HighPassRumbleCut: true,
        WarmthDb: 0.0,
        DeMudDb: 0.0,
        PresenceDb: 0.0,
        AirDb: 0.0,
        VoiceEffect: VoiceEffectPresetKind.None,
        PitchSemitones: 0.0,
        RobotRingModPercent: 0.0,
        AlienVibratoPercent: 0.0,
        RadioCrushPercent: 0.0,
        CaveEchoPercent: 0.0,
        AutoTuneSnapPercent: 0.0,
        UseAiVoiceChanger: false,
        SelectedAiVoiceId: null,
        AiPitchShiftSemitones: 12.0,
        AiNoiseGateDb: -52.0,
        AiComputePreference: AiComputeBackend.AutoGpu,
        AiStreamingMethod: AiVoiceStreamingMethod.MethodA_LowLatencySola);
}

public sealed record VirtualLoopbackPair(
    AudioEndpointInfo RenderFeedEndpoint,
    AudioEndpointInfo CaptureVirtualMicEndpoint);

public sealed record SavedAudioCustomizerState(
    List<SpeakerEqProfile> SpeakerProfiles,
    List<MicTuningProfile> MicProfiles,
    bool AutoSwitchDefaultMicForDiscord = true,
    string? SavedRealDefaultMicId = null);
