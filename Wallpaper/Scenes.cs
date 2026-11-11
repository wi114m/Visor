using System.Numerics;

namespace Visor.Wallpaper;

/// <summary>A 3D figure drawn by <see cref="AsciiRenderer"/>. Implementations must not allocate in <see cref="Render"/>.</summary>
public interface IAsciiScene
{
    /// <summary>Stable id stored in settings.</summary>
    string Id { get; }
    string Title { get; }
    /// <summary>False for solid surfaces, where stroke thickness has no meaning.</summary>
    bool UsesThickness { get; }
    /// <summary>Character ramp from dark to bright (index 0 must be a space).</summary>
    string Ramp => AsciiRenderer.DefaultRamp;
    /// <param name="time">Animation time in seconds, already scaled by the speed setting.</param>
    /// <param name="thickness">Stroke density multiplier (1 = normal).</param>
    void Render(AsciiRenderer r, float time, float thickness);
}

/// <summary>A scene with its own settings section (applied whenever settings change).</summary>
public interface IConfigurableScene
{
    void Apply(WallpaperSettings settings);
}

public static class AsciiScenes
{
    public static readonly (string Id, string Title)[] All =
    {
        ("fusilli", "Fusilli"),
        ("cubes", "Cubes"),
        ("bigcube", "Big Cube"),
        ("dna", "DNA"),
        ("blackhole", "Black Hole"),
    };

    public static IAsciiScene Create(string id) => id switch
    {
        "cubes" => new CubesScene(),
        "bigcube" => new BigCubeScene(),
        "dna" => new DnaScene(),
        "blackhole" => new BlackHoleScene(),
        _ => new FusilliScene(),
    };

    // Shared light coming from the upper left, slightly towards the viewer.
    internal static readonly Vector3 Light = Vector3.Normalize(new Vector3(-0.45f, 0.6f, -0.65f));

    internal static Matrix4x4 Rotation(float x, float y, float z) =>
        Matrix4x4.CreateRotationX(x) * Matrix4x4.CreateRotationY(y) * Matrix4x4.CreateRotationZ(z);
}

/// <summary>Two corkscrew pastas: helicoid surfaces with three blades, spinning on their long axis.</summary>
public sealed class FusilliScene : IAsciiScene
{
    public string Id => "fusilli";
    public string Title => "Fusilli";
    public bool UsesThickness => false;

    private const int Blades = 3, Radial = 7, Along = 190;
    private const float Length = 1.75f, Radius = 0.3f, Turns = 2.2f;
    private readonly Vector3[] _points = new Vector3[Blades * Radial * Along];
    private readonly Vector3[] _normals = new Vector3[Blades * Radial * Along];

    public FusilliScene()
    {
        // Helicoid along the local Y axis: p(s, u) = (s cos(ku + b), u, s sin(ku + b)).
        float k = MathF.Tau * Turns / Length;
        int i = 0;
        for (int b = 0; b < Blades; b++)
        for (int a = 0; a < Along; a++)
        for (int s = 0; s < Radial; s++)
        {
            float u = -Length / 2 + Length * a / (Along - 1);
            float rad = Radius * (0.18f + 0.82f * s / (Radial - 1));
            float ang = k * u + b * MathF.Tau / Blades;
            float c = MathF.Cos(ang), sn = MathF.Sin(ang);
            _points[i] = new Vector3(rad * c, u, rad * sn);
            // Surface normal = d/ds x d/du, normalized.
            _normals[i] = Vector3.Normalize(new Vector3(sn, -rad * k, -c));
            i++;
        }
    }

    public void Render(AsciiRenderer r, float t, float thickness)
    {
        for (int pasta = 0; pasta < 2; pasta++)
        {
            float side = pasta == 0 ? -1f : 1f;
            var m = Matrix4x4.CreateRotationY(t * 1.1f * side)                    // spin around its own axis
                    * Matrix4x4.CreateRotationZ(0.32f * side + 0.12f * MathF.Sin(t * 0.4f))
                    * Matrix4x4.CreateRotationY(t * 0.25f)                        // the pair slowly turns
                    * Matrix4x4.CreateTranslation(side * 0.62f, 0, 0);
            for (int i = 0; i < _points.Length; i++)
            {
                var p = Vector3.Transform(_points[i], m);
                var n = Vector3.TransformNormal(_normals[i], m);
                float lit = 0.22f + 0.78f * MathF.Abs(Vector3.Dot(n, AsciiScenes.Light));
                r.Plot(p, lit);
            }
        }
    }
}

