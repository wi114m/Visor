using System.Security.Cryptography;
using System.Text;
using Visor.Assistant.OpenJarvis;

namespace Visor.Assistant;

internal enum JarvisState { Idle, Listening, Thinking, Speaking }

/// <summary>
/// The assistant's conversation flow: listen -> local command or Claude -> speak, sentence by sentence
/// as the answer streams in. Owns no UI; the notch reads its state and draws it.
/// </summary>
internal sealed class Jarvis : IDisposable
{
    private readonly AppConfig _config;
    private readonly Action _saveConfig;
    private readonly VoiceEngine _voice = new();
    private readonly ClaudeBrain _brain = new();
    private readonly LocalBrain _local = new();
    private readonly JarvisHost _ojHost;
    private readonly JarvisClient _openJarvis;
    private bool UseOpenJarvis => string.Equals(_config.JarvisBrain, "openjarvis", StringComparison.OrdinalIgnoreCase);
    /// <summary>The built-in model (also for the old "ollama" setting, which it replaces).</summary>
    private bool UseLocal => !UseOpenJarvis && !string.Equals(_config.JarvisBrain, "claude", StringComparison.OrdinalIgnoreCase);
    /// <summary>Visor's tool server for the OpenJarvis agent (set by the tray app).</summary>
    public VisorMcpServer? Tools { get; set; }
    /// <summary>The OpenJarvis backend process (for autostart and the settings dialog).</summary>
    public JarvisHost OpenJarvisHost => _ojHost;
    private readonly System.Windows.Forms.Timer _linger = new() { Interval = 2600 };
    private CancellationTokenSource? _cts;
    private readonly StringBuilder _pendingSpeech = new();
    /// <summary>The last answer came from the brain (a chat turn), so the conversation can go on.</summary>
    private bool _chatTurn;
    /// <summary>Listening for a reply after an answer: silence ends the conversation quietly.</summary>
    private bool _followUp;
    private readonly System.Windows.Forms.Timer _followUpDelay = new() { Interval = 350 };

