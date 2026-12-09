using System.Runtime.InteropServices;
using System.Drawing.Drawing2D;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using NAudio.CoreAudioApi;

namespace Overgain;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--engine") return EngineSetup.Run(args); // elevated helper mode
        // Build step: writes the exe icon (app.ico) from the same drawing the app uses at run time.
        if (args.Length > 1 && args[0] == "--make-icon") { File.WriteAllBytes(args[1], Logo.IcoBytes()); return 0; }
        if (args.Contains("--uninstall")) return Installer.Uninstall(args);
        // The distributed setup exe is this program: away from its install folder it installs itself.
        if (Installer.ShouldInstall) return Installer.RunSetup(args);
        Installer.EnsureContent();
        // One instance: the app lives in the tray, so a second launch just brings its window up.
        using var single = new Mutex(true, @"Local\Overgain.Single", out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(MainForm.ShowEventName).Set(); } catch { }
            return 0;
        }
        ApplicationConfiguration.Initialize();
        if (!WebViewRuntime.Present)
        {
            // Normally handled by setup; this covers a runtime that was removed later, or a copy run without setup.
            bool en = Installer.En;
            if (MessageBox.Show(en ? "Overgain needs Microsoft's WebView2 runtime to show its window. Install it now?"
                                   : "화면 표시에 Microsoft WebView2 런타임이 필요합니다. 지금 설치할까요?",
                    "Overgain", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return 1;
            try { WebViewRuntime.Install(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Overgain", MessageBoxButtons.OK, MessageBoxIcon.Warning); return 1; }
        }
        Application.Run(new MainForm(args.Contains("--background")));
        return 0;
    }
}

/// <summary>"Start with Windows": the per-user Run entry, kept in step with the saved setting.</summary>
static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Overgain";

    /// <param name="mode">"off", "background" (tray only) or "window" (open the dashboard).</param>
    public static void Apply(string? mode)
    {
        string exe = $"\"{Environment.ProcessPath}\"";
        string? want = mode switch { "background" => exe + " --background", "window" => exe, _ => null };
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        if (want == key.GetValue(Name) as string) return;
        if (want == null) key.DeleteValue(Name, false);
        else key.SetValue(Name, want);
    }
}

/// <summary>Window hosting the web UI; relays UI messages to the audio hub and the engine.</summary>
sealed class MainForm : Form
{
    static readonly Color Bg = Color.FromArgb(10, 10, 10);

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
    readonly System.Windows.Forms.Timer tick = new() { Interval = 33 };
    readonly AudioHub audio = new();
    Engine engine = new();
    bool setupBusy;
    string? setupError;
    readonly DynMeters dyn = new();
    bool monitorOn, engineMonitor;
    string? monitorTarget; // what the monitor was last set up for: device id + whether processing is on
    DynFrame[]? lastDyn;
    AppState state = AppState.Load();

    // The window is only the control panel: closing it hides it and the app stays in the tray,
    // where it keeps the engine pointed at the current devices.
    public const string ShowEventName = @"Local\Overgain.Show";
    readonly NotifyIcon tray = new() { Text = "Overgain" };
    readonly System.Windows.Forms.Timer watch = new() { Interval = 2000 };
    readonly TrayFlyout flyout;
    readonly System.Windows.Forms.Timer trayApply = new() { Interval = 90 };
    bool startHidden, quitting, toldAboutTray;
    string? boundKey; // the devices the engine was last pointed at

    // Updates: first look shortly after start, then hourly ticks (Updater.Due keeps it to once a day).
    readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 20_000 };
    UpdateInfo? update;
    string? updateError, toldUpdate;
    bool updateBusy, updateUpToDate;
    double updateProgress = -1; // download progress 0..1; -1 = not downloading

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public MainForm(bool background)
    {
        Text = "Overgain";
        Icon = Logo.Icon(new Size(32, 32));
        tray.Icon = Logo.Icon(SystemInformation.SmallIconSize);
        startHidden = background && state.SetupDone; // the first-run setup needs the window
        tray.Visible = true;
        flyout = new TrayFlyout(() => state, EngineStatus, TrayChanged, ShowWindow);
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) flyout.Toggle(Cursor.Position); };
        trayApply.Tick += (_, _) => ApplyTrayChange();
        if (Environment.GetEnvironmentVariable("OVERGAIN_FLYOUT_SHOT") is { } shot) flyout.SaveImage(shot);
        tray.ContextMenuStrip = new ContextMenuStrip
        {
            ShowImageMargin = false,
            BackColor = MenuBg,
            ForeColor = MenuText,
            Renderer = new ToolStripProfessionalRenderer(new MenuColors()),
        };
        tray.ContextMenuStrip.Opening += (_, _) => BuildTrayMenu();
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() =>
        {
            while (true)
            {
                showEvent.WaitOne();
                try { BeginInvoke(ShowWindow); } catch { return; }
            }
        }) { IsBackground = true }.Start();
        // The default device can change at any time (headset plugged in, ...): follow it.
        watch.Tick += (_, _) =>
        {
            if (setupBusy || DeviceKey() == boundKey) return;
            if (Visible && web.CoreWebView2 != null) { Bind(); SendInit(); }
            else ApplyEngine();
        };
        watch.Start();
        updateTimer.Tick += async (_, _) => await CheckUpdateAsync(false);
        updateTimer.Start();
        if (startHidden) ApplyEngine();
        BackColor = Bg;
        ClientSize = new Size(1280, 800);
        MinimumSize = new Size(1040, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(web);
        Load += async (_, _) => await InitAsync();
        tick.Tick += (_, _) =>
        {
            var d = lastDyn = dyn.Read();
            // What the engine itself saw, for the slots it is running on; null = draw from the device meter.
            var taps = d?.Select((f, slot) => f.Live ? dyn.Taps(slot) : null).ToArray();
            Post(new { type = "meter", @out = audio.Out.Snapshot(), @in = audio.In.Snapshot(), dyn = d, taps });
        };
        FormClosing += (_, e) =>
        {
            if (quitting || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            HideToTray();
        };
        FormClosed += (_, _) => { if (trayApply.Enabled) ApplyTrayChange(); flyout.Dispose(); tray.Visible = false; tray.Dispose(); dyn.SetMonitor(0); audio.Dispose(); dyn.Dispose(); };
    }

    static readonly Color MenuBg = Color.FromArgb(22, 22, 22), MenuText = Color.FromArgb(232, 230, 226);

    sealed class MenuColors : ProfessionalColorTable
    {
        static readonly Color Line = Color.FromArgb(58, 56, 54), Hover = Color.FromArgb(44, 43, 41);
        public override Color ToolStripDropDownBackground => MenuBg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
    }

    /// <summary>Right click on the tray icon: the conventional menu. The quick controls are the left-click flyout.</summary>
    void BuildTrayMenu()
    {
        bool en = state.Lang == "en";
        var items = tray.ContextMenuStrip!.Items;
        items.Clear();
        if (update != null && !updateBusy)
            items.Add(en ? $"Install update {update.Version}" : $"업데이트 {update.Version} 설치", null, (_, _) => { ShowWindow(); _ = InstallUpdateAsync(); });
        items.Add(en ? "Open control panel" : "제어판 열기", null, (_, _) => ShowWindow());
        items.Add(en ? "Support Overgain" : "후원하기", null, (_, _) => { ShowWindow(); Post(new { type = "donate" }); });
        items.Add(new ToolStripSeparator());
        items.Add(en ? "Quit" : "종료", null, (_, _) => { quitting = true; Close(); });
    }

    // Donation pages. The UI only names which one ("bmc" / "github"); the address never comes from it.
    const string BmcUrl = "https://buymeacoffee.com/cadev";
    /// <summary>GitHub Sponsors profile; null until the sponsors application is approved (the UI then shows it as coming soon).</summary>
    const string? SponsorsUrl = null;

    /// <summary>Opens the donation page in the default browser (fixed URL, never one sent by the UI).</summary>
    static void OpenSupport(string? via)
    {
        var url = via == "github" ? SponsorsUrl : BmcUrl;
        if (url != null) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }

    /// <summary>Automatic (daily, if enabled) or manual check for a newer release.</summary>
    async Task CheckUpdateAsync(bool manual)
    {
        updateTimer.Interval = 60 * 60 * 1000;
        if (updateBusy || !Updater.Configured || (!manual && (!state.UpdateCheck || !Updater.Due))) return;
        updateBusy = true;
        updateError = null;
        SendUpdate();
        try { update = await Updater.CheckAsync(); updateUpToDate = update == null; }
        catch { if (manual) updateError = "check"; } // an automatic check just tries again tomorrow
        updateBusy = false;
        SendUpdate();
        if (update != null && !Visible && toldUpdate != update.Version)
        {
            toldUpdate = update.Version;
            tray.ShowBalloonTip(4000, "Overgain", state.Lang == "en"
                ? $"Version {update.Version} is available. Right-click the tray icon to install."
                : $"새 버전 {update.Version}이 나왔습니다. 트레이 아이콘을 오른쪽 클릭해 설치하세요.", ToolTipIcon.None);
        }
    }

    /// <summary>Downloads and verifies the new setup, starts it in update mode and quits (it starts the app again).</summary>
    async Task InstallUpdateAsync()
    {
        if (update == null || updateBusy) return;
        updateBusy = true;
        updateError = null;
        updateProgress = 0;
        SendUpdate();
        try
        {
            var setup = await Updater.DownloadAsync(update, p => BeginInvoke(() => { updateProgress = p; SendUpdate(); }));
            Updater.Launch(setup);
            quitting = true;
            Close();
            return;
        }
        catch (Exception ex) { updateError = ex.Message; }
        updateBusy = false;
        updateProgress = -1;
        SendUpdate();
    }

    object UpdateState() => new
    {
        configured = Updater.Configured,
        current = Updater.Current,
        busy = updateBusy,
        progress = updateProgress,
        available = update?.Version,
        notes = update?.Notes,
        upToDate = updateUpToDate,
        error = updateError,
    };

    void SendUpdate() => Post(new { type = "update", update = UpdateState() });

    (string, Color) EngineStatus()
    {
        bool en = state.Lang == "en";
        bool unhooked = new[] { audio.Resolve(DataFlow.Render, state.Output.DeviceId), audio.Resolve(DataFlow.Capture, state.Input.DeviceId) }
            .Select(d => AudioHub.GuidOf(d?.ID)).OfType<string>().Any(g => !engine.Hooked.Contains(g));
        return !engine.Installed ? (en ? "Engine not installed" : "엔진 미설치", Color.FromArgb(239, 83, 80))
            : setupBusy ? (en ? "Connecting engine" : "엔진 연결 중", Color.FromArgb(139, 137, 133))
            : engine.PluginStale ? (en ? "Engine update needed" : "엔진 업데이트 필요", Color.FromArgb(255, 146, 51))
            : unhooked ? (en ? "Device not connected" : "장치 미연결", Color.FromArgb(255, 146, 51))
            : !state.Enabled ? (en ? "Engine disabled" : "엔진 비활성화됨", Color.FromArgb(139, 137, 133))
            : (en ? "Engine running" : "엔진 동작 중", Color.FromArgb(67, 195, 131));
    }

    /// <summary>
    /// A setting was changed from the tray: save, apply, and show it in the panel if that is open.
    /// Debounced, because a dragged slider would otherwise rewrite the engine config on every pixel.
    /// </summary>
    void TrayChanged() { trayApply.Stop(); trayApply.Start(); }

    void ApplyTrayChange()
    {
        trayApply.Stop();
        state.Save();
        if (Visible && web.CoreWebView2 != null) { Bind(); Post(new { type = "state", state }); }
        else ApplyEngine();
    }

    // Started with --background: stay out of sight until asked for.
    protected override void SetVisibleCore(bool value)
    {
        if (startHidden)
        {
            startHidden = false;
            if (!IsHandleCreated) CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    async void HideToTray()
    {
        // Cover the UI with the logo first and give it a moment to draw: the next time the window
        // appears, its first frame is the logo and not the panel.
        Post(new { type = "hidden" });
        await Task.Delay(90);
        Hide();
        // Nothing to draw: let go of the meters (and the mic) unless the mic is being monitored.
        if (!monitorOn)
        {
            tick.Stop();
            audio.StopTone();
            audio.Out.Stop();
            audio.In.Stop();
        }
        if (toldAboutTray) return;
        toldAboutTray = true;
        tray.ShowBalloonTip(3000, "Overgain", state.Lang == "en"
            ? "Still running. Left-click the tray icon for quick controls, right-click to quit."
            : "계속 실행 중입니다. 트레이 아이콘 왼쪽 클릭은 빠른 조작, 오른쪽 클릭은 종료입니다.", ToolTipIcon.None);
    }

    void ShowWindow()
    {
        bool wasHidden = !Visible;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        if (web.CoreWebView2 == null) return; // first show: the UI starts up and asks for everything itself
        Bind();
        SendInit();
        tick.Start();
        if (wasHidden) Post(new { type = "shown" }); // the UI greets with the logo
    }

    static void CreateDesktopShortcut()
    {
        var link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Overgain.lnk");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic shortcut = shell.CreateShortcut(link);
        shortcut.TargetPath = Environment.ProcessPath;
        shortcut.WorkingDirectory = AppContext.BaseDirectory;
        shortcut.Description = "Overgain";
        shortcut.Save();
    }

    string DeviceKey() =>
        $"{audio.Resolve(DataFlow.Render, state.Output.DeviceId)?.ID}|{audio.Resolve(DataFlow.Capture, state.Input.DeviceId)?.ID}";

    /// <summary>Pushes the settings to the engine without touching the meters (used while hidden).</summary>
    void ApplyEngine()
    {
        var o = audio.Resolve(DataFlow.Render, state.Output.DeviceId);
        var i = audio.Resolve(DataFlow.Capture, state.Input.DeviceId);
        boundKey = $"{o?.ID}|{i?.ID}";
        engine.Apply(state, AudioHub.GuidOf(o?.ID), AudioHub.GuidOf(i?.ID));
        AutoConnect(o, i);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // dark title bar
    }

    async Task InitAsync()
    {
        // Dev hook: OVERGAIN_DEVTOOLS_PORT exposes the UI to Chrome DevTools for inspection.
        var port = Environment.GetEnvironmentVariable("OVERGAIN_DEVTOOLS_PORT");
        var options = port == null ? null : new CoreWebView2EnvironmentOptions($"--remote-debugging-port={port}");
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppState.Dir, "WebView2"), options);
        await web.EnsureCoreWebView2Async(env);
        var core = web.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping("overgain.app",
            Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Allow);
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        // It is an app, not a web page: no F12 developer tools, no F5 reload, Ctrl+P print, Ctrl+F find...
        core.Settings.AreDevToolsEnabled = port != null;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.WebMessageReceived += OnMessage;
        core.Navigate("https://overgain.app/index.html");
    }

    void Post(object message) =>
        web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, AppState.Json));

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var msg = doc.RootElement;
        try
        {
            switch (msg.GetProperty("type").GetString())
            {
                case "ready":
                case "refresh":
                    if (msg.GetProperty("type").GetString() == "refresh") setupError = null;
                    Bind();
                    SendInit();
                    tick.Start();
                    break;
                case "state":
                    state = msg.GetProperty("state").Deserialize<AppState>(AppState.Json) ?? state;
                    state.Save();
                    Autostart.Apply(state.Autostart);
                    flyout.Sync();
                    Bind();
                    SendEngine();
                    break;
                case "monitor": // on/off is not saved: never start feeding the mic to the speakers on launch
                    monitorOn = msg.GetProperty("on").GetBoolean();
                    try { ApplyMonitor(); }
                    catch { monitorOn = false; ApplyMonitor(); throw; }
                    break;
                case "soundPanel": // the classic Sound dialog; tab 0 = playback, 1 = recording
                    int tab = msg.GetProperty("tab").GetInt32() == 1 ? 1 : 0;
                    System.Diagnostics.Process.Start("rundll32.exe", $"shell32.dll,Control_RunDLL mmsys.cpl,,{tab}");
                    break;
                case "engineSetup":
                    _ = SetupEngineAsync(msg.GetProperty("action").GetString() switch { "remove" => "remove", "reinstall" => "reinstall", _ => "install" });
                    break;
                case "support":
                    OpenSupport(msg.TryGetProperty("via", out var via) ? via.GetString() : null);
                    break;
                case "shortcut":
                    CreateDesktopShortcut();
                    break;
                case "updateCheck":
                    _ = CheckUpdateAsync(true);
                    break;
                case "updateInstall":
                    _ = InstallUpdateAsync();
                    break;
                case "tone":
                    var kind = msg.GetProperty("kind").GetString() ?? "off";
                    var dev = audio.Resolve(DataFlow.Render, state.Output.DeviceId);
                    if (kind == "off" || dev == null) audio.StopTone();
                    else audio.PlayTone(dev, kind);
                    break;
            }
        }
        catch (Exception ex) { Post(new { type = "error", message = ex.Message }); }
    }

    /// <summary>Points the meters at the selected devices and pushes the settings to the engine.</summary>
    void Bind()
    {
        var o = audio.Resolve(DataFlow.Render, state.Output.DeviceId);
        var i = audio.Resolve(DataFlow.Capture, state.Input.DeviceId);
        boundKey = $"{o?.ID}|{i?.ID}";
        bool moved = Retarget(audio.Out, o) | Retarget(audio.In, i);
        if (monitorOn && (moved || monitorTarget != MonitorKey(o))) ApplyMonitor();
        audio.SetMonitorLevel(state.MonitorDb);
        if (engineMonitor) dyn.SetMonitor(Math.Pow(10, state.MonitorDb / 20));
        engine.Apply(state, AudioHub.GuidOf(o?.ID), AudioHub.GuidOf(i?.ID));
        AutoConnect(o, i);
    }

    readonly HashSet<string> autoTried = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A selected device the engine is not attached to (new headset, changed default, ...) gets
    /// attached right away instead of asking the user to go find a button. Attaching needs
    /// administrator rights, so this is one UAC prompt - tried once per device per run, so a
    /// declined prompt does not come back until the app restarts or the user retries.
    /// </summary>
    void AutoConnect(MMDevice? o, MMDevice? i)
    {
        if (setupBusy || !state.SetupDone || !engine.Installed || !EngineSetup.HelperPresent) return;
        var missing = new[] { o, i }.Select(d => AudioHub.GuidOf(d?.ID)).OfType<string>()
            .Where(g => !engine.Hooked.Contains(g) && autoTried.Add(g)).ToArray();
        if (missing.Length > 0) BeginInvoke(() => _ = SetupEngineAsync("install"));
    }

    /// <summary>Returns true when the meter was pointed at a different device.</summary>
    static bool Retarget(Meter meter, MMDevice? dev)
    {
        if (meter.DeviceId == dev?.ID) return false;
        if (dev == null) meter.Stop();
        else meter.Start(dev);
        return true;
    }

    void ApplyMonitor()
    {
        var o = audio.Resolve(DataFlow.Render, state.Output.DeviceId);
        var i = audio.Resolve(DataFlow.Capture, state.Input.DeviceId);
        var m = MonitorDevice(o);
        monitorTarget = MonitorKey(o);
        // Three ways, all carrying the mic's own processing:
        //  "device" - an app-side loop to a separate playback device, which has no output processing of ours;
        //  "engine" - on the output device itself, mixed in inside the engine after the output's processing;
        //  "plain"  - on the output device without a current engine: the output's processing applies too.
        bool separate = m != null && m.ID != o?.ID;
        // The input chain runs whenever the engine is on the mic (our meter keeps it captured); the output
        // chain only runs while something plays, so engine mode brings its own silent stream.
        string? og = AudioHub.GuidOf(o?.ID);
        engineMonitor = monitorOn && !separate && o != null && !engine.PluginStale && state.Enabled
            && og != null && engine.Hooked.Contains(og) && lastDyn is [_, { Live: true }];
        dyn.SetMonitor(engineMonitor ? Math.Pow(10, state.MonitorDb / 20) : 0);
        string mode = engineMonitor ? "engine" : separate ? "device" : "plain";
        if (engineMonitor) audio.StartMonitorCarrier(o!);
        else if (monitorOn && m != null && i != null) audio.StartMonitor(i, m, state.MonitorDb);
        else { audio.StopMonitor(); monitorOn = false; }
        Post(new { type = "monitor", on = monitorOn, mode });
    }

    string MonitorKey(MMDevice? output) => $"{MonitorDevice(output)?.ID}|{state.Enabled}";

    MMDevice? MonitorDevice(MMDevice? output) =>
        state.MonitorDeviceId == null ? output : audio.Resolve(DataFlow.Render, state.MonitorDeviceId) ?? output;

    /// <summary>Installs the bundled engine / attaches it to the selected devices (or removes it), elevated.</summary>
    async Task SetupEngineAsync(string action)
    {
        if (setupBusy) return;
        var guids = new[] { DataFlow.Render, DataFlow.Capture }
            .Select(f => AudioHub.GuidOf(audio.Resolve(f, f == DataFlow.Render ? state.Output.DeviceId : state.Input.DeviceId)?.ID))
            .OfType<string>().ToArray();
        setupBusy = true;
        SendEngine();
        // The audio service restarts underneath us: let go of every stream first, reopen after.
        monitorOn = false;
        dyn.SetMonitor(0);
        audio.StopMonitor();
        audio.StopTone();
        audio.Out.Stop();
        audio.In.Stop();
        setupError = await Task.Run(() => EngineSetup.Elevate(action, guids));
        setupBusy = false;
        engine = new Engine();
        Bind();
        SendInit();
        Post(new { type = "monitor", on = false, mode = "engine" });
    }

    object EngineInfo() => new
    {
        bundled = EngineSetup.Bundled,
        helper = EngineSetup.HelperPresent,
        owned = EngineSetup.Owned,
        busy = setupBusy,
        stale = engine.PluginStale,
        installed = engine.Installed,
        canWrite = engine.CanWrite,
        plugin = engine.PluginReady,
        configDir = engine.ConfigDir,
        hooked = engine.Hooked,
        error = setupError ?? engine.LastError,
    };

    void SendEngine() => Post(new { type = "engine", engine = EngineInfo() });

    void SendInit() => Post(new
    {
        type = "init",
        state,
        engine = EngineInfo(),
        freqs = Engine.EqFreqs,
        defaults = new { output = Channel.Default(false), input = Channel.Default(true) },
        sponsors = SponsorsUrl != null,
        update = UpdateState(),
        q = Engine.EqQ,
        devices = new { output = audio.List(DataFlow.Render), input = audio.List(DataFlow.Capture) },
    });
}
