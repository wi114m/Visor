using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Visor.Wallpaper;

/// <summary>
/// Pre-rendered glyphs: one opaque BGRA tile per (ramp character, colour tone, bloom level).
/// Each character is drawn once as a coverage mask with GDI+; every tile is then composed from the mask
/// arithmetically (glyph colour over a glow-tinted background). Built once per (cell size, colour, ramp);
/// each frame only copies pixel rows, DrawString never runs per frame.
/// </summary>
internal sealed class GlyphAtlas
{
    public int CellW { get; }
    public int CellH { get; }
    public int Levels { get; }
    private readonly int[][] _tiles;

    private static readonly string Family = new InstalledFontCollection().Families
        .Select(f => f.Name).FirstOrDefault(n => n is "Cascadia Mono" or "Consolas") ?? FontFamily.GenericMonospace.Name;

    /// <summary>Cell height / width of the monospace font (line height over advance width).</summary>
    public static readonly float CellAspect = MeasureAspect();

    // Background glow strength per bloom level (fraction of the base colour).
    private static readonly float[] GlowStrength = { 0f, 0.045f, 0.085f, 0.14f };

    private static float MeasureAspect()
    {
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var f = new Font(Family, 100f, GraphicsUnit.Pixel);
        float w = g.MeasureString("MMMMMMMMMM", f, PointF.Empty, StringFormat.GenericTypographic).Width / 10f;
        float h = f.GetHeight(g);
        return Math.Clamp(h / w, 1.4f, 2.6f);
    }

    /// <summary>Colour of a tone: deep dark tint (0) .. the chosen colour (BaseTone) .. near white (max).</summary>
    public static Color ToneColor(Color baseColor, int tone)
    {
        int bt = AsciiRenderer.BaseTone, max = AsciiRenderer.Tones - 1;
        Color dark = Color.FromArgb(baseColor.R * 30 / 100, baseColor.G * 30 / 100, baseColor.B * 30 / 100);
        Color hot = Color.FromArgb(255, 250, 238);
        return tone <= bt ? Mix(dark, baseColor, tone / (float)bt) : Mix(baseColor, hot, (tone - bt) / (float)(max - bt));
    }

    private static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public GlyphAtlas(int cellW, int cellH, Color color, string ramp)
    {
        CellW = Math.Max(1, cellW);
        CellH = Math.Max(1, cellH);
        Levels = ramp.Length;
        int px = CellW * CellH;

        // 1. Coverage masks, one per character (0..255).
        var masks = new byte[Levels][];
        using (var bmp = new Bitmap(CellW, CellH, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font(Family, Math.Max(2f, CellH * 0.86f), GraphicsUnit.Pixel))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic)
               { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip })
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int level = 0; level < Levels; level++)
            {
                g.Clear(Color.Black);
                if (level > 0) g.DrawString(ramp[level].ToString(), font, Brushes.White, new RectangleF(0, 0, CellW, CellH), fmt);
                var data = bmp.LockBits(new Rectangle(0, 0, CellW, CellH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var row = new int[CellW];
                var mask = new byte[px];
                for (int y = 0; y < CellH; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, CellW);
                    for (int x = 0; x < CellW; x++) mask[y * CellW + x] = (byte)((row[x] >> 8) & 0xFF); // green channel
                }
                bmp.UnlockBits(data);
                masks[level] = mask;
            }
        }

        // 2. Tiles: glyph colour (tone, dimmed by level like phosphor) over a glow-tinted background.
        _tiles = new int[AsciiRenderer.GlowLevels * AsciiRenderer.Tones * Levels][];
        for (int glow = 0; glow < AsciiRenderer.GlowLevels; glow++)
        {
            float gs = GlowStrength[glow];
            int bgR = (int)(color.R * gs), bgG = (int)(color.G * gs), bgB = (int)(color.B * gs);
            for (int tone = 0; tone < AsciiRenderer.Tones; tone++)
            {
                var tc = ToneColor(color, tone);
                for (int level = 0; level < Levels; level++)
                {
                    float k = level == 0 ? 0 : 0.4f + 0.6f * (level - 1) / Math.Max(1, Levels - 2);
                    int fr = (int)(tc.R * k), fg = (int)(tc.G * k), fb = (int)(tc.B * k);
                    var mask = masks[level];
                    var tile = new int[px];
                    for (int i = 0; i < px; i++)
                    {
                        int a = mask[i];
                        int r = bgR + (fr - bgR) * a / 255, gg = bgG + (fg - bgG) * a / 255, b = bgB + (fb - bgB) * a / 255;
                        tile[i] = unchecked((int)0xFF000000) | (r << 16) | (gg << 8) | b;
                    }
                    _tiles[Index(level, tone, glow)] = tile;
                }
            }
        }
    }

    public int Index(int level, int tone, int glow) => (glow * AsciiRenderer.Tones + tone) * Levels + level;

    /// <summary>Tile index for a renderer cell; 0 for a blank cell without glow (all blank tiles look the same).</summary>
    public int IndexFor(AsciiRenderer r, int cell)
    {
        int level = r.LevelMap[cell], glow = r.GlowMap[cell];
        return level == 0 && glow == 0 ? 0 : Index(level, r.ToneMap[cell], glow);
    }

    /// <summary>Copies one tile into a 32-bit pixel buffer at pixel (x, y).</summary>
    public unsafe void Blit(int* dst, int strideInts, int x, int y, int tileIndex)
    {
        fixed (int* src = _tiles[tileIndex])
        {
            int* s = src;
            int* d = dst + y * strideInts + x;
            int bytes = CellW * 4;
            for (int row = 0; row < CellH; row++)
            {
                Buffer.MemoryCopy(s, d, bytes, bytes);
                s += CellW;
                d += strideInts;
            }
        }
    }
}
