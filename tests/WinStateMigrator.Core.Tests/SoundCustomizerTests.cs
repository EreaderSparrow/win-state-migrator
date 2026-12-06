using System.Runtime.InteropServices;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class SoundCustomizerTests
{
    [Fact]
    public void ExtractEndpointGuid_ExtractsTrailingGuidFromMmDeviceId()
    {
        var guid = SoundCustomizerService.ExtractEndpointGuid("{0.0.0.00000000}.{ca78d8af-9a6a-4a9c-abef-c145cb843fbc}");
        Assert.Equal("{ca78d8af-9a6a-4a9c-abef-c145cb843fbc}", guid);
    }

    [Fact]
    public void EncodeVoiceFxChunkBase64_EncodesFiveNormalizedVstFloats()
    {
        var b64 = SoundCustomizerService.EncodeVoiceFxChunkBase64(
            pitchSemitones: 12.0,
            ringModPercent: 50.0,
            vibratoPercent: 25.0,
            crushPercent: 0.0,
            echoPercent: 100.0);

        var bytes = Convert.FromBase64String(b64);
        Assert.Equal(20, bytes.Length);

        var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
        Assert.Equal(1.0f, floats[0], precision: 3);
        Assert.Equal(0.5f, floats[1], precision: 3);
        Assert.Equal(0.25f, floats[2], precision: 3);
        Assert.Equal(0.0f, floats[3], precision: 3);
        Assert.Equal(1.0f, floats[4], precision: 3);
    }

    [Fact]
    public void BuildEqualizerApoConfigText_GeneratesScopedSpeakerEqAndMicVoiceFx()
    {
        var spk = new SpeakerEqProfile(
            EndpointGuid: "{11111111-2222-3333-4444-555555555555}",
            DeviceName: "Gaming Headphones",
            IsEnabled: true,
            PresetName: "Bass Boost",
            PreampDb: -3.5,
            BassBoostDb: 4.5,
            ClarityDb: 2.0,
            Bands10Db: [6.0, 5.0, 3.0, 1.0, 0, 0, 0.5, 1.0, 1.5, 2.0]);

        var mic = new MicTuningProfile(
            EndpointGuid: "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}",
            DeviceName: "Headset Mic",
            IsEnabled: true,
            StudioPresetName: "Podcast Broadcast",
            MicGainDb: 3.5,
            HighPassRumbleCut: true,
            WarmthDb: 3.0,
            DeMudDb: -3.5,
            PresenceDb: 4.0,
            AirDb: 2.5,
            VoiceEffect: VoiceEffectPresetKind.Chipmunk,
            PitchSemitones: 7.0,
            RobotRingModPercent: 0,
            AlienVibratoPercent: 0,
            RadioCrushPercent: 0,
            CaveEchoPercent: 0);

        var state = new SavedAudioCustomizerState([spk], [mic]);
        var cfg = SoundCustomizerService.BuildEqualizerApoConfigText(state, @"C:\Program Files\EqualizerAPO\VSTPlugins\wsm_voicefx.dll");

        Assert.Contains("Device: {11111111-2222-3333-4444-555555555555}", cfg);
        Assert.Contains("Preamp: -3.5 dB", cfg);
        Assert.Contains("GraphicEQ: 31 6.0;", cfg);
        Assert.Contains("Device: {aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", cfg);
        Assert.Contains("Filter: ON HPQ Fc 80 Hz Q 0.71", cfg);
        Assert.Contains("VSTPlugin: Library \"C:\\Program Files\\EqualizerAPO\\VSTPlugins\\wsm_voicefx.dll\" ChunkData \"", cfg);
    }

    [Fact]
    public void SaveAndLoadState_RoundTripsSpeakerAndMicProfiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WsmAudioTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "audio_customizer.json");

        try
        {
            var state = new SavedAudioCustomizerState(
                [SpeakerEqProfile.CreateFlat("{spk-1}", "Test Speakers") with { IsEnabled = true, BassBoostDb = 5.0 }],
                [MicTuningProfile.CreateDefault("{mic-1}", "Test Mic") with { IsEnabled = true, VoiceEffect = VoiceEffectPresetKind.SciFiRobot, RobotRingModPercent = 82 }]);

            SoundCustomizerService.SaveState(state, path);
            var loaded = SoundCustomizerService.LoadState(path);

            Assert.Single(loaded.SpeakerProfiles);
            Assert.Single(loaded.MicProfiles);
            Assert.Equal(5.0, loaded.SpeakerProfiles[0].BassBoostDb);
            Assert.Equal(VoiceEffectPresetKind.SciFiRobot, loaded.MicProfiles[0].VoiceEffect);
            Assert.Equal(82, loaded.MicProfiles[0].RobotRingModPercent);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
