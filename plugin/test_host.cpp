// Loads OvergainDyn.dll the way Equalizer APO does (same entry point, same call order, parameters
// looked up by name) and checks the DSP against known signals.
//   test_host            run the checks, exit code 0 = all passed
//   test_host serve N    drive slot 0 with a loud sine and slot 1 with a -30 dB one for N seconds (to exercise the dashboard)
#include <windows.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <vector>
#include "vst2.h"
#include "meters.h"

static const float kRate = 48000;
static const int kBlock = 480;
static int g_failed;

typedef AEffect* (*PluginMain)(audioMasterCallback);
static PluginMain g_main;

static intptr_t hostCallback(AEffect*, int32_t opcode, int32_t, intptr_t, void*, float) { return opcode == 1 ? 2400 : 0; }

static AEffect* create(const std::map<std::string, float>& params)
{
    AEffect* fx = g_main(hostCallback);
    fx->user = (void*) 0x1234; // Equalizer APO stores its own pointer here
    if (fx->magic != kEffectMagic) { printf("bad magic\n"); exit(2); }
    fx->dispatcher(fx, effOpen, 0, 0, nullptr, 0);
    fx->dispatcher(fx, effSetSampleRate, 0, 0, nullptr, kRate);
    fx->dispatcher(fx, effSetBlockSize, 0, kBlock, nullptr, 0);
    size_t matched = 0;
    for (int i = 0; i < fx->numParams; i++)
    {
        char name[256];
        fx->dispatcher(fx, effGetParamName, i, 0, name, 0);
        auto it = params.find(name);
        if (it != params.end()) { fx->setParameter(fx, i, it->second); matched++; }
    }
    if (matched != params.size()) { printf("unknown parameter name in test\n"); exit(2); }
    fx->dispatcher(fx, effMainsChanged, 0, 1, nullptr, 0);
    return fx;
}

static float g_phase;

// Feeds a sine (1 kHz unless `hz` is given) at `db` dBFS for `seconds`; returns the output peak over the last 100 ms in dBFS.
static float run(AEffect* fx, float db, float seconds, float* maxAbs = nullptr, float hz = 1000)
{
    const float amp = powf(10, db / 20);
    std::vector<float> l(kBlock), r(kBlock);
    float* io[2] = { l.data(), r.data() };
    const int blocks = (int) (seconds * kRate / kBlock), tail = (int) (0.1f * kRate / kBlock);
    float peak = 0;
    for (int b = 0; b < blocks; b++)
    {
        for (int i = 0; i < kBlock; i++)
        {
            l[i] = r[i] = amp * sinf(g_phase);
            g_phase += 6.2831853f * hz / kRate;
            if (g_phase > 6.2831853f) g_phase -= 6.2831853f;
        }
        fx->processReplacing(fx, io, io, kBlock); // in place, like the host
        for (int i = 0; i < kBlock; i++)
        {
            const float a = fabsf(l[i]);
            if (maxAbs && a > *maxAbs) *maxAbs = a;
            if (b >= blocks - tail && a > peak) peak = a;
        }
    }
    return 20 * log10f(peak + 1e-12f);
}

static void check(const char* what, float got, float lo, float hi)
{
    const bool ok = got >= lo && got <= hi;
    if (!ok) g_failed++;
    printf("%s %-52s %8.2f  (expected %g .. %g)\n", ok ? "PASS" : "FAIL", what, got, lo, hi);
}

static MeterBlock* openMeters()
{
    if (HANDLE h = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, L"Local\\OvergainMetersTest"))
            return (MeterBlock*) MapViewOfFile(h, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(MeterBlock));
    return nullptr;
}

