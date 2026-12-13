using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Real-time Retrieval-based Voice Conversion (RVC v1/v2) ONNX Runtime pipeline:
/// ContentVec (256/768-dim) + Swift F0 (with C# YIN fallback) + RVC Synthesizer on DirectML GPU or CPU.
/// </summary>
public sealed class RvcOnnxPipeline : IDisposable
{
    private const double CoarseF0Min = 50.0;
    private const double CoarseF0Max = 1100.0;
    private static readonly double CoarseMelMin = 1127.0 * Math.Log(1.0 + CoarseF0Min / 700.0);
    private static readonly double CoarseMelMax = 1127.0 * Math.Log(1.0 + CoarseF0Max / 700.0);

    private readonly SessionOptions _primarySessionOptions;
    private readonly SessionOptions? _cpuSwiftSessionOptions;
    private readonly InferenceSession _contentVecSession;
    private readonly InferenceSession? _swiftPitchSession;
    private readonly InferenceSession _voiceSynthSession;

    // ContentVec metadata
    private readonly string _cvAudioInputName;
    private readonly int _cvAudioInputRank;
    private readonly bool _cvAudioIsFp16;
    private readonly string? _cvPaddingMaskName;
    private readonly string _cvOutputName;

    // Swift F0 metadata
    private readonly string _swiftAudioName = "audio";
    private readonly string? _swiftFminName;
    private readonly bool _swiftFminScalar;
    private readonly string? _swiftFmaxName;
    private readonly bool _swiftFmaxScalar;
    private readonly string _swiftPitchOutName = "pitch";
    private readonly string _swiftConfOutName = "confidence";

    // RVC Synthesizer metadata
    private readonly string _rvcPhoneName;
    private readonly bool _rvcPhoneIsFp16;
    private readonly string? _rvcPhoneLengthsName;
    private readonly bool _rvcPhoneLengthsIsInt32;
    private readonly string? _rvcPitchName;
    private readonly bool _rvcPitchIsInt32;
    private readonly string? _rvcPitchfName;
    private readonly bool _rvcPitchfIsFp16;
    private readonly string? _rvcDsName;
    private readonly bool _rvcDsScalar;
    private readonly bool _rvcDsIsInt32;
    private readonly string? _rvcRndName;
    private readonly bool _rvcRndIsFp16;
    private readonly int _rvcRndChannels;
    private readonly string _rvcOutputName;

    // Pre-allocated zero-GC inference buffers (sized for max dynamic window across Method A/B/C)
    private readonly int _fixedPhoneFrames;
    private readonly float[] _cvInputF32;
    private readonly Float16[] _cvInputF16;
    private readonly bool[] _cvPaddingMask;

    private readonly float[] _swiftFminBuf = [55.0f];
    private readonly float[] _swiftFmaxBuf = [900.0f];
    private double[] _swiftRawF0 = new double[128];
    private double[] _swiftFilteredF0 = new double[128];

    private readonly float[] _cvPhoneF32;
    private readonly double[] _cvF0ContourHz;
    private readonly double[] _cachedF0Hz;
    private readonly double[] _f0ContourHz;
    private readonly float[] _phoneF32;
    private readonly Float16[] _phoneF16;
    private readonly long[] _phoneLengthsI64;
    private readonly int[] _phoneLengthsI32;
    private readonly long[] _pitchCoarseI64;
    private readonly int[] _pitchCoarseI32;
    private readonly float[] _pitchfF32;
    private readonly Float16[] _pitchfF16;
    private readonly long[] _dsI64 = [0L];
    private readonly int[] _dsI32 = [0];
    private readonly float[] _rndF32;
    private readonly Float16[] _rndF16;

    // Pre-allocated C# YIN fallback buffers (16 kHz, 55..900 Hz -> lag 17..292)
    private const int YinIntegrationLen = 256;
    private const int YinMinLag = 18;
    private const int YinMaxLag = 291;
    private readonly float[] _yinCmnd = new float[YinMaxLag + 2];

    private ulong _rngState = 0x9E3779B97F4A7C15UL;
    private bool _rndInitialized;
    private bool _featureCacheInitialized;
    private bool _disposed;

