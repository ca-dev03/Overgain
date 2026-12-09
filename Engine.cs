using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Overgain;

/// <summary>
/// The processing engine is Equalizer APO: it runs inside the Windows audio service on the
/// real device, so no virtual device is needed. This class detects it, installs our dynamics
/// plugin into its VSTPlugins folder, and writes its config.
/// </summary>
sealed class Engine
{
    public static readonly int[] EqFreqs = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public const double EqQ = 1.41;
    const string FileName = "overgain.txt";
    const string PluginFile = "OvergainDyn.dll";

    readonly string? installPath;
    readonly bool overridden;

    public bool Installed { get; }
    public string? ConfigDir { get; }
    /// <summary>Device GUIDs Equalizer APO is attached to (chosen in its Configurator).</summary>
    public HashSet<string> Hooked { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CanWrite => ConfigDir != null && Directory.Exists(ConfigDir);
    /// <summary>True when the plugin sits where Equalizer APO resolves relative Library paths.</summary>
    public bool PluginReady { get; private set; }
    /// <summary>The installed plugin differs from the one shipped with this app; replacing it needs admin rights.</summary>
    public bool PluginStale { get; private set; }
    public string? LastError { get; private set; }

    public Engine()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO");
        installPath = key?.GetValue("InstallPath") as string;
        Installed = installPath != null && File.Exists(Path.Combine(installPath, "EqualizerAPO.dll"));
        using var child = key?.OpenSubKey("Child APOs");
        foreach (var g in child?.GetSubKeyNames() ?? []) Hooked.Add(g);

        // Dev override so the config writer can be exercised without touching a real install.
        var over = Environment.GetEnvironmentVariable("OVERGAIN_CONFIG_DIR");
        overridden = over != null;
        ConfigDir = over ?? (Installed ? key?.GetValue("ConfigPath") as string : null);
        InstallPlugin();
    }

    /// <summary>Copies the plugin next to Equalizer APO (the audio service cannot read user folders).</summary>
    void InstallPlugin()
    {
        if (overridden) { PluginReady = true; return; }
        if (!Installed) return;
        var src = Path.Combine(AppContext.BaseDirectory, PluginFile);
        var dst = Path.Combine(installPath!, "VSTPlugins", PluginFile);
        // Compared by content, not file times: copying, moving or unzipping the app changes those.
        bool differs = File.Exists(src) && (!File.Exists(dst) || new FileInfo(src).Length != new FileInfo(dst).Length
            || !File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst)));
        try
        {
            if (differs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, true);
                differs = false;
            }
        }
        catch { } // normal without admin rights or while the audio service has it loaded: reinstall updates it
        PluginReady = File.Exists(dst);
        PluginStale = PluginReady && differs;
    }

    /// <param name="legacy">The installed plugin predates auto level: leave out the parameters it does not know.</param>
    public static string Build(AppState s, string? outGuid, string? inGuid, bool plugin, bool legacy = false)
    {
        var sb = new StringBuilder("# Overgain - generated file, edits are overwritten.\n");
        if (!s.Enabled) return sb.ToString();
        Section(sb, s.Output, outGuid, 0, plugin, legacy);
        Section(sb, s.Input, inGuid, 1, plugin, legacy);
        return sb.ToString();
    }

    // Order matters: gate and auto level see the untouched signal, limiter sees the result of boost and EQ.
    static void Section(StringBuilder sb, Channel c, string? guid, int slot, bool plugin, bool legacy)
    {
        if (guid == null) return;
        var inv = CultureInfo.InvariantCulture;
        static int B(bool b) => b ? 1 : 0;
        sb.Append(inv, $"Device: {guid}\n");
        if (plugin)
        {
            sb.Append(inv, $"VSTPlugin: Library {PluginFile} Slot {slot} Role 0 GateOn {B(c.Gate.On)} GateOpen {c.Gate.Open:0.##} GateClose {c.Gate.Close:0.##} GateAttack {c.Gate.Attack:0.##} GateHold {c.Gate.Hold:0.##} GateRelease {c.Gate.Release:0.##} GateRange {c.Gate.Range:0.##}");
            if (!legacy) sb.Append(inv, $" GateTilt {c.Gate.Tilt:0.##} AgcOn {B(c.Agc.On)} AgcTarget {c.Agc.Target:0.##} AgcMax {c.Agc.Max:0.##} AgcSpeed {c.Agc.Speed:0.##}");
            sb.Append('\n');
        }
        sb.Append(inv, $"Preamp: {c.BoostDb:0.##} dB\n");
        for (int i = 0; c.EqOn && i < EqFreqs.Length && i < c.Eq.Length; i++)
            if (c.Eq[i] != 0)
                sb.Append(inv, $"Filter: ON PK Fc {EqFreqs[i]} Hz Gain {c.Eq[i]:0.##} dB Q {EqQ:0.##}\n");
        if (plugin)
            sb.Append(inv, $"VSTPlugin: Library {PluginFile} Slot {slot} Role 1 CompOn {B(c.Comp.On)} CompThreshold {c.Comp.Threshold:0.##} CompRatio {c.Comp.Ratio:0.##} CompAttack {c.Comp.Attack:0.##} CompRelease {c.Comp.Release:0.##} CompMakeup {c.Comp.Makeup:0.##} LimOn {B(c.Lim.On)} LimCeiling {c.Lim.Ceiling:0.##} LimRelease {c.Lim.Release:0.##}\n");
        // Last on the output: mixes in the monitored mic, so it skips the output's own processing.
        if (plugin && !legacy && slot == 0)
            sb.Append(inv, $"VSTPlugin: Library {PluginFile} Slot 0 Role 2\n");
    }

    /// <summary>Writes our file and makes sure config.txt includes it (backing config.txt up once).</summary>
    public void Apply(AppState s, string? outGuid, string? inGuid)
    {
        if (!CanWrite) return;
        try
        {
            File.WriteAllText(Path.Combine(ConfigDir!, FileName), Build(s, outGuid, inGuid, PluginReady, PluginStale));

            var main = Path.Combine(ConfigDir!, "config.txt");
            var text = File.Exists(main) ? File.ReadAllText(main) : "";
            if (text.Contains($"Include: {FileName}", StringComparison.OrdinalIgnoreCase)) return;
            var backup = main + ".overgain-backup";
            if (File.Exists(main) && !File.Exists(backup)) File.Copy(main, backup);
            File.AppendAllText(main, $"\nDevice: all\nInclude: {FileName}\n");
        }
        catch (Exception ex) { LastError = ex.Message; }
    }
}
