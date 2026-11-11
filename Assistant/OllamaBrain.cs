using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace Visor.Assistant;

/// <summary>
/// Free, offline answers from a local model served by Ollama (http://127.0.0.1:11434).
/// Streams tokens so Jarvis can start speaking on the first sentence.
/// </summary>
internal sealed class OllamaBrain
{
    public const string DefaultModel = "llama3.2:3b";
    private static readonly Uri Base = new("http://127.0.0.1:11434/");

    public const string SystemPrompt = """
        You are Jarvis, a smart voice assistant for Windows. Answer concisely and naturally.
        You can perform actions on the computer. If the user asks you to open, launch, or do something (even with an indirect phrase or hint), make sure to include a command tag at the very beginning of your response in the format [CMD:action|parameter], followed by a short comment to be spoken aloud.

        Available commands:
        - [CMD:open_folder|downloads] — Downloads folder
        - [CMD:open_folder|documents] — Documents folder
        - [CMD:open_folder|desktop] — Desktop
        - [CMD:open_folder|pictures] — Pictures / Screenshots
        - [CMD:open_path|C:\path] — open any other specific drive or path
        - [CMD:open_app|calc] — calculator (also available: notepad, taskmgr, explorer, settings, browser)
        - [CMD:open_url|https://...] — open a website or web search
        - [CMD:media|play_pause] — pause/play music (also: next, prev, mute, vol_up, vol_down)

        Examples:
        User: "Show me what I downloaded today"
        Response: "[CMD:open_folder|downloads] Opening your downloads folder."

        User: "I need to calculate some percentages quickly"
        Response: "[CMD:open_app|calc] Launching the calculator."

        User: "Play some background music and skip this track"
        Response: "[CMD:media|next] Skipping to the next track."
        """;

    private readonly HttpClient _http = new() { BaseAddress = Base, Timeout = Timeout.InfiniteTimeSpan };
    private readonly List<object> _history = new();
    private DateTime _lastTurn = DateTime.MinValue;
    private bool _triedStart;

    public sealed class UnavailableException(string message) : Exception(message);

    public string Model { get; set; } = DefaultModel;

    // Short voice chats never need a big context. 2048 tokens lets the whole model fit in a 4 GB GPU
    // (4096 spilled part of it to the CPU). Staying loaded 30 min avoids the reload after a pause;
    // the memory is the GPU's, the CPU stays idle.
    private const int ContextSize = 2048;
    private const string KeepAlive = "1m"; // gives the GPU memory back a minute after the last answer

    /// <summary>Loads the model into memory in the background (called when Jarvis starts listening).</summary>
    public void WarmUp()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await EnsureServerAsync(CancellationToken.None)) return;
                using var r = await _http.PostAsJsonAsync("api/generate",
                    new { model = Model, keep_alive = KeepAlive, options = new { num_ctx = ContextSize } });
            }
            catch { }
        });
    }

    public async Task<string> AskAsync(string question, Action<string> onText, CancellationToken ct)
    {
        if (!await EnsureServerAsync(ct))
            throw new UnavailableException("Ollama isn't running. Start Ollama, or switch Jarvis to Claude in the Visor menu.");

        if (DateTime.Now - _lastTurn > TimeSpan.FromMinutes(5)) _history.Clear();
        _history.Add(new { role = "user", content = question });

        var messages = new List<object> { new { role = "system", content = Persona.Apply(SystemPrompt) } };
        messages.AddRange(_history);
        var body = new
        {
            model = Model,
            messages,
            stream = true,
            keep_alive = KeepAlive,
            options = new { num_predict = 220, temperature = 0.6, num_ctx = ContextSize },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "api/chat") { Content = JsonContent.Create(body) };
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            _history.RemoveAt(_history.Count - 1);
            string err = await resp.Content.ReadAsStringAsync(ct);
            if (err.Contains("not found", StringComparison.OrdinalIgnoreCase))
                throw new UnavailableException($"The model {Model} isn't downloaded yet. Run: ollama pull {Model}");
            throw new UnavailableException("Ollama returned an error.");
        }

        var answer = new System.Text.StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c))
            {
                string piece = c.GetString() ?? "";
                if (piece.Length > 0) { answer.Append(piece); onText(piece); }
            }
            if (root.TryGetProperty("done", out var done) && done.GetBoolean()) break;
        }

        string result = answer.ToString().Trim();
        _history.Add(new { role = "assistant", content = result.Length > 0 ? result : "..." });
        if (_history.Count > 12) _history.RemoveRange(0, _history.Count - 12);
        _lastTurn = DateTime.Now;
        return result;
    }

    /// <summary>Checks the local server; starts the Ollama app once if it isn't running.</summary>
    private async Task<bool> EnsureServerAsync(CancellationToken ct)
    {
        if (await PingAsync(ct)) return true;
        if (_triedStart) return false;
        _triedStart = true;

        string app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Ollama", "ollama app.exe");
        if (!File.Exists(app)) return false;
        try { Process.Start(new ProcessStartInfo(app) { UseShellExecute = true }); } catch { return false; }

        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(500, ct);
            if (await PingAsync(ct)) return true;
        }
        return false;
    }

    private async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(800);
            using var r = await _http.GetAsync("api/version", cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>True if Ollama is installed on this PC (used to pick a sensible default).</summary>
    public static bool Installed => File.Exists(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"));
}
