using System.Drawing.Drawing2D;

namespace Visor.Assistant;

/// <summary>Shared palette and drawing for the iPhone-style assistant look.</summary>
internal static class SiriVisuals
{
    // The Siri spectrum: electric blue, violet, magenta, warm coral, cyan.
    public static readonly Color[] Spectrum =
    {
        Color.FromArgb(255, 47, 123, 255),
        Color.FromArgb(255, 151, 71, 255),
        Color.FromArgb(255, 236, 72, 196),
        Color.FromArgb(255, 255, 122, 89),
        Color.FromArgb(255, 56, 214, 255),
    };

    /// <summary>Colour at position u (wraps 0..1) along the spectrum loop.</summary>
    public static Color At(float u)
    {
        u -= MathF.Floor(u);
        float f = u * Spectrum.Length;
        int i = (int)f % Spectrum.Length;
        var a = Spectrum[i];
        var b = Spectrum[(i + 1) % Spectrum.Length];
        float t = f - MathF.Floor(f);
        t = t * t * (3 - 2 * t);
        return Color.FromArgb(255,
            (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    /// <summary>
    /// The orb: soft colour blobs swirling inside a sphere, swelling with the voice level.
    /// <paramref name="mode"/>: 0 listening, 1 thinking (faster, tighter swirl), 2 speaking.
    /// </summary>
    public static void DrawOrb(Graphics g, PointF c, float r, float time, float level, int mode, float alpha)
    {
        if (alpha <= 0.01f || r < 2) return;
        level = Math.Clamp(level, 0, 1);

        // Outer bloom
        using (var bloom = new GraphicsPath())
        {
            float br = r * (1.35f + 0.25f * level);
            bloom.AddEllipse(c.X - br, c.Y - br, br * 2, br * 2);
            using var pb = new PathGradientBrush(bloom)
            {
                CenterColor = Color.FromArgb((int)(90 * alpha * (0.6f + 0.4f * level)), At(time * 0.1f)),
                SurroundColors = new[] { Color.FromArgb(0, At(time * 0.1f)) },
            };
            g.FillPath(pb, bloom);
        }

        using var sphere = new GraphicsPath();
        sphere.AddEllipse(c.X - r, c.Y - r, r * 2, r * 2);
        var oldClip = g.Clip;
        g.SetClip(sphere, CombineMode.Intersect);

        using (var bg = new SolidBrush(Color.FromArgb((int)(255 * alpha), 10, 10, 22)))
            g.FillPath(bg, sphere);

        float speed = mode == 1 ? 2.3f : 1.0f;
        float spread = mode == 1 ? 0.28f : 0.36f + 0.22f * level;
        for (int i = 0; i < 4; i++)
        {
            float ph = i * 1.71f;
            float w = (0.9f + i * 0.23f) * speed;
            var p = new PointF(
                c.X + MathF.Cos(time * w + ph) * r * spread,
                c.Y + MathF.Sin(time * w * 1.27f + ph * 1.3f) * r * spread);
            float br = r * (0.62f + 0.18f * MathF.Sin(time * 1.9f + ph) + 0.35f * level);
            using var blob = new GraphicsPath();
            blob.AddEllipse(p.X - br, p.Y - br, br * 2, br * 2);
            var col = At(i / 4f + time * 0.05f);
            using var pb = new PathGradientBrush(blob)
            {
                CenterColor = Color.FromArgb((int)(230 * alpha), col),
                SurroundColors = new[] { Color.FromArgb(0, col) },
                FocusScales = new PointF(0.15f, 0.15f),
            };
            g.FillPath(pb, blob);
        }

        // Glassy highlight
        using (var hl = new GraphicsPath())
        {
            var hr = new RectangleF(c.X - r * 0.55f, c.Y - r * 0.82f, r * 1.1f, r * 0.7f);
            hl.AddEllipse(hr);
            using var hb = new PathGradientBrush(hl)
            {
                CenterColor = Color.FromArgb((int)(70 * alpha), 255, 255, 255),
                SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) },
            };
            g.FillPath(hb, hl);
        }

        g.Clip = oldClip;
        oldClip.Dispose();
        using var rim = new Pen(Color.FromArgb((int)(60 * alpha), 255, 255, 255), 1);
        g.DrawEllipse(rim, c.X - r, c.Y - r, r * 2, r * 2);
    }
}

/// <summary>One click-through strip along a screen edge.</summary>
internal sealed class EdgeGlowWindow : LayeredWindow
{
    public enum Side { Top, Right, Bottom, Left }
    private readonly Side _side;
    private readonly GlowOverlay _owner;

    public EdgeGlowWindow(GlowOverlay owner, Side side, Rectangle bounds)
    {
        _owner = owner;
        _side = side;
        TopMost = true;
        Bounds = bounds;
    }

    protected override bool ClickThrough => true;

    /// <summary>Redraw the gradient (colours moved) or just re-present it at a new strength.</summary>
    public void Present(byte alpha, bool redraw)
    {
        if (redraw) { ConstantAlpha = alpha; Render(); }
        else PresentWithAlpha(alpha);
    }