    /// <summary>"bye", "that's all", "never mind"... said on its own ends the conversation.</summary>
    private static readonly System.Text.RegularExpressions.Regex Goodbye = new(
        @"^\s*(ok(ay)?,?\s*)?(bye|goodbye|bye bye|good night|see you( later)?|talk (to you )?later|that'?s (all|it)( for now)?|that is all|" +
        @"never ?mind|nothing|no,? (thanks|thank you)|no that'?s (all|it)|thanks,? that'?s (all|it)|stop listening|go to sleep|we'?re done)" +
        @"[\s,.!]*(thanks|thank you)?[\s,.!]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly string[] Farewells = { "Talk to you later.", "Okay, I'm here if you need me.", "Bye for now.", "Sure. Call me anytime." };

    public JarvisState State { get; private set; }
    /// <summary>Listening for a reply in conversation mode (no name needed).</summary>
    public bool AwaitingReply => _followUp;
    public string Heard { get; private set; } = "";
    public string Reply { get; private set; } = "";
    /// <summary>Raw loudness 0..1 (mic while listening, voice while speaking). The UI smooths and decays it.</summary>
    public float RawLevel { get; set; }
    /// <summary>The panel stays up a moment after the answer so it can be read.</summary>
    public bool Visible => State != JarvisState.Idle || _linger.Enabled;

    public event Action? Changed;

    public Jarvis(AppConfig config, Action saveConfig)
    {
        _config = config;
        _saveConfig = saveConfig;
        // Visor's tool server opens its port only when the backend is actually started.
        _ojHost = new JarvisHost(() => _config.OpenJarvis, () => Tools is { } t && t.Start(_config.OpenJarvis.ToolsPort) ? t : null);
        _openJarvis = new JarvisClient(_ojHost, () => _config.OpenJarvis);
        _linger.Tick += (_, _) => { _linger.Stop(); Changed?.Invoke(); };
        _followUpDelay.Tick += (_, _) => { _followUpDelay.Stop(); ListenForReply(); };

        _voice.Level += l => RawLevel = Math.Max(RawLevel * 0.6f, l);
        _voice.Partial += t => { Heard = t; Changed?.Invoke(); };
        _voice.Final += OnHeard;
        _voice.WakeWord += rest =>
        {
            if (State != JarvisState.Idle) return;
            if (rest != null) AskText(rest); // "Jarvis, open the browser" in one breath
            else Start();
        };
        Changed += () => _voice.SetBusy(Visible);
        _voice.Viseme += () => RawLevel = 0.45f + Random.Shared.NextSingle() * 0.45f;
        _voice.SpeechFinished += Finish;

        Persona.Name = _config.AssistantName;
        WhisperRecognizer.Preferred = _config.WhisperModel;
        ApplyRecordingOption();
        _voice.SetVolume(_config.VoiceVolume);
        _voice.ConfigureVoice(_config.AssistantVoice, _config.VoiceSpeed);
        if (_config.JarvisWakeWord) TrySetWakeWord(true);
        CommandsChanged();
        // Index apps, folders and files a little after startup, so it doesn't compete with logon.
        var later = new System.Windows.Forms.Timer { Interval = 20_000 };
        later.Tick += (_, _) => { later.Dispose(); TargetIndex.EnsureFresh(); };
        later.Start();
    }

    // ---------- Public controls ----------

    public void Toggle()
    {
        if (State == JarvisState.Idle) Start(); else Cancel();
    }

    public void Start()
    {
        if (!VoiceEngine.CanListen)
        {
            Show(JarvisState.Idle, "", "No speech recognizer is available. Add the Whisper model or English speech in Windows Settings.");
            return;
        }
        _linger.Stop();
        _voice.StopSpeaking();
        Heard = "";
        Reply = "";
        Set(JarvisState.Listening);
        WarmUpBrain(); // load the model while you talk
        try { _voice.ListenOnce(); }
        catch (Exception ex) { Show(JarvisState.Idle, "", "I can't hear you: " + ex.Message); }
    }

    public void Cancel()
    {
        _followUp = false;
        _followUpDelay.Stop();
        _cts?.Cancel();
        _voice.StopSpeaking();
        _voice.StopListening();
        _linger.Stop();
        Set(JarvisState.Idle);
    }

    /// <summary>Runs the normal flow on typed text instead of speech (VISOR_JARVIS_ASK, for testing).</summary>
    public void AskText(string text)
    {
        _followUpDelay.Stop();
        if (_followUp) { _followUp = false; _voice.StopListening(); }
        _linger.Stop();
        Heard = "";
        Reply = "";
        Set(JarvisState.Listening);
        WarmUpBrain();
        OnHeard(text);
    }

    private void WarmUpBrain()
    {
        if (UseOpenJarvis) _openJarvis.WarmUp();
        else if (UseLocal) { _local.Model = _config.LocalModel; _local.WarmUp(); }
    }

    /// <summary>VISOR_JARVIS_DEMO=1: a silent "speaking" scene for screenshots and visual checks.</summary>
    public void Demo()
    {
        Heard = "What's the tallest mountain in the solar system?";
        Reply = "That would be Olympus Mons on Mars. It's about twenty-two kilometers high, nearly three times the height of Everest.";
        Set(JarvisState.Speaking);
        var t = new System.Windows.Forms.Timer { Interval = 90 };
        t.Tick += (_, _) => RawLevel = 0.35f + Random.Shared.NextSingle() * 0.6f;
        t.Start();
    }

    public bool TrySetWakeWord(bool on)
    {
        try
        {
            _voice.SetWakeWord(on && VoiceEngine.RecognizerAvailable);
            return true;
        }
        catch { return false; }
    }

    // ---------- Flow ----------

    private async void OnHeard(string? text)
    {
        try { await HandleHeardAsync(text); }
        catch (Exception ex)
        {
            LogError(ex);
            if (State != JarvisState.Idle) SpeakNow("Sorry, something went wrong there.");
        }
    }

    private async Task HandleHeardAsync(string? text)
    {
        if (State != JarvisState.Listening) return;
        bool followUp = _followUp;
        _followUp = false;
        _chatTurn = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (followUp) { Set(JarvisState.Idle); _linger.Start(); return; } // no reply: the conversation is over
            Show(JarvisState.Idle, Heard, "Sorry, I didn't catch that.");
            return;
        }

        Heard = text;
        // The user's own commands come first.
        if (CustomCommands.Match(text, _config.JarvisCommands) is { } command)
        {
            RunCommand(command);
            return;
        }
        if (Goodbye.IsMatch(text))
        {
            _local.Forget();
            SpeakNow(Farewells[Random.Shared.Next(Farewells.Length)]);
            return;
        }
        if (LocalCommands.TryHandle(text, out var local))
        {
            Reply = local;
            Set(JarvisState.Speaking);
            _voice.Say(local);
            _voice.FinishSpeaking();
            return;
        }

        Set(JarvisState.Thinking);
        _cts?.Cancel();
        // The agent may have to start its backend and run a tool loop first.
        _cts = new CancellationTokenSource(TimeSpan.FromSeconds(UseOpenJarvis ? 110 : 45));
        var ct = _cts.Token;
        _pendingSpeech.Clear();
        try
        {
            Action<string> onDelta = delta =>
            {
                if (ct.IsCancellationRequested) return;
                // Stream events can arrive off the UI thread; hop back before touching state.
                RunOnUi(() => OnDelta(delta));
            };
            if (UseOpenJarvis)
            {
                await _openJarvis.AskAsync(text, onDelta, ct);
            }
            else if (UseLocal)
            {
                _local.Model = _config.LocalModel;
                await _local.AskAsync(text, onDelta, ct);
            }
            else
            {
                await _brain.AskAsync(text, LoadKey(_config), onDelta, ct);
            }
            if (ct.IsCancellationRequested) return;
            _chatTurn = true;
            SpeakPending(flushAll: true);
            _voice.FinishSpeaking();
        }
        catch (OperationCanceledException) { }
        catch (ClaudeBrain.NeedsKeyException ex) { SpeakNow(ex.Message); }
        catch (LocalBrain.UnavailableException ex) { SpeakNow(ex.Message); }
        catch (JarvisClient.UnavailableException ex) { SpeakNow(ex.Message); }
        catch (Exception ex)
        {
            LogError(ex);
            if (!ct.IsCancellationRequested)
                SpeakNow(UseOpenJarvis ? "OpenJarvis didn't answer. Check its model server in OpenJarvis settings."
                       : UseLocal ? "The built-in model couldn't answer that."
                       : "I couldn't reach Claude just now. Check the internet connection.");
        }
    }

