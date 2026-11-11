using System.Globalization;

namespace Visor.Widgets;

/// <summary>Large clock with date.</summary>
internal sealed class ClockWidget : DesktopWidget
{
    public ClockWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 300, 128) { }

    protected override string StateKey() => DateTime.Now.ToString("HH:mm:ss");

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        var now = DateTime.Now;
        var timeFont = F(58, FontStyle.Bold);
        string time = now.ToString("HH:mm");
        Theme.Text(g, time, timeFont, Theme.Fg, new RectangleF(18 * S, 4 * S, w, 76 * S));
        float tw = g.MeasureString(time, timeFont, PointF.Empty, StringFormat.GenericTypographic).Width;
        Theme.Text(g, now.ToString("ss"), F(20), Theme.Accent, new RectangleF(18 * S + tw + 10 * S, 40 * S, 60 * S, 30 * S));
        Theme.Text(g, now.ToString("dddd, MMMM d, yyyy"), F(15), Theme.Dim,
            new RectangleF(22 * S, 86 * S, w - 40 * S, 24 * S));
    }
}

/// <summary>CPU and memory with one-minute history graphs.</summary>
internal sealed class SystemWidget : DesktopWidget
{
    public SystemWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 300, 176) { }

    protected override string StateKey() => SystemStats.Version.ToString();

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        float x = 18 * S, cw = w - 36 * S;

        void Block(float y, string label, string value, float[] hist, Color c)
        {
            Theme.Text(g, label, F(13), Theme.Dim, new RectangleF(x, y, cw, 20 * S));
            Theme.Text(g, value, F(13, FontStyle.Bold), Theme.Fg, new RectangleF(x, y, cw, 20 * S), StringAlignment.Far);
            Theme.Spark(g, new RectangleF(x, y + 24 * S, cw, 42 * S), hist, SystemStats.Head, 100, c);
        }

        Block(12 * S, "CPU", $"{SystemStats.Cpu:0}%", SystemStats.CpuHist, Theme.Accent);
        Block(92 * S, $"Memory  {SystemStats.Ram:0}%", $"{SystemStats.RamUsedGb:0.0} of {SystemStats.RamTotalGb:0.0} GB",
            SystemStats.RamHist, Theme.Accent2);
    }
}

/// <summary>Current month calendar.</summary>
internal sealed class CalendarWidget : DesktopWidget
{
    public CalendarWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 270, 244) { }

    protected override string StateKey() => DateTime.Today.ToString("yyyyMMdd"); // redraws once a day

    protected override void OnWidgetDoubleClick() => Launch("outlookcal:");

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        var today = DateTime.Today;
        var dtf = CultureInfo.CurrentCulture.DateTimeFormat;

        Theme.Text(g, $"{dtf.MonthNames[today.Month - 1]} {today.Year}", F(16, FontStyle.Bold), Theme.Fg,
            new RectangleF(16 * S, 12 * S, w - 32 * S, 24 * S));

        float gx = 12 * S, cell = (w - 24 * S) / 7, top = 44 * S, rowH = 27 * S;
        int first = (int)dtf.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            int dow = (first + i) % 7;
            Theme.Text(g, dtf.ShortestDayNames[dow], F(11, FontStyle.Bold),
                dow is 0 or 6 ? Theme.WithAlpha(Theme.Accent2, 0.85f) : Theme.Dim,
                new RectangleF(gx + i * cell, top, cell, 20 * S), StringAlignment.Center);
        }

        var start = new DateTime(today.Year, today.Month, 1);
        int offset = ((int)start.DayOfWeek - first + 7) % 7;
        int days = DateTime.DaysInMonth(today.Year, today.Month);
        for (int d = 1; d <= days; d++)
        {
            int idx = offset + d - 1;
            var r = new RectangleF(gx + idx % 7 * cell, top + 24 * S + idx / 7 * rowH, cell, rowH);
            if (d == today.Day)
            {
                float sz = Math.Min(cell, rowH) - 3 * S;
                using var b = new SolidBrush(Theme.Accent);
                g.FillEllipse(b, r.X + (r.Width - sz) / 2, r.Y + (r.Height - sz) / 2, sz, sz);
            }
            Theme.Text(g, d.ToString(), F(12, d == today.Day ? FontStyle.Bold : FontStyle.Regular),
                d == today.Day ? Theme.OnAccent : Theme.Fg, r, StringAlignment.Center, StringAlignment.Center);
        }
    }
}

