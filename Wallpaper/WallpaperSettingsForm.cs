using System.Diagnostics;
using System.Drawing.Imaging;

namespace Visor.Wallpaper;

/// <summary>Live wallpaper settings with a live preview drawn by the same renderer and glyph atlas.</summary>
internal sealed class WallpaperSettingsForm : Form
{
    private readonly AsciiWallpaper _wallpaper;
    private readonly AsciiPreview _preview;
    private readonly TrackBar _thickness;
    private readonly Label _speedValue, _thicknessValue;
    private GroupBox _blackHole = null!;
    private bool _loading = true;

    private static readonly Color Back = Color.FromArgb(24, 26, 31), Field = Color.FromArgb(38, 41, 48), Text2 = Color.FromArgb(170, 176, 186);

    public WallpaperSettingsForm(AsciiWallpaper wallpaper)
    {
        _wallpaper = wallpaper;
        var s = wallpaper.Settings;

        Text = "Live wallpaper - Visor";
        Icon = Theme.MakeAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Back;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1200, 440);

        _preview = new AsciiPreview { Location = new Point(16, 16), Size = new Size(640, 360) };
        Controls.Add(_preview);
        Controls.Add(new Label
        {
            Text = "Preview", ForeColor = Text2, AutoSize = true, Location = new Point(16, 384),
        });

        int x = 676, y = 16, w = 248;
        Label Caption(string t)
        {
            var l = new Label { Text = t, ForeColor = Text2, AutoSize = true, Location = new Point(x, y) };
            Controls.Add(l);
            y += 22;
            return l;
        }
        T Add<T>(T c, int height = 28) where T : Control
        {
            c.Location = new Point(x, y);
            c.Width = w;
            Controls.Add(c);
            y += height + 12;
            return c;
        }
        ComboBox Combo(IEnumerable<object> items, int selected)
        {
            var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Field, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            cb.Items.AddRange(items.ToArray());
            cb.SelectedIndex = Math.Max(0, selected);
            return cb;
        }

        var enabled = Add(new CheckBox { Text = "Show live wallpaper", Checked = s.Enabled, ForeColor = Color.White }, 24);
        enabled.CheckedChanged += (_, _) => { if (!_loading) _wallpaper.SetEnabled(enabled.Checked); };

        Caption("Figure");
        var scene = Add(Combo(AsciiScenes.All.Select(a => (object)a.Title), Array.FindIndex(AsciiScenes.All, a => a.Id == s.Scene)));

        var speedCaption = Caption("Rotation speed");
        _speedValue = new Label { ForeColor = Text2, AutoSize = true, Location = new Point(x + w - 40, speedCaption.Top) };
        Controls.Add(_speedValue);
        var speed = Add(new TrackBar { Minimum = 1, Maximum = 30, TickFrequency = 5, Value = (int)Math.Round(s.Speed * 10), BackColor = Back }, 34);

        Caption("Frames per second");
        var fps = Add(Combo(WallpaperSettings.FpsChoices.Select(f => (object)$"{f} FPS"), Array.IndexOf(WallpaperSettings.FpsChoices, s.Fps)));

        var thickCaption = Caption("Line thickness");
        _thicknessValue = new Label { ForeColor = Text2, AutoSize = true, Location = new Point(x + w - 40, thickCaption.Top) };
        Controls.Add(_thicknessValue);
        _thickness = Add(new TrackBar { Minimum = 5, Maximum = 30, TickFrequency = 5, Value = (int)Math.Round(s.Thickness * 10), BackColor = Back }, 34);

        Caption("Character colour");
        var color = Add(Combo(Enum.GetNames<GlyphColor>(), (int)s.Color));

        Caption("Grid columns");
        var cols = Add(new NumericUpDown { Minimum = 40, Maximum = 240, Increment = 4, Value = s.Columns, BackColor = Field, ForeColor = Color.White });

        void Changed()
        {
            if (_loading) return;
            s.Scene = AsciiScenes.All[Math.Max(0, scene.SelectedIndex)].Id;
            s.Speed = speed.Value / 10f;
            s.Fps = WallpaperSettings.FpsChoices[Math.Max(0, fps.SelectedIndex)];
            s.Thickness = _thickness.Value / 10f;
            s.Color = (GlyphColor)Math.Max(0, color.SelectedIndex);
            s.Columns = (int)cols.Value;
            _wallpaper.ApplySettings();
            UpdateLabels();
        }
        scene.SelectedIndexChanged += (_, _) => Changed();
        speed.ValueChanged += (_, _) => Changed();
        fps.SelectedIndexChanged += (_, _) => Changed();
        _thickness.ValueChanged += (_, _) => Changed();
        color.SelectedIndexChanged += (_, _) => Changed();
        cols.ValueChanged += (_, _) => Changed();

        var close = new Button
        {
            Text = "Done", DialogResult = DialogResult.OK, FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Theme.OnAccent,
            Size = new Size(100, 32), Location = new Point(x + w + 20 + 236 - 100, ClientSize.Height - 48),
        };
        close.FlatAppearance.BorderSize = 0;
        Controls.Add(close);
        AcceptButton = close;

