namespace Visor;

/// <summary>
/// Asks UI Automation what sits under candidate notch positions, on its own MTA thread so a slow
/// or hung app can never stall the UI. While a probe runs the notch is briefly click-through,
/// so hit-testing sees the app below rather than the notch itself.
/// </summary>
internal sealed class UiaProbe : IDisposable
{
    // Things you'd click or read: buttons, tabs, menu items, links, edits, list/tree items, text, icons...
    private static readonly HashSet<int> Elements = new()
    {
        50000, 50002, 50003, 50004, 50005, 50006, 50007, 50011, 50013, 50015, 50016,
        50019, 50020, 50024, 50031, 50035,
    };

    /// <param name="StopAtFirstHit">Only "clear or not" matters: stop counting a candidate at its first hit.</param>
    public sealed record Request(IntPtr NotchHwnd, Rectangle[][] Candidates, bool StopAtFirstHit, Action<int[]> Done);

    private readonly Control _owner;
    private readonly AutoResetEvent _signal = new(false);
    private volatile Request? _pending;
    private volatile bool _alive = true;
    private readonly bool _log = Environment.GetEnvironmentVariable("VISOR_PROBELOG") == "1";

    public UiaProbe(Control owner)
    {
        _owner = owner;
        var t = new Thread(Loop) { IsBackground = true, Name = "Visor.UiaProbe", Priority = ThreadPriority.BelowNormal };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
    }

    public void Submit(Request r)
    {
        _pending = r;
        _signal.Set();
    }

    private void Loop()
    {
        IUIAutomation? uia = null;
        while (_alive)
        {
            _signal.WaitOne();
            var req = Interlocked.Exchange(ref _pending, null);
            if (!_alive || req == null) continue;

            var hits = new int[req.Candidates.Length];
            Array.Fill(hits, -1);
            var log = _log ? new System.Text.StringBuilder() : null;
            try
            {
                uia ??= (IUIAutomation)new CUIAutomation();
                Win.SetClickThrough(req.NotchHwnd, true);
                try
                {
                    for (int i = 0; i < req.Candidates.Length; i++)
                    {
                        hits[i] = Count(uia, req.Candidates[i], req.StopAtFirstHit, log);
                        log?.Append($" => candidate {i}: {hits[i]} hits\r\n");
                        if (hits[i] == 0) break; // candidates come in preference order
                    }
                }
                finally { Win.SetClickThrough(req.NotchHwnd, false); }
            }
            catch (Exception ex) { log?.Append(ex + "\r\n"); }

            if (log != null)
                try { File.AppendAllText(Path.Combine(AppConfig.Dir, "probe.log"), $"[{DateTime.Now:HH:mm:ss}]\r\n{log}"); } catch { }

            try { _owner.BeginInvoke(() => req.Done(hits)); } catch { }
        }
    }

    private static int Count(IUIAutomation uia, Rectangle[] rects, bool stopAtFirst, System.Text.StringBuilder? log)
    {
        int hits = 0, self = Environment.ProcessId;
        foreach (var r in rects)
        {
            // One row through the middle (tabs, titles and buttons span the bar's height):
            // 5 points across the notch, 3 across the small bubble. Middle first finds a blocker sooner.
            int[] cols = r.Width > 120 ? new[] { 2, 0, 4, 1, 3 } : new[] { 1, 0, 2 };
            int last = cols.Length - 1;
            foreach (int col in cols)
            {
                int x = r.Left + 4 + (r.Width - 8) * col / last;
                int y = r.Top + r.Height / 2;
                if (uia.ElementFromPoint(new Native.POINT(x, y), out var el) != 0 || el == null) continue;
                try
                {
                    el.get_CurrentProcessId(out int pid);
                    el.get_CurrentControlType(out int ct);
                    bool hit = pid != self && Elements.Contains(ct);
                    if (hit) hits++;
                    log?.Append($"  ({x},{y}) pid={pid} type={ct}{(hit ? " HIT" : "")}\r\n");
                }
                finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(el); }
                if (stopAtFirst && hits > 0) return hits;
            }
        }
        return hits;
    }

    public void Dispose()
    {
        _alive = false;
        _signal.Set();
    }
}
