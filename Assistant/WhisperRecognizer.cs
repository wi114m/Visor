using System.Text.RegularExpressions;
using NAudio.Wave;
using Whisper.net;

namespace Visor.Assistant;

/// <summary>
/// Offline speech-to-text with Whisper (whisper.cpp via Whisper.net). Records one phrase from the
/// default microphone, detects when you stop talking, then transcribes it locally.
/// The model is loaded on first use and freed again after a few idle minutes (unless the wake
/// word listener keeps it in use).
/// </summary>
internal sealed class WhisperRecognizer : IDisposable
{
    public static string ModelPath => Path.Combine(AppConfig.Dir, "models", "ggml-base.en.bin");
    public static bool Available => File.Exists(ModelPath) && new FileInfo(ModelPath).Length > 50_000_000;
    /// <summary>Small model for the always-on wake word check (about 4x less CPU than base.en).</summary>
    public static string TinyPath => Path.Combine(AppConfig.Dir, "models", "ggml-tiny.en.bin");
    public static bool TinyAvailable => File.Exists(TinyPath) && new FileInfo(TinyPath).Length > 30_000_000;

    // Short on purpose: a long prompt costs decoding time. It nudges spelling of likely words.
    private static string BasePrompt => $"{Persona.Name}. Open Spotify, Chrome, YouTube.";
    /// <summary>Phrases from the user's own commands, so names like "Genshin" are recognized.</summary>
    public static volatile string ExtraVocabulary = "";
    private static string DefaultPrompt => ExtraVocabulary.Length == 0 ? BasePrompt : BasePrompt + " " + ExtraVocabulary + ".";

    public const int Rate = 16000;
    private const float MinThreshold = 0.006f;
    private static readonly TimeSpan InitialSilence = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan EndSilence = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan MaxPhrase = TimeSpan.FromSeconds(14);

    public event Action<float>? Level;           // 0..1, raised on the capture thread
    public event Action? SpeechEnded;            // recording stopped, transcription started
    public event Action<string?>? Final;         // raised on a worker thread; null = nothing understood

    private readonly object _lock = new();       // audio buffer
    private readonly object _modelLock = new();  // model load/unload (slow; kept apart from capture)
    private readonly SemaphoreSlim _decode = new(1, 1);
    private WhisperFactory? _factory, _tiny;
    private System.Threading.Timer? _unload;

    /// <summary>While true (wake word on) the wake model (tiny.en, or base.en without it) stays loaded.</summary>
    public bool KeepLoaded { get; set; }

    private WaveInEvent? _wave;
    private readonly List<float> _samples = new();
    private float _noise = 0.004f, _threshold = MinThreshold;
    private bool _speaking;
    private DateTime _started, _lastVoice;
    private volatile bool _active;
    private CancellationTokenSource? _cts;

    // ---------- One request from the mic ----------

    public void Start()
    {
        Stop();
        lock (_lock) { _samples.Clear(); }
        _speaking = false;
        _noise = 0.004f;
        _threshold = MinThreshold;
        _started = _lastVoice = DateTime.UtcNow;
        _cts = new CancellationTokenSource();

        _ = Task.Run(EnsureModel); // load the model while the user is talking

        _wave = new WaveInEvent { DeviceNumber = -1 /* the Windows default mic */, WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 50 };
        _wave.DataAvailable += OnData;
        _active = true;
        _wave.StartRecording();
    }

    /// <summary>Cancels recording and any transcription in flight.</summary>
    public void Stop()
    {
        _active = false;
        _cts?.Cancel();
        StopCapture();
    }

    private void StopCapture()
    {
        var w = _wave;
        _wave = null;
        if (w == null) return;
        w.DataAvailable -= OnData;
        try { w.StopRecording(); } catch { }
        w.Dispose();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (!_active) return;
        var chunk = Pcm16ToFloat(e.Buffer, e.BytesRecorded, out float rms);
        lock (_lock) { _samples.AddRange(chunk); }
        Level?.Invoke(Math.Clamp(rms * 9f, 0, 1));

        var now = DateTime.UtcNow;
        if (!_speaking)
        {
            // Track the room's noise floor until speech begins; speech = clearly above it.
            _noise = _noise * 0.9f + rms * 0.1f;
            _threshold = Math.Max(MinThreshold, _noise * 2.8f);
            if (rms > _threshold) { _speaking = true; _lastVoice = now; }
            else if (now - _started > InitialSilence) { Finish(transcribe: false); }
            else TrimLeadingSilence();
            return;
        }

        if (rms > _threshold * 0.7f) _lastVoice = now;
        if (now - _lastVoice > EndSilence || now - _started > MaxPhrase) Finish(transcribe: true);
    }

    public static float[] Pcm16ToFloat(byte[] buffer, int bytes, out float rms)
    {
        int n = bytes / 2;
        var chunk = new float[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            float s = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            chunk[i] = s;
            sum += s * s;
        }
        rms = (float)Math.Sqrt(sum / Math.Max(1, n));
        return chunk;
    }

