using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using static Visor.Native;

namespace Visor;

/// <summary>
/// Window with per-pixel alpha (UpdateLayeredWindow). No WinForms controls: everything is drawn
/// into a persistent DIB section that GDI+ writes to directly, so a frame costs no allocations or copies.
/// </summary>
internal abstract class LayeredWindow : Form
{
    protected static readonly float S = SystemScale; // DPI scale
    private readonly Dictionary<(float, FontStyle, string), Font> _fonts = new();

    private IntPtr _memDc, _dib, _oldBmp;
    private Bitmap? _bmp;
    private int _bw, _bh;

    protected LayeredWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Text = "Visor";
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (ClickThrough) cp.ExStyle |= 0x20; // WS_EX_TRANSPARENT
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    /// <summary>Purely visual windows let every click fall through to whatever is below.</summary>
    protected virtual bool ClickThrough => false;

    protected Font F(float px, FontStyle style = FontStyle.Regular, string? family = null)
    {
        family ??= Theme.UiFont;
        var key = (px, style, family);
        if (!_fonts.TryGetValue(key, out var f))
            _fonts[key] = f = new Font(family, px * S, style, GraphicsUnit.Pixel);
        return f;
    }

    protected Font Icons(float px) => F(px, FontStyle.Regular, Theme.IconFont);

    protected abstract void Draw(Graphics g, int w, int h);

    public void Render() => RenderSize(Width, Height);

    /// <summary>Draws and pushes a frame. A different size also resizes the window (top-left stays put).</summary>
    protected void RenderSize(int w, int h) => RenderFrame(w, h, null);

    /// <summary>Draws and presents; with <paramref name="pos"/> the window also moves in the same atomic call.</summary>
    protected void RenderFrame(int w, int h, Point? pos)
    {
        if (!IsHandleCreated || IsDisposed || w <= 0 || h <= 0) return;
        EnsureBuffer(w, h);

        using (var g = Graphics.FromImage(_bmp!))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            Draw(g, w, h);
        }

        var size = new SIZE(w, h);
        var src = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = ConstantAlpha, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
        if (pos is Point p)
        {
            var dst = new POINT(p.X, p.Y);
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        else
        {
            UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, _memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
    }

    /// <summary>Whole-window opacity applied on top of the per-pixel alpha.</summary>
    protected byte ConstantAlpha { get; set; } = 255;

    /// <summary>Changes only the whole-window opacity of the last frame: no redraw, nearly free.</summary>
    protected void PresentWithAlpha(byte alpha)
    {
        ConstantAlpha = alpha;
        if (_bmp == null || !IsHandleCreated || IsDisposed) return;
        var size = new SIZE(_bw, _bh);
        var src = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
        UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, _memDc, ref src, 0, ref blend, 2);
    }

    private void EnsureBuffer(int w, int h)
    {
        if (_bmp != null && w == _bw && h == _bh) return;
        FreeBuffer();

        IntPtr screen = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);

        var bi = new BITMAPINFOHEADER
        {
            biSize = 40, biWidth = w, biHeight = -h /* top-down */, biPlanes = 1, biBitCount = 32,
        };
        _dib = CreateDIBSection(_memDc, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        _oldBmp = SelectObject(_memDc, _dib);
        // Premultiplied ARGB is exactly what UpdateLayeredWindow expects.
        _bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
        _bw = w; _bh = h;
    }

    private void FreeBuffer()
    {
        _bmp?.Dispose(); _bmp = null;
        if (_memDc != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldBmp);
            DeleteObject(_dib);
            DeleteDC(_memDc);
            _memDc = _dib = _oldBmp = IntPtr.Zero;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Render();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    protected static void Launch(string target, string? args = null)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                UseShellExecute = true,
                Arguments = args ?? "",
            });
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var f in _fonts.Values) f.Dispose();
        FreeBuffer();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Vsync-paced frame driver: a background thread waits on DwmFlush (next compositor frame)
/// and asks the UI thread to draw. Sleeps completely when no animation is running.
/// </summary>
internal sealed class FrameClock : IDisposable
{
    private readonly Control _owner;
    private readonly Action _frame;
    private readonly ManualResetEventSlim _run = new(false);
    private volatile bool _alive = true;
    private int _pending;

    public FrameClock(Control owner, Action frame)
    {
        _owner = owner;
        _frame = frame;
        new Thread(Loop) { IsBackground = true, Name = "Visor.FrameClock", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public bool Running => _run.IsSet;
    public void Start() => _run.Set();
    public void Stop() => _run.Reset();

    private void Loop()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_alive)
        {
            _run.Wait();
            if (!_alive) break;

            long t0 = sw.ElapsedTicks;
            int hr;
            try { hr = DwmFlush(); } catch { hr = -1; }
            // Fallback if the compositor returned instantly (nothing presented / DWM off).
            if (hr != 0 || (sw.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < 2) Thread.Sleep(1);

            if (Interlocked.Exchange(ref _pending, 1) != 0) continue; // the previous frame isn't drawn yet
            try
            {
                if (!_owner.IsHandleCreated) { Volatile.Write(ref _pending, 0); continue; }
                _owner.BeginInvoke(() =>
                {
                    Volatile.Write(ref _pending, 0);
                    if (_run.IsSet) _frame();
                });
            }
            catch { Volatile.Write(ref _pending, 0); }
        }
    }

    public void Dispose()
    {
        _alive = false;
        _run.Set();
    }
}
