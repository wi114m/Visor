using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Visor.Assistant;

namespace Visor;

/// <summary>
/// Quick-settings panel, opened by a left click on the tray icon (the right click keeps the full menu).
/// Everything is drawn by hand in the Visor style: toggle tiles, the assistant's voice volume and speed,
/// where answers come from, and shortcuts. It closes when it loses focus or on Esc.
/// </summary>
internal sealed class ControlCenter : Form
{
    private const int W = 360, H = 664, Pad = 16;
    private static readonly Color Bg = Color.FromArgb(255, 17, 19, 24);
    private static readonly Color Card = Color.FromArgb(16, 255, 255, 255);
    private static readonly Color CardHover = Color.FromArgb(30, 255, 255, 255);

    // Segoe Fluent Icons / MDL2 glyphs
    private const string GSettings = "", GPower = "", GMic = "", GVolume = "", GMute = "",
        GSpeed = "", GNotch = "", GPicture = "", GLock = "", GUnlock = "",
        GTalk = "", GRecord = "", GChat = "", GContact = "", GBrush = "",
        GAdd = "", GFolder = "", GInfo = "";

    private readonly TrayApp _app;
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _fade = new() { Interval = 15 };
    private readonly List<(string Id, RectangleF R, Action? Click)> _hots = new();
    private readonly Dictionary<string, RectangleF> _tracks = new();
    private readonly Bitmap _logo;
    private readonly Font _title, _body, _bold, _small, _caps, _icon, _iconSmall;
    private string? _hover, _down, _drag;
    private DateTime _hiddenAt;
    private float _beforeMute = 1f;

    public ControlCenter(TrayApp app)
    {
        _app = app;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Bg;
        DoubleBuffered = true;
        KeyPreview = true;
        Text = "Visor";

        using (var icon = Theme.MakeAppIcon()) _logo = icon.ToBitmap();
        _title = new Font(Theme.UiFont, 13f, FontStyle.Bold);
        _body = new Font(Theme.UiFont, 9.5f);
        _bold = new Font(Theme.UiFont, 9.5f, FontStyle.Bold);
        _small = new Font(Theme.UiFont, 8.5f);
        _caps = new Font(Theme.UiFont, 7.5f, FontStyle.Bold);
        _icon = new Font(Theme.IconFont, 14f);
        _iconSmall = new Font(Theme.IconFont, 11f);

        _clock.Tick += (_, _) => Invalidate();
        _fade.Tick += (_, _) =>
        {
            Opacity = Math.Min(1, Opacity + 0.18);
            if (Opacity >= 1) _fade.Stop();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            cp.ExStyle |= 0x00000080;    // WS_EX_TOOLWINDOW: not in Alt+Tab
            return cp;
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1, round = 2, border = 0x00463A36; // COLORREF 0x00BBGGRR: a faint cool grey edge
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);   // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(Handle, 33, ref round, 4);  // DWMWA_WINDOW_CORNER_PREFERENCE: round (Windows 11)
        DwmSetWindowAttribute(Handle, 34, ref border, 4); // DWMWA_BORDER_COLOR
    }

    private float S => DeviceDpi / 96f;
    private RectangleF R(float x, float y, float w, float h) => new(x * S, y * S, w * S, h * S);

    // ---------- Show / hide ----------

    public void Toggle()
    {
        if (Visible) { HideNow(); return; }
        if (DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(300)) return; // this click is what closed it
        ShowNearTray();
    }

    private void ShowNearTray()
    {
        _ = Handle;
        Size = new Size((int)(W * S), (int)(H * S));
        var cur = Cursor.Position;
        var wa = Screen.FromPoint(cur).WorkingArea;
        int m = (int)(12 * S);
        int x = Math.Clamp(cur.X - Width / 2, wa.Left + m, Math.Max(wa.Left + m, wa.Right - Width - m));
        int y = Math.Clamp(cur.Y - Height / 2, wa.Top + m, Math.Max(wa.Top + m, wa.Bottom - Height - m));
        if (cur.Y >= wa.Bottom) y = wa.Bottom - Height - m;      // taskbar at the bottom
        else if (cur.Y < wa.Top) y = wa.Top + m;                 // ... at the top
        if (cur.X >= wa.Right) x = wa.Right - Width - m;         // ... on the right
        else if (cur.X < wa.Left) x = wa.Left + m;               // ... on the left
        Location = new Point(x, y);

        _hover = _down = _drag = null;
        Opacity = 0;
        Show();
        Activate();
        SetForegroundWindow(Handle);
        _fade.Start();
        _clock.Start();
        Invalidate();
    }

