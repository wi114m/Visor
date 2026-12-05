using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using LLama.Transformers;

namespace Visor.Assistant;

/// <summary>
/// The built-in brain: a small language model (GGUF file, e.g. Qwen2.5 0.5B) run inside Visor by llama.cpp
/// through LLamaSharp. No Ollama, server or Python. Runs on the CPU only, so the GPU stays free.
/// The model is loaded when you start talking and freed again after three idle minutes, so it costs
/// nothing while unused. Answers stream token by token, so speaking starts after the first sentence.
/// </summary>
internal sealed class LocalBrain : IDisposable
{
    public sealed class UnavailableException(string message) : Exception(message);

    public const string DefaultModel = "qwen2.5-0.5b-instruct-q4_k_m.gguf";
    public static string ModelsDir => Path.Combine(AppConfig.Dir, "models");
    public static string PathFor(string file) => Path.IsPathRooted(file) ? file : Path.Combine(ModelsDir, file);
    public static bool Available(string file) => File.Exists(PathFor(file));

    private const string SystemPrompt =
        "You are Jarvis, a warm, witty voice companion who lives in Visor on the user's Windows PC. " +
        "You are in a spoken conversation, so talk like a good friend: natural, relaxed and brief, one to three short sentences. " +
        "Be curious about the user: react to what they say, remember what they told you earlier in this conversation, " +
        "and now and then ask one short follow-up question. Have opinions and a light sense of humour. " +
        "Never use lists, markdown, emoji or code, because everything you say is read aloud. " +
        "If you don't know something, say so honestly instead of guessing. " +
        "You can't operate the PC yourself; commands such as \"open ...\" are handled before they reach you.";

    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(3);
    /// <summary>VISOR_BRAINLOG=1: write timings and answers to %AppData%\Visor\logs\brain.log (for testing).</summary>
    private static readonly bool LogOn = Environment.GetEnvironmentVariable("VISOR_BRAINLOG") == "1";
    private static void Log(string s)
    {
        if (!LogOn) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(AppConfig.Dir, "logs"));
            File.AppendAllText(Path.Combine(AppConfig.Dir, "logs", "brain.log"), $"[{DateTime.Now:HH:mm:ss}] {s}\r\n");
        }
        catch { }
    }
    private static bool _logsMuted;

    private readonly object _loadLock = new();
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly List<(string Role, string Text)> _history = new();
    private DateTime _lastTurn = DateTime.MinValue;
    private LLamaWeights? _weights;
    private ModelParams? _params;
    private string? _loaded;
    private System.Threading.Timer? _unload;

    /// <summary>The model file in %AppData%\Visor\models (or a full path).</summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>Loads the model in the background while the user is still talking.</summary>
    public void WarmUp() => _ = Task.Run(() => { try { Load(); } catch { } });

    private LLamaWeights Load()
    {
        lock (_loadLock)
        {
            if (_weights != null && _loaded == Model) { ScheduleUnload(); return _weights; }
            Free();
            string path = PathFor(Model);
            if (!File.Exists(path))
                throw new UnavailableException("The built-in model isn't downloaded. Put " + Path.GetFileName(path) + " in " + ModelsDir + ".");
            if (!_logsMuted)
            {
                PreloadNatives();
                NativeLogConfig.llama_log_set((level, msg) => { if (level == LLamaLogLevel.Error) Log("llama: " + msg.TrimEnd()); }); // llama.cpp is chatty; keep errors only
                _logsMuted = true;
            }
            int threads = Math.Clamp(Environment.ProcessorCount / 3, 2, 4); // a few cores: fast enough, PC stays responsive
            _params = new ModelParams(path)
            {
                ContextSize = 2048,
                GpuLayerCount = 0,
                Threads = threads,
                BatchThreads = threads,
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _weights = LLamaWeights.LoadFromFile(_params);
            Log($"loaded {Path.GetFileName(path)} in {sw.ElapsedMilliseconds} ms, {threads} threads");
            _loaded = Model;
            ScheduleUnload();
            return _weights;
        }
    }

    /// <summary>
    /// Loads llama.cpp from the runtimes folder that suits this CPU, dependencies first. LLamaSharp loads
    /// llama.dll by its full path, and Windows then can't find the ggml*.dll next to it ("native library cannot
    /// be correctly loaded"); once they are loaded, the names resolve to the copies already in memory.
    /// </summary>
    private static void PreloadNatives()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        var variants = new List<string>();
        if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported) variants.Add("avx512");
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) variants.Add("avx2");
        if (System.Runtime.Intrinsics.X86.Avx.IsSupported) variants.Add("avx");
        variants.Add("noavx");
        foreach (var v in variants)
        {
            string dir = Path.Combine(root, v);
            if (!File.Exists(Path.Combine(dir, "llama.dll"))) continue;
            try
            {
                foreach (var lib in new[] { "ggml-base.dll", "ggml-cpu.dll", "ggml.dll", "llama.dll" })
                    System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(dir, lib));
                Log("llama.cpp natives: " + v);
                return;
            }
            catch (Exception e) { Log($"llama.cpp natives {v} failed: {e.Message}"); }
        }
    }

    public async Task<string> AskAsync(string question, Action<string> onText, CancellationToken ct)
    {
        await _busy.WaitAsync(ct);
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var weights = await Task.Run(Load, ct);
            long loadMs = clock.ElapsedMilliseconds, firstMs = -1;
            int pieces = 0;
            if (DateTime.Now - _lastTurn > TimeSpan.FromMinutes(10)) _history.Clear();

            var template = new LLamaTemplate(weights) { AddAssistant = true };
            template.Add("system", Persona.Apply(SystemPrompt));
            foreach (var (role, text) in _history) template.Add(role, text);
            template.Add("user", question);
            string prompt = PromptTemplateTransformer.ToModelPrompt(template);

            var executor = new StatelessExecutor(weights, _params!);
            var inference = new InferenceParams
            {
                MaxTokens = 160,
                AntiPrompts = new[] { "<|im_end|>", "<|eot_id|>", "<|end|>", "\nUser:", "\nuser\n" },
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0.5f, TopP = 0.9f, RepeatPenalty = 1.1f },
            };

            var answer = new System.Text.StringBuilder();
            string held = ""; // the tail that might still turn into a stop marker
            bool stopped = false;
            await foreach (var piece in executor.InferAsync(prompt, inference, ct))
            {
                if (firstMs < 0) firstMs = clock.ElapsedMilliseconds;
                pieces++;
                string h = held + piece;
                int cut = StopAt(h);
                if (cut >= 0) { Emit(h[..cut]); held = ""; stopped = true; break; }
                int keep = MarkerPrefix(h);
                Emit(h[..^keep]);
                held = h[^keep..];
            }
            if (!stopped) Emit(held);

            void Emit(string text)
            {
                if (text.Length == 0) return;
                answer.Append(text);
                onText(text);
            }

            string reply = answer.ToString().Trim();
            double genSec = Math.Max(0.001, (clock.ElapsedMilliseconds - firstMs) / 1000.0);
            Log($"Q: {question}\r\n    A: {reply}\r\n    ready {loadMs} ms, first word {firstMs} ms, total {clock.ElapsedMilliseconds} ms, {pieces / genSec:0} tokens/s");
            if (reply.Length == 0) throw new UnavailableException("The built-in model didn't come up with an answer.");
            _history.Add(("user", question));
            _history.Add(("assistant", reply));
            while (_history.Count > 16) _history.RemoveAt(0); // the last 8 exchanges
            _lastTurn = DateTime.Now;
            return reply;
        }
        finally
        {
            ScheduleUnload();
            _busy.Release();
        }
    }

    /// <summary>"Bye": the next conversation starts fresh.</summary>
    public void Forget() => _history.Clear();

    // Chat-format markers a small model sometimes writes out as text instead of stopping.
    private static readonly string[] Markers = { "<|im_end|>", "<|eot_id|>", "<|end|>", "<|endoftext|>", "<|im_start|>", "\nUser:", "\nuser\n" };

    /// <summary>Index where a stop marker begins, or -1.</summary>
    private static int StopAt(string s)
    {
        int best = -1;
        foreach (var m in Markers)
        {
            int i = s.IndexOf(m, StringComparison.Ordinal);
            if (i >= 0 && (best < 0 || i < best)) best = i;
        }
        return best;
    }

    /// <summary>How many characters at the end of <paramref name="s"/> could be the beginning of a marker.</summary>
    private static int MarkerPrefix(string s)
    {
        int keep = 0;
        foreach (var m in Markers)
            for (int k = Math.Min(m.Length - 1, s.Length); k > keep; k--)
                if (s.EndsWith(m[..k], StringComparison.Ordinal)) { keep = k; break; }
        return keep;
    }

    private void ScheduleUnload()
    {
        _unload?.Dispose();
        _unload = new System.Threading.Timer(_ =>
        {
            if (!_busy.Wait(0)) { ScheduleUnload(); return; }
            try { lock (_loadLock) Free(); }
            finally { _busy.Release(); }
            Native.TrimMemory();
        }, null, IdleUnload, Timeout.InfiniteTimeSpan);
    }

    private void Free()
    {
        _weights?.Dispose();
        _weights = null;
        _loaded = null;
    }

    public void Dispose()
    {
        _unload?.Dispose();
        lock (_loadLock) Free();
    }
}
