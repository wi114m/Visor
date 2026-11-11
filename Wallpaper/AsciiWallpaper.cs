using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Visor.Wallpaper;

/// <summary>
/// The live wallpaper module: owns one <see cref="WallpaperSurface"/> per monitor, a precise frame
/// thread, and the rules for pausing (fullscreen apps, covered desktop, locked screen, display off)
/// and for dropping to 30 FPS on battery. Created and controlled by <see cref="TrayApp"/>.
/// </summary>
internal sealed class AsciiWallpaper : IDisposable
{
    private readonly AppConfig _config;
    private readonly Action _save;
    private readonly List<WallpaperSurface> _surfaces = new();
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 500 };
    private readonly PowerWatcher _power;
    private readonly System.Windows.Forms.Timer _lockTimer = new() { Interval = 30 * 60 * 1000 };
    private int _lockBusy;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile bool _onBattery;
    private volatile IAsciiScene _scene;
    private volatile int _fps;
    private float _speed, _thickness;
    private bool _locked;

    public static readonly bool StatsOn = Environment.GetEnvironmentVariable("VISOR_WALLPAPER_STATS") == "1";

    public WallpaperSettings Settings => _config.Wallpaper;
    public bool Running => _running;
    public string? HostDescription { get; private set; }

    public AsciiWallpaper(AppConfig config, Action save)
    {
        _config = config;
        _save = save;
        Settings.Normalize();
        _scene = CreateScene();
        _power = new PowerWatcher();
        _watch.Tick += (_, _) => Watch();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        if (Settings.Enabled) Start();
        _lockTimer.Tick += (_, _) => RefreshLockScreen();
        if (Settings.LockScreen) { _lockTimer.Start(); RefreshLockScreen(); }

        // VISOR_OPEN_WALLPAPER_SETTINGS=1: open the settings window on start (for checking the preview).
        if (Environment.GetEnvironmentVariable("VISOR_OPEN_WALLPAPER_SETTINGS") == "1")
        {
            var t = new System.Windows.Forms.Timer { Interval = 800 };
            t.Tick += (_, _) => { t.Dispose(); new WallpaperSettingsForm(this).Show(); };
            t.Start();
        }
    }

    // ---------- Public controls (UI thread) ----------

    public void SetEnabled(bool on)
    {
        Settings.Enabled = on;
        _save();
        if (on) Start(); else Stop();
    }

    /// <summary>Applies changed settings to the running wallpaper immediately.</summary>
    public void ApplySettings()
    {
        Settings.Normalize();
        if (_scene.Id != Settings.Scene) _scene = CreateScene();
        else if (_scene is IConfigurableScene cs) cs.Apply(Settings);
        _speed = Settings.Speed;
        _thickness = Settings.Thickness;
        _fps = Settings.Fps;
        foreach (var s in _surfaces) s.Configure(Settings.Columns, WallpaperSettings.Rgb(Settings.Color));
        _save();
        if (Settings.LockScreen) RefreshLockScreen();
    }

    private IAsciiScene CreateScene()
    {
        var scene = AsciiScenes.Create(Settings.Scene);
        if (scene is IConfigurableScene cs) cs.Apply(Settings);
        return scene;
    }

    private void Start()
    {
        if (_running) return;
        if (!BuildSurfaces()) return;
        _speed = Settings.Speed;
        _thickness = Settings.Thickness;
        _fps = Settings.Fps;
        _running = true;
        _thread = new Thread(FrameLoop) { IsBackground = true, Name = "Visor.Wallpaper", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
        _watch.Start();
        Watch();
    }

    private void Stop()
    {
        if (!_running && _surfaces.Count == 0) return;
        _running = false;
        _watch.Stop();
        _thread?.Join(1000);
        _thread = null;
        DestroySurfaces();
        DesktopHost.RestoreWallpaper(); // otherwise the desktop can stay black where we drew
    }

    // ---------- Lock screen picture ----------

    /// <summary>Turns the ASCII lock screen picture on (remembering the current picture) or off (restoring it).</summary>
    public string SetLockScreen(bool on)
    {
        Settings.LockScreen = on;
        _save();
        if (on)
        {
            if (Settings.LockScreenOriginal == null)
            {
                string? current = null;
                try { current = LockScreenImage.CurrentImagePath(); } catch { }
                if (current != null && !current.StartsWith(LockScreenImage.ImageDir, StringComparison.OrdinalIgnoreCase))
                {
                    Settings.LockScreenOriginal = current;
                    _save();
                }
            }
            _lockTimer.Start();
            RefreshLockScreen();
            return "The lock screen now shows your ASCII scene.";
        }

        _lockTimer.Stop();
        var original = Settings.LockScreenOriginal;
        if (original != null && File.Exists(original))
        {
            Task.Run(() => { try { LockScreenImage.Set(original); } catch { } });
            Settings.LockScreenOriginal = null;
            _save();
            return "Your previous lock screen picture is back.";
        }
        return "Turned off. Pick a lock screen picture in Windows Settings > Personalization > Lock screen.";
    }

    /// <summary>Renders a new frame and sets it as the lock screen picture, on a worker thread.</summary>
    public void RefreshLockScreen()
    {
        if (Interlocked.Exchange(ref _lockBusy, 1) == 1) return;
        Size size;
        using (DesktopHost.DpiScope.PerMonitor())
        {
            var mons = DesktopHost.Monitors();
            size = (mons.FirstOrDefault(m => m.Contains(0, 0)) is { Width: > 0 } primary ? primary : mons.FirstOrDefault()).Size;
        }
        if (size.Width <= 0) size = Screen.PrimaryScreen!.Bounds.Size;
        var settings = Settings;
        float time = (float)(DateTime.Now.TimeOfDay.TotalMinutes % 600) * 0.7f; // a different pose each time
        Task.Run(() =>
        {
            try
            {
                var path = LockScreenImage.Render(settings, size, time);
                bool ok = LockScreenImage.Set(path);
                if (StatsOn) Log($"lock screen picture {(ok ? "set" : "NOT set")}: {path}");
            }
            catch (Exception ex) { Log("lock screen: " + ex.Message); }
            finally { Volatile.Write(ref _lockBusy, 0); }
        });
    }

    // ---------- Surfaces ----------

    private bool BuildSurfaces()
    {
        using var dpi = DesktopHost.DpiScope.PerMonitor(); // physical pixels on every monitor
        var host = DesktopHost.Find();
        if (host == null) return false;
        HostDescription = host.Describe;
        foreach (var rect in DesktopHost.Monitors())
        {
            var s = new WallpaperSurface(rect, host);
            s.Configure(Settings.Columns, WallpaperSettings.Rgb(Settings.Color));
            _surfaces.Add(s);
        }
        return _surfaces.Count > 0;
    }

    private void DestroySurfaces()
    {
        foreach (var s in _surfaces) s.Dispose();
        _surfaces.Clear();
    }

    private void Rebuild()
    {
        bool wasRunning = _running;
        _running = false;
        _thread?.Join(1000);
        DestroySurfaces();
        if (!wasRunning) return;
        _running = false;
        Start();
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_running) _watch.Tag = "rebuild"; // monitors changed: rebuild on the next watch tick
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _locked = true;
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            _locked = false;
            if (Settings.LockScreen) RefreshLockScreen(); // a fresh frame for the next time you lock
        }
    }

    // ---------- Pause rules (UI thread, twice a second) ----------

    private void Watch()
    {
        if (!_running) return;
        if (_watch.Tag is "rebuild" || _surfaces.Any(s => !s.Alive))
        {
            _watch.Tag = null;
            Rebuild(); // Explorer restarted or monitors changed
            return;
        }

        using (DesktopHost.DpiScope.PerMonitor())
            foreach (var s in _surfaces) s.Occluded = Occlusion.Covered(s.ScreenRect);

        _paused = _locked || _power.DisplayOff || SystemStats.Fullscreen || _surfaces.All(s => s.Occluded);
        _onBattery = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
    }

    // ---------- Frame loop (render thread) ----------

    private void FrameLoop()
    {
        using var timer = new PreciseTimer();
        var sw = Stopwatch.StartNew();
        double last = sw.Elapsed.TotalSeconds, nextFrame = last;
        float anim = 0;

        // Optional stats (VISOR_WALLPAPER_STATS=1): fps, frame cost and allocations on this thread.
        long statFrames = 0, statAlloc = GC.GetAllocatedBytesForCurrentThread();
        double statStart = last, statWork = 0;

        while (_running)
        {
            if (_paused)
            {
                Thread.Sleep(200);
                last = nextFrame = sw.Elapsed.TotalSeconds;
                continue;
            }

            int fps = _onBattery ? Math.Min(_fps, 30) : _fps;
            double period = 1.0 / fps;

            double now = sw.Elapsed.TotalSeconds;
            anim += (float)((now - last) * _speed);
            last = now;

            var scene = _scene;
            for (int i = 0; i < _surfaces.Count; i++)
            {
                var s = _surfaces[i];
                if (!s.Occluded) s.RenderFrame(scene, anim, scene.UsesThickness ? _thickness : 1f);
            }

            if (StatsOn)
            {
                statFrames++;
                statWork += sw.Elapsed.TotalSeconds - now;
                if (now - statStart >= 5)
                {
                    long alloc = GC.GetAllocatedBytesForCurrentThread();
                    Log($"fps {statFrames / (now - statStart):0.0} (target {fps}), frame cost {statWork / statFrames * 1000:0.00} ms, " +
                        $"allocated {alloc - statAlloc} bytes in {statFrames} frames, scene {scene.Id}");
                    statFrames = 0; statWork = 0; statStart = now; statAlloc = GC.GetAllocatedBytesForCurrentThread();
                }
            }

            nextFrame += period;
            double wait = nextFrame - sw.Elapsed.TotalSeconds;
            if (wait < -period) { nextFrame = sw.Elapsed.TotalSeconds; continue; } // fell behind: don't try to catch up
            if (wait > 0) timer.Wait(wait);
        }
    }

    internal static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(AppConfig.Dir, "wallpaper.log"), $"[{DateTime.Now:HH:mm:ss}] {s}\r\n"); } catch { }
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        Stop();
        _watch.Dispose();
        _lockTimer.Dispose();
        _power.Dispose();
    }
}

