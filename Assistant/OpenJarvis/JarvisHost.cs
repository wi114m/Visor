using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Visor.Assistant.OpenJarvis;

/// <summary>
/// Runs the OpenJarvis backend (`jarvis serve`, Python) as a hidden child process on 127.0.0.1, or uses
/// one that is already listening on the configured port. Visor writes the backend's config.toml itself
/// (persona, tools, Visor's tool server), waits for GET /health, restarts the backend if it crashes, and
/// stops it on exit. The process is put in a Windows job object, so it also dies if Visor is killed.
/// stdout/stderr go to %AppData%\Visor\logs\openjarvis.log.
/// </summary>
internal sealed class JarvisHost : IDisposable
{
    private readonly Func<OpenJarvisSettings> _settings;
    private readonly Func<VisorMcpServer?> _tools;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly object _logLock = new();
    private Process? _process;
    private IntPtr _job;
    private bool _stopping;
    private readonly List<DateTime> _restarts = new();

    public static string Home => Path.Combine(AppConfig.Dir, "openjarvis");
    public static string ConfigFile => Path.Combine(Home, "config.toml");
    public static string LogFile => Path.Combine(AppConfig.Dir, "logs", "openjarvis.log");

    /// <summary>Why the backend isn't available (shown to the user), or null.</summary>
    public string? LastError { get; private set; }
    public bool Running => _process is { HasExited: false };

    public JarvisHost(Func<OpenJarvisSettings> settings, Func<VisorMcpServer?> tools)
    {
        _settings = settings;
        _tools = tools;
    }

    private OpenJarvisSettings S { get { var s = _settings(); s.Normalize(); return s; } }
    public Uri BaseUri => new($"http://127.0.0.1:{S.Port}/");

    // ---------- Install check ----------

