// OvergainDyn - noise gate, auto level, compressor and limiter as a VST2 plugin for Equalizer APO.
//
// Equalizer APO passes parameters as "<name> <float>" pairs and calls setParameter with the raw
// float, so parameters here carry real units (dB, ms) instead of the usual 0..1 range.
// One config uses two instances per device:
//   Role 0 (before boost/EQ): voice detection, gate, auto level; reports the untouched input.
//   Role 1 (after boost/EQ):  compressor + limiter, and reports the final level.
//   Role 2 (output only, last): mixes in the processed mic for monitoring, after all output processing.
#include <windows.h>
#include <sddl.h>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <atomic>
#include "vst2.h"
#include "meters.h"

enum Param
{
    kSlot, kRole,
    kGateOn, kGateOpen, kGateClose, kGateAttack, kGateHold, kGateRelease, kGateRange,
    kCompOn, kCompThreshold, kCompRatio, kCompAttack, kCompRelease, kCompMakeup,
    kLimOn, kLimCeiling, kLimRelease,
    kGateTilt, kAgcOn, kAgcTarget, kAgcMax, kAgcSpeed, // appended: earlier indices stay stable
    kNumParams
};

static const struct { const char* name; float def; } kParams[kNumParams] = {
    { "Slot", 0 }, { "Role", 1 },
    { "GateOn", 0 }, { "GateOpen", -45 }, { "GateClose", -50 }, { "GateAttack", 2 },
    { "GateHold", 150 }, { "GateRelease", 200 }, { "GateRange", -60 },
    { "CompOn", 0 }, { "CompThreshold", -18 }, { "CompRatio", 3 }, { "CompAttack", 10 },
    { "CompRelease", 120 }, { "CompMakeup", 0 },
    { "LimOn", 1 }, { "LimCeiling", -1 }, { "LimRelease", 80 },
    { "GateTilt", -60 }, { "AgcOn", 0 }, { "AgcTarget", -20 }, { "AgcMax", 18 }, { "AgcSpeed", 800 },
};

static const float kKneeDb = 6.0f;       // compressor soft knee width
static const float kGateDetectMs = 10.0f; // gate level detector release
static const float kRmsMs = 50.0f;        // loudness measurement window
static const float kTiltMs = 100.0f;      // band-energy window of the tilt measurement
static const float kTiltOff = -60.0f;     // GateTilt at or below this disables the tilt test
static const float kAgcMinDb = -20.0f;    // auto level never cuts more than this
static const float kAgcSmoothMs = 5.0f;   // de-zipper of the applied auto-level gain

static MeterBlock* g_meters;

// Mic monitoring ("hear yourself as others do"). The input device's last stage writes the fully
// processed mic here; the output device's last stage (role 2) mixes it in after the output's own
// boost/EQ/dynamics. Both run inside the audio service, so this is one writer thread and one reader.
static const int kMonSize = 1 << 15; // samples, power of two
static const float kMonDelayMs = 20.0f; // how far the reader stays behind the writer
static float g_monBuf[kMonSize];
static std::atomic<uint32_t> g_monWrite;
static std::atomic<float> g_monRate;

// A mono source may arrive with an empty second channel: then the first alone is the signal.
static void tapWrite(Tap& t, float** ch, int frames, float rate)
{
    bool stereo = false;
    for (int i = 0; i < frames && !stereo; i++) stereo = ch[1][i] != 0;
    uint32_t w = t.pos;
    for (int i = 0; i < frames; i++)
        t.buf[w++ & (kTapSize - 1)] = stereo ? 0.5f * (ch[0][i] + ch[1][i]) : ch[0][i];
    t.rate = rate;
    t.pos = w;
}

static bool monitorWanted() { return g_meters && g_meters->monGain > 0; }

