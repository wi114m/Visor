using System.Text.RegularExpressions;

namespace Visor.Assistant;

/// <summary>
/// The assistant's name (default "Jarvis"). It is the wake word, how commands are addressed, and how
/// the assistant introduces itself. Accent-tolerant matching: for "Jarvis" a list of known mishearings,
/// for any other name a small edit distance.
/// </summary>
internal static class Persona
{
    private static volatile string _name = "Jarvis";

    public static string Name
    {
        get => _name;
        set => _name = string.IsNullOrWhiteSpace(value) ? "Jarvis" : value.Trim();
    }

    /// <summary>Lower-case words of the name ("hey ada" -> "ada").</summary>
    public static string Key => Regex.Replace(Regex.Replace(Name.ToLowerInvariant(), @"[^\p{L}\p{Nd}\s']", " "), @"\s+", " ").Trim();

    public static bool IsJarvis => Key == "jarvis";

    /// <summary>Regex (no anchors) that matches the name in normalized text, for stripping it from commands.</summary>
    public static string Pattern => IsJarvis ? "jarvis" : Regex.Escape(Key).Replace("\\ ", "\\s+");

    /// <summary>Introduce the assistant by its current name in a prompt written for "Jarvis".</summary>
    public static string Apply(string prompt) => IsJarvis ? prompt : prompt.Replace("Jarvis", Name);

    /// <summary>How many words starting at <paramref name="i"/> are the name (0 = not the name).</summary>
    public static int MatchAt(IReadOnlyList<string> words, int i)
    {
        var nameWords = Key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int n = nameWords.Length;
        if (n == 0 || i + n > words.Count) return 0;
        string heard = string.Join(' ', words.Skip(i).Take(n));
        if (IsJarvis) return LooksLikeJarvis(heard) ? 1 : 0;

        string key = Key;
        if (heard == key || heard.Replace(" ", "") == key.Replace(" ", "")) return n;
        int tolerance = key.Length <= 4 ? 1 : Math.Max(1, key.Length / 4);
        return Distance(heard, key) <= tolerance ? n : 0;
    }

    private static bool LooksLikeJarvis(string w)
    {
        if (w is "jarvis" or "jarvis's" or "jervis" or "jarvus" or "jarves" or "jarvas" or "jarvish" or "javis" or "jarvi"
            or "charvis" or "chervis" or "garvis" or "darvis" or "harvis" or "travis" or "jarviz" or "djarvis" or "dzharvis") return true;
        // Accents shift the first sound ("Charvis", "Darvis"); the "-arvis/-ervis" ending is what matters.
        if (w.Length is >= 5 and <= 8 && (w.EndsWith("arvis") || w.EndsWith("ervis") || w.EndsWith("arvas"))) return true;
        return w.Length is >= 5 and <= 8 && Distance(w, "jarvis") <= 2 && w.Contains('v');
    }

    public static int Distance(string a, string b)
    {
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
