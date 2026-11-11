namespace Visor.Wallpaper;

public enum GlyphColor { White, Green, Amber }

/// <summary>Live wallpaper settings, stored in Visor's config.json under "Wallpaper".</summary>
public sealed class WallpaperSettings
{
    public static readonly int[] FpsChoices = { 30, 45, 60, 90, 120 };

    public bool Enabled { get; set; }
    public string Scene { get; set; } = "fusilli";
    /// <summary>Rotation speed multiplier, 0.1 (slow) .. 3 (fast).</summary>
    public float Speed { get; set; } = 1f;
    public int Fps { get; set; } = 60;
    /// <summary>Stroke density multiplier for line scenes, 0.5 .. 3.</summary>
    public float Thickness { get; set; } = 1f;
    public GlyphColor Color { get; set; } = GlyphColor.Green;
    public int Columns { get; set; } = 96;
    public BlackHoleSettings BlackHole { get; set; } = new();
    /// <summary>Use a rendered ASCII frame as the Windows lock screen picture.</summary>
    public bool LockScreen { get; set; }
    /// <summary>The lock screen picture before Visor replaced it (restored when turned off).</summary>
    public string? LockScreenOriginal { get; set; }

    public void Normalize()
    {
        if (AsciiScenes.All.All(s => s.Id != Scene)) Scene = "fusilli";
        Speed = Math.Clamp(Speed, 0.1f, 3f);
        if (!FpsChoices.Contains(Fps)) Fps = 60;
        Thickness = Math.Clamp(Thickness, 0.5f, 3f);
        Columns = Math.Clamp(Columns, 40, 240);
        BlackHole ??= new BlackHoleSettings();
        BlackHole.Normalize();
    }

    public static System.Drawing.Color Rgb(GlyphColor c) => c switch
    {
        GlyphColor.White => System.Drawing.Color.FromArgb(232, 236, 240),
        GlyphColor.Amber => System.Drawing.Color.FromArgb(255, 176, 0),
        _ => System.Drawing.Color.FromArgb(57, 255, 110),
    };
}

/// <summary>Settings of the Black Hole scene.</summary>
public sealed class BlackHoleSettings
{
    /// <summary>Disk inclination from face-on, degrees (90 = exactly edge-on).</summary>
    public float DiskTilt { get; set; } = 78f;
    /// <summary>Gravitational lensing strength multiplier.</summary>
    public float Lensing { get; set; } = 1f;
    /// <summary>Doppler beaming strength (approaching side brighter).</summary>
    public float Doppler { get; set; } = 0.8f;
    /// <summary>Star density multiplier (0 = no stars).</summary>
    public float StarDensity { get; set; } = 1f;
    public bool Bloom { get; set; } = true;

    public void Normalize()
    {
        DiskTilt = Math.Clamp(DiskTilt, 60f, 88f);
        Lensing = Math.Clamp(Lensing, 0f, 2f);
        Doppler = Math.Clamp(Doppler, 0f, 1.5f);
        StarDensity = Math.Clamp(StarDensity, 0f, 3f);
    }
}
