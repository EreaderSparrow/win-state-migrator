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
