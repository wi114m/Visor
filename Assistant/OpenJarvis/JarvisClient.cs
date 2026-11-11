using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Visor.Assistant.OpenJarvis;

/// <summary>
/// Visor's third "brain": asks the OpenJarvis agent through its OpenAI-compatible
/// POST /v1/chat/completions with stream:true (server-sent events), so text is spoken as it arrives.
/// With a tool-using agent OpenJarvis sends the answer once its tool loop is done.
/// Keeps the conversation for five minutes, like the other brains.
/// </summary>
internal sealed class JarvisClient : IDisposable
{
    public sealed class UnavailableException(string message) : Exception(message);

    private readonly JarvisHost _host;
    private readonly Func<OpenJarvisSettings> _settings;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly List<object> _history = new();
    private DateTime _lastTurn = DateTime.MinValue;

    public JarvisClient(JarvisHost host, Func<OpenJarvisSettings> settings)
    {
        _host = host;
        _settings = settings;
    }

    /// <summary>Starts the backend while the user is still talking.</summary>
    public void WarmUp() => _host.WarmUp();

    public async Task<string> AskAsync(string question, Action<string> onText, CancellationToken ct)
    {
        if (!await _host.EnsureStartedAsync(ct))
            throw new UnavailableException(_host.LastError ?? "OpenJarvis isn't running.");

        if (DateTime.Now - _lastTurn > TimeSpan.FromMinutes(5)) _history.Clear();
        _history.Add(new { role = "user", content = question });
        var body = new { model = _settings().Model, messages = _history.ToList(), stream = true };

        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_host.BaseUri, "v1/chat/completions"))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var answer = new StringBuilder();
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                throw new UnavailableException($"OpenJarvis answered with an error ({(int)resp.StatusCode}). See {JarvisHost.LogFile}.");

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:")) continue;
                string data = line[5..].Trim();
                if (data == "[DONE]") break;
                string? delta = Delta(data);
                if (string.IsNullOrEmpty(delta)) continue;
                answer.Append(delta);
                onText(delta);
            }
        }
        catch
        {
            _history.RemoveAt(_history.Count - 1);
            throw;
        }

        string text = answer.ToString().Trim();
        if (text.Length == 0)
        {
            _history.RemoveAt(_history.Count - 1);
            throw new UnavailableException("OpenJarvis returned an empty answer.");
        }
        _history.Add(new { role = "assistant", content = text });
        while (_history.Count > 12) _history.RemoveAt(0);
        _lastTurn = DateTime.Now;
        return text;
    }

    /// <summary>choices[0].delta.content of one stream chunk (errors in the stream become text too).</summary>
    private static string? Delta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
                return err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m) ? m.GetString() : err.ToString();
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return null;
            var c = choices[0];
            if (c.TryGetProperty("delta", out var d) && d.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                return content.GetString();
            if (c.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var full) && full.ValueKind == JsonValueKind.String)
                return full.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