    protected override void Draw(Graphics g, int w, int h)
    {
        var scr = _owner.ScreenBounds;
        float per = 2f * (scr.Width + scr.Height);
        // Map the strip's two ends to positions along the screen perimeter (clockwise from top-left),
        // so the colours flow continuously around the corners.
        (float s0, float s1, bool horizontal) = _side switch
        {
            Side.Top => (0f, scr.Width, true),
            Side.Right => (scr.Width + (Top - scr.Top), scr.Width + (Bottom - scr.Top), false),
            Side.Bottom => (scr.Width * 2f + scr.Height, scr.Width + scr.Height, true),
            _ => (2f * scr.Width + scr.Height + (scr.Bottom - Top), 2f * scr.Width + scr.Height + (scr.Bottom - Bottom), false),
        };

        const int stops = 9, bands = 10;
        var colors = new Color[stops];
        var pos = new float[stops];
        for (int i = 0; i < stops; i++)
        {
            float s = s0 + (s1 - s0) * i / (stops - 1);
            colors[i] = SiriVisuals.At(s / per * 2f - _owner.Time * 0.12f);
            pos[i] = i / (float)(stops - 1);
        }

        float depth = horizontal ? h : w;
        g.SmoothingMode = SmoothingMode.None;
        for (int b = 0; b < bands; b++)
        {
            // Band b sits b steps in from the screen edge; it fades out quadratically inward.
            float d0 = depth * b / bands, d1 = depth * (b + 1) / bands;
            float fade = MathF.Pow(1 - (b + 0.5f) / bands, 1.7f); // strength comes from the window alpha
            if (fade < 0.01f) continue;
            var faded = colors.Select(c => Color.FromArgb((int)(255 * fade), c)).ToArray();

            RectangleF r = _side switch
            {
                Side.Top => new RectangleF(0, d0, w, d1 - d0),
                Side.Bottom => new RectangleF(0, h - d1, w, d1 - d0),
                Side.Left => new RectangleF(d0, 0, d1 - d0, h),
                _ => new RectangleF(w - d1, 0, d1 - d0, h),
            };
            using var brush = new LinearGradientBrush(new RectangleF(0, 0, w, h), Color.Black, Color.Black,
                horizontal ? LinearGradientMode.Horizontal : LinearGradientMode.Vertical)
            {
                InterpolationColors = new ColorBlend { Colors = faded, Positions = pos },
            };
            g.FillRectangle(brush, r);
        }
    }
}

/// <summary>The iOS-style animated rainbow glow around the screen edges while Jarvis is active.</summary>
internal sealed class GlowOverlay : IDisposable
{
    private readonly List<EdgeGlowWindow> _windows = new();
    public Rectangle ScreenBounds { get; private set; }
    public float Time { get; private set; }
    public float Intensity { get; private set; }
    public float Level { get; private set; }
    private bool _shown;
    private float _lastDraw = -1;

    private void Build()
    {
        foreach (var w in _windows) { w.Close(); w.Dispose(); }
        _windows.Clear();
        var s = Screen.PrimaryScreen!.Bounds;
        ScreenBounds = s;
        int t = (int)(44 * Native.SystemScale);
        _windows.Add(new EdgeGlowWindow(this, EdgeGlowWindow.Side.Top, new Rectangle(s.Left, s.Top, s.Width, t)));
        _windows.Add(new EdgeGlowWindow(this, EdgeGlowWindow.Side.Bottom, new Rectangle(s.Left, s.Bottom - t, s.Width, t)));
        // The side strips run the full height and overlap the top/bottom strips in the corners: there the
        // two fades (inward from each edge) blend, so the glow wraps around the corner without a seam.
        _windows.Add(new EdgeGlowWindow(this, EdgeGlowWindow.Side.Left, new Rectangle(s.Left, s.Top, t, s.Height)));
        _windows.Add(new EdgeGlowWindow(this, EdgeGlowWindow.Side.Right, new Rectangle(s.Right - t, s.Top, t, s.Height)));
    }

    /// <summary>Called every animation frame by the notch.</summary>
    public void Frame(float time, float intensity, float level)
    {
        Time = time;
        Intensity = intensity;
        Level = level;
        if (intensity < 0.01f)
        {
            if (_shown) { foreach (var w in _windows) w.Hide(); _shown = false; }
            return;
        }
        if (_windows.Count == 0 || ScreenBounds != Screen.PrimaryScreen!.Bounds) Build();
        if (!_shown) { foreach (var w in _windows) w.Show(); _shown = true; }
        // The colours drift slowly, so the gradients are redrawn 20 times a second; in between only the
        // window opacity follows the voice (one cheap call per strip, no drawing).
        bool redraw = time - _lastDraw >= 0.05f || _lastDraw < 0;
        if (redraw) _lastDraw = time;
        byte alpha = (byte)Math.Clamp(255 * intensity * (0.55f + 0.45f * level), 0, 255);
        foreach (var w in _windows) w.Present(alpha, redraw);
    }

    public void Dispose()
    {
        foreach (var w in _windows) { w.Close(); w.Dispose(); }
        _windows.Clear();
    }
}
