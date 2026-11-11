using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using NonBeta = Anthropic.Models.Messages;

namespace Visor.Assistant;

/// <summary>
/// Answers free-form spoken questions with Claude. Streams text so speech can start on the first
/// sentence. Kept in its own class so the SDK assembly only loads the first time you ask something.
/// </summary>
internal sealed class ClaudeBrain
{
    private const string ModelId = "claude-opus-5-5";

    private const string SystemPrompt =
        "You are Jarvis, a voice assistant built into Visor, a small utility on the user's Windows PC. " +
        "Everything you write is read aloud by a text-to-speech voice, so answer in one to three short, " +
        "natural spoken sentences. No markdown, lists, code blocks, emoji or URLs; spell out symbols. " +
        "Be warm, a little witty, and get to the point. If you don't know something current, say so briefly. " +
        "The user can also ask Visor to open apps, change volume, control media, take screenshots and tell the " +
        "time; those are handled before reaching you, so if one arrives anyway, say which phrase to use.";

    private readonly List<BetaMessageParam> _history = new();
    private DateTime _lastTurn = DateTime.MinValue;
    private AnthropicClient? _client;
    private string? _clientKey;

    public sealed class NeedsKeyException(string message) : Exception(message);

    private AnthropicClient Client(string? apiKey)
    {
        if (_client != null && _clientKey == apiKey) return _client;
        // With no key of our own the SDK resolves its usual credential chain
        // (ANTHROPIC_API_KEY, ANTHROPIC_AUTH_TOKEN, an `ant auth login` profile...).
        _client = string.IsNullOrEmpty(apiKey) ? new AnthropicClient() : new AnthropicClient { ApiKey = apiKey };
        _clientKey = apiKey;
        return _client;
    }

    /// <summary>Streams an answer; <paramref name="onText"/> receives text deltas as they arrive.</summary>
    public async Task<string> AskAsync(string question, string? apiKey, Action<string> onText, CancellationToken ct)
    {
        // Follow-ups within a few minutes keep context ("and what about tomorrow?").
        if (DateTime.Now - _lastTurn > TimeSpan.FromMinutes(5)) _history.Clear();
        _history.Add(new BetaUserMessageParam { Content = question });

        var parameters = new MessageCreateParams
        {
            Model = ModelId,
            MaxTokens = 64000,
            System = Persona.Apply(SystemPrompt),
            // Voice wants speed: low effort keeps thinking short. Thinking can't be turned off on this model.
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
            // If a safety classifier declines, the request is re-served by a fallback model in the same call.
            // "default" lets Anthropic route by refusal category, so there is no model list to maintain.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            Messages = _history.ToList(),
        };

        var answer = new System.Text.StringBuilder();
        string? stopReason = null;
        try
        {
            await foreach (var ev in Client(apiKey).Beta.Messages.CreateStreaming(parameters, ct))
            {
                if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var text))
                {
                    answer.Append(text.Text);
                    onText(text.Text);
                }
                else if (ev.TryPickDelta(out var md) && md.Delta.StopReason is { } sr)
                {
                    stopReason = sr.ToString();
                }
            }
        }
        catch (AnthropicUnauthorizedException)
        {
            _history.RemoveAt(_history.Count - 1);
            throw new NeedsKeyException("I need a Claude API key to answer that. Add one from the Visor menu.");
        }
        catch (AnthropicApiException) when (string.IsNullOrEmpty(apiKey) && _history.Count > 0)
        {
            _history.RemoveAt(_history.Count - 1);
            throw new NeedsKeyException("I need a Claude API key to answer that. Add one from the Visor menu.");
        }
        catch (InvalidOperationException) when (string.IsNullOrEmpty(apiKey))
        {
            // The SDK found no credentials at all.
            _history.RemoveAt(_history.Count - 1);
            throw new NeedsKeyException("I need a Claude API key to answer that. Add one from the Visor menu.");
        }
        catch
        {
            if (_history.Count > 0) _history.RemoveAt(_history.Count - 1);
            throw;
        }

        if (stopReason != null && stopReason.Contains("refusal", StringComparison.OrdinalIgnoreCase) && answer.Length == 0)
        {
            const string declined = "Sorry, I can't help with that one.";
            onText(declined);
            answer.Append(declined);
        }

        string result = answer.ToString().Trim();
        _history.Add(new BetaAssistantMessageParam { Content = result.Length > 0 ? result : "..." });
        if (_history.Count > 12) _history.RemoveRange(0, _history.Count - 12); // keep it short and cheap
        _lastTurn = DateTime.Now;
        return result;
    }
}
