// Shared-memory block the plugin writes and the dashboard reads (and resets).
// Layout is mirrored in src/DynMeters.cs - change both together.
#pragma once
#include <cstdint>

#pragma pack(push, 4)
// The latest audio at one point of a chain (mono mix), for the dashboard's waveform and spectrum.
const int kTapSize = 4096; // samples, power of two
struct Tap
{
    uint32_t pos; // total samples written; the newest is buf[(pos - 1) & (kTapSize - 1)]
    float rate;   // sample rate of buf
    float buf[kTapSize];
};
struct MeterSlot
{
    float inPeak;   // linear peak before any processing   (max since last read)
    float outPeak;  // linear peak after all processing    (max since last read)
    float gateGain; // lowest linear gain since last read, 1 = no reduction
    float compGain;
    float limGain;
    float agcGain;  // auto-level gain right now, linear (above 1 = raising)
    float inRms;    // short-term RMS of the untouched input right now, linear
    float tilt;     // high-band / low-band energy of the untouched input right now, dB
    float voice;    // 1 if the input counted as "my voice" since last read
    uint32_t beat;  // incremented every processed block: proves the engine is running
};
struct MeterBlock
{
    uint32_t magic;    // kMeterMagic
    MeterSlot slot[2]; // 0 = output device, 1 = input device
    // Mic monitoring, written by the dashboard: linear gain (0 = off) and a counter it keeps
    // advancing while monitoring should stay on, so a dashboard that died cannot leave it running.
    float monGain;
    uint32_t monSeq;
    Tap tap[2][2]; // [slot][0 = before any processing, 1 = after all of it (without the monitored mic)]
};
#pragma pack(pop)

const uint32_t kMeterMagic = 0x334D474F; // "OGM3"
// Created in Global\ by the audio service; Local\ is the fallback when that is not permitted.
const wchar_t* const kMeterNames[] = { L"Global\\OvergainMeters3", L"Local\\OvergainMeters3" };
