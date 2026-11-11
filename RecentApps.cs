namespace Visor;

/// <summary>
/// Follows foreground changes and remembers the app you were in just before the current one,
/// the "last background app" shown in the notch's side bubble.
/// </summary>
internal sealed class RecentApps : IDisposable
{
    private readonly Win.WinEventProc _proc; // keep the delegate alive while the hook exists
    private readonly IntPtr _hook;
    private readonly Dictionary<string, Bitmap?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private IntPtr _current;

    public IntPtr Background { get; private set; }
    public Bitmap? Icon { get; private set; }
    public string Title { get; private set; } = "";

    /// <summary>The background app (or its title) changed.</summary>
    public event Action? Changed;
    /// <summary>Any foreground switch. Used to re-check what the notch covers.</summary>
    public event Action? ForegroundChanged;

    public RecentApps()
    {
        _proc = OnEvent;
        _hook = Win.SetWinEventHook(Win.EVENT_SYSTEM_FOREGROUND, Win.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0,
            Win.WINEVENT_OUTOFCONTEXT | Win.WINEVENT_SKIPOWNPROCESS);

        var z = Win.AppWindowsByZOrder();
        if (z.Count > 0) _current = z[0];
        if (z.Count > 1) SetBackground(z[1]);
    }

    private void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0) return;
        ForegroundChanged?.Invoke();

        var h = Win.GetAncestor(hwnd, Win.GA_ROOTOWNER);
        if (h == IntPtr.Zero) h = hwnd;
        if (!Win.IsAppWindow(h) || h == _current) return;

        var prev = _current;
        _current = h;
        if (prev != IntPtr.Zero && Win.IsWindow(prev) && Win.IsAppWindow(prev)) SetBackground(prev);
        else if (Background == h) SetBackground(IntPtr.Zero);
    }

    private void SetBackground(IntPtr h)
    {
        Background = h;
        Title = h == IntPtr.Zero ? "" : Win.Title(h);
        Icon = h == IntPtr.Zero ? null : LoadIcon(h);
        Changed?.Invoke();
    }

    private Bitmap? LoadIcon(IntPtr h)
    {
        string key = Win.ProcessPath(h) ?? Win.ClassName(h);
        if (key.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) key += "|" + Win.Title(h);
        if (!_iconCache.TryGetValue(key, out var bmp))
        {
            try { bmp = Win.WindowIcon(h); } catch { bmp = null; }
            if (_iconCache.Count > 40) _iconCache.Clear();
            _iconCache[key] = bmp;
        }
        return bmp;
    }

    /// <summary>Once a second: drop closed windows and pick up title changes (e.g. a new browser tab).</summary>
    public void Refresh()
    {
        if (Background == IntPtr.Zero) return;
        if (!Win.IsWindow(Background) || !Win.IsWindowVisible(Background)) { SetBackground(IntPtr.Zero); return; }
        string t = Win.Title(Background);
        if (t != Title) { Title = t; Changed?.Invoke(); }
    }

    public void SwitchToBackground() => Win.Activate(Background);

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Win.UnhookWinEvent(_hook);
        foreach (var b in _iconCache.Values) b?.Dispose();
    }
}
