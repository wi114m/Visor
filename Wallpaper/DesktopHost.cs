using System.Runtime.InteropServices;
using System.Text;

namespace Visor.Wallpaper;

/// <summary>
/// Finds where a wallpaper window can live behind the desktop icons, and restores the real wallpaper.
///
/// Classic layout (Windows 10 / 11 before 24H2): sending 0x052C to Progman spawns a top-level WorkerW
/// behind the one that hosts SHELLDLL_DefView (the icons); our window becomes a child of that WorkerW.
///
/// Windows 11 24H2+ layout: the WorkerW is created as a child of Progman, next to SHELLDLL_DefView.
/// Our window becomes a child of Progman, z-ordered right below SHELLDLL_DefView (above the WorkerW
/// that paints the static wallpaper).
/// </summary>
internal static class DesktopHost
{
    public sealed record Target(IntPtr Parent, IntPtr InsertAfter, bool Modern)
    {
        public string Describe => Modern ? "Progman child (24H2+ layout)" : "WorkerW (classic layout)";
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    private delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr v);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfo(uint action, uint param, StringBuilder vparam, uint winIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfo(uint action, uint param, string vparam, uint winIni);

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    private const long WS_EX_LAYERED = 0x80000;
    private const long WS_CHILD = 0x40000000, WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000,
                       WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOZORDER = 0x4, SWP_FRAMECHANGED = 0x20;
    private static readonly IntPtr PerMonitorAwareV2 = new(-4);

    /// <summary>Within this scope the thread is per-monitor DPI aware (v2): all coordinates are physical pixels.</summary>
    public readonly struct DpiScope : IDisposable
    {
        private readonly IntPtr _old;
        private DpiScope(IntPtr old) => _old = old;
        public static DpiScope PerMonitor()
        {
            try { return new DpiScope(SetThreadDpiAwarenessContext(PerMonitorAwareV2)); }
            catch { return new DpiScope(IntPtr.Zero); }
        }
        public void Dispose() { if (_old != IntPtr.Zero) SetThreadDpiAwarenessContext(_old); }
    }

    public static Target? Find()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return null;

        // Ask Explorer to create the wallpaper WorkerW (both argument forms are used by different builds).
        SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
        SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

        // 24H2+: WorkerW and SHELLDLL_DefView are both children of Progman.
        IntPtr childWorker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        IntPtr defViewInProgman = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (childWorker != IntPtr.Zero && defViewInProgman != IntPtr.Zero)
            return new Target(progman, defViewInProgman, true);

        // Classic: the top-level WorkerW that follows the window hosting SHELLDLL_DefView.
        IntPtr worker = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                worker = FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
            return true;
        }, IntPtr.Zero);
        if (worker != IntPtr.Zero) return new Target(worker, IntPtr.Zero, false);

        // Icons hidden or an unusual shell: Progman itself still sits under everything.
        return defViewInProgman != IntPtr.Zero ? new Target(progman, defViewInProgman, true) : new Target(progman, IntPtr.Zero, false);
    }

    /// <summary>Re-parents a window into the desktop host and places it over a monitor (physical pixels).</summary>
    public static void Attach(IntPtr window, Target target, Rectangle screenRect)
    {
        long style = GetWindowLongPtr(window, GWL_STYLE).ToInt64();
        style = (style & ~WS_POPUP) | WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
        SetWindowLongPtr(window, GWL_STYLE, new IntPtr(style));
        SetParent(window, target.Parent);

        if (target.InsertAfter != IntPtr.Zero)
        {
            // 24H2+: SHELLDLL_DefView is a layered child of Progman. DWM only composes a sibling under it
            // if that sibling is layered too, so make ours layered and fully opaque.
            long ex = GetWindowLongPtr(window, GWL_EXSTYLE).ToInt64() | WS_EX_LAYERED;
            SetWindowLongPtr(window, GWL_EXSTYLE, new IntPtr(ex));
            bool ok = SetLayeredWindowAttributes(window, 0, 255, 0x2 /* LWA_ALPHA */);
            if (AsciiWallpaper.StatsOn) AsciiWallpaper.Log($"attach: layered child = {ok} (error {Marshal.GetLastWin32Error()})");
        }

        GetWindowRect(target.Parent, out var pr);
        uint flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED;
        if (target.InsertAfter == IntPtr.Zero) flags |= SWP_NOZORDER;
        SetWindowPos(window, target.InsertAfter, screenRect.X - pr.Left, screenRect.Y - pr.Top,
            screenRect.Width, screenRect.Height, flags);
    }

    /// <summary>Monitor rectangles in physical pixels (call inside a <see cref="DpiScope"/>).</summary>
    public static List<Rectangle> Monitors()
    {
        var list = new List<Rectangle>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi))
                list.Add(Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>
    /// Re-applies the current wallpaper so Explorer repaints it: without this the area our window
    /// covered can stay black after exit.
    /// </summary>
    public static void RestoreWallpaper()
    {
        const uint SPI_GETDESKWALLPAPER = 0x73, SPI_SETDESKWALLPAPER = 0x14, SPIF_SENDCHANGE = 0x2;
        var sb = new StringBuilder(1024);
        if (SystemParametersInfo(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, sb.ToString(), SPIF_SENDCHANGE);
    }
}