    private RvcOnnxPipeline(
        SessionOptions primarySessionOptions,
        SessionOptions? cpuSwiftSessionOptions,
        InferenceSession contentVecSession,
        InferenceSession? swiftPitchSession,
        InferenceSession voiceSynthSession,
        string executionProvider,
        string activeDeviceName,
        AiVoiceStreamingMethod initialStreamingMethod)
    {
        _primarySessionOptions = primarySessionOptions;
        _cpuSwiftSessionOptions = cpuSwiftSessionOptions;
        _contentVecSession = contentVecSession;
        _swiftPitchSession = swiftPitchSession;
        _voiceSynthSession = voiceSynthSession;

        ActiveExecutionProvider = executionProvider;
        ActiveDeviceName = activeDeviceName;

        // 1. Inspect ContentVec input/output metadata
        var cvInMeta = _contentVecSession.InputMetadata;
        _cvAudioInputName = cvInMeta.ContainsKey("source")
            ? "source"
            : cvInMeta.Keys.First();
        var cvAudioNode = cvInMeta[_cvAudioInputName];
        _cvAudioInputRank = cvAudioNode.Dimensions.Length;
        _cvAudioIsFp16 = cvAudioNode.ElementType == typeof(Float16);
        _cvPaddingMaskName = cvInMeta.Keys.FirstOrDefault(k =>
            k.Equals("padding_mask", StringComparison.OrdinalIgnoreCase));
        _cvOutputName = _contentVecSession.OutputMetadata.ContainsKey("embed")
            ? "embed"
            : _contentVecSession.OutputMetadata.Keys.First();

        // 2. Inspect Swift F0 metadata (if available)
        if (_swiftPitchSession is not null)
        {
            var swIn = _swiftPitchSession.InputMetadata;
            _swiftAudioName = swIn.ContainsKey("audio") ? "audio" : swIn.Keys.First();
            if (swIn.TryGetValue("fmin", out var fminMeta))
            {
                _swiftFminName = "fmin";
                _swiftFminScalar = fminMeta.Dimensions.Length == 0;
            }
            if (swIn.TryGetValue("fmax", out var fmaxMeta))
            {
                _swiftFmaxName = "fmax";
                _swiftFmaxScalar = fmaxMeta.Dimensions.Length == 0;
            }

            var swOut = _swiftPitchSession.OutputMetadata;
            _swiftPitchOutName = swOut.ContainsKey("pitch") ? "pitch" : swOut.Keys.First();
            _swiftConfOutName = swOut.ContainsKey("confidence")
                ? "confidence"
                : swOut.Keys.Skip(1).FirstOrDefault() ?? _swiftPitchOutName;
        }

        // 3. Inspect RVC Voice Synthesizer metadata dynamically
        var rvcIn = _voiceSynthSession.InputMetadata;
        _rvcPhoneName = ResolvePhoneInputName(rvcIn);
        var phoneMeta = rvcIn[_rvcPhoneName];
        if (phoneMeta.Dimensions.Length != 3)
        {
            throw new InvalidDataException($"RVC '{_rvcPhoneName}' input must be rank 3, got {phoneMeta.Dimensions.Length}.");
        }

        EmbeddingDim = phoneMeta.Dimensions[2];
        if (EmbeddingDim is not (256 or 768))
        {
            throw new InvalidDataException($"Unsupported RVC phone embedding dimension: {EmbeddingDim} (expected 256 or 768).");
        }
        _rvcPhoneIsFp16 = phoneMeta.ElementType == typeof(Float16);

        _fixedPhoneFrames = phoneMeta.Dimensions[1];
        IsGpuExecutionProvider = executionProvider.Equals("DirectML", StringComparison.OrdinalIgnoreCase);

        int maxCvFrames = _fixedPhoneFrames > 0 ? Math.Max(4, _fixedPhoneFrames / 2) : 40;
        int maxRvcFrames = _fixedPhoneFrames > 0 ? _fixedPhoneFrames : 96;
        int maxCvRvcFrames = Math.Max(maxCvFrames * 2, maxRvcFrames);
        int maxInputSamples16k = GetRequiredInputSamples16k(maxCvFrames);

        _rvcPhoneLengthsName = FindKeyIgnoreCase(rvcIn, "phone_lengths");
        if (_rvcPhoneLengthsName is not null)
        {
            _rvcPhoneLengthsIsInt32 = rvcIn[_rvcPhoneLengthsName].ElementType == typeof(int);
        }

        _rvcPitchName = FindKeyIgnoreCase(rvcIn, "pitch");
        if (_rvcPitchName is not null)
        {
            _rvcPitchIsInt32 = rvcIn[_rvcPitchName].ElementType == typeof(int);
        }

        _rvcPitchfName = FindKeyIgnoreCase(rvcIn, "pitchf") ?? FindKeyIgnoreCase(rvcIn, "nsf_f0");
        if (_rvcPitchfName is not null)
        {
            _rvcPitchfIsFp16 = rvcIn[_rvcPitchfName].ElementType == typeof(Float16);
        }

        _rvcDsName = FindKeyIgnoreCase(rvcIn, "ds") ?? FindKeyIgnoreCase(rvcIn, "sid");
        if (_rvcDsName is not null)
        {
            var dsMeta = rvcIn[_rvcDsName];
            _rvcDsScalar = dsMeta.Dimensions.Length == 0;
            _rvcDsIsInt32 = dsMeta.ElementType == typeof(int);
        }

        _rvcRndName = FindKeyIgnoreCase(rvcIn, "rnd");
        _rvcRndChannels = 192;
        if (_rvcRndName is not null)
        {
            var rndMeta = rvcIn[_rvcRndName];
            _rvcRndIsFp16 = rndMeta.ElementType == typeof(Float16);
            if (rndMeta.Dimensions.Length >= 2 && rndMeta.Dimensions[1] > 0)
            {
                _rvcRndChannels = rndMeta.Dimensions[1];
            }
        }

        _rvcOutputName = _voiceSynthSession.OutputMetadata.Keys.First();

        // 4. Allocate max-capacity backing buffers so switching between Method A/B/C incurs zero GC
        _cvInputF32 = new float[maxInputSamples16k];
        _cvInputF16 = _cvAudioIsFp16 ? new Float16[maxInputSamples16k] : [];
        _cvPaddingMask = _cvPaddingMaskName is not null ? new bool[maxInputSamples16k] : [];

        _cvPhoneF32 = new float[maxCvRvcFrames * EmbeddingDim];
        _cvF0ContourHz = new double[maxCvRvcFrames];
        _cachedF0Hz = new double[maxRvcFrames];
        _f0ContourHz = new double[maxRvcFrames];
        _phoneF32 = new float[maxRvcFrames * EmbeddingDim];
        _phoneF16 = _rvcPhoneIsFp16 ? new Float16[maxRvcFrames * EmbeddingDim] : [];
        _phoneLengthsI64 = [maxRvcFrames];
        _phoneLengthsI32 = [maxRvcFrames];
        _pitchCoarseI64 = new long[maxRvcFrames];
        _pitchCoarseI32 = new int[maxRvcFrames];
        _pitchfF32 = new float[maxRvcFrames];
        _pitchfF16 = _rvcPitchfIsFp16 ? new Float16[maxRvcFrames] : [];
        _rndF32 = _rvcRndName is not null ? new float[_rvcRndChannels * maxRvcFrames] : [];
        _rndF16 = _rvcRndName is not null && _rvcRndIsFp16 ? new Float16[_rvcRndChannels * maxRvcFrames] : [];

        // 5. Configure streaming method and run dry warmup inference to pre-compile shaders & detect OutputSampleRateHz
        ConfigureStreamingMethod(initialStreamingMethod, runWarmup: false);

        int outLen = RunWarmupPass();
        OutputWindowSamples = outLen;
        OutputSampleRateHz = Math.Clamp((int)Math.Round(outLen / (double)RvcFrames) * 100, 16000, 96000);
    }

    public string ActiveExecutionProvider { get; }
    public string ActiveDeviceName { get; }
    public bool IsGpuExecutionProvider { get; }
    public bool IsFixedShapeModel => _fixedPhoneFrames > 0;
    public int EmbeddingDim { get; }
    public int ContentVecFrames { get; private set; }
    public int RvcFrames { get; private set; }
    public int InputWindowSamples16k { get; private set; }
    public int OutputWindowSamples { get; private set; }
    public int OutputSampleRateHz { get; }
    public double WarmupElapsedMs { get; private set; }
    public AiVoiceStreamingMethod StreamingMethod { get; private set; }
    public bool UseFeatureCache { get; private set; }
    public bool UseContinuityF0Tracker { get; private set; }