/// <summary>Free space per drive.</summary>
internal sealed class DrivesWidget : DesktopWidget
{
    public DrivesWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 280, 90) => SystemStats.RequestDrives();

    protected override int? DynamicHeight => 44 + Math.Max(1, SystemStats.Drives.Count) * 46;

    protected override string StateKey() =>
        string.Join("|", SystemStats.Drives.Select(d => $"{d.Name}:{d.FreeGb:0}:{d.TotalGb:0}"));

    protected override void OnWidgetDoubleClick() => Launch("explorer.exe", "shell:MyComputerFolder");

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        float x = 18 * S, cw = w - 36 * S;
        Theme.Text(g, "Drives", F(13, FontStyle.Bold), Theme.Fg, new RectangleF(x, 12 * S, cw, 20 * S));
        float y = 40 * S;
        var drives = SystemStats.Drives;
        if (drives.Count == 0)
            Theme.Text(g, "Reading drives…", F(12), Theme.Dim, new RectangleF(x, y, cw, 18 * S));
        foreach (var d in drives)
        {
            float used = d.TotalGb > 0 ? (float)(1 - d.FreeGb / d.TotalGb) : 0;
            Theme.Text(g, d.Name, F(12), Theme.Fg, new RectangleF(x, y, cw * 0.55f, 18 * S));
            Theme.Text(g, $"{d.FreeGb:0} GB free of {d.TotalGb:0}", F(11), Theme.Dim, new RectangleF(x, y, cw, 18 * S),
                StringAlignment.Far);
            Theme.Bar(g, new RectangleF(x, y + 22 * S, cw, 6 * S), used, Theme.LoadColor(used * 100));
            y += 46 * S;
        }
    }
}

/// <summary>Network throughput.</summary>
internal sealed class NetworkWidget : DesktopWidget
{
    public NetworkWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 260, 128) => SystemStats.WantNetwork = true;

    protected override string StateKey() => SystemStats.Version.ToString();

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        float x = 18 * S, cw = w - 36 * S;
        Theme.Text(g, "↓ " + SystemStats.Rate(SystemStats.NetDown), F(17, FontStyle.Bold), Theme.Fg,
            new RectangleF(x, 12 * S, cw, 26 * S));
        Theme.Text(g, "↑ " + SystemStats.Rate(SystemStats.NetUp), F(13), Theme.Dim,
            new RectangleF(x, 14 * S, cw, 24 * S), StringAlignment.Far);
        var hist = SystemStats.NetHist;
        Theme.Spark(g, new RectangleF(x, 48 * S, cw, h - 64 * S), hist, SystemStats.Head, Math.Max(hist.Max(), 10240), Theme.Good);
    }
}

/// <summary>Sticky note. Double-click to edit.</summary>
internal sealed class NotesWidget : DesktopWidget
{
    public NotesWidget(TrayApp app, WidgetConfig cfg) : base(app, cfg, 260, 200) { }

    protected override string StateKey() => Cfg.Text ?? "";

    protected override void AddMenuItems(ContextMenuStrip menu) =>
        menu.Items.Add("Edit note…", null, (_, _) => Edit());

    protected override void OnWidgetDoubleClick() => Edit();

    private void Edit()
    {
        using var dlg = new NoteEditor(Cfg.Text ?? "");
        if (dlg.ShowDialog() != DialogResult.OK) return;
        Cfg.Text = dlg.Value;
        App.SaveConfig();
        Invalidate2();
    }

    protected override void Draw(Graphics g, int w, int h)
    {
        Theme.Panel(g, w, h, S);
        using (var b = new SolidBrush(Theme.WithAlpha(Theme.Warn, 0.9f)))
            g.FillRectangle(b, 18 * S, 14 * S, 26 * S, 4 * S);
        bool empty = string.IsNullOrWhiteSpace(Cfg.Text);
        Theme.Text(g, empty ? "Double-click to write a note" : Cfg.Text!, F(14),
            empty ? Theme.Dim : Theme.Fg, new RectangleF(18 * S, 28 * S, w - 36 * S, h - 44 * S), wrap: true);
    }
}

internal sealed class NoteEditor : Form
{
    private readonly TextBox _tb;
    public string Value => _tb.Text;

    public NoteEditor(string text)
    {
        Text = "Note - Visor";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(420, 300);
        BackColor = Color.FromArgb(28, 30, 36);
        ForeColor = Color.White;
        ShowInTaskbar = false;
        TopMost = true;
        Icon = Theme.MakeAppIcon();

        _tb = new TextBox
        {
            Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(38, 41, 48), ForeColor = Color.White,
            Font = new Font("Segoe UI", 11f), Text = text,
        };
        var ok = new Button
        {
            Text = "Save note", Dock = DockStyle.Bottom, Height = 38, DialogResult = DialogResult.OK,
            FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Theme.OnAccent,
        };
        ok.FlatAppearance.BorderSize = 0;
        Controls.Add(_tb);
        Controls.Add(ok);
    }
}
