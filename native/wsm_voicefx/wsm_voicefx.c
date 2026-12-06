/*
 * WinState VoiceFX — Clean-room open-source 64-bit VST 2.4 Audio Plugin
 * Real-time zero-allocation Microphone Voice Changer & FX for Equalizer APO / audiodg.exe:
 *   Param 0 "Pitch"   : 0.0 .. 1.0  -> -12.0 .. +12.0 semitones (0.5 = 0 st bypass)
 *   Param 1 "RingMod" : 0.0 .. 1.0  -> Sci-Fi Robot / Dalek ring modulation mix
 *   Param 2 "Vibrato" : 0.0 .. 1.0  -> Alien UFO pitch-wobble LFO depth
 *   Param 3 "Crush"   : 0.0 .. 1.0  -> Walkie-Talkie / 8-Bit lo-fi crush & warm drive
 *   Param 4 "Echo"    : 0.0 .. 1.0  -> Cave / Titan / Announcer echo mix
 */

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

extern double sin(double x);
extern double cos(double x);
extern double pow(double x, double y);
extern double floor(double x);
extern double fabs(double x);

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

#define VST_MAGIC 0x56737450 /* 'VstP' */
#define UNIQUE_ID 0x57534D56 /* 'WSMV' */

#define EFF_OPEN            0
#define EFF_CLOSE           1
#define EFF_GET_PARAM_LABEL 6
#define EFF_GET_PARAM_DISP  7
#define EFF_GET_PARAM_NAME  8
#define EFF_SET_SAMPLE_RATE 10
#define EFF_MAINS_CHANGED   12
#define EFF_GET_CHUNK       23
#define EFF_SET_CHUNK       24
#define EFF_GET_EFFECT_NAME 45
#define EFF_GET_VENDOR_STR  47
#define EFF_GET_PRODUCT_STR 48
#define EFF_GET_VST_VERSION 58

#define EFF_FLAGS_CAN_REPLACING  (1 << 4)
#define EFF_FLAGS_PROGRAM_CHUNKS (1 << 5)

#define NUM_PARAMS    5
#define PITCH_BUF_LEN 4096
#define PITCH_BUF_MSK (PITCH_BUF_LEN - 1)
#define GRAIN_LEN     1920.0f
#define ECHO_MAX_LEN  24000 /* up to 500 ms @ 48kHz */

struct AEffect;
typedef intptr_t (*audioMasterCallback)(struct AEffect* effect, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt);

typedef struct AEffect {
    int32_t magic;
    intptr_t (*dispatcher)(struct AEffect* effect, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt);
    void (*process)(struct AEffect* effect, float** inputs, float** outputs, int32_t sampleFrames);
    void (*setParameter)(struct AEffect* effect, int32_t index, float parameter);
    float (*getParameter)(struct AEffect* effect, int32_t index);
    int32_t numPrograms;
    int32_t numParams;
    int32_t numInputs;
    int32_t numOutputs;
    int32_t flags;
    intptr_t resvd1;
    intptr_t resvd2;
    int32_t initialDelay;
    int32_t realQualities;
    int32_t offQualities;
    float ioRatio;
    void* object;
    void* user;
    int32_t uniqueID;
    int32_t version;
    void (*processReplacing)(struct AEffect* effect, float** inputs, float** outputs, int32_t sampleFrames);
    void (*processDoubleReplacing)(struct AEffect* effect, double** inputs, double** outputs, int32_t sampleFrames);
    char future[56];
} AEffect;

typedef struct VoiceFxState {
    float params[NUM_PARAMS];
    float sampleRate;

    /* Dual-grain circular buffer pitch shifter (2 channels) */
    float pitchBuf[2][PITCH_BUF_LEN];
    int32_t writePos;
    double grainPhase;

    /* Oscillators */
    double ringPhase;
    double vibPhase;

    /* Decimator state */
    float holdSample[2];
    int32_t holdCounter;

    /* Echo circular buffer */
    float echoBuf[2][ECHO_MAX_LEN];
    int32_t echoPos;
} VoiceFxState;