    public void ConfigureStreamingMethod(AiVoiceStreamingMethod streamingMethod, bool runWarmup = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool shapeChanged = false;
        int prevCvFrames = ContentVecFrames;
        int prevRvcFrames = RvcFrames;

        StreamingMethod = streamingMethod;
        if (_fixedPhoneFrames > 0)
        {
            ContentVecFrames = Math.Max(4, _fixedPhoneFrames / 2);
            RvcFrames = _fixedPhoneFrames;
            UseFeatureCache = false;
            UseContinuityF0Tracker = streamingMethod == AiVoiceStreamingMethod.MethodB_LookaheadContextHd;
        }
        else
        {
            switch (streamingMethod)
            {
                case AiVoiceStreamingMethod.MethodB_LookaheadContextHd:
                    ContentVecFrames = 32;
                    RvcFrames = 96;
                    UseFeatureCache = true;
                    UseContinuityF0Tracker = true;
                    break;

                case AiVoiceStreamingMethod.MethodC_HybridConsonantExpander:
                    ContentVecFrames = IsGpuExecutionProvider ? 40 : 24;
                    RvcFrames = ContentVecFrames * 2;
                    UseFeatureCache = false;
                    UseContinuityF0Tracker = false;
                    break;

                default: // AiVoiceStreamingMethod.MethodA_LowLatencySola
                    ContentVecFrames = IsGpuExecutionProvider ? 32 : 20;
                    RvcFrames = ContentVecFrames * 2;
                    UseFeatureCache = false;
                    UseContinuityF0Tracker = false;
                    break;
            }
        }

        shapeChanged = prevCvFrames != ContentVecFrames || prevRvcFrames != RvcFrames;
        InputWindowSamples16k = GetRequiredInputSamples16k(ContentVecFrames);
        _phoneLengthsI64[0] = RvcFrames;
        _phoneLengthsI32[0] = RvcFrames;

        if (OutputSampleRateHz > 0)
        {
            int samplesPerRvcFrame = Math.Max(160, OutputSampleRateHz / 100);
            OutputWindowSamples = RvcFrames * samplesPerRvcFrame;
        }

        ResetStreamingState();

        if (runWarmup && shapeChanged)
        {
            int outLen = RunWarmupPass();
            if (outLen > 0)
            {
                OutputWindowSamples = outLen;
            }
        }
    }

    public void ResetStreamingState()
    {
        _rndInitialized = false;
        _featureCacheInitialized = false;
        Array.Clear(_cachedF0Hz);
        Array.Clear(_f0ContourHz);
        Array.Clear(_cvF0ContourHz);
    }

    public double GetF0ContourFrameHz(int rvcFrameIndex)
    {
        if ((uint)rvcFrameIndex >= (uint)RvcFrames)
        {
            return 0.0;
        }
        return _f0ContourHz[rvcFrameIndex];
    }

    private int RunWarmupPass()
    {
        var warmupInput = new float[InputWindowSamples16k];
        for (int i = 0; i < warmupInput.Length; i++)
        {
            warmupInput[i] = 0.02f * MathF.Sin(2.0f * MathF.PI * 180.0f * i / 16000.0f);
        }

        var warmupOutScratch = new float[RvcFrames * 960]; // generous max up to 96 kHz
        long t0 = Stopwatch.GetTimestamp();
        int outLen = ConvertWindow(warmupInput, 0.0, warmupOutScratch);
        WarmupElapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        ResetStreamingState();
        return outLen;
    }

    public static RvcOnnxPipeline Load(
        string contentVecModelPath,
        string voiceModelPath,
        string? swiftPitchModelPath = null,
        AiComputeBackend computePreference = AiComputeBackend.AutoGpu,
        AiVoiceStreamingMethod streamingMethod = AiVoiceStreamingMethod.MethodA_LowLatencySola)
    {
        if (!File.Exists(contentVecModelPath))
        {
            throw new FileNotFoundException("ContentVec ONNX base model not found.", contentVecModelPath);
        }
        if (!File.Exists(voiceModelPath))
        {
            throw new FileNotFoundException("RVC voice ONNX model not found.", voiceModelPath);
        }

        SessionOptions? swiftOpts = null;
        InferenceSession? swiftSession = null;
        if (!string.IsNullOrWhiteSpace(swiftPitchModelPath) && File.Exists(swiftPitchModelPath))
        {
            try
            {
                swiftOpts = DxgiAdapterHelper.CreateLightweightCpuSessionOptions();
                swiftSession = new InferenceSession(swiftPitchModelPath, swiftOpts);
            }
            catch (Exception ex)
            {
                swiftSession?.Dispose();
                swiftOpts?.Dispose();
                swiftSession = null;
                swiftOpts = null;
                LiveTerminalBus.Warn($"Swift F0 ONNX predictor fallback to C# YIN: {ex.Message}");
            }
        }

        var primaryOpts = DxgiAdapterHelper.CreateSessionOptions(
            computePreference,
            out string providerLabel,
            out string deviceName);

        try
        {
            var cvSession = new InferenceSession(contentVecModelPath, primaryOpts);
            try
            {
                var voiceSession = new InferenceSession(voiceModelPath, primaryOpts);
                try
                {
                    return new RvcOnnxPipeline(
                        primaryOpts,
                        swiftOpts,
                        cvSession,
                        swiftSession,
                        voiceSession,
                        providerLabel,
                        deviceName,
                        streamingMethod);
                }
                catch
                {
                    voiceSession.Dispose();
                    throw;
                }
            }
            catch
            {
                cvSession.Dispose();
                throw;
            }
        }
        catch (Exception dmlEx) when (providerLabel.Equals("DirectML", StringComparison.OrdinalIgnoreCase))
        {
            primaryOpts.Dispose();
            LiveTerminalBus.Warn($"DirectML shader compilation fell back to CPU ONNX: {dmlEx.Message}");

            var cpuOpts = DxgiAdapterHelper.CreateSessionOptions(
                AiComputeBackend.CpuOnly,
                out string cpuLabel,
                out string cpuDevice);

            InferenceSession? cvCpu = null;
            InferenceSession? voiceCpu = null;
            try
            {
                cvCpu = new InferenceSession(contentVecModelPath, cpuOpts);
                voiceCpu = new InferenceSession(voiceModelPath, cpuOpts);
                return new RvcOnnxPipeline(
                    cpuOpts,
                    swiftOpts,
                    cvCpu,
                    swiftSession,
                    voiceCpu,
                    cpuLabel,
                    cpuDevice,
                    streamingMethod);
            }
            catch
            {
                voiceCpu?.Dispose();
                cvCpu?.Dispose();
                cpuOpts.Dispose();
                swiftSession?.Dispose();
                swiftOpts?.Dispose();
                throw;
            }
        }
        catch
        {
            primaryOpts.Dispose();
            swiftSession?.Dispose();
            swiftOpts?.Dispose();
            throw;
        }
    }