        BuildBlackHoleSection(new Point(x + w + 20, 10));
        UpdateLabels();
        _loading = false;
    }

    /// <summary>Extra controls for the Black Hole scene (enabled only while it is selected).</summary>
    private void BuildBlackHoleSection(Point at)
    {
        var b = _wallpaper.Settings.BlackHole;
        _blackHole = new GroupBox
        {
            Text = "Black Hole", ForeColor = Text2, Location = at, Size = new Size(236, 340), BackColor = Back,
        };
        Controls.Add(_blackHole);
        int y = 26;

        TrackBar Slider(string caption, Func<string> value, int min, int max, int current, Action<int> set)
        {
            var label = new Label { Text = caption, ForeColor = Text2, AutoSize = true, Location = new Point(12, y) };
            var shown = new Label { Text = value(), ForeColor = Text2, AutoSize = true, Location = new Point(176, y) };
            var bar = new TrackBar
            {
                Minimum = min, Maximum = max, Value = Math.Clamp(current, min, max), TickStyle = TickStyle.None,
                Location = new Point(8, y + 20), Width = 220, BackColor = Back,
            };
            bar.ValueChanged += (_, _) =>
            {
                if (_loading) return;
                set(bar.Value);
                shown.Text = value();
                _wallpaper.ApplySettings();
            };
            _blackHole.Controls.AddRange(new Control[] { label, shown, bar });
            y += 62;
            return bar;
        }

        Slider("Disk tilt", () => $"{b.DiskTilt:0}°", 60, 88, (int)b.DiskTilt, v => b.DiskTilt = v);
        Slider("Lensing", () => $"{b.Lensing:0.0}x", 0, 20, (int)(b.Lensing * 10), v => b.Lensing = v / 10f);
        Slider("Doppler beaming", () => $"{b.Doppler:0.0}x", 0, 15, (int)(b.Doppler * 10), v => b.Doppler = v / 10f);
        Slider("Star density", () => $"{b.StarDensity:0.0}x", 0, 30, (int)(b.StarDensity * 10), v => b.StarDensity = v / 10f);

        var bloom = new CheckBox { Text = "Bloom", Checked = b.Bloom, ForeColor = Color.White, Location = new Point(12, y + 4), AutoSize = true };
        bloom.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            b.Bloom = bloom.Checked;
            _wallpaper.ApplySettings();
        };
        _blackHole.Controls.Add(bloom);
    }

    private void UpdateLabels()
    {
        var s = _wallpaper.Settings;
        _speedValue.Text = $"{s.Speed:0.0}x";
        _thicknessValue.Text = $"{s.Thickness:0.0}x";
        bool lines = AsciiScenes.Create(s.Scene).UsesThickness;
        _thickness.Enabled = lines;
        _thicknessValue.Text = lines ? $"{s.Thickness:0.0}x" : "n/a";
        _preview.Settings = s;
        if (_blackHole != null) _blackHole.Enabled = s.Scene == "blackhole";
    }

    /// <summary>Small live render of the current settings.</summary>
    private sealed class AsciiPreview : Control
    {
        private readonly AsciiRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _timer = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private GlyphAtlas? _atlas;
        private Bitmap? _frame;
        private IAsciiScene? _scene;
        private WallpaperSettings? _settings;
        private (int Cols, GlyphColor Color, int W, int H, string Ramp) _built;
        private double _last;
        private float _anim;

        public WallpaperSettings? Settings
        {
            set
            {
                _settings = value;
                if (value != null && _scene?.Id != value.Scene) _scene = AsciiScenes.Create(value.Scene);
                if (value != null && _scene is IConfigurableScene cs) cs.Apply(value);
                _timer.Interval = Math.Max(8, 1000 / Math.Min(60, value?.Fps ?? 60));
            }
        }

        public AsciiPreview()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            BackColor = Color.Black;
            _timer.Tick += (_, _) => Invalidate();
            _timer.Start();
        }

        protected override unsafe void OnPaint(PaintEventArgs e)
        {
            var s = _settings;
            if (s == null || _scene == null || Width < 10 || Height < 10) { e.Graphics.Clear(Color.Black); return; }

            // Same layout rules as the real wallpaper, scaled to this control.
            var key = (s.Columns, s.Color, Width, Height, _scene.Ramp);
            if (_atlas == null || _frame == null || key != _built)
            {
                int cellW = Math.Max(3, Width / s.Columns);
                int cellH = Math.Max(4, (int)MathF.Round(cellW * GlyphAtlas.CellAspect));
                _atlas = new GlyphAtlas(cellW, cellH, WallpaperSettings.Rgb(s.Color), _scene.Ramp);
                _renderer.Resize(s.Columns, Math.Max(1, Height / cellH), cellH / (float)cellW, _scene.Ramp);
                _frame?.Dispose();
                _frame = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
                _built = key;
            }

            double now = _clock.Elapsed.TotalSeconds;
            _anim += (float)((now - _last) * s.Speed);
            _last = now;

            _renderer.Begin();
            _scene.Render(_renderer, _anim, _scene.UsesThickness ? s.Thickness : 1f);
            _renderer.End();

            var data = _frame.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            int* px = (int*)data.Scan0;
            int stride = data.Stride / 4;
            new Span<int>(px, stride * Height).Clear();
            int cw = _atlas.CellW, ch = _atlas.CellH, ox = (Width - _renderer.Columns * cw) / 2, oy = (Height - _renderer.Rows * ch) / 2;
            for (int r = 0; r < _renderer.Rows; r++)
            for (int c = 0; c < _renderer.Columns; c++)
            {
                int tile = _atlas.IndexFor(_renderer, r * _renderer.Columns + c);
                if (tile != 0) _atlas.Blit(px, stride, ox + c * cw, oy + r * ch, tile);
            }
            _frame.UnlockBits(data);
            e.Graphics.DrawImageUnscaled(_frame, 0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer.Dispose(); _frame?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
