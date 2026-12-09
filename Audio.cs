using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Overgain;

record DeviceInfo(string Id, string Name, string? Guid, bool IsDefault);

/// <summary>Levels in dBFS, waveform as min/max pairs, spectrum as dB per log band.</summary>
record MeterFrame(double Peak, double Rms, float[] Wave, float[] Spec);

/// <summary>Turns the latest N mono samples into what the UI draws.</summary>
static class Spectrum
{
    public const int N = 2048;
    const int FftBits = 11, WaveSamples = 1024, Buckets = 128, Bands = 48;

    static double Db(double x) => x > 1e-7 ? 20 * Math.Log10(x) : -140;

    public static (float[] Wave, float[] Spec) Analyze(float[] buf, int rate)
    {
        var wave = new float[Buckets * 2];
        int per = WaveSamples / Buckets, start = N - WaveSamples;
        for (int k = 0; k < Buckets; k++)
        {
            float lo = 1, hi = -1;
            for (int j = 0; j < per; j++)
            {
                float v = buf[start + k * per + j];
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            wave[k * 2] = MathF.Round(lo, 3);
            wave[k * 2 + 1] = MathF.Round(hi, 3);
        }

        var fft = new Complex[N];
        for (int i = 0; i < N; i++) fft[i].X = (float)(buf[i] * FastFourierTransform.HannWindow(i, N));
        FastFourierTransform.FFT(true, FftBits, fft);
        var spec = new float[Bands];
        double ratio = Math.Pow(1000, 1.0 / Bands); // 20 Hz .. 20 kHz
        double f = 20;
        for (int k = 0; k < Bands; k++, f *= ratio)
        {
            int lo = Math.Max(1, (int)(f * N / rate));
            int hi = Math.Min(N / 2, Math.Max(lo + 1, (int)Math.Ceiling(f * ratio * N / rate)));
            double m = 0;
            for (int i = lo; i < hi; i++)
                m = Math.Max(m, Math.Sqrt(fft[i].X * fft[i].X + fft[i].Y * fft[i].Y));
            spec[k] = (float)Math.Round(Db(m * 4), 1); // x4: forward FFT is 1/N scaled, Hann halves it
        }
        return (wave, spec);
    }
}

/// <summary>Taps one endpoint (mic capture, or loopback of an output) and analyses it.</summary>
sealed class Meter : IDisposable
{
    const int N = Spectrum.N, IdleTicks = 6;

    sealed class Loopback(MMDevice d) : WasapiCapture(d, false, 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
    }

    readonly float[] ring = new float[N];
    readonly object gate = new();
    int pos, count, idle, channels = 2, bytes = 4, rate = 48000;
    float peak; double sumSq, lastPeak = -140, lastRms = -140;
    WasapiCapture? cap;

    public string? DeviceId { get; private set; }

    public void Start(MMDevice dev)
    {
        Stop();
        cap = dev.DataFlow == DataFlow.Render ? new Loopback(dev) : new WasapiCapture(dev, false, 20);
        (channels, bytes, rate) = (cap.WaveFormat.Channels, cap.WaveFormat.BitsPerSample / 8, cap.WaveFormat.SampleRate);
        cap.DataAvailable += OnData;
        cap.StartRecording();
        DeviceId = dev.ID;
    }

    public void Stop()
    {
        var c = cap; cap = null; DeviceId = null;
        if (c == null) return;
        c.DataAvailable -= OnData;
        try { c.StopRecording(); } catch { }
        c.Dispose();
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        int frame = channels * bytes;
        if (frame == 0) return;
        var b = e.Buffer;
        lock (gate)
            for (int i = 0; i + frame <= e.BytesRecorded; i += frame)
            {
                float mono = 0;
                for (int c = 0; c < channels; c++)
                {
                    int o = i + c * bytes;
                    float v = bytes switch
                    {
                        4 => BitConverter.ToSingle(b, o),
                        2 => BitConverter.ToInt16(b, o) / 32768f,
                        3 => (b[o] | b[o + 1] << 8 | (sbyte)b[o + 2] << 16) / 8388608f,
                        _ => 0f,
                    };
                    mono += v;
                    float a = MathF.Abs(v);
                    if (a > peak) peak = a;
                    sumSq += v * v;
                    count++;
                }
                ring[pos] = mono / channels;
                pos = (pos + 1) % N;
            }
    }

    static double Db(double x) => x > 1e-7 ? 20 * Math.Log10(x) : -140;

