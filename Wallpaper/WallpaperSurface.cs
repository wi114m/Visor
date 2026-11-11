using System.Runtime.InteropServices;

namespace Visor.Wallpaper;

/// <summary>
/// One wallpaper window per monitor, parented into the desktop behind the icons. Frames are drawn
/// on the render thread into a DIB section; only rows whose cells changed are copied to the screen.
/// </summary>
internal sealed class WallpaperSurface : NativeWindow, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT { public IntPtr hdc; public bool fErase; public DesktopHost.RECT rc; public bool restore, incUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] reserved; }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();

    private const int WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, WM_NCHITTEST = 0x0084, HTTRANSPARENT = -1;
    private const uint SRCCOPY = 0x00CC0020;

    public Rectangle ScreenRect { get; }
    public DesktopHost.Target Host { get; }
    /// <summary>A window covers this monitor completely; skip rendering it.</summary>
    public volatile bool Occluded;

    private readonly object _gdi = new();
    private readonly AsciiRenderer _renderer = new();
    private GlyphAtlas? _atlas;
    private IntPtr _memDc, _dib, _oldBmp, _bits;
    private int _w, _h, _ox, _oy;
    private ushort[] _shown = Array.Empty<ushort>(); // atlas tile currently on screen per cell
    private string _ramp = AsciiRenderer.DefaultRamp;
    private bool _fullRepaint = true;

    // Pending configuration, applied on the render thread at the start of a frame.
    private volatile bool _reconfigure = true;
    private int _cols = 96;
    private Color _color = Color.Lime;

    public WallpaperSurface(Rectangle screenRect, DesktopHost.Target host)
    {
        ScreenRect = screenRect;
        Host = host;
        _w = screenRect.Width;
        _h = screenRect.Height;

        CreateHandle(new CreateParams
        {
            Caption = "Visor ASCII wallpaper",
            Style = unchecked((int)0x80000000), // WS_POPUP until re-parented
            ExStyle = 0x80 | 0x08000000,        // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            X = screenRect.X, Y = screenRect.Y, Width = _w, Height = _h,
        });
        CreateBuffer();
        DesktopHost.Attach(Handle, host, screenRect);
    }

    /// <summary>True while the window still sits in the desktop (Explorer restarts destroy it).</summary>
    public bool Alive => Handle != IntPtr.Zero && DesktopHost.IsWindow(Handle) && DesktopHost.GetParent(Handle) == Host.Parent;

    public void Configure(int columns, Color color)
    {
        _cols = columns;
        _color = color;
        _reconfigure = true;
    }

    private void CreateBuffer()
    {
        var screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(screenDc);
        ReleaseDC(IntPtr.Zero, screenDc);
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32 };
        _dib = CreateDIBSection(_memDc, ref bi, 0, out _bits, IntPtr.Zero, 0);
        _oldBmp = SelectObject(_memDc, _dib);
    }

    /// <summary>Render thread: draws one frame of the scene and pushes changed rows to the screen.</summary>
    public unsafe void RenderFrame(IAsciiScene scene, float time, float thickness)
    {
        if (_reconfigure || !string.Equals(scene.Ramp, _ramp, StringComparison.Ordinal)) ApplyConfiguration(scene.Ramp);
        var r = _renderer;
        r.Begin();
        scene.Render(r, time, thickness);
        r.End();

        var atlas = _atlas!;
        int cols = r.Columns, rows = r.Rows, cw = atlas.CellW, ch = atlas.CellH;
        IntPtr dc = GetDC(Handle);
        if (dc == IntPtr.Zero) return;
        try
        {
            lock (_gdi)
            {
                int* px = (int*)_bits;
                if (_fullRepaint)
                {
                    new Span<int>(px, _w * _h).Clear();
                    Array.Clear(_shown);
                }
                for (int row = 0; row < rows; row++)
                {
                    int first = -1, last = -1, baseIndex = row * cols;
                    for (int col = 0; col < cols; col++)
                    {
                        ushort tile = (ushort)atlas.IndexFor(r, baseIndex + col);
                        if (tile == _shown[baseIndex + col]) continue;
                        _shown[baseIndex + col] = tile;
                        atlas.Blit(px, _w, _ox + col * cw, _oy + row * ch, tile);
                        if (first < 0) first = col;
                        last = col;
                    }
                    if (first >= 0 && !_fullRepaint)
                    {
                        GdiFlush();
                        BitBlt(dc, _ox + first * cw, _oy + row * ch, (last - first + 1) * cw, ch, _memDc, _ox + first * cw, _oy + row * ch, SRCCOPY);
                    }
                }
                if (_fullRepaint)
                {
                    GdiFlush();
                    BitBlt(dc, 0, 0, _w, _h, _memDc, 0, 0, SRCCOPY);
                    _fullRepaint = false;
                }
            }
        }
        finally { ReleaseDC(Handle, dc); }
    }

    private void ApplyConfiguration(string ramp)
    {
        _ramp = ramp;
        _reconfigure = false;
        int cols = Math.Clamp(_cols, 10, 400);
        int cellW = Math.Max(3, _w / cols);
        int cellH = Math.Max(4, (int)MathF.Round(cellW * GlyphAtlas.CellAspect));
        int rows = Math.Max(1, _h / cellH);
        _atlas = new GlyphAtlas(cellW, cellH, _color, ramp);
        _renderer.Resize(cols, rows, cellH / (float)cellW, ramp);
        _ox = (_w - cols * cellW) / 2;
        _oy = (_h - rows * cellH) / 2;
        if (_shown.Length != cols * rows) _shown = new ushort[cols * rows];
        _fullRepaint = true;
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_ERASEBKGND:
                m.Result = (IntPtr)1;
                return;
            case WM_NCHITTEST:
                m.Result = (IntPtr)HTTRANSPARENT; // clicks belong to the desktop
                return;
            case WM_PAINT:
                var hdc = BeginPaint(Handle, out var ps);
                lock (_gdi)
                {
                    if (_memDc != IntPtr.Zero)
                        BitBlt(hdc, ps.rc.Left, ps.rc.Top, ps.rc.Right - ps.rc.Left, ps.rc.Bottom - ps.rc.Top, _memDc, ps.rc.Left, ps.rc.Top, SRCCOPY);
                }
                EndPaint(Handle, ref ps);
                return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
        lock (_gdi)
        {
            if (_memDc != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldBmp);
                DeleteObject(_dib);
                DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
        }
    }
}