int main(int argc, char** argv)
{
    // Private meter block, so a running engine or dashboard on this PC cannot disturb the checks.
    SetEnvironmentVariableW(L"OVERGAIN_METERS", L"Local\\OvergainMetersTest");
    HMODULE dll = LoadLibraryW(L"OvergainDyn.dll");
    g_main = dll ? (PluginMain) GetProcAddress(dll, "VSTPluginMain") : nullptr;
    if (!g_main) { printf("cannot load OvergainDyn.dll / VSTPluginMain\n"); return 2; }

    if (argc >= 3 && !strcmp(argv[1], "serve"))
    {
        AEffect* pre = create({ { "Slot", 0 }, { "Role", 0 } });
        AEffect* post = create({ { "Slot", 0 }, { "Role", 1 }, { "LimOn", 1 }, { "LimCeiling", -3 } });
        AEffect* mic = create({ { "Slot", 1 }, { "Role", 0 }, { "AgcOn", 1 } });
        AEffect* micEnd = create({ { "Slot", 1 }, { "Role", 1 } });
        std::vector<float> l(kBlock), r(kBlock);
        float* io[2] = { l.data(), r.data() };
        for (int b = 0; b < atoi(argv[2]) * 100; b++)
        {
            for (int i = 0; i < kBlock; i++) l[i] = r[i] = 2.0f * sinf(6.2831853f * 1000 * (b * kBlock + i) / kRate); // +6 dBFS
            pre->processReplacing(pre, io, io, kBlock);
            post->processReplacing(post, io, io, kBlock);
            for (int i = 0; i < kBlock; i++) l[i] = r[i] = 0.0316f * sinf(6.2831853f * 1000 * (b * kBlock + i) / kRate);
            mic->processReplacing(mic, io, io, kBlock);
            micEnd->processReplacing(micEnd, io, io, kBlock);
            Sleep(10);
        }
        return 0;
    }

    // --- gate: open -40, close -46, floor -60 ---
    std::map<std::string, float> gate = { { "Role", 0 }, { "Slot", 1 }, { "GateOn", 1 }, { "GateOpen", -40 },
        { "GateClose", -46 }, { "GateAttack", 2 }, { "GateHold", 50 }, { "GateRelease", 50 }, { "GateRange", -60 } };
    AEffect* g = create(gate);
    // 1 s: the gain starts at unity after a reset and needs the 50 ms release to settle on the floor.
    check("gate: -60 dB input stays closed (out dB)", run(g, -60, 1.0f), -121, -119);
    check("gate: -43 dB from closed stays closed (out dB)", run(g, -43, 0.5f), -104, -102);
    check("gate: -20 dB input opens (out dB)", run(g, -20, 0.5f), -20.1f, -19.9f);
    check("gate: -43 dB from open stays open, hysteresis (out dB)", run(g, -43, 0.5f), -43.1f, -42.9f);
    check("gate: -50 dB closes again (out dB)", run(g, -50, 1.0f), -111, -109);
    gate["GateOn"] = 0;
    check("gate off: -60 dB passes untouched (out dB)", run(create(gate), -60, 0.3f), -60.1f, -59.9f);

    // --- tilt: with GateTilt -10 a bright 1 kHz tone opens the gate, a dull 200 Hz tone of the same level does not ---
    gate["GateOn"] = 1; gate["GateTilt"] = -10;
    AEffect* t = create(gate);
    check("tilt: 200 Hz at -20 dB stays closed (out dB)", run(t, -20, 1.0f, nullptr, 200), -81, -79);
    check("tilt: 1 kHz at -20 dB opens (out dB)", run(t, -20, 0.5f), -20.1f, -19.9f);

    // --- auto level: target -20 dB RMS (= -17 dB peak for a sine), max +18 dB, voice threshold -60 ---
    AEffect* agc = create({ { "Role", 0 }, { "Slot", 0 }, { "GateOn", 0 }, { "GateOpen", -60 }, { "GateClose", -66 },
        { "GateHold", 50 }, { "AgcOn", 1 }, { "AgcTarget", -20 }, { "AgcMax", 18 }, { "AgcSpeed", 200 } });
    check("auto level: quiet -30 dB voice raised to target (out dB)", run(agc, -30, 3.0f), -17.3f, -16.7f);
    check("auto level: loud -10 dB voice lowered to target (out dB)", run(agc, -10, 3.0f), -17.3f, -16.7f);
    // held at about -7 dB; the decaying tail of the previous tone lets it creep up by under 1 dB
    check("auto level: -80 dB background keeps the held gain (out dB)", run(agc, -80, 2.0f), -87.5f, -86.0f);
    check("auto level: -50 dB voice stops at the +18 dB cap (out dB)", run(agc, -50, 4.0f), -32.3f, -31.7f);

    // --- limiter: ceiling -1 dBFS ---
    AEffect* lim = create({ { "Role", 1 }, { "Slot", 0 }, { "CompOn", 0 }, { "LimOn", 1 }, { "LimCeiling", -1 }, { "LimRelease", 80 } });
    float maxAbs = 0;
    run(lim, -20, 0.2f, &maxAbs);
    run(lim, 12, 0.5f, &maxAbs); // sudden +12 dBFS, far past full scale
    check("limiter: absolute max of +12 dBFS burst (dB)", 20 * log10f(maxAbs), -1.5f, -0.999f);
    check("limiter: -20 dB after release untouched (out dB)", run(lim, -20, 1.0f), -20.1f, -19.9f);

    // --- compressor: threshold -20, ratio 4:1, -8 dB in => 12 over => 9 dB reduction ---
    AEffect* comp = create({ { "Role", 1 }, { "Slot", 0 }, { "CompOn", 1 }, { "CompThreshold", -20 }, { "CompRatio", 4 },
        { "CompAttack", 5 }, { "CompRelease", 200 }, { "CompMakeup", 0 }, { "LimOn", 0 } });
    check("compressor: -8 dB in, 4:1 at -20 (out dB)", run(comp, -8, 1.0f), -17.5f, -16.5f);
    check("compressor: -40 dB in, below threshold (out dB)", run(comp, -40, 1.5f), -40.2f, -39.8f);
    comp->setParameter(comp, 14, 6); // CompMakeup is parameter 14
    check("compressor: +6 dB makeup below threshold (out dB)", run(comp, -40, 0.3f), -34.2f, -33.8f);

    // --- shared meters ---
    MeterBlock* m = openMeters();
    check("meters: mapping opened and magic set", m && m->magic == kMeterMagic ? 1.0f : 0.0f, 1, 1);
    if (m)
    {
        check("meters: slot 0 heartbeat advanced", (float) m->slot[0].beat, 1, 1e9f);
        check("meters: slot 0 limiter gain recorded (dB)", 20 * log10f(m->slot[0].limGain), -13.5f, -12.5f);
        check("meters: slot 1 gate gain recorded (dB)", 20 * log10f(m->slot[1].gateGain), -60.5f, -59.5f);
        check("meters: slot 1 input peak recorded (dB)", 20 * log10f(m->slot[1].inPeak), -20.1f, -19.9f);
        check("meters: slot 0 auto-level gain reported (dB)", 20 * log10f(m->slot[0].agcGain), 17.9f, 18.1f);
        check("meters: slot 0 input RMS reported (dB)", 20 * log10f(m->slot[0].inRms), -53.3f, -52.7f);
        check("meters: slot 0 voice flag set", m->slot[0].voice, 1, 1);
    }

    // --- mic monitor: the input's last stage feeds the output's role 2, after the output's own processing ---
    if (m)
    {
        AEffect* micEnd = create({ { "Role", 1 }, { "Slot", 1 }, { "CompOn", 0 }, { "LimOn", 0 } });
        AEffect* mix = create({ { "Role", 2 }, { "Slot", 0 } });
        std::vector<float> ml(kBlock), mr(kBlock), ol(kBlock), orr(kBlock);
        float* mio[2] = { ml.data(), mr.data() }; float* oio[2] = { ol.data(), orr.data() };
        auto pump = [&](int blocks) {
            float peak = 0;
            for (int b = 0; b < blocks; b++)
            {
                for (int i = 0; i < kBlock; i++) { ml[i] = 0.1f * sinf(6.2831853f * 1000 * (b * kBlock + i) / kRate); mr[i] = 0; ol[i] = orr[i] = 0; }
                micEnd->processReplacing(micEnd, mio, mio, kBlock);
                mix->processReplacing(mix, oio, oio, kBlock);
                if (b >= blocks - 10) for (int i = 0; i < kBlock; i++) if (fabsf(ol[i]) > peak) peak = fabsf(ol[i]);
            }
            return 20 * log10f(peak + 1e-12f);
        };
        m->monGain = 0;
        check("monitor: off adds nothing to the output (dB)", pump(50), -241, -200);
        m->monGain = 0.5f; m->monSeq++;
        check("monitor: -20 dB mono mic at -6 dB gain reaches the output (dB)", pump(50), -26.3f, -25.7f);
        check("monitor: stops after 1 s without a sign of life from the dashboard (dB)", pump(150), -241, -200);
        m->monGain = 0;

        // the taps the dashboard draws from: the mic chain's end carries the -20 dB tone
        const Tap& tp = m->tap[1][1];
        float tpeak = 0;
        for (float v : tp.buf) if (fabsf(v) > tpeak) tpeak = fabsf(v);
        check("tap: processed mic is exported for the dashboard (dB)", 20 * log10f(tpeak + 1e-12f), -20.2f, -19.8f);
        check("tap: write position advances", (float) (tp.pos > (uint32_t) kTapSize), 0.5f, 1.5f);
        check("tap: sample rate reported", tp.rate, kRate - 1, kRate + 1);
    }

    printf(g_failed ? "\n%d check(s) FAILED\n" : "\nall checks passed\n", g_failed);
    return g_failed ? 1 : 0;
}