/// <summary>Wireframe cube helper shared by the cube scenes.</summary>
internal static class Cube
{
    private static readonly Vector3[] Corners =
    {
        new(-1, -1, -1), new(1, -1, -1), new(1, 1, -1), new(-1, 1, -1),
        new(-1, -1, 1), new(1, -1, 1), new(1, 1, 1), new(-1, 1, 1),
    };
    private static readonly (int A, int B)[] Edges =
    {
        (0, 1), (1, 2), (2, 3), (3, 0), (4, 5), (5, 6), (6, 7), (7, 4), (0, 4), (1, 5), (2, 6), (3, 7),
    };

    public static void Draw(AsciiRenderer r, in Matrix4x4 m, float density, float thickness, Span<Vector3> scratch)
    {
        for (int i = 0; i < 8; i++) scratch[i] = Vector3.Transform(Corners[i], m);
        foreach (var (a, b) in Edges) r.Line(scratch[a], scratch[b], density, thickness);
    }
}

/// <summary>Two wireframe cubes rotating independently.</summary>
public sealed class CubesScene : IAsciiScene
{
    public string Id => "cubes";
    public string Title => "Cubes";
    public bool UsesThickness => true;

    public void Render(AsciiRenderer r, float t, float thickness)
    {
        Span<Vector3> v = stackalloc Vector3[8];
        var left = Matrix4x4.CreateScale(0.46f) * AsciiScenes.Rotation(t * 0.7f, t * 1.1f, t * 0.3f)
                   * Matrix4x4.CreateTranslation(-0.82f, 0.08f * MathF.Sin(t * 0.8f), 0);
        var right = Matrix4x4.CreateScale(0.46f) * AsciiScenes.Rotation(-t * 0.9f, t * 0.5f, -t * 0.8f)
                    * Matrix4x4.CreateTranslation(0.82f, -0.08f * MathF.Sin(t * 0.8f), 0);
        Cube.Draw(r, left, 1f * thickness, thickness, v);
        Cube.Draw(r, right, 1f * thickness, thickness, v);
    }
}

/// <summary>One large cube at a fixed distance.</summary>
public sealed class BigCubeScene : IAsciiScene
{
    public string Id => "bigcube";
    public string Title => "Big Cube";
    public bool UsesThickness => true;

    public void Render(AsciiRenderer r, float t, float thickness)
    {
        Span<Vector3> v = stackalloc Vector3[8];
        var m = Matrix4x4.CreateScale(0.5f) * AsciiScenes.Rotation(t * 0.45f, t * 0.7f, t * 0.2f);
        Cube.Draw(r, m, 1.2f * thickness, thickness, v);
    }
}

/// <summary>A DNA double helix with base-pair rungs, endlessly travelling along the screen diagonal.</summary>
public sealed class DnaScene : IAsciiScene
{
    public string Id => "dna";
    public string Title => "DNA";
    public bool UsesThickness => true;

    private const float HelixRadius = 0.3f, Pitch = 1.25f, RungStep = 0.16f, Travel = 0.35f;

