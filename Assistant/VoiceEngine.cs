using System.Globalization;
using System.Speech.Recognition;
using System.Speech.Synthesis;

namespace Visor.Assistant;

/// <summary>
/// Offline Windows speech (SAPI): one recognizer for both the optional wake word and the actual
/// request, plus a synthesizer that speaks queued sentences. Every event is raised on the UI thread.
/// Nothing is created until first use, so an unused assistant costs no memory or CPU.
/// </summary>
internal sealed class VoiceEngine : IDisposable
{
    public event Action<float>? Level;        // mic level 0..1 while listening
    public event Action<string>? Partial;     // live hypothesis
    public event Action<string?>? Final;      // final text, or null when nothing was understood
    /// <summary>"Jarvis" was heard; the argument is anything said right after it ("open the browser"), or null.</summary>
    public event Action<string?>? WakeWord;
    public event Action? Viseme;              // mouth-shape tick while speaking (drives the visuals)
    public event Action? SpeechFinished;      // the speech queue ran dry after FinishSpeaking()

    private readonly SynchronizationContext _ui;
    private SpeechRecognitionEngine? _rec;
    private Grammar? _wakeG, _dictG, _cmdG;
    private SpeechSynthesizer? _tts;
    private WhisperRecognizer? _whisper;
    private WakeListener? _wakeListener;
    private PiperSpeaker? _piper;
    private XttsSpeaker? _xtts;
    private PiperSpeaker? _fallback; // speaks while the cloned voice is still loading
    private string _voiceSetting = "";
    /// <summary>Voice loudness 0..1 (config VoiceVolume). Piper and cloned voices pick up changes mid-sentence.</summary>
    public static volatile float Volume = 1f;
    private float _speed = 1f;

    private enum Mode { Off, Wake, Request }
    private Mode _mode = Mode.Off, _next = Mode.Off;
    private bool _running, _wakeEnabled;
    private int _queued;
    private bool _noMoreSpeech;

    public VoiceEngine() => _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

    private void Post(Action a) => _ui.Post(_ => a(), null);

    /// <summary>VISOR_SILENT=1: never speak (for automated tests).</summary>
    private static readonly bool Silent = Environment.GetEnvironmentVariable("VISOR_SILENT") == "1";

    public static bool RecognizerAvailable =>
        SpeechRecognitionEngine.InstalledRecognizers().Any(r => r.Culture.Name == "en-US");

    /// <summary>Requests are understood by Whisper when its model is present, otherwise by Windows SAPI.</summary>
    public static bool CanListen => WhisperRecognizer.Available || RecognizerAvailable;

    private WhisperRecognizer Whisper()
    {
        if (_whisper != null) return _whisper;
        var w = new WhisperRecognizer();
        w.Level += l => Post(() => Level?.Invoke(l));
        w.SpeechEnded += () => Post(() => Partial?.Invoke("…"));
        w.Final += text => Post(() =>
        {
            Final?.Invoke(text);
            if (_wakeEnabled && !WhisperRecognizer.Available) SwitchTo(Mode.Wake); // resume SAPI wake listening
        });
        return _whisper = w;
    }

    // ---------- Recognition ----------

    private SpeechRecognitionEngine Rec()
    {
        if (_rec != null) return _rec;
        var info = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.Name == "en-US")
                   ?? throw new InvalidOperationException("No English speech recognizer is installed in Windows.");
        var rec = new SpeechRecognitionEngine(info);
        rec.SetInputToDefaultAudioDevice();

        _wakeG = new Grammar(new GrammarBuilder(new Choices(Persona.Key, "hey " + Persona.Key, "okay " + Persona.Key))) { Name = "wake" };
        _dictG = new DictationGrammar { Name = "dictation" };
        var cmd = new GrammarBuilder { Culture = new CultureInfo("en-US") };
        cmd.Append(new Choices(LocalCommands.Phrases));
        _cmdG = new Grammar(cmd) { Name = "commands", Priority = 1 };
        rec.LoadGrammar(_wakeG);
        rec.LoadGrammar(_dictG);
        rec.LoadGrammar(_cmdG);

        rec.InitialSilenceTimeout = TimeSpan.FromSeconds(6);
        rec.EndSilenceTimeout = TimeSpan.FromSeconds(0.8);
        rec.EndSilenceTimeoutAmbiguous = TimeSpan.FromSeconds(1.0);

