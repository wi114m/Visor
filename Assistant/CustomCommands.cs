using System.Diagnostics;
using System.Text.RegularExpressions;
using static Visor.Native;

namespace Visor.Assistant;

public enum StepType { Open, Run, Media, Keys, Wait, Say }

/// <summary>One action of a user command.</summary>
public sealed class CommandStep
{
    public StepType Type { get; set; } = StepType.Open;
    /// <summary>Open: path, URL or an app/folder name. Run: exe path. Media: play_pause, next, prev, mute,
    /// volume_up, volume_down. Keys: e.g. "ctrl+alt+t". Wait: milliseconds. Say: text.</summary>
    public string Value { get; set; } = "";
    /// <summary>Run/Open: command-line arguments. Media: how many presses (volume).</summary>
    public string? Args { get; set; }
}

/// <summary>A user-defined voice command: any of its phrases runs its steps in order.</summary>
public sealed class VoiceCommand
{
    public string Name { get; set; } = "New command";
    public bool Enabled { get; set; } = true;
    public List<string> Phrases { get; set; } = new();
    /// <summary>What Jarvis says when the command starts (empty = a short default).</summary>
    public string? Reply { get; set; }
    public List<CommandStep> Steps { get; set; } = new();
}

/// <summary>Matching spoken text to user commands, and running their steps.</summary>
internal static class CustomCommands
{
    public static string Normalize(string s)
    {
        s = Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{Nd}\s']", " ");
        s = Regex.Replace(s, $@"^\s*((hey|ok|okay|so|uh)\s+)*{Persona.Pattern}\b|\bplease\b|\bcould you\b|\bcan you\b", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>The best command for what was heard, or null. Exact phrase, phrase inside a longer sentence,
    /// or a close misspelling (speech recognition rarely gets game names exactly right).</summary>
    public static VoiceCommand? Match(string heard, IEnumerable<VoiceCommand> commands)
    {
        string t = Normalize(heard);
        if (t.Length == 0) return null;
        VoiceCommand? best = null;
        int bestScore = int.MaxValue;
        foreach (var c in commands)
        {
            if (!c.Enabled || c.Steps.Count == 0) continue;
            foreach (var raw in c.Phrases)
            {
                string p = Normalize(raw);
                if (p.Length == 0) continue;
                int score = t == p ? 0
                    : Regex.IsMatch(t, $@"(^|\s){Regex.Escape(p)}($|\s)") ? 1
                    : Distance(t, p) is var d && d <= Math.Max(1, p.Length / 5) ? 2 + d
                    : int.MaxValue;
                if (score < bestScore) { bestScore = score; best = c; }
            }
        }
        return best;
    }

    /// <summary>Distinct words from all phrases, to bias the speech recognizer towards them.</summary>
    public static string Vocabulary(IEnumerable<VoiceCommand> commands) =>
        string.Join(", ", commands.Where(c => c.Enabled).SelectMany(c => c.Phrases).Select(p => p.Trim())
            .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(20));

    /// <summary>Runs the steps in order on a worker thread. <paramref name="say"/> speaks text (called on the UI thread by the caller).</summary>
    public static Task RunAsync(VoiceCommand command, Action<string> say) => Task.Run(async () =>
    {
        foreach (var step in command.Steps.ToList())
        {
            try { await RunStepAsync(step, say); }
            catch (Exception ex) { Log($"step {step.Type} '{step.Value}' failed: {ex.Message}"); }
        }
    });

    private static async Task RunStepAsync(CommandStep step, Action<string> say)
    {
        string v = step.Value.Trim().Trim('"');
        switch (step.Type)
        {
            case StepType.Open:
                if (v.Length == 0) return;
                if (Directory.Exists(v)) Open(new TargetIndex.Target(TargetIndex.Kind.Folder, v, v, 0));
                else if (File.Exists(v) || v.Contains("://") || Regex.IsMatch(v, @"^[a-z][\w.+-]*:", RegexOptions.IgnoreCase) && !Regex.IsMatch(v, @"^[a-z]:\\", RegexOptions.IgnoreCase))
                    Start(v, step.Args);
                else
                {
                    // A name: look it up like "open ..." does (apps, folders, files).
                    TargetIndex.EnsureFresh();
                    TargetIndex.WaitForFirstBuild(4000);
                    var found = TargetIndex.Find(v, null);
                    if (found != null) TargetIndex.Open(found, folderRequested: false);
                    else say($"I couldn't find {v}.");
                }
                break;

            case StepType.Run:
                if (v.Length > 0) Start(v, step.Args);
                break;

            case StepType.Media:
                int times = int.TryParse(step.Args, out var n) ? Math.Clamp(n, 1, 50) : v.StartsWith("volume") ? 5 : 1;
                byte vk = v.ToLowerInvariant() switch
                {
                    "next" => VK_MEDIA_NEXT, "prev" or "previous" => VK_MEDIA_PREV, "mute" => VK_VOLUME_MUTE,
                    "volume_up" => VK_VOLUME_UP, "volume_down" => VK_VOLUME_DOWN, _ => VK_MEDIA_PLAY_PAUSE,
                };
                for (int i = 0; i < times; i++) Press(vk);
                break;

            case StepType.Keys:
                SendCombo(v);
                break;

            case StepType.Wait:
                if (int.TryParse(v, out var ms)) await Task.Delay(Math.Clamp(ms, 0, 120_000));
                break;

            case StepType.Say:
                if (v.Length > 0) say(v);
                break;
        }
    }

    // ---------- Actions ----------

    private static void Open(TargetIndex.Target t) => TargetIndex.Open(t);

    private static void Start(string target, string? args)
    {
        if (TargetIndex.DryRun) { TargetIndex.Open(new TargetIndex.Target(TargetIndex.Kind.App, target + (args != null ? " " + args : ""), target, 0)); return; }
        var psi = new ProcessStartInfo(target) { UseShellExecute = true, Arguments = args ?? "" };
        // Games and many apps expect to start in their own folder.
        if (File.Exists(target)) psi.WorkingDirectory = Path.GetDirectoryName(target) ?? "";
        Process.Start(psi);
    }

    private static void Press(byte vk)
    {
        if (TargetIndex.DryRun) { Log($"media key 0x{vk:X2}"); return; }
        PressKey(vk);
    }

    private static readonly Dictionary<string, byte> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["win"] = 0x5B, ["windows"] = 0x5B,
        ["enter"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["printscreen"] = 0x2C,
    };

    /// <summary>Presses a combination like "ctrl+shift+esc" or "win+d": modifiers down, key, then all up in reverse.</summary>
    private static void SendCombo(string combo)
    {
        var keys = new List<byte>();
        foreach (var part in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (KeyNames.TryGetValue(part, out var k)) keys.Add(k);
            else if (part.Length == 1 && char.IsLetterOrDigit(part[0])) keys.Add((byte)char.ToUpperInvariant(part[0]));
            else if (Regex.Match(part, @"^f(\d{1,2})$", RegexOptions.IgnoreCase) is { Success: true } f && int.Parse(f.Groups[1].Value) is >= 1 and <= 24 and var fn)
                keys.Add((byte)(0x6F + fn));
            else { Log($"unknown key '{part}' in '{combo}'"); return; }
        }
        if (TargetIndex.DryRun) { Log($"keys {combo}"); return; }
        foreach (var k in keys) keybd_event(k, 0, 0, UIntPtr.Zero);
        for (int i = keys.Count - 1; i >= 0; i--) keybd_event(keys[i], 0, 2, UIntPtr.Zero);
    }

    private static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(AppConfig.Dir, "commands.log"), $"[{DateTime.Now:HH:mm:ss}] {s}\r\n"); } catch { }
    }

    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 6) return 99;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
