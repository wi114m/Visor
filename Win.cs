using System.Runtime.InteropServices;
using System.Text;

namespace Visor;

/// <summary>Window-tracking and UI Automation interop (kept apart from the drawing interop in Native).</summary>
internal static class Win
{
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
    public const uint EVENT_SYSTEM_FOREGROUND = 3, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    public const uint GA_ROOT = 2, GA_ROOTOWNER = 3;
    public const int SW_RESTORE = 9;

    public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    private delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool altTab);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr v);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern IntPtr GetClassLongPtr(IntPtr h, int idx);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder s, ref int size);

    private static readonly HashSet<string> ShellClasses = new()
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
        "MultitaskingViewFrame", "ForegroundStaging", "TaskListThumbnailWnd", "#32768",
        "Windows.Internal.Shell.TabProxyWindow", "LockScreenBackstopFrame",
    };

    public static string Title(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsCloaked(IntPtr h) => DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int v, 4) == 0 && v != 0;

    /// <summary>A real, user-facing application window (what Alt+Tab would show).</summary>
    public static bool IsAppWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return false;
        if (GetWindowTextLength(h) == 0 || IsCloaked(h)) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == Environment.ProcessId) return false;
        return !ShellClasses.Contains(ClassName(h));
    }

    /// <summary>App windows from the top of the Z-order down.</summary>
    public static List<IntPtr> AppWindowsByZOrder()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) => { if (IsAppWindow(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static string? ProcessPath(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        IntPtr p = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (p == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(p, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(p); }
    }

    /// <summary>Best icon for a window: the exe's icon, the hosted app for UWP frames, else the window icon.</summary>
    public static Bitmap? WindowIcon(IntPtr hwnd)
    {
        string? exe = ProcessPath(hwnd);
        if (exe != null && exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            // UWP: the real app lives in a child window owned by another process.
            GetWindowThreadProcessId(hwnd, out uint framePid);
            string? inner = null;
            EnumChildWindows(hwnd, (c, _) =>
            {
                GetWindowThreadProcessId(c, out uint cp);
                if (cp != framePid) { inner = ProcessPath(c); return false; }
                return true;
            }, IntPtr.Zero);
            exe = inner;
        }

        if (exe != null)
        {
            try
            {
                using var ic = Icon.ExtractAssociatedIcon(exe);
                if (ic != null) return ic.ToBitmap();
            }
            catch { }
        }

        // Window icon: WM_GETICON big, small2, small, then class icons. These handles are shared; don't destroy.
        foreach (int kind in new[] { 1, 2, 0 })
        {
            SendMessageTimeout(hwnd, 0x7F /* WM_GETICON */, (IntPtr)kind, IntPtr.Zero, 2 /* ABORTIFHUNG */, 60, out IntPtr hi);
            if (hi != IntPtr.Zero) return Icon.FromHandle(hi).ToBitmap();
        }
        foreach (int idx in new[] { -14 /* GCLP_HICON */, -34 /* GCLP_HICONSM */ })
        {
            IntPtr hi = GetClassLongPtr(hwnd, idx);
            if (hi != IntPtr.Zero) return Icon.FromHandle(hi).ToBitmap();
        }
        return null;
    }

    /// <summary>Brings a window to the front (restoring it if minimized).</summary>
    public static void Activate(IntPtr h)
    {
        if (!IsWindow(h)) return;
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        if (!SetForegroundWindow(h)) SwitchToThisWindow(h, true);
    }

    public static void SetClickThrough(IntPtr h, bool on)
    {
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        long nx = on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        if (nx != ex) SetWindowLongPtr(h, GWL_EXSTYLE, (IntPtr)nx);
    }
}

// ---------- Minimal UI Automation COM client (no WPF dependency) ----------

[ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
internal class CUIAutomation { }

[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    void _CompareElements();
    void _CompareRuntimeIds();
    void _GetRootElement();
    void _ElementFromHandle();
    [PreserveSig] int ElementFromPoint(Native.POINT pt, out IUIAutomationElement? element);
}

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    // vtable placeholders, never called
    void _SetFocus(); void _GetRuntimeId(); void _FindFirst(); void _FindAll(); void _FindFirstBuildCache();
    void _FindAllBuildCache(); void _BuildUpdatedCache(); void _GetCurrentPropertyValue(); void _GetCurrentPropertyValueEx();
    void _GetCachedPropertyValue(); void _GetCachedPropertyValueEx(); void _GetCurrentPatternAs(); void _GetCachedPatternAs();
    void _GetCurrentPattern(); void _GetCachedPattern(); void _GetCachedParent(); void _GetCachedChildren();

    [PreserveSig] int get_CurrentProcessId(out int pid);
    [PreserveSig] int get_CurrentControlType(out int controlType);
}
