using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace Overgain;

/// <summary>
/// Installs the bundled Equalizer APO (the files in engine\ next to the app) and attaches it to
/// devices, doing what its own setup program does minus the dialogs. The work needs administrator
/// rights, so the app re-launches itself elevated with "--engine ..." and <see cref="Run"/> does it.
/// Device registration itself is Equalizer APO's own code, built as engine\eapo-devices.exe.
/// </summary>
static class EngineSetup
{
    const string RegPath = @"SOFTWARE\EqualizerAPO";
    const string AudioPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio";
    const string OwnerValue = "InstalledBy"; // marks an install we made, so we only ever remove our own
    const string Owner = "Overgain";

    static string Bundle => Path.Combine(AppContext.BaseDirectory, "engine");
    static string Helper => Path.Combine(Bundle, "eapo-devices.exe");

    /// <summary>True when the app ships the engine itself, not just the device helper.</summary>
    public static bool Bundled => File.Exists(Path.Combine(Bundle, "EqualizerAPO.dll")) && File.Exists(Helper);
    public static bool HelperPresent => File.Exists(Helper);

    public static bool Owned
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(RegPath);
            return key?.GetValue(OwnerValue) as string == Owner;
        }
    }

    /// <summary>Runs "install guid...", "reinstall guid..." or "remove" elevated and waits. Returns an error text or null.</summary>
    public static string? Elevate(string action, IEnumerable<string> guids)
    {
        var log = Path.Combine(Path.GetTempPath(), $"overgain-engine-{Guid.NewGuid():N}.log");
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in new[] { "--engine", action, log }.Concat(guids)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode == 0) return null;
            return File.Exists(log) ? File.ReadAllText(log).Trim() : $"Engine setup failed (code {p.ExitCode})";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "cancelled"; /* the UI shows its own text for this */ }
        finally { try { File.Delete(log); } catch { } }
    }

    /// <summary>Elevated entry point: args = --engine install|remove logfile [guid...].</summary>
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length < 3) throw new ArgumentException("usage: --engine install|reinstall|remove <log> [guid...]");
            if (args[1] == "install") Install(args[3..]);
            else if (args[1] == "reinstall") { if (Owned) Remove(); Install(args[3..]); }
            else if (args[1] == "remove") Remove();
            else throw new ArgumentException(args[1]);
            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(args.Length > 2 ? args[2] : "nul", ex.Message); } catch { }
            return 1;
        }
    }

    static void Install(string[] guids)
    {
        using var key = Registry.LocalMachine.CreateSubKey(RegPath);
        var dir = key.GetValue("InstallPath") as string;
        bool present = dir != null && File.Exists(Path.Combine(dir, "EqualizerAPO.dll"));

        if (!present)
        {
            if (!Bundled) throw new InvalidOperationException("The app does not include the engine files.");
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO");
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(Bundle))
                if (!f.Equals(Helper, StringComparison.OrdinalIgnoreCase))
                    File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
            key.SetValue("InstallPath", dir);
            key.SetValue(OwnerValue, Owner);
        }

        // Same defaults as the official setup: config folder writable by users, tracing off.
        var config = key.GetValue("ConfigPath") as string;
        if (config == null || !present) key.SetValue("ConfigPath", config = Path.Combine(dir!, "config"));
        Directory.CreateDirectory(config);
        var info = new DirectoryInfo(config);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        var main = Path.Combine(config, "config.txt");
        if (!File.Exists(main)) File.WriteAllText(main, "");
        if (key.GetValue("EnableTrace") == null) key.SetValue("EnableTrace", "false");

        var plugins = Path.Combine(dir!, "VSTPlugins");
        Directory.CreateDirectory(plugins);
        // Skip an identical plugin: the audio service keeps it loaded (locked) while the engine runs,
        // and attaching another device must not fail over a file that needs no update.
        var src = Path.Combine(AppContext.BaseDirectory, "OvergainDyn.dll");
        var dst = Path.Combine(plugins, "OvergainDyn.dll");
        if (!File.Exists(dst) || !File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst))) File.Copy(src, dst, true);

        if (!present)
        {
            // Lets a third-party (unsigned-by-Microsoft) effect load into the audio engine process.
            using (var audio = Registry.LocalMachine.CreateSubKey(AudioPath))
                audio.SetValue("DisableProtectedAudioDG", 1, RegistryValueKind.DWord);
            Exec(Path.Combine(Environment.SystemDirectory, "regsvr32.exe"), "/s", Path.Combine(dir!, "EqualizerAPO.dll"));
        }

        if (guids.Length > 0) Exec(Helper, ["enable", .. guids]); // also restarts the audio service
    }

    static void Remove()
    {
        if (!Owned) throw new InvalidOperationException("This engine was not installed by Overgain; not removing it.");
        string? dir;
        using (var key = Registry.LocalMachine.OpenSubKey(RegPath)) dir = key?.GetValue("InstallPath") as string;

        Exec(Helper, "disable-all");
        if (dir != null)
        {
            var dll = Path.Combine(dir, "EqualizerAPO.dll");
            if (File.Exists(dll)) Exec(Path.Combine(Environment.SystemDirectory, "regsvr32.exe"), "/u", "/s", dll);
            // Program files only; the config folder (user settings) stays.
            foreach (var f in Directory.GetFiles(Bundle))
                try { File.Delete(Path.Combine(dir, Path.GetFileName(f))); } catch { }
            try { File.Delete(Path.Combine(dir, "VSTPlugins", "OvergainDyn.dll")); } catch { }
        }
        using (var audio = Registry.LocalMachine.OpenSubKey(AudioPath, true))
            audio?.DeleteValue("DisableProtectedAudioDG", false);
        Registry.LocalMachine.DeleteSubKeyTree(RegPath, false);
    }

    static void Exec(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(file)} {args[0]} failed ({p.ExitCode}) {err.Trim()}");
    }
}