// Not called from the audio thread (effOpen only).
static void openMeters()
{
    static bool tried;
    if (tried) return;
    tried = true;

    // Interactive users may read and reset; low integrity label so a normal-integrity app can write.
    SECURITY_ATTRIBUTES sa = { sizeof sa };
    PSECURITY_DESCRIPTOR sd = nullptr;
    ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;IU)S:(ML;;NW;;;LW)", SDDL_REVISION_1, &sd, nullptr);
    sa.lpSecurityDescriptor = sd;

    // Dev/test hook: OVERGAIN_METERS names a private block instead of the shared one.
    wchar_t custom[128];
    const bool hasCustom = GetEnvironmentVariableW(L"OVERGAIN_METERS", custom, 128) > 0;
    const wchar_t* const names[] = { hasCustom ? custom : kMeterNames[0], hasCustom ? nullptr : kMeterNames[1] };
    for (const wchar_t* name : names)
    {
        if (!name) continue;
        HANDLE h = CreateFileMappingW(INVALID_HANDLE_VALUE, sd ? &sa : nullptr, PAGE_READWRITE, 0, sizeof(MeterBlock), name);
        if (!h) continue;
        g_meters = (MeterBlock*) MapViewOfFile(h, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(MeterBlock));
        if (g_meters) break; // handle stays open for the life of the process
        CloseHandle(h);
    }
    if (sd) LocalFree(sd);
    if (g_meters && g_meters->magic != kMeterMagic)
    {
        for (MeterSlot& s : g_meters->slot) s.gateGain = s.compGain = s.limGain = s.agcGain = 1.0f;
        g_meters->magic = kMeterMagic;
    }
}

static inline float dbToLin(float db) { return powf(10.0f, db / 20.0f); }

struct Plugin
{
    AEffect fx;
    float p[kNumParams];
    float sampleRate = 48000;

    // derived from parameters
    float gateOpen, gateClose, gateRange, gateAtk, gateRel, gateDet;
    int gateHoldSamples;
    float compAtk, compRel, compSlope, compMakeup, limCeil, limRel;
    float rmsC, tiltC, lp150A, lp1kA, lp2kA, agcSmooth;

    // running state
    float gEnv = 0, gGain = 1;
    int gHold = 0;
    bool gIsOpen = false;
    float cReduction = 0; // dB, >= 0
    float lGain = 1;
    // voice measurement and auto level (role 0)
    float pw = 0, lp150 = 0, lp1k = 0, lp2k = 0, loPow = 0, hiPow = 0;
    float agcDb = 0, aGain = 1;
    // mic monitor reader (role 2)
    uint32_t mPos = 0, mSeq = 0;
    float mFrac = 0;
    int mIdle = 0;
    bool mPrimed = false;

    float coef(float ms) const { return ms <= 0 ? 0.0f : expf(-1.0f / (ms * 0.001f * sampleRate)); }

    void update()
    {
        gateOpen = dbToLin(p[kGateOpen]);
        gateClose = dbToLin(p[kGateClose] < p[kGateOpen] ? p[kGateClose] : p[kGateOpen]);
        gateRange = p[kGateRange] <= -90 ? 0.0f : dbToLin(p[kGateRange]);
        gateAtk = coef(p[kGateAttack]);
        gateRel = coef(p[kGateRelease]);
        gateDet = coef(kGateDetectMs);
        gateHoldSamples = (int) (p[kGateHold] * 0.001f * sampleRate);
        compAtk = coef(p[kCompAttack]);
        compRel = coef(p[kCompRelease]);
        compSlope = 1.0f - 1.0f / (p[kCompRatio] < 1 ? 1.0f : p[kCompRatio]);
        compMakeup = p[kCompMakeup];
        limCeil = dbToLin(p[kLimCeiling]);
        limRel = coef(p[kLimRelease]);
        rmsC = coef(kRmsMs);
        tiltC = coef(kTiltMs);
        lp150A = 1.0f - expf(-6.2831853f * 150 / sampleRate);
        lp1kA = 1.0f - expf(-6.2831853f * 1000 / sampleRate);
        lp2kA = 1.0f - expf(-6.2831853f * 2000 / sampleRate);
        agcSmooth = coef(kAgcSmoothMs);
    }

