using System.Text.Json;

namespace Overgain;

// Dynamics settings; units match the OvergainDyn plugin parameters (dB, ms).
sealed class Gate
{
    public bool On { get; set; }
    public double Open { get; set; } = -45;
    public double Close { get; set; } = -50;
    public double Attack { get; set; } = 2;
    public double Hold { get; set; } = 150;
    public double Release { get; set; } = 200;
    public double Range { get; set; } = -60;
    /// <summary>Minimum high/low band tilt (dB) for a sound to count as the user's own voice; -60 = not tested.</summary>
    public double Tilt { get; set; } = -60;
}

/// <summary>Auto level: rides the gain so the voice lands on Target (dB RMS) wherever the mic sits.</summary>
sealed class Agc
{
    public bool On { get; set; }
    public double Target { get; set; } = -20;
    public double Max { get; set; } = 18;
    public double Speed { get; set; } = 800;
}

sealed class Comp
{
    public bool On { get; set; }
    public double Threshold { get; set; } = -18;
    public double Ratio { get; set; } = 3;
    public double Attack { get; set; } = 10;
    public double Release { get; set; } = 120;
    public double Makeup { get; set; }
}

sealed class Limiter
{
    public bool On { get; set; } = true; // on by default: it is what makes boosting safe
    public double Ceiling { get; set; } = -1;
    public double Release { get; set; } = 80;
}

/// <summary>One side (output or input): which device, how much boost, EQ gains, dynamics.</summary>
sealed class Channel
{
    public Gate Gate { get; set; } = new();
    public Agc Agc { get; set; } = new();
    public Comp Comp { get; set; } = new();
    public Limiter Lim { get; set; } = new();
    /// <summary>null/empty = follow the system default device.</summary>
    public string? DeviceId { get; set; }
    public double BoostDb { get; set; }
    public bool EqOn { get; set; } = true;
    public double[] Eq { get; set; } = new double[Engine.EqFreqs.Length];
    /// <summary>Dashboard graph for this side: "level" (history with thresholds) or "spec" (live spectrum).</summary>
    public string View { get; set; } = "level";

    /// <summary>
    /// The recommended starting point for a side - what a new install runs with and what "reset"
    /// on the dynamics page returns to. Both sides: limiter on at -1 dB, which is what makes
    /// boosting safe. The mic additionally gets a gentle noise gate (on) and voice-tuned values
    /// for the stages that start switched off.
    /// </summary>
    public static Channel Default(bool input) => !input ? new() : new()
    {
        // Opens for normal speech, lets word endings ring out (hold), and only turns the room
        // down by 30 dB instead of cutting to silence, so a misjudged gate is not a dropped word.
        Gate = new() { On = true, Open = -45, Close = -51, Attack = 2, Hold = 250, Release = 200, Range = -30 },
        Comp = new() { Threshold = -20, Ratio = 3, Attack = 5, Release = 150 },
    };
}

sealed class AppState
{
    public bool Enabled { get; set; } = true;
    /// <summary>Level of the mic-monitoring path. Whether it is on is deliberately not saved.</summary>
    public double MonitorDb { get; set; }
    /// <summary>Playback device for mic monitoring; null = the selected output device.</summary>
    public string? MonitorDeviceId { get; set; }
    /// <summary>Start with Windows: "off", "background" (tray only) or "window" (open the dashboard).</summary>
    public string Autostart { get; set; } = "off";
    /// <summary>UI language ("ko"/"en"); null until chosen in the first-run setup.</summary>
    public string? Lang { get; set; }
    /// <summary>Colour theme id ("sky", "ember", "lavender", "mono"); null = the default, "sky". See Theme.cs.</summary>
    public string? Theme { get; set; }
    /// <summary>False until the first-run setup (language, devices, engine) has been completed.</summary>
    public bool SetupDone { get; set; }
    /// <summary>Check for a new version once a day (sends only the app version).</summary>
    public bool UpdateCheck { get; set; } = true;
    public Channel Output { get; set; } = Channel.Default(false);
    public Channel Input { get; set; } = Channel.Default(true);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Overgain");
    static string File_ => Path.Combine(Dir, "state.json");

    public static AppState Load()
    {
        try { return JsonSerializer.Deserialize<AppState>(File.ReadAllText(File_), Json) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(File_, JsonSerializer.Serialize(this, Json));
    }
}
