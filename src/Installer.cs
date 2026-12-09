using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using Microsoft.Win32;

namespace Overgain;

/// <summary>
/// The distributed OvergainSetup.exe is the app itself, published as one self-contained file with
/// the rest of its files (ui/, engine/, the plugin) embedded as payload.zip. Started from anywhere
/// but the install folder it offers to install: copies itself there, unpacks the payload, adds a
/// Start menu entry and an "Apps" uninstall entry, installs the audio engine on a PC that has none
/// or replaces an outdated plugin in its own engine, and starts the installed copy. It installs
/// for the whole PC under Program Files, so setup and uninstall ask for administrator rights
/// once (they restart themselves elevated); the app itself then runs without them.
/// A normal development build has no payload and never takes this path.
/// </summary>
static class Installer
{
    const string Payload = "payload.zip", UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
    // Dev/test hook: OVERGAIN_INSTALL_TEST=<folder> keeps a trial install inside that folder
    // (program files, Start menu shortcut) and under its own per-user uninstall entry - no admin rights.
    const string Child = "--elevated-child";
    const string NoEngine = "--no-engine"; // updates leave the audio engine as it is
    static readonly string? TestRoot = Environment.GetEnvironmentVariable("OVERGAIN_INSTALL_TEST");
    static string AppId => TestRoot == null ? "Overgain" : "Overgain-test";

