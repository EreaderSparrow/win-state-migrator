using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// 100% memory-safe, NaN-proof managed C# real-time Voice Changer, Formant Sculptor &amp; YIN Auto-Tune processor.
/// Runs completely in user-space WASAPI — never touches kernel audio drivers or speaker endpoints.
/// </summary>
public sealed class VoiceDspProcessor : ISampleProvider
{
    private const int PitchBufLen = 4096;
    private const int PitchBufMask = PitchBufLen - 1;
    private const int EchoMaxLen = 24000;

    // YIN monophonic pitch detector constants (runs every ~8ms on 2x-decimated mono ring buffer)
    private const int DetectRingLen = 2048;
    private const int DetectRingMask = DetectRingLen - 1;
    private const int YinDecimatedLen = 640;
    private const int YinIntegrationWin = 288;
    private const int YinMaxLag = 330;

    // C Natural Minor / Eb Major modern vocal scale pitch classes (T-Pain / Travis Scott melodic snap)
    private static readonly bool[] MinorScaleMask =
    [
        true,  // C  (0)
        false, // C# (1)
        true,  // D  (2)
        true,  // Eb (3)
        false, // E  (4)
        true,  // F  (5)
        false, // F# (6)
        true,  // G  (7)
        true,  // Ab (8)
        false, // A  (9)
        true,  // Bb (10)
        false  // B  (11)
    ];

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    private readonly float[][] _pitchBuf;
    private readonly float[][] _echoBuf;
    private readonly float[] _holdSample;
    private readonly float[] _hpPrevIn;
    private readonly float[] _hpPrevOut;
    private readonly float[] _lpPrevOut;
    private readonly float[] _airHpPrevIn;
    private readonly float[] _airHpPrevOut;

    // Real-time YIN pitch tracking buffers (zero GC allocations during Read)
    private readonly float[] _monoDetectRing = new float[DetectRingLen];
    private readonly float[] _yinDecimated = new float[YinDecimatedLen];
    private readonly float[] _yinDiff = new float[YinMaxLag + 2];
    private readonly float[] _yinCmnd = new float[YinMaxLag + 2];
    private int _detectRingPos;
    private int _samplesUntilNextPitchDetect;
    private float _targetAutoTuneShiftSt;
    private float _smoothedAutoTuneShiftSt;

    // Per-channel 5-stage RBJ Biquad vocal formant & studio EQ filter bank
    private const int NumBiquadStages = 5;
    private readonly BiquadCoeffs[] _biquadCoeffs = new BiquadCoeffs[NumBiquadStages];
    private readonly BiquadState[][] _biquadStates;
    private volatile bool _filtersDirty = true;

    private int _writePos;
    private int _echoPos;
    private int _holdCounter;
    private double _grainPhase;
    private double _ringPhase;
    private double _vibPhase;
    private volatile float _peakLevel;

    // Live thread-safe parameters updated from UI sliders
    public volatile float GainLinear = 1.0f;
    public volatile bool EnableHighPass = true;
    public volatile float StudioWarmthDb;
    public volatile float StudioDeMudDb;
    public volatile float StudioPresenceDb;
    public volatile float StudioAirDb;

    public volatile VoiceEffectPresetKind EffectKind = VoiceEffectPresetKind.None;
    public volatile float PitchSemitones;
    public volatile float AutoTuneAmount;
    public volatile float RingModMix;
    public volatile float VibratoDepth;
    public volatile float CrushAmount;
    public volatile float EchoMix;

    public VoiceDspProcessor(ISampleProvider source)
    {
        _source = source;
        _channels = Math.Clamp(source.WaveFormat.Channels, 1, 2);
        _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);

        _pitchBuf = new float[2][];
        _echoBuf = new float[2][];
        _biquadStates = new BiquadState[2][];
        for (var c = 0; c < 2; c++)
        {
            _pitchBuf[c] = new float[PitchBufLen];
            _echoBuf[c] = new float[EchoMaxLen];
            _biquadStates[c] = new BiquadState[NumBiquadStages];
        }

        for (var s = 0; s < NumBiquadStages; s++)
        {
            _biquadCoeffs[s] = BiquadCoeffs.Bypass;
        }

