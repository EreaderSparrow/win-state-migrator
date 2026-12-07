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
        FadeSamples = Math.Clamp(fadeSamples ?? (outputSampleRateHz * 30 / 1000), 8, hopSamples);
        SolaSearchSamples = Math.Max(0, solaSearchSamples ?? (outputSampleRateHz / 400));

        _prevTailBuffer = new float[FadeSamples];
    }

    public int OutputSampleRateHz { get; }
    public int HopSamples { get; }
    public int TailTrimSamples { get; }
    public int FadeSamples { get; }
    public int SolaSearchSamples { get; }

    public void Reset()
    {
        Array.Clear(_prevTailBuffer, 0, _prevTailBuffer.Length);
        _hasValidTail = false;
    }

    public int ProcessSilenceHop(Span<float> hopOutput)
    {
        if (hopOutput.Length < HopSamples)
        {
            throw new ArgumentException($"hopOutput must have length >= {HopSamples}.", nameof(hopOutput));
        }

        hopOutput.Slice(0, HopSamples).Clear();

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

        int bestOffset = 0;
        float bestScore = float.NegativeInfinity;

        for (int offset = minOffset; offset <= maxOffset; offset++)
        {
            int candStart = nominalStart + offset;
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
            float score = denom > 1e-8f ? dot / denom : 0.0f;

            if (score > bestScore)
            {
                bestScore = score;
                bestOffset = offset;
            }
        }

        return bestOffset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sanitize(float s) =>
        float.IsFinite(s) ? Math.Clamp(s, -0.98f, 0.98f) : 0.0f;
}

/// <summary>
/// Single shared background neural RVC streaming engine feeding both Headphones Monitor
/// and Discord Virtual Mic from ONE DirectML GPU / CPU ONNX inference stream.
/// </summary>
public sealed class NeuralVoiceStreamEngine : IDisposable
{
    private const int RingCapacity16k = 16384; // ~1.02 s capacity (power of two)
    private const int RingMask16k = RingCapacity16k - 1;
    private const int MaxUnreadSamples16k = 16000 * 350 / 1000; // ~350 ms hard latency cap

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

    private float[] _captureStereoScratch = new float[4096];
    private float _hpPrevIn;
    private float _hpPrevOut;
    private readonly float _hpAlpha;
    private float _hist0, _hist1, _hist2, _hist3;
    private double _srcFracPhase;

    private readonly int _hopRvcFrames;
    private readonly int _hopSamples16k;
    private readonly int _tailTrimSamples16k;
    private readonly double _hopBudgetMs;
    private readonly int _hopSamplesOut;
    private readonly SolaOverlapAddCrossfader _sola;

    private readonly float[] _hopInputScratch16k;
    private readonly float[] _contextWindow16k;
    private readonly float[] _fullWindowOutScratch;
    private readonly float[] _hopMonoOutScratch;
    private readonly byte[] _stereoInterleavedOutBytes;

    private readonly BufferedWaveProvider? _monitorOutBuffer;
    private readonly BufferedWaveProvider? _discordOutBuffer;

    private readonly AutoResetEvent _samplesAvailableEvent = new(false);
    private readonly CancellationTokenSource _stopCts = new();
    private Thread? _workerThread;

    // Live atomic/volatile parameters
    private volatile float _gainLinear = 1.0f;
    private volatile bool _enableHighPass = true;
    private double _pitchShiftSemitones = 12.0;
    private volatile float _noiseGateThresholdLinear = 0.00501187f; // -46 dB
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
        _pipeline = pipeline;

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

        int cvFrames = _pipeline.ContentVecFrames;
        int rvcFrames = _pipeline.RvcFrames;
        int defaultHopFrames = cvFrames >= 32 ? 16 : 20;
        _hopRvcFrames = Math.Clamp(defaultHopFrames, 4, Math.Max(4, rvcFrames / 2));
        int tailTrimRvcFrames = 1;

        _hopSamples16k = _hopRvcFrames * 160;
        _tailTrimSamples16k = tailTrimRvcFrames * 160;
        _hopBudgetMs = _hopRvcFrames * 10.0;

        int outputSr = _pipeline.OutputSampleRateHz;
        int samplesPerRvcFrameOut = Math.Max(160, _pipeline.OutputWindowSamples / Math.Max(1, rvcFrames));
        _hopSamplesOut = _hopRvcFrames * samplesPerRvcFrameOut;
        int tailTrimSamplesOut = tailTrimRvcFrames * samplesPerRvcFrameOut;
        int fadeSamplesOut = Math.Min(_hopSamplesOut, outputSr * 30 / 1000);
        int solaSearchSamplesOut = outputSr / 400;

        _sola = new SolaOverlapAddCrossfader(
            outputSr,
            _hopSamplesOut,
            tailTrimSamplesOut,
            fadeSamplesOut,
            solaSearchSamplesOut);

