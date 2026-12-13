using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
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
    public void IsTrueLoopbackEndpoint_RejectsOculusAndAcceptsWinStateVirtualMic()
    {
        Assert.False(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Render, "{00000000-0000-0000-0000-000000000001}", "Headphones (Oculus Virtual Audio Device)"));
        Assert.False(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Capture, "{00000000-0000-0000-0000-000000000002}", "Headset Microphone (Oculus Virtual Audio Device)"));
        Assert.False(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Render, "{00000000-0000-0000-0000-000000000003}", "Steam Streaming Speakers"));

        Assert.True(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Render, "{00000000-0000-0000-0000-000000000004}", "CABLE Input (VB-Audio Virtual Cable)"));
        Assert.True(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Capture, "{00000000-0000-0000-0000-000000000005}", "WinState Virtual Mic (VB-Audio Virtual Cable)"));
        Assert.True(VirtualMicProvisioningService.IsTrueLoopbackEndpoint(
            DataFlow.Render, "{00000000-0000-0000-0000-000000000006}", "Voicemeeter Input (VB-Audio Voicemeeter VAIO)"));
    }

    [Fact]
    public void EnsureCenteredStereoAndMixFormatAdapter_CentersLeftOnlyXlrAndAdaptsTo8ChannelMix()
    {
        var leftOnlyXlr = new LeftOnlyXlrSampleProvider(sampleRate: 48000);
        var centered = VoiceDspProcessor.EnsureCenteredStereo(leftOnlyXlr);

        var stereoBuf = new float[200];
        var readStereo = centered.Read(stereoBuf, 0, stereoBuf.Length);
        Assert.Equal(200, readStereo);

        // Verify Right channel (odd indices) received identical centered signal from Left XLR Input 1
        for (var f = 0; f < 100; f++)
        {
            Assert.Equal(stereoBuf[f * 2], stereoBuf[f * 2 + 1], precision: 5);
        }

        // Verify adaptation to an 8-channel 44100 Hz WASAPI MixFormat (such as VB-Cable Pack 45)
        var eightChMix = WaveFormat.CreateIeeeFloatWaveFormat(44100, 8);
        var waveProvider = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(centered, eightChMix);
        var outBytes = new byte[512 * 8 * sizeof(float)];
        var bytesRead = waveProvider.Read(outBytes, 0, outBytes.Length);
        Assert.True(bytesRead > 0);

        var outFloats = MemoryMarshal.Cast<byte, float>(outBytes.AsSpan(0, bytesRead)).ToArray();
        int frames = outFloats.Length / 8;
        bool hasSignalOnFrontStereo = false;
        for (var f = 0; f < frames; f++)
        {
            if (Math.Abs(outFloats[f * 8]) > 0.05f && Math.Abs(outFloats[f * 8 + 1]) > 0.05f)
            {
                hasSignalOnFrontStereo = true;
            }
            for (var ch = 2; ch < 8; ch++)
            {
                Assert.Equal(0.0f, outFloats[f * 8 + ch]);
            }
        }
        Assert.True(hasSignalOnFrontStereo);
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
    public void BuildEqualizerApoConfigText_GeneratesPureSpeakerEqWithoutUnsafeVst()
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
        var cfg = SoundCustomizerService.BuildEqualizerApoConfigText(state);

        Assert.Contains("Device: {11111111-2222-3333-4444-555555555555}", cfg);
        Assert.Contains("Preamp: -3.5 dB", cfg);
        Assert.Contains("GraphicEQ: 31 6.0;", cfg);
        Assert.Contains("Device: none", cfg);
        Assert.DoesNotContain("VSTPlugin:", cfg);
    }

    [Fact]
    public void VoiceDspProcessor_ProcessesPitchAndEffectsSafelyWithoutNaNOrClipping()
    {
        var source = new SyntheticSineSampleProvider(sampleRate: 48000, channels: 2);
        var dsp = new VoiceDspProcessor(source);

        var profile = MicTuningProfile.CreateDefault("{mic-test}", "Test Mic") with
        {
            VoiceEffect = VoiceEffectPresetKind.SciFiRobot,
            PitchSemitones = 7.0,
            RobotRingModPercent = 75.0,
            AlienVibratoPercent = 40.0,
            RadioCrushPercent = 35.0,
            CaveEchoPercent = 60.0
        };
        dsp.UpdateFromProfile(profile);

        var buffer = new float[4800 * 2];
        var read = dsp.Read(buffer, 0, buffer.Length);

        Assert.Equal(buffer.Length, read);
        Assert.All(buffer, sample =>
        {
            Assert.True(float.IsFinite(sample), "Output sample must never be NaN or Infinity.");
            Assert.InRange(sample, -0.95f, 0.95f);
        });
        Assert.Contains(buffer, s => Math.Abs(s) > 0.01f);
    }

    [Theory]
    [InlineData(VoiceEffectPresetKind.SultryFeminine, 4.2, 0.0)]
    [InlineData(VoiceEffectPresetKind.FemaleAnime, 6.4, 0.0)]
    [InlineData(VoiceEffectPresetKind.AfroBaritone, -2.8, 0.0)]
    [InlineData(VoiceEffectPresetKind.HardAutoTune, 0.0, 100.0)]
    public void VoiceDspProcessor_ProcessesNewFormantAndAutoTunePresetsCleanly(
        VoiceEffectPresetKind kind,
        double pitchSemitones,
        double autoTuneSnapPercent)
    {
        var source = new SyntheticSineSampleProvider(sampleRate: 48000, channels: 2);
        var dsp = new VoiceDspProcessor(source);

        var profile = MicTuningProfile.CreateDefault("{mic-fx}", "Test Mic") with
        {
            VoiceEffect = kind,
            PitchSemitones = pitchSemitones,
            AutoTuneSnapPercent = autoTuneSnapPercent,
            WarmthDb = 2.0,
            DeMudDb = -2.0,
            PresenceDb = 3.0,
            AirDb = 2.5
        };
        dsp.UpdateFromProfile(profile);

        var buffer = new float[9600 * 2];
        var read = dsp.Read(buffer, 0, buffer.Length);

        Assert.Equal(buffer.Length, read);
        Assert.All(buffer, sample =>
        {
            Assert.True(float.IsFinite(sample));
            Assert.InRange(sample, -0.95f, 0.95f);
        });
        Assert.Contains(buffer, s => Math.Abs(s) > 0.02f);
        Assert.True(dsp.PeakLevel > 0.01f);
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

    [Fact]
    public void EmbeddedApoEngineArchive_IsBundledInsideCoreAssemblyWithAllRuntimeDlls()
    {
        using var stream = typeof(SoundCustomizerService).Assembly
            .GetManifestResourceStream(SoundCustomizerService.EmbeddedApoArchiveResourceName);
        Assert.NotNull(stream);

        using var zip = new System.IO.Compression.ZipArchive(stream!, System.IO.Compression.ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("EqualizerAPO.dll", names);
        Assert.Contains("fftw3f.dll", names);
        Assert.Contains("sndfile.dll", names);
        Assert.Contains("msvcp140.dll", names);
        Assert.Contains("vcruntime140.dll", names);
        Assert.Contains("vcruntime140_1.dll", names);
        Assert.True(SoundCustomizerService.IsBuiltInOrSystemApoAvailable());
    }

    [Fact]
    public void SavedDevicePresets_ScopePerDeviceWithUsbGuidFallbackAndOptionalSharing()
    {
        var razerNewPort = new AudioEndpointInfo(
            "{0.0.0.00000000}.{91c11bf7-4108-49bf-b3ae-5e019d7a8eee}",
            "{91c11bf7-4108-49bf-b3ae-5e019d7a8eee}",
            "Speakers (Razer USB Sound Card)",
            AudioDeviceFlowKind.OutputSpeaker,
            true,
            true);

        var alienwareHeadset = new AudioEndpointInfo(
            "{0.0.0.00000000}.{a1feaf1f-d316-4ef7-90d6-13e44a4261bb}",
            "{a1feaf1f-d316-4ef7-90d6-13e44a4261bb}",
            "Headphones (AWPRO H Wireless Game)",
            AudioDeviceFlowKind.OutputSpeaker,
            false,
            false);

        // Preset saved when Razer was plugged into an older USB port GUID
        var razerPreset = new SavedSpeakerDevicePreset(
            Id: "p1",
            PresetName: "Razer V-Shape Bass",
            EndpointGuid: "{5eeb0953-68fa-4490-9640-45823b208fe0}",
            DeviceName: "Speakers (Razer USB Sound Card)",
            PreampDb: -6.0,
            BassBoostDb: 8.0,
            ClarityDb: 2.5,
            Bands10Db: [8, 6, 3, 0, -1, -2, 0, 2, 4, 6],
            SharedAcrossAllSpeakers: false);

        var sharedSpeakerPreset = razerPreset with
        {
            Id = "p2",
            PresetName = "Universal Late Night",
            SharedAcrossAllSpeakers = true
        };

        Assert.True(razerPreset.MatchesSpeaker(razerNewPort));
        Assert.False(razerPreset.MatchesSpeaker(alienwareHeadset));
        Assert.True(sharedSpeakerPreset.MatchesSpeaker(alienwareHeadset));

        var minifuseMic = new AudioEndpointInfo(
            "{0.0.1.00000000}.{87a21676-5c34-4240-a28f-e9d14bc88566}",
            "{87a21676-5c34-4240-a28f-e9d14bc88566}",
            "Input 1 (Minifuse 1)",
            AudioDeviceFlowKind.InputMicrophone,
            true,
            false);

        var headsetMic = new AudioEndpointInfo(
            "{0.0.1.00000000}.{71a2f941-15ef-465f-b8d7-2634ad3773a7}",
            "{71a2f941-15ef-465f-b8d7-2634ad3773a7}",
            "Headset Microphone (AWPRO H Wireless Chat)",
            AudioDeviceFlowKind.InputMicrophone,
            false,
            false);

        var xlrPreset = new SavedMicDevicePreset(
            Id: "m1",
            PresetName: "XLR Podcast + Rick AI",
            EndpointGuid: "{87a21676-5c34-4240-a28f-e9d14bc88566}",
            DeviceName: "Input 1 (Minifuse 1)",
            StudioPresetName: "Podcast Broadcast",
            MicGainDb: 3.5,
            HighPassRumbleCut: true,
            WarmthDb: 3.0,
            DeMudDb: -3.5,
            PresenceDb: 3.5,
            AirDb: 2.0,
            UseSystemWideMicApo: true,
            UseAiVoiceChanger: true,
            SelectedAiVoiceId: "rick_grimes",
            AiPitchShiftSemitones: 0.0,
            SharedAcrossAllMics: false);

        Assert.True(xlrPreset.MatchesMic(minifuseMic));
        Assert.False(xlrPreset.MatchesMic(headsetMic));
    }

    [Fact]
    public void LegacyJsonAndSystemWideMicApoConfig_RoundTripsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WsmAudioLegacy_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "audio_customizer.json");

        try
        {
            // Simulate legacy v2.0.0 JSON without savedSpeakerPresets or savedMicPresets
            const string legacyJson = """
            {
              "speakerProfiles": [
                {
                  "endpointGuid": "{91c11bf7-4108-49bf-b3ae-5e019d7a8eee}",
                  "deviceName": "Speakers (Razer USB Sound Card)",
                  "isEnabled": true,
                  "presetName": "Custom EQ",
                  "preampDb": -6.0,
                  "bassBoostDb": 5.0,
                  "clarityDb": 1.5,
                  "bands10Db": [6, 4, 2, 0, -1, -1, 0, 1, 2, 4]
                }
              ],
              "micProfiles": [
                {
                  "endpointGuid": "{87a21676-5c34-4240-a28f-e9d14bc88566}",
                  "deviceName": "Input 1 (Minifuse 1)",
                  "isEnabled": true,
                  "studioPresetName": "Podcast Broadcast",
                  "micGainDb": 4.0,
                  "highPassRumbleCut": true,
                  "warmthDb": 3.0,
                  "deMudDb": -3.5,
                  "presenceDb": 4.0,
                  "airDb": 2.5,
                  "voiceEffect": 0,
                  "pitchSemitones": 0,
                  "robotRingModPercent": 0,
                  "alienVibratoPercent": 0,
                  "radioCrushPercent": 0,
                  "caveEchoPercent": 0
                }
              ],
              "autoSwitchDefaultMicForDiscord": true,
              "savedRealDefaultMicId": null
            }
            """;

            File.WriteAllText(path, legacyJson);
            var loaded = SoundCustomizerService.LoadState(path);

            Assert.NotNull(loaded.SavedSpeakerPresets);
            Assert.NotNull(loaded.SavedMicPresets);
            Assert.Empty(loaded.SafeSpeakerPresets);
            Assert.Empty(loaded.SafeMicPresets);
            Assert.False(loaded.MicProfiles[0].UseSystemWideMicApo);

            // Enable Always-On System-Wide Mic APO EQ and verify EqualizerAPO filter output
            var updatedMic = loaded.MicProfiles[0] with { UseSystemWideMicApo = true };
            var updatedState = loaded with
            {
                MicProfiles = [updatedMic],
                SavedSpeakerPresets =
                [
                    new SavedSpeakerDevicePreset(
                        "sp1",
                        "FPS Competitive",
                        "{91c11bf7-4108-49bf-b3ae-5e019d7a8eee}",
                        "Speakers (Razer USB Sound Card)",
                        -2.5,
                        -2.0,
                        3.0,
                        [-4, -3, -2, -1, 1, 3, 5, 4.5, 2.5, 1])
                ],
                SavedMicPresets =
                [
                    new SavedMicDevicePreset(
                        "mp1",
                        "Minifuse Broadcast",
                        "{87a21676-5c34-4240-a28f-e9d14bc88566}",
                        "Input 1 (Minifuse 1)",
                        "Podcast Broadcast",
                        4.0,
                        true,
                        3.0,
                        -3.5,
                        4.0,
                        2.5,
                        UseSystemWideMicApo: true)
                ]
            };

            var apoText = SoundCustomizerService.BuildEqualizerApoConfigText(updatedState);
            Assert.Contains("Device: {91c11bf7-4108-49bf-b3ae-5e019d7a8eee}", apoText);
            Assert.Contains("Device: {87a21676-5c34-4240-a28f-e9d14bc88566}", apoText);
            Assert.Contains("Filter: ON HPQ Fc 80 Hz Q 0.71", apoText);
            Assert.Contains("Filter: ON PK Fc 155 Hz Gain 3.0 dB Q 0.85", apoText);
            Assert.Contains("Filter: ON PK Fc 3200 Hz Gain 4.0 dB Q 0.90", apoText);

            SoundCustomizerService.SaveState(updatedState, path);
            var reloaded = SoundCustomizerService.LoadState(path);
            Assert.Single(reloaded.SafeSpeakerPresets);
            Assert.Single(reloaded.SafeMicPresets);
            Assert.Equal("FPS Competitive", reloaded.SafeSpeakerPresets[0].PresetName);
            Assert.Equal("Minifuse Broadcast", reloaded.SafeMicPresets[0].PresetName);
            Assert.True(reloaded.MicProfiles[0].UseSystemWideMicApo);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class SyntheticSineSampleProvider(int sampleRate, int channels) : ISampleProvider
    {
        private int _sampleIndex;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (i == 10)
                {
                    buffer[offset + i] = float.NaN; // verify NaN immunity
                }
                else if (i == 20)
                {
                    buffer[offset + i] = 15.0f; // verify extreme spike soft-limiting
                }
                else
                {
                    buffer[offset + i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 220.0 * (_sampleIndex++ / (double)sampleRate)));
                }
            }
            return count;
        }
    }

    private sealed class LeftOnlyXlrSampleProvider(int sampleRate) : ISampleProvider
    {
        private int _frameIndex;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            for (var f = 0; f < frames; f++)
            {
                buffer[offset + f * 2] = (float)(0.45 * Math.Sin(2.0 * Math.PI * 300.0 * (_frameIndex++ / (double)sampleRate)));
                buffer[offset + f * 2 + 1] = 0.0f; // silent Right channel (single XLR interface)
            }
            return frames * 2;
        }
    }
}