        _holdSample = new float[2];
        _hpPrevIn = new float[2];
        _hpPrevOut = new float[2];
        _lpPrevOut = new float[2];
        _airHpPrevIn = new float[2];
        _airHpPrevOut = new float[2];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public float PeakLevel => _peakLevel;

    public void UpdateFromProfile(MicTuningProfile profile)
    {
        var totalGainDb = Math.Clamp(profile.MicGainDb, -18.0, 20.0);
        GainLinear = (float)Math.Pow(10.0, totalGainDb / 20.0);
        EnableHighPass = profile.HighPassRumbleCut;
        StudioWarmthDb = (float)Math.Clamp(profile.WarmthDb, -12.0, 12.0);
        StudioDeMudDb = (float)Math.Clamp(profile.DeMudDb, -12.0, 12.0);
        StudioPresenceDb = (float)Math.Clamp(profile.PresenceDb, -12.0, 12.0);
        StudioAirDb = (float)Math.Clamp(profile.AirDb, -12.0, 12.0);

        EffectKind = profile.VoiceEffect;
        PitchSemitones = (float)Math.Clamp(profile.PitchSemitones, -12.0, 12.0);
        AutoTuneAmount = (float)Math.Clamp(profile.AutoTuneSnapPercent / 100.0, 0.0, 1.0);
        RingModMix = (float)Math.Clamp(profile.RobotRingModPercent / 100.0, 0.0, 1.0);
        VibratoDepth = (float)Math.Clamp(profile.AlienVibratoPercent / 100.0, 0.0, 1.0);
        CrushAmount = (float)Math.Clamp(profile.RadioCrushPercent / 100.0, 0.0, 1.0);
        EchoMix = (float)Math.Clamp(profile.CaveEchoPercent / 100.0, 0.0, 1.0);

        _filtersDirty = true;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0)
        {
            float decayed = _peakLevel * 0.85f;
            _peakLevel = decayed < 1e-4f ? 0.0f : decayed;
            return samplesRead;
        }

        var kind = EffectKind;
        if (_filtersDirty)
        {
            RebuildVocalFormantFilterBank(kind);
            _filtersDirty = false;
        }

        var frames = samplesRead / _channels;
        float gain = GainLinear;
        bool hp = EnableHighPass;
        float baseSt = PitchSemitones;
        float autoTuneAmt = AutoTuneAmount;

        float ringMix = RingModMix;
        float vibDepth = VibratoDepth;
        float crushAmt = CrushAmount;
        float echoMix = EchoMix;

        // Crisp 1024-sample grain when Auto-Tune is active for razor-sharp T-Pain syllable snapping;
        // smooth 1720-sample grain for natural gender/formant voices.
        double activeGrainLen = autoTuneAmt > 0.05f ? 1024.0 : 1720.0;
        int pitchHopFrames = Math.Max(192, _sampleRate / 120); // ~8.3 ms hop

        double ringInc = (2.0 * Math.PI * 70.0) / _sampleRate;
        double vibInc = (2.0 * Math.PI * 6.0) / _sampleRate;

        int echoDelay = Math.Clamp((int)(_sampleRate * (kind == VoiceEffectPresetKind.HardAutoTune ? 0.075 : 0.125)), 1, EchoMaxLen - 1);
        int decimateFactor = 1 + (int)(crushAmt * 9.0f);
        float quantSteps = crushAmt > 0.01f ? (float)Math.Pow(2.0, 12.0 - crushAmt * 8.0) : 0.0f;

        float hpAlpha = (float)(1.0 / (1.0 + (2.0 * Math.PI * 80.0 / _sampleRate)));
        float uwAlpha = (float)((2.0 * Math.PI * 330.0 / _sampleRate) / (1.0 + (2.0 * Math.PI * 330.0 / _sampleRate)));
        float airHpAlpha = (float)(1.0 / (1.0 + (2.0 * Math.PI * 4800.0 / _sampleRate)));
        float blockMax = 0.0f;

