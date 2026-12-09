using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Overgain;

/// <summary>A newer release as described by the update manifest.</summary>
sealed record UpdateInfo(string Version, string Url, string Sha256, string? Notes);

/// <summary>
/// Update check: reads a small JSON manifest from one fixed address -
/// <c>{ "version": "0.2.0", "url": "https://.../OvergainSetup.exe", "sha256": "...", "notes": "..." }</c> -
/// and, when the user agrees, downloads that setup, checks its SHA-256 and runs it with
/// <c>--update</c> (installs over this copy, one UAC prompt, starts the app again).
/// The request carries only the app version (User-Agent "Overgain/x.y.z"); the server counts
/// those per day for usage statistics. Nothing else about the PC or its settings is sent.
/// </summary>
static class Updater
{
    /// <summary>Manifest address; null = no update checks at all (until the site exists).</summary>
    const string? ManifestUrl = null;
    // Dev/test hook: OVERGAIN_UPDATE_URL=<manifest url> (http only for 127.0.0.1/localhost).
    static string? Url => Environment.GetEnvironmentVariable("OVERGAIN_UPDATE_URL") ?? ManifestUrl;
    public static bool Configured => Url != null;

    public static string Current => Installer.Version;

    static readonly HttpClient Http = CreateClient();
    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Overgain/" + Current);
        return http;
    }

    // Automatic checks run at most once a day (also across restarts), which keeps the server's
    // per-day count close to "people who used the app that day".
    static string StampFile => Path.Combine(AppState.Dir, "update-check");
    public static bool Due
    {
        get
        {
            try { return !File.Exists(StampFile) || DateTime.UtcNow - File.GetLastWriteTimeUtc(StampFile) > TimeSpan.FromHours(20); }
            catch { return true; }
        }
    }

    /// <summary>Asks the server for the latest release; null = this copy is up to date. Throws when it cannot ask.</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        var info = await Http.GetFromJsonAsync<UpdateInfo>(Url!, AppState.Json) ?? throw new InvalidDataException("empty manifest");
        Directory.CreateDirectory(AppState.Dir);
        File.WriteAllText(StampFile, "");
        if (!Version.TryParse(info.Version.TrimStart('v'), out var latest) || !Version.TryParse(Current, out var mine))
            throw new InvalidDataException("bad version");
        if (!Allowed(info.Url) || info.Sha256 is not { Length: 64 }) throw new InvalidDataException("bad manifest");
        return latest > mine ? info : null;
    }

    static bool Allowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    /// <summary>Downloads the setup into %TEMP% and returns its path; throws unless its SHA-256 matches the manifest.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, Action<double> progress)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Overgain-update");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"OvergainSetup-{info.Version}.exe");
        using (var res = await Http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead))
        {
            res.EnsureSuccessStatusCode();
            long total = res.Content.Headers.ContentLength ?? 0, done = 0;
            int shown = -1;
            await using var src = await res.Content.ReadAsStreamAsync();
            await using var dst = File.Create(file);
            var buf = new byte[81920];
            for (int n; (n = await src.ReadAsync(buf)) > 0;)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                done += n;
                int pct = total > 0 ? (int)(done * 100 / total) : 0;
                if (pct != shown) progress((shown = pct) / 100.0);
            }
        }
        string hash;
        await using (var f = File.OpenRead(file)) hash = Convert.ToHexString(await SHA256.HashDataAsync(f));
        if (!hash.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidDataException("checksum mismatch");
        }
        return file;
    }

    /// <summary>Runs the downloaded setup in update mode; the caller quits right after.</summary>
    public static void Launch(string setup) =>
        Process.Start(new ProcessStartInfo(setup, "--update") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(setup) });
}