    private void HideNow()
    {
        _hiddenAt = DateTime.UtcNow;
        _clock.Stop();
        _fade.Stop();
        Hide();
    }

    /// <summary>Close the panel, then do something (open a window, a menu...).</summary>
    private Action Then(Action a) => () => { HideNow(); BeginInvoke(a); };

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (Visible && _drag == null) HideNow();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { HideNow(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---------- Drawing ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        _hots.Clear();
        _tracks.Clear();
        var cfg = _app.Config;
        string name = Persona.Name;

        // A soft glow of the accent colours across the top.
        using (var glow = new LinearGradientBrush(new RectangleF(0, 0, Width, 170 * S),
                   Color.FromArgb(46, Theme.Accent2), Color.FromArgb(0, Theme.Accent), LinearGradientMode.Vertical))
            g.FillRectangle(glow, 0, 0, Width, 170 * S);

        // Header
        g.DrawImage(_logo, R(Pad, 18, 32, 32));
        Theme.Text(g, "Visor", _title, Theme.Fg, R(58, 13, 200, 24));
        Theme.Text(g, $"{name}  ·  {BrainLabel(cfg.JarvisBrain)}", _small, Theme.Dim, R(59, 36, 200, 18));
        RoundButton(g, "more", GSettings, R(W - Pad - 72, 18, 32, 32), "More settings", Then(_app.ShowMainMenu));
        RoundButton(g, "quit", GPower, R(W - Pad - 32, 18, 32, 32), "Quit", Then(_app.Exit));

        // Talk
        var talk = R(Pad, 68, W - 2 * Pad, 48);
        using (var path = Theme.RoundRect(talk, 14 * S))
        {
            using var grad = new LinearGradientBrush(talk, Theme.Accent, Theme.Accent2, LinearGradientMode.Horizontal);
            g.FillPath(grad, path);
            if (_hover == "talk")
            {
                using var hi = new SolidBrush(Color.FromArgb(_down == "talk" ? 10 : 40, 255, 255, 255));
                g.FillPath(hi, path);
            }
        }
        Theme.Text(g, GMic, _icon, Theme.OnAccent, new RectangleF(talk.X + 14 * S, talk.Y, 28 * S, talk.Height), StringAlignment.Center, StringAlignment.Center);
        Theme.Text(g, $"Talk to {name}", _bold, Theme.OnAccent, new RectangleF(talk.X + 48 * S, talk.Y, 180 * S, talk.Height), v: StringAlignment.Center);
        Theme.Text(g, "Ctrl+Alt+J", _small, Theme.WithAlpha(Theme.OnAccent, 0.6f), new RectangleF(talk.Right - 110 * S, talk.Y, 96 * S, talk.Height), StringAlignment.Far, StringAlignment.Center);
        _hots.Add(("talk", talk, Then(() => _app.Jarvis?.Toggle())));

        // Toggle tiles
        var tiles = new (string Id, string Glyph, string Label, string Sub, bool On, Action Click)[]
        {
            ("notch", GNotch, "Notch", cfg.NotchEnabled ? "On" : "Off", cfg.NotchEnabled, _app.ToggleNotch),
            ("wall", GPicture, "Wallpaper", cfg.Wallpaper.Enabled ? "ASCII, live" : "Off", cfg.Wallpaper.Enabled, _app.ToggleWallpaper),
            ("wake", GMic, "Wake word", cfg.JarvisWakeWord ? $"\"{name}\"" : "Off", cfg.JarvisWakeWord, _app.ToggleWakeWord),
            ("lock", cfg.WidgetsLocked ? GLock : GUnlock, "Widgets", cfg.WidgetsLocked ? "Locked" : "Movable", cfg.WidgetsLocked, () => _app.SetLocked(!cfg.WidgetsLocked)),
            ("convo", GTalk, "Conversation", cfg.JarvisConversation ? "Keeps listening" : "One question", cfg.JarvisConversation, _app.ToggleConversation),
            ("rec", GRecord, "Keep audio", cfg.SaveRecordings ? "Last 30" : "Off", cfg.SaveRecordings, Then(_app.ToggleRecordings)),
        };
        float tw = (W - 2 * Pad - 16) / 3f, th = 72;
        for (int i = 0; i < tiles.Length; i++)
        {
            var t = tiles[i];
            var r = R(Pad + i % 3 * (tw + 8), 128 + i / 3 * (th + 8), tw, th);
            Tile(g, t.Id, t.Glyph, t.Label, t.Sub, t.On, r, t.Click);
        }

        // Voice
        Caption(g, "VOICE", 296);
        float vol = cfg.VoiceVolume;
        Slider(g, "vol", vol <= 0.001f ? GMute : GVolume, "Volume", $"{Math.Round(vol * 100)}%", vol, 316, ToggleMute);
        float speed = cfg.VoiceSpeed;
        Slider(g, "speed", GSpeed, "Speed", $"{speed:0.00}×", (speed - 0.5f) / 1.5f, 368, null);

        // Brain
        Caption(g, "ANSWERS FROM", 424);
        var seg = R(Pad, 444, W - 2 * Pad, 36);
        using (var path = Theme.RoundRect(seg, 10 * S))
        using (var b = new SolidBrush(Card)) g.FillPath(b, path);
        var brains = new[] { ("local", "Built-in"), ("claude", "Claude"), ("openjarvis", "OpenJarvis") };
        string current = BrainKey(cfg.JarvisBrain);
        float sw = seg.Width / brains.Length;
        for (int i = 0; i < brains.Length; i++)
        {
            var (key, label) = brains[i];
            var r = new RectangleF(seg.X + i * sw, seg.Y, sw, seg.Height);
            var pill = RectangleF.Inflate(r, -3 * S, -3 * S);
            bool on = key == current;
            if (on || _hover == "brain:" + key)
                using (var path = Theme.RoundRect(pill, 8 * S))
                using (var b = new SolidBrush(on ? Theme.Accent : CardHover))
                    g.FillPath(b, path);
            Theme.Text(g, label, on ? _bold : _body, on ? Theme.OnAccent : Theme.Fg, r, StringAlignment.Center, StringAlignment.Center);
            string k = key;
            _hots.Add(("brain:" + key, r, () => _app.SetBrain(k)));
        }

        // Shortcuts
        var links = new (string Id, string Glyph, string Label, Action Click)[]
        {
            ("cmds", GChat, "Voice commands", Then(_app.OpenCommands)),
            ("voice", GContact, "Name & voice", Then(_app.OpenVoiceSettings)),
            ("wallset", GBrush, "Wallpaper style", Then(_app.OpenWallpaperSettings)),
            ("widget", GAdd, "Add widget", ShowWidgetMenu),
            ("folder", GFolder, "Data folder", Then(_app.OpenSettingsFolder)),
            ("about", GInfo, "About", Then(TrayApp.ShowAbout)),
        };
        float lw = (W - 2 * Pad - 8) / 2f;
        for (int i = 0; i < links.Length; i++)
        {
            var l = links[i];
            var r = R(Pad + i % 2 * (lw + 8), 496 + i / 2 * 42, lw, 36);
            using (var path = Theme.RoundRect(r, 10 * S))
            using (var b = new SolidBrush(_hover == l.Id ? CardHover : Card))
                g.FillPath(b, path);
            Theme.Text(g, l.Glyph, _iconSmall, Theme.Accent, new RectangleF(r.X + 10 * S, r.Y, 22 * S, r.Height), StringAlignment.Center, StringAlignment.Center);
            Theme.Text(g, l.Label, _body, Theme.Fg, new RectangleF(r.X + 38 * S, r.Y, r.Width - 42 * S, r.Height), v: StringAlignment.Center);
            _hots.Add((l.Id, r, l.Click));
        }

        // Footer: live system numbers
        using (var pen = new Pen(Theme.Faint, 1)) g.DrawLine(pen, Pad * S, 628 * S, (W - Pad) * S, 628 * S);
        float cpu = SystemStats.Cpu, ram = SystemStats.Ram;
        var foot = R(Pad, 634, W - 2 * Pad, 22);
        DrawStat(g, "CPU", cpu, foot.X, foot);
        DrawStat(g, "RAM", ram, foot.X + 92 * S, foot);
        Theme.Text(g, "up " + SystemStats.Uptime, _small, Theme.Dim, foot, StringAlignment.Far, StringAlignment.Center);
    }

    private void DrawStat(Graphics g, string label, float percent, float x, RectangleF row)
    {
        using (var dot = new SolidBrush(Theme.LoadColor(percent)))
            g.FillEllipse(dot, x, row.Y + row.Height / 2 - 3 * S, 6 * S, 6 * S);
        Theme.Text(g, $"{label} {percent:0}%", _small, Theme.Dim, new RectangleF(x + 11 * S, row.Y, 80 * S, row.Height), v: StringAlignment.Center);
    }

    private void Caption(Graphics g, string text, float y) =>
        Theme.Text(g, text, _caps, Theme.WithAlpha(Theme.Fg, 0.45f), R(Pad + 2, y, 200, 16), v: StringAlignment.Center);

    private void RoundButton(Graphics g, string id, string glyph, RectangleF r, string tip, Action click)
    {
        if (_hover == id)
            using (var b = new SolidBrush(CardHover)) g.FillEllipse(b, r);
        Theme.Text(g, glyph, _iconSmall, id == "quit" && _hover == id ? Theme.Bad : Theme.Fg, r, StringAlignment.Center, StringAlignment.Center);
        _hots.Add((id, r, click));
    }

    private void Tile(Graphics g, string id, string glyph, string label, string sub, bool on, RectangleF r, Action click)
    {
        bool hover = _hover == id;
        using (var path = Theme.RoundRect(r, 12 * S))
        {
            if (on)
            {
                using var grad = new LinearGradientBrush(r, Theme.Accent, Color.FromArgb(255, 147, 197, 253), LinearGradientMode.ForwardDiagonal);
                g.FillPath(grad, path);
                if (hover) using (var hi = new SolidBrush(Color.FromArgb(36, 255, 255, 255))) g.FillPath(hi, path);
            }
            else
            {
                using var b = new SolidBrush(hover ? CardHover : Card);
                g.FillPath(b, path);
            }
        }
        var fg = on ? Theme.OnAccent : Theme.Fg;
        Theme.Text(g, glyph, _icon, on ? Theme.OnAccent : Theme.Accent, new RectangleF(r.X + 10 * S, r.Y + 8 * S, 28 * S, 28 * S), StringAlignment.Center, StringAlignment.Center);
        Theme.Text(g, label, _bold, fg, new RectangleF(r.X + 12 * S, r.Y + 36 * S, r.Width - 16 * S, 18 * S));
        Theme.Text(g, sub, _small, on ? Theme.WithAlpha(Theme.OnAccent, 0.7f) : Theme.Dim, new RectangleF(r.X + 12 * S, r.Y + 52 * S, r.Width - 16 * S, 16 * S));
        _hots.Add((id, r, click));
    }

    private void Slider(Graphics g, string id, string glyph, string label, string value, float frac, float y, Action? iconClick)
    {
        frac = Math.Clamp(frac, 0, 1);
        var iconR = R(Pad - 4, y - 2, 28, 24);
        if (iconClick != null && _hover == id + ":icon")
            using (var path = Theme.RoundRect(iconR, 6 * S))
            using (var b = new SolidBrush(CardHover)) g.FillPath(b, path);
        Theme.Text(g, glyph, _iconSmall, Theme.Accent, iconR, StringAlignment.Center, StringAlignment.Center);
        if (iconClick != null) _hots.Add((id + ":icon", iconR, iconClick));
        Theme.Text(g, label, _body, Theme.Fg, R(Pad + 28, y, 150, 20), v: StringAlignment.Center);
        Theme.Text(g, value, _bold, Theme.Fg, R(W - Pad - 80, y, 80, 20), StringAlignment.Far, StringAlignment.Center);

        var track = R(Pad + 8, y + 30, W - 2 * Pad - 16, 6);
        _tracks[id] = track;
        using (var path = Theme.RoundRect(track, track.Height / 2))
        using (var b = new SolidBrush(Card)) g.FillPath(b, path);
        if (frac > 0)
        {
            var fill = new RectangleF(track.X, track.Y, Math.Max(track.Height, track.Width * frac), track.Height);
            using var path = Theme.RoundRect(fill, track.Height / 2);
            using var grad = new LinearGradientBrush(RectangleF.Inflate(track, 1, 0), Theme.Accent, Theme.Accent2, LinearGradientMode.Horizontal);
            g.FillPath(grad, path);
        }
        float kx = track.X + track.Width * frac, ky = track.Y + track.Height / 2;
        float kr = (_hover == id || _drag == id ? 9 : 8) * S;
        using (var ring = new SolidBrush(Theme.WithAlpha(Theme.Accent, _drag == id ? 0.35f : 0.18f)))
            g.FillEllipse(ring, kx - kr - 4 * S, ky - kr - 4 * S, 2 * kr + 8 * S, 2 * kr + 8 * S);
        using (var knob = new SolidBrush(Color.White)) g.FillEllipse(knob, kx - kr, ky - kr, 2 * kr, 2 * kr);
        _hots.Add((id, RectangleF.FromLTRB(track.Left - 10 * S, track.Top - 12 * S, track.Right + 10 * S, track.Bottom + 12 * S), null));
    }

    // ---------- Input ----------

    private string? HitAt(Point p)
    {
        // Later entries are drawn on top (the slider icon sits inside its row), so search from the end.
        for (int i = _hots.Count - 1; i >= 0; i--)
            if (_hots[i].R.Contains(p)) return _hots[i].Id;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != null) { SetSlider(_drag, e.X, final: false); return; }
        var hit = HitAt(e.Location);
        if (hit == _hover) return;
        _hover = hit;
        Cursor = hit != null ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_drag != null || _hover == null) return;
        _hover = null;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _down = HitAt(e.Location);
        if (_down is "vol" or "speed")
        {
            _drag = _down;
            Capture = true;
            SetSlider(_drag, e.X, final: false);
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        if (_drag != null)
        {
            string id = _drag;
            _drag = null;
            Capture = false;
            SetSlider(id, e.X, final: true);
            return;
        }
        var hit = HitAt(e.Location);
        string? down = _down;
        _down = null;
        if (hit == null || hit != down) { Invalidate(); return; }
        _hots.FirstOrDefault(h => h.Id == hit).Click?.Invoke();
        if (Visible) Invalidate();
    }

