using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Visor.Wallpaper;

namespace Visor.Assistant.OpenJarvis;

/// <summary>
/// Visor's actions on Windows, offered to the OpenJarvis agent as MCP tools (Model Context Protocol,
/// "Streamable HTTP": JSON-RPC over POST). The agent decides what to do; the doing stays in C#.
/// Listens on 127.0.0.1 only and requires a bearer token that changes on every Visor start, so other
/// programs on the PC can't use it. A tiny HTTP server on a socket keeps it free of URL reservations.
/// </summary>
internal sealed class VisorMcpServer : IDisposable
{
    public static readonly string[] ToolNames = { "visor_open", "visor_media", "visor_command", "visor_status", "visor_wallpaper" };

    private readonly AppConfig _config;
    private readonly Action _save;
    private readonly Func<AsciiWallpaper?> _wallpaper;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    /// <summary>Speaks a line from a user command's "Say" step (set by Jarvis).</summary>
    public Action<string>? Say { get; set; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public string? Url { get; private set; }

    public VisorMcpServer(AppConfig config, Action save, Func<AsciiWallpaper?> wallpaper)
    {
        _config = config;
        _save = save;
        _wallpaper = wallpaper;
    }

    public bool Start(int port)
    {
        if (_listener != null) return true;
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            _listener = l;
            _cts = new CancellationTokenSource();
            Url = $"http://127.0.0.1:{port}/mcp";
            _ = AcceptLoop(l, _cts.Token);
            return true;
        }
        catch { Url = null; return false; }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    // ---------- HTTP ----------

    private async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct); }
            catch { return; }
            _ = Task.Run(() => Serve(client, ct), ct);
        }
    }

    /// <summary>One connection: HTTP/1.1 requests with Content-Length bodies, kept alive between calls.</summary>
    private async Task Serve(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        var stream = client.GetStream();
        var buffer = new List<byte>();
        var chunk = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int headerEnd;
                while ((headerEnd = IndexOf(buffer, "\r\n\r\n"u8)) < 0)
                {
                    int n = await stream.ReadAsync(chunk, ct);
                    if (n == 0) return;
                    buffer.AddRange(chunk.AsSpan(0, n).ToArray());
                    if (buffer.Count > 64 * 1024) return;
                }
                string head = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray());
                buffer.RemoveRange(0, headerEnd + 4);
                var lines = head.Split("\r\n");
                var parts = lines[0].Split(' ');
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in lines.Skip(1))
                {
                    int c = h.IndexOf(':');
                    if (c > 0) headers[h[..c].Trim()] = h[(c + 1)..].Trim();
                }
                int length = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) ? len : 0;
                if (length > 1024 * 1024) return;
                while (buffer.Count < length)
                {
                    int n = await stream.ReadAsync(chunk, ct);
                    if (n == 0) return;
                    buffer.AddRange(chunk.AsSpan(0, n).ToArray());
                }
                string body = Encoding.UTF8.GetString(buffer.GetRange(0, length).ToArray());
                buffer.RemoveRange(0, length);

                var (status, json) = await Handle(parts.Length > 1 ? parts[0] : "", parts.Length > 1 ? parts[1] : "", headers, body);
                byte[] payload = json == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
                string reason = status switch { 200 => "OK", 202 => "Accepted", 401 => "Unauthorized", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Bad Request" };
                var resp = new StringBuilder($"HTTP/1.1 {status} {reason}\r\n");
                if (json != null) resp.Append("Content-Type: application/json\r\n");
                resp.Append($"Content-Length: {payload.Length}\r\nMcp-Session-Id: visor\r\nConnection: keep-alive\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp.ToString()), ct);
                if (payload.Length > 0) await stream.WriteAsync(payload, ct);
            }
        }
        catch { }
    }

    private static int IndexOf(List<byte> data, ReadOnlySpan<byte> pattern)
    {
        for (int i = 0; i + pattern.Length <= data.Count; i++)
        {
            int k = 0;
            while (k < pattern.Length && data[i + k] == pattern[k]) k++;
            if (k == pattern.Length) return i;
        }
        return -1;
    }

    // ---------- JSON-RPC (MCP) ----------

    private async Task<(int, string?)> Handle(string method, string path, Dictionary<string, string> headers, string body)
    {
        if (!path.StartsWith("/mcp")) return (404, null);
        if (method != "POST") return (405, null);
        if (!headers.TryGetValue("Authorization", out var auth) || auth != "Bearer " + Token) return (401, null);

        JsonNode? req;
        try { req = JsonNode.Parse(body); } catch { return (400, Error(null, -32700, "Parse error")); }
        if (req is not JsonObject o) return (400, Error(null, -32600, "Invalid request"));
        var id = o["id"]?.DeepClone();
        string rpc = o["method"]?.GetValue<string>() ?? "";
        if (id == null) return (202, null); // a notification, e.g. notifications/initialized

        switch (rpc)
        {
            case "initialize":
                return (200, Result(id, new JsonObject
                {
                    ["protocolVersion"] = o["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-03-26",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "visor", ["version"] = "1.0" },
                }));
            case "ping":
                return (200, Result(id, new JsonObject()));
            case "tools/list":
                return (200, Result(id, new JsonObject { ["tools"] = ToolList() }));
            case "tools/call":
                string name = o["params"]?["name"]?.GetValue<string>() ?? "";
                var args = o["params"]?["arguments"] as JsonObject ?? new JsonObject();
                string text;
                bool isError = false;
                try { text = await Call(name, args); }
                catch (Exception ex) { text = ex.Message; isError = true; }
                Log($"{name} {args.ToJsonString()} -> {text}");
                return (200, Result(id, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["isError"] = isError,
                }));
            default:
                return (200, Error(id, -32601, "Method not found: " + rpc));
        }
    }

    private static string Result(JsonNode id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    // ---------- Tools ----------

    private JsonArray ToolList()
    {
        var commands = _config.JarvisCommands.Where(c => c.Enabled && c.Steps.Count > 0).Select(c => c.Name).ToList();
        return new JsonArray(
            Tool("visor_open", "Open an app, game, folder, file or website on the user's PC by its name (for example \"spotify\", \"downloads\", \"genshin impact\", \"youtube\").",
                Props(("name", Str("What to open, as the user said it.")), ("kind", Enum("Optional: what it is.", "app", "folder", "file"))), "name"),
            Tool("visor_media", "Control music, videos and sound: play or pause, next or previous track, mute, volume up or down.",
                Props(("action", Enum("The action.", "play_pause", "next", "previous", "mute", "volume_up", "volume_down")),
                      ("times", new JsonObject { ["type"] = "integer", ["description"] = "Volume steps (default 5)." })), "action"),
            Tool("visor_command", commands.Count == 0
                    ? "Run one of the user's own Visor commands by name. The user has none yet."
                    : "Run one of the user's own Visor commands by name. Available: " + string.Join(", ", commands) + ".",
                Props(("name", Str("The command's name."))), "name"),
            Tool("visor_status", "Current time and date, battery level, processor load and memory use of the PC.", Props()),
            Tool("visor_wallpaper", "Turn the live ASCII wallpaper on or off, or switch its scene.",
                Props(("action", Enum("on, off, or scene to switch the picture.", "on", "off", "scene")),
                      ("scene", Enum("For action=scene.", AsciiScenes.All.Select(s => s.Id).ToArray()))), "action"));
    }

    private static JsonObject Tool(string name, string description, JsonObject props, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        },
    };

    private static JsonObject Props(params (string Name, JsonObject Schema)[] items)
    {
        var o = new JsonObject();
        foreach (var (n, s) in items) o[n] = s;
        return o;
    }

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Enum(string description, params string[] values) => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
    };

    private static string Arg(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : args[name]?.ToString().Trim() ?? "";

    private async Task<string> Call(string name, JsonObject args)
    {
        switch (name)
        {
            case "visor_open":
            {
                string what = Arg(args, "name");
                if (what.Length == 0) throw new ArgumentException("Say what to open.");
                string k = Arg(args, "kind");
                string kind = k is "app" or "folder" or "file" ? " " + k : "";
                // Same lookup as the spoken "open ..." command: quick apps, then apps, games, folders and files.
                return await Task.Run(() => LocalCommands.TryHandle($"open {what}{kind}", out var reply) ? reply : $"I couldn't open {what}.");
            }
            case "visor_media":
            {
                string action = Arg(args, "action").ToLowerInvariant();
                if (action == "previous") action = "prev";
                if (action is not ("play_pause" or "next" or "prev" or "mute" or "volume_up" or "volume_down"))
                    throw new ArgumentException("Unknown media action " + action);
                string? times = args["times"] is JsonValue t && t.TryGetValue<int>(out var n) ? n.ToString() : null;
                var step = new CommandStep { Type = StepType.Media, Value = action, Args = times };
                await CustomCommands.RunAsync(new VoiceCommand { Steps = { step } }, _ => { });
                return "Done: " + action.Replace('_', ' ') + ".";
            }
            case "visor_command":
            {
                string wanted = Arg(args, "name");
                var command = _config.JarvisCommands.FirstOrDefault(c => c.Enabled && string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase))
                              ?? CustomCommands.Match(wanted, _config.JarvisCommands);
                if (command == null) return $"There is no command called {wanted}.";
                _ = CustomCommands.RunAsync(command, s => OnUi(() => { Say?.Invoke(s); return ""; }));
                return $"Started the command {command.Name}.";
            }
            case "visor_status":
            {
                var b = SystemStats.Battery;
                return $"It is {DateTime.Now:h:mm tt} on {DateTime.Now:dddd, MMMM d, yyyy}. " +
                       (b.Has ? $"Battery {b.Percent}%{(b.Charging ? ", charging" : "")}. " : "No battery. ") +
                       $"Processor at {SystemStats.Cpu:0}%, memory {SystemStats.RamUsedGb:0.0} of {SystemStats.RamTotalGb:0} GB in use.";
            }
            case "visor_wallpaper":
            {
                string action = Arg(args, "action").ToLowerInvariant();
                string scene = Arg(args, "scene").ToLowerInvariant();
                return await OnUi(() =>
                {
                    var w = _wallpaper() ?? throw new InvalidOperationException("The wallpaper module isn't available.");
                    switch (action)
                    {
                        case "off":
                            w.SetEnabled(false);
                            return "The live wallpaper is off.";
                        case "scene":
                            var match = AsciiScenes.All.FirstOrDefault(s => s.Id == scene || s.Title.Equals(scene, StringComparison.OrdinalIgnoreCase));
                            if (match.Id == null) throw new ArgumentException("Unknown scene " + scene);
                            _config.Wallpaper.Scene = match.Id;
                            _save();
                            if (_config.Wallpaper.Enabled) w.ApplySettings(); else w.SetEnabled(true);
                            return $"The wallpaper now shows {match.Title}.";
                        default:
                            w.SetEnabled(true);
                            return "The live wallpaper is on.";
                    }
                });
            }
            default:
                throw new ArgumentException("Unknown tool " + name);
        }
    }

    /// <summary>Runs on Visor's UI thread (windows and the wallpaper live there).</summary>
    private Task<string> OnUi(Func<string> work)
    {
        if (_ui == null) return Task.FromResult(work());
        var tcs = new TaskCompletionSource<string>();
        _ui.Post(_ =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, null);
        return tcs.Task;
    }

    private static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(AppConfig.Dir, "logs", "visor-tools.log"), $"[{DateTime.Now:HH:mm:ss}] {s}\r\n"); } catch { }
    }
}