/// <summary>High-resolution waitable timer (Windows 10 1803+), falls back to Sleep(1) loops.</summary>
internal sealed class PreciseTimer : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerExW(IntPtr attr, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private readonly IntPtr _h = CreateWaitableTimerExW(IntPtr.Zero, null, 0x2 /* HIGH_RESOLUTION */, 0x1F0003);

    public void Wait(double seconds)
    {
        if (_h == IntPtr.Zero) { Thread.Sleep(Math.Max(1, (int)(seconds * 1000))); return; }
        long due = -(long)(seconds * 10_000_000); // relative, in 100 ns units
        if (SetWaitableTimer(_h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) WaitForSingleObject(_h, 1000);
    }

    public void Dispose() { if (_h != IntPtr.Zero) CloseHandle(_h); }
}

/// <summary>Is a monitor fully hidden behind a maximized/fullscreen app window?</summary>
internal static class Occlusion
{
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out DesktopHost.RECT r, int size);

    public static bool Covered(Rectangle monitor)
    {
        bool covered = false;
        long area = (long)monitor.Width * monitor.Height;
        EnumWindows((h, _) =>
        {
            if (!Win.IsAppWindow(h) || IsIconic(h)) return true;
            if (DwmGetWindowAttribute(h, 9 /* EXTENDED_FRAME_BOUNDS */, out var r, 16) != 0) return true;
            var rect = Rectangle.Intersect(monitor, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            if ((long)rect.Width * rect.Height >= area * 0.9) { covered = true; return false; }
            return true;
        }, IntPtr.Zero);
        return covered;
    }
}

/// <summary>Tracks whether the display is switched off (GUID_CONSOLE_DISPLAY_STATE).</summary>
internal sealed class PowerWatcher : NativeWindow, IDisposable
{
    [DllImport("user32.dll")] private static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
    [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] private struct POWERBROADCAST_SETTING { public Guid PowerSetting; public int DataLength; public int Data; }

    private static Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private readonly IntPtr _reg;
    public bool DisplayOff { get; private set; }

    public PowerWatcher()
    {
        CreateHandle(new CreateParams { Caption = "Visor power watcher" });
        _reg = RegisterPowerSettingNotification(Handle, ref ConsoleDisplayState, 0);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0218 && m.WParam.ToInt32() == 0x8013) // WM_POWERBROADCAST / PBT_POWERSETTINGCHANGE
        {
            var s = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(m.LParam);
            if (s.PowerSetting == ConsoleDisplayState) DisplayOff = s.Data == 0; // 0 off, 1 on, 2 dimmed
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_reg != IntPtr.Zero) UnregisterPowerSettingNotification(_reg);
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
