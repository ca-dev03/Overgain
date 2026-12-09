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
/// Start menu entry and an "Apps" uninstall entry, and starts the installed copy. It installs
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
    internal static bool En => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "ko";
    internal static string Version => typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0";

    /// <summary>True when this run should install instead of starting the app.</summary>
    public static bool ShouldInstall => HasPayload && !IsInstalledCopy;

    /// <summary>
    /// Setup: asks (unless silent), installs, starts the installed app. Returns the exit code.
    /// <c>--update</c> (started by the app's updater, which has just quit) = silent, and the app is
    /// started again afterwards even if the UAC prompt was declined, so it never just disappears.
    /// </summary>
    public static int RunSetup(string[] args)
    {
        bool update = args.Contains("--update"), silent = update || args.Contains("--silent");
        if (NeedsAdmin)
        {
            // The elevated copy installs; the app is started from here so that it runs as the normal user.
            int code = RunElevated(silent ? ["--silent", Child] : [Child]);
            if ((code == 0 && !silent) || (update && File.Exists(InstalledExe))) Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
            return code;
        }
        ApplicationConfiguration.Initialize();
        if (silent)
        {
            try
            {
                Install(null);
                if (update && !args.Contains(Child)) Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        using var form = new SetupForm(En, Version, InstallDir, Install);
        Application.Run(form);
        if (form.Done && TestRoot == null && !args.Contains(Child)) Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
        return form.Done ? 0 : 1;
    }

    static void Install(Action<double>? progress)
    {
        if (!WebViewRuntime.Present) WebViewRuntime.Install(); // first: needs the internet, so fail before anything is copied
        progress?.Invoke(0.05);
        StopRunning();
        Directory.CreateDirectory(InstallDir);
        File.Copy(Environment.ProcessPath!, InstalledExe, true);
        progress?.Invoke(0.35);
        Unpack(p => progress?.Invoke(0.35 + 0.6 * p));
        Shortcut(StartMenuLink);
        using (var key = RegRoot.CreateSubKey(UninstallKey + AppId))
        {
            key.SetValue("DisplayName", "Overgain");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("DisplayIcon", InstalledExe);
            key.SetValue("InstallLocation", InstallDir);
            key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long kb = new DirectoryInfo(InstallDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024;
            key.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
        }
        progress?.Invoke(1);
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
        bool en = En, silent = args.Contains("--silent"), engine = args.Contains("--with-engine");
        if (!silent && MessageBox.Show(en ? "Remove Overgain from this PC?" : "이 PC에서 Overgain을 제거할까요?", "Overgain",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 1;
        // The audio engine keeps working without the app; only take out the one this app installed, and only if wanted.
        if (!silent && TestRoot == null && EngineSetup.Owned) engine = MessageBox.Show(
                en ? "Also remove the audio engine (Equalizer APO)?\nBoost, EQ and dynamics stop working without it."
                   : "오디오 엔진(Equalizer APO)도 제거할까요?\n제거하면 부스트·EQ·다이내믹스가 멈춥니다.",
                "Overgain", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        if (TestRoot == null)
        {
            // This user's own traces, removed before elevating (the elevated copy may be another account).
            Autostart.Apply("off");
            try { File.Delete(DesktopLink); } catch { }
        }
        if (NeedsAdmin) return RunElevated(engine ? ["--uninstall", "--silent", "--with-engine"] : ["--uninstall", "--silent"]);
        StopRunning();
        if (engine) EngineSetup.Elevate("remove", []);
        try { File.Delete(StartMenuLink); } catch { }
        RegRoot.DeleteSubKeyTree(UninstallKey + AppId, false);
        // A running program cannot delete itself: a short-lived helper removes the folder once this has exited.
        // Settings in %AppData%\Overgain are left alone.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        return 0;
    }
}

/// <summary>The one-window setup: what, where, a progress line, and done.</summary>
sealed class SetupForm : Form
{
    static readonly Color Bg = Color.FromArgb(10, 10, 10), Line2 = Color.FromArgb(58, 56, 54), Text_ = Color.FromArgb(232, 230, 226), Mute = Color.FromArgb(139, 137, 133);

    readonly bool en, runtime = WebViewRuntime.Present;
    readonly string version, dir;
    readonly Action<Action<double>?> install;
    readonly Button go = new(), cancel = new();
    double progress = -1; // -1 = not started
    string? error;
    public bool Done { get; private set; }

    public SetupForm(bool en, string version, string dir, Action<Action<double>?> install)
    {
        (this.en, this.version, this.dir, this.install) = (en, version, dir, install);
        Text = en ? "Overgain Setup" : "Overgain 설치";
        Icon = Logo.Icon(new Size(32, 32));
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 320);
        BackColor = Bg;
        DoubleBuffered = true;
        Font = new Font("Segoe UI", 9.5f);
        Style(go, en ? "Install" : "설치", true);
        Style(cancel, en ? "Cancel" : "취소", false);
        go.SetBounds(520 - 36 - 110, 320 - 30 - 34, 110, 34);
        cancel.SetBounds(520 - 36 - 110 - 10 - 96, 320 - 30 - 34, 96, 34);
        go.Click += async (_, _) => await Run();
        cancel.Click += (_, _) => Close();
        Controls.Add(go);
        Controls.Add(cancel);
        AcceptButton = go;
        CancelButton = cancel;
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

    async Task Run()
    {
        if (Done) { Close(); return; }
        go.Enabled = cancel.Enabled = false;
        error = null;
        progress = 0;
        Invalidate();
        try
        {
            await Task.Run(() => install(p => BeginInvoke(() => { progress = p; Invalidate(); })));
            Done = true;
            Close(); // the installed app starts right away and greets with its own first-run setup
        }
        catch (Exception ex)
        {
            error = ex.Message;
            progress = -1;
            go.Enabled = cancel.Enabled = true;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        float s = DeviceDpi / 96f;
        g.ScaleTransform(s, s);
        Logo.Draw(g, 36 + 22, 62, 20, 5.2f, Logo.Light, Logo.Accent);
        using var title = new Font("Segoe UI Light", 20f);
        using var small = new Font("Segoe UI", 9.5f);
        using var text = new SolidBrush(Text_);
        using var mute = new SolidBrush(Mute);
        g.DrawString("Overgain", title, text, 96, 38);
        g.DrawString(version, small, mute, 100, 76);
        g.DrawString(en ? "Speaker and mic volume past the device limit, with EQ and dynamics."
                        : "스피커·마이크 음량을 장치 한계 이상으로. EQ와 다이내믹스 포함.", small, mute, new RectangleF(36, 122, 448, 40));
        g.DrawString(en ? "Installs to:" : "설치 위치:", small, mute, 36, 168);
        g.DrawString(dir, small, text, new RectangleF(36, 188, 448, 20), new StringFormat { Trimming = StringTrimming.EllipsisPath, FormatFlags = StringFormatFlags.NoWrap });
        if (error == null && !runtime)
            g.DrawString(en ? "Also installs Microsoft's WebView2 runtime (needs internet)."
                            : "Microsoft WebView2 런타임도 함께 설치합니다 (인터넷 필요).", small, mute, new RectangleF(36, 240, 448, 20));
        if (error != null) { using var bad = new SolidBrush(Color.FromArgb(239, 83, 80)); g.DrawString(error, small, bad, new RectangleF(36, 214, 448, 36)); }
        if (progress >= 0)
        {
            using var track = new Pen(Line2);
            using var fill = new Pen(Logo.Accent, 2);
            g.DrawLine(track, 36, 232, 484, 232);
            g.DrawLine(fill, 36, 232, 36 + 448 * (float)progress, 232);
        }
    }
}