        rec.AudioLevelUpdated += (_, e) => { if (_mode == Mode.Request) Post(() => Level?.Invoke(e.AudioLevel / 100f)); };
        rec.SpeechHypothesized += (_, e) =>
        {
            if (_mode == Mode.Request && e.Result.Grammar != _wakeG) Post(() => Partial?.Invoke(e.Result.Text));
        };
        rec.SpeechRecognized += (_, e) =>
        {
            if (_mode == Mode.Wake && e.Result.Grammar == _wakeG && e.Result.Confidence >= 0.72f)
                Post(() => WakeWord?.Invoke(null));
            else if (_mode == Mode.Request)
            {
                string text = e.Result.Confidence >= 0.25f ? e.Result.Text : "";
                Post(() => Final?.Invoke(string.IsNullOrWhiteSpace(text) ? null : text));
            }
        };
        rec.RecognizeCompleted += (_, e) => Post(() =>
        {
            _running = false;
            if (_mode == Mode.Request && e.Result == null && e.Error == null && !e.Cancelled)
                Final?.Invoke(null); // silence or babble: nothing understood
            Apply(_next);
        });
        _rec = rec;
        return rec;
    }

    /// <summary>Starts listening for one request (the wake listener pauses meanwhile).</summary>
    public void ListenOnce()
    {
        if (WhisperRecognizer.Available)
        {
            SwitchTo(Mode.Off); // pause the SAPI wake listener while Whisper records
            Whisper().Start();
            return;
        }
        SwitchTo(Mode.Request);
    }

    /// <summary>Stops the current request; goes back to waiting for the wake word if that's on.</summary>
    public void StopListening()
    {
        _whisper?.Stop();
        SwitchTo(_wakeEnabled && !WhisperRecognizer.Available ? Mode.Wake : Mode.Off);
    }

    public void SetWakeWord(bool on)
    {
        _wakeEnabled = on;
        if (WhisperRecognizer.Available)
        {
            // Whisper-based wake word: far more reliable than SAPI, and only runs on short phrases.
            if (on)
            {
                _wakeListener ??= CreateWakeListener();
                _wakeListener.Start();
            }
            else _wakeListener?.Stop();
            return;
        }
        if (_mode != Mode.Request) SwitchTo(on ? Mode.Wake : Mode.Off);
    }

    private WakeListener CreateWakeListener()
    {
        var l = new WakeListener(Whisper());
        l.Woke += rest => Post(() => WakeWord?.Invoke(rest));
        return l;
    }

    /// <summary>While Jarvis is on screen (listening, thinking, speaking) the wake listener ignores the mic.</summary>
    public void SetBusy(bool busy) => _wakeListener?.Pause(busy);

    private void SwitchTo(Mode m)
    {
        _next = m;
        if (_running) { _rec?.RecognizeAsyncCancel(); return; } // RecognizeCompleted applies _next
        Apply(m);
    }

    private void Apply(Mode m)
    {
        _mode = m;
        if (m == Mode.Off || _running) return;
        var rec = Rec();
        _wakeG!.Enabled = m == Mode.Wake;
        _dictG!.Enabled = _cmdG!.Enabled = m == Mode.Request;
        _running = true;
        rec.RecognizeAsync(m == Mode.Wake ? RecognizeMode.Multiple : RecognizeMode.Single);
        // A request falls back to the wake listener (if on) once it completes.
        if (m == Mode.Request) _next = _wakeEnabled ? Mode.Wake : Mode.Off;
    }

    // ---------- Speech ----------

    private SpeechSynthesizer Tts()
    {
        if (_tts != null) return _tts;
        var tts = new SpeechSynthesizer();
        ApplySapiVoice(tts);
        tts.SetOutputToDefaultAudioDevice();
        tts.VisemeReached += (_, _) => Post(() => Viseme?.Invoke());
        tts.SpeakCompleted += (_, _) => Post(() =>
        {
            _queued = Math.Max(0, _queued - 1);
            if (_queued == 0 && _noMoreSpeech) SpeechFinished?.Invoke();
        });
        _tts = tts;
        return tts;
    }

    /// <summary>Installed Windows (SAPI) voices.</summary>
    public static List<string> WindowsVoices()
    {
        using var tts = new SpeechSynthesizer();
        return tts.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
    }

    /// <summary>The voice actually used for a setting: empty means the best available (Piper "Alan", else David).</summary>
    public static string Resolve(string setting)
    {
        if (setting.StartsWith("piper:") && PiperSpeaker.EngineInstalled && PiperSpeaker.InstalledVoices().Contains(setting[6..])) return setting;
        if (setting.StartsWith("xtts:") && XttsSpeaker.Installed && XttsSpeaker.Voices().Contains(setting[5..])) return setting;
        if (setting.StartsWith("sapi:")) return setting;
        if (PiperSpeaker.EngineInstalled)
        {
            var piper = PiperSpeaker.InstalledVoices();
            if (piper.Count > 0) return "piper:" + (piper.Contains("en_GB-alan-medium") ? "en_GB-alan-medium" : piper[0]);
        }
        var win = WindowsVoices();
        return "sapi:" + (win.FirstOrDefault(v => v.Contains("David")) ?? win.FirstOrDefault() ?? "");
    }

    public void SetVolume(float volume)
    {
        Volume = Math.Clamp(volume, 0f, 1f);
        if (_tts != null) _tts.Volume = (int)Math.Round(Volume * 100); // Windows voices: from the next sentence
    }

    /// <summary>Switches voice and speed (takes effect from the next sentence).</summary>
    public void ConfigureVoice(string setting, float speed)
    {
        StopSpeaking();
        _voiceSetting = Resolve(setting);
        _speed = Math.Clamp(speed, 0.5f, 2f);
        _piper?.Dispose();
        _piper = null;
        _xtts?.Dispose();
        _xtts = null;
        if (_tts != null) ApplySapiVoice(_tts);
        if (UseXtts) XttsSpeaker.EnsureServer(); // load the clone model in the background
    }

    private bool UsePiper => _voiceSetting.StartsWith("piper:");
    private bool UseXtts => _voiceSetting.StartsWith("xtts:");

    private XttsSpeaker Xtts()
    {
        if (_xtts != null) return _xtts;
        var x = new XttsSpeaker(_voiceSetting[5..], _speed);
        x.SentenceDone += SentenceDone2;
        x.Level += l => Post(() => Level?.Invoke(l));
        return _xtts = x;
    }

    /// <summary>The best Piper voice, used for sentences spoken before the cloned voice is ready.</summary>
    private PiperSpeaker? Fallback()
    {
        if (_fallback != null) return _fallback;
        var piper = Resolve("");
        if (!piper.StartsWith("piper:")) return null;
        var p = new PiperSpeaker(piper[6..], _speed);
        p.SentenceDone += SentenceDone2;
        p.Level += l => Post(() => Level?.Invoke(l));
        return _fallback = p;
    }

    private void SentenceDone2() => Post(() =>
    {
        _queued = Math.Max(0, _queued - 1);
        if (_queued == 0 && _noMoreSpeech) SpeechFinished?.Invoke();
    });

    private void ApplySapiVoice(SpeechSynthesizer tts)
    {
        string name = _voiceSetting.StartsWith("sapi:") ? _voiceSetting[5..] : "";
        var voices = tts.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo).ToList();
        var pick = voices.FirstOrDefault(v => v.Name == name) ?? voices.FirstOrDefault(v => v.Name.Contains("David")) ??
                   voices.FirstOrDefault(v => v.Culture.Name.StartsWith("en"));
        if (pick != null) tts.SelectVoice(pick.Name);
        tts.Rate = Math.Clamp((int)Math.Round((_speed - 1f) * 10), -10, 10);
        tts.Volume = (int)Math.Round(Volume * 100);
    }

    private PiperSpeaker Piper()
    {
        if (_piper != null) return _piper;
        var p = new PiperSpeaker(_voiceSetting[6..], _speed);
        p.SentenceDone += () => Post(() =>
        {
            _queued = Math.Max(0, _queued - 1);
            if (_queued == 0 && _noMoreSpeech) SpeechFinished?.Invoke();
        });
        p.Level += l => Post(() => Level?.Invoke(l));
        return _piper = p;
    }

    /// <summary>Queues one sentence. Call <see cref="FinishSpeaking"/> after the last one.</summary>
    public void Say(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence) || Silent) return;
        _noMoreSpeech = false;
        _queued++;
        if (UseXtts)
        {
            if (XttsSpeaker.Ready) { Xtts().Speak(sentence); return; }
            XttsSpeaker.EnsureServer();
            if (Fallback() is { } fb) { fb.Speak(sentence); return; }
            Tts().SpeakAsync(sentence);
            return;
        }
        if (UsePiper) Piper().Speak(sentence);
        else Tts().SpeakAsync(sentence);
    }

    public void FinishSpeaking()
    {
        _noMoreSpeech = true;
        if (_queued == 0) SpeechFinished?.Invoke();
    }

    public void StopSpeaking()
    {
        _noMoreSpeech = false;
        _queued = 0;
        _tts?.SpeakAsyncCancelAll();
        _piper?.Cancel();
        _xtts?.Cancel();
        _fallback?.Cancel();
    }

    public void Dispose()
    {
        try { _rec?.RecognizeAsyncCancel(); } catch { }
        _rec?.Dispose();
        _tts?.Dispose();
        _piper?.Dispose();
        _xtts?.Dispose();
        _fallback?.Dispose();
        _wakeListener?.Dispose();
        _whisper?.Dispose();
    }
}