    public void Render(AsciiRenderer r, float t, float thickness)
    {
        // Axis from lower left to upper right, long enough to cross the whole screen.
        var ext = r.VisibleHalfExtent;
        var axis = Vector3.Normalize(new Vector3(ext.X, ext.Y, 0));
        float half = new Vector2(ext.X, ext.Y).Length() + 0.6f;
        var u = new Vector3(-axis.Y, axis.X, 0);        // perpendicular in the screen plane
        var w = Vector3.UnitZ;                          // perpendicular towards the viewer

        float k = MathF.Tau / Pitch;
        float shift = (t * Travel) % Pitch;             // pattern scrolls along the axis, seamlessly
        float spin = t * 0.6f;

        // Strands
        int n = Math.Clamp((int)(half * 2 * 70 * thickness), 200, 6000);
        for (int i = 0; i < n; i++)
        {
            float s = -half + 2 * half * i / (n - 1);
            float ang = k * (s - shift) + spin;
            var c = axis * s;
            float cs = MathF.Cos(ang), sn = MathF.Sin(ang);
            var off = (u * cs + w * sn) * HelixRadius;
            r.Plot(c + off, 0.55f + 0.45f * MathF.Abs(cs));
            r.Plot(c - off, 0.55f + 0.45f * MathF.Abs(cs));
        }

        // Rungs move with the pattern
        float first = -half + ((shift - -half) % RungStep + RungStep) % RungStep;
        for (float s = first; s <= half; s += RungStep)
        {
            float ang = k * (s - shift) + spin;
            var c = axis * s;
            var off = (u * MathF.Cos(ang) + w * MathF.Sin(ang)) * HelixRadius;
            r.Line(c + off * 0.92f, c - off * 0.92f, 0.8f * thickness, 1f, 0.7f);
        }
    }
}

/// <summary>
/// "Gargantua": a black hole seen almost edge-on. A pitch-black shadow with a thin bright photon ring;
/// a Keplerian accretion disk (inner rings orbit faster, so its clumpy texture shears); Doppler beaming
/// (the approaching side is brighter); fake gravitational lensing that lifts the far side of the disk
/// over the shadow and mirrors a thinner arc under it; spiralling infall; twinkling, lensed stars.
/// Geometry is precomputed; Render only transforms and plots (no allocations).
/// </summary>
public sealed class BlackHoleScene : IAsciiScene, IConfigurableScene
{
    public string Id => "blackhole";
    public string Title => "Black Hole";
    /// <summary>Thickness scales how many disk particles are drawn.</summary>
    public bool UsesThickness => true;
    public string Ramp => " .,:;-=+*#%@";

    private const float Shadow = 0.26f, Inner = 0.36f, Outer = 1.3f, Omega0 = 0.9f;
    private const int MaxDisk = 15000, MaxStars = 480, Infall = 48;

    // Disk particles, co-moving: radius, starting angle, angular speed, texture brightness.
    private readonly float[] _r = new float[MaxDisk], _a0 = new float[MaxDisk], _w = new float[MaxDisk], _tex = new float[MaxDisk];
    // Stars: normalized screen position, brightness, twinkle phase and rate.
    private readonly Vector2[] _star = new Vector2[MaxStars];
    private readonly float[] _starB = new float[MaxStars], _starPh = new float[MaxStars], _starRate = new float[MaxStars];
    // Infalling clumps: phase, angle, speed.
    private readonly float[] _inPh = new float[Infall], _inAng = new float[Infall], _inSpeed = new float[Infall];

    // Settings (written by the UI thread, read per frame).
    private float _tiltDeg = 78f, _lens = 1f, _doppler = 0.8f, _stars = 1f;
    private bool _bloom = true;

    public BlackHoleScene()
    {
        var rnd = new Random(1337);
        for (int i = 0; i < MaxDisk; i++)
        {
            float r = Inner + (Outer - Inner) * MathF.Pow(rnd.NextSingle(), 1.7f); // denser near the hot inner edge
            float a = rnd.NextSingle() * MathF.Tau;
            _r[i] = r;
            _a0[i] = a;
            _w[i] = Omega0 * MathF.Pow(Inner / r, 1.5f); // Kepler: omega ~ r^-1.5
            // Texture in the disk's own frame, so it rotates (and shears) with the gas:
            // turbulent clumps from value noise plus thin bright lanes, and a little grain.
            float x = MathF.Cos(a) * r * 5.5f, y = MathF.Sin(a) * r * 5.5f;
            float clumps = Noise(x, y) * 0.65f + Noise(x * 2.3f + 17, y * 2.3f - 5) * 0.35f;
            float lanes = 0.5f + 0.5f * MathF.Sin(r * 46f + clumps * 4f);
            _tex[i] = 0.4f + 0.95f * clumps * clumps + 0.45f * MathF.Pow(lanes, 6) + 0.15f * rnd.NextSingle();
        }
        for (int i = 0; i < MaxStars; i++)
        {
            _star[i] = new Vector2(rnd.NextSingle() * 2 - 1, rnd.NextSingle() * 2 - 1);
            bool bright = rnd.NextSingle() < 0.1f;
            _starB[i] = bright ? 0.6f + 0.35f * rnd.NextSingle() : 0.1f + 0.16f * rnd.NextSingle();
            _starPh[i] = rnd.NextSingle() * MathF.Tau;
            _starRate[i] = 0.4f + 1.6f * rnd.NextSingle();
        }
        for (int i = 0; i < Infall; i++)
        {
            _inPh[i] = rnd.NextSingle();
            _inAng[i] = rnd.NextSingle() * MathF.Tau;
            _inSpeed[i] = 0.035f + 0.05f * rnd.NextSingle();
        }
    }

