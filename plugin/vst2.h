// Minimal VST 2.4 plugin ABI: only what a host such as Equalizer APO touches.
// Written from the binary interface (field order, opcode numbers); not derived from any SDK source.
#pragma once
#include <cstdint>

struct AEffect;
typedef intptr_t (*audioMasterCallback)(AEffect*, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt);

struct AEffect
{
    int32_t magic;
    intptr_t (*dispatcher)(AEffect*, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt);
    void (*process)(AEffect*, float** in, float** out, int32_t frames);
    void (*setParameter)(AEffect*, int32_t index, float value);
    float (*getParameter)(AEffect*, int32_t index);
    int32_t numPrograms, numParams, numInputs, numOutputs, flags;
    intptr_t reserved1, reserved2;
    int32_t initialDelay, realQualities, offQualities;
    float ioRatio;
    void* object; // plugin's own pointer
    void* user;   // host's pointer - Equalizer APO overwrites this
    int32_t uniqueID, version;
    void (*processReplacing)(AEffect*, float** in, float** out, int32_t frames);
    void (*processDoubleReplacing)(AEffect*, double** in, double** out, int32_t frames);
    char future[56];
};

const int32_t kEffectMagic = 0x56737450; // 'VstP'
const int32_t effFlagsCanReplacing = 1 << 4;

enum
{
    effOpen = 0, effClose = 1,
    effGetParamLabel = 6, effGetParamDisplay = 7, effGetParamName = 8,
    effSetSampleRate = 10, effSetBlockSize = 11, effMainsChanged = 12,
    effGetPlugCategory = 35, effGetEffectName = 45, effGetVendorString = 47,
    effGetProductString = 48, effGetVendorVersion = 49, effGetVstVersion = 58,
};
