using System.Text.Json;
using Microsoft.Win32;

namespace Visor;

public sealed class WidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Type { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public string? Text { get; set; }
}

public sealed class AppConfig
{
    public bool NotchEnabled { get; set; } = true;
    public bool HideNotchInFullscreen { get; set; } = true;
    public bool WidgetsLocked { get; set; }
    /// <summary>Slide the notch aside when it would cover a button, tab or text.</summary>
    public bool NotchAvoidsContent { get; set; } = true;
    /// <summary>Show the last background app in a bubble beside the notch.</summary>
    public bool NotchShowsRecentApp { get; set; } = true;
    /// <summary>When nowhere along the top is free, tuck the notch away (hover the top edge to open it).</summary>
    public bool NotchHidesWhenCrowded { get; set; } = true;
    /// <summary>Listen for "Jarvis" all the time (uses the microphone continuously).</summary>
    public bool JarvisWakeWord { get; set; }
    /// <summary>The assistant's name; it is also the wake word.</summary>
    public string AssistantName { get; set; } = "Jarvis";
    /// <summary>"piper:&lt;voice&gt;" (neural) or "sapi:&lt;Windows voice name&gt;"; empty = best available.</summary>
    public string AssistantVoice { get; set; } = "";
    /// <summary>Speaking speed, 0.5 .. 2.</summary>
    public float VoiceSpeed { get; set; } = 1f;
    /// <summary>How loud the assistant speaks, 0 .. 1 (the Windows volume still applies on top).</summary>
    public float VoiceVolume { get; set; } = 1f;
    /// <summary>Conversation mode: after an answer, keep listening a few seconds for a reply without the name.</summary>
    public bool JarvisConversation { get; set; } = true;
    /// <summary>Where Jarvis gets answers: "local" (built-in model, offline), "openjarvis" (local agent) or "claude" (API key).</summary>
    public string JarvisBrain { get; set; } = "local";
    /// <summary>The OpenJarvis agent backend (jarvis/ submodule, tray menu > Jarvis > OpenJarvis settings).</summary>
    public Visor.Assistant.OpenJarvis.OpenJarvisSettings OpenJarvis { get; set; } = new();
    /// <summary>The built-in model: a GGUF file in %AppData%\Visor\models (or a full path).</summary>
    public string LocalModel { get; set; } = Visor.Assistant.LocalBrain.DefaultModel;
    /// <summary>Whisper model for requests: a ggml file in %AppData%\Visor\models. Empty = the best one present.</summary>
    public string WhisperModel { get; set; } = "";
    /// <summary>Keep the last 30 request recordings in %AppData%\Visor\recordings (to tune recognition).</summary>
    public bool SaveRecordings { get; set; }
    /// <summary>Claude API key, DPAPI-encrypted for the current Windows user.</summary>
    public string? ClaudeKeyProtected { get; set; }
    public List<WidgetConfig> Widgets { get; set; } = new();
    /// <summary>User-defined Jarvis voice commands (tray menu > Jarvis > Voice commands).</summary>
    public List<Visor.Assistant.VoiceCommand> JarvisCommands { get; set; } = new();
    /// <summary>ASCII live wallpaper (Wallpaper/ module).</summary>
    public Visor.Wallpaper.WallpaperSettings Wallpaper { get; set; } = new();

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Visor");
    public static string FilePath => Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppConfig Load(out bool isNew)
    {
        isNew = !File.Exists(FilePath);
        if (isNew) return new AppConfig();
        try { return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Opts) ?? new AppConfig(); }
        catch { return new AppConfig(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }
}

/// <summary>
/// Start with Windows. Prefers a per-user Task Scheduler logon task: it starts the moment you sign in,
/// while entries in the Run key are held back by Windows' startup-app delay. Falls back to the Run key
/// if the task can't be created. No administrator rights are needed for either.
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Visor";
    private const string TaskName = "Visor (start at logon)";
    private static string Exe => Environment.ProcessPath ?? "";
    private static string Command => $"\"{Exe}\"";

    public static bool IsEnabled => TaskExists() || RunKeyEnabled();

    /// <summary>True when the fast logon task is what starts Visor.</summary>
    public static bool UsesTask => TaskExists();

    private static bool RunKeyEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string s && string.Equals(s, Command, StringComparison.OrdinalIgnoreCase);
    }

    // Reading the task cache in the registry is instant; schtasks /Query would cost ~100 ms per check.
    private static bool TaskExists()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\" + TaskName);
        return k != null;
    }

    public static void Set(bool enabled)
    {
        if (enabled)
        {
            if (CreateTask())
            {
                SetRunKey(false); // one mechanism is enough
                return;
            }
            SetRunKey(true);
        }
        else
        {
            DeleteTask();
            SetRunKey(false);
        }
    }

    /// <summary>Moves an existing Run-key autostart to the faster logon task (or refreshes the task's path).</summary>
    public static void Upgrade()
    {
        try
        {
            if (RunKeyEnabled() || TaskExists() && !TaskPointsHere()) Set(true);
        }
        catch { }
    }

    private static bool TaskPointsHere()
    {
        var (code, output) = Schtasks($"/Query /TN \"{TaskName}\" /XML");
        return code == 0 && output.Contains(Exe, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CreateTask()
    {
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Starts Visor (notch, widgets, Jarvis, live wallpaper) as soon as you sign in.</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{System.Security.SecurityElement.Escape(user)}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id=""Author""><UserId>{System.Security.SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context=""Author""><Exec><Command>{System.Security.SecurityElement.Escape(Exe)}</Command><WorkingDirectory>{System.Security.SecurityElement.Escape(Path.GetDirectoryName(Exe) ?? "")}</WorkingDirectory></Exec></Actions>
</Task>";
        string tmp = Path.Combine(Path.GetTempPath(), "visor-task.xml");
        try
        {
            File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
            return Schtasks($"/Create /TN \"{TaskName}\" /XML \"{tmp}\" /F").Code == 0;
        }
        catch { return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static void DeleteTask()
    {
        if (TaskExists()) Schtasks($"/Delete /TN \"{TaskName}\" /F");
    }

    private static void SetRunKey(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, Command);
        else k.DeleteValue(Name, false);
    }

    private static (int Code, string Output) Schtasks(string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        return (p.ExitCode, output);
    }
}
