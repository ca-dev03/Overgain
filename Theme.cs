namespace Overgain;

/// <summary>
/// Colour themes for the host-drawn parts (tray panel, tray status). Same ids and values as the
/// palettes in ui/app.css; null or an unknown id means the default, "sky". The logo and the
/// installer always use the default colours (Logo.Accent).
/// </summary>
static class Theme
{
    public readonly record struct Palette(Color Accent, Color Ok, Color Bad);

    static readonly Palette Sky = new(Color.FromArgb(140, 207, 255), Color.FromArgb(61, 126, 230), Color.FromArgb(255, 255, 255));

    public static Palette Of(string? id) => id switch
    {
        "ember" => new(Color.FromArgb(223, 160, 110), Color.FromArgb(67, 195, 131), Color.FromArgb(239, 83, 80)),
        "lavender" => new(Color.FromArgb(196, 176, 255), Color.FromArgb(122, 92, 240), Color.FromArgb(255, 255, 255)),
        "mono" => new(Color.FromArgb(237, 237, 237), Color.FromArgb(154, 154, 154), Color.FromArgb(255, 122, 107)),
        _ => Sky,
    };
}
