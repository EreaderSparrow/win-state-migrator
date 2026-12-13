using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class AiVoiceEngineTests
{
    [Fact]
    public void DxgiAdapterHelper_EnumeratesAdaptersAndCreatesValidSessionOptions()
    {
        var adapters = DxgiAdapterHelper.EnumerateHardwareAdapters();
        Assert.NotNull(adapters);
        Assert.All(adapters, a =>
        {
            Assert.False(a.IsSoftware);
            Assert.NotEqual(0x1414u, a.VendorId);
            Assert.False(string.IsNullOrWhiteSpace(a.Name));
            Assert.False(string.IsNullOrWhiteSpace(a.VendorName));
        });

        var badge = DxgiAdapterHelper.GetHardwareSummaryBadge();
        Assert.False(string.IsNullOrWhiteSpace(badge));

        byte[] minimalAddOnnx = BuildMinimalFloatAddOnnxModel();

        using (var autoOpts = DxgiAdapterHelper.CreateSessionOptions(
                   AiComputeBackend.AutoGpu,
                   out string providerLabel,
                   out string deviceName))
        {
            Assert.True(providerLabel is "DirectML" or "CPU");
            Assert.False(string.IsNullOrWhiteSpace(deviceName));

            using var session = new InferenceSession(minimalAddOnnx, autoOpts);
            float[] inputData = [1.0f, 2.5f, -3.0f, 4.25f];
            var inputTensor = new DenseTensor<float>(inputData, [1, 4]);
            using var results = session.Run([NamedOnnxValue.CreateFromTensor("X", inputTensor)]);
            var output = results.First().AsEnumerable<float>().ToArray();

            Assert.Equal(4, output.Length);
            Assert.Equal(2.0f, output[0], precision: 4);
            Assert.Equal(5.0f, output[1], precision: 4);
            Assert.Equal(-6.0f, output[2], precision: 4);
            Assert.Equal(8.5f, output[3], precision: 4);
        }

        using (var cpuOpts = DxgiAdapterHelper.CreateSessionOptions(
                   AiComputeBackend.CpuOnly,
                   out string cpuProvider,
                   out string cpuDevice))
        {
            Assert.Equal("CPU", cpuProvider);
            Assert.Contains("CPU", cpuDevice, StringComparison.OrdinalIgnoreCase);

            using var cpuSession = new InferenceSession(minimalAddOnnx, cpuOpts);
            Assert.Single(cpuSession.InputMetadata);
        }
    }

    [Fact]
    public void ContentVecWindowMath_ProducesExactFrameCounts()
    {
        // GPU default: 32 frames -> 10,320 samples @ 16 kHz
        int gpuSamples = RvcOnnxPipeline.GetRequiredInputSamples16k(32);
        Assert.Equal(10_320, gpuSamples);
        Assert.Equal(32, RvcOnnxPipeline.ComputeExpectedContentVecFrames(gpuSamples));

        // CPU fallback: 24 frames -> 7,760 samples @ 16 kHz
        int cpuSamples = RvcOnnxPipeline.GetRequiredInputSamples16k(24);
        Assert.Equal(7_760, cpuSamples);
        Assert.Equal(24, RvcOnnxPipeline.ComputeExpectedContentVecFrames(cpuSamples));

        // Sweep arbitrary frame counts [8..96] to prove exactness of N_16k = cvFrames * 320 + 80
        for (int cvFrames = 8; cvFrames <= 96; cvFrames += 4)
        {
            int n16k = RvcOnnxPipeline.GetRequiredInputSamples16k(cvFrames);
            Assert.Equal(cvFrames * 320 + 80, n16k);
            Assert.Equal(cvFrames, RvcOnnxPipeline.ComputeExpectedContentVecFrames(n16k));
        }

        // Verify RVC coarse mel pitch quantization: 0 for unvoiced, monotonic 1..255 across 50..1100 Hz
        Assert.Equal(0L, RvcOnnxPipeline.QuantizeCoarseMelPitch(0.0));
        Assert.Equal(0L, RvcOnnxPipeline.QuantizeCoarseMelPitch(-15.0));
        Assert.Equal(0L, RvcOnnxPipeline.QuantizeCoarseMelPitch(double.NaN));

        Assert.Equal(1L, RvcOnnxPipeline.QuantizeCoarseMelPitch(50.0));
        Assert.Equal(255L, RvcOnnxPipeline.QuantizeCoarseMelPitch(1100.0));

        long prevCoarse = 1L;
        for (int hz = 50; hz <= 1100; hz += 5)
        {
            long coarse = RvcOnnxPipeline.QuantizeCoarseMelPitch(hz);
            Assert.InRange(coarse, 1L, 255L);
            Assert.True(coarse >= prevCoarse, $"Expected monotonic mel bin at {hz} Hz: {coarse} < {prevCoarse}");
            prevCoarse = coarse;
        }
    }

    [Fact]
    public void SolaOverlapAddCrossfader_StitchesContinuousSineHopsWithoutClicksOrNaN()
    {
        const int sampleRate = 40_000;
        const int rvcFrames = 64;
        const int windowSamples = rvcFrames * 400; // 25,600 samples (640 ms)
        const int hopSamples = 16 * 400;           // 6,400 samples (160 ms)
        const int tailTrimSamples = 1 * 400;       // 400 samples (10 ms)
        const int fadeSamples = 1_200;             // 30 ms
        const int solaSearchSamples = 100;         // ±2.5 ms (220 Hz period is 4.545 ms -> half period ±2.27 ms)

        var sola = new SolaOverlapAddCrossfader(
            sampleRate,
            hopSamples,
            tailTrimSamples,
            fadeSamples,
            solaSearchSamples);

        const double freqHz = 220.0;
        const float amplitude = 0.6f;
        const int numHops = 12;

        // Deliberate phase offsets (in samples, within ±half-period = ±90 samples) per independent RVC window
        int[] phaseJitterSamples = [0, 63, -74, 82, -55, 41, -85, 29, 77, -62, 18, -49];

        var windowBuf = new float[windowSamples];
        var hopOut = new float[hopSamples];
        var stitched = new List<float>(numHops * hopSamples);

        for (int h = 0; h < numHops; h++)
        {
            int jitter = phaseJitterSamples[h];
            long baseSampleIdx = (long)h * hopSamples + jitter;

            for (int i = 0; i < windowSamples; i++)
            {
                double t = (baseSampleIdx + i) / (double)sampleRate;
                windowBuf[i] = amplitude * (float)Math.Sin(2.0 * Math.PI * freqHz * t);
            }

            // Inject an isolated NaN outside the silence path on one window to verify NaN sanitization
            if (h == 3)
            {
                windowBuf[0] = float.NaN;
            }

            int emitted = sola.ProcessHop(windowBuf, hopOut);
            Assert.Equal(hopSamples, emitted);
            stitched.AddRange(hopOut);
        }

        Assert.Equal(numHops * hopSamples, stitched.Count);
        Assert.All(stitched, s => Assert.True(float.IsFinite(s)));

        // Theoretical max sample-to-sample step of 0.6 * sin(2*pi*220*t) @ 40 kHz is:
        // 0.6 * 2 * pi * 220 / 40000 = 0.020735.
        // Without SOLA alignment, phase jumps of ±85 samples would cause massive ~1.10 click spikes at hop boundaries!
        float maxAdjacentDelta = 0.0f;
        for (int i = fadeSamples + 1; i < stitched.Count; i++)
        {
            float delta = MathF.Abs(stitched[i] - stitched[i - 1]);
            if (delta > maxAdjacentDelta)
            {
                maxAdjacentDelta = delta;
            }
        }

        Assert.InRange(maxAdjacentDelta, 0.015f, 0.035f);

        // Verify smooth noise-gate silence fade-out has zero click discontinuities
        var silenceHop = new float[hopSamples];
        int silenceEmitted = sola.ProcessSilenceHop(silenceHop);
        Assert.Equal(hopSamples, silenceEmitted);
        Assert.All(silenceHop, s => Assert.True(float.IsFinite(s)));

        float boundaryStepToSilence = MathF.Abs(silenceHop[0] - stitched[^1]);
        Assert.True(boundaryStepToSilence < 0.035f, $"Expected smooth fade-out start, got step {boundaryStepToSilence}");
        Assert.Equal(0.0f, silenceHop[^1], precision: 5);
    }

    [Fact]
    public void AiVoiceModelCatalog_ReturnsSixVerifiedBuiltInModelsAndHandlesLegacyProfileJson()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WsmAiCatalogTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var catalog = new AiVoiceModelCatalogService(tempRoot);
            var builtIns = catalog.GetAllVoiceModels();

            Assert.Equal(7, builtIns.Count);
            string[] expectedIds = ["rick_grimes", "lana", "woman_2", "woman_3", "woman_1", "travisscottv2", "donaldtrump"];
            Assert.Equal(expectedIds, builtIns.Select(m => m.Id).ToArray());

            Assert.All(builtIns, m =>
            {
                Assert.True(m.IsBuiltIn);
                Assert.False(m.IsDownloaded);
                Assert.True(m.ExpectedSizeBytes > 100_000_000L);
                Assert.NotNull(m.DownloadUrl);
                Assert.StartsWith("https://", m.DownloadUrl);
                Assert.NotNull(m.ExpectedSha256);
                Assert.Equal(64, m.ExpectedSha256!.Length);
                Assert.Contains("MB", m.SizeDisplayMb);
            });

            var rick = builtIns.Single(m => m.Id == "rick_grimes");
            Assert.Equal(48000, rick.NativeSampleRateHz);

            var woman3 = builtIns.Single(m => m.Id == "woman_3");
            Assert.Equal(48000, woman3.NativeSampleRateHz);

            // Verify custom RVC v2 (768-dim) and v1 (256-dim) validation, import, and delete without internet
            var srcCustom768 = Path.Combine(tempRoot, "my_heroine_v2.onnx");
            File.WriteAllBytes(srcCustom768, BuildMinimalRvcVoiceOnnxModel(embeddingDim: 768));

            var v768 = RvcOnnxPipeline.ValidateVoiceModelFile(srcCustom768);
            Assert.True(v768.IsValid, v768.Message);
            Assert.Equal(768, v768.PhoneEmbeddingDim);

            var imported = catalog.ImportCustomOnnxModel(srcCustom768);
            Assert.False(imported.IsBuiltIn);
            Assert.Equal("custom:my_heroine_v2", imported.Id);
            Assert.Equal(8, catalog.GetAllVoiceModels().Count);

            Assert.True(catalog.DeleteVoiceModel(imported.Id));
            Assert.Equal(7, catalog.GetAllVoiceModels().Count);

            var srcCustom256 = Path.Combine(tempRoot, "classic_v1.onnx");
            File.WriteAllBytes(srcCustom256, BuildMinimalRvcVoiceOnnxModel(embeddingDim: 256));
            var v256 = RvcOnnxPipeline.ValidateVoiceModelFile(srcCustom256);
            Assert.True(v256.IsValid, v256.Message);
            Assert.Equal(256, v256.PhoneEmbeddingDim);

            // Verify pre-v1.7.0 legacy audio_customizer.json deserializes cleanly with safe AI defaults
            const string legacyJson = """
            {
              "speakerProfiles": [],
              "micProfiles": [
                {
                  "endpointGuid": "{legacy-mic-guid}",
                  "deviceName": "USB Condenser Mic",
                  "isEnabled": true,
                  "studioPresetName": "Podcast Broadcast",
                  "micGainDb": 4.0,
                  "highPassRumbleCut": true,
                  "warmthDb": 2.5,
                  "deMudDb": -3.0,
                  "presenceDb": 3.5,
                  "airDb": 2.0,
                  "voiceEffect": 2,
                  "pitchSemitones": 6.4,
                  "robotRingModPercent": 0.0,
                  "alienVibratoPercent": 0.0,
                  "radioCrushPercent": 0.0,
                  "caveEchoPercent": 0.0,
                  "autoTuneSnapPercent": 0.0
                }
              ],
              "autoSwitchDefaultMicForDiscord": true,
              "savedRealDefaultMicId": null
            }
            """;

            var legacyPath = Path.Combine(tempRoot, "legacy_audio_customizer.json");
            File.WriteAllText(legacyPath, legacyJson, Encoding.UTF8);

            var loadedLegacy = SoundCustomizerService.LoadState(legacyPath);
            Assert.Single(loadedLegacy.MicProfiles);
            var legacyMic = loadedLegacy.MicProfiles[0];
            Assert.Equal("{legacy-mic-guid}", legacyMic.EndpointGuid);
            Assert.Equal(4.0, legacyMic.MicGainDb);
            Assert.False(legacyMic.UseAiVoiceChanger);
            Assert.Null(legacyMic.SelectedAiVoiceId);
            Assert.Equal(12.0, legacyMic.AiPitchShiftSemitones);
            Assert.Equal(-52.0, legacyMic.AiNoiseGateDb);
            Assert.Equal(AiComputeBackend.AutoGpu, legacyMic.AiComputePreference);
            Assert.Equal(AiVoiceStreamingMethod.MethodA_LowLatencySola, legacyMic.AiStreamingMethod);

            var defaultProfile = MicTuningProfile.CreateDefault("{default-mic}", "Default Mic");
            Assert.Equal(-52.0, defaultProfile.AiNoiseGateDb);
            Assert.Equal(AiVoiceStreamingMethod.MethodA_LowLatencySola, defaultProfile.AiStreamingMethod);

            // Verify round-trip save & load of new AI profile properties
            var updatedState = new SavedAudioCustomizerState(
                [],
                [
                    legacyMic with
                    {
                        UseAiVoiceChanger = true,
                        SelectedAiVoiceId = "woman_3",
                        AiPitchShiftSemitones = 10.5,
                        AiNoiseGateDb = -42.0,
                        AiComputePreference = AiComputeBackend.DirectMlDiscreteGpu,
                        AiStreamingMethod = AiVoiceStreamingMethod.MethodB_LookaheadContextHd
                    }
                ]);

            var updatedPath = Path.Combine(tempRoot, "v17_audio_customizer.json");
            SoundCustomizerService.SaveState(updatedState, updatedPath);
            var reloaded = SoundCustomizerService.LoadState(updatedPath);
            Assert.Single(reloaded.MicProfiles);
            Assert.True(reloaded.MicProfiles[0].UseAiVoiceChanger);
            Assert.Equal("woman_3", reloaded.MicProfiles[0].SelectedAiVoiceId);
            Assert.Equal(10.5, reloaded.MicProfiles[0].AiPitchShiftSemitones);
            Assert.Equal(-42.0, reloaded.MicProfiles[0].AiNoiseGateDb);
            Assert.Equal(AiComputeBackend.DirectMlDiscreteGpu, reloaded.MicProfiles[0].AiComputePreference);
            Assert.Equal(AiVoiceStreamingMethod.MethodB_LookaheadContextHd, reloaded.MicProfiles[0].AiStreamingMethod);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void RvcOnnxPipelineAndNeuralStreamEngine_ExecutesEndToEndWindowAndDetects40kHzSampleRate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WsmRvcE2E_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var cvPath = Path.Combine(tempDir, "synthetic_cv768.onnx");
            var rvcPath = Path.Combine(tempDir, "synthetic_rvc40k.onnx");
            File.WriteAllBytes(cvPath, BuildSyntheticContentVec768OnnxModel());
            File.WriteAllBytes(rvcPath, BuildSyntheticRvc40kSynthOnnxModel());

            using var pipeline = RvcOnnxPipeline.Load(
                cvPath,
                rvcPath,
                swiftPitchModelPath: null,
                computePreference: AiComputeBackend.AutoGpu);

            Assert.Equal(768, pipeline.EmbeddingDim);
            Assert.Equal(40_000, pipeline.OutputSampleRateHz);
            Assert.Equal(pipeline.RvcFrames * 400, pipeline.OutputWindowSamples);

            // Feed a 220 Hz voiced 16 kHz window and verify finite, soft-limited 40 kHz output
            var pcm16k = new float[pipeline.InputWindowSamples16k];
            for (int i = 0; i < pcm16k.Length; i++)
            {
                pcm16k[i] = 0.35f * MathF.Sin(2.0f * MathF.PI * 220.0f * i / 16000.0f);
            }

            var audioOut = new float[pipeline.OutputWindowSamples];
            int written = pipeline.ConvertWindow(pcm16k, pitchShiftSemitones: 12.0, audioOut);
            Assert.Equal(pipeline.OutputWindowSamples, written);
            Assert.All(audioOut, s =>
            {
                Assert.True(float.IsFinite(s));
                Assert.InRange(s, -0.95f, 0.95f);
            });
            Assert.Contains(audioOut, s => MathF.Abs(s) > 0.01f);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void RickGrimes48kHzOnnx_WhenPresentLocally_ExecutesCleanlyOnDirectMlGpu()
    {
        var catalog = new AiVoiceModelCatalogService();
        var rick = catalog.FindVoiceModelById("rick_grimes");
        Assert.NotNull(rick);
        if (!File.Exists(rick!.LocalFilePath))
        {
            return;
        }

        var validation = RvcOnnxPipeline.ValidateVoiceModelFile(rick.LocalFilePath);
        Assert.True(validation.IsValid, validation.Message);
        Assert.Equal(768, validation.PhoneEmbeddingDim);

        var tempDir = Path.Combine(Path.GetTempPath(), "WsmRickDml_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cvPath = Path.Combine(tempDir, "synthetic_cv768.onnx");
            File.WriteAllBytes(cvPath, BuildSyntheticContentVec768OnnxModel());

            using var pipeline = RvcOnnxPipeline.Load(
                cvPath,
                rick.LocalFilePath,
                swiftPitchModelPath: null,
                computePreference: AiComputeBackend.AutoGpu);

            Assert.Equal(48_000, pipeline.OutputSampleRateHz);
            var pcm16k = new float[pipeline.InputWindowSamples16k];
            for (int i = 0; i < pcm16k.Length; i++)
            {
                pcm16k[i] = 0.30f * MathF.Sin(2.0f * MathF.PI * 115.0f * i / 16000.0f);
            }

            var out48k = new float[pipeline.OutputWindowSamples];
            int written = pipeline.ConvertWindow(pcm16k, pitchShiftSemitones: 0.0, out48k);
            Assert.Equal(pipeline.OutputWindowSamples, written);
            Assert.All(out48k, s => Assert.True(float.IsFinite(s)));
            Assert.Contains(out48k, s => MathF.Abs(s) > 0.02f);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SolaOverlapAddCrossfader_Aligns95HzMaleVoiceAcrossFullPeriodSearchWithoutCancellation()
    {
        const int sampleRate = 40_000;
        const int rvcFrames = 64;
        const int windowSamples = rvcFrames * 400; // 25,600 samples
        const int hopSamples = 10 * 400;           // 4,000 samples (100 ms)
        const int tailTrimSamples = 5 * 400;       // 2,000 samples (50 ms)
        const int fadeSamples = 800;               // 20 ms

        // Default solaSearchSamples (±14 ms = 560 samples) covers >1 full period of a 95 Hz male voice (421 samples)
        var sola = new SolaOverlapAddCrossfader(sampleRate, hopSamples, tailTrimSamples, fadeSamples);
        Assert.InRange(sola.SolaSearchSamples, 500, 620);

        const double f0Hz = 95.0;
        const int numHops = 10;
        // Large near-180° opposite-phase offsets (half-period at 95 Hz / 40 kHz is 210.5 samples = 5.26 ms)
        int[] antiPhaseJitters = [0, 210, -205, 195, -215, 200, -190, 220, -210, 185];

        var windowBuf = new float[windowSamples];
        var hopOut = new float[hopSamples];
        var stitched = new List<float>(numHops * hopSamples);

        for (int h = 0; h < numHops; h++)
        {
            long baseIdx = (long)h * hopSamples + antiPhaseJitters[h];
            for (int i = 0; i < windowSamples; i++)
            {
                double t = (baseIdx + i) / (double)sampleRate;
                windowBuf[i] = 0.55f * (float)Math.Sin(2.0 * Math.PI * f0Hz * t)
                             + 0.20f * (float)Math.Sin(2.0 * Math.PI * (f0Hz * 2.0) * t);
            }

            int emitted = sola.ProcessHop(windowBuf, hopOut);
            Assert.Equal(hopSamples, emitted);
            stitched.AddRange(hopOut);

            if (h >= 1)
            {
                double fadeSumSq = 0.0;
                for (int i = 0; i < fadeSamples; i++)
                {
                    fadeSumSq += hopOut[i] * hopOut[i];
                }
                double fadeRms = Math.Sqrt(fadeSumSq / fadeSamples);
                // Clean nominal RMS of 0.55 sin + 0.20 sin is sqrt((0.55^2 + 0.20^2)/2) = 0.4138
                // Without full-period SOLA, 180° cancellation drops fade RMS below 0.22; aligned must stay > 0.33
                Assert.True(fadeRms > 0.33, $"Hop {h} suffered destructive phase cancellation (fade RMS={fadeRms:0.000}).");
            }
        }

        Assert.All(stitched, s => Assert.True(float.IsFinite(s)));

        float maxDelta = 0.0f;
        for (int i = fadeSamples + 1; i < stitched.Count; i++)
        {
            float d = MathF.Abs(stitched[i] - stitched[i - 1]);
            if (d > maxDelta) maxDelta = d;
        }
        Assert.True(maxDelta < 0.045f, $"Unexpected discontinuity spike across 95 Hz SOLA hops: maxDelta={maxDelta:0.0000}");
    }

    [Fact]
    public void SpeechActivityTracker_PeakSubframeVadAndHangoverPreservesQuietTrailingSentenceTails()
    {
        const int sampleRate = 16_000;
        const int hopSamples = 1_600; // 100 ms hop (ten 10 ms subframes)
        const double hopMs = 100.0;
        float gateThreshold = MathF.Pow(10.0f, -52.0f / 20.0f); // -52 dBFS = 0.002512

        // 1. Method A: 10 ms peak subframe catches a 20 ms quiet -48 dB tail + 300 ms hangover
        var vadA = new SpeechActivityTracker(AiVoiceStreamingMethod.MethodA_LowLatencySola, sampleRate);
        var hopBuf = new float[hopSamples];

        // Hop 0: loud -20 dBFS speech
        Array.Fill(hopBuf, 0.10f);
        var d0 = vadA.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(d0.ShouldSynthesize);

        // Hop 1: quiet trailing word (-48 dBFS = 0.00398) occupying ONLY 20 ms (320 samples) out of 100 ms!
        // Whole-hop RMS would be -55 dBFS (falsely gated!), but 10 ms peak-subframe RMS is -48 dBFS!
        Array.Fill(hopBuf, 0.0001f);
        Array.Fill(hopBuf, 0.00398f, 0, 320);
        var d1 = vadA.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(d1.PeakSubframeRms >= gateThreshold);
        Assert.True(d1.ShouldSynthesize);

        // Hop 2: -56 dBFS hysteresis band (between -58 dB close threshold and -52 dB open threshold) keeps gate open
        Array.Fill(hopBuf, MathF.Pow(10.0f, -56.0f / 20.0f));
        var d2 = vadA.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(d2.ShouldSynthesize);

        // Hops 3..5: true silence (-80 dBFS) drains 300 ms hangover (stays open at 100 ms & 200 ms, closes at 300 ms)
        Array.Fill(hopBuf, 0.0001f);
        Assert.True(vadA.EvaluateHop(hopBuf, gateThreshold, hopMs).ShouldSynthesize);
        Assert.True(vadA.EvaluateHop(hopBuf, gateThreshold, hopMs).ShouldSynthesize);
        var dCloseA = vadA.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.False(dCloseA.ShouldSynthesize);
        Assert.True(dCloseA.TransitionedToSilence);

        // 2. Method B: 450 ms hangover keeps lookahead tail flushing across 400 ms before closing at 500 ms
        var vadB = new SpeechActivityTracker(AiVoiceStreamingMethod.MethodB_LookaheadContextHd, sampleRate);
        Array.Fill(hopBuf, 0.10f);
        Assert.True(vadB.EvaluateHop(hopBuf, gateThreshold, hopMs).ShouldSynthesize);
        Array.Fill(hopBuf, 0.0001f);
        for (int i = 0; i < 4; i++)
        {
            Assert.True(vadB.EvaluateHop(hopBuf, gateThreshold, hopMs).ShouldSynthesize);
        }
        var dCloseB = vadB.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.False(dCloseB.ShouldSynthesize);
        Assert.True(dCloseB.TransitionedToSilence);

        // 3. Method C: 3:1 soft-knee downward expander smoothly tapers breathy tail into 0% GPU idle bypass
        var vadC = new SpeechActivityTracker(AiVoiceStreamingMethod.MethodC_HybridConsonantExpander, sampleRate);
        Array.Fill(hopBuf, 0.10f);
        var cOpen = vadC.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(cOpen.ShouldSynthesize);
        Assert.True(cOpen.ExpanderGain > 0.9f);

        // Quiet breathy ending inside soft knee (-54 dBFS) stays open with gentle downward expansion
        Array.Fill(hopBuf, MathF.Pow(10.0f, -54.0f / 20.0f));
        var cSoft = vadC.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(cSoft.ShouldSynthesize);
        Assert.InRange(cSoft.ExpanderGain, 0.30f, 0.99f);

        // 360 ms silence gradually decays expander and transitions cleanly to 0% GPU idle bypass
        Array.Fill(hopBuf, 0.0001f);
        var cDecay1 = vadC.EvaluateHop(hopBuf, gateThreshold, hopMs);
        var cDecay2 = vadC.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.True(cDecay1.ShouldSynthesize);
        Assert.True(cDecay2.ExpanderGain < cDecay1.ExpanderGain);
        Assert.True(vadC.EvaluateHop(hopBuf, gateThreshold, hopMs).ShouldSynthesize);
        var cIdle = vadC.EvaluateHop(hopBuf, gateThreshold, hopMs);
        Assert.False(cIdle.ShouldSynthesize);
        Assert.Equal(0.0f, cIdle.ExpanderGain);
    }

    [Fact]
    public void RvcOnnxPipelineAndDsp_SupportsMethodsABC_ContinuityF0AndQuietXlr()
    {
        // 1. Verify Continuity-Locked F0 Tracker bridges <=3-frame dips and rejects >7-semitone octave spikes
        double[] contour =
        [
            110.0, 112.0, 224.0, 114.0, 116.0, 0.0, 0.0, 122.0, 124.0, 0.0, 0.0, 0.0, 0.0, 0.0, 130.0
        ];
        RvcOnnxPipeline.ApplyContinuityLockedF0Tracker(contour, contour.Length);

        Assert.InRange(contour[2], 108.0, 118.0); // Isolated 12-semitone spike rejected
        Assert.InRange(contour[5], 117.0, 119.5); // 2-frame gap linearly interpolated
        Assert.InRange(contour[6], 119.5, 121.5);
        Assert.Equal(0.0, contour[10]);            // 5-frame genuine unvoiced pause preserved
        Assert.Equal(0.0, contour[12]);

        // 2. Verify CenteredStereoSampleProvider keeps quiet single-channel XLR speech at full mono level
        var quietXlr = new QuietStepLeftOnlyXlrProvider(sampleRate: 48_000);
        var centered = VoiceDspProcessor.EnsureCenteredStereo(quietXlr);
        var stereoOut = new float[800]; // 400 frames: 200 @ 0.05f, 200 @ 0.0005f
        int read = centered.Read(stereoOut, 0, stereoOut.Length);
        Assert.Equal(800, read);
        for (int f = 0; f < 400; f++)
        {
            Assert.Equal(stereoOut[f * 2], stereoOut[f * 2 + 1], precision: 6);
        }

        // 3. Verify Method A, Method B (96-frame cache), and Method C execute cleanly on dynamic ONNX models
        var tempDir = Path.Combine(Path.GetTempPath(), "WsmMethodsABC_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var cvPath = Path.Combine(tempDir, "synthetic_cv768.onnx");
            var rvcPath = Path.Combine(tempDir, "synthetic_rvc40k.onnx");
            File.WriteAllBytes(cvPath, BuildSyntheticContentVec768OnnxModel());
            File.WriteAllBytes(rvcPath, BuildSyntheticRvc40kSynthOnnxModel());

            using var pipeline = RvcOnnxPipeline.Load(
                cvPath,
                rvcPath,
                swiftPitchModelPath: null,
                computePreference: AiComputeBackend.AutoGpu,
                streamingMethod: AiVoiceStreamingMethod.MethodA_LowLatencySola);

            Assert.False(pipeline.IsFixedShapeModel);
            Assert.Equal(pipeline.IsGpuExecutionProvider ? 32 : 20, pipeline.ContentVecFrames);
            Assert.Equal(pipeline.ContentVecFrames * 2, pipeline.RvcFrames);

            ExecuteMultiHopChecks(pipeline, hopRvcFrames: pipeline.IsGpuExecutionProvider ? 6 : 8, tailTrimRvcFrames: 2);

            // Switch live to Method B (32 CV frames -> 96-frame persistent embedding & F0 cache)
            pipeline.ConfigureStreamingMethod(AiVoiceStreamingMethod.MethodB_LookaheadContextHd);
            Assert.Equal(32, pipeline.ContentVecFrames);
            Assert.Equal(96, pipeline.RvcFrames);
            Assert.True(pipeline.UseFeatureCache);
            Assert.True(pipeline.UseContinuityF0Tracker);
            Assert.Equal(96 * 400, pipeline.OutputWindowSamples);

            ExecuteMultiHopChecks(pipeline, hopRvcFrames: 10, tailTrimRvcFrames: 5);

            // Switch live to Method C (40 GPU / 24 CPU CV frames)
            pipeline.ConfigureStreamingMethod(AiVoiceStreamingMethod.MethodC_HybridConsonantExpander);
            Assert.Equal(pipeline.IsGpuExecutionProvider ? 40 : 24, pipeline.ContentVecFrames);
            Assert.Equal(pipeline.ContentVecFrames * 2, pipeline.RvcFrames);
            Assert.False(pipeline.UseFeatureCache);

            ExecuteMultiHopChecks(pipeline, hopRvcFrames: pipeline.IsGpuExecutionProvider ? 8 : 10, tailTrimRvcFrames: 2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void ExecuteMultiHopChecks(RvcOnnxPipeline pipeline, int hopRvcFrames, int tailTrimRvcFrames)
    {
        var pcm16k = new float[pipeline.InputWindowSamples16k];
        var outAudio = new float[pipeline.OutputWindowSamples];

        for (int h = 0; h < 3; h++)
        {
            for (int i = 0; i < pcm16k.Length; i++)
            {
                pcm16k[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 135.0f * (i + h * hopRvcFrames * 160) / 16000.0f);
            }

            int written = pipeline.ConvertWindow(pcm16k, 0.0, outAudio, hopRvcFrames, tailTrimRvcFrames);
            Assert.Equal(pipeline.OutputWindowSamples, written);
            Assert.All(outAudio, s =>
            {
                Assert.True(float.IsFinite(s));
                Assert.InRange(s, -0.95f, 0.95f);
            });
        }
    }

    private sealed class QuietStepLeftOnlyXlrProvider(int sampleRate) : ISampleProvider
    {
        private int _frameIndex;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            for (int f = 0; f < frames; f++)
            {
                float amp = _frameIndex < 200 ? 0.05f : 0.0005f; // drops below old 0.0008f single-sample threshold
                buffer[offset + f * 2] = amp * MathF.Sin(2.0f * MathF.PI * 160.0f * _frameIndex / sampleRate);
                buffer[offset + f * 2 + 1] = 0.0f;
                _frameIndex++;
            }
            return frames * 2;
        }
    }

    // ── Minimal Valid ONNX Protobuf Builders (IR v8, Opset v17) ──────────────────

    private static byte[] BuildMinimalFloatAddOnnxModel()
    {
        // Graph: Y = Add(X, X) where X, Y : float[1, 4]
        var node = Concat(
            ProtoString(1, "X"),
            ProtoString(1, "X"),
            ProtoString(2, "Y"),
            ProtoString(3, "add_node"),
            ProtoString(4, "Add"));

        var inputX = BuildTensorValueInfo("X", elemType: 1, [DimValue(1), DimValue(4)]);
        var outputY = BuildTensorValueInfo("Y", elemType: 1, [DimValue(1), DimValue(4)]);

        var graph = Concat(
            ProtoBytes(1, node),
            ProtoString(2, "minimal_add_graph"),
            ProtoBytes(11, inputX),
            ProtoBytes(12, outputY));

        return WrapModelProto(graph);
    }

    private static byte[] BuildMinimalRvcVoiceOnnxModel(int embeddingDim)
    {
        // Graph: audio = Identity(phone) where phone : float[1, "frames", embeddingDim]
        var node = Concat(
            ProtoString(1, "phone"),
            ProtoString(2, "audio"),
            ProtoString(3, "id_node"),
            ProtoString(4, "Identity"));

        var phoneInfo = BuildTensorValueInfo(
            "phone",
            elemType: 1,
            [DimValue(1), DimParam("frames"), DimValue(embeddingDim)]);
        var audioInfo = BuildTensorValueInfo(
            "audio",
            elemType: 1,
            [DimValue(1), DimParam("frames"), DimValue(embeddingDim)]);

        var graph = Concat(
            ProtoBytes(1, node),
            ProtoString(2, "minimal_rvc_voice"),
            ProtoBytes(11, phoneInfo),
            ProtoBytes(12, audioInfo));

        return WrapModelProto(graph);
    }

    private static byte[] BuildSyntheticContentVec768OnnxModel()
    {
        // source: float[1, 1, N] -> Abs -> AveragePool(k=400, s=320) -> Transpose(0,2,1) -> Expand([1,1,768]) -> embed
        var absNode = Concat(
            ProtoString(1, "source"),
            ProtoString(2, "abs_src"),
            ProtoString(3, "abs_0"),
            ProtoString(4, "Abs"));

        var poolNode = Concat(
            ProtoString(1, "abs_src"),
            ProtoString(2, "pooled"),
            ProtoString(3, "pool_0"),
            ProtoString(4, "AveragePool"),
            ProtoAttrInts("kernel_shape", [400]),
            ProtoAttrInts("strides", [320]));

        var transNode = Concat(
            ProtoString(1, "pooled"),
            ProtoString(2, "trans"),
            ProtoString(3, "trans_0"),
            ProtoString(4, "Transpose"),
            ProtoAttrInts("perm", [0, 2, 1]));

        var expandNode = Concat(
            ProtoString(1, "trans"),
            ProtoString(1, "expand_shape"),
            ProtoString(2, "embed"),
            ProtoString(3, "exp_0"),
            ProtoString(4, "Expand"));

        var expandShapeInit = BuildInt64Initializer("expand_shape", [1, 1, 768]);
        var sourceIn = BuildTensorValueInfo("source", elemType: 1, [DimValue(1), DimValue(1), DimParam("samples")]);
        var embedOut = BuildTensorValueInfo("embed", elemType: 1, [DimValue(1), DimParam("frames"), DimValue(768)]);

        var graph = Concat(
            ProtoBytes(1, absNode),
            ProtoBytes(1, poolNode),
            ProtoBytes(1, transNode),
            ProtoBytes(1, expandNode),
            ProtoString(2, "synthetic_cv768"),
            ProtoBytes(5, expandShapeInit),
            ProtoBytes(11, sourceIn),
            ProtoBytes(12, embedOut));

        return WrapModelProto(graph);
    }

    private static byte[] BuildSyntheticRvc40kSynthOnnxModel()
    {
        // Inputs: phone [1, frames, 768], pitchf [1, frames], rnd [1, 192, frames] -> audio [1, frames * 400]
        var meanPhone = Concat(
            ProtoString(1, "phone"),
            ProtoString(2, "p_mean"),
            ProtoString(3, "rm_phone"),
            ProtoString(4, "ReduceMean"),
            ProtoAttrInts("axes", [2]),
            ProtoAttrInt("keepdims", 0));

        var meanRnd = Concat(
            ProtoString(1, "rnd"),
            ProtoString(2, "r_mean"),
            ProtoString(3, "rm_rnd"),
            ProtoString(4, "ReduceMean"),
            ProtoAttrInts("axes", [1]),
            ProtoAttrInt("keepdims", 0));

        var mulPitch = Concat(
            ProtoString(1, "pitchf"),
            ProtoString(1, "pitch_scale"),
            ProtoString(2, "p_scaled"),
            ProtoString(3, "mul_pf"),
            ProtoString(4, "Mul"));

        var mulRnd = Concat(
            ProtoString(1, "r_mean"),
            ProtoString(1, "rnd_scale"),
            ProtoString(2, "r_scaled"),
            ProtoString(3, "mul_rnd"),
            ProtoString(4, "Mul"));

        var add1 = Concat(
            ProtoString(1, "p_mean"),
            ProtoString(1, "p_scaled"),
            ProtoString(2, "sum1"),
            ProtoString(3, "add_1"),
            ProtoString(4, "Add"));

        var add2 = Concat(
            ProtoString(1, "sum1"),
            ProtoString(1, "r_scaled"),
            ProtoString(2, "frame_sig"),
            ProtoString(3, "add_2"),
            ProtoString(4, "Add"));

        var tileNode = Concat(
            ProtoString(1, "frame_sig"),
            ProtoString(1, "tile_repeats"),
            ProtoString(2, "audio"),
            ProtoString(3, "tile_400"),
            ProtoString(4, "Tile"));

        var pitchScaleInit = BuildFloatScalarInitializer("pitch_scale", 0.0002f);
        var rndScaleInit = BuildFloatScalarInitializer("rnd_scale", 0.02f);
        var tileRepeatsInit = BuildInt64Initializer("tile_repeats", [1, 400]);

        var phoneIn = BuildTensorValueInfo("phone", elemType: 1, [DimValue(1), DimParam("frames"), DimValue(768)]);
        var pitchfIn = BuildTensorValueInfo("pitchf", elemType: 1, [DimValue(1), DimParam("frames")]);
        var rndIn = BuildTensorValueInfo("rnd", elemType: 1, [DimValue(1), DimValue(192), DimParam("frames")]);
        var audioOut = BuildTensorValueInfo("audio", elemType: 1, [DimValue(1), DimParam("out_samples")]);

        var graph = Concat(
            ProtoBytes(1, meanPhone),
            ProtoBytes(1, meanRnd),
            ProtoBytes(1, mulPitch),
            ProtoBytes(1, mulRnd),
            ProtoBytes(1, add1),
            ProtoBytes(1, add2),
            ProtoBytes(1, tileNode),
            ProtoString(2, "synthetic_rvc_40k"),
            ProtoBytes(5, pitchScaleInit),
            ProtoBytes(5, rndScaleInit),
            ProtoBytes(5, tileRepeatsInit),
            ProtoBytes(11, phoneIn),
            ProtoBytes(11, pitchfIn),
            ProtoBytes(11, rndIn),
            ProtoBytes(12, audioOut));

        return WrapModelProto(graph);
    }

    private static byte[] ProtoAttrInt(string name, long value)
    {
        var attr = Concat(
            ProtoString(1, name),
            ProtoVarint(3, value),
            ProtoVarint(20, 2)); // AttributeType.INT = 2
        return ProtoBytes(5, attr);
    }

    private static byte[] ProtoAttrInts(string name, long[] values)
    {
        var parts = new List<byte[]>(values.Length + 2) { ProtoString(1, name) };
        foreach (long v in values)
        {
            parts.Add(ProtoVarint(8, v));
        }
        parts.Add(ProtoVarint(20, 7)); // AttributeType.INTS = 7
        return ProtoBytes(5, Concat(parts.ToArray()));
    }

    private static byte[] BuildInt64Initializer(string name, long[] values)
    {
        var raw = new byte[values.Length * sizeof(long)];
        Buffer.BlockCopy(values, 0, raw, 0, raw.Length);
        return Concat(
            ProtoVarint(1, values.Length), // dims = [N]
            ProtoVarint(2, 7),             // INT64 = 7
            ProtoString(8, name),
            ProtoBytes(9, raw));
    }

    private static byte[] BuildFloatScalarInitializer(string name, float value)
    {
        var raw = BitConverter.GetBytes(value);
        return Concat(
            ProtoVarint(1, 1),             // dims = [1]
            ProtoVarint(2, 1),             // FLOAT = 1
            ProtoString(8, name),
            ProtoBytes(9, raw));
    }

    private static byte[] WrapModelProto(byte[] graphBytes)
    {
        var opset = ProtoVarint(2, 17); // domain="" (default), version=17
        return Concat(
            ProtoVarint(1, 8),          // ir_version = 8
            ProtoBytes(7, graphBytes),  // graph
            ProtoBytes(8, opset));      // opset_import
    }

    private static byte[] BuildTensorValueInfo(string name, int elemType, byte[][] dims)
    {
        using var shapeMs = new MemoryStream();
        foreach (var d in dims)
        {
            var wrappedDim = ProtoBytes(1, d);
            shapeMs.Write(wrappedDim, 0, wrappedDim.Length);
        }

        var tensorType = Concat(
            ProtoVarint(1, elemType),
            ProtoBytes(2, shapeMs.ToArray()));

        var typeProto = ProtoBytes(1, tensorType);
        return Concat(
            ProtoString(1, name),
            ProtoBytes(2, typeProto));
    }

    private static byte[] DimValue(long v) => ProtoVarint(1, v);
    private static byte[] DimParam(string p) => ProtoString(2, p);

    private static byte[] ProtoVarint(int fieldNumber, long value)
    {
        using var ms = new MemoryStream();
        WriteRawVarint(ms, (ulong)((fieldNumber << 3) | 0));
        WriteRawVarint(ms, (ulong)value);
        return ms.ToArray();
    }

    private static byte[] ProtoString(int fieldNumber, string value) =>
        ProtoBytes(fieldNumber, Encoding.UTF8.GetBytes(value));

    private static byte[] ProtoBytes(int fieldNumber, byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteRawVarint(ms, (ulong)((fieldNumber << 3) | 2));
        WriteRawVarint(ms, (ulong)payload.Length);
        ms.Write(payload, 0, payload.Length);
        return ms.ToArray();
    }

    private static void WriteRawVarint(Stream s, ulong val)
    {
        while (val >= 0x80)
        {
            s.WriteByte((byte)((val & 0x7F) | 0x80));
            val >>= 7;
        }
        s.WriteByte((byte)val);
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        int total = chunks.Sum(c => c.Length);
        var buf = new byte[total];
        int pos = 0;
        foreach (var c in chunks)
        {
            Buffer.BlockCopy(c, 0, buf, pos, c.Length);
            pos += c.Length;
        }
        return buf;
    }
}
