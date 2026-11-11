using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using static Visor.Native;

namespace Visor;

internal sealed record BatteryInfo(bool Has, int Percent, bool Charging);
internal sealed record DriveStat(string Name, double FreeGb, double TotalGb);

/// <summary>
/// System metrics sampled once a second on a background thread, so slow calls
/// (network adapters, drives) never stall the UI or animations. The UI only reads the latest values.
/// </summary>
internal static class SystemStats
{
    public const int HistLen = 60;

    public static volatile float Cpu, Ram;
    public static double RamUsedGb, RamTotalGb, NetDown, NetUp;
    public static readonly float[] CpuHist = new float[HistLen], RamHist = new float[HistLen], NetHist = new float[HistLen];
    /// <summary>Index of the oldest sample. Changes every time a new sample lands.</summary>
    public static volatile int Head;
    public static volatile int Version;

    public static volatile bool Fullscreen;
    public static volatile BatteryInfo Battery = new(false, 0, false);
    public static volatile IReadOnlyList<DriveStat> Drives = Array.Empty<DriveStat>();

    /// <summary>Optional samplers. Only turned on while a widget needs them.</summary>
    public static volatile bool WantNetwork, WantDrives;

    private static ulong _prevIdle, _prevTotal;
    private static long _lastRx = -1, _lastTx;
    private static int _drivesAge = int.MaxValue;
    private static System.Threading.Timer? _timer;
    private static int _busy;

    public static void Start()
    {
        Sample();
        _timer = new System.Threading.Timer(_ => Sample(), null, 1000, 1000);
    }

    public static void Stop() => _timer?.Dispose();

    private static void Sample()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                ulong i = idle.Value, t = kernel.Value + user.Value; // kernel time includes idle
                ulong di = i - _prevIdle, dt = t - _prevTotal;
                if (_prevTotal != 0 && dt > 0) Cpu = Math.Clamp(100f * (1f - (float)di / dt), 0f, 100f);
                _prevIdle = i; _prevTotal = t;
            }

            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m))
            {
                Ram = m.dwMemoryLoad;
                RamTotalGb = m.ullTotalPhys / 1073741824.0;
                RamUsedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            }

            var ps = SystemInformation.PowerStatus;
            bool has = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0
                       && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown;
            var bat = new BatteryInfo(has, (int)Math.Round(ps.BatteryLifePercent * 100), ps.PowerLineStatus == PowerLineStatus.Online);
            if (bat != Battery) Battery = bat;

            Fullscreen = IsFullscreenAppRunning();

            if (WantNetwork) SampleNetwork();
            if (WantDrives && ++_drivesAge >= 30) { _drivesAge = 0; SampleDrives(); }

            int h = Head;
            CpuHist[h] = Cpu;
            RamHist[h] = Ram;
            NetHist[h] = (float)NetDown;
            Head = (h + 1) % HistLen;
            Version++;
        }
        catch { }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static void SampleNetwork()
    {
        long rx = 0, tx = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var s = ni.GetIPStatistics();
            rx += s.BytesReceived;
            tx += s.BytesSent;
        }
        if (_lastRx >= 0) { NetDown = Math.Max(0, rx - _lastRx); NetUp = Math.Max(0, tx - _lastTx); }
        _lastRx = rx; _lastTx = tx;
    }

    private static void SampleDrives()
    {
        Drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
            .Select(d => new DriveStat(
                $"{d.Name.TrimEnd('\\')} {d.VolumeLabel}".Trim(),
                d.AvailableFreeSpace / 1073741824.0,
                d.TotalSize / 1073741824.0))
            .ToList();
    }

    /// <summary>Forces a drive refresh on the next sample (used when a drives widget appears).</summary>
    public static void RequestDrives() { WantDrives = true; _drivesAge = int.MaxValue - 1; }

    public static string Uptime
    {
        get
        {
            var t = TimeSpan.FromMilliseconds(Environment.TickCount64);
            return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
        }
    }

    public static string Rate(double bytesPerSec) => bytesPerSec switch
    {
        < 1024 => $"{bytesPerSec:0} B/s",
        < 1024 * 1024 => $"{bytesPerSec / 1024:0.0} KB/s",
        _ => $"{bytesPerSec / 1048576:0.0} MB/s",
    };
}
