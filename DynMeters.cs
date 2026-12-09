using System.IO.MemoryMappedFiles;

namespace Overgain;

/// <summary>
/// Levels in dBFS; Gate/Comp/Lim are gain reduction in dB (0 = none, negative = reducing); Agc is the
/// auto-level gain in dB (either sign); InRms/Tilt describe the untouched input; Voice = counted as the user's voice.
/// </summary>
/// <summary>Waveform and spectrum of one tap inside the engine, same shapes as in MeterFrame.</summary>
record TapFrame(float[] Wave, float[] Spec);

record DynFrame(double InPeak, double OutPeak, double Gate, double Comp, double Lim, double Agc, double InRms, double Tilt, bool Voice, bool Live);

/// <summary>
/// Reads what the OvergainDyn plugin measures inside the audio service. Layout mirrors
/// plugin/meters.h: uint magic, then two slots of { 9 floats, uint beat } (0 = output, 1 = input).
/// The plugin keeps max/min since the last read, so each read resets the slot.
/// </summary>
sealed class DynMeters : IDisposable
{
    const uint Magic = 0x334D474F;
    const int MonOffset = 4 + 2 * 40; // float monGain, uint monSeq after the two slots
    const int TapOffset = MonOffset + 8, TapSamples = 4096, TapSize = 8 + TapSamples * 4; // 4 taps: [slot][before, after]
    const int SlotSize = 40, RetryTicks = 30, StaleTicks = 15;
    static readonly string[] Names = [@"Global\OvergainMeters3", @"Local\OvergainMeters3"];

    MemoryMappedFile? map;
    MemoryMappedViewAccessor? view;
    int retry;
    readonly uint[] lastBeat = new uint[2];
    readonly int[] stale = [StaleTicks, StaleTicks];

    static double Db(float x) => x > 1e-7 ? Math.Round(20 * Math.Log10(x), 1) : -140;

    /// <summary>Call once per UI tick. Null until the plugin has created the shared block.</summary>
    public DynFrame[]? Read()
    {
        if (view == null && !TryOpen()) return null;
        var v = view!;
        var frames = new DynFrame[2];
        for (int i = 0; i < 2; i++)
        {
            int o = 4 + i * SlotSize;
            uint beat = v.ReadUInt32(o + 36);
            stale[i] = beat != lastBeat[i] ? 0 : Math.Min(stale[i] + 1, StaleTicks);
            lastBeat[i] = beat;
            frames[i] = new DynFrame(Db(v.ReadSingle(o)), Db(v.ReadSingle(o + 4)), Db(v.ReadSingle(o + 8)),
                Db(v.ReadSingle(o + 12)), Db(v.ReadSingle(o + 16)), Db(v.ReadSingle(o + 20)), Db(v.ReadSingle(o + 24)),
                Math.Round(v.ReadSingle(o + 28), 1), v.ReadSingle(o + 32) > 0.5f, stale[i] < StaleTicks);
            v.Write(o, 0f); v.Write(o + 4, 0f);
            v.Write(o + 8, 1f); v.Write(o + 12, 1f); v.Write(o + 16, 1f); v.Write(o + 32, 0f);
        }
        // Sign of life for the engine-side mic monitor: it switches itself off when this stops moving.
        if (monGain > 0) { v.Write(MonOffset, monGain); v.Write(MonOffset + 4, ++monSeq); }
        return frames;
    }

    /// <summary>
    /// The latest audio the engine saw on a slot, analysed: [0] before any processing, [1] after
    /// all of it (and before the monitored mic is mixed in). Null until the block is open.
    /// </summary>
    public TapFrame[]? Taps(int slot)
    {
        if (view == null) return null;
        var res = new TapFrame[2];
        var buf = new float[Spectrum.N];
        for (int j = 0; j < 2; j++)
        {
            int o = TapOffset + (slot * 2 + j) * TapSize;
            int end = (int)(view.ReadUInt32(o) & (TapSamples - 1)), start = (end - Spectrum.N) & (TapSamples - 1);
            int first = Math.Min(Spectrum.N, TapSamples - start);
            view.ReadArray(o + 8 + start * 4, buf, 0, first);
            if (first < Spectrum.N) view.ReadArray(o + 8, buf, first, Spectrum.N - first);
            float rate = view.ReadSingle(o + 4);
            var (wave, spec) = Spectrum.Analyze(buf, rate > 0 ? (int)rate : 48000);
            res[j] = new TapFrame(wave, spec);
        }
        return res;
    }

    float monGain;
    uint monSeq;

    /// <summary>
    /// Mic monitoring inside the engine: the processed mic is mixed into the output device after
    /// the output's own processing. Linear gain, 0 = off. Takes effect on the next Read().
    /// </summary>
    public void SetMonitor(double gain)
    {
        monGain = (float)gain;
        if (monGain <= 0) try { view?.Write(MonOffset, 0f); } catch { }
    }

    bool TryOpen()
    {
        if (retry-- > 0) return false;
        retry = RetryTicks;
        // Dev/test hook, same as in the plugin: OVERGAIN_METERS names a private block.
        var custom = Environment.GetEnvironmentVariable("OVERGAIN_METERS");
        foreach (var name in custom != null ? [custom] : Names)
        {
            try
            {
                map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
                view = map.CreateViewAccessor(0, TapOffset + 4 * TapSize, MemoryMappedFileAccess.ReadWrite);
                if (view.ReadUInt32(0) == Magic) return true;
            }
            catch { }
            Dispose();
        }
        return false;
    }

    public void Dispose()
    {
        view?.Dispose(); view = null;
        map?.Dispose(); map = null;
    }
}