    void reset()
    {
        gEnv = 0; gGain = 1; gHold = 0; gIsOpen = false;
        cReduction = 0; lGain = 1;
        pw = lp150 = lp1k = lp2k = loPow = hiPow = 0; agcDb = 0; aGain = 1;
        mPrimed = false; mIdle = 0;
    }

    void process(float** in, float** out, int frames)
    {
        const int slot = p[kSlot] >= 0.5f ? 1 : 0;
        MeterSlot* m = g_meters ? &g_meters->slot[slot] : nullptr;
        if (p[kRole] < 0.5f)
        {
            if (g_meters) tapWrite(g_meters->tap[slot][0], in, frames, sampleRate);
            gate(in, out, frames, m);
        }
        else if (p[kRole] < 1.5f)
        {
            dynamics(in, out, frames, m);
            if (g_meters) tapWrite(g_meters->tap[slot][1], out, frames, sampleRate);
        }
        else monitorMix(in, out, frames);
    }

    // "My voice" = loud enough (open/close thresholds with hold) and, to open, bright enough:
    // a voice right at the mic keeps more high-band energy than one arriving from across the room.
    // The detector always runs; GateOn only decides whether a closed gate attenuates. Auto level
    // rides its gain only while the voice is present, so far-away sound never pulls the gain up.
    void gate(float** in, float** out, int frames, MeterSlot* m)
    {
        const bool on = p[kGateOn] >= 0.5f, agcOn = p[kAgcOn] >= 0.5f;
        const float tiltDb = 10.0f * log10f((hiPow + 1e-14f) / (loPow + 1e-14f));
        // After silence there is nothing to judge yet: not bright until the high band has energy.
        const bool bright = p[kGateTilt] <= kTiltOff || (hiPow > 1e-12f && tiltDb >= p[kGateTilt]);

        // Auto level, once per block: move the gain toward target - measured loudness.
        if (!agcOn) agcDb = 0;
        else if (gIsOpen && gEnv >= gateClose)
        {
            const float err = p[kAgcTarget] - (10.0f * log10f(pw + 1e-14f) + agcDb);
            const float ms = (p[kAgcSpeed] < 20 ? 20 : p[kAgcSpeed]) * (err < 0 ? 0.25f : 1.0f); // back off faster than it raises
            agcDb += err * (1.0f - expf(-frames / (ms * 0.001f * sampleRate)));
            const float hi = p[kAgcMax] < 0 ? 0 : p[kAgcMax];
            agcDb = agcDb > hi ? hi : agcDb < kAgcMinDb ? kAgcMinDb : agcDb;
        }
        const float aTarget = dbToLin(agcDb);

        float peak = 0, minGain = 1;
        bool voice = gIsOpen;
        for (int i = 0; i < frames; i++)
        {
            const float l = in[0][i], r = in[1][i];
            const float x = fabsf(l) > fabsf(r) ? fabsf(l) : fabsf(r);
            if (x > peak) peak = x;

            const float mono = 0.5f * (l + r);
            pw = 0.5f * (l * l + r * r) + (pw - 0.5f * (l * l + r * r)) * rmsC;
            lp150 += lp150A * (mono - lp150);
            lp1k += lp1kA * (mono - lp1k);
            lp2k += lp2kA * (mono - lp2k);
            const float lo = lp1k - lp150, hi = mono - lp2k; // ~150 Hz..1 kHz and above 2 kHz
            loPow = lo * lo + (loPow - lo * lo) * tiltC;
            hiPow = hi * hi + (hiPow - hi * hi) * tiltC;

            gEnv = x > gEnv ? x : x + (gEnv - x) * gateDet;
            if (gEnv < 1e-12f) gEnv = 0;
            if (gIsOpen)
            {
                if (gEnv >= gateClose) gHold = gateHoldSamples;
                else if (--gHold <= 0) gIsOpen = false;
            }
            else if (gEnv > gateOpen && bright)
            {
                gIsOpen = voice = true;
                gHold = gateHoldSamples;
            }

            const float target = (gIsOpen || !on) ? 1.0f : gateRange;
            gGain = target + (gGain - target) * (target > gGain ? gateAtk : gateRel);
            if (gGain < minGain) minGain = gGain;
            aGain = aTarget + (aGain - aTarget) * agcSmooth;
            out[0][i] = l * gGain * aGain;
            out[1][i] = r * gGain * aGain;
        }
        if (pw < 1e-14f) pw = 0; // keep the tails out of denormal range
        if (loPow < 1e-14f) loPow = 0;
        if (hiPow < 1e-14f) hiPow = 0;
        if (m)
        {
            if (peak > m->inPeak) m->inPeak = peak;
            if (minGain < m->gateGain) m->gateGain = minGain;
            m->agcGain = aGain;
            m->inRms = sqrtf(pw);
            m->tilt = tiltDb;
            if (voice) m->voice = 1.0f;
        }
    }