    private void SetSlider(string id, int mouseX, bool final)
    {
        if (!_tracks.TryGetValue(id, out var track)) return;
        float frac = Math.Clamp((mouseX - track.X) / track.Width, 0, 1);
        var cfg = _app.Config;
        if (id == "vol")
        {
            float v = (float)Math.Round(frac * 20) / 20; // 5% steps
            _app.Jarvis?.SetVolume(v);
            if (final)
            {
                _app.SaveConfig();
                if (v > 0) _app.Jarvis?.SayTest("This is my volume.");
            }
        }
        else
        {
            cfg.VoiceSpeed = (float)Math.Round((0.5f + frac * 1.5f) * 20) / 20; // 0.5x .. 2x in 0.05 steps
            if (final)
            {
                _app.SaveConfig();
                _app.Jarvis?.ApplyPersona();
                _app.Jarvis?.SayTest("This is how fast I talk.");
            }
        }
        Invalidate();
    }

    private void ToggleMute()
    {
        var cfg = _app.Config;
        if (cfg.VoiceVolume > 0) { _beforeMute = cfg.VoiceVolume; _app.Jarvis?.SetVolume(0); }
        else _app.Jarvis?.SetVolume(_beforeMute > 0 ? _beforeMute : 1f);
        _app.SaveConfig();
        Invalidate();
    }

    private void ShowWidgetMenu()
    {
        var r = _hots.First(h => h.Id == "widget").R;
        var menu = new ContextMenuStrip();
        foreach (var (type, title) in TrayApp.WidgetTypes)
        {
            string t = type;
            menu.Items.Add(title, null, (_, _) => { HideNow(); _app.AddWidget(t); });
        }
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(this, new Point((int)r.X, (int)r.Bottom + 4));
    }

    private static string BrainKey(string brain) => brain.ToLowerInvariant() switch
    {
        "claude" => "claude",
        "openjarvis" => "openjarvis",
        _ => "local",
    };

    private static string BrainLabel(string brain) => BrainKey(brain) switch
    {
        "claude" => "Claude",
        "openjarvis" => "OpenJarvis agent",
        _ => "built-in model",
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clock.Dispose();
            _fade.Dispose();
            _logo.Dispose();
            foreach (var f in new[] { _title, _body, _bold, _small, _caps, _icon, _iconSmall }) f.Dispose();
        }
        base.Dispose(disposing);
    }
}
