using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Overgain;

/// <summary>
/// The small panel a left click on the tray icon opens: both boosts, processing on/off and a way
/// into the full control panel. Drawn by hand so it looks like the dashboard (near-black, thin
/// type, one accent colour) instead of a stock menu. Closes when it loses focus.
/// </summary>
sealed class TrayFlyout : Form
{
    // Logical (96 dpi) layout on an 8 px grid; scaled by the monitor's dpi when painting and hit-testing.
    const int W = 340, H = 264, Pad = 24;
    const int Header = 56, RowOut = 72, RowIn = 136, TrackDy = 38, Footer = 200;
    const double Min = -20, Max = 30, Step = 0.5;

    static readonly Color Bg = Color.FromArgb(10, 10, 10), Raised = Color.FromArgb(30, 29, 28), Line = Color.FromArgb(34, 33, 32),
        Line2 = Color.FromArgb(58, 56, 54), Text_ = Color.FromArgb(232, 230, 226), Mute = Color.FromArgb(139, 137, 133),
        Dim = Color.FromArgb(85, 83, 79), Accent = Logo.Accent, Ok = Color.FromArgb(67, 195, 131);
    static readonly RectangleF ToggleHit = new(Pad - 8, Footer + 12, 160, 40), OpenRect = new(W - Pad - 116, Footer + 16, 116, 32);

    readonly Func<AppState> state;
    readonly Func<(string Text, Color Color)> status;
    readonly Action changed, open;
    readonly Font small = new("Segoe UI", 9f), value = new("Segoe UI Light", 14f), word = new("Segoe UI", 8f);
    readonly System.Windows.Forms.Timer anim = new() { Interval = 15 };

    int drag = -1, hover = -1; // 0 = output row, 1 = input row, 2 = open button, 3 = processing switch
    DateTime hiddenAt;
    bool rounded;
    int restY;

