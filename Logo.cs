using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Overgain;

/// <summary>
/// The Overgain mark: the dashboard's gauge arc, whose last stretch - past a gap, in the accent
/// colour - is the range "over" the limit. One definition for the window/tray/exe icons and the
/// tray panel; ui/index.html carries the same geometry as SVG (keep the angles in step).
/// </summary>
static class Logo
{
    public static readonly Color Accent = Color.FromArgb(140, 207, 255), Light = Color.FromArgb(232, 230, 226),
        Plate = Color.FromArgb(10, 10, 10), PlateEdge = Color.FromArgb(58, 56, 54);

    // Degrees, clockwise from 3 o'clock: the gauge runs 135 -> 405 with its gap at the bottom.
    const float Start = 135, MainSweep = 170, OverStart = 340, OverSweep = 65;

    /// <summary>The bare mark, centred on (cx, cy).</summary>
    public static void Draw(Graphics g, float cx, float cy, float radius, float stroke, Color main, Color over, bool round = true)
    {
        var cap = round ? LineCap.Round : LineCap.Flat;
        var box = new RectangleF(cx - radius, cy - radius, radius * 2, radius * 2);
        using var a = new Pen(main, stroke) { StartCap = cap, EndCap = cap };
        using var b = new Pen(over, stroke) { StartCap = cap, EndCap = cap };
        // Flat caps have no overhang, so the gap would look twice as wide: close it a little.
        g.DrawArc(a, box, Start, round ? MainSweep : MainSweep + 8);
        g.DrawArc(b, box, OverStart, OverSweep);
    }

    /// <summary>The icon: the mark on a dark rounded plate.</summary>
    static Bitmap Render(int px)
    {
        var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float r = px * 0.23f, inset = px >= 48 ? 0.5f : 0;
        using (var plate = Rounded(inset, inset, px - 2 * inset, px - 2 * inset, r))
        {
            using var fill = new SolidBrush(Plate);
            g.FillPath(fill, plate);
            if (px >= 48) { using var edge = new Pen(PlateEdge, Math.Max(1, px / 96f)); g.DrawPath(edge, plate); }
        }
        // Small sizes need a heavier line to stay readable in the tray.
        float stroke = px < 24 ? px * 0.15f : px < 48 ? px * 0.125f : px * 0.105f;
        Draw(g, px / 2f, px / 2f, px * 0.285f, stroke, Light, Accent, px >= 24);
        return bmp;
    }

    static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(x, y, 2 * r, 2 * r, 180, 90);
        p.AddArc(x + w - 2 * r, y, 2 * r, 2 * r, 270, 90);
        p.AddArc(x + w - 2 * r, y + h - 2 * r, 2 * r, 2 * r, 0, 90);
        p.AddArc(x, y + h - 2 * r, 2 * r, 2 * r, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>A multi-size .ico (PNG frames). Also what `Overgain.exe --make-icon file` writes for the exe icon.</summary>
    public static byte[] IcoBytes()
    {
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 256];
        var frames = sizes.Select(s =>
        {
            using var bmp = Render(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }).ToArray();

        using var ico = new MemoryStream();
        using var w = new BinaryWriter(ico);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(frames[i].Length); w.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var f in frames) w.Write(f);
        w.Flush();
        return ico.ToArray();
    }

    public static Icon Icon(Size size)
    {
        using var ms = new MemoryStream(IcoBytes());
        return new Icon(ms, size);
    }
}