static const char* kParamNames[NUM_PARAMS] = {
    "Pitch",
    "RingMod",
    "Vibrato",
    "Crush",
    "Echo"
};

static float clampf(float v, float lo, float hi) {
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

static void clear_buffers(VoiceFxState* st) {
    memset(st->pitchBuf, 0, sizeof(st->pitchBuf));
    memset(st->echoBuf, 0, sizeof(st->echoBuf));
    st->writePos = 0;
    st->grainPhase = 0.0;
    st->ringPhase = 0.0;
    st->vibPhase = 0.0;
    st->holdSample[0] = 0.0f;
    st->holdSample[1] = 0.0f;
    st->holdCounter = 0;
    st->echoPos = 0;
}

static float read_hermite(const float* buf, double pos) {
    while (pos < 0.0) pos += (double)PITCH_BUF_LEN;
    int32_t i1 = ((int32_t)pos) & PITCH_BUF_MSK;
    int32_t i0 = (i1 - 1) & PITCH_BUF_MSK;
    int32_t i2 = (i1 + 1) & PITCH_BUF_MSK;
    int32_t i3 = (i1 + 2) & PITCH_BUF_MSK;
    float frac = (float)(pos - floor(pos));

    float y0 = buf[i0], y1 = buf[i1], y2 = buf[i2], y3 = buf[i3];
    float c0 = y1;
    float c1 = 0.5f * (y2 - y0);
    float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
    float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
    return ((c3 * frac + c2) * frac + c1) * frac + c0;
}

static void vst_set_parameter(AEffect* effect, int32_t index, float value) {
    VoiceFxState* st = (VoiceFxState*)effect->object;
    if (!st || index < 0 || index >= NUM_PARAMS) return;
    st->params[index] = clampf(value, 0.0f, 1.0f);
}

static float vst_get_parameter(AEffect* effect, int32_t index) {
    VoiceFxState* st = (VoiceFxState*)effect->object;
    if (!st || index < 0 || index >= NUM_PARAMS) return 0.0f;
    return st->params[index];
}

static void vst_process_replacing(AEffect* effect, float** inputs, float** outputs, int32_t sampleFrames) {
    VoiceFxState* st = (VoiceFxState*)effect->object;
    if (!st || sampleFrames <= 0 || !inputs || !outputs) return;

    float sr = st->sampleRate > 8000.0f ? st->sampleRate : 48000.0f;
    float semitones = (st->params[0] - 0.5f) * 24.0f; /* -12 .. +12 st */
    int usePitch = fabs((double)semitones) > 0.08;
    double pitchRatio = usePitch ? pow(2.0, (double)semitones / 12.0) : 1.0;

    float ringMix = st->params[1];
    float vibDepth = st->params[2];
    float crushAmt = st->params[3];
    float echoMix = st->params[4];

    double grainRate = (1.0 - pitchRatio) / (double)GRAIN_LEN;
    double ringInc = (2.0 * M_PI * 72.0) / (double)sr;
    double vibInc = (2.0 * M_PI * 6.2) / (double)sr;

    int32_t echoDelaySamples = (int32_t)(sr * 0.125f); /* 125 ms slapback/cave */
    if (echoDelaySamples >= ECHO_MAX_LEN) echoDelaySamples = ECHO_MAX_LEN - 1;
    if (echoDelaySamples < 1) echoDelaySamples = 1;

    int32_t decimateFactor = 1 + (int32_t)(crushAmt * 10.0f);
    float quantSteps = crushAmt > 0.01f ? (float)pow(2.0, 12.0 - (double)crushAmt * 8.0) : 0.0f;

    float* in0 = inputs[0];
    float* in1 = inputs[1] ? inputs[1] : inputs[0];
    float* out0 = outputs[0];
    float* out1 = outputs[1];

    for (int32_t i = 0; i < sampleFrames; i++) {
        float x[2];
        x[0] = in0 ? in0[i] : 0.0f;
        x[1] = in1 ? in1[i] : x[0];

        /* Write to circular pitch/vibrato buffer */
        st->pitchBuf[0][st->writePos] = x[0];
        st->pitchBuf[1][st->writePos] = x[1];

        /* Advance vibrato LFO */
        double vibOffset = 0.0;
        if (vibDepth > 0.005f) {
            vibOffset = (1.0 + sin(st->vibPhase)) * 0.5 * (double)(vibDepth * 220.0f);
            st->vibPhase += vibInc;
            if (st->vibPhase > 2.0 * M_PI) st->vibPhase -= 2.0 * M_PI;
        }

        float y[2];
        if (usePitch || vibDepth > 0.005f) {
            double phA = st->grainPhase;
            if (phA < 0.0) phA -= floor(phA);
            if (phA >= 1.0) phA -= floor(phA);
            double phB = phA + 0.5;
            if (phB >= 1.0) phB -= 1.0;

            float winA = (float)(0.5 * (1.0 - cos(2.0 * M_PI * phA)));
            float winB = (float)(0.5 * (1.0 - cos(2.0 * M_PI * phB)));

            double delayA = phA * (double)GRAIN_LEN + vibOffset + 2.0;
            double delayB = phB * (double)GRAIN_LEN + vibOffset + 2.0;

            double readA = (double)st->writePos - delayA;
            double readB = (double)st->writePos - delayB;

            for (int ch = 0; ch < 2; ch++) {
                float sA = read_hermite(st->pitchBuf[ch], readA);
                float sB = read_hermite(st->pitchBuf[ch], readB);
                y[ch] = sA * winA + sB * winB;
            }

            st->grainPhase += grainRate;
            if (st->grainPhase >= 1.0) st->grainPhase -= floor(st->grainPhase);
            if (st->grainPhase < 0.0) st->grainPhase -= floor(st->grainPhase);
        } else {
            y[0] = x[0];
            y[1] = x[1];
        }

        /* Sci-Fi Robot / Dalek Ring Modulator */
        if (ringMix > 0.005f) {
            float carrier = (float)sin(st->ringPhase);
            st->ringPhase += ringInc;
            if (st->ringPhase > 2.0 * M_PI) st->ringPhase -= 2.0 * M_PI;

            for (int ch = 0; ch < 2; ch++) {
                float mod = y[ch] * carrier * 1.35f;
                y[ch] = y[ch] * (1.0f - ringMix) + mod * ringMix;
            }
        }

        /* Bitcrusher + Warm Comms Drive */
        if (crushAmt > 0.01f) {
            if (st->holdCounter <= 0) {
                for (int ch = 0; ch < 2; ch++) {
                    float driven = y[ch] * (1.0f + crushAmt * 3.5f);
                    /* Fast soft saturation: x / (1 + |x|) */
                    driven = driven / (1.0f + (float)fabs((double)driven));
                    if (quantSteps > 1.0f) {
                        driven = (float)floor((double)(driven * quantSteps) + 0.5) / quantSteps;
                    }
                    st->holdSample[ch] = driven;
                }
                st->holdCounter = decimateFactor;
            }
            st->holdCounter--;
            y[0] = st->holdSample[0];
            y[1] = st->holdSample[1];
        }

        /* Cave / Announcer Feedback Echo */
        if (echoMix > 0.005f) {
            int32_t readEchoIdx = st->echoPos - echoDelaySamples;
            if (readEchoIdx < 0) readEchoIdx += ECHO_MAX_LEN;

            for (int ch = 0; ch < 2; ch++) {
                float delayed = st->echoBuf[ch][readEchoIdx];
                float mixed = y[ch] + delayed * echoMix * 0.72f;
                st->echoBuf[ch][st->echoPos] = clampf(y[ch] + delayed * 0.44f, -1.2f, 1.2f);
                y[ch] = clampf(mixed, -1.0f, 1.0f);
            }
            st->echoPos = (st->echoPos + 1) % ECHO_MAX_LEN;
        }

        st->writePos = (st->writePos + 1) & PITCH_BUF_MSK;

        if (out0) out0[i] = clampf(y[0], -1.0f, 1.0f);
        if (out1) out1[i] = clampf(y[1], -1.0f, 1.0f);
    }
}

static intptr_t vst_dispatcher(AEffect* effect, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt) {
    VoiceFxState* st = (VoiceFxState*)effect->object;
    switch (opcode) {
        case EFF_OPEN:
            return 0;
        case EFF_CLOSE:
            if (st) {
                free(st);
                effect->object = NULL;
            }
            free(effect);
            return 0;
        case EFF_GET_PARAM_NAME:
            if (ptr && index >= 0 && index < NUM_PARAMS) {
                strncpy((char*)ptr, kParamNames[index], 23);
                ((char*)ptr)[23] = '\0';
            }
            return 0;
        case EFF_GET_PARAM_DISP:
            if (ptr && st && index >= 0 && index < NUM_PARAMS) {
                if (index == 0) {
                    snprintf((char*)ptr, 23, "%+.1f st", (st->params[0] - 0.5f) * 24.0f);
                } else {
                    snprintf((char*)ptr, 23, "%.0f%%", st->params[index] * 100.0f);
                }
            }
            return 0;
        case EFF_GET_PARAM_LABEL:
            if (ptr) {
                strncpy((char*)ptr, index == 0 ? "st" : "%", 7);
            }
            return 0;
        case EFF_SET_SAMPLE_RATE:
            if (st && opt > 8000.0f) st->sampleRate = opt;
            return 0;
        case EFF_MAINS_CHANGED:
            if (st && value != 0) clear_buffers(st);
            return 0;
        case EFF_GET_CHUNK:
            if (ptr && st) {
                *(void**)ptr = (void*)st->params;
                return (intptr_t)sizeof(st->params);
            }
            return 0;
        case EFF_SET_CHUNK:
            if (ptr && st && value >= (intptr_t)sizeof(st->params)) {
                const float* incoming = (const float*)ptr;
                for (int i = 0; i < NUM_PARAMS; i++) {
                    st->params[i] = clampf(incoming[i], 0.0f, 1.0f);
                }
                return 1;
            }
            return 0;
        case EFF_GET_EFFECT_NAME:
        case EFF_GET_PRODUCT_STR:
            if (ptr) strcpy((char*)ptr, "WinState VoiceFX");
            return 1;
        case EFF_GET_VENDOR_STR:
            if (ptr) strcpy((char*)ptr, "WinState Migrator");
            return 1;
        case EFF_GET_VST_VERSION:
            return 2400;
        default:
            return 0;
    }
}

__declspec(dllexport) AEffect* VSTPluginMain(audioMasterCallback audioMaster) {
    if (audioMaster) {
        /* audioMasterVersion = 1 */
        audioMaster(NULL, 1, 0, 0, NULL, 0.0f);
    }

    AEffect* fx = (AEffect*)calloc(1, sizeof(AEffect));
    if (!fx) return NULL;

    VoiceFxState* st = (VoiceFxState*)calloc(1, sizeof(VoiceFxState));
    if (!st) {
        free(fx);
        return NULL;
    }

    st->sampleRate = 48000.0f;
    st->params[0] = 0.5f; /* 0 semitones default */
    st->params[1] = 0.0f;
    st->params[2] = 0.0f;
    st->params[3] = 0.0f;
    st->params[4] = 0.0f;

    fx->magic = VST_MAGIC;
    fx->dispatcher = vst_dispatcher;
    fx->process = vst_process_replacing;
    fx->setParameter = vst_set_parameter;
    fx->getParameter = vst_get_parameter;
    fx->numPrograms = 1;
    fx->numParams = NUM_PARAMS;
    fx->numInputs = 2;
    fx->numOutputs = 2;
    fx->flags = EFF_FLAGS_CAN_REPLACING | EFF_FLAGS_PROGRAM_CHUNKS;
    fx->ioRatio = 1.0f;
    fx->object = st;
    fx->uniqueID = UNIQUE_ID;
    fx->version = 1000;
    fx->processReplacing = vst_process_replacing;

    return fx;
}