    void dynamics(float** in, float** out, int frames, MeterSlot* m)
    {
        const bool compOn = p[kCompOn] >= 0.5f, limOn = p[kLimOn] >= 0.5f;
        const float threshold = p[kCompThreshold];
        float peak = 0, minComp = 1, minLim = 1;
        for (int i = 0; i < frames; i++)
        {
            const float l = in[0][i], r = in[1][i];
            const float x = fabsf(l) > fabsf(r) ? fabsf(l) : fabsf(r);
            float g = 1;

            if (compOn)
            {
                const float over = 20.0f * log10f(x + 1e-9f) - threshold;
                float want = 0;
                if (over >= kKneeDb / 2) want = over * compSlope;
                else if (over > -kKneeDb / 2) want = compSlope * (over + kKneeDb / 2) * (over + kKneeDb / 2) / (2 * kKneeDb);
                cReduction = want + (cReduction - want) * (want > cReduction ? compAtk : compRel);
                if (cReduction < 1e-6f) cReduction = 0;
                const float cg = dbToLin(-cReduction);
                if (cg < minComp) minComp = cg;
                g = cg * dbToLin(compMakeup);
            }

            if (limOn)
            {
                // Instant attack: the gain is clamped the moment a sample would pass the ceiling,
                // so the output can never exceed it. No lookahead, so no added latency.
                lGain = 1.0f + (lGain - 1.0f) * limRel;
                const float level = x * g;
                if (level * lGain > limCeil) lGain = limCeil / level;
                if (lGain < minLim) minLim = lGain;
                g *= lGain;
            }

            const float y = x * g;
            if (y > peak) peak = y;
            out[0][i] = l * g;
            out[1][i] = r * g;
        }
        if (m)
        {
            if (peak > m->outPeak) m->outPeak = peak;
            if (minComp < m->compGain) m->compGain = minComp;
            if (minLim < m->limGain) m->limGain = minLim;
            m->beat++;
        }
        if (p[kSlot] >= 0.5f && monitorWanted()) monitorWrite(out, frames);
    }

    void monitorWrite(float** out, int frames)
    {
        // A mono mic may arrive with an empty second channel: then use the first alone.
        bool stereo = false;
        for (int i = 0; i < frames && !stereo; i++) stereo = out[1][i] != 0;
        uint32_t w = g_monWrite.load(std::memory_order_relaxed);
        for (int i = 0; i < frames; i++)
            g_monBuf[w++ & (kMonSize - 1)] = stereo ? 0.5f * (out[0][i] + out[1][i]) : out[0][i];
        g_monRate.store(sampleRate, std::memory_order_relaxed);
        g_monWrite.store(w, std::memory_order_release);
    }