    public void Apply(WallpaperSettings s)
    {
        var b = s.BlackHole;
        _tiltDeg = b.DiskTilt;
        _lens = b.Lensing;
        _doppler = b.Doppler;
        _stars = b.StarDensity;
        _bloom = b.Bloom;
    }

    public void Render(AsciiRenderer r, float t, float thickness)
    {
        r.DepthCue = false;   // this scene does its own lighting
        r.Bloom = _bloom;
        r.SetShadowDisc(Vector3.Zero, Shadow);

        // Disk orientation: tilt from edge-on, with a slow +-3 degree camera drift so the scene breathes.
        float drift = 3f * MathF.Sin(t * MathF.Tau / 45f);
        float inc = (90f - _tiltDeg + drift) * MathF.PI / 180f;
        var m = Matrix4x4.CreateRotationX(-inc) * Matrix4x4.CreateRotationZ(-0.05f + 0.015f * MathF.Sin(t * MathF.Tau / 60f));
        float einstein = Shadow * 1.18f * _lens; // lensing scale: images hug the shadow edge
        float cell = r.WorldPerCell;

        DrawStars(r, t, einstein * 1.15f, cell);
        DrawDisk(r, t, m, einstein, thickness);
        DrawInfall(r, t, m, einstein);
        DrawPhotonRing(r, t, cell);
    }

    private void DrawDisk(AsciiRenderer r, float t, in Matrix4x4 m, float einstein, float thickness)
    {
        int n = Math.Clamp((int)(5200 * thickness), 1500, MaxDisk);
        for (int i = 0; i < n; i++)
        {
            float rad = _r[i], a = _a0[i] + _w[i] * t;
            float c = MathF.Cos(a), s = MathF.Sin(a);
            var p = Vector3.Transform(new Vector3(rad * c, 0, rad * s), m);

            // Doppler beaming: velocity component towards the camera (which looks down +Z).
            float approach = -Vector3.TransformNormal(new Vector3(-s, 0, c), m).Z;
            float beam = Math.Max(0.15f, 1f + _doppler * 0.9f * approach);
            float heat = MathF.Pow(Inner / rad, 1.5f);
            float shade = MathF.Pow(heat * _tex[i] * beam, 0.8f) * 1.05f;
            float tone = Math.Clamp(0.12f + 0.88f * MathF.Pow(Inner / rad, 1.1f) * (0.8f + 0.3f * approach * _doppler), 0f, 1f);

            Plot(r, p, shade, tone, einstein, secondary: (i & 1) == 0);
        }
    }

    /// <summary>
    /// Plots a disk point, applying fake lensing to the part behind the hole: thin-lens images at radii
    /// (b +- sqrt(b^2 + 4E^2)) / 2. The outer image lifts the far disk above the shadow; the inner one
    /// appears mirrored below it as a thinner, dimmer arc.
    /// </summary>
    private static void Plot(AsciiRenderer r, in Vector3 p, float shade, float tone, float einstein, bool secondary)
    {
        float k = einstein * SmoothStep(-0.12f, 0.35f, p.Z); // only what is behind the hole is lensed
        if (k < 0.002f) { r.Plot(p, shade, tone); return; }

        float b = MathF.Sqrt(p.X * p.X + p.Y * p.Y);
        if (b < 1e-4f) b = 1e-4f;
        float root = MathF.Sqrt(b * b + 4 * k * k);
        float outer = (b + root) * 0.5f, inner = (root - b) * 0.5f;
        float ux = p.X / b, uy = p.Y / b;
        r.Plot(new Vector3(ux * outer, uy * outer, p.Z), shade, tone);
        if (secondary && inner > Shadow * 1.05f)
            r.Plot(new Vector3(-ux * inner, -uy * inner, p.Z), shade * 0.65f, tone);
    }

