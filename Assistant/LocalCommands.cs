using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using static Visor.Native;

namespace Visor.Assistant;

/// <summary>
/// Things Jarvis does on the PC directly, instantly and offline. Anything not matched here goes to Claude.
/// </summary>
internal static class LocalCommands
{
    [DllImport("user32.dll")] private static extern bool LockWorkStation();

    /// <summary>Phrases for the recognizer's command grammar (recognized more reliably than free dictation).</summary>
    public static readonly string[] Phrases =
    {
        "what time is it", "what's the time", "what's the date", "what day is it",
        "volume up", "volume down", "turn it up", "turn it down", "mute", "unmute",
        "next track", "next song", "previous track", "previous song", "pause", "play", "pause music", "play music", "resume",
        "take a screenshot", "lock the computer", "lock my pc",
        "open calculator", "open notepad", "open file explorer", "open settings", "open task manager", "open browser",
        "open the browser", "open the calculator", "open the settings", "open the task manager", "open my files",
        "how much battery", "battery level", "cpu usage", "memory usage",
        "stop", "cancel", "never mind",
    };

    private static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["calculator"] = "calc.exe", ["calc"] = "calc.exe", ["notepad"] = "notepad.exe", ["paint"] = "mspaint.exe",
        ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe", ["files"] = "explorer.exe",
        ["my files"] = "explorer.exe", ["settings"] = "ms-settings:", ["windows settings"] = "ms-settings:",
        ["task manager"] = "taskmgr.exe", ["browser"] = "https://www.google.com", ["the browser"] = "https://www.google.com",
        ["web browser"] = "https://www.google.com", ["internet"] = "https://www.google.com", ["google"] = "https://www.google.com",
        ["youtube"] = "https://www.youtube.com",
        ["control panel"] = "control.exe", ["command prompt"] = "cmd.exe", ["terminal"] = "wt.exe",
        ["snipping tool"] = "ms-screenclip:", ["camera"] = "microsoft.windows.camera:", ["store"] = "ms-windows-store:",
        ["mail"] = "outlookmail:", ["calendar"] = "outlookcal:", ["clock"] = "ms-clock:", ["photos"] = "ms-photos:",
    };

    public static bool TryHandle(string heard, out string reply)
    {
        reply = "";
        string t = Regex.Replace(heard.ToLowerInvariant(), @"[^\w\s']", " ");
        t = Regex.Replace(t, $@"\b(hey|okay|ok)?\s*{Persona.Pattern}\b|\bplease\b|\bcould you\b|\bcan you\b", " ");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        if (t.Length == 0) return false;

        bool Has(params string[] words) => words.Any(w => Regex.IsMatch(t, $@"\b{Regex.Escape(w)}\b"));

        if (Regex.IsMatch(t, @"^(stop|cancel|never ?mind|nothing|forget it)$")) { reply = "Okay."; return true; }

        if (Has("time") && Has("what", "what's", "tell")) { reply = $"It's {DateTime.Now:h:mm tt}."; return true; }
        if ((Has("date") && Has("what", "what's")) || t.Contains("what day")) { reply = $"Today is {DateTime.Now:dddd, MMMM d}."; return true; }

        if (Has("volume up", "louder", "turn it up", "turn up the volume")) { Repeat(VK_VOLUME_UP, 5); reply = "Turning it up."; return true; }
        if (Has("volume down", "quieter", "turn it down", "turn down the volume")) { Repeat(VK_VOLUME_DOWN, 5); reply = "Turning it down."; return true; }
        if (Regex.IsMatch(t, @"^(un)?mute\b")) { PressKey(VK_VOLUME_MUTE); reply = "Done."; return true; }

        if (Has("next track", "next song", "skip")) { PressKey(VK_MEDIA_NEXT); reply = "Next one."; return true; }
        if (Has("previous track", "previous song", "go back a song")) { PressKey(VK_MEDIA_PREV); reply = "Going back."; return true; }
        if (Regex.IsMatch(t, @"^(pause|play|resume|stop the music|pause music|play music)\b")) { PressKey(VK_MEDIA_PLAY_PAUSE); reply = "Done."; return true; }

        if (Has("screenshot", "screen shot")) { Launch("ms-screenclip:"); reply = "Pick an area."; return true; }
        if (Regex.IsMatch(t, @"\block (the |my )?(computer|pc|screen|laptop)\b")) { reply = "Locking."; LockWorkStation(); return true; }

        if (Has("battery"))
        {
            var b = SystemStats.Battery;
            reply = b.Has ? $"Battery is at {b.Percent} percent{(b.Charging ? " and charging" : "")}." : "This PC doesn't have a battery.";
            return true;
        }
        if (Has("cpu", "processor") && Has("usage", "load", "how")) { reply = $"The processor is at {SystemStats.Cpu:0} percent."; return true; }
        if (Has("memory", "ram") && Has("usage", "how", "much")) { reply = $"You're using {SystemStats.RamUsedGb:0.0} of {SystemStats.RamTotalGb:0} gigabytes."; return true; }

        var search = Regex.Match(t, @"^(search( the web)? for|google|look up) (.+)$");
        if (search.Success)
        {
            string q = search.Groups[3].Value;
            Launch("https://www.google.com/search?q=" + Uri.EscapeDataString(q));
            reply = $"Searching for {q}.";
            return true;
        }

        // "open downloads", "open my project folder", "launch spotify", "open the report file", "go to drive D"
        var open = Regex.Match(t, @"^(open|launch|start|run|go to|bring up)\s+(up\s+)?(the |a |an |my |this )?(?<name>.+)$");
        if (open.Success)
        {
            string name = open.Groups["name"].Value.Trim();
            TargetIndex.Kind? kind = null;
            const string kinds = "folder|directory|file|document|app|application|program|game";
            var suffix = Regex.Match(name, $@"^(?<n>.+?)\s+(?<k>{kinds})$");
            var prefix = Regex.Match(name, $@"^(?<k>{kinds})\s+(called |named )?(?<n>.+)$");
            var m = suffix.Success ? suffix : prefix.Success ? prefix : null;
            if (m != null)
            {
                name = m.Groups["n"].Value.Trim();
                kind = m.Groups["k"].Value switch
                {
                    "folder" or "directory" => TargetIndex.Kind.Folder,
                    "file" or "document" => TargetIndex.Kind.File,
                    _ => TargetIndex.Kind.App,
                };
            }

            if (kind is null or TargetIndex.Kind.App && Apps.TryGetValue(name, out var quick))
            {
                Launch(quick);
                reply = $"Opening {name}.";
                return true;
            }

            TargetIndex.EnsureFresh();
            TargetIndex.WaitForFirstBuild(2500); // only waits right after Visor starts
            var found = TargetIndex.Find(name, kind);
            if (found != null)
            {
                TargetIndex.Open(found, folderRequested: kind == TargetIndex.Kind.Folder);
                reply = $"Opening {found.Name}.";
                return true;
            }
            reply = $"I couldn't find {name} on this PC.";
            return true;
        }

        return false;
    }

    private static void Repeat(byte vk, int n) { for (int i = 0; i < n; i++) PressKey(vk); }

    private static void Launch(string target)
    {
        if (TargetIndex.DryRun)
        {
            TargetIndex.Open(new TargetIndex.Target(TargetIndex.Kind.App, target, target, 0));
            return;
        }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
    }
}