    // Eased values the painting reads; the timer moves each toward its target and stops when all have arrived.
    float openT, togT, btnT, swT;
    readonly float[] rowT = new float[2];
    readonly double[] shown = new double[2];

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public TrayFlyout(Func<AppState> state, Func<(string, Color)> status, Action changed, Action open)
    {
        (this.state, this.status, this.changed, this.open) = (state, status, changed, open);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        DoubleBuffered = true;
        KeyPreview = true;
        Deactivate += (_, _) => { drag = -1; hiddenAt = DateTime.UtcNow; Hide(); };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        anim.Tick += (_, _) => Animate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 11: rounded corners with a hairline border in our colour (and its shadow).
        int round = 2, edge = Line2.R | Line2.G << 8 | Line2.B << 16;
        rounded = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)) == 0;
        if (rounded) DwmSetWindowAttribute(Handle, 34, ref edge, sizeof(int));
    }

    float Scale_ => DeviceDpi / 96f;
    bool En => state().Lang == "en";
    Channel Ch(int row) => row == 0 ? state().Output : state().Input;

    /// <summary>Opens next to the tray icon; a click on the icon while open just closes it.</summary>
    public void Toggle(Point cursor)
    {
        if (Visible || (DateTime.UtcNow - hiddenAt).TotalMilliseconds < 250) { Hide(); return; }
        var area = Screen.FromPoint(cursor).WorkingArea;
        Size = new Size((int)(W * Scale_), (int)(H * Scale_));
        int m = (int)(12 * Scale_);
        restY = Math.Clamp(cursor.Y - Height - m, area.Top + m, area.Bottom - Height - m);
        Left = Math.Clamp(cursor.X - Width / 2, area.Left + m, area.Right - Width - m);
        Settle();
        openT = 0; // rises a few pixels while fading in
        Opacity = 0;
        Top = restY + (int)(10 * Scale_);
        Show();
        Activate();
        anim.Start();
    }

    /// <summary>The panel changed something while this is open.</summary>
    public void Sync() { if (Visible) anim.Start(); }

    /// <summary>Dev hook (OVERGAIN_FLYOUT_SHOT): renders the panel to a PNG without showing it.</summary>
    public void SaveImage(string path)
    {
        Size = new Size((int)(W * Scale_), (int)(H * Scale_));
        Settle();
        openT = 1;
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(Point.Empty, Size));
        bmp.Save(path);
    }

    // ---- animation ----
    void Settle()
    {
        togT = state().Enabled ? 1 : 0;
        btnT = swT = rowT[0] = rowT[1] = 0;
        shown[0] = state().Output.BoostDb;
        shown[1] = state().Input.BoostDb;
    }

    void Animate()
    {
        bool busy = false;
        float Ease(float v, float target, float rate)
        {
            if (Math.Abs(target - v) < 0.004f) return target;
            busy = true;
            return v + (target - v) * rate;
        }
        openT = Ease(openT, 1, 0.24f);
        togT = Ease(togT, state().Enabled ? 1 : 0, 0.26f);
        btnT = Ease(btnT, hover == 2 ? 1 : 0, 0.3f);
        swT = Ease(swT, hover == 3 ? 1 : 0, 0.3f);
        for (int i = 0; i < 2; i++)
        {
            rowT[i] = Ease(rowT[i], drag == i ? 1 : hover == i ? 0.6f : 0, 0.3f);
            // while dragging the thumb sticks to the pointer; wheel steps and outside changes glide
            double target = Ch(i).BoostDb;
            if (drag == i || Math.Abs(target - shown[i]) < 0.02) shown[i] = target;
            else { shown[i] += (target - shown[i]) * 0.35; busy = true; }
        }
        Opacity = openT;
        Top = restY + (int)((1 - openT) * 10 * Scale_);
        Invalidate();
        if (!busy) anim.Stop();
    }

    static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    // ---- painting ----
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.ScaleTransform(Scale_, Scale_);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        // Processing off: same monochrome look as the dashboard.
        Color accent = Mix(Mute, Accent, togT), ok = Mix(Mute, Ok, togT);
        using var mid = new StringFormat { LineAlignment = StringAlignment.Center };
        using var midRight = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Far };
        using var centre = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center };
        using var line = new Pen(Line);
        if (!rounded) { using var edge = new Pen(Line2); g.DrawRectangle(edge, 0.5f, 0.5f, W - 1, H - 1); }

        // header: mark + wordmark, engine status
        Logo.Draw(g, Pad + 9, Header / 2f, 8, 2.6f, Mix(Mute, Logo.Light, togT), accent);
        float x = Pad + 28;
        using (var b = new SolidBrush(Mute))
            foreach (char c in "OVERGAIN")
            {
                g.DrawString(c.ToString(), word, b, new RectangleF(x - 4, 0, 20, Header), mid);
                x += g.MeasureString(c.ToString(), word, 100, StringFormat.GenericTypographic).Width + 3.2f;
            }
        var (stText, stColor) = status();
        float stW = g.MeasureString(stText, small, 400, StringFormat.GenericTypographic).Width;
        using (var b = new SolidBrush(stColor))
        {
            g.DrawString(stText, small, b, new RectangleF(0, 0, W - Pad + 3, Header), midRight);
            g.FillEllipse(b, W - Pad - stW - 14, Header / 2f - 2.5f, 5, 5);
        }
        g.DrawLine(line, 0, Header + 0.5f, W, Header + 0.5f);

        Row(g, RowOut, En ? "Output boost" : "출력 부스트", 0, accent, mid, midRight);
        Row(g, RowIn, En ? "Input boost" : "입력 부스트", 1, accent, mid, midRight);
        g.DrawLine(line, 0, Footer + 0.5f, W, Footer + 0.5f);

        // processing switch: the knob slides, the colour follows
        float cy = Footer + 32;
        using (var p = new Pen(Mix(Mix(Line2, Mute, swT), ok, togT), 1.2f))
        using (var path = Pill(Pad, cy - 8, 32, 16))
            g.DrawPath(p, path);
        using (var b = new SolidBrush(Mix(Mix(Dim, Mute, swT), ok, togT))) g.FillEllipse(b, Pad + 4 + 16 * togT, cy - 4, 8, 8);
        using (var b = new SolidBrush(Mix(Mix(Mute, Text_, swT), ok, togT)))
            g.DrawString(En ? (state().Enabled ? "Processing on" : "Processing off") : (state().Enabled ? "처리 켜짐" : "처리 꺼짐"),
                small, b, new RectangleF(Pad + 44, cy - 14, 140, 28), mid);

        // open the control panel: fills in and its chevron nudges right under the pointer
        using (var b = new SolidBrush(Mix(Bg, Raised, btnT))) g.FillRectangle(b, OpenRect);
        using (var p = new Pen(Mix(Line2, Mute, btnT))) g.DrawRectangle(p, OpenRect.X + 0.5f, OpenRect.Y + 0.5f, OpenRect.Width - 1, OpenRect.Height - 1);
        var fg = Mix(Mute, Text_, btnT);
        using (var b = new SolidBrush(fg))
            g.DrawString(En ? "Control panel" : "제어판 열기", small, b, new RectangleF(OpenRect.X, OpenRect.Y, OpenRect.Width - 14, OpenRect.Height), centre);
        using (var p = new Pen(fg, 1.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            float ax = OpenRect.Right - 17 + 2 * btnT, ay = OpenRect.Y + OpenRect.Height / 2;
            g.DrawLines(p, [new PointF(ax, ay - 3.5f), new PointF(ax + 3.5f, ay), new PointF(ax, ay + 3.5f)]);
        }
    }

    void Row(Graphics g, int y, string title, int row, Color accent, StringFormat mid, StringFormat midRight)
    {
        float t = rowT[row];
        double db = Ch(row).BoostDb;
        using (var b = new SolidBrush(Mix(Mute, Text_, t * 0.5f))) g.DrawString(title, small, b, new RectangleF(Pad - 2, y, 160, 24), mid);
        string text = (db > 0 ? "+" : db < 0 ? "−" : "") + Math.Abs(db).ToString("0.0");
        using (var b = new SolidBrush(Mute)) g.DrawString("dB", small, b, new RectangleF(0, y + 1, W - Pad + 3, 24), midRight);
        using (var b = new SolidBrush(Mix(Text_, Color.White, t))) g.DrawString(text, value, b, new RectangleF(0, y - 1, W - Pad - 18, 24), midRight);

        float x0 = Pad, x1 = W - Pad, ty = y + TrackDy + 0.5f;
        float X(double v) => x0 + (x1 - x0) * (float)((v - Min) / (Max - Min));
        float x = X(shown[row]), zero = X(0);
        using (var p = new Pen(Line2)) g.DrawLine(p, x0, ty, x1, ty);
        // the fill starts at 0 dB, so cut and boost read as left and right of the mark
        using (var p = new Pen(accent, 1 + t)) g.DrawLine(p, zero, ty, x, ty);
        using (var p = new Pen(Dim)) g.DrawLine(p, zero, ty - 3, zero, ty + 3);
        float h = 14 + 6 * t;
        using (var b = new SolidBrush(Mix(Text_, Color.White, t))) g.FillRectangle(b, x - 1, ty - h / 2, 2, h);
    }

    static GraphicsPath Pill(float x, float y, float w, float h)
    {
        var p = new GraphicsPath();
        p.AddArc(x, y, h, h, 90, 180);
        p.AddArc(x + w - h, y, h, h, 270, 180);
        p.CloseFigure();
        return p;
    }

    // ---- input ----
    PointF Logical(Point p) => new(p.X / Scale_, p.Y / Scale_);
    static int RowAt(PointF p) => p.X < Pad - 10 || p.X > W - Pad + 10 ? -1
        : Math.Abs(p.Y - (RowOut + TrackDy)) <= 14 ? 0 : Math.Abs(p.Y - (RowIn + TrackDy)) <= 14 ? 1 : -1;
    static int HitAt(PointF p) => OpenRect.Contains(p) ? 2 : ToggleHit.Contains(p) ? 3 : RowAt(p);

    void Set(int row, double db)
    {
        db = Math.Clamp(Math.Round(db / Step) * Step, Min, Max);
        if (db == Ch(row).BoostDb) return;
        Ch(row).BoostDb = db;
        anim.Start();
        changed();
    }

    void SetFromX(int row, float x) => Set(row, Min + (Max - Min) * (x - Pad) / (W - 2 * Pad));

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var p = Logical(e.Location);
        int hit = HitAt(p);
        if (hit is 0 or 1) { drag = hit; SetFromX(hit, p.X); }
        else if (hit == 3) { state().Enabled = !state().Enabled; changed(); }
        else if (hit == 2) { Hide(); open(); return; }
        anim.Start();
    }

    // Double click on a slider: back to 0 dB, like the dashboard's gauge.
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        int row = RowAt(Logical(e.Location));
        if (row >= 0) { drag = -1; Set(row, 0); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = Logical(e.Location);
        if (drag >= 0) { SetFromX(drag, p.X); return; }
        int h = HitAt(p);
        if (h == hover) return;
        hover = h;
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        anim.Start();
    }

    protected override void OnMouseUp(MouseEventArgs e) { if (drag >= 0) { drag = -1; anim.Start(); } }
    protected override void OnMouseLeave(EventArgs e) { if (hover != -1) { hover = -1; anim.Start(); } }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        var p = Logical(e.Location);
        int row = p.Y is > Header and < RowIn - 8 ? 0 : p.Y is >= RowIn - 8 and < Footer ? 1 : -1;
        if (row >= 0) Set(row, Ch(row).BoostDb + Math.Sign(e.Delta) * Step);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { anim.Dispose(); small.Dispose(); value.Dispose(); word.Dispose(); }
        base.Dispose(disposing);
    }
}