        for (var f = 0; f < frames; f++)
        {
            var baseIdx = offset + f * _channels;

            // Feed clean pre-pitch mono signal into YIN pitch-tracking ring buffer
            float rawCh0 = buffer[baseIdx];
            float rawCh1 = _channels > 1 ? buffer[baseIdx + 1] : rawCh0;
            if (!float.IsFinite(rawCh0)) rawCh0 = 0f;
            if (!float.IsFinite(rawCh1)) rawCh1 = 0f;

            _monoDetectRing[_detectRingPos] = (rawCh0 + rawCh1) * 0.5f;
            _detectRingPos = (_detectRingPos + 1) & DetectRingMask;

            if (autoTuneAmt > 0.01f)
            {
                if (--_samplesUntilNextPitchDetect <= 0)
                {
                    _samplesUntilNextPitchDetect = pitchHopFrames;
                    _targetAutoTuneShiftSt = ComputeYinAutoTuneShiftSemitones(autoTuneAmt);
                }
                // Fast ~5 ms glide toward snapped note for authentic zero-retune Auto-Tune lock
                _smoothedAutoTuneShiftSt += 0.0085f * (_targetAutoTuneShiftSt - _smoothedAutoTuneShiftSt);
            }
            else
            {
                _smoothedAutoTuneShiftSt = 0.0f;
            }

            float totalSemitones = Math.Clamp(baseSt + _smoothedAutoTuneShiftSt, -14.0f, 14.0f);
            bool usePitch = Math.Abs(totalSemitones) > 0.04f || autoTuneAmt > 0.01f;
            double pitchRatio = usePitch ? Math.Pow(2.0, totalSemitones / 12.0) : 1.0;
            double grainRate = (1.0 - pitchRatio) / activeGrainLen;

            double vibOffset = 0.0;
            if (vibDepth > 0.005f)
            {
                vibOffset = (1.0 + Math.Sin(_vibPhase)) * 0.5 * (vibDepth * 200.0);
                _vibPhase += vibInc;
                if (_vibPhase > 2.0 * Math.PI) _vibPhase -= 2.0 * Math.PI;
            }

            float carrier = 1.0f;
            if (ringMix > 0.005f)
            {
                carrier = (float)Math.Sin(_ringPhase);
                _ringPhase += ringInc;
                if (_ringPhase > 2.0 * Math.PI) _ringPhase -= 2.0 * Math.PI;
            }

            bool updateCrushHold = false;
            if (crushAmt > 0.01f)
            {
                if (_holdCounter <= 0)
                {
                    updateCrushHold = true;
                    _holdCounter = decimateFactor;
                }
                _holdCounter--;
            }

            double phA = _grainPhase;
            double phB = phA + 0.5;
            if (phB >= 1.0) phB -= 1.0;

            float winA = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * phA)));
            float winB = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * phB)));
            double readA = _writePos - (phA * activeGrainLen + vibOffset + 2.0);
            double readB = _writePos - (phB * activeGrainLen + vibOffset + 2.0);

            int readEchoIdx = _echoPos - echoDelay;
            if (readEchoIdx < 0) readEchoIdx += EchoMaxLen;

            for (var ch = 0; ch < _channels; ch++)
            {
                float s = buffer[baseIdx + ch];
                if (!float.IsFinite(s)) s = 0.0f;

                if (hp)
                {
                    float hpOut = hpAlpha * (_hpPrevOut[ch] + s - _hpPrevIn[ch]);
                    _hpPrevIn[ch] = s;
                    _hpPrevOut[ch] = hpOut;
                    s = hpOut;
                }

                s *= gain;
                _pitchBuf[ch][_writePos] = Math.Clamp(s, -1.5f, 1.5f);

                float y;
                if (usePitch || vibDepth > 0.005f)
                {
                    float sA = ReadHermite(_pitchBuf[ch], readA);
                    float sB = ReadHermite(_pitchBuf[ch], readB);
                    y = sA * winA + sB * winB;
                }
                else
                {
                    y = s;
                }

                // Apply 5-stage RBJ Biquad Formant & Studio Vocal EQ chain
                var chStates = _biquadStates[ch];
                for (var stg = 0; stg < NumBiquadStages; stg++)
                {
                    y = ProcessBiquad(y, in _biquadCoeffs[stg], ref chStates[stg]);
                }

                // Preset-specific harmonic / breathiness exciters
                if (kind == VoiceEffectPresetKind.SultryFeminine)
                {
                    // Extract >4.8 kHz vocal air and add silky velvet whisper harmonic sheen
                    float air = airHpAlpha * (_airHpPrevOut[ch] + y - _airHpPrevIn[ch]);
                    _airHpPrevIn[ch] = y;
                    _airHpPrevOut[ch] = air;
                    float silkyBreath = MathF.Tanh(air * 2.4f) * 0.22f;
                    y = y * 1.06f + silkyBreath;
                }
                else if (kind == VoiceEffectPresetKind.FemaleAnime)
                {
                    float air = airHpAlpha * (_airHpPrevOut[ch] + y - _airHpPrevIn[ch]);
                    _airHpPrevIn[ch] = y;
                    _airHpPrevOut[ch] = air;
                    y = y * 1.05f + MathF.Tanh(air * 1.8f) * 0.14f;
                }
                else if (kind == VoiceEffectPresetKind.AfroBaritone)
                {
                    // Warm asymmetric tube-style chest harmonic richness (adds natural 2nd harmonic body)
                    float warmDrive = y * 1.22f;
                    y = warmDrive - 0.12f * warmDrive * Math.Abs(warmDrive) + 0.04f * warmDrive * warmDrive;
                }
                else if (kind == VoiceEffectPresetKind.UnderwaterWall)
                {
                    _lpPrevOut[ch] += uwAlpha * (y - _lpPrevOut[ch]);
                    y = _lpPrevOut[ch] * 1.8f;
                }

                if (ringMix > 0.005f)
                {
                    float mod = y * carrier * 1.3f;
                    y = y * (1.0f - ringMix) + mod * ringMix;
                }

                if (crushAmt > 0.01f)
                {
                    if (updateCrushHold)
                    {
                        float driven = y * (1.0f + crushAmt * 3.2f);
                        driven /= (1.0f + Math.Abs(driven));
                        if (quantSteps > 1.0f)
                        {
                            driven = MathF.Round(driven * quantSteps) / quantSteps;
                        }
                        _holdSample[ch] = driven;
                    }
                    y = _holdSample[ch];
                }

                if (echoMix > 0.005f)
                {
                    float delayed = _echoBuf[ch][readEchoIdx];
                    float fb = kind == VoiceEffectPresetKind.HardAutoTune ? 0.24f : 0.42f;
                    float mixed = y + delayed * echoMix * 0.68f;
                    _echoBuf[ch][_echoPos] = Math.Clamp(y + delayed * fb, -1.0f, 1.0f);
                    y = mixed;
                }

                // Soft safety limiter — strictly prevents clipping or harshness
                if (!float.IsFinite(y)) y = 0.0f;
                y = Math.Clamp(y / (1.0f + 0.25f * Math.Abs(y)), -0.92f, 0.92f);
                buffer[baseIdx + ch] = y;

                var absY = Math.Abs(y);
                if (absY > blockMax) blockMax = absY;
            }

            if (usePitch || vibDepth > 0.005f)
            {
                _grainPhase += grainRate;
                if (_grainPhase >= 1.0) _grainPhase -= Math.Floor(_grainPhase);
                if (_grainPhase < 0.0) _grainPhase -= Math.Floor(_grainPhase);
            }

            _writePos = (_writePos + 1) & PitchBufMask;
            if (echoMix > 0.005f)
            {
                _echoPos = (_echoPos + 1) % EchoMaxLen;
            }
        }

        float decayedPeak = Math.Max(blockMax, _peakLevel * 0.78f);
        _peakLevel = decayedPeak < 1e-4f ? 0.0f : decayedPeak;
        return samplesRead;
    }

    /// <summary>
    /// YIN Cumulative Mean Normalized Difference monophonic vocal pitch tracker + C Minor scale quantizer.
    /// Runs in ~0.04 ms with zero heap allocations.
    /// </summary>
    private float ComputeYinAutoTuneShiftSemitones(float autoTuneStrength)
    {
        // Decimate latest 1280 samples by 2x -> 640 low-passed samples
        int startRingIdx = (_detectRingPos - (YinDecimatedLen * 2)) & DetectRingMask;
        float energySum = 0.0f;

        for (var i = 0; i < YinDecimatedLen; i++)
        {
            int idx0 = (startRingIdx + i * 2) & DetectRingMask;
            int idx1 = (idx0 + 1) & DetectRingMask;
            float s = (_monoDetectRing[idx0] + _monoDetectRing[idx1]) * 0.5f;
            _yinDecimated[i] = s;
            energySum += s * s;
        }

        float rms = MathF.Sqrt(energySum / YinDecimatedLen);
        if (rms < 0.0045f)
        {
            // Gate out room silence / unvoiced breaths so consonants don't warble
            return _targetAutoTuneShiftSt * 0.65f;
        }

        double decimatedSr = _sampleRate * 0.5;
        int minLag = Math.Max(4, (int)(decimatedSr / 460.0));
        int maxLag = Math.Min(YinMaxLag, (int)(decimatedSr / 75.0));
        if (maxLag <= minLag + 2) return 0.0f;

        _yinCmnd[0] = 1.0f;
        float runningSum = 0.0f;

        for (var tau = 1; tau <= maxLag; tau++)
        {
            float sum = 0.0f;
            for (var j = 0; j < YinIntegrationWin; j++)
            {
                float d = _yinDecimated[j] - _yinDecimated[j + tau];
                sum += d * d;
            }
            _yinDiff[tau] = sum;
            runningSum += sum;
            _yinCmnd[tau] = runningSum > 1e-9f ? (sum * tau) / runningSum : 1.0f;
        }

        int bestTau = -1;
        for (var tau = minLag; tau < maxLag; tau++)
        {
            if (_yinCmnd[tau] < 0.22f)
            {
                while (tau + 1 < maxLag && _yinCmnd[tau + 1] < _yinCmnd[tau])
                {
                    tau++;
                }
                bestTau = tau;
                break;
            }
        }

        if (bestTau < 0)
        {
            float minVal = 1.0f;
            for (var tau = minLag; tau < maxLag; tau++)
            {
                if (_yinCmnd[tau] < minVal)
                {
                    minVal = _yinCmnd[tau];
                    bestTau = tau;
                }
            }
            if (minVal > 0.34f)
            {
                // Unvoiced consonant ('s', 'sh', 't', 'k') — hold clean without pitch jump
                return _targetAutoTuneShiftSt * 0.75f;
            }
        }

        // Parabolic sub-sample lag refinement
        double exactTau = bestTau;
        if (bestTau > 1 && bestTau < maxLag)
        {
            float y0 = _yinCmnd[bestTau - 1];
            float y1 = _yinCmnd[bestTau];
            float y2 = _yinCmnd[bestTau + 1];
            float denom = 2.0f * (2.0f * y1 - y2 - y0);
            if (Math.Abs(denom) > 1e-6f)
            {
                exactTau = bestTau + Math.Clamp((y2 - y0) / denom, -0.5f, 0.5f);
            }
        }

        double f0 = decimatedSr / exactTau;
        if (f0 is < 70.0 or > 500.0) return 0.0f;

        double rawMidi = 69.0 + 12.0 * Math.Log2(f0 / 440.0);
        int snappedMidi = FindNearestScaleNote(rawMidi);
        double deltaSt = (snappedMidi - rawMidi) * autoTuneStrength;
        return (float)Math.Clamp(deltaSt, -6.0, 6.0);
    }

    private static int FindNearestScaleNote(double rawMidi)
    {
        int center = (int)Math.Round(rawMidi);
        int bestNote = center;
        double bestDist = double.MaxValue;

        for (var candidate = center - 3; candidate <= center + 3; candidate++)
        {
            int pc = ((candidate % 12) + 12) % 12;
            if (!MinorScaleMask[pc]) continue;

            double dist = Math.Abs(candidate - rawMidi);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestNote = candidate;
            }
        }

        return bestNote;
    }

    private void RebuildVocalFormantFilterBank(VoiceEffectPresetKind kind)
    {
        float warmth = StudioWarmthDb;
        float deMud = StudioDeMudDb;
        float presence = StudioPresenceDb;
        float air = StudioAirDb;

        switch (kind)
        {
            case VoiceEffectPresetKind.SultryFeminine:
                // Remove male chest boom (<165 Hz), add velvet warmth (560 Hz), tame nasal 1.35 kHz,
                // lift feminine F2/F3 vowel resonance (2.75 kHz), and boost breathy close-mic air (6.5 kHz)
                _biquadCoeffs[0] = BiquadCoeffs.HighPass(_sampleRate, 165.0, 0.75);
                _biquadCoeffs[1] = BiquadCoeffs.Peaking(_sampleRate, 560.0, 1.0, 2.4 + warmth * 0.5);
                _biquadCoeffs[2] = BiquadCoeffs.Peaking(_sampleRate, 1350.0, 1.25, -2.6 + deMud * 0.4);
                _biquadCoeffs[3] = BiquadCoeffs.Peaking(_sampleRate, 2750.0, 0.90, 3.8 + presence * 0.5);
                _biquadCoeffs[4] = BiquadCoeffs.HighShelf(_sampleRate, 6400.0, 4.8 + air * 0.5);
                break;

            case VoiceEffectPresetKind.FemaleAnime:
                // High-cut male chest (<190 Hz), strong anti-chipmunk nasal dip (1.3 kHz),
                // bright kawaii vowel formant peak (3.45 kHz), and crisp sparkle air (8.2 kHz)
                _biquadCoeffs[0] = BiquadCoeffs.HighPass(_sampleRate, 190.0, 0.78);
                _biquadCoeffs[1] = BiquadCoeffs.Peaking(_sampleRate, 1300.0, 1.35, -3.6 + deMud * 0.4);
                _biquadCoeffs[2] = BiquadCoeffs.Peaking(_sampleRate, 2250.0, 1.10, 1.8);
                _biquadCoeffs[3] = BiquadCoeffs.Peaking(_sampleRate, 3450.0, 0.95, 4.4 + presence * 0.5);
                _biquadCoeffs[4] = BiquadCoeffs.HighShelf(_sampleRate, 8200.0, 3.8 + air * 0.5);
                break;

            case VoiceEffectPresetKind.AfroBaritone:
                // Deep, warm, natural human chest resonance (128 Hz +4.8 dB), anti-mud clarity cut (315 Hz -3.4 dB),
                // warm low-throat formant (480 Hz +1.8 dB), and crisp consonant articulation recovery (3.1 kHz +4.2 dB)
                _biquadCoeffs[0] = BiquadCoeffs.HighPass(_sampleRate, 68.0, 0.71);
                _biquadCoeffs[1] = BiquadCoeffs.Peaking(_sampleRate, 128.0, 0.85, 4.8 + warmth * 0.5);
                _biquadCoeffs[2] = BiquadCoeffs.Peaking(_sampleRate, 315.0, 1.25, -3.4 + deMud * 0.5);
                _biquadCoeffs[3] = BiquadCoeffs.Peaking(_sampleRate, 3100.0, 0.85, 4.2 + presence * 0.5);
                _biquadCoeffs[4] = BiquadCoeffs.HighShelf(_sampleRate, 6500.0, 2.6 + air * 0.5);
                break;

            case VoiceEffectPresetKind.HardAutoTune:
                // Modern Rap / Pop Auto-Tune vocal chain: tight low-cut (115 Hz), clean low-mids (-2.2 dB @ 280 Hz),
                // bright vocal presence (+3.6 dB @ 3.6 kHz), and studio pop air (+3.2 dB @ 8.8 kHz)
                _biquadCoeffs[0] = BiquadCoeffs.HighPass(_sampleRate, 115.0, 0.71);
                _biquadCoeffs[1] = BiquadCoeffs.Peaking(_sampleRate, 165.0, 0.90, warmth * 0.6);
                _biquadCoeffs[2] = BiquadCoeffs.Peaking(_sampleRate, 285.0, 1.15, -2.2 + deMud * 0.5);
                _biquadCoeffs[3] = BiquadCoeffs.Peaking(_sampleRate, 3600.0, 0.90, 3.6 + presence * 0.5);
                _biquadCoeffs[4] = BiquadCoeffs.HighShelf(_sampleRate, 8800.0, 3.2 + air * 0.5);
                break;

            default:
                // Pure Studio Microphone Tuning EQ (applies user's Warmth, De-Mud, Presence, and Air sliders)
                _biquadCoeffs[0] = BiquadCoeffs.Bypass;
                _biquadCoeffs[1] = Math.Abs(warmth) > 0.05f ? BiquadCoeffs.Peaking(_sampleRate, 155.0, 0.85, warmth) : BiquadCoeffs.Bypass;
                _biquadCoeffs[2] = Math.Abs(deMud) > 0.05f ? BiquadCoeffs.Peaking(_sampleRate, 330.0, 1.20, deMud) : BiquadCoeffs.Bypass;
                _biquadCoeffs[3] = Math.Abs(presence) > 0.05f ? BiquadCoeffs.Peaking(_sampleRate, 3200.0, 0.90, presence) : BiquadCoeffs.Bypass;
                _biquadCoeffs[4] = Math.Abs(air) > 0.05f ? BiquadCoeffs.HighShelf(_sampleRate, 7500.0, air) : BiquadCoeffs.Bypass;
                break;
        }
    }

    private static float ProcessBiquad(float x, in BiquadCoeffs c, ref BiquadState s)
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

    private static float ReadHermite(float[] buf, double pos)
    {
        while (pos < 0.0) pos += PitchBufLen;
        int i1 = ((int)pos) & PitchBufMask;
        int i0 = (i1 - 1) & PitchBufMask;
        int i2 = (i1 + 1) & PitchBufMask;
        int i3 = (i1 + 2) & PitchBufMask;
        float frac = (float)(pos - Math.Floor(pos));

        float y0 = buf[i0], y1 = buf[i1], y2 = buf[i2], y3 = buf[i3];
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * frac + c2) * frac + c1) * frac + c0;
    }

    private struct BiquadState
    {
        public float Z1;
        public float Z2;
    }

    private readonly record struct BiquadCoeffs(float B0, float B1, float B2, float A1, float A2)
    {
        public static BiquadCoeffs Bypass => new(1f, 0f, 0f, 0f, 0f);

        public static BiquadCoeffs HighPass(int sr, double freqHz, double q)
        {
            double f = Math.Clamp(freqHz, 20.0, sr * 0.45);
            double w0 = 2.0 * Math.PI * f / sr;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.2, q));

            double b0 = (1.0 + cosW) * 0.5;
            double b1 = -(1.0 + cosW);
            double b2 = (1.0 + cosW) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW;
            double a2 = 1.0 - alpha;
            return new((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }

        public static BiquadCoeffs Peaking(int sr, double freqHz, double q, double gainDb)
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

        public static BiquadCoeffs HighShelf(int sr, double freqHz, double gainDb)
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

    /// <summary>
    /// Converts any capture source (1ch Mono, 2ch Stereo with Left-only XLR mic like Arturia MiniFuse / Scarlett,
    /// or N-channel interface) into centered 2-channel Stereo IEEE Float at the source sample rate.
    /// </summary>
    public static ISampleProvider EnsureCenteredStereo(ISampleProvider rawInput) =>
        new CenteredStereoSampleProvider(rawInput);

    /// <summary>
    /// Adapts a 2-channel Stereo ISampleProvider directly to a WASAPI output device's exact MixFormat
    /// (handling 44.1/48/96 kHz resampling via pure C# WdlResampler and 1ch/2ch/6ch/8ch/16ch float buffers
    /// without invoking fragile MediaFoundation DMO resamplers).
    /// </summary>
    public static IWaveProvider AdaptStereoToWasapiMixFormat(ISampleProvider stereoSource, WaveFormat targetMixFormat)
    {
        ISampleProvider current = stereoSource;
        if (current.WaveFormat.SampleRate != targetMixFormat.SampleRate)
        {
            current = new WdlResamplingSampleProvider(current, targetMixFormat.SampleRate);
        }

        if (targetMixFormat.BitsPerSample == 32)
        {
            return new ExactFloatMixFormatWaveProvider(current, targetMixFormat);
        }

        return current.ToWaveProvider();
    }

    private sealed class CenteredStereoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _srcChannels;
        private readonly float _envelopeDecay;
        private float[] _srcBuffer = new float[4096];
        private float _leftPeakEnv;
        private float _rightPeakEnv;

        public CenteredStereoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _srcChannels = Math.Max(1, source.WaveFormat.Channels);
            float tauSamples = Math.Max(1.0f, source.WaveFormat.SampleRate * 1.0f);
            _envelopeDecay = MathF.Exp(-1.0f / tauSamples);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int framesRequested = count / 2;
            if (framesRequested <= 0) return 0;

            int srcSamplesNeeded = framesRequested * _srcChannels;
            if (_srcBuffer.Length < srcSamplesNeeded)
            {
                _srcBuffer = new float[srcSamplesNeeded];
            }

            int srcRead = _source.Read(_srcBuffer, 0, srcSamplesNeeded);
            int framesRead = srcRead / _srcChannels;

            for (var f = 0; f < framesRead; f++)
            {
                int srcIdx = f * _srcChannels;
                float left = _srcBuffer[srcIdx];
                float right = _srcChannels >= 2 ? _srcBuffer[srcIdx + 1] : left;

                if (!float.IsFinite(left)) left = 0f;
                if (!float.IsFinite(right)) right = 0f;

                if (_srcChannels >= 2)
                {
                    float absL = MathF.Abs(left);
                    float absR = MathF.Abs(right);

                    _leftPeakEnv = Math.Max(absL, _leftPeakEnv * _envelopeDecay);
                    _rightPeakEnv = Math.Max(absR, _rightPeakEnv * _envelopeDecay);
                    if (_leftPeakEnv < 1e-6f) _leftPeakEnv = 0f;
                    if (_rightPeakEnv < 1e-6f) _rightPeakEnv = 0f;

                    // Single-channel XLR mic detection using rolling ~1s L/R peak envelope:
                    // keeps quiet natural speech and zero-crossings centered at full 0 dB mono
                    // instead of suffering a -6 dB drop when averaging with an empty second channel.
                    if (_leftPeakEnv > 0.0003f &&
                        (_rightPeakEnv < 0.00015f || (_leftPeakEnv > _rightPeakEnv * 10.0f && _rightPeakEnv < 0.005f)))
                    {
                        right = left;
                    }
                    else if (_rightPeakEnv > 0.0003f &&
                             (_leftPeakEnv < 0.00015f || (_rightPeakEnv > _leftPeakEnv * 10.0f && _leftPeakEnv < 0.005f)))
                    {
                        left = right;
                    }
                }

                int dstIdx = offset + f * 2;
                buffer[dstIdx] = left;
                buffer[dstIdx + 1] = right;
            }

            return framesRead * 2;
        }
    }

    private sealed class ExactFloatMixFormatWaveProvider : IWaveProvider
    {
        private readonly ISampleProvider _stereoSource;
        private readonly int _outChannels;
        private float[] _stereoScratch = new float[4096];

        public ExactFloatMixFormatWaveProvider(ISampleProvider stereoSource, WaveFormat targetMixFormat)
        {
            _stereoSource = stereoSource;
            _outChannels = Math.Max(1, targetMixFormat.Channels);
            WaveFormat = targetMixFormat;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerFrame = _outChannels * sizeof(float);
            int framesRequested = count / bytesPerFrame;
            if (framesRequested <= 0) return 0;

            int stereoSamplesNeeded = framesRequested * 2;
            if (_stereoScratch.Length < stereoSamplesNeeded)
            {
                _stereoScratch = new float[stereoSamplesNeeded];
            }

            int stereoRead = _stereoSource.Read(_stereoScratch, 0, stereoSamplesNeeded);
            int framesRead = stereoRead / 2;
            if (framesRead <= 0)
            {
                int zeroBytes = framesRequested * bytesPerFrame;
                buffer.AsSpan(offset, zeroBytes).Clear();
                return zeroBytes;
            }

            int bytesWritten = framesRead * bytesPerFrame;
            var outFloats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, bytesWritten));

            for (var f = 0; f < framesRead; f++)
            {
                float l = _stereoScratch[f * 2];
                float r = _stereoScratch[f * 2 + 1];
                int dstBase = f * _outChannels;

                if (_outChannels == 1)
                {
                    outFloats[dstBase] = (l + r) * 0.5f;
                }
                else
                {
                    outFloats[dstBase] = l;
                    outFloats[dstBase + 1] = r;
                    for (var ch = 2; ch < _outChannels; ch++)
                    {
                        outFloats[dstBase + ch] = 0.0f;
                    }
                }
            }

            return bytesWritten;
        }
    }
}
