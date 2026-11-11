using System.Numerics;

namespace Visor.Wallpaper;

/// <summary>
/// UI-free ASCII 3D rasterizer. Scenes push 3D points and lines; each frame produces a grid of
/// characters (<see cref="Chars"/>) and brightness values (<see cref="Brightness"/>, 0..255), plus
/// per-cell colour tone and bloom maps for renderers that support them.
/// Depends only on System.Numerics, so it ports as-is to Android/MAUI, Blazor/WASM, a console, etc.
///
/// Camera: at the origin looking down +Z; world points are pushed back by <see cref="CameraDistance"/>.
/// One world unit at that distance spans half of the shorter screen side.
/// Nothing allocates per frame: buffers are reused until the grid size changes.
///
/// Optional per-frame features (reset by <see cref="Begin"/>, so scenes that don't use them are unaffected):
/// colour tones per point, bloom, a "shadow" disc that must stay empty, and turning off the depth cue.
/// </summary>
public sealed class AsciiRenderer
{
    /// <summary>Darkest to brightest. Index 0 (space) means an empty cell.</summary>
    public const string DefaultRamp = " .:-=+*#%@";
    /// <summary>Colour tones per glyph: 0 = deep dark tint, <see cref="BaseTone"/> = the chosen colour, max = near white.</summary>
    public const int Tones = 7, BaseTone = 4;
    /// <summary>Bloom (background glow) levels per cell.</summary>
    public const int GlowLevels = 4;

    public string Ramp { get; private set; } = DefaultRamp;
    public int LevelCount => Ramp.Length;
    public int Columns { get; private set; }
    public int Rows { get; private set; }
    /// <summary>Cell height divided by cell width (about 2 for typical monospace fonts).</summary>
    public float CellAspect { get; private set; } = 2f;
    public float CameraDistance { get; set; } = 4f;

    public char[,] Chars { get; private set; } = new char[0, 0];
    public byte[,] Brightness { get; private set; } = new byte[0, 0];
    /// <summary>Ramp index per cell, row-major (row * Columns + col). Same data as Chars, cheaper to consume.</summary>
    public byte[] LevelMap { get; private set; } = Array.Empty<byte>();
    /// <summary>Colour tone per cell (0 .. Tones-1).</summary>
    public byte[] ToneMap { get; private set; } = Array.Empty<byte>();
    /// <summary>Bloom glow per cell (0 .. GlowLevels-1).</summary>
    public byte[] GlowMap { get; private set; } = Array.Empty<byte>();

    // ---- Per-frame options (reset in Begin) ----
    /// <summary>Points nearer the camera look brighter. Scenes with their own lighting turn it off.</summary>
    public bool DepthCue { get; set; } = true;
    /// <summary>Blur bright cells into a soft background glow.</summary>
    public bool Bloom { get; set; }

    private float[] _z = Array.Empty<float>();      // nearest depth per cell (z-buffer)
    private float[] _shade = Array.Empty<float>();  // shading of the nearest point
    private byte[] _tone = Array.Empty<byte>();     // tone of the nearest point
    private ushort[] _hits = Array.Empty<ushort>(); // how many points landed in the cell (stroke density)
    private float[] _bloomA = Array.Empty<float>(), _bloomB = Array.Empty<float>();

    private float _cx, _cy, _sx, _sy;
    private bool _disc;
    private float _discCol, _discRow, _discRadius, _discZ;

    /// <summary>Rows that fit a pixel area for a given column count and font cell aspect.</summary>
    public static int RowsFor(int columns, int widthPx, int heightPx, float cellAspect)
    {
        float cellW = widthPx / (float)Math.Max(1, columns);
        return Math.Max(1, (int)(heightPx / (cellW * cellAspect)));
    }

    public void Resize(int columns, int rows, float cellAspect, string? ramp = null)
    {
        if (ramp != null && ramp.Length >= 2) Ramp = ramp;
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);
        if (columns != Columns || rows != Rows)
        {
            Columns = columns;
            Rows = rows;
            int n = columns * rows;
            Chars = new char[rows, columns];
            Brightness = new byte[rows, columns];
            LevelMap = new byte[n];
            ToneMap = new byte[n];
            GlowMap = new byte[n];
            _z = new float[n];
            _shade = new float[n];
            _tone = new byte[n];
            _hits = new ushort[n];
            _bloomA = new float[n];
            _bloomB = new float[n];
        }
        CellAspect = cellAspect;

