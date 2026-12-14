using System.Text.Json.Serialization;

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

    public bool MatchesEndpointGuid(string? guid) =>
        !string.IsNullOrWhiteSpace(guid) &&
        EndpointGuid.Equals(guid, StringComparison.OrdinalIgnoreCase);

    public bool MatchesDeviceNameFallback(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName) &&
        !string.IsNullOrWhiteSpace(DeviceName) &&
        DeviceName.Equals(friendlyName, StringComparison.OrdinalIgnoreCase);
}

public sealed record SavedSpeakerDevicePreset(
    string Id,
    string PresetName,
    string EndpointGuid,
    string DeviceName,
    double PreampDb,
    double BassBoostDb,
    double ClarityDb,
    double[] Bands10Db,
    bool SharedAcrossAllSpeakers = false,
    bool IsStartupDefault = false)
{
    public bool MatchesSpeaker(AudioEndpointInfo? speaker)
    {
        if (speaker is null) return false;
        if (SharedAcrossAllSpeakers) return true;
        return BelongsToDevice(speaker.EndpointGuid, speaker.FriendlyName);
    }

    public bool BelongsToDevice(string? endpointGuid, string? friendlyName)
    {
        if (!string.IsNullOrWhiteSpace(EndpointGuid) &&
            !string.IsNullOrWhiteSpace(endpointGuid) &&
            EndpointGuid.Equals(endpointGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(DeviceName) &&
               !string.IsNullOrWhiteSpace(friendlyName) &&
               DeviceName.Equals(friendlyName, StringComparison.OrdinalIgnoreCase);
    }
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
    AiVoiceStreamingMethod AiStreamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola,
    bool UseSystemWideMicApo = false,
    string? SavedDevicePresetName = null)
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
        AiStreamingMethod: AiVoiceStreamingMethod.MethodA_LowLatencySola,
        UseSystemWideMicApo: false,
        SavedDevicePresetName: null);

    public bool MatchesEndpointGuid(string? guid) =>
        !string.IsNullOrWhiteSpace(guid) &&
        EndpointGuid.Equals(guid, StringComparison.OrdinalIgnoreCase);

    public bool MatchesDeviceNameFallback(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName) &&
        !string.IsNullOrWhiteSpace(DeviceName) &&
        DeviceName.Equals(friendlyName, StringComparison.OrdinalIgnoreCase);
}

public sealed record SavedMicDevicePreset(
    string Id,
    string PresetName,
    string EndpointGuid,
    string DeviceName,
    string StudioPresetName,
    double MicGainDb,
    bool HighPassRumbleCut,
    double WarmthDb,
    double DeMudDb,
    double PresenceDb,
    double AirDb,
    bool UseSystemWideMicApo = false,
    VoiceEffectPresetKind VoiceEffect = VoiceEffectPresetKind.None,
    double PitchSemitones = 0.0,
    double RobotRingModPercent = 0.0,
    double AlienVibratoPercent = 0.0,
    double RadioCrushPercent = 0.0,
    double CaveEchoPercent = 0.0,
    double AutoTuneSnapPercent = 0.0,
    bool UseAiVoiceChanger = false,
    string? SelectedAiVoiceId = null,
    double AiPitchShiftSemitones = 12.0,
    double AiNoiseGateDb = -52.0,
    AiComputeBackend AiComputePreference = AiComputeBackend.AutoGpu,
    AiVoiceStreamingMethod AiStreamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola,
    bool SharedAcrossAllMics = false,
    bool IsStartupDefault = false)
{
    public bool MatchesMic(AudioEndpointInfo? mic)
    {
        if (mic is null) return false;
        if (SharedAcrossAllMics) return true;
        return BelongsToDevice(mic.EndpointGuid, mic.FriendlyName);
    }

    public bool BelongsToDevice(string? endpointGuid, string? friendlyName)
    {
        if (!string.IsNullOrWhiteSpace(EndpointGuid) &&
            !string.IsNullOrWhiteSpace(endpointGuid) &&
            EndpointGuid.Equals(endpointGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(DeviceName) &&
               !string.IsNullOrWhiteSpace(friendlyName) &&
               DeviceName.Equals(friendlyName, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record VirtualLoopbackPair(
    AudioEndpointInfo RenderFeedEndpoint,
    AudioEndpointInfo CaptureVirtualMicEndpoint);

public sealed record SavedAudioCustomizerState(
    List<SpeakerEqProfile> SpeakerProfiles,
    List<MicTuningProfile> MicProfiles,
    bool AutoSwitchDefaultMicForDiscord = true,
    string? SavedRealDefaultMicId = null,
    List<SavedSpeakerDevicePreset>? SavedSpeakerPresets = null,
    List<SavedMicDevicePreset>? SavedMicPresets = null,
    List<string>? ExplicitlyUnhookedEndpointGuids = null)
{
    [JsonIgnore]
    public List<SavedSpeakerDevicePreset> SafeSpeakerPresets => SavedSpeakerPresets ?? [];

    [JsonIgnore]
    public List<SavedMicDevicePreset> SafeMicPresets => SavedMicPresets ?? [];

    [JsonIgnore]
    public List<string> SafeExplicitlyUnhookedGuids => ExplicitlyUnhookedEndpointGuids ?? [];

    public SavedAudioCustomizerState Normalize()
    {
        var speakers = (SpeakerProfiles ?? [])
            .Select(p => p with { Bands10Db = NormalizeBands(p.Bands10Db) })
            .ToList();

        var mics = (MicProfiles ?? []).ToList();

        var speakerPresets = (SavedSpeakerPresets ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.PresetName))
            .Select(p => p with { Bands10Db = NormalizeBands(p.Bands10Db) })
            .ToList();

        var micPresets = (SavedMicPresets ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.PresetName))
            .ToList();

        var unhooked = (ExplicitlyUnhookedEndpointGuids ?? [])
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return this with
        {
            SpeakerProfiles = speakers,
            MicProfiles = mics,
            SavedSpeakerPresets = speakerPresets,
            SavedMicPresets = micPresets,
            ExplicitlyUnhookedEndpointGuids = unhooked.Count > 0 ? unhooked : null
        };
    }

    private static double[] NormalizeBands(double[]? bands)
    {
        var result = new double[10];
        if (bands is not null)
        {
            Array.Copy(bands, result, Math.Min(10, bands.Length));
        }
        return result;
    }
}