    public static string InstallDir => TestRoot != null ? Path.Combine(TestRoot, "app")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CA_DEV", "Overgain");
    static string InstalledExe => Path.Combine(InstallDir, "Overgain.exe");
    static string StartMenuLink => TestRoot != null ? Path.Combine(TestRoot, "Overgain.lnk")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Overgain.lnk");
    static RegistryKey RegRoot => TestRoot != null ? Registry.CurrentUser : Registry.LocalMachine;
    static bool NeedsAdmin => TestRoot == null && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>Runs this exe again with administrator rights (one UAC prompt) and waits. 1 = declined.</summary>
    static int RunElevated(IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception) { return 1; }
    }
    static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Overgain.lnk");

    static bool HasPayload => typeof(Installer).Assembly.GetManifestResourceInfo(Payload) != null;
    static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    static bool IsInstalledCopy => Same(AppContext.BaseDirectory, InstallDir);
    internal static string Version => typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0";

    /// <summary>True when this run should install instead of starting the app.</summary>
    public static bool ShouldInstall => HasPayload && !IsInstalledCopy;

    /// <summary>What is on this PC already: the version in the Apps entry, if its program file is still there.</summary>
    public static string? InstalledVersion
    {
        get
        {
            if (!File.Exists(InstalledExe)) return null;
            using var key = RegRoot.OpenSubKey(UninstallKey + AppId);
            return key?.GetValue("DisplayVersion") as string ?? "?";
        }
    }

    /// <summary>-1 = the installed copy is older than this setup, 0 = same, 1 = newer (unreadable counts as older).</summary>
    public static int CompareInstalled(string installed) =>
        System.Version.TryParse(installed, out var a) && System.Version.TryParse(Version, out var b) ? a.CompareTo(b) : -1;

    /// <summary>The installed app is running right now (setup will close it).</summary>
    public static bool InstalledRunning => Process.GetProcessesByName("Overgain").Any(p =>
    {
        try { return p.Id != Environment.ProcessId && p.MainModule?.FileName is { } f && Same(f, InstalledExe); }
        catch { return false; }
    });

    /// <summary>
    /// Setup. Interactive: the window (<see cref="SetupForm"/>) runs as the normal user and asks for
    /// administrator rights only for the copy step, so the app it starts and the donation page it
    /// opens never run elevated. <c>--silent</c>: no window. <c>--update</c> (started by the app's
    /// updater, which has just quit) = silent, and the app is started again afterwards even if the
    /// UAC prompt was declined, so it never just disappears.
    /// </summary>
    public static int RunSetup(string[] args)
    {
        if (args.Contains(Child)) return Worker(args);
        bool update = args.Contains("--update"), silent = update || args.Contains("--silent");
        if (silent)
        {
            int code;
            if (NeedsAdmin) code = RunElevated(update ? [Child, NoEngine] : [Child]);
            else try { Install(null, engine: !update); code = 0; } catch (Exception ex) { Console.Error.WriteLine(ex.Message); code = 1; }
            if (update && File.Exists(InstalledExe)) Launch();
            return code;
        }
        ApplicationConfiguration.Initialize();
        using var form = new SetupForm(Version, InstallDir, InstalledVersion);
        Application.Run(form);
        if (form.StartApp && TestRoot == null) Launch(); // a trial install never starts (it would write a Run entry)
        return form.Result;
    }

    static void Launch() => Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });

    /// <summary>The elevated copy: installs and reports progress ("0.42") or an error ("!message") through a file.</summary>
    static int Worker(string[] args)
    {
        int i = Array.IndexOf(args, "--progress");
        string? file = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        void Report(string text) { if (file != null) try { File.WriteAllText(file, text); } catch { } }
        try
        {
            Install(p => Report(p.ToString(CultureInfo.InvariantCulture)), engine: !args.Contains(NoEngine));
            return 0;
        }
        catch (Exception ex) { Report("!" + ex.Message); return 1; }
    }

    /// <summary>Install, from the setup window: in this process when it may write there, else in an elevated copy.</summary>
    public static void InstallInteractive(Action<double> progress)
    {
        if (!NeedsAdmin) { Install(progress); return; }
        string file = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in new[] { Child, "--progress", file }) psi.ArgumentList.Add(a);
            Process p;
            try { p = Process.Start(psi)!; }
            catch (Win32Exception) { throw new InvalidOperationException(L.T("setup.declined")); }
            string Read() { try { return File.ReadAllText(file); } catch { return ""; } }
            using (p)
            {
                while (!p.WaitForExit(100))
                    if (double.TryParse(Read(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) progress(v);
                if (p.ExitCode != 0)
                    throw new InvalidOperationException(Read() is { } t && t.StartsWith('!') ? t[1..] : L.T("setup.failed"));
            }
        }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>Removal from the setup window: the installed copy's own uninstall (it asks about the engine and elevates). True = removed.</summary>
    public static bool UninstallInteractive()
    {
        using var p = Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = false, ArgumentList = { "--uninstall", "--confirmed" } })!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    static void Install(Action<double>? progress, bool engine = true)
    {
        if (!WebViewRuntime.Present) WebViewRuntime.Install(); // first: needs the internet, so fail before anything is copied
        progress?.Invoke(0.05);
        StopRunning();
        Directory.CreateDirectory(InstallDir);
        File.Copy(Environment.ProcessPath!, InstalledExe, true);
        progress?.Invoke(0.35);
        Unpack(p => progress?.Invoke(0.35 + 0.5 * p));
        Shortcut(StartMenuLink);
        using (var key = RegRoot.CreateSubKey(UninstallKey + AppId))
        {
            key.SetValue("DisplayName", "Overgain");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "CA-DEV");
            key.SetValue("DisplayIcon", InstalledExe);
            key.SetValue("InstallLocation", InstallDir);
            key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long kb = new DirectoryInfo(InstallDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024;
            key.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
        }
        progress?.Invoke(0.85);
        if (TestRoot == null)
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO");
            var dir = key?.GetValue("InstallPath") as string;
            if (dir == null || !File.Exists(Path.Combine(dir, "EqualizerAPO.dll")))
            {
                // A PC without Equalizer APO: install the bundled one on the default speaker and mic, so the
                // app works right away (the first-run setup can attach other devices). Not on updates.
                if (engine) RunEngine("install", DefaultDeviceGuids());
            }
            else if (EngineSetup.Owned && PluginDiffers(Path.Combine(dir, "VSTPlugins", "OvergainDyn.dll")))
            {
                // Our engine with an older plugin: replace it now (same rights), on the devices it is attached to,
                // instead of leaving "engine update needed" for the user.
                using var child = key!.OpenSubKey("Child APOs");
                RunEngine("reinstall", child?.GetSubKeyNames() ?? []);
            }
        }
        progress?.Invoke(1);
    }

    static bool PluginDiffers(string installed)
    {
        var shipped = Path.Combine(InstallDir, "OvergainDyn.dll");
        return File.Exists(shipped) && (!File.Exists(installed)
            || !File.ReadAllBytes(shipped).AsSpan().SequenceEqual(File.ReadAllBytes(installed)));
    }

    static IEnumerable<string> DefaultDeviceGuids()
    {
        using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        return new[] { NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DataFlow.Capture }
            .Select(f => { try { return AudioHub.GuidOf(devices.GetDefaultAudioEndpoint(f, NAudio.CoreAudioApi.Role.Multimedia).ID); } catch { return null; } })
            .OfType<string>().ToArray();
    }

    /// <summary>
    /// Engine work during setup: runs the installed copy (it has the engine files) with these same rights.
    /// A failure does not fail the install; the app then shows the engine state and offers the fix itself.
    /// </summary>
    static void RunEngine(string action, IEnumerable<string> guids)
    {
        var log = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "--engine", action, log }.Concat(guids)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
        }
        catch { }
        finally { try { File.Delete(log); } catch { } }
    }

    /// <summary>The installed copy lost its files (or was updated by hand): put them back.</summary>
    public static void EnsureContent()
    {
        try { if (HasPayload && IsInstalledCopy && !File.Exists(Path.Combine(InstallDir, "ui", "index.html"))) Unpack(null); }
        catch { } // no write access without admin rights: running setup again repairs it
    }

    static void Unpack(Action<double>? progress)
    {
        using var zip = new ZipArchive(typeof(Installer).Assembly.GetManifestResourceStream(Payload)!);
        string root = Path.GetFullPath(InstallDir) + Path.DirectorySeparatorChar;
        int done = 0;
        foreach (var entry in zip.Entries)
        {
            string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // never write outside the install folder
            if (entry.FullName.EndsWith('/')) Directory.CreateDirectory(target);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }
            progress?.Invoke(++done / (double)zip.Entries.Count);
        }
    }

    static void Shortcut(string link)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic shortcut = shell.CreateShortcut(link);
        shortcut.TargetPath = InstalledExe;
        shortcut.WorkingDirectory = InstallDir;
        shortcut.Description = "Overgain";
        shortcut.Save();
    }

    /// <summary>Ends copies of the app running from the install folder, so its files can be replaced or removed.</summary>
    static void StopRunning()
    {
        foreach (var p in Process.GetProcessesByName("Overgain"))
            try
            {
                if (p.Id == Environment.ProcessId || p.MainModule?.FileName is not { } file || !Same(file, InstalledExe)) continue;
                p.Kill();
                p.WaitForExit(5000);
            }
            catch { }
    }

    /// <summary>`Overgain.exe --uninstall`, started from Windows' Apps list.</summary>
    public static int Uninstall(string[] args)
    {
        if (!IsInstalledCopy) return 1;
        bool silent = args.Contains("--silent"), engine = args.Contains("--with-engine");
        // --confirmed: the setup window already asked.
        if (!silent && !args.Contains("--confirmed") && MessageBox.Show(L.T("un.confirm"), "Overgain",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 1;
        // The audio engine keeps working without the app; only take out the one this app installed, and only if wanted.
        if (!silent && TestRoot == null && EngineSetup.Owned) engine = MessageBox.Show(
                L.T("un.engine"), "Overgain", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        if (TestRoot == null)
        {
            // This user's own traces, removed before elevating (the elevated copy may be another account).
            Autostart.Apply("off");
            try { File.Delete(DesktopLink); } catch { }
            if (engine)
            {
                // Full removal: the settings go too (the app must be closed first, its WebView2 data is in there).
                StopRunning();
                for (int i = 0; i < 10 && Directory.Exists(AppState.Dir); i++)
                    try { Directory.Delete(AppState.Dir, true); } catch { Thread.Sleep(300); }
            }
            // Settings stay, but a later install starts with the first-run setup again (devices, engine).
            else try { var s = AppState.Load(); if (s.SetupDone) { s.SetupDone = false; s.Save(); } } catch { }
        }
        if (NeedsAdmin) return RunElevated(engine ? ["--uninstall", "--silent", "--with-engine"] : ["--uninstall", "--silent"]);
        StopRunning();
        if (engine) EngineSetup.Elevate("remove", []);
        try { File.Delete(StartMenuLink); } catch { }
        RegRoot.DeleteSubKeyTree(UninstallKey + AppId, false);
        // A running program cannot delete itself: a short-lived helper removes the folder once this has exited.
        // Settings in %AppData%\Overgain: deleted with the engine, else kept (only SetupDone cleared), above.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        return 0;
    }
}

/// <summary>
/// The setup window. Fresh PC: install. Already installed: update / repair / install an older
/// version, or remove. Ends on a page with a thank-you, the donation link and "Start Overgain".
/// </summary>
sealed class SetupForm : Form
{
    static readonly Color Bg = Color.FromArgb(10, 10, 10), Line2 = Color.FromArgb(58, 56, 54), Text_ = Color.FromArgb(232, 230, 226), Mute = Color.FromArgb(139, 137, 133);
    const int W = 520, H = 340, Pad = 36;

    enum Page { Choose, Working, Done, Removed }
    enum Kind { Install, Update, Repair, Older }

    readonly bool runtime = WebViewRuntime.Present, running = Installer.InstalledRunning;
    readonly string version, dir;
    readonly string? installed;
    readonly Kind kind;
    readonly Button go = new(), cancel = new(), donate = new();
    readonly RadioButton keep = new(), remove = new();
    readonly CheckBox start = new();
    Page page = Page.Choose;
    double progress;
    string? error;

    /// <summary>Setup's exit code: 0 = installed or removed, 1 = cancelled or failed.</summary>
    public int Result { get; private set; } = 1;
    public bool StartApp => page == Page.Done && start.Checked;

    public SetupForm(string version, string dir, string? installed)
    {
        (this.version, this.dir, this.installed) = (version, dir, installed);
        kind = installed == null ? Kind.Install : Installer.CompareInstalled(installed) switch { < 0 => Kind.Update, 0 => Kind.Repair, _ => Kind.Older };
        Text = L.T("setup.title");
        Icon = Logo.Icon(new Size(32, 32));
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(W, H);
        BackColor = Bg;
        ForeColor = Text_;
        DoubleBuffered = true;
        Font = new Font("Segoe UI", 9.5f);

        Style(go, "", true);
        Style(cancel, L.T("setup.cancel"), false);
        go.SetBounds(W - Pad - 120, H - 30 - 34, 120, 34);
        cancel.SetBounds(W - Pad - 120 - 10 - 96, H - 30 - 34, 96, 34);
        go.Click += async (_, _) => await Go();
        cancel.Click += (_, _) => Close();

        // Already installed: what to do with it.
        keep.Text = kind switch { Kind.Update => L.T("setup.opt.update", version), Kind.Repair => L.T("setup.opt.repair"), _ => L.T("setup.opt.older", version) };
        remove.Text = L.T("setup.opt.remove");
        foreach (var r in new[] { keep, remove }) { r.FlatStyle = FlatStyle.Flat; r.ForeColor = Text_; r.AutoSize = true; r.Cursor = Cursors.Hand; r.CheckedChanged += (_, _) => Refresh_(); }
        keep.Location = new Point(Pad, 176);
        remove.Location = new Point(Pad, 204);
        keep.Checked = true;

        // Last page.
        Style(donate, L.T("setup.donate"), false);
        donate.FlatAppearance.BorderColor = Logo.Accent;
        donate.ForeColor = Logo.Accent;
        donate.SetBounds(Pad, 196, 150, 34);
        donate.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(MainForm.BmcUrl) { UseShellExecute = true }); } catch { } };
        start.Text = L.T("setup.launch");
        start.FlatStyle = FlatStyle.Flat;
        start.ForeColor = Text_;
        start.AutoSize = true;
        start.Checked = true;
        start.Cursor = Cursors.Hand;
        start.Location = new Point(Pad, H - 30 - 26);

        Controls.AddRange([go, cancel, keep, remove, donate, start]);
        AcceptButton = go;
        CancelButton = cancel;
        Refresh_();
    }

    static void Style(Button b, string text, bool primary)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = primary ? Logo.Accent : Line2;
        b.BackColor = primary ? Logo.Accent : Bg;
        b.ForeColor = primary ? Bg : Mute;
        b.Cursor = Cursors.Hand;
    }

    /// <summary>Dev hook (`Overgain.exe --setup-shots &lt;dir&gt; [lang]`): every page as PNG, nothing installed.</summary>
    public static void SaveShots(string dir, string? lang)
    {
        L.Use(lang);
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(dir);
        var cases = new (string Name, string? Installed, Page Page, bool Remove)[]
        {
            ("1-fresh", null, Page.Choose, false), ("2-update", "0.0.9", Page.Choose, false),
            ("3-repair", Installer.Version, Page.Choose, false), ("4-older", "9.9.9", Page.Choose, false),
            ("5-remove", Installer.Version, Page.Choose, true), ("6-working", "0.0.9", Page.Working, false),
            ("7-done-update", "0.0.9", Page.Done, false), ("8-done-install", null, Page.Done, false),
            ("9-removed", Installer.Version, Page.Removed, false),
        };
        foreach (var c in cases)
        {
            using var f = new SetupForm(Installer.Version, Installer.InstallDir, c.Installed) { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false };
            f.Show();
            if (c.Remove) f.remove.Checked = true;
            f.page = c.Page;
            f.progress = 0.6;
            f.Refresh_();
            Application.DoEvents();
            using var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.ClientSize));
            bmp.Save(Path.Combine(dir, c.Name + ".png"));
            f.Close();
        }
    }

    bool Removing => installed != null && remove.Checked;

    /// <summary>Shows the controls of the current page and labels the main button.</summary>
    void Refresh_()
    {
        bool choose = page == Page.Choose, working = page == Page.Working;
        keep.Visible = remove.Visible = installed != null && choose;
        donate.Visible = start.Visible = page == Page.Done;
        cancel.Visible = choose;
        go.Enabled = !working;
        go.Text = page switch
        {
            Page.Done => L.T("setup.finish"),
            Page.Removed => L.T("setup.close"),
            _ when Removing => L.T("setup.go.remove"),
            _ => kind switch { Kind.Update => L.T("setup.go.update"), Kind.Repair => L.T("setup.go.repair"), _ => L.T("setup.install") },
        };
        Invalidate();
    }

    async Task Go()
    {
        if (page is Page.Done or Page.Removed) { Close(); return; }
        error = null;
        progress = 0;
        bool removing = Removing;
        page = Page.Working;
        Refresh_();
        try
        {
            if (removing)
            {
                bool gone = await Task.Run(Installer.UninstallInteractive);
                page = gone ? Page.Removed : Page.Choose;
                if (gone) Result = 0;
            }
            else
            {
                await Task.Run(() => Installer.InstallInteractive(p => BeginInvoke(() => { progress = p; Invalidate(); })));
                page = Page.Done;
                Result = 0;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            page = Page.Choose;
        }
        Refresh_();
        if (page != Page.Choose) AcceptButton = go;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        float s = DeviceDpi / 96f;
        g.ScaleTransform(s, s);
        Logo.Draw(g, Pad + 22, 62, 20, 5.2f, Logo.Light, Logo.Accent);
        using var title = new Font("Segoe UI Light", 20f);
        using var big = new Font("Segoe UI", 12f);
        using var small = new Font("Segoe UI", 9.5f);
        using var text = new SolidBrush(Text_);
        using var mute = new SolidBrush(Mute);
        g.DrawString("Overgain", title, text, 96, 38);
        g.DrawString(version, small, mute, 100, 76);
        const float wide = W - 2 * Pad;

        if (page is Page.Done or Page.Removed)
        {
            string done = page == Page.Removed ? L.T("setup.done.remove")
                : kind switch { Kind.Update => L.T("setup.done.update", version), Kind.Repair => L.T("setup.done.repair"), _ => L.T("setup.done.install") };
            g.DrawString(done, big, text, new RectangleF(Pad, 122, wide, 28));
            if (page == Page.Done) g.DrawString(L.T("setup.thanks"), small, mute, new RectangleF(Pad, 154, wide, 40));
            return;
        }

        if (installed == null)
        {
            g.DrawString(L.T("setup.desc"), small, mute, new RectangleF(Pad, 122, wide, 40));
            g.DrawString(L.T("setup.dir"), small, mute, Pad, 168);
            g.DrawString(dir, small, text, new RectangleF(Pad, 188, wide, 20), new StringFormat { Trimming = StringTrimming.EllipsisPath, FormatFlags = StringFormatFlags.NoWrap });
        }
        else
            g.DrawString(L.T("setup.found", installed), big, text, new RectangleF(Pad, 122, wide, 28));

        float y = 240;
        if (error != null)
        {
            using var bad = new SolidBrush(Color.FromArgb(239, 83, 80));
            g.DrawString(error, small, bad, new RectangleF(Pad, y, wide, 36));
        }
        else if (page == Page.Working)
        {
            using var track = new Pen(Line2);
            using var fill = new Pen(Logo.Accent, 2);
            g.DrawLine(track, Pad, y + 8, W - Pad, y + 8);
            if (!Removing) g.DrawLine(fill, Pad, y + 8, Pad + wide * (float)progress, y + 8);
        }
        else
        {
            if (running && !Removing) { g.DrawString(L.T("setup.running"), small, mute, new RectangleF(Pad, y, wide, 20)); y += 20; }
            if (!runtime && !Removing) g.DrawString(L.T("setup.webview"), small, mute, new RectangleF(Pad, y, wide, 20));
        }
    }
}
