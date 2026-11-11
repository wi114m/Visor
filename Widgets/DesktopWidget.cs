using System.Runtime.InteropServices;
using static Visor.Native;

namespace Visor.Widgets;

/// <summary>
/// Base desktop widget: lives below all windows, drag to move, right-click for a menu,
/// position is saved to the config. Redraws only when its visible state actually changed.
/// </summary>
internal abstract class DesktopWidget : LayeredWindow
{
    public readonly WidgetConfig Cfg;
    protected readonly TrayApp App;
    private DateTime _lastDown;
    private string? _lastKey;

    protected DesktopWidget(TrayApp app, WidgetConfig cfg, int logicalW, int logicalH)
    {
        App = app;
        Cfg = cfg;
        var size = new Size((int)(logicalW * S), (int)(logicalH * S));
        var loc = new Point(cfg.X, cfg.Y);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(loc, size))))
            loc = new Point(100, 100); // widget ended up off every monitor
        Bounds = new Rectangle(loc, size);
        TopMost = Program.Debug;
    }

    /// <summary>A string describing what is on screen. Same key as last time = no redraw.</summary>
    protected abstract string StateKey();

    /// <summary>Logical height if the widget's height depends on content.</summary>
    protected virtual int? DynamicHeight => null;

    /// <summary>Called once a second.</summary>
    public void Tick()
    {
        var key = StateKey();
        if (key == _lastKey) return;
        _lastKey = key;
        if (DynamicHeight is int lh) RenderSize(Width, (int)(lh * S));
        else Render();
    }

    protected void Invalidate2() { _lastKey = null; Tick(); }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Invalidate2();
    }

    protected virtual void OnWidgetDoubleClick() { }
    protected virtual void AddMenuItems(ContextMenuStrip menu) { }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            var now = DateTime.Now;
            bool dbl = (now - _lastDown).TotalMilliseconds < SystemInformation.DoubleClickTime;
            _lastDown = dbl ? DateTime.MinValue : now;
            if (dbl) { OnWidgetDoubleClick(); return; }

            if (!App.Config.WidgetsLocked)
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
        }
        else if (e.Button == MouseButtons.Right)
        {
            var m = new ContextMenuStrip();
            AddMenuItems(m);
            if (m.Items.Count > 0) m.Items.Add(new ToolStripSeparator());
            var lockItem = new ToolStripMenuItem("Lock widgets") { Checked = App.Config.WidgetsLocked };
            lockItem.Click += (_, _) => App.SetLocked(!App.Config.WidgetsLocked);
            m.Items.Add(lockItem);
            m.Items.Add("Remove widget", null, (_, _) => App.RemoveWidget(this));
            m.Closed += (_, _) => BeginInvoke(m.Dispose);
            App.PopupMenu(m);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_WINDOWPOSCHANGING && !Program.Debug)
        {
            // Stay at the bottom of the Z-order ("on the desktop"), but only intercept real
            // Z-order changes: plain moves while dragging pass through untouched, so drags stay smooth.
            var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
            if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HWND_BOTTOM)
            {
                wp.hwndInsertAfter = HWND_BOTTOM;
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
        }
        else if (m.Msg == WM_EXITSIZEMOVE)
        {
            Cfg.X = Left;
            Cfg.Y = Top;
            App.SaveConfig();
            SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        base.WndProc(ref m);
    }
}