        _hopInputScratch16k = new float[_hopSamples16k];
        _contextWindow16k = new float[_pipeline.InputWindowSamples16k];
        _fullWindowOutScratch = new float[Math.Max(_pipeline.OutputWindowSamples, _hopSamplesOut + fadeSamplesOut + tailTrimSamplesOut + 256)];
        _hopMonoOutScratch = new float[_hopSamplesOut];
        _stereoInterleavedOutBytes = new byte[_hopSamplesOut * 2 * sizeof(float)];

        _lastInferenceMs = Math.Round(_pipeline.WarmupElapsedMs, 1);
        UpdateFromProfile(initialProfile);

        var outStereoFmt = WaveFormat.CreateIeeeFloatWaveFormat(outputSr, 2);
        if (monitorMixFormat is not null)
        {
            _monitorOutBuffer = new BufferedWaveProvider(outStereoFmt)
            {
                ReadFully = true,
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(650)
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
                BufferDuration = TimeSpan.FromMilliseconds(650)
            };
            DiscordWaveOutput = VoiceDspProcessor.AdaptStereoToWasapiMixFormat(
                _discordOutBuffer.ToSampleProvider(),
                discordMixFormat);
        }
    }

    public string VoiceId { get; }
    public AiComputeBackend ComputePreference { get; }
    public IWaveProvider? MonitorWaveOutput { get; }
    public IWaveProvider? DiscordWaveOutput { get; }
    public float PeakLevel => _peakLevel;

    public AiVoiceEngineDiagnostics CurrentDiagnostics => new(
        ActiveExecutionProvider: _pipeline.ActiveExecutionProvider,
        ActiveDeviceName: _pipeline.ActiveDeviceName,
        LastInferenceMs: Volatile.Read(ref _lastInferenceMs),
        HopBudgetMs: _hopBudgetMs,
        OutputSampleRateHz: _pipeline.OutputSampleRateHz);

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
                if (_useAntiAliasLpf)
                {
                    s = _antiAliasFilter.Process(s);
                }

                // Shift 4-point Hermite history
                _hist0 = _hist1;
                _hist1 = _hist2;
                _hist2 = _hist3;
                _hist3 = s;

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

            // Cap queued unread input at ~350 ms so latency can never accumulate
            if (_ringUnreadCount > MaxUnreadSamples16k)
            {
                int drop = _ringUnreadCount - MaxUnreadSamples16k;
                _ringReadPos = (_ringReadPos + drop) & RingMask16k;
                _ringUnreadCount = MaxUnreadSamples16k;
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
                    poppedHop = true;
                }
            }

            if (!poppedHop)
            {
                _peakLevel *= 0.85f;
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

    private void ProcessSingleHop()
    {
        int winLen = _contextWindow16k.Length;
        int keepLen = winLen - _hopSamples16k;
        Array.Copy(_contextWindow16k, _hopSamples16k, _contextWindow16k, 0, keepLen);
        Array.Copy(_hopInputScratch16k, 0, _contextWindow16k, keepLen, _hopSamples16k);

        // Compute RMS over newest (hop + tail) 16 kHz samples for Noise Gate bypass
        int gateSpanLen = Math.Min(winLen, _hopSamples16k + _tailTrimSamples16k);
        int gateStart = winLen - gateSpanLen;
        float energySum = 0.0f;
        for (int i = gateStart; i < winLen; i++)
        {
            float v = _contextWindow16k[i];
            energySum += v * v;
        }
        float rms = MathF.Sqrt(energySum / Math.Max(1, gateSpanLen));

        if (rms < _noiseGateThresholdLinear)
        {
            _sola.ProcessSilenceHop(_hopMonoOutScratch);
        }
        else
        {
            double pitchSt = Volatile.Read(ref _pitchShiftSemitones);
            long t0 = Stopwatch.GetTimestamp();
            int outLen = _pipeline.ConvertWindow(_contextWindow16k, pitchSt, _fullWindowOutScratch);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Volatile.Write(ref _lastInferenceMs, Math.Round(elapsedMs, 1));

            _sola.ProcessHop(_fullWindowOutScratch.AsSpan(0, outLen), _hopMonoOutScratch);
        }

        // Interleave mono hop -> stereo float bytes and compute PeakLevel
        var outFloats = MemoryMarshal.Cast<byte, float>(_stereoInterleavedOutBytes.AsSpan());
        float hopPeak = 0.0f;
        for (int i = 0; i < _hopSamplesOut; i++)
        {
            float s = _hopMonoOutScratch[i];
            if (!float.IsFinite(s)) s = 0.0f;
            outFloats[i * 2] = s;
            outFloats[i * 2 + 1] = s;
            float abs = MathF.Abs(s);
            if (abs > hopPeak) hopPeak = abs;
        }

        _peakLevel = Math.Max(hopPeak, _peakLevel * 0.72f);

        _monitorOutBuffer?.AddSamples(_stereoInterleavedOutBytes, 0, _stereoInterleavedOutBytes.Length);
        _discordOutBuffer?.AddSamples(_stereoInterleavedOutBytes, 0, _stereoInterleavedOutBytes.Length);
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

        try { _pipeline.Dispose(); } catch { }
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
}
