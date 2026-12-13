using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NAudio.Wave;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Phase-aligned Synchronized Overlap-Add (SOLA) raised-cosine crossfader for seamless,
/// click-free stitching of consecutive RVC neural audio hops.
/// </summary>
public sealed class SolaOverlapAddCrossfader
{
    private readonly float[] _prevTailBuffer;
    private bool _hasValidTail;

    public SolaOverlapAddCrossfader(
        int outputSampleRateHz,
        int hopSamples,
        int tailTrimSamples,
        int? fadeSamples = null,
        int? solaSearchSamples = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(outputSampleRateHz, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(hopSamples, 16);
        ArgumentOutOfRangeException.ThrowIfNegative(tailTrimSamples);

        OutputSampleRateHz = outputSampleRateHz;
        HopSamples = hopSamples;
        TailTrimSamples = tailTrimSamples;
        FadeSamples = Math.Clamp(fadeSamples ?? (outputSampleRateHz * 14 / 1000), 8, hopSamples);
        // Default ±14 ms covers >1 full glottal pitch period down to 65 Hz male voices
        SolaSearchSamples = Math.Max(0, solaSearchSamples ?? (outputSampleRateHz * 14 / 1000));

        _prevTailBuffer = new float[FadeSamples];
    }

    public int OutputSampleRateHz { get; }
    public int HopSamples { get; }
    public int TailTrimSamples { get; }
    public int FadeSamples { get; }
    public int SolaSearchSamples { get; }
    public int LastBestOffset { get; private set; }

    public void Reset()
    {
        Array.Clear(_prevTailBuffer, 0, _prevTailBuffer.Length);
        _hasValidTail = false;
        LastBestOffset = 0;
    }

    public int ProcessSilenceHop(Span<float> hopOutput)
    {
        if (hopOutput.Length < HopSamples)
        {
            throw new ArgumentException($"hopOutput must have length >= {HopSamples}.", nameof(hopOutput));
        }

        hopOutput.Slice(0, HopSamples).Clear();
        LastBestOffset = 0;

        if (_hasValidTail)
        {
            for (int i = 0; i < FadeSamples; i++)
            {
                float wOut = 0.5f * (1.0f + MathF.Cos(MathF.PI * i / FadeSamples));
                hopOutput[i] = Sanitize(_prevTailBuffer[i] * wOut);
            }

            Array.Clear(_prevTailBuffer, 0, FadeSamples);
            _hasValidTail = false;
        }

        return HopSamples;
    }

    public int ProcessHop(ReadOnlySpan<float> outAudio, Span<float> hopOutput)
    {
        int sliceLen = HopSamples + FadeSamples;
        if (outAudio.Length < sliceLen)
        {
            throw new ArgumentException(
                $"outAudio length ({outAudio.Length}) must be >= HopSamples + FadeSamples ({sliceLen}).",
                nameof(outAudio));
        }
        if (hopOutput.Length < HopSamples)
        {
            throw new ArgumentException($"hopOutput must have length >= {HopSamples}.", nameof(hopOutput));
        }

        int nominalEnd = Math.Clamp(outAudio.Length - TailTrimSamples, sliceLen, outAudio.Length);
        int nominalStart = nominalEnd - sliceLen;

        if (!_hasValidTail)
        {
            LastBestOffset = 0;

            for (int i = 0; i < FadeSamples; i++)
            {
                float wOut = 0.5f * (1.0f + MathF.Cos(MathF.PI * i / FadeSamples));
                float wIn = 1.0f - wOut;
                hopOutput[i] = Sanitize(outAudio[nominalStart + i] * wIn);
            }

            int rem = HopSamples - FadeSamples;
            for (int i = 0; i < rem; i++)
            {
                hopOutput[FadeSamples + i] = Sanitize(outAudio[nominalStart + FadeSamples + i]);
            }

            int firstTailStart = nominalStart + HopSamples;
            for (int i = 0; i < FadeSamples; i++)
            {
                _prevTailBuffer[i] = Sanitize(outAudio[firstTailStart + i]);
            }

            _hasValidTail = true;
            return HopSamples;
        }

        int minOffset = Math.Max(-SolaSearchSamples, -nominalStart);
        int maxOffset = Math.Min(SolaSearchSamples, outAudio.Length - sliceLen - nominalStart);

        int bestOffset = FindBestSolaOffset(outAudio, nominalStart, minOffset, maxOffset);
        LastBestOffset = bestOffset;
        int bestStart = nominalStart + bestOffset;

        for (int i = 0; i < FadeSamples; i++)
        {
            float wOut = 0.5f * (1.0f + MathF.Cos(MathF.PI * i / FadeSamples));
            float wIn = 1.0f - wOut;
            float sPrev = _prevTailBuffer[i];
            float sCurr = Sanitize(outAudio[bestStart + i]);
            hopOutput[i] = Sanitize(sPrev * wOut + sCurr * wIn);
        }

        int bodyCount = HopSamples - FadeSamples;
        for (int i = 0; i < bodyCount; i++)
        {
            hopOutput[FadeSamples + i] = Sanitize(outAudio[bestStart + FadeSamples + i]);
        }

        int nextTailStart = bestStart + HopSamples;
        for (int i = 0; i < FadeSamples; i++)
        {
            _prevTailBuffer[i] = Sanitize(outAudio[nextTailStart + i]);
        }

        return HopSamples;
    }

    private int FindBestSolaOffset(
        ReadOnlySpan<float> outAudio,
        int nominalStart,
        int minOffset,
        int maxOffset)
    {
        if (minOffset > maxOffset)
        {
            return 0;
        }

        float prevEnergy = 0.0f;
        for (int i = 0; i < FadeSamples; i++)
        {
            float p = _prevTailBuffer[i];
            prevEnergy += p * p;
        }

        if (prevEnergy < 1e-8f)
        {
            return 0;
        }

        int coarseBestOffset = 0;
        float coarseBestScore = float.NegativeInfinity;
        float offsetPenaltyScale = SolaSearchSamples > 0 ? 1e-5f / SolaSearchSamples : 0.0f;

        // Coarse step-2 search across full ±12.5..15 ms pitch-period range
        for (int offset = minOffset; offset <= maxOffset; offset += 2)
        {
            float score = ComputeNormalizedCorrelation(outAudio, nominalStart + offset, prevEnergy)
                          - offsetPenaltyScale * MathF.Abs(offset);
            if (score > coarseBestScore)
            {
                coarseBestScore = score;
                coarseBestOffset = offset;
            }
        }

        // Fine ±2 sample refinement around the coarse winner (also covers odd endpoints)
        int fineMin = Math.Max(minOffset, coarseBestOffset - 2);
        int fineMax = Math.Min(maxOffset, coarseBestOffset + 2);
        int bestOffset = coarseBestOffset;
        float bestScore = coarseBestScore;

        for (int offset = fineMin; offset <= fineMax; offset++)
        {
            float score = ComputeNormalizedCorrelation(outAudio, nominalStart + offset, prevEnergy)
                          - offsetPenaltyScale * MathF.Abs(offset);
            if (score > bestScore)
            {
                bestScore = score;
                bestOffset = offset;
            }
        }

        return bestOffset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ComputeNormalizedCorrelation(ReadOnlySpan<float> outAudio, int candStart, float prevEnergy)
    {
        float dot = 0.0f;
        float candEnergy = 0.0f;

        for (int i = 0; i < FadeSamples; i++)
        {
            float c = outAudio[candStart + i];
            if (!float.IsFinite(c)) c = 0.0f;
            dot += _prevTailBuffer[i] * c;
            candEnergy += c * c;
        }

        float denom = MathF.Sqrt(prevEnergy * candEnergy + 1e-9f);
        return denom > 1e-8f ? dot / denom : 0.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sanitize(float s) =>
        float.IsFinite(s) ? Math.Clamp(s, -0.98f, 0.98f) : 0.0f;
}

/// <summary>
/// 10 ms peak-subframe Voice Activity Detector with -6 dB dual-threshold hysteresis,
/// method-specific sentence-tail hangover (300/450/360 ms), and Method C's 3:1 soft-knee downward expander.
/// </summary>
public sealed class SpeechActivityTracker
{
    public readonly record struct VadDecision(
        bool ShouldSynthesize,
        bool IsGateOpen,
        float PeakSubframeRms,
        float ExpanderGain,
        bool TransitionedToSilence);

    private readonly int _subframeSamples;
    private readonly double _hangoverMs;
    private readonly bool _useSoftExpander;

    private bool _isGateOpen;
    private double _hangoverRemainingMs;
    private float _expanderGain;

    public SpeechActivityTracker(AiVoiceStreamingMethod method, int sampleRateHz = 16000)
    {
        _subframeSamples = Math.Max(16, sampleRateHz / 100); // 10 ms subframe (160 @ 16 kHz)
        (_hangoverMs, _useSoftExpander) = method switch
        {
            AiVoiceStreamingMethod.MethodB_LookaheadContextHd => (450.0, false),
            AiVoiceStreamingMethod.MethodC_HybridConsonantExpander => (360.0, true),
            _ => (300.0, false)
        };
    }

    public double HangoverMs => _hangoverMs;
    public bool IsGateOpen => _isGateOpen;
    public float CurrentExpanderGain => _expanderGain;

    public void Reset()
    {
        _isGateOpen = false;
        _hangoverRemainingMs = 0.0;
        _expanderGain = 0.0f;
    }

    public static float ComputePeakSubframeRms(ReadOnlySpan<float> samples, int subframeSamples)
    {
        if (samples.IsEmpty)
        {
            return 0.0f;
        }

        int step = Math.Max(1, subframeSamples);
        float maxRms = 0.0f;

        for (int start = 0; start < samples.Length; start += step)
        {
            int len = Math.Min(step, samples.Length - start);
            double sumSq = 0.0;
            for (int i = 0; i < len; i++)
            {
                float v = samples[start + i];
                if (float.IsFinite(v))
                {
                    sumSq += (double)v * v;
                }
            }

            float rms = (float)Math.Sqrt(sumSq / len);
            if (rms > maxRms)
            {
                maxRms = rms;
            }
        }

        return maxRms;
    }

    public VadDecision EvaluateHop(
        ReadOnlySpan<float> samples,
        float openThresholdLinear,
        double hopDurationMs)
    {
        float peakSubframeRms = ComputePeakSubframeRms(samples, _subframeSamples);

        if (openThresholdLinear <= 1e-6f)
        {
            _isGateOpen = true;
            _hangoverRemainingMs = _hangoverMs;
            _expanderGain = 1.0f;
            return new VadDecision(true, true, peakSubframeRms, 1.0f, false);
        }

        // -6 dB close offset prevents chattering on quiet syllables
        float closeThresholdLinear = openThresholdLinear * 0.50118723f;
        bool wasOpen = _isGateOpen;

        if (!_isGateOpen)
        {
            if (peakSubframeRms >= openThresholdLinear)
            {
                _isGateOpen = true;
                _hangoverRemainingMs = _hangoverMs;
            }
        }
        else
        {
            if (peakSubframeRms >= closeThresholdLinear)
            {
                _hangoverRemainingMs = _hangoverMs;
            }
            else
            {
                _hangoverRemainingMs -= Math.Max(1.0, hopDurationMs);
                if (_hangoverRemainingMs <= 0.0)
                {
                    _hangoverRemainingMs = 0.0;
                    _isGateOpen = false;
                }
            }
        }

        if (_useSoftExpander)
        {
            float targetGain = ComputeSoftKneeExpanderGain(peakSubframeRms, openThresholdLinear);
            if (targetGain >= _expanderGain)
            {
                float attackAlpha = 1.0f - MathF.Exp((float)(-Math.Max(1.0, hopDurationMs) / 12.0));
                _expanderGain += attackAlpha * (targetGain - _expanderGain);
            }
            else
            {
                // Smooth 360 ms downward expansion curve (tau=120 ms reaches ~ -26 dB by 360 ms)
                float releaseAlpha = 1.0f - MathF.Exp((float)(-Math.Max(1.0, hopDurationMs) / 120.0));
                _expanderGain += releaseAlpha * (targetGain - _expanderGain);
            }

            if (!_isGateOpen)
            {
                _expanderGain = 0.0f;
            }
        }
        else
        {
            _expanderGain = _isGateOpen ? 1.0f : 0.0f;
        }

        bool transitionedToSilence = wasOpen && !_isGateOpen;
        return new VadDecision(
            ShouldSynthesize: _isGateOpen,
            IsGateOpen: _isGateOpen,
            PeakSubframeRms: peakSubframeRms,
            ExpanderGain: _expanderGain,
            TransitionedToSilence: transitionedToSilence);
    }

    private static float ComputeSoftKneeExpanderGain(float rms, float thresholdLinear)
    {
        const double kneeWidthDb = 6.0;
        const double kneeHalfDb = kneeWidthDb * 0.5;
        const double ratio = 3.0; // 3:1 downward expansion

        double thresholdDb = 20.0 * Math.Log10(Math.Max(thresholdLinear, 1e-6f));
        double inputDb = rms > 1e-7f ? 20.0 * Math.Log10(rms) : -140.0;
        double x = inputDb - thresholdDb;

        double gainDb;
        if (x >= kneeHalfDb)
        {
            gainDb = 0.0;
        }
        else if (x <= -kneeHalfDb)
        {
            gainDb = (ratio - 1.0) * x;
        }
        else
        {
            double diff = x - kneeHalfDb;
            gainDb = -((ratio - 1.0) * (diff * diff)) / (2.0 * kneeWidthDb);
        }

        return (float)Math.Clamp(Math.Pow(10.0, gainDb / 20.0), 0.0, 1.0);
    }
}

/// <summary>
/// Single shared background neural RVC streaming engine feeding both Headphones Monitor
/// and Discord Virtual Mic from ONE DirectML GPU / CPU ONNX inference stream.
/// Supports Method A (Fast Causal SOLA), Method B (High-Context Lookahead HD), and
/// Method C (Hybrid Consonant-Preserving + 3:1 Soft-Knee Downward Expander).
/// </summary>
public sealed class NeuralVoiceStreamEngine : IDisposable
{
    private const int RingCapacity16k = 16384; // ~1.02 s capacity (power of two)
    private const int RingMask16k = RingCapacity16k - 1;
    private const int CleanOutRingCapacity = 65536; // ~1.36 s @ 48 kHz (power of two)
    private const int CleanOutRingMask = CleanOutRingCapacity - 1;

    private readonly RvcOnnxPipeline _pipeline;
    private readonly BufferedWaveProvider _captureDecodeBuffer;
    private readonly ISampleProvider _centeredCaptureStereo;
    private readonly int _captureSampleRate;
    private readonly int _captureBlockAlign;
    private readonly double _resampleStep;
    private readonly bool _useAntiAliasLpf;
    private readonly LowPassBiquad _antiAliasFilter;

    private readonly object _inputRingLock = new();
    private readonly float[] _inputRing16k = new float[RingCapacity16k];
    private int _ringWritePos;
    private int _ringReadPos;
    private int _ringUnreadCount;
    private readonly int _maxUnreadSamples16k;

    // Method C: full-bandwidth clean mono path resampled to outputSr for >3.2 kHz consonant injection
    private readonly float[] _cleanOutRing;
    private int _cleanOutWritePos;
    private int _cleanOutReadPos;
    private int _cleanOutUnreadCount;
    private readonly double _cleanOutResampleStep;
    private readonly int _maxUnreadCleanOutSamples;
    private float _outHist0, _outHist1, _outHist2, _outHist3;
    private double _outSrcFracPhase;
    private readonly HighPassBiquad? _consonantHpf;
    private readonly float[] _cleanHopOutScratch;
    private readonly float[] _cleanBroadbandHistoryOut;
    private readonly float[] _cleanHpfHistoryOut;
    private float _consonantBlendGain;

    private float[] _captureStereoScratch = new float[4096];
    private float _hpPrevIn;
    private float _hpPrevOut;
    private readonly float _hpAlpha;
    private float _hist0, _hist1, _hist2, _hist3;
    private double _srcFracPhase;

    // Optional post-RVC 4-stage Studio Tone EQ (Warmth 155Hz, De-Mud 330Hz, Presence 3.2kHz, Air 7.5kHz)
    private readonly StudioToneBiquad[] _studioToneCoeffs = new StudioToneBiquad[4];
    private readonly StudioToneState[] _studioToneStates = new StudioToneState[4];
    private volatile bool _hasStudioToneEq;

    private readonly int _hopRvcFrames;
    private readonly int _tailTrimRvcFrames;
    private readonly int _hopSamples16k;
    private readonly double _hopBudgetMs;
    private readonly int _samplesPerRvcFrameOut;
    private readonly int _hopSamplesOut;
    private readonly int _tailTrimSamplesOut;
    private readonly int _fadeSamplesOut;
    private readonly SolaOverlapAddCrossfader _sola;
    private readonly SpeechActivityTracker _vadTracker;

    // Input AGC state (Method A fast speech-gated AGC; Method B dual-stage RMS + soft-tanh limiter)
    private float _agcGain = 1.0f;
    private float _prevExpanderGain;

    private readonly float[] _hopInputScratch16k;
    private readonly float[] _contextWindow16k;
    private readonly float[] _fullWindowOutScratch;
    private readonly float[] _hopMonoOutScratch;
    private readonly byte[] _stereoInterleavedOutBytes;
    private readonly byte[] _discardScratchBytes;

    private readonly BufferedWaveProvider? _monitorOutBuffer;
    private readonly BufferedWaveProvider? _discordOutBuffer;
    private readonly int _maxAllowedOutputBytes;
    private readonly int _targetKeepOutputBytes;

    private readonly AutoResetEvent _samplesAvailableEvent = new(false);
    private readonly CancellationTokenSource _stopCts = new();
    private Thread? _workerThread;
    private bool _ownsPipeline = true;

    // Live atomic/volatile parameters
    private volatile float _gainLinear = 1.0f;
    private volatile bool _enableHighPass = true;
    private double _pitchShiftSemitones = 12.0;
    private volatile float _noiseGateThresholdLinear = 0.00251189f; // -52 dB
    private volatile float _peakLevel;
    private double _lastInferenceMs;
    private bool _disposed;

    public NeuralVoiceStreamEngine(
        string voiceId,
        AiComputeBackend computePreference,
        RvcOnnxPipeline pipeline,
        WaveFormat captureFormat,
        MicTuningProfile initialProfile,
        WaveFormat? monitorMixFormat,
        WaveFormat? discordMixFormat)
    {
        VoiceId = voiceId;
        ComputePreference = computePreference;
        StreamingMethod = initialProfile.AiStreamingMethod;
        _pipeline = pipeline;

        if (_pipeline.StreamingMethod != StreamingMethod)
        {
            _pipeline.ConfigureStreamingMethod(StreamingMethod, runWarmup: true);
        }

        _captureSampleRate = Math.Max(8000, captureFormat.SampleRate);
        _captureBlockAlign = Math.Max(1, captureFormat.BlockAlign);
        _captureDecodeBuffer = new BufferedWaveProvider(captureFormat)
        {
            ReadFully = false,
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromMilliseconds(500)
        };
        _centeredCaptureStereo = VoiceDspProcessor.EnsureCenteredStereo(_captureDecodeBuffer.ToSampleProvider());

        _hpAlpha = (float)(1.0 / (1.0 + (2.0 * Math.PI * 85.0 / _captureSampleRate)));
        _resampleStep = _captureSampleRate / 16000.0;
        _useAntiAliasLpf = _captureSampleRate > 16000;
        _antiAliasFilter = LowPassBiquad.CreateButterworth(_captureSampleRate, 7200.0);

        bool isGpu = _pipeline.IsGpuExecutionProvider;
        int rvcFrames = _pipeline.RvcFrames;

        (int desiredHopRvc, int desiredTailTrimRvc, int fadeMs, int solaSearchMs) = StreamingMethod switch
        {
            AiVoiceStreamingMethod.MethodB_LookaheadContextHd => (10, 5, 20, 15),
            AiVoiceStreamingMethod.MethodC_HybridConsonantExpander => (isGpu ? 8 : 10, 2, 14, 14),
            _ => (isGpu ? 6 : 8, isGpu ? 2 : 1, 12, 12) // Method A
        };

        _tailTrimRvcFrames = Math.Min(desiredTailTrimRvc, Math.Max(1, rvcFrames / 4));
        _hopRvcFrames = Math.Clamp(desiredHopRvc, 4, Math.Max(4, rvcFrames - _tailTrimRvcFrames - 1));

        _hopSamples16k = _hopRvcFrames * 160;
        _maxUnreadSamples16k = Math.Max(_hopSamples16k + 160, (int)Math.Ceiling(_hopSamples16k * 1.6));
        _hopBudgetMs = _hopRvcFrames * 10.0;

        int outputSr = _pipeline.OutputSampleRateHz;
        _samplesPerRvcFrameOut = Math.Max(160, _pipeline.OutputWindowSamples / Math.Max(1, rvcFrames));
        _hopSamplesOut = _hopRvcFrames * _samplesPerRvcFrameOut;
        _tailTrimSamplesOut = _tailTrimRvcFrames * _samplesPerRvcFrameOut;

        int maxAllowedFadeOut = Math.Max(8, _pipeline.OutputWindowSamples - _hopSamplesOut - _tailTrimSamplesOut);
        _fadeSamplesOut = Math.Clamp(outputSr * fadeMs / 1000, 8, Math.Min(_hopSamplesOut, maxAllowedFadeOut));
        int solaSearchSamplesOut = outputSr * solaSearchMs / 1000;

        _sola = new SolaOverlapAddCrossfader(
            outputSr,
            _hopSamplesOut,
            _tailTrimSamplesOut,
            _fadeSamplesOut,
            solaSearchSamplesOut);

        _vadTracker = new SpeechActivityTracker(StreamingMethod, 16000);

        _hopInputScratch16k = new float[_hopSamples16k];
        _contextWindow16k = new float[_pipeline.InputWindowSamples16k];
        _fullWindowOutScratch = new float[Math.Max(_pipeline.OutputWindowSamples, _hopSamplesOut + _fadeSamplesOut + _tailTrimSamplesOut + 256)];
        _hopMonoOutScratch = new float[_hopSamplesOut];
        _stereoInterleavedOutBytes = new byte[_hopSamplesOut * 2 * sizeof(float)];
        _discardScratchBytes = new byte[Math.Max(4096, _stereoInterleavedOutBytes.Length)];

        // Initialize Method C clean >3.2 kHz consonant residual buffers only when Method C is selected
        if (StreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander)
        {
            _cleanOutRing = new float[CleanOutRingCapacity];
            _cleanOutResampleStep = _captureSampleRate / (double)outputSr;
            _maxUnreadCleanOutSamples = (int)Math.Ceiling(_maxUnreadSamples16k * (outputSr / 16000.0)) + _hopSamplesOut;
            _consonantHpf = HighPassBiquad.CreateButterworth(outputSr, 3200.0);
            _cleanHopOutScratch = new float[_hopSamplesOut];
            int histCap = _hopSamplesOut + _tailTrimSamplesOut + _fadeSamplesOut + solaSearchSamplesOut + 128;
            _cleanBroadbandHistoryOut = new float[histCap];
            _cleanHpfHistoryOut = new float[histCap];
        }
        else
        {
            _cleanOutRing = [];
            _cleanHopOutScratch = [];
            _cleanBroadbandHistoryOut = [];
            _cleanHpfHistoryOut = [];
        }

        _lastInferenceMs = Math.Round(_pipeline.WarmupElapsedMs, 1);
        UpdateFromProfile(initialProfile);

        var outStereoFmt = WaveFormat.CreateIeeeFloatWaveFormat(outputSr, 2);
        double maxAllowedOutputMs = 1.8 * _hopBudgetMs + 35.0;
        double targetKeepOutputMs = Math.Max(16.0, 0.5 * _hopBudgetMs + 10.0);
        int blockAlign = outStereoFmt.BlockAlign;
        _maxAllowedOutputBytes = AlignBytes((int)(outStereoFmt.AverageBytesPerSecond * maxAllowedOutputMs / 1000.0), blockAlign);
        _targetKeepOutputBytes = AlignBytes((int)(outStereoFmt.AverageBytesPerSecond * targetKeepOutputMs / 1000.0), blockAlign);
        TimeSpan bufferCap = TimeSpan.FromMilliseconds(Math.Max(400.0, maxAllowedOutputMs * 2.5));

        if (monitorMixFormat is not null)
        {
            _monitorOutBuffer = new BufferedWaveProvider(outStereoFmt)
            {
                ReadFully = true,
                DiscardOnBufferOverflow = true,
                BufferDuration = bufferCap
            };
            MonitorWaveOutput = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(
                _monitorOutBuffer.ToSampleProvider(),
                monitorMixFormat);
        }

        if (discordMixFormat is not null)
        {
            _discordOutBuffer = new BufferedWaveProvider(outStereoFmt)
            {
                ReadFully = true,
                DiscardOnBufferOverflow = true,
                BufferDuration = bufferCap
            };
            DiscordWaveOutput = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(
                _discordOutBuffer.ToSampleProvider(),
                discordMixFormat);
        }
    }

    public string VoiceId { get; }
    public AiComputeBackend ComputePreference { get; }
    public AiVoiceStreamingMethod StreamingMethod { get; }
    public IWaveProvider? MonitorWaveOutput { get; }
    public IWaveProvider? DiscordWaveOutput { get; }
    public float PeakLevel => _peakLevel;

    public AiVoiceEngineDiagnostics CurrentDiagnostics => new(
        ActiveExecutionProvider: _pipeline.ActiveExecutionProvider,
        ActiveDeviceName: _pipeline.ActiveDeviceName,
        LastInferenceMs: Volatile.Read(ref _lastInferenceMs),
        HopBudgetMs: _hopBudgetMs,
        OutputSampleRateHz: _pipeline.OutputSampleRateHz)
    {
        StreamingMethod = StreamingMethod
    };

    public void UpdateFromProfile(MicTuningProfile profile)
    {
        double clampedGainDb = Math.Clamp(profile.MicGainDb, -18.0, 20.0);
        _gainLinear = (float)Math.Pow(10.0, clampedGainDb / 20.0);
        _enableHighPass = profile.HighPassRumbleCut;
        Volatile.Write(ref _pitchShiftSemitones, Math.Clamp(profile.AiPitchShiftSemitones, -24.0, 24.0));

        double gateDb = Math.Clamp(profile.AiNoiseGateDb, -80.0, -12.0);
        _noiseGateThresholdLinear = gateDb <= -79.5
            ? 0.0f
            : (float)Math.Pow(10.0, gateDb / 20.0);

        int outSr = Math.Max(16000, _pipeline.OutputSampleRateHz);
        double warmth = Math.Clamp(profile.WarmthDb, -12.0, 12.0);
        double deMud = Math.Clamp(profile.DeMudDb, -12.0, 12.0);
        double presence = Math.Clamp(profile.PresenceDb, -12.0, 12.0);
        double air = Math.Clamp(profile.AirDb, -12.0, 12.0);

        _studioToneCoeffs[0] = Math.Abs(warmth) > 0.04 ? StudioToneBiquad.Peaking(outSr, 155.0, 0.85, warmth) : StudioToneBiquad.Bypass;
        _studioToneCoeffs[1] = Math.Abs(deMud) > 0.04 ? StudioToneBiquad.Peaking(outSr, 330.0, 1.20, deMud) : StudioToneBiquad.Bypass;
        _studioToneCoeffs[2] = Math.Abs(presence) > 0.04 ? StudioToneBiquad.Peaking(outSr, 3200.0, 0.90, presence) : StudioToneBiquad.Bypass;
        _studioToneCoeffs[3] = Math.Abs(air) > 0.04 ? StudioToneBiquad.HighShelf(outSr, 7500.0, air) : StudioToneBiquad.Bypass;
        _hasStudioToneEq = Math.Abs(warmth) > 0.04 || Math.Abs(deMud) > 0.04 || Math.Abs(presence) > 0.04 || Math.Abs(air) > 0.04;
    }

    public void Start()
    {
        if (_workerThread is not null) return;

        _workerThread = new Thread(InferenceWorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "WinState-RVC-NeuralVoice"
        };
        _workerThread.Start();
    }

    public void PushCaptureBytes(byte[] buffer, int offset, int bytesRecorded)
    {
        if (_disposed || bytesRecorded <= 0) return;

        _captureDecodeBuffer.AddSamples(buffer, offset, bytesRecorded);
        int framesAvailable = _captureDecodeBuffer.BufferedBytes / _captureBlockAlign;
        if (framesAvailable <= 0) return;

        int stereoNeeded = framesAvailable * 2;
        if (_captureStereoScratch.Length < stereoNeeded)
        {
            _captureStereoScratch = new float[stereoNeeded];
        }

        int stereoRead = _centeredCaptureStereo.Read(_captureStereoScratch, 0, stereoNeeded);
        int framesRead = stereoRead / 2;
        if (framesRead <= 0) return;

        float gain = _gainLinear;
        bool useHp = _enableHighPass;
        bool collectCleanOut = StreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander;
        bool signalReady = false;

        lock (_inputRingLock)
        {
            for (int f = 0; f < framesRead; f++)
            {
                float l = _captureStereoScratch[f * 2];
                float r = _captureStereoScratch[f * 2 + 1];
                float s = 0.5f * (l + r);
                if (!float.IsFinite(s)) s = 0.0f;

                if (useHp)
                {
                    float hpOut = _hpAlpha * (_hpPrevOut + s - _hpPrevIn);
                    _hpPrevIn = s;
                    _hpPrevOut = hpOut;
                    s = hpOut;
                }

                s = Math.Clamp(s * gain, -1.25f, 1.25f);

                // Method C: capture full-bandwidth clean mono at outputSr BEFORE 7.2 kHz LPF
                if (collectCleanOut)
                {
                    _outHist0 = _outHist1;
                    _outHist1 = _outHist2;
                    _outHist2 = _outHist3;
                    _outHist3 = s;

                    while (_outSrcFracPhase < 1.0)
                    {
                        float outSample = Hermite4(_outHist0, _outHist1, _outHist2, _outHist3, (float)_outSrcFracPhase);
                        _cleanOutRing[_cleanOutWritePos] = outSample;
                        _cleanOutWritePos = (_cleanOutWritePos + 1) & CleanOutRingMask;
                        _cleanOutUnreadCount++;
                        _outSrcFracPhase += _cleanOutResampleStep;
                    }

                    _outSrcFracPhase -= 1.0;
                }

                float s16k = _useAntiAliasLpf ? _antiAliasFilter.Process(s) : s;

                // Shift 4-point Hermite history for 16 kHz RVC stream
                _hist0 = _hist1;
                _hist1 = _hist2;
                _hist2 = _hist3;
                _hist3 = s16k;

                while (_srcFracPhase < 1.0)
                {
                    float frac = (float)_srcFracPhase;
                    float out16k = Hermite4(_hist0, _hist1, _hist2, _hist3, frac);
                    _inputRing16k[_ringWritePos] = out16k;
                    _ringWritePos = (_ringWritePos + 1) & RingMask16k;
                    _ringUnreadCount++;
                    _srcFracPhase += _resampleStep;
                }

                _srcFracPhase -= 1.0;
            }

            // Cap queued unread input to ~1.6 * hop so transient DirectML spikes never build up latency
            if (_ringUnreadCount > _maxUnreadSamples16k)
            {
                int drop = _ringUnreadCount - _maxUnreadSamples16k;
                _ringReadPos = (_ringReadPos + drop) & RingMask16k;
                _ringUnreadCount = _maxUnreadSamples16k;
            }

            if (collectCleanOut && _cleanOutUnreadCount > _maxUnreadCleanOutSamples)
            {
                int dropOut = _cleanOutUnreadCount - _maxUnreadCleanOutSamples;
                _cleanOutReadPos = (_cleanOutReadPos + dropOut) & CleanOutRingMask;
                _cleanOutUnreadCount = _maxUnreadCleanOutSamples;
            }

            signalReady = _ringUnreadCount >= _hopSamples16k;
        }

        if (signalReady)
        {
            try { _samplesAvailableEvent.Set(); } catch { }
        }
    }

    private void InferenceWorkerLoop()
    {
        var token = _stopCts.Token;

        while (!token.IsCancellationRequested)
        {
            bool poppedHop = false;

            lock (_inputRingLock)
            {
                if (_ringUnreadCount >= _hopSamples16k)
                {
                    for (int i = 0; i < _hopSamples16k; i++)
                    {
                        _hopInputScratch16k[i] = _inputRing16k[_ringReadPos];
                        _ringReadPos = (_ringReadPos + 1) & RingMask16k;
                    }
                    _ringUnreadCount -= _hopSamples16k;

                    if (StreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander)
                    {
                        PopSynchronizedCleanOutHop();
                    }

                    poppedHop = true;
                }
            }

            if (!poppedHop)
            {
                float decayed = _peakLevel * 0.85f;
                _peakLevel = decayed < 1e-4f ? 0.0f : decayed;
                _samplesAvailableEvent.WaitOne(25);
                continue;
            }

            try
            {
                ProcessSingleHop();
            }
            catch (Exception ex)
            {
                LiveTerminalBus.Warn($"AI voice hop warning: {ex.Message}");
            }
        }
    }

    private void PopSynchronizedCleanOutHop()
    {
        int available = _cleanOutUnreadCount;
        int toRead = Math.Min(available, _hopSamplesOut);
        float lastVal = 0.0f;

        for (int i = 0; i < toRead; i++)
        {
            lastVal = _cleanOutRing[_cleanOutReadPos];
            _cleanHopOutScratch[i] = lastVal;
            _cleanOutReadPos = (_cleanOutReadPos + 1) & CleanOutRingMask;
        }
        _cleanOutUnreadCount -= toRead;

        for (int i = toRead; i < _hopSamplesOut; i++)
        {
            _cleanHopOutScratch[i] = lastVal;
        }

        // Keep clean output ring locked within ±4 samples of the 16 kHz ring over multi-hour sessions
        int expectedRemaining = (int)Math.Round(_ringUnreadCount * (_pipeline.OutputSampleRateHz / 16000.0));
        int drift = _cleanOutUnreadCount - expectedRemaining;
        if (drift > 4)
        {
            int trim = drift;
            _cleanOutReadPos = (_cleanOutReadPos + trim) & CleanOutRingMask;
            _cleanOutUnreadCount -= trim;
        }
    }

    private void ProcessSingleHop()
    {
        float openThreshold = _noiseGateThresholdLinear;

        // 1. Evaluate 10 ms peak-subframe VAD + hysteresis + hangover on pre-AGC hop
        var vad = _vadTracker.EvaluateHop(_hopInputScratch16k, openThreshold, _hopBudgetMs);

        // 2. Apply method-specific speech-gated AGC smoothly into _contextWindow16k
        ApplyInputAgcAndAdvanceContext(vad.PeakSubframeRms, openThreshold);

        if (StreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander)
        {
            AdvanceMethodCCleanHistory();
        }

        if (vad.TransitionedToSilence)
        {
            _pipeline.ResetStreamingState();
        }

        if (!vad.ShouldSynthesize)
        {
            _sola.ProcessSilenceHop(_hopMonoOutScratch);
            _consonantBlendGain = 0.0f;
            _prevExpanderGain = 0.0f;
        }
        else
        {
            double pitchSt = Volatile.Read(ref _pitchShiftSemitones);
            long t0 = Stopwatch.GetTimestamp();
            int outLen = _pipeline.ConvertWindow(
                _contextWindow16k,
                pitchSt,
                _fullWindowOutScratch,
                _hopRvcFrames,
                _tailTrimRvcFrames);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Volatile.Write(ref _lastInferenceMs, Math.Round(elapsedMs, 1));

            _sola.ProcessHop(_fullWindowOutScratch.AsSpan(0, outLen), _hopMonoOutScratch);

            if (StreamingMethod == AiVoiceStreamingMethod.MethodC_HybridConsonantExpander)
            {
                ApplyMethodCConsonantInjectionAndExpander(vad.ExpanderGain);
            }
        }

        // Interleave mono hop -> stereo float bytes (applying optional Studio Tone EQ) and compute PeakLevel
        var outFloats = MemoryMarshal.Cast<byte, float>(_stereoInterleavedOutBytes.AsSpan());
        bool applyToneEq = _hasStudioToneEq;
        float hopPeak = 0.0f;
        for (int i = 0; i < _hopSamplesOut; i++)
        {
            float s = _hopMonoOutScratch[i];
            if (!float.IsFinite(s)) s = 0.0f;
            if (applyToneEq)
            {
                for (int stg = 0; stg < 4; stg++)
                {
                    s = StudioToneBiquad.Process(s, in _studioToneCoeffs[stg], ref _studioToneStates[stg]);
                }
                s = Math.Clamp(s / (1.0f + 0.15f * MathF.Abs(s)), -0.96f, 0.96f);
            }
            outFloats[i * 2] = s;
            outFloats[i * 2 + 1] = s;
            float abs = MathF.Abs(s);
            if (abs > hopPeak) hopPeak = abs;
        }

        float decayedPeak = Math.Max(hopPeak, _peakLevel * 0.72f);
        _peakLevel = decayedPeak < 1e-4f ? 0.0f : decayedPeak;

        // Trim any transient output buffer accumulation before adding samples so lag never locks in
        TrimOutputBufferIfNeeded(_monitorOutBuffer, _maxAllowedOutputBytes, _targetKeepOutputBytes, _discardScratchBytes);
        TrimOutputBufferIfNeeded(_discordOutBuffer, _maxAllowedOutputBytes, _targetKeepOutputBytes, _discardScratchBytes);

        _monitorOutBuffer?.AddSamples(_stereoInterleavedOutBytes, 0, _stereoInterleavedOutBytes.Length);
        _discordOutBuffer?.AddSamples(_stereoInterleavedOutBytes, 0, _stereoInterleavedOutBytes.Length);
    }

    private void ApplyInputAgcAndAdvanceContext(float peakSubframeRms, float openThreshold)
    {
        int winLen = _contextWindow16k.Length;
        int keepLen = winLen - _hopSamples16k;
        Array.Copy(_contextWindow16k, _hopSamples16k, _contextWindow16k, 0, keepLen);

        float startGain = _agcGain;
        float endGain = startGain;

        if (StreamingMethod == AiVoiceStreamingMethod.MethodA_LowLatencySola)
        {
            // Target -18 dBFS (0.12589), max boost +14 dB (5.0119x), frozen below gate floor
            if (peakSubframeRms >= Math.Max(openThreshold, 1e-5f))
            {
                const float targetRms = 0.12589254f;
                const float maxBoost = 5.0118723f;
                const float minGain = 0.5011872f;
                float desired = Math.Clamp(targetRms / peakSubframeRms, minGain, maxBoost);
                double tauMs = desired < startGain ? 15.0 : 350.0;
                float alpha = 1.0f - MathF.Exp((float)(-_hopBudgetMs / tauMs));
                endGain = startGain + alpha * (desired - startGain);
                _agcGain = endGain;
            }
        }
        else if (StreamingMethod == AiVoiceStreamingMethod.MethodB_LookaheadContextHd)
        {
            // Dual-stage RMS (-16 dBFS target, up to +16 dB) + soft-tanh limiter
            if (peakSubframeRms >= Math.Max(openThreshold, 1e-5f))
            {
                const float targetRms = 0.15848932f;
                const float maxBoost = 6.3095734f;
                const float minGain = 0.39810717f;
                float desired = Math.Clamp(targetRms / peakSubframeRms, minGain, maxBoost);
                double tauMs = desired < startGain ? 20.0 : 380.0;
                float alpha = 1.0f - MathF.Exp((float)(-_hopBudgetMs / tauMs));
                endGain = startGain + alpha * (desired - startGain);
                _agcGain = endGain;
            }
        }
        else
        {
            startGain = 1.0f;
            endGain = 1.0f;
            _agcGain = 1.0f;
        }

        bool useSoftTanhLimiter = StreamingMethod == AiVoiceStreamingMethod.MethodB_LookaheadContextHd;
        float invHop = 1.0f / Math.Max(1, _hopSamples16k);

        for (int i = 0; i < _hopSamples16k; i++)
        {
            float g = startGain + (endGain - startGain) * (i * invHop);
            float sample = _hopInputScratch16k[i] * g;
            if (!float.IsFinite(sample)) sample = 0.0f;

            if (useSoftTanhLimiter)
            {
                float absS = MathF.Abs(sample);
                if (absS > 0.70f)
                {
                    sample = MathF.Sign(sample) * (0.70f + 0.30f * MathF.Tanh((absS - 0.70f) / 0.30f));
                }
            }

            _contextWindow16k[keepLen + i] = Math.Clamp(sample, -1.0f, 1.0f);
        }
    }

    private void AdvanceMethodCCleanHistory()
    {
        int histLen = _cleanHpfHistoryOut.Length;
        int keep = histLen - _hopSamplesOut;
        Array.Copy(_cleanBroadbandHistoryOut, _hopSamplesOut, _cleanBroadbandHistoryOut, 0, keep);
        Array.Copy(_cleanHpfHistoryOut, _hopSamplesOut, _cleanHpfHistoryOut, 0, keep);

        var hpf = _consonantHpf!;
        for (int i = 0; i < _hopSamplesOut; i++)
        {
            float clean = _cleanHopOutScratch[i];
            if (!float.IsFinite(clean)) clean = 0.0f;
            _cleanBroadbandHistoryOut[keep + i] = clean;
            _cleanHpfHistoryOut[keep + i] = hpf.Process(clean);
        }
    }

    private void ApplyMethodCConsonantInjectionAndExpander(float targetExpanderGain)
    {
        int histLen = _cleanHpfHistoryOut.Length;
        int alignedStart = Math.Clamp(
            histLen - _tailTrimSamplesOut - _fadeSamplesOut - _hopSamplesOut + _sola.LastBestOffset,
            0,
            Math.Max(0, histLen - _hopSamplesOut));

        int subLen = Math.Max(1, _hopSamplesOut / Math.Max(1, _hopRvcFrames));
        int fadeRvcFrames = Math.Max(1, (int)Math.Round(_fadeSamplesOut / (double)_samplesPerRvcFrameOut));
        int rvcStartFrame = Math.Max(0, _pipeline.RvcFrames - _tailTrimRvcFrames - fadeRvcFrames - _hopRvcFrames);

        float startExp = _prevExpanderGain;
        float endExp = targetExpanderGain;
        _prevExpanderGain = endExp;
        float invHop = 1.0f / Math.Max(1, _hopSamplesOut);

        for (int r = 0; r < _hopRvcFrames; r++)
        {
            int subStart = r * subLen;
            int subEnd = (r == _hopRvcFrames - 1) ? _hopSamplesOut : Math.Min(_hopSamplesOut, subStart + subLen);
            int actualSubLen = subEnd - subStart;
            if (actualSubLen <= 1) continue;

            // Measure clean broadband ZCR + RMS and >3.2 kHz HPF RMS over the time-aligned subframe
            int zeroCrossings = 0;
            float prevClean = _cleanBroadbandHistoryOut[alignedStart + subStart];
            double cleanSqSum = prevClean * prevClean;
            double hpfSqSum = 0.0;

            float firstHpf = _cleanHpfHistoryOut[alignedStart + subStart];
            hpfSqSum += firstHpf * firstHpf;

            for (int i = subStart + 1; i < subEnd; i++)
            {
                float c = _cleanBroadbandHistoryOut[alignedStart + i];
                if ((prevClean < 0.0f && c >= 0.0f) || (prevClean >= 0.0f && c < 0.0f))
                {
                    zeroCrossings++;
                }
                prevClean = c;
                cleanSqSum += c * c;

                float h = _cleanHpfHistoryOut[alignedStart + i];
                hpfSqSum += h * h;
            }

            float zcr = zeroCrossings / (float)(actualSubLen - 1);
            float cleanRms = (float)Math.Sqrt(cleanSqSum / actualSubLen);
            float hpfRms = (float)Math.Sqrt(hpfSqSum / actualSubLen);

            int f0Idx = Math.Clamp(rvcStartFrame + r, 0, _pipeline.RvcFrames - 1);
            bool isVoiced = _pipeline.GetF0ContourFrameHz(f0Idx) > 40.0;

            float targetBlend;
            if (cleanRms < 0.001f || hpfRms < 0.0004f)
            {
                targetBlend = 0.0f;
            }
            else if (!isVoiced && zcr >= 0.14f)
            {
                // Unvoiced fricative/plosive burst (s/sh/f/th/t/k/p): blend ~38% >3.2 kHz clean detail
                float zcrFactor = Math.Clamp((zcr - 0.14f) / 0.14f, 0.25f, 1.0f);
                targetBlend = 0.38f * zcrFactor;
            }
            else if (!isVoiced && zcr >= 0.09f)
            {
                targetBlend = 0.14f;
            }
            else
            {
                // Ducked to <=4% on voiced vowels so 100% of the AI speaker timbre stays intact
                targetBlend = zcr > 0.22f ? 0.04f : 0.02f * Math.Clamp(zcr / 0.15f, 0.0f, 1.0f);
            }

            for (int i = subStart; i < subEnd; i++)
            {
                _consonantBlendGain += 0.015f * (targetBlend - _consonantBlendGain);
                float expGain = startExp + (endExp - startExp) * (i * invHop);
                float mixed = (_hopMonoOutScratch[i] + _consonantBlendGain * _cleanHpfHistoryOut[alignedStart + i]) * expGain;
                _hopMonoOutScratch[i] = Math.Clamp(mixed / (1.0f + 0.12f * MathF.Abs(mixed)), -0.96f, 0.96f);
            }
        }
    }

    private static void TrimOutputBufferIfNeeded(
        BufferedWaveProvider? buffer,
        int maxAllowedBytes,
        int targetKeepBytes,
        byte[] discardScratch)
    {
        if (buffer is null) return;

        int buffered = buffer.BufferedBytes;
        if (buffered <= maxAllowedBytes) return;

        int blockAlign = Math.Max(1, buffer.WaveFormat.BlockAlign);
        int excess = buffered - targetKeepBytes;
        excess = (excess / blockAlign) * blockAlign;

        while (excess > 0)
        {
            int chunk = Math.Min(excess, discardScratch.Length);
            int drained = buffer.Read(discardScratch, 0, chunk);
            if (drained <= 0) break;
            excess -= drained;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlignBytes(int rawBytes, int blockAlign)
    {
        int align = Math.Max(1, blockAlign);
        return Math.Max(align, (rawBytes / align) * align);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Hermite4(float y0, float y1, float y2, float y3, float frac)
    {
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * frac + c2) * frac + c1) * frac + c0;
    }

    /// <summary>
    /// Stops the worker thread safely and detaches the already-warmed <see cref="RvcOnnxPipeline"/>
    /// so live streaming method switches (Method A &lt;-&gt; B &lt;-&gt; C) avoid reloading ONNX weights from disk.
    /// </summary>
    public RvcOnnxPipeline? DetachPipelineAndStop()
    {
        if (_disposed) return null;
        _ownsPipeline = false;
        Dispose();
        return _pipeline;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _stopCts.Cancel(); } catch { }
        try { _samplesAvailableEvent.Set(); } catch { }

        if (_workerThread is { IsAlive: true })
        {
            try { _workerThread.Join(1500); } catch { }
        }

        if (_ownsPipeline)
        {
            try { _pipeline.Dispose(); } catch { }
        }

        try { _samplesAvailableEvent.Dispose(); } catch { }
        try { _stopCts.Dispose(); } catch { }
    }

    private sealed class LowPassBiquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1, _z2;

        private LowPassBiquad(float b0, float b1, float b2, float a1, float a2)
        {
            _b0 = b0;
            _b1 = b1;
            _b2 = b2;
            _a1 = a1;
            _a2 = a2;
        }

        public static LowPassBiquad CreateButterworth(int sampleRate, double cutoffHz)
        {
            double fc = Math.Clamp(cutoffHz, 100.0, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * fc / sampleRate;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * 0.70710678);

            double b0 = (1.0 - cosW) * 0.5;
            double b1 = 1.0 - cosW;
            double b2 = (1.0 - cosW) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW;
            double a2 = 1.0 - alpha;

            return new LowPassBiquad(
                (float)(b0 / a0),
                (float)(b1 / a0),
                (float)(b2 / a0),
                (float)(a1 / a0),
                (float)(a2 / a0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            if (!float.IsFinite(y))
            {
                _z1 = 0f;
                _z2 = 0f;
                return 0f;
            }
            return y;
        }
    }

    private sealed class HighPassBiquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1, _z2;

        private HighPassBiquad(float b0, float b1, float b2, float a1, float a2)
        {
            _b0 = b0;
            _b1 = b1;
            _b2 = b2;
            _a1 = a1;
            _a2 = a2;
        }

        public static HighPassBiquad CreateButterworth(int sampleRate, double cutoffHz)
        {
            double fc = Math.Clamp(cutoffHz, 80.0, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * fc / sampleRate;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * 0.70710678);

            double b0 = (1.0 + cosW) * 0.5;
            double b1 = -(1.0 + cosW);
            double b2 = (1.0 + cosW) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW;
            double a2 = 1.0 - alpha;

            return new HighPassBiquad(
                (float)(b0 / a0),
                (float)(b1 / a0),
                (float)(b2 / a0),
                (float)(a1 / a0),
                (float)(a2 / a0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            if (!float.IsFinite(y))
            {
                _z1 = 0f;
                _z2 = 0f;
                return 0f;
            }
            return y;
        }
    }

    private struct StudioToneState
    {
        public float Z1;
        public float Z2;
    }

    private readonly record struct StudioToneBiquad(float B0, float B1, float B2, float A1, float A2)
    {
        public static StudioToneBiquad Bypass => new(1f, 0f, 0f, 0f, 0f);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Process(float x, in StudioToneBiquad c, ref StudioToneState s)
        {
            float y = c.B0 * x + s.Z1;
            s.Z1 = c.B1 * x - c.A1 * y + s.Z2;
            s.Z2 = c.B2 * x - c.A2 * y;
            if (!float.IsFinite(y))
            {
                s.Z1 = 0f;
                s.Z2 = 0f;
                return 0f;
            }
            return y;
        }

        public static StudioToneBiquad Peaking(int sr, double freqHz, double q, double gainDb)
        {
            if (Math.Abs(gainDb) < 0.03) return Bypass;
            double f = Math.Clamp(freqHz, 25.0, sr * 0.45);
            double a = Math.Pow(10.0, Math.Clamp(gainDb, -15.0, 15.0) / 40.0);
            double w0 = 2.0 * Math.PI * f / sr;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.2, q));

            double b0 = 1.0 + alpha * a;
            double b1 = -2.0 * cosW;
            double b2 = 1.0 - alpha * a;
            double a0 = 1.0 + alpha / a;
            double a1 = -2.0 * cosW;
            double a2 = 1.0 - alpha / a;
            return new((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }

        public static StudioToneBiquad HighShelf(int sr, double freqHz, double gainDb)
        {
            if (Math.Abs(gainDb) < 0.03) return Bypass;
            double f = Math.Clamp(freqHz, 800.0, sr * 0.45);
            double a = Math.Pow(10.0, Math.Clamp(gainDb, -15.0, 15.0) / 40.0);
            double w0 = 2.0 * Math.PI * f / sr;
            double cosW = Math.Cos(w0);
            double sqrtA2Alpha = 2.0 * Math.Sqrt(a) * (Math.Sin(w0) / (2.0 * 0.7071));

            double b0 = a * ((a + 1.0) + (a - 1.0) * cosW + sqrtA2Alpha);
            double b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW);
            double b2 = a * ((a + 1.0) + (a - 1.0) * cosW - sqrtA2Alpha);
            double a0 = (a + 1.0) - (a - 1.0) * cosW + sqrtA2Alpha;
            double a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW);
            double a2 = (a + 1.0) - (a - 1.0) * cosW - sqrtA2Alpha;
            return new((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }
    }
}