    public static AiVoiceModelValidationResult ValidateVoiceModelFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AiVoiceModelValidationResult(false, 0, -1, "ONNX file does not exist.");
        }

        try
        {
            using var inspectOpts = new SessionOptions
            {
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL
            };

            using var session = new InferenceSession(filePath, inspectOpts);
            if (session.OutputMetadata.Count == 0)
            {
                return new AiVoiceModelValidationResult(false, 0, -1, "ONNX graph has no audio output node.");
            }

            string? phoneKey = TryResolvePhoneInputName(session.InputMetadata);
            if (phoneKey is null)
            {
                return new AiVoiceModelValidationResult(
                    false,
                    0,
                    -1,
                    "Model is missing required RVC 'phone' embedding input (expected 256-dim or 768-dim).");
            }

            var dims = session.InputMetadata[phoneKey].Dimensions;
            if (dims.Length != 3 || dims[2] is not (256 or 768))
            {
                int foundDim = dims.Length >= 3 ? dims[2] : -1;
                return new AiVoiceModelValidationResult(
                    false,
                    0,
                    -1,
                    $"Invalid 'phone' input shape: expected [1, frames, 256|768], got embedding dim {foundDim}.");
            }

            int embedDim = dims[2];
            int fixedFrames = dims[1];
            return new AiVoiceModelValidationResult(
                true,
                embedDim,
                fixedFrames,
                $"Valid RVC {(embedDim == 768 ? "v2 (768-dim)" : "v1 (256-dim)")} ONNX model.");
        }
        catch (Exception ex)
        {
            return new AiVoiceModelValidationResult(false, 0, -1, $"Invalid ONNX RVC voice file: {ex.Message}");
        }
    }

    public static int GetRequiredInputSamples16k(int cvFrames) => cvFrames * 320 + 80;

    /// <summary>
    /// Simulates Fairseq HuBERT / ContentVec's exact 7-stage Conv1d feature extractor stride stack
    /// (k=10/s=5, k=3/s=2 x4, k=2/s=2 x2) to compute exact output frame count for N 16 kHz samples.
    /// </summary>
    public static int ComputeExpectedContentVecFrames(int inputSamples16k)
    {
        if (inputSamples16k < 400) return 0;
        int n = (inputSamples16k - 10) / 5 + 1;
        for (int i = 0; i < 4; i++)
        {
            n = (n - 3) / 2 + 1;
        }
        for (int i = 0; i < 2; i++)
        {
            n = (n - 2) / 2 + 1;
        }
        return Math.Max(0, n);
    }

    public static double ShiftPitchHz(double f0Hz, double pitchShiftSemitones)
    {
        if (f0Hz <= 0.0 || !double.IsFinite(f0Hz)) return 0.0;
        return f0Hz * Math.Pow(2.0, pitchShiftSemitones / 12.0);
    }

    public static long QuantizeCoarseMelPitch(double f0ShiftedHz)
    {
        if (f0ShiftedHz <= 1.0 || !double.IsFinite(f0ShiftedHz))
        {
            return 0L;
        }

        double f0Mel = 1127.0 * Math.Log(1.0 + f0ShiftedHz / 700.0);
        long coarse = (long)Math.Round((f0Mel - CoarseMelMin) * 254.0 / (CoarseMelMax - CoarseMelMin) + 1.0);
        return Math.Clamp(coarse, 1L, 255L);
    }

    public int ConvertWindow(ReadOnlySpan<float> pcm16k, double pitchShiftSemitones, Span<float> outputBuffer) =>
        ConvertWindow(pcm16k, pitchShiftSemitones, outputBuffer, hopRvcFrames: 0, tailTrimRvcFrames: 0);

    public int ConvertWindow(
        ReadOnlySpan<float> pcm16k,
        double pitchShiftSemitones,
        Span<float> outputBuffer,
        int hopRvcFrames,
        int tailTrimRvcFrames = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (pcm16k.Length != InputWindowSamples16k)
        {
            throw new ArgumentException(
                $"Expected {InputWindowSamples16k} 16 kHz input samples, received {pcm16k.Length}.",
                nameof(pcm16k));
        }

        for (int i = 0; i < InputWindowSamples16k; i++)
        {
            float s = pcm16k[i];
            _cvInputF32[i] = float.IsFinite(s) ? Math.Clamp(s, -1.0f, 1.0f) : 0.0f;
        }

        int cvRvcFrames = IsFixedShapeModel ? RvcFrames : ContentVecFrames * 2;
        float[] targetPhoneBuf = UseFeatureCache ? _cvPhoneF32 : _phoneF32;

        // 1 & 2. Run F0 extraction (CPU) concurrently with ContentVec (DirectML GPU / CPU)
        var f0Task = Task.Run(() =>
        {
            if (_swiftPitchSession is not null)
            {
                ExtractSwiftF0Contour(cvRvcFrames);
            }
            else
            {
                ExtractYinFallbackF0Contour(cvRvcFrames);
            }
        });

        Exception? cvException = null;
        try
        {
            ExtractAndUpsampleContentVecEmbeddings(cvRvcFrames, targetPhoneBuf);
        }
        catch (Exception ex)
        {
            cvException = ex;
        }

        f0Task.GetAwaiter().GetResult();
        if (cvException is not null)
        {
            ExceptionDispatchInfo.Capture(cvException).Throw();
        }

        if (UseFeatureCache)
        {
            UpdateFeatureAndF0Cache(cvRvcFrames, hopRvcFrames, tailTrimRvcFrames);
        }
        else
        {
            Array.Copy(_cvF0ContourHz, 0, _f0ContourHz, 0, RvcFrames);
            if (UseContinuityF0Tracker)
            {
                ApplyContinuityLockedF0Tracker(_f0ContourHz, RvcFrames);
            }

            if (_rvcPhoneIsFp16)
            {
                int phoneLen = RvcFrames * EmbeddingDim;
                for (int i = 0; i < phoneLen; i++)
                {
                    _phoneF16[i] = FloatToFp16(_phoneF32[i]);
                }
            }
        }

        // 3. Shift pitch and populate pitchf + quantized coarse mel pitch
        double pitchMultiplier = Math.Pow(2.0, Math.Clamp(pitchShiftSemitones, -24.0, 24.0) / 12.0);
        for (int r = 0; r < RvcFrames; r++)
        {
            double rawF0 = _f0ContourHz[r];
            double shifted = rawF0 > 0.0 ? rawF0 * pitchMultiplier : 0.0;
            float shiftedF32 = (float)shifted;

            _pitchfF32[r] = shiftedF32;
            if (_rvcPitchfIsFp16)
            {
                _pitchfF16[r] = FloatToFp16(shiftedF32);
            }

            long coarse = QuantizeCoarseMelPitch(shifted);
            _pitchCoarseI64[r] = coarse;
            _pitchCoarseI32[r] = (int)coarse;
        }

        // 4. Populate coherent sliding Gaussian noise tensor rnd [1, NoiseChannels, RvcFrames] * 0.66666f
        if (_rvcRndName is not null)
        {
            UpdateSlidingGaussianNoise(hopRvcFrames);
        }

        // 5. Execute RVC Synthesizer using exact active Memory<T> slices
        var rvcInputs = new List<NamedOnnxValue>(6);

        int[] phoneDims = [1, RvcFrames, EmbeddingDim];
        int activePhoneLen = RvcFrames * EmbeddingDim;
        rvcInputs.Add(_rvcPhoneIsFp16
            ? NamedOnnxValue.CreateFromTensor(_rvcPhoneName, new DenseTensor<Float16>(_phoneF16.AsMemory(0, activePhoneLen), phoneDims))
            : NamedOnnxValue.CreateFromTensor(_rvcPhoneName, new DenseTensor<float>(_phoneF32.AsMemory(0, activePhoneLen), phoneDims)));

        if (_rvcPhoneLengthsName is not null)
        {
            int[] lenDims = [1];
            rvcInputs.Add(_rvcPhoneLengthsIsInt32
                ? NamedOnnxValue.CreateFromTensor(_rvcPhoneLengthsName, new DenseTensor<int>(_phoneLengthsI32, lenDims))
                : NamedOnnxValue.CreateFromTensor(_rvcPhoneLengthsName, new DenseTensor<long>(_phoneLengthsI64, lenDims)));
        }

        if (_rvcPitchName is not null)
        {
            int[] pitchDims = [1, RvcFrames];
            rvcInputs.Add(_rvcPitchIsInt32
                ? NamedOnnxValue.CreateFromTensor(_rvcPitchName, new DenseTensor<int>(_pitchCoarseI32.AsMemory(0, RvcFrames), pitchDims))
                : NamedOnnxValue.CreateFromTensor(_rvcPitchName, new DenseTensor<long>(_pitchCoarseI64.AsMemory(0, RvcFrames), pitchDims)));
        }

        if (_rvcPitchfName is not null)
        {
            int[] pitchfDims = [1, RvcFrames];
            rvcInputs.Add(_rvcPitchfIsFp16
                ? NamedOnnxValue.CreateFromTensor(_rvcPitchfName, new DenseTensor<Float16>(_pitchfF16.AsMemory(0, RvcFrames), pitchfDims))
                : NamedOnnxValue.CreateFromTensor(_rvcPitchfName, new DenseTensor<float>(_pitchfF32.AsMemory(0, RvcFrames), pitchfDims)));
        }

        if (_rvcDsName is not null)
        {
            ReadOnlySpan<int> dsDims = _rvcDsScalar ? ReadOnlySpan<int>.Empty : [1];
            rvcInputs.Add(_rvcDsIsInt32
                ? NamedOnnxValue.CreateFromTensor(_rvcDsName, new DenseTensor<int>(_dsI32, dsDims))
                : NamedOnnxValue.CreateFromTensor(_rvcDsName, new DenseTensor<long>(_dsI64, dsDims)));
        }

        if (_rvcRndName is not null)
        {
            int[] rndDims = [1, _rvcRndChannels, RvcFrames];
            int activeRndLen = _rvcRndChannels * RvcFrames;
            rvcInputs.Add(_rvcRndIsFp16
                ? NamedOnnxValue.CreateFromTensor(_rvcRndName, new DenseTensor<Float16>(_rndF16.AsMemory(0, activeRndLen), rndDims))
                : NamedOnnxValue.CreateFromTensor(_rvcRndName, new DenseTensor<float>(_rndF32.AsMemory(0, activeRndLen), rndDims)));
        }

        using var results = _voiceSynthSession.Run(rvcInputs);
        var outNode = results.FirstOrDefault(r => r.Name.Equals(_rvcOutputName, StringComparison.Ordinal))
                      ?? results.First();

        int written = CopyAndSanitizeAudioOutput(outNode, outputBuffer);
        return written;
    }

    private void UpdateFeatureAndF0Cache(int cvRvcFrames, int hopRvcFrames, int tailTrimRvcFrames)
    {
        int dim = EmbeddingDim;
        int synthFrames = RvcFrames;
        int copyFrames = Math.Min(cvRvcFrames, synthFrames);

        if (!_featureCacheInitialized)
        {
            int padFrames = synthFrames - copyFrames;
            for (int r = 0; r < padFrames; r++)
            {
                Array.Copy(_cvPhoneF32, 0, _phoneF32, r * dim, dim);
                _cachedF0Hz[r] = _cvF0ContourHz[0];
            }

            Array.Copy(_cvPhoneF32, (cvRvcFrames - copyFrames) * dim, _phoneF32, padFrames * dim, copyFrames * dim);
            Array.Copy(_cvF0ContourHz, cvRvcFrames - copyFrames, _cachedF0Hz, padFrames, copyFrames);
            _featureCacheInitialized = true;
        }
        else
        {
            int shift = hopRvcFrames > 0 ? Math.Clamp(hopRvcFrames, 1, synthFrames - 1) : Math.Min(10, synthFrames - 1);
            int keepFrames = synthFrames - shift;

            Array.Copy(_phoneF32, shift * dim, _phoneF32, 0, keepFrames * dim);
            Array.Copy(_cachedF0Hz, shift, _cachedF0Hz, 0, keepFrames);

            int writeFrames = hopRvcFrames > 0
                ? Math.Clamp(shift + Math.Max(0, tailTrimRvcFrames), shift, copyFrames)
                : copyFrames;

            Array.Copy(
                _cvPhoneF32,
                (cvRvcFrames - writeFrames) * dim,
                _phoneF32,
                (synthFrames - writeFrames) * dim,
                writeFrames * dim);

            Array.Copy(
                _cvF0ContourHz,
                cvRvcFrames - writeFrames,
                _cachedF0Hz,
                synthFrames - writeFrames,
                writeFrames);
        }

        if (UseContinuityF0Tracker)
        {
            ApplyContinuityLockedF0Tracker(_cachedF0Hz, synthFrames);
        }

        Array.Copy(_cachedF0Hz, 0, _f0ContourHz, 0, synthFrames);

        if (_rvcPhoneIsFp16)
        {
            int total = synthFrames * dim;
            for (int i = 0; i < total; i++)
            {
                _phoneF16[i] = FloatToFp16(_phoneF32[i]);
            }
        }
    }

    /// <summary>
    /// Continuity-Locked F0 Gap-Bridging Tracker:
    /// 1) Rejects isolated &gt;7-semitone single-frame octave spikes.
    /// 2) Bridges up to 3 unvoiced frames (30 ms) of F0 confidence dips inside voiced phrases via linear interpolation.
    /// </summary>
    public static void ApplyContinuityLockedF0Tracker(double[] f0ContourHz, int count)
    {
        if (count < 3) return;

        // Pass 1: Reject isolated >7-semitone single-frame octave spikes
        RejectIsolatedOctaveSpikes(f0ContourHz, count);

        // Pass 2: Bridge up to 3 unvoiced frames (30 ms) between compatible voiced segments
        int i = 0;
        while (i < count)
        {
            if (f0ContourHz[i] <= 0.0)
            {
                i++;
                continue;
            }

            int nextIdx = i + 1;
            while (nextIdx < count && f0ContourHz[nextIdx] <= 0.0)
            {
                nextIdx++;
            }

            int gapLen = nextIdx - i - 1;
            if (nextIdx < count && gapLen is >= 1 and <= 3)
            {
                double fStart = f0ContourHz[i];
                double fEnd = f0ContourHz[nextIdx];
                double intervalSt = Math.Abs(12.0 * Math.Log2(fEnd / fStart));
                if (intervalSt <= 9.0)
                {
                    for (int k = 1; k <= gapLen; k++)
                    {
                        double frac = k / (double)(gapLen + 1);
                        f0ContourHz[i + k] = fStart + (fEnd - fStart) * frac;
                    }
                }
            }

            i = nextIdx;
        }

        // Pass 3: Clean up any newly adjacent single-frame octave artifact after gap bridging
        RejectIsolatedOctaveSpikes(f0ContourHz, count);
    }

    private static void RejectIsolatedOctaveSpikes(double[] f0, int count)
    {
        for (int i = 1; i < count - 1; i++)
        {
            double curr = f0[i];
            double prev = f0[i - 1];
            double next = f0[i + 1];
            if (curr <= 0.0 || prev <= 0.0 || next <= 0.0)
            {
                continue;
            }

            double deltaPrevSt = Math.Abs(12.0 * Math.Log2(curr / prev));
            double deltaNextSt = Math.Abs(12.0 * Math.Log2(curr / next));
            if (deltaPrevSt > 7.0 && deltaNextSt > 7.0)
            {
                double neighborSt = Math.Abs(12.0 * Math.Log2(next / prev));
                f0[i] = neighborSt <= 7.0 ? 0.5 * (prev + next) : Median3(prev, curr, next);
            }
        }
    }

    private void ExtractAndUpsampleContentVecEmbeddings(int targetRvcFrames, float[] targetPhoneBuf)
    {
        var cvInputs = new List<NamedOnnxValue>(2);
        int[] audioShape = _cvAudioInputRank == 2
            ? [1, InputWindowSamples16k]
            : [1, 1, InputWindowSamples16k];

        if (_cvAudioIsFp16)
        {
            for (int i = 0; i < InputWindowSamples16k; i++)
            {
                _cvInputF16[i] = FloatToFp16(_cvInputF32[i]);
            }
            cvInputs.Add(NamedOnnxValue.CreateFromTensor(
                _cvAudioInputName,
                new DenseTensor<Float16>(_cvInputF16.AsMemory(0, InputWindowSamples16k), audioShape)));
        }
        else
        {
            cvInputs.Add(NamedOnnxValue.CreateFromTensor(
                _cvAudioInputName,
                new DenseTensor<float>(_cvInputF32.AsMemory(0, InputWindowSamples16k), audioShape)));
        }

        if (_cvPaddingMaskName is not null)
        {
            cvInputs.Add(NamedOnnxValue.CreateFromTensor(
                _cvPaddingMaskName,
                new DenseTensor<bool>(_cvPaddingMask.AsMemory(0, InputWindowSamples16k), [1, InputWindowSamples16k])));
        }

        using var cvResults = _contentVecSession.Run(cvInputs);
        var embedNode = cvResults.FirstOrDefault(r => r.Name.Equals(_cvOutputName, StringComparison.Ordinal))
                        ?? cvResults.First();

        int dim = EmbeddingDim;
        if (embedNode.Value is DenseTensor<float> dtFloat)
        {
            var srcSpan = dtFloat.Buffer.Span;
            int actualCvFrames = Math.Max(1, srcSpan.Length / dim);
            for (int r = 0; r < targetRvcFrames; r++)
            {
                int srcFrame = Math.Min(r / 2, actualCvFrames - 1);
                var frameSlice = srcSpan.Slice(srcFrame * dim, dim);
                int dstBase = r * dim;
                frameSlice.CopyTo(targetPhoneBuf.AsSpan(dstBase, dim));
            }
        }
        else if (embedNode.Value is DenseTensor<Float16> dtFp16)
        {
            var srcSpan = dtFp16.Buffer.Span;
            int actualCvFrames = Math.Max(1, srcSpan.Length / dim);
            for (int r = 0; r < targetRvcFrames; r++)
            {
                int srcFrame = Math.Min(r / 2, actualCvFrames - 1);
                int srcBase = srcFrame * dim;
                int dstBase = r * dim;
                for (int d = 0; d < dim; d++)
                {
                    targetPhoneBuf[dstBase + d] = Fp16ToFloat(srcSpan[srcBase + d]);
                }
            }
        }
        else
        {
            var flat = embedNode.AsEnumerable<float>().ToArray();
            int actualCvFrames = Math.Max(1, flat.Length / dim);
            for (int r = 0; r < targetRvcFrames; r++)
            {
                int srcFrame = Math.Min(r / 2, actualCvFrames - 1);
                Array.Copy(flat, srcFrame * dim, targetPhoneBuf, r * dim, dim);
            }
        }

        int totalLen = targetRvcFrames * dim;
        for (int i = 0; i < totalLen; i++)
        {
            if (!float.IsFinite(targetPhoneBuf[i])) targetPhoneBuf[i] = 0.0f;
        }
    }

    private void ExtractSwiftF0Contour(int targetRvcFrames)
    {
        var swInputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor(
                _swiftAudioName,
                new DenseTensor<float>(_cvInputF32.AsMemory(0, InputWindowSamples16k), [1, InputWindowSamples16k]))
        };

        if (_swiftFminName is not null)
        {
            ReadOnlySpan<int> dims = _swiftFminScalar ? ReadOnlySpan<int>.Empty : [1];
            swInputs.Add(NamedOnnxValue.CreateFromTensor(_swiftFminName, new DenseTensor<float>(_swiftFminBuf, dims)));
        }

        if (_swiftFmaxName is not null)
        {
            ReadOnlySpan<int> dims = _swiftFmaxScalar ? ReadOnlySpan<int>.Empty : [1];
            swInputs.Add(NamedOnnxValue.CreateFromTensor(_swiftFmaxName, new DenseTensor<float>(_swiftFmaxBuf, dims)));
        }

        using var swResults = _swiftPitchSession!.Run(swInputs);
        var pitchNode = swResults.FirstOrDefault(r => r.Name.Equals(_swiftPitchOutName, StringComparison.Ordinal))
                        ?? swResults.First();
        var confNode = swResults.FirstOrDefault(r => r.Name.Equals(_swiftConfOutName, StringComparison.Ordinal));

        int swiftFrames;
        if (pitchNode.Value is DenseTensor<double> pitchD)
        {
            var pSpan = pitchD.Buffer.Span;
            swiftFrames = pSpan.Length;
            EnsureSwiftScratchCapacity(swiftFrames);
            for (int i = 0; i < swiftFrames; i++)
            {
                _swiftRawF0[i] = pSpan[i];
            }
        }
        else if (pitchNode.Value is DenseTensor<float> pitchF)
        {
            var pSpan = pitchF.Buffer.Span;
            swiftFrames = pSpan.Length;
            EnsureSwiftScratchCapacity(swiftFrames);
            for (int i = 0; i < swiftFrames; i++)
            {
                _swiftRawF0[i] = pSpan[i];
            }
        }
        else
        {
            var arr = pitchNode.AsEnumerable<double>().ToArray();
            swiftFrames = arr.Length;
            EnsureSwiftScratchCapacity(swiftFrames);
            Array.Copy(arr, _swiftRawF0, swiftFrames);
        }

        if (swiftFrames <= 0)
        {
            Array.Clear(_cvF0ContourHz, 0, targetRvcFrames);
            return;
        }

        if (confNode?.Value is DenseTensor<float> confF)
        {
            var cSpan = confF.Buffer.Span;
            int n = Math.Min(swiftFrames, cSpan.Length);
            for (int i = 0; i < n; i++)
            {
                double p = _swiftRawF0[i];
                float c = cSpan[i];
                _swiftRawF0[i] = (c >= 0.18f && double.IsFinite(p) && p is >= 45.0 and <= 1100.0) ? p : 0.0;
            }
        }
        else if (confNode?.Value is DenseTensor<double> confD)
        {
            var cSpan = confD.Buffer.Span;
            int n = Math.Min(swiftFrames, cSpan.Length);
            for (int i = 0; i < n; i++)
            {
                double p = _swiftRawF0[i];
                double c = cSpan[i];
                _swiftRawF0[i] = (c >= 0.18 && double.IsFinite(p) && p is >= 45.0 and <= 1100.0) ? p : 0.0;
            }
        }
        else
        {
            for (int i = 0; i < swiftFrames; i++)
            {
                double p = _swiftRawF0[i];
                _swiftRawF0[i] = (double.IsFinite(p) && p is >= 45.0 and <= 1100.0) ? p : 0.0;
            }
        }

        // 3-point median filter across voiced neighbors
        for (int i = 0; i < swiftFrames; i++)
        {
            double curr = _swiftRawF0[i];
            if (curr <= 0.0 || i == 0 || i == swiftFrames - 1)
            {
                _swiftFilteredF0[i] = curr;
                continue;
            }

            double prev = _swiftRawF0[i - 1];
            double next = _swiftRawF0[i + 1];
            _swiftFilteredF0[i] = (prev > 0.0 && next > 0.0) ? Median3(prev, curr, next) : curr;
        }

        // Voiced-aware linear interpolation onto [0 .. targetRvcFrames - 1]
        if (swiftFrames == 1)
        {
            Array.Fill(_cvF0ContourHz, _swiftFilteredF0[0], 0, targetRvcFrames);
            return;
        }

        double maxSrcIdx = swiftFrames - 1.0;
        double denom = Math.Max(1, targetRvcFrames - 1);
        for (int r = 0; r < targetRvcFrames; r++)
        {
            double pos = r * maxSrcIdx / denom;
            int i0 = Math.Clamp((int)Math.Floor(pos), 0, swiftFrames - 1);
            int i1 = Math.Min(i0 + 1, swiftFrames - 1);
            double frac = pos - i0;

            double v0 = _swiftFilteredF0[i0];
            double v1 = _swiftFilteredF0[i1];

            if (v0 > 0.0 && v1 > 0.0)
            {
                _cvF0ContourHz[r] = v0 + (v1 - v0) * frac;
            }
            else if (v0 > 0.0)
            {
                _cvF0ContourHz[r] = frac < 0.5 ? v0 : 0.0;
            }
            else if (v1 > 0.0)
            {
                _cvF0ContourHz[r] = frac >= 0.5 ? v1 : 0.0;
            }
            else
            {
                _cvF0ContourHz[r] = 0.0;
            }
        }
    }

    private void ExtractYinFallbackF0Contour(int targetRvcFrames)
    {
        EnsureSwiftScratchCapacity(targetRvcFrames);

        for (int r = 0; r < targetRvcFrames; r++)
        {
            int center = Math.Clamp(r * 160 + 40, 0, InputWindowSamples16k - 1);
            int start = Math.Clamp(center - YinIntegrationLen / 2, 0, Math.Max(0, InputWindowSamples16k - (YinIntegrationLen + YinMaxLag + 2)));
            _swiftRawF0[r] = EstimateSingleFrameYin16k(_cvInputF32.AsSpan(start, InputWindowSamples16k - start));
        }

        for (int r = 0; r < targetRvcFrames; r++)
        {
            double curr = _swiftRawF0[r];
            if (curr <= 0.0 || r == 0 || r == targetRvcFrames - 1)
            {
                _cvF0ContourHz[r] = curr;
            }
            else
            {
                double prev = _swiftRawF0[r - 1];
                double next = _swiftRawF0[r + 1];
                _cvF0ContourHz[r] = (prev > 0.0 && next > 0.0) ? Median3(prev, curr, next) : curr;
            }
        }
    }

    private double EstimateSingleFrameYin16k(ReadOnlySpan<float> win)
    {
        if (win.Length < YinIntegrationLen + YinMaxLag + 1)
        {
            return 0.0;
        }

        float energy = 0.0f;
        for (int i = 0; i < YinIntegrationLen; i++)
        {
            energy += win[i] * win[i];
        }
        if (MathF.Sqrt(energy / YinIntegrationLen) < 0.004f)
        {
            return 0.0;
        }

        _yinCmnd[0] = 1.0f;
        float runningSum = 0.0f;
        for (int tau = 1; tau <= YinMaxLag; tau++)
        {
            float sum = 0.0f;
            for (int j = 0; j < YinIntegrationLen; j++)
            {
                float d = win[j] - win[j + tau];
                sum += d * d;
            }
            runningSum += sum;
            _yinCmnd[tau] = runningSum > 1e-9f ? (sum * tau) / runningSum : 1.0f;
        }

        int bestTau = -1;
        for (int tau = YinMinLag; tau < YinMaxLag; tau++)
        {
            if (_yinCmnd[tau] < 0.20f)
            {
                while (tau + 1 < YinMaxLag && _yinCmnd[tau + 1] < _yinCmnd[tau])
                {
                    tau++;
                }
                bestTau = tau;
                break;
            }
        }

        if (bestTau < 0)
        {
            return 0.0;
        }

        double exactTau = bestTau;
        if (bestTau > 1 && bestTau < YinMaxLag)
        {
            float y0 = _yinCmnd[bestTau - 1];
            float y1 = _yinCmnd[bestTau];
            float y2 = _yinCmnd[bestTau + 1];
            float denom = 2.0f * (2.0f * y1 - y2 - y0);
            if (MathF.Abs(denom) > 1e-6f)
            {
                exactTau = bestTau + Math.Clamp((y2 - y0) / denom, -0.5f, 0.5f);
            }
        }

        double f0 = 16000.0 / exactTau;
        return f0 is >= 50.0 and <= 900.0 ? f0 : 0.0;
    }

    private void UpdateSlidingGaussianNoise(int hopRvcFrames)
    {
        int activeFrames = RvcFrames;
        if (!_rndInitialized || hopRvcFrames <= 0 || hopRvcFrames >= activeFrames)
        {
            FillGaussianRange(0, _rvcRndChannels * activeFrames);
            _rndInitialized = true;
            return;
        }

        int keep = activeFrames - hopRvcFrames;
        for (int c = 0; c < _rvcRndChannels; c++)
        {
            int rowBase = c * activeFrames;
            Array.Copy(_rndF32, rowBase + hopRvcFrames, _rndF32, rowBase, keep);
            if (_rvcRndIsFp16)
            {
                Array.Copy(_rndF16, rowBase + hopRvcFrames, _rndF16, rowBase, keep);
            }
            FillGaussianRange(rowBase + keep, hopRvcFrames);
        }
    }

    private void FillGaussianRange(int startIndex, int count)
    {
        int end = startIndex + count;
        int i = startIndex;
        while (i < end)
        {
            float u1 = Math.Max(NextUniform01(), 1e-7f);
            float u2 = NextUniform01();
            float mag = MathF.Sqrt(-2.0f * MathF.Log(u1)) * 0.66666f;
            float theta = 2.0f * MathF.PI * u2;

            float g0 = mag * MathF.Cos(theta);
            _rndF32[i] = g0;
            if (_rvcRndIsFp16) _rndF16[i] = FloatToFp16(g0);
            i++;

            if (i < end)
            {
                float g1 = mag * MathF.Sin(theta);
                _rndF32[i] = g1;
                if (_rvcRndIsFp16) _rndF16[i] = FloatToFp16(g1);
                i++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float NextUniform01()
    {
        ulong x = _rngState;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _rngState = x;
        ulong z = x * 2685821657736338717UL;
        return (z >> 40) * (1.0f / 16777216.0f);
    }

    private static int CopyAndSanitizeAudioOutput(DisposableNamedOnnxValue outNode, Span<float> destination)
    {
        if (outNode.Value is DenseTensor<float> dtFloat)
        {
            var src = dtFloat.Buffer.Span;
            int n = Math.Min(src.Length, destination.Length);
            for (int i = 0; i < n; i++)
            {
                destination[i] = SanitizeAndSoftLimit(src[i]);
            }
            return n;
        }

        if (outNode.Value is DenseTensor<Float16> dtFp16)
        {
            var src = dtFp16.Buffer.Span;
            int n = Math.Min(src.Length, destination.Length);
            for (int i = 0; i < n; i++)
            {
                destination[i] = SanitizeAndSoftLimit(Fp16ToFloat(src[i]));
            }
            return n;
        }

        int idx = 0;
        foreach (float raw in outNode.AsEnumerable<float>())
        {
            if (idx >= destination.Length) break;
            destination[idx++] = SanitizeAndSoftLimit(raw);
        }
        return idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeAndSoftLimit(float s)
    {
        if (!float.IsFinite(s)) return 0.0f;
        return Math.Clamp(s / (1.0f + 0.18f * MathF.Abs(s)), -0.94f, 0.94f);
    }

    private void EnsureSwiftScratchCapacity(int frames)
    {
        if (_swiftRawF0.Length < frames)
        {
            int nextSize = Math.Max(frames, _swiftRawF0.Length * 2);
            _swiftRawF0 = new double[nextSize];
            _swiftFilteredF0 = new double[nextSize];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Median3(double a, double b, double c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) b = c;
        return a > b ? a : b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Float16 FloatToFp16(float value) =>
        Unsafe.BitCast<Half, Float16>((Half)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Fp16ToFloat(Float16 value) =>
        (float)Unsafe.BitCast<Float16, Half>(value);

    private static string ResolvePhoneInputName(IReadOnlyDictionary<string, NodeMetadata> inputs) =>
        TryResolvePhoneInputName(inputs)
        ?? throw new InvalidDataException("RVC ONNX graph does not contain a 'phone' embedding input.");

    private static string? TryResolvePhoneInputName(IReadOnlyDictionary<string, NodeMetadata> inputs)
    {
        var direct = FindKeyIgnoreCase(inputs, "phone") ?? FindKeyIgnoreCase(inputs, "hubert");
        if (direct is not null)
        {
            return direct;
        }

        foreach (var (key, meta) in inputs)
        {
            if (meta.Dimensions.Length == 3 && meta.Dimensions[2] is 256 or 768)
            {
                return key;
            }
        }

        return null;
    }

    private static string? FindKeyIgnoreCase(IReadOnlyDictionary<string, NodeMetadata> dict, string target) =>
        dict.Keys.FirstOrDefault(k => k.Equals(target, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _voiceSynthSession.Dispose(); } catch { }
        try { _contentVecSession.Dispose(); } catch { }
        try { _swiftPitchSession?.Dispose(); } catch { }
        try { _primarySessionOptions.Dispose(); } catch { }
        try { _cpuSwiftSessionOptions?.Dispose(); } catch { }
    }
}
