using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Visor.Wallpaper;

/// <summary>
/// Apps can't run on the Windows lock screen, but its picture can be set. This renders a full-resolution
/// ASCII frame of the current wallpaper scene to a PNG and makes it the lock screen image, refreshing it
/// periodically. The previous picture is remembered and put back when the feature is turned off.
///
/// Uses the WinRT LockScreen API through raw COM (no Windows SDK projection assembly needed):
/// RoGetActivationFactory -> ILockScreenStatics.SetImageStreamAsync(CreateRandomAccessStreamOnFile(...)).
/// </summary>
internal static unsafe class LockScreenImage
{
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string s, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    [DllImport("shcore.dll", CharSet = CharSet.Unicode)] private static extern int CreateRandomAccessStreamOnFile(string path, uint mode, ref Guid iid, out IntPtr stream);

    private static Guid IID_ILockScreenStatics = new("3EE9D3AD-B607-40AE-B426-7631D9821269");
    private static Guid IID_IRandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA");
    private static Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    public static string ImageDir => Path.Combine(AppConfig.Dir, "lockscreen");

    /// <summary>Current lock screen picture as a file path (null if it isn't a local file, e.g. Spotlight).</summary>
    public static string? CurrentImagePath() => OnMta(() =>
    {
        IntPtr statics = Statics();
        try
        {
            var vt = *(IntPtr**)statics;
            IntPtr uri;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[6])(statics, &uri) != 0 || uri == IntPtr.Zero) return null;
            try
            {
                var uvt = *(IntPtr**)uri;
                IntPtr h;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)uvt[6])(uri, &h) != 0) return null; // get_AbsoluteUri
                try
                {
                    var p = WindowsGetStringRawBuffer(h, out uint len);
                    var s = new string(p, 0, (int)len);
                    return Uri.TryCreate(s, UriKind.Absolute, out var u) && u.IsFile ? u.LocalPath : null;
                }
                finally { WindowsDeleteString(h); }
            }
            finally { Marshal.Release(uri); }
        }
        finally { Marshal.Release(statics); }
    });

    /// <summary>Sets a local image file as the lock screen picture. Returns true on success.</summary>
    public static bool Set(string path) => OnMta(() =>
    {
        IntPtr statics = Statics();
        IntPtr stream = IntPtr.Zero, action = IntPtr.Zero, info = IntPtr.Zero;
        try
        {
            if (CreateRandomAccessStreamOnFile(path, 0 /* read */, ref IID_IRandomAccessStream, out stream) != 0) return false;
            var vt = *(IntPtr**)statics;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vt[9])(statics, stream, &action) != 0) return false; // SetImageStreamAsync
            if (Marshal.QueryInterface(action, ref IID_IAsyncInfo, out info) != 0) return false;
            var ivt = *(IntPtr**)info;
            for (int i = 0; i < 200; i++) // up to 10 s
            {
                int status;
                ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)ivt[7])(info, &status); // get_Status
                if (status == 1) return true;          // Completed
                if (status is 2 or 3) return false;    // Canceled / Error
                Thread.Sleep(50);
            }
            return false;
        }
        finally
        {
            if (info != IntPtr.Zero) Marshal.Release(info);
            if (action != IntPtr.Zero) Marshal.Release(action);
            if (stream != IntPtr.Zero) Marshal.Release(stream);
            Marshal.Release(statics);
        }
    });

    private static IntPtr Statics()
    {
        const string cls = "Windows.System.UserProfile.LockScreen";
        WindowsCreateString(cls, cls.Length, out var h);
        try
        {
            int hr = RoGetActivationFactory(h, ref IID_ILockScreenStatics, out var f);
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            return f;
        }
        finally { WindowsDeleteString(h); }
    }

    /// <summary>WinRT calls run on a fresh multithreaded-apartment thread (the UI thread is STA).</summary>
    private static T OnMta<T>(Func<T> f)
    {
        T result = default!;
        Exception? error = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception ex) { error = ex; } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        t.Join(15000);
        if (error != null) throw error;
        return result;
    }

    /// <summary>Renders one ASCII frame of the scene at the given pixel size and saves it as a PNG.</summary>
    public static string Render(WallpaperSettings s, Size px, float time)
    {
        var scene = AsciiScenes.Create(s.Scene);
        if (scene is IConfigurableScene cs) cs.Apply(s);
        var renderer = new AsciiRenderer();
        int cellW = Math.Max(3, px.Width / s.Columns);
        int cellH = Math.Max(4, (int)MathF.Round(cellW * GlyphAtlas.CellAspect));
        var atlas = new GlyphAtlas(cellW, cellH, WallpaperSettings.Rgb(s.Color), scene.Ramp);
        renderer.Resize(s.Columns, Math.Max(1, px.Height / cellH), cellH / (float)cellW, scene.Ramp);
        renderer.Begin();
        scene.Render(renderer, time, scene.UsesThickness ? s.Thickness : 1f);
        renderer.End();

        using var bmp = new Bitmap(px.Width, px.Height, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(Point.Empty, px), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        int* p = (int*)data.Scan0;
        int stride = data.Stride / 4;
        new Span<int>(p, stride * px.Height).Fill(unchecked((int)0xFF000000));
        int ox = (px.Width - renderer.Columns * cellW) / 2, oy = (px.Height - renderer.Rows * cellH) / 2;
        for (int r = 0; r < renderer.Rows; r++)
        for (int c = 0; c < renderer.Columns; c++)
        {
            int tile = atlas.IndexFor(renderer, r * renderer.Columns + c);
            if (tile != 0) atlas.Blit(p, stride, ox + c * cellW, oy + r * cellH, tile);
        }
        bmp.UnlockBits(data);

        Directory.CreateDirectory(ImageDir);
        // Alternate between two names: Windows caches the lock screen image by path.
        string a = Path.Combine(ImageDir, "visor-lock-a.png"), b = Path.Combine(ImageDir, "visor-lock-b.png");
        string target = File.Exists(a) && (!File.Exists(b) || File.GetLastWriteTimeUtc(a) > File.GetLastWriteTimeUtc(b)) ? b : a;
        bmp.Save(target, ImageFormat.Png);
        return target;
    }
}
