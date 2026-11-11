using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Win32;
using Visor.Assistant;
using static Visor.Native;

namespace Visor;

/// <summary>
/// The notch along the top edge of the primary screen. Collapsed: a small pill with the time.
/// On hover it springs open into a panel with clock, stats and quick actions.
///
/// - It never covers what you need: UI Automation checks what lies beneath, and if it's a button,
///   tab or text the notch slides along the top edge to the nearest clear spot (and back when clear).
/// - A side bubble holds the last background app: hover shows its title, click switches to it.
///
/// The window has a fixed size; only the shapes inside animate, and fully transparent pixels are
/// click-through. Sliding moves the window inside the same UpdateLayeredWindow call that draws it.
/// </summary>
internal sealed class NotchWindow : LayeredWindow
{
    // Logical sizes (before DPI scale). Fil = the concave "shoulders" that blend into the screen edge.
    private const float CW = 230, CH = 32, EW = 600, EH = 150, Fil = 10;
    private const float MaxX = 1.06f; // spring overshoot headroom
    // Side bubble: inner width for the icon, max title width, gap to the notch.
    private const float BH = 32, BBase = 34, BTitleMax = 200, BGap = 4;
    // Tucked (no free space): a tiny click-through marker at the top edge.
    private const float TW = 56, TH = 5;
    // Assistant (Jarvis) panel: the island grows into a wide pill with the orb and the conversation.
    private const float AW = 440, AH = 104;

    private sealed record Btn(RectangleF Rect, string Glyph, string Tip, Action Act);

