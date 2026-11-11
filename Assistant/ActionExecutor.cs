using System.Diagnostics;
using System.Text.RegularExpressions;
using static Visor.Native;

namespace Visor.Assistant;

internal static partial class ActionExecutor
{
    [GeneratedRegex(@"\[CMD:(?<action>[a-z_]+)\|(?<arg>[^\]]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex CmdRegex();

    /// <summary>
    /// Знаходить усі команди у відповіді ШІ, виконує їх і повертає чистий текст для озвучення.
    /// </summary>
    public static string ExtractAndExecute(string aiResponse)
    {
        var matches = CmdRegex().Matches(aiResponse);
        foreach (Match m in matches)
        {
            string action = m.Groups["action"].Value.ToLowerInvariant();
            string arg = m.Groups["arg"].Value.Trim();
            Execute(action, arg);
        }

        // Видаляємо всі теги [CMD:...], щоб синтезатор мови їх не зачитував
        return CmdRegex().Replace(aiResponse, "").Trim();
    }

    private static void Execute(string action, string arg)
    {
        try
        {
            switch (action)
            {
                case "open_folder":
                    OpenKnownFolder(arg);
                    break;
                case "open_path":
                    if (Directory.Exists(arg) || File.Exists(arg))
                        StartProcess("explorer.exe", $"\"{arg}\"");
                    break;
                case "open_app":
                    OpenApp(arg);
                    break;
                case "open_url":
                    if (arg.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        StartProcess(arg);
                    break;
                case "media":
                    ExecuteMedia(arg);
                    break;
            }
        }
        catch { /* Ігноруємо помилки запуску, щоб асистент не падав */ }
    }

    private static void OpenKnownFolder(string key)
    {
        string? path = key.ToLowerInvariant() switch
        {
            "downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "visor" => AppConfig.Dir,
            _ => null
        };

        if (path != null && Directory.Exists(path))
            StartProcess("explorer.exe", $"\"{path}\"");
    }

    private static void OpenApp(string app)
    {
        string target = app.ToLowerInvariant() switch
        {
            "calc" or "calculator" => "calc.exe",
            "notepad" => "notepad.exe",
            "taskmgr" => "taskmgr.exe",
            "explorer" => "explorer.exe",
            "settings" => "ms-settings:",
            "snip" or "screenshot" => "ms-screenclip:",
            _ => app
        };
        StartProcess(target);
    }

    private static void ExecuteMedia(string cmd)
    {
        switch (cmd.ToLowerInvariant())
        {
            case "play_pause": PressKey(VK_MEDIA_PLAY_PAUSE); break;
            case "next": PressKey(VK_MEDIA_NEXT); break;
            case "prev": PressKey(VK_MEDIA_PREV); break;
            case "mute": PressKey(VK_VOLUME_MUTE); break;
            case "vol_up": PressKey(VK_VOLUME_UP); break;
            case "vol_down": PressKey(VK_VOLUME_DOWN); break;
        }
    }

    private static void StartProcess(string file, string args = "")
    {
        Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
    }
}