using System.Drawing.Drawing2D;

namespace Visor;

internal static class Theme
{
    // Hardware-black notch; cool glass panels; one sky-blue signal colour plus semantic load colours.
    public static readonly Color NotchBg = Color.FromArgb(255, 0, 0, 0);
    public static readonly Color PanelBg = Color.FromArgb(222, 20, 22, 27);
    public static readonly Color PanelBorder = Color.FromArgb(34, 255, 255, 255);
    public static readonly Color Fg = Color.FromArgb(245, 242, 244, 247);
    public static readonly Color Dim = Color.FromArgb(150, 242, 244, 247);
    public static readonly Color Faint = Color.FromArgb(38, 242, 244, 247);
    public static readonly Color Accent = Color.FromArgb(255, 125, 211, 252);
    public static readonly Color Accent2 = Color.FromArgb(255, 196, 181, 253);
    public static readonly Color OnAccent = Color.FromArgb(255, 8, 20, 33);
    public static readonly Color Good = Color.FromArgb(255, 110, 231, 183);
    public static readonly Color Warn = Color.FromArgb(255, 252, 211, 77);
    public static readonly Color Bad = Color.FromArgb(255, 251, 113, 133);

    private static bool Has(string family) => FontFamily.Families.Any(f => f.Name == family);
    public static readonly string UiFont = Has("Segoe UI Variable Display") ? "Segoe UI Variable Display" : "Segoe UI";
    public static readonly string IconFont = Has("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    public static Color WithAlpha(Color c, float a) => Color.FromArgb((int)Math.Clamp(c.A * a, 0, 255), c);
    public static Color LoadColor(float percent) => percent < 60 ? Good : percent < 85 ? Warn : Bad;

    public static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>Widget background: translucent glass panel.</summary>
    public static void Panel(Graphics g, int w, int h, float s)
    {
        using var path = RoundRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), 16 * s);
        using var b = new SolidBrush(PanelBg);
        using var pen = new Pen(PanelBorder, 1);
        g.FillPath(b, path);
        g.DrawPath(pen, path);
    }

    public static void Text(Graphics g, string s, Font f, Color c, RectangleF r,
        StringAlignment h = StringAlignment.Near, StringAlignment v = StringAlignment.Near, bool wrap = false)
    {
        using var b = new SolidBrush(c);
        using var fmt = new StringFormat
        {
            Alignment = h, LineAlignment = v,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = wrap ? 0 : StringFormatFlags.NoWrap,
        };
        g.DrawString(s, f, b, r, fmt);
    }

    public static void Bar(Graphics g, RectangleF r, float frac, Color c)
    {
        frac = Math.Clamp(frac, 0, 1);
        using (var track = RoundRect(r, r.Height / 2))
        using (var tb = new SolidBrush(Faint)) g.FillPath(tb, track);
        if (frac <= 0) return;
        var fr = new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * frac), r.Height);
        using var fill = RoundRect(fr, r.Height / 2);
        using var fb = new SolidBrush(c);
        g.FillPath(fb, fill);
    }

    /// <summary>History graph (ring buffer, head = oldest value).</summary>
    public static void Spark(Graphics g, RectangleF r, float[] hist, int head, float max, Color c)
    {
        int n = hist.Length;
        if (max <= 0) max = 1;
        var pts = new PointF[n + 2];
        for (int i = 0; i < n; i++)
        {
            float v = Math.Clamp(hist[(head + i) % n] / max, 0, 1);
            pts[i] = new PointF(r.Left + r.Width * i / (n - 1), r.Bottom - r.Height * v);
        }
        pts[n] = new PointF(r.Right, r.Bottom);
        pts[n + 1] = new PointF(r.Left, r.Bottom);

        using (var lg = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2),
                   WithAlpha(c, 0.35f), WithAlpha(c, 0.02f), LinearGradientMode.Vertical))
            g.FillPolygon(lg, pts);

        using var pen = new Pen(c, 1.6f) { LineJoin = LineJoin.Round };
        g.DrawLines(pen, pts[..n]);
    }

    public static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s[1..];

    public static Icon MakeAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var body = RoundRect(new RectangleF(1, 2, 30, 28), 7))
            using (var b = new LinearGradientBrush(new Rectangle(0, 0, 32, 32), Accent, Accent2, 45f))
                g.FillPath(b, body);
            using (var notch = RoundRect(new RectangleF(8, 2, 16, 7), 3.5f))
            using (var nb = new SolidBrush(Color.FromArgb(255, 14, 14, 18)))
                g.FillPath(nb, notch);
            using var wb = new SolidBrush(Color.FromArgb(235, 255, 255, 255));
            using (var w1 = RoundRect(new RectangleF(6, 14, 9, 11), 2.5f)) g.FillPath(wb, w1);
            using (var w2 = RoundRect(new RectangleF(17, 14, 9, 5), 2f)) g.FillPath(wb, w2);
            using (var w3 = RoundRect(new RectangleF(17, 21, 9, 4), 2f)) g.FillPath(wb, w3);
        }
        IntPtr h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        Native.DestroyIcon(h);
        return icon;
    }
}