    private void OnDelta(string delta)
    {
        if (State is not (JarvisState.Thinking or JarvisState.Speaking)) return;
        Reply += delta;
        _pendingSpeech.Append(delta);
        if (State == JarvisState.Thinking) Set(JarvisState.Speaking); else Changed?.Invoke();
        SpeakPending(flushAll: false);
    }

    /// <summary>Speaks every complete sentence collected so far (or everything, at the end).</summary>
    private void SpeakPending(bool flushAll)
    {
        string buf = _pendingSpeech.ToString();
        int cut = -1;
        for (int i = 0; i < buf.Length - 1; i++)
            if (buf[i] is '.' or '!' or '?' or ';' or '\n' && char.IsWhiteSpace(buf[i + 1])) cut = i + 1;
        if (flushAll) cut = buf.Length;
        if (cut <= 0) return;
        _voice.Say(buf[..cut].Trim());
        _pendingSpeech.Remove(0, cut);
    }

    /// <summary>Runs a user command: says its reply, then performs the steps in the background.</summary>
    private void RunCommand(VoiceCommand command)
    {
        Reply = command.Reply ?? "On it.";
        Set(JarvisState.Speaking);
        _voice.Say(Reply);
        _voice.FinishSpeaking();
        _ = CustomCommands.RunAsync(command, say => RunOnUi(() => _voice.Say(say)));
    }

    /// <summary>"Test" in the commands editor: shows and runs the command as if it had been spoken.</summary>
    public void TestCommand(VoiceCommand command)
    {
        _linger.Stop();
        _voice.StopSpeaking();
        Heard = command.Phrases.FirstOrDefault() ?? command.Name;
        RunCommand(command);
    }

    /// <summary>Commands were edited: refresh the words the recognizer listens for.</summary>
    /// <summary>Name or voice changed in settings.</summary>
    public void ApplyPersona()
    {
        // The agent's system prompt carries the name; restart the backend on the next question.
        if (Persona.Name != _config.AssistantName) _ojHost.Stop();
        Persona.Name = _config.AssistantName;
        _voice.ConfigureVoice(_config.AssistantVoice, _config.VoiceSpeed);
        Changed?.Invoke();
    }