    public MeterFrame Snapshot()
    {
        var buf = new float[N];
        lock (gate)
        {
            if (count > 0)
            {
                idle = 0;
                lastPeak = Db(peak);
                lastRms = Db(Math.Sqrt(sumSq / count));
            }
            else if (++idle >= IdleTicks)
            {
                // Loopback delivers nothing at all while the device is silent.
                Array.Clear(ring);
                lastPeak = lastRms = -140;
            }
            Array.Copy(ring, pos, buf, 0, N - pos);
            Array.Copy(ring, 0, buf, N - pos, pos);
            peak = 0; sumSq = 0; count = 0;
        }

        var (wave, spec) = Spectrum.Analyze(buf, rate);
        return new MeterFrame(Math.Round(lastPeak, 1), Math.Round(lastRms, 1), wave, spec);
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Raw-mode streams bypass the endpoint's effect chain, which is where Equalizer APO is hooked in.
/// NAudio's stream classes cannot set it, so this reaches the not-yet-initialised audio client
/// through their private fields (NAudio.Wasapi 2.2.1). NAudio's own IAudioClient2 declaration
/// omits the base interface's vtable slots and calls the wrong method, hence the one below.
/// </summary>
static class RawMode
{
    [ComImport, Guid("726778CD-F60A-4eda-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient2
    {
        // IAudioClient - never called here, declared only to keep the vtable order.
        void _Initialize(); void _GetBufferSize(); void _GetStreamLatency(); void _GetCurrentPadding();
        void _IsFormatSupported(); void _GetMixFormat(); void _GetDevicePeriod(); void _Start();
        void _Stop(); void _Reset(); void _SetEventHandle(); void _GetService();
        // IAudioClient2
        void _IsOffloadCapable();
        [PreserveSig] int SetClientProperties(IntPtr properties);
    }

    public static bool TryEnable(object wasapiStream)
    {
        try
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo? field = null;
            for (var t = wasapiStream.GetType(); t != null && field == null; t = t.BaseType)
                field = t.GetField("audioClient", Private);
            var client = field?.GetValue(wasapiStream);
            if (client?.GetType().GetField("audioClientInterface", Private)?.GetValue(client) is not IAudioClient2 raw)
                return false;

            var props = new AudioClientProperties
            {
                cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(),
                eCategory = AudioStreamCategory.Other,
                Options = AudioClientStreamOptions.Raw,
            };
            var p = Marshal.AllocHGlobal((int)props.cbSize);
            try
            {
                Marshal.StructureToPtr(props, p, false);
                return raw.SetClientProperties(p) == 0;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        catch { return false; }
    }
}

/// <summary>Device list, the two meters, a quiet test signal, and mic monitoring.</summary>
sealed class AudioHub : IDisposable
{
    readonly MMDeviceEnumerator devices = new();
    WasapiOut? tone;

    public Meter Out { get; } = new();
    public Meter In { get; } = new();

    public List<DeviceInfo> List(DataFlow flow)
    {
        string? def = null;
        try { def = devices.GetDefaultAudioEndpoint(flow, Role.Multimedia).ID; } catch { }
        return devices.EnumerateAudioEndPoints(flow, DeviceState.Active)
            .Select(d => new DeviceInfo(d.ID, d.FriendlyName, GuidOf(d.ID), d.ID == def))
            .ToList();
    }

    public MMDevice? Resolve(DataFlow flow, string? id)
    {
        try
        {
            if (!string.IsNullOrEmpty(id))
            {
                var d = devices.GetDevice(id);
                if (d.State == DeviceState.Active) return d;
            }
            return devices.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        }
        catch { return null; }
    }

    public static string? GuidOf(string? endpointId)
    {
        var m = Regex.Match(endpointId ?? "", @"\{[0-9a-fA-F-]{36}\}$");
        return m.Success ? m.Value : null;
    }

    /// <summary>kind: "sine" (1 kHz) or "pink"; both at -30 dBFS.</summary>
    public void PlayTone(MMDevice dev, string kind)
    {
        StopTone();
        var gen = new SignalGenerator(48000, 2)
        {
            Gain = 0.0316,
            Frequency = 1000,
            Type = kind == "pink" ? SignalGeneratorType.Pink : SignalGeneratorType.Sin,
        };
        tone = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
        tone.Init(gen);
        tone.Play();
    }

    public void StopTone()
    {
        tone?.Stop();
        tone?.Dispose();
        tone = null;
    }

    WasapiCapture? monIn;
    WasapiOut? monOut;
    VolumeSampleProvider? monVolume;

    /// <summary>
    /// Mic monitoring ("hear yourself as others do"): a second, normal capture of the mic - so it
    /// carries the mic-side boost/EQ/dynamics - played to the output through a raw-mode stream, so
    /// the output-side processing is NOT applied on top. Returns whether the output got raw mode;
    /// a device without raw support falls back to a normal stream.
    /// </summary>
    public bool StartMonitor(MMDevice input, MMDevice output, double levelDb, bool allowRaw = true)
    {
        StopMonitor();
        try
        {
            monIn = new WasapiCapture(input, false, 10); // normal stream: after the mic's own processing
            // Short buffer that drops on overflow: keeps the delay from growing if the clocks drift.
            var buffer = new BufferedWaveProvider(monIn.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(150),
            };
            monIn.DataAvailable += (_, e) => buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            ISampleProvider source = buffer.ToSampleProvider();
            if (source.WaveFormat.Channels == 1) source = new MonoToStereoSampleProvider(source);
            monVolume = new VolumeSampleProvider(source);
            SetMonitorLevel(levelDb);

            monOut = new WasapiOut(output, AudioClientShareMode.Shared, true, 30);
            bool rawOut = allowRaw && RawMode.TryEnable(monOut);
            monOut.Init(monVolume);
            monIn.StartRecording();
            monOut.Play();
            return rawOut;
        }
        catch when (allowRaw)
        {
            return StartMonitor(input, output, levelDb, false);
        }
    }

    /// <summary>
    /// Keeps a silent stream open on the output, so the engine's output chain (where the monitored
    /// mic is mixed in) keeps running even while nothing else is playing.
    /// </summary>
    public void StartMonitorCarrier(MMDevice output)
    {
        StopMonitor();
        monOut = new WasapiOut(output, AudioClientShareMode.Shared, true, 50);
        monOut.Init(new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)));
        monOut.Play();
    }

    public void SetMonitorLevel(double db)
    {
        if (monVolume != null) monVolume.Volume = (float)Math.Pow(10, db / 20);
    }

    public void StopMonitor()
    {
        try { monIn?.StopRecording(); } catch { }
        monIn?.Dispose();
        monOut?.Stop();
        monOut?.Dispose();
        monIn = null; monOut = null; monVolume = null;
    }

    public void Dispose()
    {
        StopTone();
        StopMonitor();
        Out.Dispose();
        In.Dispose();
        devices.Dispose();
    }
}
