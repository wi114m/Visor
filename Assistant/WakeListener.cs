using System.Text.RegularExpressions;
using NAudio.Wave;

namespace Visor.Assistant;

/// <summary>
/// Always-on "Jarvis" detector. The microphone stays open, but Whisper only runs on short phrases
/// that a cheap loudness check finds (0.35-8 s of speech followed by a pause), so a quiet room costs
/// almost nothing. A phrase that starts with "Jarvis" wakes the assistant; anything said after the
/// name in the same breath ("Jarvis, open the browser") is passed on as the request.
/// </summary>
internal sealed class WakeListener : IDisposable
{
    private const int Rate = WhisperRecognizer.Rate;
    // Laptop mic arrays deliver quiet speech (often 0.01-0.03 RMS); the room here idles at ~0.002.
    private const float MinThreshold = 0.006f;
    private static readonly TimeSpan PhraseEnd = TimeSpan.FromMilliseconds(550);
    private const double MinPhrase = 0.35, MaxPhrase = 8.0, PreRoll = 0.6; // keep the start of the name ("Fri-") that comes before the level rises

    /// <summary>Raised on a worker thread with what followed the name (null if just "Jarvis").</summary>
    public event Action<string?>? Woke;

    private readonly WhisperRecognizer _whisper;
    private WaveInEvent? _wave;
    private readonly List<float> _phrase = new();
    private readonly Queue<float[]> _preRoll = new();
    private int _preRollSamples;
    private float _noise = 0.005f;
    private bool _inPhrase, _tooLong;
    private DateTime _lastVoice;
    private volatile bool _paused;
    private int _busy;

    public WakeListener(WhisperRecognizer whisper) => _whisper = whisper;