    void monitorMix(float** in, float** out, int frames)
    {
        if (out != in)
            for (int c = 0; c < 2; c++) memcpy(out[c], in[c], frames * sizeof(float));

        // The dashboard keeps monSeq moving; one second of audio without a change means it is gone.
        if (g_meters)
        {
            if (g_meters->monSeq != mSeq) { mSeq = g_meters->monSeq; mIdle = 0; }
            else if (mIdle < (int) sampleRate) mIdle += frames;
        }
        const float srcRate = g_monRate.load(std::memory_order_relaxed);
        if (!monitorWanted() || srcRate <= 0 || mIdle >= (int) sampleRate) { mPrimed = false; return; }

        const float gain = g_meters->monGain;
        const uint32_t w = g_monWrite.load(std::memory_order_acquire);
        const int delay = (int) (kMonDelayMs * 0.001f * srcRate);
        float step = srcRate / sampleRate; // source samples per output sample
        const int need = (int) (frames * step) + 2;
        if (!mPrimed) { mPos = w - (uint32_t) (delay + need); mFrac = 0; mPrimed = true; }
        const int fill = (int) (w - mPos);
        // Starved (mic stream stalled) or far behind (clocks drifted): start over next block.
        if (fill < need || fill > need + delay * 4) { mPrimed = false; return; }
        step *= fill > need + delay ? 1.004f : 0.996f; // creep toward the wanted delay

        for (int i = 0; i < frames; i++)
        {
            const float a = g_monBuf[mPos & (kMonSize - 1)], b = g_monBuf[(mPos + 1) & (kMonSize - 1)];
            const float s = (a + (b - a) * mFrac) * gain;
            out[0][i] += s;
            out[1][i] += s;
            mFrac += step;
            const int whole = (int) mFrac;
            mPos += whole;
            mFrac -= whole;
        }
    }
};

static Plugin* self(AEffect* fx) { return (Plugin*) fx->object; }

static intptr_t dispatcher(AEffect* fx, int32_t opcode, int32_t index, intptr_t value, void* ptr, float opt)
{
    Plugin* pl = self(fx);
    const bool validParam = index >= 0 && index < kNumParams;
    switch (opcode)
    {
    case effOpen: openMeters(); return 0;
    case effClose: delete pl; return 0;
    case effSetSampleRate: if (opt > 0) { pl->sampleRate = opt; pl->update(); } return 0;
    case effMainsChanged: if (value) pl->reset(); return 0;
    case effGetParamName: if (validParam) strcpy_s((char*) ptr, 32, kParams[index].name); return 0;
    case effGetParamLabel: *(char*) ptr = 0; return 0;
    case effGetParamDisplay: if (validParam) sprintf_s((char*) ptr, 16, "%.1f", pl->p[index]); return 0;
    case effGetEffectName:
    case effGetProductString: strcpy_s((char*) ptr, 32, "OvergainDyn"); return 1;
    case effGetVendorString: strcpy_s((char*) ptr, 32, "Overgain"); return 1;
    case effGetVendorVersion: return 1000;
    case effGetVstVersion: return 2400;
    case effGetPlugCategory: return 1; // effect
    }
    return 0;
}

static void setParameter(AEffect* fx, int32_t index, float value)
{
    if (index < 0 || index >= kNumParams) return;
    self(fx)->p[index] = value;
    self(fx)->update();
}

static float getParameter(AEffect* fx, int32_t index)
{
    return index >= 0 && index < kNumParams ? self(fx)->p[index] : 0;
}

static void processReplacing(AEffect* fx, float** in, float** out, int32_t frames)
{
    self(fx)->process(in, out, frames);
}

extern "C" __declspec(dllexport) AEffect* VSTPluginMain(audioMasterCallback)
{
    Plugin* pl = new Plugin();
    for (int i = 0; i < kNumParams; i++) pl->p[i] = kParams[i].def;
    pl->update();

    AEffect& fx = pl->fx;
    memset(&fx, 0, sizeof fx);
    fx.magic = kEffectMagic;
    fx.dispatcher = dispatcher;
    fx.process = processReplacing;
    fx.setParameter = setParameter;
    fx.getParameter = getParameter;
    fx.processReplacing = processReplacing;
    fx.numParams = kNumParams;
    fx.numInputs = fx.numOutputs = 2;
    fx.flags = effFlagsCanReplacing;
    fx.ioRatio = 1.0f;
    fx.object = pl;
    fx.uniqueID = 0x4F47444E; // 'OGDN'
    fx.version = 1000;
    return &fx;
}
