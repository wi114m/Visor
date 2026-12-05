using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Visor.Assistant;

/// <summary>
/// Cloned voices: talks to the local XTTS-v2 server (VoiceClone\xtts_server.py, Python + PyTorch on drive E).
/// Visor starts the server hidden when a cloned voice is selected and stops it on exit. Sentences are
/// synthesized one after another while the previous one plays, so speech flows without gaps.
/// </summary>
internal sealed class XttsSpeaker : IDisposable
{
    private const int Port = 5005;
    private static readonly HttpClient Http = new() { BaseAddress = new Uri($"http://127.0.0.1:{Port}/"), Timeout = TimeSpan.FromSeconds(90) };
    private static Process? _server;
    private static volatile bool _ready;

    /// <summary>Folder with venv\, xtts_server.py and voices\ (set from config at start-up).</summary>
    public static string Root { get; set; } = DefaultRoot();
    public static string VoicesDir => Path.Combine(Root, "voices");
    private static string Python => Path.Combine(Root, "venv", "Scripts", "python.exe");
    private static string Script => Path.Combine(Root, "xtts_server.py");
    public static bool Installed => File.Exists(Python) && File.Exists(Script);
    public static bool Ready => _ready;

    /// <summary>VoiceClone next to the Visor project folder (…\project\VoiceClone), if it exists.</summary>
    private static string DefaultRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "VoiceClone");
            if (File.Exists(Path.Combine(candidate, "xtts_server.py"))) return candidate;
        }
        return Path.Combine(AppConfig.Dir, "VoiceClone");
    }

    public static List<string> Voices() => Directory.Exists(VoicesDir)
        ? Directory.GetFiles(VoicesDir, "*.wav").Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(n => n).ToList()
        : new();

    /// <summary>Starts the server if it isn't running and watches until the model is loaded (about a minute).</summary>
    public static void EnsureServer()
    {
        if (!Installed) return;
        _ = Task.Run(async () =>
        {
            if (await Healthy()) return;
            if (_server is not { HasExited: false })
            {
                var psi = new ProcessStartInfo(Python, $"\"{Script}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                psi.Environment["TTS_HOME"] = Path.Combine(Root, "models");
                psi.Environment["HF_HOME"] = Path.Combine(Root, "hf-cache");
                psi.Environment["COQUI_TOS_AGREED"] = "1"; // CPML (non-commercial) accepted by the user
                psi.Environment["VISOR_XTTS_PORT"] = Port.ToString();
                try
                {
                    _server = Process.Start(psi);
                    _server!.OutputDataReceived += (_, _) => { };
                    _server.ErrorDataReceived += (_, _) => { };
                    _server.BeginOutputReadLine();
                    _server.BeginErrorReadLine();
                }
                catch { return; }
            }
            for (int i = 0; i < 180 && !await Healthy(); i++) await Task.Delay(1000);
        });
    }

    private static async Task<bool> Healthy()
    {
        try
        {
            using var cts = new CancellationTokenSource(1500);
            var h = await Http.GetFromJsonAsync<JsonElement>("health", cts.Token);
            _ready = h.TryGetProperty("ready", out var r) && r.GetBoolean();
            return _ready;
        }
        catch { _ready = false; return false; }
    }

    /// <summary>Stops the server Visor started (called on exit).</summary>
    public static void Shutdown()
    {
        try { if (_server is { HasExited: false }) _server.Kill(true); } catch { }
        _server = null;
        _ready = false;
    }

    // ---------- Speaking ----------

    public event Action? SentenceDone;
    public event Action<float>? Level;

    private readonly string _voice;
    private readonly float _speed;
    private readonly object _lock = new();
    private readonly Queue<string> _toSynth = new();
    private readonly Queue<string> _ready2 = new();
    private bool _synthBusy;
    private int _generation;
    private WaveOutEvent? _out;
    private WaveFileReader? _reader;

    public XttsSpeaker(string voice, float speed)
    {
        _voice = voice;
        _speed = Math.Clamp(speed, 0.5f, 2f);
    }

    public void Speak(string sentence)
    {
        lock (_lock)
        {
            _toSynth.Enqueue(sentence.Replace('\n', ' ').Trim());
            if (_synthBusy) return;
            _synthBusy = true;
        }
        _ = Task.Run(SynthLoop);
    }

    private async Task SynthLoop()
    {
        while (true)
        {
            string text;
            int gen;
            lock (_lock)
            {
                if (_toSynth.Count == 0) { _synthBusy = false; return; }
                text = _toSynth.Dequeue();
                gen = _generation;
            }
            string? path = null;
            try
            {
                // Buffered body with Content-Length: Python's http.server can't read chunked requests.
                using var body = new StringContent(JsonSerializer.Serialize(new { text, voice = _voice, speed = _speed }), System.Text.Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync("tts", body);
                if (resp.IsSuccessStatusCode)
                    path = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString();
            }
            catch { }
            lock (_lock)
            {
                if (gen != _generation) { TryDelete(path); continue; } // cancelled meanwhile
                if (path == null) { ThreadPool.QueueUserWorkItem(_ => SentenceDone?.Invoke()); continue; }
                _ready2.Enqueue(path);
            }
            PlayNext();
        }
    }

    private void PlayNext()
    {
        lock (_lock)
        {
            if (_out != null || _ready2.Count == 0) return;
            string path = _ready2.Dequeue();
            try
            {
                _reader = new WaveFileReader(path);
                var meter = new MeteringSampleProvider(_reader.ToSampleProvider(), _reader.WaveFormat.SampleRate / 30);
                meter.StreamVolume += (_, e) => Level?.Invoke(Math.Clamp(e.MaxSampleValues.Max() * 1.6f, 0, 1));
                var player = new WaveOutEvent { DesiredLatency = 120 };
                player.Init(new LiveVolume(meter).ToWaveProvider());
                player.PlaybackStopped += (_, _) => Finished(path, player);
                _out = player;
                player.Play();
            }
            catch
            {
                _reader?.Dispose(); _reader = null;
                TryDelete(path);
                ThreadPool.QueueUserWorkItem(_ => { SentenceDone?.Invoke(); PlayNext(); });
            }
        }
    }

    private void Finished(string path, WaveOutEvent player)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_out, player)) { TryDelete(path); return; }
            _out.Dispose(); _out = null;
            _reader?.Dispose(); _reader = null;
        }
        TryDelete(path);
        SentenceDone?.Invoke();
        PlayNext();
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _generation++;
            _toSynth.Clear();
            while (_ready2.Count > 0) TryDelete(_ready2.Dequeue());
            if (_out != null)
            {
                var o = _out;
                _out = null;
                try { o.Stop(); } catch { }
                o.Dispose();
                _reader?.Dispose(); _reader = null;
            }
        }
    }

    private static void TryDelete(string? path) { if (path != null) try { File.Delete(path); } catch { } }

    public void Dispose() => Cancel();

    /// <summary>
    /// Makes a cloned voice from any audio or video file with ffmpeg: mono 24 kHz, silences removed,
    /// loudness evened, up to 30 s. Returns the new voice name, or throws with a readable message.
    /// </summary>
    public static string CloneFromFile(string source, string name)
    {
        string ffmpeg = FindFfmpeg() ?? throw new InvalidOperationException("ffmpeg wasn't found. Put ffmpeg.exe in the VoiceClone folder or on PATH.");
        name = string.Join("_", name.Split(Path.GetInvalidFileNameChars())).Trim();
        if (name.Length == 0) name = "Cloned voice";
        Directory.CreateDirectory(VoicesDir);
        string target = Path.Combine(VoicesDir, name + ".wav");
        var psi = new ProcessStartInfo(ffmpeg,
            $"-hide_banner -loglevel error -y -i \"{source}\" -vn -ac 1 -ar 24000 " +
            "-af \"silenceremove=start_periods=1:start_threshold=-45dB:stop_periods=-1:stop_threshold=-45dB:stop_duration=0.6,loudnorm=I=-18:TP=-2:LRA=11\" " +
            $"-t 30 \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(120_000);
        if (p.ExitCode != 0 || !File.Exists(target) || new FileInfo(target).Length < 48_000 * 3)
            throw new InvalidOperationException("Couldn't extract enough speech (need at least ~3 s). " + err.Trim());
        return name;
    }

    private static string? FindFfmpeg()
    {
        var local = Path.Combine(Root, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var f = Path.Combine(dir.Trim(), "ffmpeg.exe"); if (File.Exists(f)) return f; } catch { }
        }
        return null;
    }
}