    /// <summary>The OpenJarvis checkout: the setting, else a "jarvis" folder next to Visor or a few levels up.</summary>
    public static string? FindRepo(OpenJarvisSettings s)
    {
        if (s.RepoPath.Length > 0) return File.Exists(Path.Combine(s.RepoPath, "pyproject.toml")) ? s.RepoPath : null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "jarvis");
            if (File.Exists(Path.Combine(candidate, "pyproject.toml")) && Directory.Exists(Path.Combine(candidate, "src", "openjarvis")))
                return candidate;
        }
        return null;
    }

    private static string JarvisExe(string repo) => Path.Combine(repo, ".venv", "Scripts", "jarvis.exe");

    public static string? FindUv(OpenJarvisSettings s)
    {
        if (s.UvPath.Length > 0) return File.Exists(s.UvPath) ? s.UvPath : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var f = Path.Combine(dir.Trim(), "uv.exe"); if (File.Exists(f)) return f; } catch { }
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uv.exe");
        return File.Exists(local) ? local : null;
    }

    /// <summary>Null when the backend can start; otherwise what to do, in plain words.</summary>
    public static string? CheckInstall(OpenJarvisSettings s)
    {
        var repo = FindRepo(s);
        if (repo == null)
            return "OpenJarvis wasn't found. Get it with \"git submodule update --init\" in the Visor folder, " +
                   "or set its folder in tray menu > Jarvis > OpenJarvis settings.";
        if (File.Exists(JarvisExe(repo))) return null;
        return FindUv(s) == null
            ? "OpenJarvis isn't installed yet. Install uv (https://docs.astral.sh/uv/), then run " +
              $"\"uv sync --extra server\" in {repo}. Python 3.10 to 3.13 is needed; uv can download it."
            : $"OpenJarvis isn't installed yet. Run \"uv sync --extra server\" in {repo}.";
    }

    // ---------- Lifecycle ----------

    public async Task<bool> HealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var r = await _http.GetAsync(new Uri(BaseUri, "health"), ct);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Starts the backend if needed and waits until /health answers (a cold start takes 10-30 s).</summary>
    public async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        await _startLock.WaitAsync(ct);
        try
        {
            _stopping = false;
            if (await HealthyAsync(ct)) { LastError = null; return true; }
            if (!Running && !StartProcess()) return false;
            var until = DateTime.UtcNow.AddSeconds(150);
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                if (await HealthyAsync(ct)) { LastError = null; return true; }
                if (!Running)
                {
                    LastError = $"OpenJarvis stopped while starting. See {LogFile}.";
                    return false;
                }
                await Task.Delay(700, ct);
            }
            LastError = $"OpenJarvis didn't start in time. See {LogFile}.";
            return false;
        }
        finally { _startLock.Release(); }
    }

    /// <summary>Starts the backend in the background (autostart, or while the user is still talking).</summary>
    public void WarmUp() => _ = Task.Run(async () => { try { await EnsureStartedAsync(CancellationToken.None); } catch { } });

    private bool StartProcess()
    {
        var s = S;
        if (CheckInstall(s) is { } problem) { LastError = problem; return false; }
        string repo = FindRepo(s)!;
        try
        {
            WriteConfig(s);
            var psi = new ProcessStartInfo(JarvisExe(repo),
                $"serve --host 127.0.0.1 --port {s.Port} --engine \"{s.Engine}\" --model \"{s.Model}\" --agent \"{s.Agent}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = repo,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["OPENJARVIS_HOME"] = Home;
            psi.Environment["OPENJARVIS_CONFIG"] = ConfigFile;
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["NO_COLOR"] = "1";
            // Keep the assistant local: without these OpenJarvis would also route to cloud providers.
            foreach (var key in new[] { "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENROUTER_API_KEY" })
                psi.Environment.Remove(key);

            RotateLog();
            Log($"--- starting: jarvis {psi.Arguments}");
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (e.Data != null) Log(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Log(e.Data); };
            p.Exited += (_, _) => OnExited(p);
            p.Start();
            KillWithVisor(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _process = p;
            return true;
        }
        catch (Exception ex)
        {
            LastError = "OpenJarvis couldn't start: " + ex.Message;
            Log(LastError);
            return false;
        }
    }

    private void OnExited(Process p)
    {
        int code = -1;
        try { code = p.ExitCode; } catch { }
        Log($"--- exited with code {code}");
        if (_stopping || !ReferenceEquals(p, _process)) return;
        // Restart after a crash, but give up if it keeps crashing (3 times in 5 minutes).
        _restarts.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        if (_restarts.Count >= 3)
        {
            LastError = $"OpenJarvis keeps stopping. See {LogFile}.";
            return;
        }
        _restarts.Add(DateTime.UtcNow);
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            if (!_stopping) WarmUp();
        });
    }

    /// <summary>Stops the backend Visor started (on exit, or so changed settings take effect on the next question).</summary>
    public void Stop()
    {
        _stopping = true;
        var p = _process;
        _process = null;
        try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
        p?.Dispose();
    }

    public void Dispose()
    {
        Stop();
        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
        _http.Dispose();
    }

    // ---------- Backend config ----------

    /// <summary>
    /// Writes the backend's config.toml: localhost only, no telemetry or analytics, Visor's persona, and
    /// Visor's tool server (MCP) so the agent can act on the PC. Nothing in the OpenJarvis checkout is changed.
    /// </summary>
    private void WriteConfig(OpenJarvisSettings s)
    {
        Directory.CreateDirectory(Home);
        var tools = new List<string> { "think", "calculator" };
        string mcp = "";
        if (_tools() is { } server && server.Url != null)
        {
            tools.AddRange(VisorMcpServer.ToolNames);
            mcp = JsonSerializer.Serialize(new[] { new { name = "visor", url = server.Url, token = server.Token } });
        }
        string prompt =
            $"You are {Persona.Name}, a voice assistant built into Visor on the user's Windows PC. " +
            "Everything you write is read aloud, so answer in one to three short spoken sentences: " +
            "no markdown, no lists, no emoji, no code. " +
            "To do something on the PC (open apps, folders or files, control music and volume, run the user's own " +
            "commands, check the time, battery or load, change the live wallpaper) call the visor_ tools; " +
            "never claim you did something without calling a tool.";

        var t = new StringBuilder();
        t.AppendLine("# Written by Visor on every start of the backend; edit settings in Visor instead.");
        t.AppendLine("[server]");
        t.AppendLine("host = \"127.0.0.1\"");
        t.AppendLine($"port = {s.Port}");
        t.AppendLine($"agent = {Toml(s.Agent)}");
        t.AppendLine($"model = {Toml(s.Model)}");
        t.AppendLine("cors_origins = []");
        t.AppendLine();
        t.AppendLine("[agent]");
        t.AppendLine("max_turns = 6");
        t.AppendLine($"default_system_prompt = {Toml(prompt)}");
        t.AppendLine();
        t.AppendLine("[tools]");
        t.AppendLine($"enabled = {Toml(string.Join(",", tools))}");
        t.AppendLine();
        t.AppendLine("[tools.mcp]");
        t.AppendLine($"enabled = {(mcp.Length > 0 ? "true" : "false")}");
        t.AppendLine($"servers = {Toml(mcp)}");
        t.AppendLine();
        t.AppendLine("[telemetry]");
        t.AppendLine("enabled = false");
        t.AppendLine();
        t.AppendLine("[analytics]");
        t.AppendLine("enabled = false");
        t.AppendLine("choice_recorded = true");
        File.WriteAllText(ConfigFile, t.ToString(), new UTF8Encoding(false));
    }

    /// <summary>A TOML basic string.</summary>
    private static string Toml(string v)
    {
        var b = new StringBuilder("\"");
        foreach (char c in v)
        {
            switch (c)
            {
                case '\\': b.Append("\\\\"); break;
                case '"': b.Append("\\\""); break;
                case '\n': b.Append("\\n"); break;
                case '\r': break;
                case '\t': b.Append("\\t"); break;
                default:
                    if (c < 0x20) b.Append($"\\u{(int)c:X4}"); else b.Append(c);
                    break;
            }
        }
        return b.Append('"').ToString();
    }

    // ---------- Log ----------

    private void Log(string line)
    {
        lock (_logLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\r\n");
            }
            catch { }
        }
    }

    private void RotateLog()
    {
        lock (_logLock)
        {
            try
            {
                var f = new FileInfo(LogFile);
                if (f.Exists && f.Length > 2_000_000) File.Move(LogFile, LogFile + ".old", overwrite: true);
            }
            catch { }
        }
    }

    // ---------- Job object: the backend dies with Visor ----------

    private void KillWithVisor(Process p)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(_job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            AssignProcessToJobObject(_job, p.Handle);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
