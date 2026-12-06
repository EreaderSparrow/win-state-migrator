using NAudio.Wave;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// 100% memory-safe, NaN-proof managed C# real-time Voice Changer &amp; Studio Mic DSP processor (ISampleProvider).
/// Runs completely in user-space WASAPI — never touches kernel audio drivers or speaker endpoints.
/// </summary>
public sealed class VoiceDspProcessor : ISampleProvider
{
    private const int PitchBufLen = 4096;
    private const int PitchBufMask = PitchBufLen - 1;
    private const double GrainLen = 1920.0;
    private const int EchoMaxLen = 24000;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    private readonly float[][] _pitchBuf;
    private readonly float[][] _echoBuf;
    private readonly float[] _holdSample;
    private readonly float[] _hpPrevIn;
    private readonly float[] _hpPrevOut;
    private readonly float[] _lpPrevOut;

    private int _writePos;
    private int _echoPos;
    private int _holdCounter;
    private double _grainPhase;
    private double _ringPhase;
    private double _vibPhase;

    // Live thread-safe parameters updated from UI sliders
    public volatile float GainLinear = 1.0f;
    public volatile bool EnableHighPass = true;
    public volatile VoiceEffectPresetKind EffectKind = VoiceEffectPresetKind.None;
    public volatile float PitchSemitones;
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
        for (var c = 0; c < 2; c++)
        {
            _pitchBuf[c] = new float[PitchBufLen];
            _echoBuf[c] = new float[EchoMaxLen];
        }

        _holdSample = new float[2];
        _hpPrevIn = new float[2];
        _hpPrevOut = new float[2];
        _lpPrevOut = new float[2];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public void UpdateFromProfile(MicTuningProfile profile)
    {
        var totalGainDb = Math.Clamp(profile.MicGainDb + profile.PresenceDb * 0.35 + profile.WarmthDb * 0.25, -18.0, 20.0);
        GainLinear = (float)Math.Pow(10.0, totalGainDb / 20.0);
        EnableHighPass = profile.HighPassRumbleCut;
        EffectKind = profile.VoiceEffect;
        PitchSemitones = (float)Math.Clamp(profile.PitchSemitones, -12.0, 12.0);
        RingModMix = (float)Math.Clamp(profile.RobotRingModPercent / 100.0, 0.0, 1.0);
        VibratoDepth = (float)Math.Clamp(profile.AlienVibratoPercent / 100.0, 0.0, 1.0);
        CrushAmount = (float)Math.Clamp(profile.RadioCrushPercent / 100.0, 0.0, 1.0);
        EchoMix = (float)Math.Clamp(profile.CaveEchoPercent / 100.0, 0.0, 1.0);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0) return samplesRead;

        var frames = samplesRead / _channels;
        float gain = GainLinear;
        bool hp = EnableHighPass;
        var kind = EffectKind;
        float st = PitchSemitones;
        bool usePitch = Math.Abs(st) > 0.08f;
        double pitchRatio = usePitch ? Math.Pow(2.0, st / 12.0) : 1.0;

        float ringMix = RingModMix;
        float vibDepth = VibratoDepth;
        float crushAmt = CrushAmount;
        float echoMix = EchoMix;

        double grainRate = (1.0 - pitchRatio) / GrainLen;
        double ringInc = (2.0 * Math.PI * 70.0) / _sampleRate;
        double vibInc = (2.0 * Math.PI * 6.0) / _sampleRate;

        int echoDelay = Math.Clamp((int)(_sampleRate * 0.125), 1, EchoMaxLen - 1);
        int decimateFactor = 1 + (int)(crushAmt * 9.0f);
        float quantSteps = crushAmt > 0.01f ? (float)Math.Pow(2.0, 12.0 - crushAmt * 8.0) : 0.0f;

        // Simple 1-pole 85Hz high-pass & 340Hz underwater low-pass coefficients
        float hpAlpha = (float)(1.0 / (1.0 + (2.0 * Math.PI * 85.0 / _sampleRate)));
        float uwAlpha = (float)((2.0 * Math.PI * 330.0 / _sampleRate) / (1.0 + (2.0 * Math.PI * 330.0 / _sampleRate)));

        for (var f = 0; f < frames; f++)
        {
            var baseIdx = offset + f * _channels;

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
            double readA = _writePos - (phA * GrainLen + vibOffset + 2.0);
            double readB = _writePos - (phB * GrainLen + vibOffset + 2.0);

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

                if (kind == VoiceEffectPresetKind.UnderwaterWall)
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
                    float mixed = y + delayed * echoMix * 0.70f;
                    _echoBuf[ch][_echoPos] = Math.Clamp(y + delayed * 0.42f, -1.0f, 1.0f);
                    y = mixed;
                }

                // Soft safety limiter — strictly prevents clipping or harsh buzzing
                if (!float.IsFinite(y)) y = 0.0f;
                y = Math.Clamp(y / (1.0f + 0.25f * Math.Abs(y)), -0.92f, 0.92f);
                buffer[baseIdx + ch] = y;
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

        return samplesRead;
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
}
