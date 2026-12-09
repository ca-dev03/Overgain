using System.Globalization;
using System.Text.Json;

namespace Overgain;

/// <summary>
/// The host's own strings (tray, quick panel, installer, message boxes), per language. Each
/// language is lang/&lt;code&gt;.json, embedded in the exe so that setup can use them before
/// anything is unpacked. The window's UI has its own files with the same codes (ui/lang/).
/// English is the source and the fallback.
/// </summary>
static class L
{
    public static readonly string[] Codes = ["en", "ko", "ja", "zh-CN", "zh-TW", "es", "fr", "de", "pt-BR", "ru", "it", "tr"];

    static readonly Dictionary<string, Dictionary<string, string>> loaded = [];
    static string lang = FromSystem();

    /// <summary>The saved UI language, or null to follow Windows' display language.</summary>
    public static void Use(string? code) => lang = code != null && Codes.Contains(code) ? code : FromSystem();

    public static string T(string key, params object[] args)
    {
        var text = Table(lang).GetValueOrDefault(key) ?? Table("en").GetValueOrDefault(key) ?? key;
        return args.Length == 0 ? text : string.Format(text, args);
    }

    static Dictionary<string, string> Table(string code)
    {
        if (loaded.TryGetValue(code, out var table)) return table;
        try
        {
            using var s = typeof(L).Assembly.GetManifestResourceStream($"lang.{code}.json");
            table = s == null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? [];
        }
        catch { table = []; }
        return loaded[code] = table;
    }

    static string FromSystem()
    {
        var c = CultureInfo.CurrentUICulture;
        string name = c.Name, two = c.TwoLetterISOLanguageName;
        if (two == "zh")
            return name.Contains("Hant", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-TW") || name.EndsWith("-HK") || name.EndsWith("-MO") ? "zh-TW" : "zh-CN";
        if (two == "pt") return "pt-BR";
        return Codes.Contains(two) ? two : "en";
    }
}