    private readonly TrayApp _app;
    private readonly FrameClock _clock;
    private readonly RecentApps _recent;
    private readonly UiaProbe _probe;
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 40 };
    private readonly List<Btn> _buttons = new();
    private readonly float[] _hoverA;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly bool _debugPinned = Program.Debug;

    // Open/close spring (0 collapsed .. 1 expanded)
    private float _x, _v;
    private bool _want;
    // Horizontal placement spring: notch center in screen pixels
    private float _cx, _cxV, _cxTarget;
    private bool _bubbleLeft;
    // Side bubble springs: appear (0..1) and hover-expand (0..1)
    private float _bA, _bAV, _bH, _bHV;
    private bool _bubbleHovered, _bubbleDismissed;
    private float _titleW; // logical px
    private Bitmap? _icon;
    private string _title = "";

    private double _lastT;
    private int _hover = -1;
    private DateTime? _hoverStart;
    private DateTime _lastInside;
    private bool _hiddenForFullscreen;
    private bool _probing, _probeSoon = true;
    // Tucked away because every spot along the top would cover something.
    private bool _tucked;
    private float _tk, _tkV;
    private readonly System.Windows.Forms.Timer _edge = new() { Interval = 100 };
    private DateTime? _edgeStart;
    private DateTime _lastProbe;
    // Assistant
    private Jarvis? _jarvis;
    private readonly GlowOverlay _glow = new();
    private float _as, _asV, _glowI, _glowIV, _lvl;
    private double _lastPush;

    // VISOR_BENCH=1: the notch toggles itself and logs frame pacing + draw cost to bench.txt.
    private static readonly bool Bench = Environment.GetEnvironmentVariable("VISOR_BENCH") == "1";
    private readonly List<double> _benchDt = new(), _benchDraw = new();
    private int _benchToggles;

    public NotchWindow(TrayApp app)
    {
        _app = app;
        TopMost = true;
        BuildButtons();
        _hoverA = new float[_buttons.Count];

        _cx = _cxTarget = DefaultCenter;
        Bounds = new Rectangle(WindowPos, WindowSize);

        _clock = new FrameClock(this, Frame);
        _probe = new UiaProbe(this);
        _recent = new RecentApps();
        _recent.Changed += OnRecentChanged;
        _recent.ForegroundChanged += () => _probeSoon = true;

        _poll.Tick += (_, _) => Poll();
        _edge.Tick += (_, _) => EdgePoll();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        if (_debugPinned) { _want = true; _x = 1; }
        if (Bench) StartBench();
    }

    public void AttachAssistant(Jarvis j)
    {
        _jarvis = j;
        j.Changed += () =>
        {
            if (AssistActive) { _want = false; _hover = -1; }
            ApplyClickThrough();
            Kick();
        };
    }

    private bool AssistActive => _jarvis?.Visible == true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_recent is not null) OnRecentChanged();
    }

    // ---------- Geometry ----------

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float SmoothStep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static Rectangle Scr => Screen.PrimaryScreen!.Bounds;
    private static float DefaultCenter => Scr.Left + Scr.Width / 2f;
    private static float BubbleMaxW => BGap + 2 * Fil + BBase + 10 + BTitleMax;

    private static Size WindowSize => new(
        (int)MathF.Ceiling((EW + (EW - CW) * (MaxX - 1) + 2 * Fil + 2 * BubbleMaxW) * S) + 2,
        (int)MathF.Ceiling((EH + (EH - CH) * (MaxX - 1)) * S) + 2);

    private Point WindowPos => new((int)MathF.Round(_cx - WindowSize.Width / 2f), Scr.Top);

    /// <summary>Current notch shape in client pixels (always centered in the window).</summary>
    private RectangleF Shape()
    {
        float x = Math.Clamp(_x, -0.04f, MaxX);
        float tk = Math.Clamp(_tk, 0, 1);
        float a = Math.Clamp(_as, 0, 1.06f);
        float cw = Lerp(Lerp(CW, TW, tk), AW, a), ch = Lerp(Lerp(CH, TH, tk), AH, a);
        float w = (Lerp(cw, EW, x) + 2 * FilNow) * S;
        float h = Lerp(ch, EH, x) * S;
        return new RectangleF((Width - w) / 2f, 0, w, h);
    }

    /// <summary>Shoulder size: shrinks with the shape when tucked so the marker stays a clean sliver.</summary>
    private float FilNow => Fil * (1 - 0.7f * Math.Clamp(_tk, 0, 1));

    /// <summary>Left edge of the expanded layout (button rects are relative to it).</summary>
    private float OriginX => (Width - (EW + 2 * Fil) * S) / 2f;

    private bool BubbleAvailable => _app.Config.NotchShowsRecentApp && !_bubbleDismissed
                                    && _recent.Background != IntPtr.Zero && _icon != null;
    private bool BubbleWanted => BubbleAvailable && (!_tucked || _want) && !AssistActive;

    /// <summary>Side bubble in client pixels (includes its shoulders).</summary>
    private RectangleF Bubble()
    {
        var sh = Shape();
        float a = Math.Clamp(_bA, 0, 1.1f);
        float inner = (BBase + (_titleW + 10) * Math.Clamp(_bH, 0, 1.1f)) * a;
        float w = (inner + 2 * Fil * Math.Min(1, a)) * S;
        float h = BH * S * Math.Min(1, a);
        float x = _bubbleLeft ? sh.X - BGap * S - w : sh.Right + BGap * S;
        return new RectangleF(x, 0, w, h);
    }

    private void BuildButtons()
    {
        var items = new List<(string glyph, string tip, Action act)?>
        {
            ("", "Previous track", () => PressKey(VK_MEDIA_PREV)),
            ("", "Play / pause", () => PressKey(VK_MEDIA_PLAY_PAUSE)),
            ("", "Next track", () => PressKey(VK_MEDIA_NEXT)),
            null,
            ("", "Mute", () => PressKey(VK_VOLUME_MUTE)),
            ("", "Volume down", () => PressKey(VK_VOLUME_DOWN)),
            ("", "Volume up", () => PressKey(VK_VOLUME_UP)),
            null,
            ("", "Screenshot", () => Launch("ms-screenclip:")),
            ("\uE720", "Ask Jarvis (Ctrl+Alt+J)", () => _app.Jarvis?.Toggle()),
            ("", "Calculator", () => Launch("calc.exe")),
            ("", "File Explorer", () => Launch("explorer.exe")),
            ("", "Task Manager", () => Launch("taskmgr.exe")),
            ("", "Windows Settings", () => Launch("ms-settings:")),
            ("", "Visor menu", () => _app.ShowMainMenu()),
        };

        const float bw = 36, gap = 4, groupGap = 18, by = 100, bh = 38;
        int count = items.Count(i => i != null), groups = items.Count(i => i == null);
        float total = count * bw + (count - groups - 1) * gap + groups * groupGap;
        float x = Fil + (EW - total) / 2;
        foreach (var it in items)
        {
            if (it == null) { x += groupGap - gap; continue; }
            _buttons.Add(new Btn(new RectangleF(x, by, bw, bh), it.Value.glyph, it.Value.tip, it.Value.act));
            x += bw + gap;
        }
    }

    // ---------- Lifecycle ----------

    private void Push() => RenderFrame(Width, Height, WindowPos);

    /// <summary>Once a second, aligned to the clock.</summary>
    public void OnTick()
    {
        bool fs = _app.Config.HideNotchInFullscreen && SystemStats.Fullscreen;
        if (fs != _hiddenForFullscreen)
        {
            _hiddenForFullscreen = fs;
            if (fs)
            {
                _want = false; _x = 0; _v = 0; _hover = -1;
                _clock.Stop(); _poll.Stop();
                Hide();
            }
            else { Show(); ApplyClickThrough(); Push(); _probeSoon = true; }
        }
        if (!Visible) return;

        _recent.Refresh();
        MaybeProbe();

        if (_clock.Running) return; // frames already redraw while animating
        // Other topmost windows (taskbar etc.) can cover us; climb back up.
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        Push();
    }

    /// <summary>Settings changed from the tray menu.</summary>
    public void SettingsChanged()
    {
        if (!_app.Config.NotchAvoidsContent) SetTarget(DefaultCenter);
        if (!_app.Config.NotchAvoidsContent || !_app.Config.NotchHidesWhenCrowded) SetTucked(false);
        _probeSoon = true;
        Kick();
    }

    private void OnDisplayChanged(object? s, EventArgs e) => BeginInvoke(() =>
    {
        Size = WindowSize;
        _cx = _cxTarget = DefaultCenter;
        _probeSoon = true;
        Push();
    });

    private void OnRecentChanged()
    {
        bool appChanged = !ReferenceEquals(_icon, _recent.Icon);
        _icon = _recent.Icon;
        _title = _recent.Title;
        using (var g = CreateGraphics())
            _titleW = Math.Min(BTitleMax, g.MeasureString(_title, F(12), PointF.Empty, StringFormat.GenericTypographic).Width / S);
        if (appChanged)
        {
            _bubbleDismissed = false;
            _bA = Math.Min(_bA, 0.25f); // re-pop for the new app
            _probeSoon = true;          // the bubble changes what we cover
        }
        Kick();
    }

    private void Kick()
    {
        if (_clock.Running || !IsHandleCreated) return;
        _lastT = _sw.Elapsed.TotalSeconds;
        _clock.Start();
    }

    /// <summary>Damped spring step. Returns true when settled.</summary>
    private static bool Spring(ref float x, ref float v, float target, float k, float zeta, float dt, float eps)
    {
        float c = 2 * zeta * MathF.Sqrt(k);
        int steps = Math.Max(1, (int)MathF.Ceiling(dt / 0.004f));
        float h = dt / steps;
        for (int i = 0; i < steps; i++)
        {
            float a = -k * (x - target) - c * v;
            v += a * h;
            x += v * h;
        }
        if (MathF.Abs(x - target) < eps && MathF.Abs(v) < eps * 10) { x = target; v = 0; return true; }
        return false;
    }

    /// <summary>One vsync frame: integrate every spring and fade, then draw.</summary>
    private void Frame()
    {
        double now = _sw.Elapsed.TotalSeconds;
        if (Bench && _clock.Running && now - _lastT < 0.1) _benchDt.Add((now - _lastT) * 1000);
        float dt = (float)Math.Clamp(now - _lastT, 0.001, 0.05);
        _lastT = now;

        // Opening: slightly underdamped (a soft settle). Closing: critically damped (no bounce).
        bool rest = Spring(ref _x, ref _v, _want ? 1 : 0, _want ? 240f : 330f, _want ? 0.74f : 1f, dt, 0.001f);
        rest &= Spring(ref _cx, ref _cxV, _cxTarget, 150f, 0.92f, dt, 0.3f);
        rest &= Spring(ref _tk, ref _tkV, _tucked && !_want && !AssistActive ? 1 : 0, 280f, 1f, dt, 0.002f);
        rest &= Spring(ref _as, ref _asV, AssistActive ? 1 : 0, 230f, 0.8f, dt, 0.002f);
        bool glowOn = AssistActive && _jarvis!.State != JarvisState.Idle;
        rest &= Spring(ref _glowI, ref _glowIV, glowOn ? 1 : 0, 110f, 1f, dt, 0.003f);
        if (_jarvis != null)
        {
            _lvl += (_jarvis.RawLevel - _lvl) * (1 - MathF.Exp(-dt * 14));
            _jarvis.RawLevel *= MathF.Exp(-dt * 4.5f);
        }
        float glowLevel = _jarvis?.State == JarvisState.Thinking ? 0.35f + 0.25f * MathF.Sin((float)now * 4f) : _lvl;
        _glow.Frame((float)now, _glowI, glowLevel);
        if (AssistActive) rest = false; // the orb is alive the whole time
        rest &= Spring(ref _bA, ref _bAV, BubbleWanted ? 1 : 0, 260f, 0.78f, dt, 0.002f);
        rest &= Spring(ref _bH, ref _bHV, _bubbleHovered && BubbleWanted ? 1 : 0, 320f, 0.86f, dt, 0.002f);

        float fk = 1 - MathF.Exp(-dt * 22);
        for (int i = 0; i < _hoverA.Length; i++)
        {
            float t = i == _hover && _x > 0.9f ? 1 : 0;
            _hoverA[i] += (t - _hoverA[i]) * fk;
            if (MathF.Abs(t - _hoverA[i]) < 0.01f) _hoverA[i] = t; else rest = false;
        }

        // While Jarvis is on screen the orb animates continuously; 60 fps is plenty for it
        // (opening/closing still runs at the display's full rate).
        bool steadyAssist = AssistActive && _as > 0.98f && _x < 0.01f;
        if (steadyAssist && now - _lastPush < 1 / 61.0) { if (rest) _clock.Stop(); return; }
        _lastPush = now;

        double d0 = _sw.Elapsed.TotalMilliseconds;
        Push();
        if (Bench) _benchDraw.Add(_sw.Elapsed.TotalMilliseconds - d0);
        if (rest) _clock.Stop();
    }

    // ---------- Staying out of the way ----------

    private static bool BubbleSideLeft(float cx) => cx + ((EW / 2 + Fil) + BubbleMaxW) * S > Scr.Right;

    private void SetTarget(float cx)
    {
        _bubbleLeft = BubbleSideLeft(cx);
        if (MathF.Abs(cx - _cxTarget) < 1) return;
        _cxTarget = cx;
        Kick();
    }

    /// <summary>Candidate centers in preference order: middle, where we are now, then nearest first.</summary>
    private List<float> Candidates()
    {
        var s = Scr;
        float half = (EW / 2 + Fil + 8) * S; // the expanded panel must still fit on screen
        float min = s.Left + half, max = s.Right - half;
        var list = new List<float>();
        void Add(float c)
        {
            c = Math.Clamp(c, min, max);
            if (list.All(o => MathF.Abs(o - c) > 40 * S)) list.Add(c);
        }
        Add(DefaultCenter);
        Add(_cxTarget);
        foreach (float f in new[] { 0.39f, 0.61f, 0.29f, 0.71f, 0.19f, 0.81f, 0.08f, 0.92f })
            Add(s.Left + s.Width * f);
        return list;
    }

    /// <summary>Screen rects the collapsed notch (and its bubble) would occupy at a given center.</summary>
    private Rectangle[] Footprint(float cx)
    {
        var s = Scr;
        float nw = (CW + 2 * Fil) * S, h = CH * S;
        var notch = new RectangleF(cx - nw / 2, s.Top, nw, h);
        if (!BubbleAvailable) return new[] { Rectangle.Round(notch) };
        float bw = (BBase + 2 * Fil) * S;
        var bubble = BubbleSideLeft(cx)
            ? new RectangleF(notch.Left - BGap * S - bw, s.Top, bw, BH * S)
            : new RectangleF(notch.Right + BGap * S, s.Top, bw, BH * S);
        return new[] { Rectangle.Round(notch), Rectangle.Round(bubble) };
    }

    private void MaybeProbe()
    {
        if (!_app.Config.NotchAvoidsContent || _probing || _want || _x != 0 || _clock.Running || AssistActive) return;
        if (!_probeSoon && (DateTime.Now - _lastProbe).TotalSeconds < 8) return;

        // Don't flip to click-through while the cursor is on or right next to what's visible.
        var visible = Shape();
        if (_bA > 0.02f) visible = RectangleF.Union(visible, Bubble());
        visible.Offset(WindowPos.X, WindowPos.Y);
        visible.Inflate(20 * S, 20 * S);
        if (visible.Contains(Cursor.Position)) return;

        var cands = Candidates();
        _probing = true;
        _probeSoon = false;
        _lastProbe = DateTime.Now;
        bool hideWhenCrowded = _app.Config.NotchHidesWhenCrowded;
        _probe.Submit(new UiaProbe.Request(Handle, cands.Select(Footprint).ToArray(), hideWhenCrowded, hits =>
        {
            _probing = false;
            if (IsDisposed) return;
            ApplyClickThrough(); // the probe flips it temporarily; restore what we want now
            if (!_app.Config.NotchAvoidsContent) return;
            int best = Array.FindIndex(hits, h => h == 0);
            if (best >= 0) { SetTucked(false); SetTarget(cands[best]); return; }
            if (hideWhenCrowded)
            {
                // No room anywhere: tuck away at the center; hover the top edge there to peek.
                SetTarget(DefaultCenter);
                SetTucked(true);
                return;
            }
            {
                // Nothing fully clear: take the spot that covers the least.
                int bestHits = int.MaxValue;
                for (int i = 0; i < hits.Length; i++)
                    if (hits[i] >= 0 && hits[i] < bestHits) { bestHits = hits[i]; best = i; }
            }
            if (best >= 0) SetTarget(cands[best]);
        }));
    }

    // ---------- Hover ----------

    /// <summary>Cheap cursor polling (25 Hz) only while hovered or open.</summary>
    private void Poll()
    {
        var now = DateTime.Now;
        var pos = PointToClient(Cursor.Position);
        var sh = Shape();
        var hit = RectangleF.Inflate(sh, 6 * S, 6 * S);
        bool inside = hit.Contains(pos);

        bool overBubble = BubbleWanted && Bubble().Contains(pos);
        if (overBubble != _bubbleHovered) { _bubbleHovered = overBubble; Kick(); }

        if (inside)
        {
            _lastInside = now;
            _hoverStart ??= now;
            if (!_want && !AssistActive && (now - _hoverStart.Value).TotalMilliseconds >= 110) { _want = true; Kick(); }
        }
        else
        {
            _hoverStart = null;
            if (_want && !_debugPinned && (now - _lastInside).TotalMilliseconds > 350)
            {
                _want = false;
                SetHover(-1);
                ApplyClickThrough();
                Kick();
            }
        }

        if (!_want && !inside && !overBubble && _x == 0) _poll.Stop();
    }

    // ---------- Tucked mode ----------

    private void ApplyClickThrough()
    {
        if (IsHandleCreated) Win.SetClickThrough(Handle, _tucked && !_want && !AssistActive);
    }

    private void SetTucked(bool on)
    {
        if (on == _tucked) return;
        _tucked = on;
        _edgeStart = null;
        if (on) _edge.Start(); else _edge.Stop();
        ApplyClickThrough();
        Kick();
    }

    /// <summary>While tucked (10 Hz): resting the cursor on the very top edge above the marker opens the notch.</summary>
    private void EdgePoll()
    {
        if (_want || !Visible) { _edgeStart = null; return; }
        var p = Cursor.Position;
        float half = (CW / 2 + Fil) * S;
        bool inZone = p.Y <= Scr.Top + 1 && MathF.Abs(p.X - _cx) <= half;
        if (!inZone) { _edgeStart = null; return; }

        var now = DateTime.Now;
        _edgeStart ??= now;
        if ((now - _edgeStart.Value).TotalMilliseconds < 300) return;

        _edgeStart = null;
        _want = true;
        _lastInside = now;
        ApplyClickThrough();
        if (!_poll.Enabled) _poll.Start();
        Kick();
    }

    private int HitButton(Point client)
    {
        if (_x < 0.9f) return -1;
        float lx = (client.X - OriginX) / S, ly = client.Y / S;
        for (int i = 0; i < _buttons.Count; i++)
            if (_buttons[i].Rect.Contains(lx, ly)) return i;
        return -1;
    }

    private void SetHover(int i)
    {
        if (i == _hover) return;
        _hover = i;
        Kick();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_poll.Enabled) _poll.Start();
        SetHover(HitButton(e.Location));
        bool overBubble = BubbleWanted && Bubble().Contains(e.Location);
        if (overBubble != _bubbleHovered) { _bubbleHovered = overBubble; Kick(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(-1);
        if (_bubbleHovered) { _bubbleHovered = false; Kick(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (AssistActive && Shape().Contains(e.Location)) { _jarvis!.Cancel(); return; }

        if (BubbleWanted && Bubble().Contains(e.Location))
        {
            if (e.Button == MouseButtons.Left) _recent.SwitchToBackground();
            else if (e.Button == MouseButtons.Right) { _bubbleDismissed = true; _bubbleHovered = false; _probeSoon = true; Kick(); }
            return;
        }

        if (e.Button == MouseButtons.Right) { _app.ShowMainMenu(); return; }
        if (e.Button != MouseButtons.Left || _x < 0.9f) return;

        int i = HitButton(e.Location);
        if (i >= 0) { _buttons[i].Act(); return; }

        float lx = (e.X - OriginX) / S, ly = e.Y / S;
        if (ly < 90 && lx > Fil + 330) Launch("taskmgr.exe");            // stats -> Task Manager
        else if (ly < 90 && lx < Fil + 300) Launch("ms-actioncenter:");  // clock -> notifications/calendar
    }

    // ---------- Drawing ----------

    private static GraphicsPath NotchPath(RectangleF sh, float f, float r)
    {
        float x0 = sh.X, w = sh.Width, h = sh.Height;
        r = Math.Max(0.5f, Math.Min(r, (h - f) / 2));
        var p = new GraphicsPath();
        p.AddLine(x0, 0, x0 + w, 0);
        p.AddArc(x0 + w - f, 0, 2 * f, 2 * f, 270, -90);              // right shoulder (concave)
        p.AddArc(x0 + w - f - 2 * r, h - 2 * r, 2 * r, 2 * r, 0, 90);   // bottom-right corner
        p.AddArc(x0 + f, h - 2 * r, 2 * r, 2 * r, 90, 90);              // bottom-left corner
        p.AddArc(x0 - f, 0, 2 * f, 2 * f, 0, -90);                      // left shoulder
        p.CloseFigure();
        return p;
    }

    protected override void Draw(Graphics g, int w, int h)
    {
        if (_bA > 0.02f) DrawBubble(g);

        var sh = Shape();
        float open = Math.Clamp(_x, 0, 1);
        using var path = NotchPath(sh, FilNow * S, Lerp(14, 26, open) * S);
        using (var b = new SolidBrush(Theme.NotchBg)) g.FillPath(b, path);

        float ca = (1 - SmoothStep(0f, 0.3f, _x)) * (1 - SmoothStep(0f, 0.6f, _tk)) * (1 - SmoothStep(0f, 0.35f, _as));
        if (ca > 0.01f) DrawCollapsed(g, sh, ca);

        float aa = SmoothStep(0.45f, 1f, _as);
        if (aa > 0.01f && _jarvis != null)
        {
            g.SetClip(path);
            DrawAssistant(g, sh, aa);
            g.ResetClip();
        }

        float ea = SmoothStep(0.35f, 0.9f, _x);
        if (ea > 0.01f)
        {
            g.SetClip(path);
            var st = g.Save();
            g.TranslateTransform(OriginX, (1 - ea) * -10 * S); // content settles down into place
            DrawExpanded(g, ea);
            g.Restore(st);
            g.ResetClip();
        }
    }

    private void DrawBubble(Graphics g)
    {
        var r = Bubble();
        if (r.Width < 2 || r.Height < 2) return;
        float a = Math.Clamp(_bA, 0, 1);
        float f = Fil * S * Math.Min(1, a);
        using var path = NotchPath(r, f, 13 * S * a);
        using (var b = new SolidBrush(Theme.NotchBg)) g.FillPath(b, path);

        float inner = r.X + f;
        if (_icon != null && a > 0.3f)
        {
            float sz = 20 * S * a;
            var ir = new RectangleF(inner + (BBase * S * a - sz) / 2, (r.Height - sz) / 2, sz, sz);
            var im = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using var attr = new ImageAttributes();
            attr.SetColorMatrix(new ColorMatrix { Matrix33 = SmoothStep(0.3f, 0.9f, a) });
            g.DrawImage(_icon, Rectangle.Round(ir), 0, 0, _icon.Width, _icon.Height, GraphicsUnit.Pixel, attr);
            g.InterpolationMode = im;
        }

        float ta = SmoothStep(0.35f, 1f, _bH) * a;
        if (ta > 0.01f)
        {
            g.SetClip(path);
            var tr = new RectangleF(inner + BBase * S, 0, _titleW * S + 4 * S, r.Height);
            Theme.Text(g, _title, F(12), Theme.WithAlpha(Theme.Fg, ta), tr, StringAlignment.Near, StringAlignment.Center);
            g.ResetClip();
        }
    }

    private void DrawAssistant(Graphics g, RectangleF sh, float a)
    {
        var j = _jarvis!;
        float t = (float)_sw.Elapsed.TotalSeconds;
        float x0 = sh.X + FilNow * S, h = sh.Height;
        float orbR = 27 * S;
        var oc = new PointF(x0 + 20 * S + orbR, h / 2);
        int mode = j.State == JarvisState.Thinking ? 1 : j.State == JarvisState.Speaking ? 2 : 0;
        float lvl = mode == 1 ? 0.3f + 0.15f * MathF.Sin(t * 5) : _lvl;
        SiriVisuals.DrawOrb(g, oc, orbR, t, lvl, mode, a);

        float tx = oc.X + orbR + 18 * S, tw = sh.Right - FilNow * S - 22 * S - tx;
        if (tw < 20) return;
        string top = j.State == JarvisState.Listening ? "Listening" : j.Heard.Length > 0 ? $"\u201C{j.Heard}\u201D" : Persona.Name;
        Theme.Text(g, top, F(12), Theme.WithAlpha(j.State == JarvisState.Listening ? Theme.Accent : Theme.Dim, a),
            new RectangleF(tx, 16 * S, tw, 18 * S));
        string main = j.State switch
        {
            JarvisState.Listening => j.Heard.Length > 0 ? j.Heard : "Go ahead, I'm listening.",
            JarvisState.Thinking => "Thinking" + new string('.', 1 + (int)(t * 3) % 3),
            _ => Tail(j.Reply, 140),
        };
        Theme.Text(g, main, F(15), Theme.WithAlpha(Theme.Fg, a), new RectangleF(tx, 38 * S, tw, h - 46 * S), wrap: true);
    }

    /// <summary>The latest part of a long streaming answer, cut at a word boundary.</summary>
    private static string Tail(string s, int n)
    {
        if (s.Length <= n) return s;
        string tail = s[^n..];
        int sp = tail.IndexOf(' ');
        return "\u2026" + (sp >= 0 ? tail[(sp + 1)..] : tail);
    }

    private void DrawCollapsed(Graphics g, RectangleF sh, float a)
    {
        var now = DateTime.Now;
        var c = new RectangleF(sh.X + (FilNow + 14) * S, 0, sh.Width - (2 * FilNow + 28) * S, sh.Height);
        if (c.Width < 20) return;
        Theme.Text(g, now.ToString("HH:mm"), F(14, FontStyle.Bold), Theme.WithAlpha(Theme.Fg, a), c,
            StringAlignment.Center, StringAlignment.Center);

        Theme.Text(g, $"CPU {SystemStats.Cpu:0}%", F(11), Theme.WithAlpha(Theme.Dim, a), c,
            StringAlignment.Near, StringAlignment.Center);

        var bat = SystemStats.Battery;
        string right = bat.Has ? $"{(bat.Charging ? "⚡" : "")}{bat.Percent}%" : $"RAM {SystemStats.Ram:0}%";
        Theme.Text(g, right, F(11), Theme.WithAlpha(Theme.Dim, a), c, StringAlignment.Far, StringAlignment.Center);
    }

    private void DrawExpanded(Graphics g, float a)
    {
        var now = DateTime.Now;
        RectangleF R(float x, float y, float w, float h) => new((Fil + x) * S, y * S, w * S, h * S);
        Color A(Color c) => Theme.WithAlpha(c, a);

        // Clock + date (or the tooltip of the hovered button)
        string time = now.ToString("HH:mm");
        var tf = F(38, FontStyle.Bold);
        Theme.Text(g, time, tf, A(Theme.Fg), R(20, 4, 200, 50));
        float tw = g.MeasureString(time, tf, PointF.Empty, StringFormat.GenericTypographic).Width / S;
        Theme.Text(g, now.ToString("ss"), F(16), A(Theme.Dim), R(20 + tw + 12, 24, 60, 24));
        bool tip = _hover >= 0;
        Theme.Text(g, tip ? _buttons[_hover].Tip : now.ToString("dddd, MMMM d"), F(13),
            A(tip ? Theme.Accent : Theme.Dim), R(23, 56, 300, 22));

        // Stats on the right
        const float sx = 340, sw = 238;
        void Row(float y, string label, string value, float frac, Color col)
        {
            Theme.Text(g, label, F(12), A(Theme.Dim), R(sx, y, sw, 18));
            Theme.Text(g, value, F(12, FontStyle.Bold), A(Theme.Fg), R(sx, y, sw, 18), StringAlignment.Far);
            if (frac >= 0) Theme.Bar(g, R(sx, y + 18, sw, 4), frac, A(col));
        }

        Row(8, "CPU", $"{SystemStats.Cpu:0}%", SystemStats.Cpu / 100, Theme.LoadColor(SystemStats.Cpu));
        Row(34, "Memory", $"{SystemStats.RamUsedGb:0.0} of {SystemStats.RamTotalGb:0.0} GB",
            SystemStats.Ram / 100, Theme.LoadColor(SystemStats.Ram));
        var bat = SystemStats.Battery;
        if (bat.Has)
            Row(60, bat.Charging ? "Battery, charging" : "Battery", $"{bat.Percent}%", bat.Percent / 100f,
                bat.Percent > 20 ? Theme.Good : Theme.Bad);
        else
            Row(60, "Uptime", SystemStats.Uptime, -1, Theme.Accent);

        using (var pen = new Pen(A(Theme.Faint), 1))
            g.DrawLine(pen, (Fil + 20) * S, 91 * S, (Fil + EW - 20) * S, 91 * S);

        // Buttons with a fading hover pill
        for (int i = 0; i < _buttons.Count; i++)
        {
            var b = _buttons[i];
            var r = R(b.Rect.X - Fil, b.Rect.Y, b.Rect.Width, b.Rect.Height);
            float ha = _hoverA[i];
            if (ha > 0.01f)
            {
                var hr = RectangleF.Inflate(r, -3 * S * (1 - ha), -3 * S * (1 - ha));
                using var hp = Theme.RoundRect(hr, 10 * S);
                using var hb = new SolidBrush(A(Color.FromArgb((int)(48 * ha), 255, 255, 255)));
                g.FillPath(hb, hp);
            }
            var col = Color.FromArgb(
                (int)Lerp(Theme.Dim.A, Theme.Fg.A, ha), Theme.Fg.R, Theme.Fg.G, Theme.Fg.B);
            Theme.Text(g, b.Glyph, Icons(16), A(col), r, StringAlignment.Center, StringAlignment.Center);
        }
    }

    // ---------- Bench ----------

    private void StartBench()
    {
        var t = new System.Windows.Forms.Timer { Interval = 900 };
        t.Tick += (_, _) =>
        {
            if (++_benchToggles > 12) { t.Stop(); WriteBench(); return; }
            _want = !_want; _hover = _want ? 1 : -1; Kick();
        };
        t.Start();
    }

    private void WriteBench()
    {
        static string Stat(List<double> v) => v.Count == 0 ? "n/a" :
            $"avg {v.Average():0.00} ms, p95 {v.OrderBy(x => x).ElementAt((int)(v.Count * 0.95)):0.00} ms, max {v.Max():0.00} ms, n={v.Count}";
        File.WriteAllText(Path.Combine(AppConfig.Dir, "bench.txt"),
            $"frame interval: {Stat(_benchDt)}{Environment.NewLine}draw time:      {Stat(_benchDraw)}{Environment.NewLine}");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _clock.Dispose();
            _probe.Dispose();
            _recent.Dispose();
            _poll.Dispose();
            _edge.Dispose();
            _glow.Dispose();
        }
        base.Dispose(disposing);
    }
}