    /// <summary>Voice loudness 0..1, applied right away (saved by the caller).</summary>
    public void SetVolume(float volume)
    {
        _config.VoiceVolume = Math.Clamp(volume, 0f, 1f);
        _voice.SetVolume(_config.VoiceVolume);
    }

    /// <summary>Speak a short line with the saved voice, e.g. after the volume or speed changed.</summary>
    public void SayTest(string text) => PreviewVoice(_config.AssistantVoice, _config.VoiceSpeed, text);

    /// <summary>"Test" in the voice settings: speak a line with a voice that isn't saved yet.</summary>
    public void PreviewVoice(string voice, float speed, string text)
    {
        _voice.ConfigureVoice(voice, speed);
        _voice.Say(text);
        _voice.FinishSpeaking();
    }

    public static string RecordingsDir => Path.Combine(AppConfig.Dir, "recordings");
    public void ApplyRecordingOption() => WhisperRecognizer.SaveRecordingsTo = _config.SaveRecordings ? RecordingsDir : null;

    public void CommandsChanged() => WhisperRecognizer.ExtraVocabulary = CustomCommands.Vocabulary(_config.JarvisCommands);

    private void SpeakNow(string text)
    {
        Reply = text;
        Set(JarvisState.Speaking);
        _voice.Say(text);
        _voice.FinishSpeaking();
    }

    private DateTime _stateSince = DateTime.Now;

    /// <summary>
    /// Called once a second. If a step hangs (a frozen mic, a model that never answers), close the
    /// assistant instead of leaving the island and the edge glow on screen.
    /// </summary>
    public void Watchdog()
    {
        var limit = State switch
        {
            JarvisState.Listening => TimeSpan.FromSeconds(30),
            JarvisState.Thinking => TimeSpan.FromSeconds(120), // a cold local model can take a minute to load
            JarvisState.Speaking => TimeSpan.FromSeconds(120),
            _ => TimeSpan.MaxValue,
        };
        if (DateTime.Now - _stateSince > limit) Cancel();
    }

    private static void LogError(Exception ex)
    {
        try { File.AppendAllText(Path.Combine(AppConfig.Dir, "error.log"), $"[{DateTime.Now:u}] {ex}\r\n\r\n"); } catch { }
    }

    private void Finish()
    {
        if (State != JarvisState.Speaking) return;
        if (_chatTurn && _config.JarvisConversation && VoiceEngine.CanListen)
        {
            // Keep the conversation going: listen for a reply once the voice has died away.
            _chatTurn = false;
            _followUpDelay.Start();
            return;
        }
        Set(JarvisState.Idle);
        _linger.Start(); // keep the answer readable for a moment
        Changed?.Invoke();
    }

    /// <summary>Listens for the user's reply after an answer; the answer stays on screen meanwhile.</summary>
    private void ListenForReply()
    {
        if (State != JarvisState.Speaking) return; // cancelled meanwhile
        _followUp = true;
        Heard = "";
        Set(JarvisState.Listening);
        try { _voice.ListenOnce(); }
        catch { _followUp = false; Set(JarvisState.Idle); _linger.Start(); }
    }

    private void Show(JarvisState state, string heard, string reply)
    {
        Heard = heard;
        Reply = reply;
        if (state != State) _stateSince = DateTime.Now;
        State = state;
        _linger.Stop();
        _linger.Start();
        Changed?.Invoke();
    }

    private void Set(JarvisState s)
    {
        if (s != State) _stateSince = DateTime.Now;
        State = s;
        Changed?.Invoke();
    }

    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private void RunOnUi(Action a)
    {
        if (_ui == null || SynchronizationContext.Current == _ui) a();
        else _ui.Post(_ => a(), null);
    }

    // ---------- API key (Windows DPAPI: readable only by this Windows user) ----------

    public static string? LoadKey(AppConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.ClaudeKeyProtected)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(cfg.ClaudeKeyProtected), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return null; }
    }

    public void SaveKey(string? key)
    {
        _config.ClaudeKeyProtected = string.IsNullOrWhiteSpace(key)
            ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
        _saveConfig();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _linger.Dispose();
        _followUpDelay.Dispose();
        _voice.Dispose();
        _openJarvis.Dispose();
        _local.Dispose();
        _ojHost.Dispose();
    }
}