    /// <summary>Keep only ~0.4 s before speech starts, so quiet waiting isn't transcribed.</summary>
    private void TrimLeadingSilence()
    {
        lock (_lock)
        {
            int keep = Rate * 4 / 10;
            if (_samples.Count > keep * 2) _samples.RemoveRange(0, _samples.Count - keep);
        }
    }

    private void Finish(bool transcribe)
    {
        if (!_active) return;
        _active = false;
        float[] audio;
        lock (_lock) { audio = _samples.ToArray(); }
        var ct = _cts?.Token ?? CancellationToken.None;

        // StopRecording must not run on the capture callback thread.
        _ = Task.Run(async () =>
        {
            StopCapture();
            if (!transcribe) { Final?.Invoke(null); return; }
            SpeechEnded?.Invoke();
            string? text = null;
            try { text = await TranscribeAsync(audio, null, ct); } catch (OperationCanceledException) { return; } catch { }
            if (!ct.IsCancellationRequested) Final?.Invoke(text);
        });
    }

    // ---------- Model ----------

    private WhisperFactory EnsureModel()
    {
        lock (_modelLock)
        {
            return _factory ??= WhisperFactory.FromPath(ModelPath);
        }
    }

    private WhisperFactory EnsureModel(bool tiny)
    {
        if (!tiny || !TinyAvailable) return EnsureModel();
        lock (_modelLock)
        {
            return _tiny ??= WhisperFactory.FromPath(TinyPath);
        }
    }

    /// <summary>
    /// Transcribes 16 kHz mono audio. The encoder normally processes a fixed 30 s window; fitting the
    /// audio context to the clip makes short phrases about 7x faster with the same accuracy.
    /// </summary>
    public async Task<string?> TranscribeAsync(float[] audio, string? prompt, CancellationToken ct, bool tiny = false)
    {
        if (audio.Length < Rate / 3) return null; // under a third of a second: nothing useful
        var factory = EnsureModel(tiny);
        ScheduleUnload();

        audio = (float[])audio.Clone(); // callers may transcribe the same clip twice
        Normalize(audio);
        double seconds = audio.Length / (double)Rate;
        int audioCtx = Math.Min(1500, (int)Math.Ceiling(seconds * 50) + 128);

        await _decode.WaitAsync(ct);
        try
        {
            using var processor = factory.CreateBuilder()
                .WithLanguage("en")
                .WithPrompt(prompt ?? DefaultPrompt)
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 6))
                .WithAudioContextSize(audioCtx)
                .WithNoContext()
                .WithSingleSegment()
                .Build();

            var text = new System.Text.StringBuilder();
            await foreach (var seg in processor.ProcessAsync(audio, ct))
                text.Append(seg.Text);
            return Clean(text.ToString());
        }
        finally { _decode.Release(); }
    }

    /// <summary>
    /// Automatic gain: scales a quiet recording so its loudest part reaches about 70% of full scale
    /// (at most 24x, so pure noise isn't blown up into fake speech). Whisper is much less accurate on quiet input.
    /// </summary>
    private static void Normalize(float[] audio)
    {
        float peak = 0;
        for (int i = 0; i < audio.Length; i++) { float a = Math.Abs(audio[i]); if (a > peak) peak = a; }
        if (peak < 1e-4f || peak >= 0.7f) return;
        float gain = Math.Min(24f, 0.7f / peak);
        for (int i = 0; i < audio.Length; i++) audio[i] *= gain;
    }

    /// <summary>Drops Whisper's non-speech markers ("[BLANK_AUDIO]", "(music)") and filler hallucinations.</summary>
    private static string? Clean(string raw)
    {
        string t = Regex.Replace(raw, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*", " ");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        if (t.Length < 2) return null;
        if (Regex.IsMatch(t, @"^(thank you\.?|thanks for watching!?|you|bye\.?|\.+)$", RegexOptions.IgnoreCase)) return null;
        return t;
    }

    /// <summary>Frees the model's memory a few minutes after the last use.</summary>
    private void ScheduleUnload()
    {
        _unload?.Dispose();
        _unload = new System.Threading.Timer(_ =>
        {
            if (!_decode.Wait(0)) { ScheduleUnload(); return; }
            _decode.Release();
            bool keepBase = _active || (KeepLoaded && !TinyAvailable);
            lock (_modelLock)
            {
                if (!keepBase) { _factory?.Dispose(); _factory = null; }
                if (!KeepLoaded) { _tiny?.Dispose(); _tiny = null; }
            }
            Native.TrimMemory();
            if (keepBase || KeepLoaded) ScheduleUnload();
        }, null, TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        Stop();
        _unload?.Dispose();
        lock (_modelLock) { _factory?.Dispose(); _tiny?.Dispose(); }
    }
}