    private void DrawInfall(AsciiRenderer r, float t, in Matrix4x4 m, float einstein)
    {
        for (int i = 0; i < Infall; i++)
        {
            float f = (t * _inSpeed[i] + _inPh[i]) % 1f;
            float rad = Outer * 0.95f + (Shadow * 1.1f - Outer * 0.95f) * MathF.Pow(f, 1.6f); // speeds up as it falls
            float a = _inAng[i] + Omega0 * MathF.Pow(Inner / rad, 1.5f) * t * 0.6f + f * 7f; // spirals in
            var p = Vector3.Transform(new Vector3(rad * MathF.Cos(a), 0, rad * MathF.Sin(a)), m);
            Plot(r, p, 0.55f + 0.6f * f, 0.5f + 0.5f * f, einstein, secondary: false); // fades into the ring
        }
    }

    private static void DrawPhotonRing(AsciiRenderer r, float t, float cell)
    {
        float pulse = 1f + 0.1f * MathF.Sin(t * 0.9f);
        // One to two characters thick, hugging the shadow; slightly in front so the shadow mask keeps it.
        for (int band = 0; band < 2; band++)
        {
            float rr = Shadow + cell * (0.5f + 0.6f * band);
            int n = (int)(MathF.Tau * rr / cell * 3f) + 24;
            float shade = (band == 0 ? 1.2f : 0.8f) * pulse;
            for (int i = 0; i < n; i++)
            {
                float a = MathF.Tau * i / n;
                r.Plot(new Vector3(rr * MathF.Cos(a), rr * MathF.Sin(a), -0.06f), shade, 1f);
            }
        }
    }

    private void DrawStars(AsciiRenderer r, float t, float einstein, float cell)
    {
        var ext = r.VisibleHalfExtent;
        int n = Math.Clamp((int)(140 * _stars), 0, MaxStars);
        for (int i = 0; i < n; i++)
        {
            var p = new Vector3(_star[i].X * ext.X, _star[i].Y * ext.Y, 0.6f); // behind the hole
            float shade = _starB[i] * (0.7f + 0.3f * MathF.Sin(t * _starRate[i] + _starPh[i]));
            float tone = _starB[i] > 0.5f ? 0.85f : 0.35f;

            // Lensing: push the star outward; near the ring it smears along the arc.
            float b = MathF.Max(1e-4f, MathF.Sqrt(p.X * p.X + p.Y * p.Y));
            float outer = (b + MathF.Sqrt(b * b + 4 * einstein * einstein)) * 0.5f;
            float ux = p.X / b, uy = p.Y / b;
            var q = new Vector3(ux * outer, uy * outer, p.Z);
            r.Plot(q, shade, tone);

            float stretch = outer / b; // tangential magnification
            int extra = Math.Min(4, (int)((stretch - 1.15f) * 3f));
            for (int k = 1; k <= extra; k++)
            {
                float d = k * cell * 0.9f;
                r.Plot(new Vector3(q.X - uy * d, q.Y + ux * d, q.Z), shade * 0.8f, tone);
                r.Plot(new Vector3(q.X + uy * d, q.Y - ux * d, q.Z), shade * 0.8f, tone);
            }
        }
    }

    private static float SmoothStep(float a, float b, float x)
    {
        float v = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return v * v * (3 - 2 * v);
    }

    /// <summary>Smooth 2D value noise in 0..1 (only used while building the disk texture).</summary>
    private static float Noise(float x, float y)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;
        fx = fx * fx * (3 - 2 * fx);
        fy = fy * fy * (3 - 2 * fy);
        float a = Hash(xi, yi), b = Hash(xi + 1, yi), c = Hash(xi, yi + 1), d = Hash(xi + 1, yi + 1);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    private static float Hash(int x, int y)
    {
        uint h = unchecked((uint)(x * 374761393 + y * 668265263));
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
    }
}
