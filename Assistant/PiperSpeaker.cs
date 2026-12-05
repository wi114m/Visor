using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Visor.Assistant;

/// <summary>
/// Neural text-to-speech with Piper (offline, ONNX). One piper.exe process stays loaded per voice:
/// each sentence written to its stdin becomes a WAV file whose path comes back on stdout; files are
/// played in order with NAudio, and the playback loudness drives the orb.
/// </summary>
internal sealed class PiperSpeaker : IDisposable
{
    public static string Exe => Path.Combine(AppConfig.Dir, "piper", "piper", "piper.exe");
    public static string VoicesDir => Path.Combine(AppConfig.Dir, "voices");
    public static bool EngineInstalled => File.Exists(Exe);

    public static List<string> InstalledVoices() => Directory.Exists(VoicesDir)
        ? Directory.GetFiles(VoicesDir, "*.onnx").Where(f => File.Exists(f + ".json")).Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(n => n).ToList()
        : new();

    /// <summary>Raised (worker thread) when one sentence finished playing or was dropped.</summary>
    public event Action? SentenceDone;
    /// <summary>Playback loudness 0..1 (worker thread).</summary>
    public event Action<float>? Level;

    private readonly string _voice;
    private readonly float _speed;
    private readonly string _outDir = Path.Combine(Path.GetTempPath(), "visor-piper");
    private readonly object _lock = new();
    private readonly Queue<string> _ready = new();
    private Process? _proc;
    private WaveOutEvent? _out;
    private WaveFileReader? _reader;
    private int _discard;   // outputs still coming from piper for sentences that were cancelled
    private int _inFlight;  // sentences sent to piper but not yet back

    public PiperSpeaker(string voice, float speed)
    {
        _voice = voice;
        _speed = Math.Clamp(speed, 0.5f, 2f);
        Directory.CreateDirectory(_outDir);
    }

    private void EnsureProcess()
    {
        if (_proc is { HasExited: false }) return;
        string model = Path.Combine(VoicesDir, _voice + ".onnx");
        var psi = new ProcessStartInfo(Exe)
        {
            Arguments = $"--model \"{model}\" --output_dir \"{_outDir}\" --length_scale {(1f / _speed).ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Exe)!,
        };
        _proc = Process.Start(psi)!;
        _proc.StandardInput.AutoFlush = true;
        _proc.ErrorDataReceived += (_, _) => { };
        _proc.BeginErrorReadLine();
        _proc.OutputDataReceived += (_, e) =>
        {
            var path = e.Data?.Trim();
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return;
            lock (_lock)
            {
                _inFlight = Math.Max(0, _inFlight - 1);
                if (_discard > 0) { _discard--; TryDelete(path); return; }
                _ready.Enqueue(path);
            }
            PlayNext();
        };
        _proc.BeginOutputReadLine();
    }

    public void Speak(string sentence)
    {
        string line = sentence.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length == 0) { SentenceDone?.Invoke(); return; }
        try
        {
            EnsureProcess();
            lock (_lock) _inFlight++;
            _proc!.StandardInput.WriteLine(line);
        }
        catch
        {
            lock (_lock) _inFlight = Math.Max(0, _inFlight - 1);
            SentenceDone?.Invoke();
        }
    }

    private void PlayNext()
    {
        string? path;
        lock (_lock)
        {
            if (_out != null || _ready.Count == 0) return;
            path = _ready.Dequeue();
            try
            {
                _reader = new WaveFileReader(path);
                var meter = new MeteringSampleProvider(_reader.ToSampleProvider(), _reader.WaveFormat.SampleRate / 30);
                meter.StreamVolume += (_, e) => Level?.Invoke(Math.Clamp(e.MaxSampleValues.Max() * 1.6f, 0, 1));
                _out = new WaveOutEvent { DesiredLatency = 120 };
                _out.Init(new LiveVolume(meter).ToWaveProvider());
                string done = path;
                var player = _out;
                player.PlaybackStopped += (_, _) => Finished(done, player);
                _out.Play();
            }
            catch
            {
                CleanupPlayer();
                TryDelete(path);
                ThreadPool.QueueUserWorkItem(_ => { SentenceDone?.Invoke(); PlayNext(); });
            }
        }
    }

    private void Finished(string path, WaveOutEvent player)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_out, player)) { TryDelete(path); return; } // cancelled: Cancel() already cleaned up
            CleanupPlayer();
        }
        TryDelete(path);
        SentenceDone?.Invoke();
        PlayNext();
    }

    private void CleanupPlayer()
    {
        _out?.Dispose(); _out = null;
        _reader?.Dispose(); _reader = null;
    }

    /// <summary>Stops playback and drops everything queued (sentences already sent to piper are discarded on arrival).</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            _discard += _inFlight;
            _inFlight = 0;
            while (_ready.Count > 0) TryDelete(_ready.Dequeue());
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

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }

    public void Dispose()
    {
        Cancel();
        try { if (_proc is { HasExited: false }) { _proc.StandardInput.Close(); _proc.Kill(); } } catch { }
        _proc?.Dispose();
    }
}
