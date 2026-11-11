using System.Globalization;

namespace Visor;

internal static class Program
{
    /// <summary>VISOR_DEBUG=1: notch pinned open, widgets above all windows (for screenshots/debugging).</summary>
    public static readonly bool Debug = Environment.GetEnvironmentVariable("VISOR_DEBUG") == "1";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "Visor.SingleInstance.7c1f3a", out bool created);
        if (!created) return; // already running

        try { CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = new CultureInfo("en-US"); }
        catch { /* keep system culture */ }

        Application.ThreadException += (_, e) => Log(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);

        ApplicationConfiguration.Initialize();
        var app = new TrayApp();
        // VISOR_STARTLOG=1: how long startup took, from process creation until the tray and notch are up.
        if (Environment.GetEnvironmentVariable("VISOR_STARTLOG") == "1")
        {
            var started = System.Diagnostics.Process.GetCurrentProcess().StartTime;
            var t = new System.Windows.Forms.Timer { Interval = 1 };
            t.Tick += (_, _) =>
            {
                t.Dispose();
                try { File.AppendAllText(Path.Combine(AppConfig.Dir, "startup.log"), $"[{DateTime.Now:HH:mm:ss}] ready in {(DateTime.Now - started).TotalMilliseconds:0} ms{Environment.NewLine}"); } catch { }
            };
            t.Start(); // first tick runs once the message loop is idle, i.e. everything has been shown
        }
        Application.Run(app);
    }

    private static void Log(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.AppendAllText(Path.Combine(AppConfig.Dir, "error.log"), $"[{DateTime.Now:u}] {ex}\r\n\r\n");
        }
        catch { }
    }
}