    // VISOR_WAKELOG=1: write what the wake listener hears to %AppData%\Visor\wake.log.
    private static readonly bool LogOn = Environment.GetEnvironmentVariable("VISOR_WAKELOG") == "1";
    private DateTime _lastLevelLog;
    private float _peak;
    private static void Log(string s)
    {
        if (!LogOn) return;
        try { File.AppendAllText(Path.Combine(AppConfig.Dir, "wake.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {s}\r\n"); } catch { }
    }

    public bool Running => _wave != null;

    public void Start()
    {
        if (_wave != null) return;
        _whisper.KeepLoaded = true;
        if (Environment.GetEnvironmentVariable("VISOR_WAKE_WAV") is { Length: > 0 } wavs)
        {
            StartTestFeed(wavs);
            return;
        }
        _wave = new WaveInEvent { DeviceNumber = -1 /* the Windows default mic */, WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 50 };
        _wave.DataAvailable += OnData;
        _wave.StartRecording();
        Log($"started on the default mic ({WaveInEvent.DeviceCount} capture devices: {string.Join(", ", Enumerable.Range(0, WaveInEvent.DeviceCount).Select(i => WaveInEvent.GetCapabilities(i).ProductName))})");
    }

    public void Stop()
    {
        _whisper.KeepLoaded = false;
        var w = _wave;
        _wave = null;
        if (w == null) return;
        w.DataAvailable -= OnData;
        try { w.StopRecording(); } catch { }
        w.Dispose();
        ResetPhrase();
    }

    /// <summary>Ignore the mic while Jarvis itself is listening or talking.</summary>
    public void Pause(bool paused)
    {
        _paused = paused;
        if (paused) ResetPhrase();
    }

    private void ResetPhrase()
    {
        lock (_phrase) { _phrase.Clear(); _preRoll.Clear(); _preRollSamples = 0; }
        _inPhrase = _tooLong = false;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (_paused) return;
        var chunk = WhisperRecognizer.Pcm16ToFloat(e.Buffer, e.BytesRecorded, out float rms);
        Process(chunk, rms);
    }

    /// <summary>
    /// VISOR_WAKE_WAV=a.wav;b.wav: feed 16 kHz mono WAV files through the same pipeline in real time
    /// (with quiet gaps between them) instead of the mic. Used to test detection without speaking.
    /// </summary>
    private void StartTestFeed(string list)
    {
        Log("test feed: " + list);
        new Thread(() =>
        {
            var rnd = new Random(3);
            float[] Silence(int ms) { var s = new float[Rate * ms / 1000]; for (int i = 0; i < s.Length; i++) s[i] = (rnd.NextSingle() - 0.5f) * 0.004f; return s; }
            void Feed(float[] audio)
            {
                for (int i = 0; i < audio.Length; i += Rate / 20)
                {
                    int n = Math.Min(Rate / 20, audio.Length - i);
                    var chunk = new float[n];
                    double sum = 0;
                    for (int k = 0; k < n; k++) { chunk[k] = audio[i + k]; sum += chunk[k] * chunk[k]; }
                    if (!_paused) Process(chunk, (float)Math.Sqrt(sum / Math.Max(1, n)));
                    Thread.Sleep(50);
                }
            }
            Feed(Silence(1500));
            foreach (var path in list.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = File.ReadAllBytes(path);
                var audio = WhisperRecognizer.Pcm16ToFloat(bytes[44..], bytes.Length - 44, out _);
                Feed(audio);
                Feed(Silence(9000)); // time for Jarvis to answer and close
            }
            Log("test feed done");
        }) { IsBackground = true }.Start();
        _wave = new WaveInEvent(); // marks the listener as running; never started
    }

    private void Process(float[] chunk, float rms)
    {
        float threshold = Math.Max(MinThreshold, _noise * 3.0f);
        var now = DateTime.UtcNow;
        if (LogOn)
        {
            _peak = Math.Max(_peak, rms);
            if (now - _lastLevelLog > TimeSpan.FromSeconds(5))
            {
                Log($"level: peak {_peak:0.000}, noise {_noise:0.000}, threshold {threshold:0.000}");
                _peak = 0;
                _lastLevelLog = now;
            }
        }

        lock (_phrase)
        {
            if (!_inPhrase)
            {
                _noise = _noise * 0.95f + rms * 0.05f; // slowly follow the room's background level
                _preRoll.Enqueue(chunk);
                _preRollSamples += chunk.Length;
                while (_preRollSamples > Rate * PreRoll) _preRollSamples -= _preRoll.Dequeue().Length;
                if (rms <= threshold) return;

                _inPhrase = true;
                _tooLong = false;
                _phrase.Clear();
                foreach (var c in _preRoll) _phrase.AddRange(c);
                _lastVoice = now;
                return;
            }

            if (!_tooLong) _phrase.AddRange(chunk);
            if (_phrase.Count > Rate * MaxPhrase) { _tooLong = true; _phrase.Clear(); } // long talk isn't for us
            if (rms > threshold * 0.7f) _lastVoice = now;
            if (now - _lastVoice < PhraseEnd) return;

            // The phrase ended.
            _inPhrase = false;
            _preRoll.Clear();
            _preRollSamples = 0;
            if (_tooLong || _phrase.Count < Rate * MinPhrase) { _phrase.Clear(); return; }
            var audio = _phrase.ToArray();
            _phrase.Clear();
            if (Interlocked.Exchange(ref _busy, 1) == 1) return; // still checking the previous phrase
            _ = Task.Run(() => CheckAsync(audio));
        }
    }

    private async Task CheckAsync(float[] audio)
    {
        try
        {
            // A vocabulary, not example sentences: Whisper skips audio that repeats the end of its prompt
            // ("Hey Friday." in the prompt made it drop "Hey Friday" from the recording).
            string prompt = $"Assistant name: {Persona.Name}. Words: open, browser, downloads, time." +
                (WhisperRecognizer.ExtraVocabulary.Length > 0 ? " " + WhisperRecognizer.ExtraVocabulary + "." : "");
            // Every phrase is checked with the lighter wake model (base.en); only a phrase that starts with
            // the name and carries a command is read again with the request model (small.en), which understands commands better.
            string? text = await _whisper.TranscribeAsync(audio, prompt, CancellationToken.None, tiny: true);
            Log($"phrase {audio.Length / (double)Rate:0.0}s -> \"{text}\"");
            if (text == null || _paused) return;
            if (!TryParse(text, out string? rest)) return;
            if (rest != null && WhisperRecognizer.TinyAvailable)
            {
                string? full = await _whisper.TranscribeAsync(audio, prompt, CancellationToken.None);
                Log($"  re-read -> \"{full}\"");
                if (full != null && TryParse(full, out string? better)) rest = better;
                if (_paused) return;
            }
            // "Hugo. Hugo." (a repeated or echoed name) is just the wake word, not a command.
            for (int i = 0; i < 3 && rest != null && TryParse(rest, out string? again); i++) rest = again;
            Log($"WAKE, command: {rest ?? "(none)"}");
            Woke?.Invoke(rest);
        }
        catch { }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>True if the phrase starts with the name (allowing "hey"/"ok" and near-misses like "Jervis").</summary>
    public static bool TryParse(string text, out string? rest)
    {
        rest = null;
        string t = Regex.Replace(text.ToLowerInvariant(), @"[^\w\s']", " ");
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        int i = 0;
        while (i < 2 && i < words.Count && words[i] is "hey" or "hi" or "ok" or "okay" or "yo" or "so" or "uh" or "um" or "oh" or "and" or "a") i++;
        int nameWords = i < words.Count ? Persona.MatchAt(words, i) : 0;
        if (nameWords == 0) return false;
        var after = string.Join(' ', words.Skip(i + nameWords));
        rest = after.Length > 1 ? after : null;
        return true;
    }

    private static bool LooksLikeJarvis(string w)
    {
        if (w is "jarvis" or "jarvis's" or "jervis" or "jarvus" or "jarves" or "jarvas" or "jarvish" or "javis" or "jarvi"
            or "charvis" or "chervis" or "garvis" or "darvis" or "harvis" or "travis" or "jarviz" or "djarvis" or "dzharvis") return true;
        // Accents shift the first sound ("Charvis", "Darvis"); the "-arvis/-ervis" ending is what matters.
        if (w.Length is >= 5 and <= 8 && (w.EndsWith("arvis") || w.EndsWith("ervis") || w.EndsWith("arvas"))) return true;
        return w.Length is >= 5 and <= 8 && Distance(w, "jarvis") <= 2 && w.Contains('v');
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        for (int j = 1; j <= b.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    public void Dispose() => Stop();
}