        // Work in "cell widths" on both axes so the picture isn't stretched by tall cells.
        float widthCells = Columns, heightCells = Rows * CellAspect;
        float unit = Math.Min(widthCells, heightCells) * 0.5f;
        _cx = Columns * 0.5f;
        _cy = Rows * 0.5f;
        _sx = unit * CameraDistance;
        _sy = _sx / CellAspect;
    }

    /// <summary>Half the visible width/height in world units at the camera distance (for scenes that span the screen).</summary>
    public Vector2 VisibleHalfExtent => new(Columns * 0.5f * CameraDistance / _sx, Rows * 0.5f * CameraDistance / _sy);

    /// <summary>Width of one cell in world units at the scene center (z = 0).</summary>
    public float WorldPerCell => CameraDistance / _sx;

    public void Begin()
    {
        Array.Fill(_z, float.MaxValue);
        Array.Clear(_hits);
        DepthCue = true;
        Bloom = false;
        _disc = false;
    }

    /// <summary>
    /// Keeps a disc empty (no characters, no glow) except where a point lies in front of
    /// <paramref name="center"/>: a black hole's shadow with a crisp edge, with the near disk passing in front.
    /// </summary>
    public void SetShadowDisc(in Vector3 center, float worldRadius)
    {
        float z = center.Z + CameraDistance;
        if (z < 0.2f) return;
        _disc = true;
        _discZ = z;
        _discCol = _cx + center.X / z * _sx;
        _discRow = _cy - center.Y / z * _sy;
        _discRadius = worldRadius / z * _sx; // in cell widths
    }

    /// <summary>Projects one point. <paramref name="shade"/> (0..1) is the scene's lighting for it;
    /// <paramref name="tone"/> (0..1) its colour heat, 0 = deep tint, ~0.67 = the base colour, 1 = near white.</summary>
    public void Plot(in Vector3 p, float shade = 1f, float tone = BaseTone / (float)(Tones - 1))
    {
        float z = p.Z + CameraDistance;
        if (z < 0.2f) return;
        float inv = 1f / z;
        float col = _cx + p.X * inv * _sx;
        float row = _cy - p.Y * inv * _sy;
        if (col < 0 || row < 0) return;
        int c = (int)col, r = (int)row;
        if (c >= Columns || r >= Rows) return;

        int i = r * Columns + c;
        if (_hits[i] < ushort.MaxValue) _hits[i]++;
        if (z < _z[i])
        {
            _z[i] = z;
            _shade[i] = shade;
            _tone[i] = (byte)Math.Clamp((int)(tone * (Tones - 1) + 0.5f), 0, Tones - 1);
        }
    }

    /// <summary>
    /// Draws a 3D segment as dots. <paramref name="density"/> scales dots per screen cell;
    /// <paramref name="thickness"/> above 1 adds parallel strokes around the line for a bolder look.
    /// </summary>
    public void Line(in Vector3 a, in Vector3 b, float density = 1f, float thickness = 1f, float shade = 1f)
    {
        // Screen-space length decides how many samples are needed.
        float za = Math.Max(0.2f, a.Z + CameraDistance), zb = Math.Max(0.2f, b.Z + CameraDistance);
        float dc = (a.X / za - b.X / zb) * _sx, dr = (a.Y / za - b.Y / zb) * _sy;
        float cells = MathF.Sqrt(dc * dc + dr * dr * CellAspect * CellAspect) + 1f;
        int n = Math.Clamp((int)(cells * 1.6f * density), 2, 4000);

        Stroke(a, b, n, shade);
        if (thickness <= 1.15f) return;

        // Extra strokes offset on two axes perpendicular to the line.
        Vector3 dir = b - a;
        float len = dir.Length();
        if (len < 1e-5f) return;
        dir /= len;
        Vector3 helper = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(dir, helper));
        Vector3 v = Vector3.Cross(dir, u);
        float r = 0.011f * (thickness - 1f) * CameraDistance / 4f;
        Stroke(a + u * r, b + u * r, n, shade);
        Stroke(a - u * r, b - u * r, n, shade);
        if (thickness > 2f)
        {
            Stroke(a + v * r, b + v * r, n, shade);
            Stroke(a - v * r, b - v * r, n, shade);
        }
    }

    private void Stroke(in Vector3 a, in Vector3 b, int n, float shade)
    {
        float step = 1f / (n - 1);
        for (int i = 0; i < n; i++)
            Plot(Vector3.Lerp(a, b, i * step), shade);
    }

    /// <summary>Resolves the z-buffer into characters, brightness, tones and glow.</summary>
    public void End()
    {
        // Depth cue: points nearer than the scene center are brighter.
        float near = CameraDistance - 1.6f, far = CameraDistance + 1.6f;
        float invRange = 1f / (far - near);
        int cols = Columns, top = LevelCount - 1;
        float r2 = _discRadius * _discRadius;

        for (int i = 0; i < _hits.Length; i++)
        {
            byte level = 0;
            int hits = _hits[i];
            if (hits > 0)
            {
                float density = Math.Min(1f, hits / 3f);
                float intensity = _shade[i] * (0.72f + 0.28f * density);
                if (DepthCue) intensity *= 0.35f + 0.65f * Math.Clamp((far - _z[i]) * invRange, 0f, 1f);
                level = (byte)Math.Clamp(1 + (int)(intensity * (top - 0.001f)), 1, top);
            }

            int r = i / cols, c = i - r * cols;
            if (_disc && level != 0 && _z[i] >= _discZ - 0.02f)
            {
                // Inside the shadow, and not in front of it: the cell stays black.
                float dx = c + 0.5f - _discCol, dy = (r + 0.5f - _discRow) * CellAspect;
                if (dx * dx + dy * dy < r2) level = 0;
            }

            LevelMap[i] = level;
            ToneMap[i] = level == 0 ? (byte)0 : _tone[i];
            Chars[r, c] = Ramp[level];
            Brightness[r, c] = (byte)(level * 255 / top);
        }

        if (Bloom) ComputeBloom(); else Array.Clear(GlowMap);
    }

    /// <summary>
    /// Soft glow around bright cells: keep only the brightest levels, box-blur them across the cell grid
    /// (2 cells wide, 1 tall since cells are tall), and quantize into a few background-glow levels.
    /// </summary>
    private void ComputeBloom()
    {
        int cols = Columns, rows = Rows, top = LevelCount - 1;
        float threshold = top * 0.55f;
        for (int i = 0; i < _bloomA.Length; i++)
            _bloomA[i] = LevelMap[i] >= threshold ? LevelMap[i] / (float)top : 0f;

        // Horizontal pass, radius 2
        for (int r = 0; r < rows; r++)
        {
            int row = r * cols;
            for (int c = 0; c < cols; c++)
            {
                float s = 0;
                for (int k = -2; k <= 2; k++)
                {
                    int cc = c + k;
                    if ((uint)cc < (uint)cols) s += _bloomA[row + cc];
                }
                _bloomB[row + c] = s * 0.2f;
            }
        }
        // Vertical pass, radius 1
        float r2 = _discRadius * _discRadius;
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            float s = _bloomB[r * cols + c];
            if (r > 0) s += _bloomB[(r - 1) * cols + c];
            if (r < rows - 1) s += _bloomB[(r + 1) * cols + c];
            s *= 1f / 3f;

            if (_disc)
            {
                float dx = c + 0.5f - _discCol, dy = (r + 0.5f - _discRow) * CellAspect;
                if (dx * dx + dy * dy < r2) s = 0; // nothing glows inside the shadow
            }
            GlowMap[r * cols + c] = (byte)Math.Clamp((int)(s * 1.8f * (GlowLevels - 1) + 0.35f), 0, GlowLevels - 1);
        }
    }
}
