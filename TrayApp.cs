using System.Reflection;
using Visor.Assistant;
using Visor.Wallpaper;
using Visor.Widgets;

namespace Visor;

/// <summary>
/// The app core: tray icon, one shared once-a-second UI tick for every window, widget management.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    public static readonly (string Type, string Title)[] WidgetTypes =
    {
        ("clock", "Clock"),
        ("system", "CPU and memory"),
        ("calendar", "Calendar"),
        ("network", "Network"),
        ("drives", "Drives"),
        ("notes", "Note"),
    };

    private static readonly MethodInfo? ShowContextMenuMethod =
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);

    public AppConfig Config { get; }
    public Jarvis? Jarvis { get; private set; }
    private HotkeyWindow? _hotkey;
    private AsciiWallpaper? _wallpaper;
    private WallpaperSettingsForm? _wallpaperForm;

    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly System.Windows.Forms.Timer _ticker = new() { Interval = 1000 };
    private readonly List<DesktopWidget> _widgets = new();
    private NotchWindow? _notch;
    private ControlCenter? _panel;
    private int _ticks;

    public TrayApp()
    {
        Config = AppConfig.Load(out bool isNew);
        if (isNew) AddDefaultWidgets();

        _menu = BuildMenu();
        _tray = new NotifyIcon
        {
            Icon = Theme.MakeAppIcon(),
            Text = "Visor",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        // Left click: the quick-settings panel. Right click: the full menu.
        _tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) (_panel ??= new ControlCenter(this)).Toggle(); };

        SystemStats.Start();
        Jarvis = new Jarvis(Config, SaveConfig);
        _hotkey = new HotkeyWindow(() => Jarvis?.Toggle());
        if (Config.NotchEnabled) SetNotch(true);
        _wallpaper = new AsciiWallpaper(Config, SaveConfig);
        Jarvis.Tools = new Visor.Assistant.OpenJarvis.VisorMcpServer(Config, SaveConfig, () => _wallpaper);
        if (UsesOpenJarvis)
        {
            // Tell about a missing install once at start; otherwise start the backend if asked to.
            var later = new System.Windows.Forms.Timer { Interval = 10_000 };
            later.Tick += (_, _) =>
            {
                later.Dispose();
                if (Visor.Assistant.OpenJarvis.JarvisHost.CheckInstall(Config.OpenJarvis) is { } problem)
                    _tray.ShowBalloonTip(8000, "OpenJarvis isn't ready", problem, ToolTipIcon.Warning);
                else if (Config.OpenJarvis.AutoStart) Jarvis?.OpenJarvisHost.WarmUp();
            };
            later.Start();
        }
        Task.Run(async () => { await Task.Delay(8000); Autostart.Upgrade(); }); // faster autostart, off the startup path
        if (Environment.GetEnvironmentVariable("VISOR_OPEN_COMMANDS") == "1") // test hook: open the commands editor
        {
            var t = new System.Windows.Forms.Timer { Interval = 800 };
            t.Tick += (_, _) => { t.Dispose(); OpenCommands(); };
            t.Start();
        }
        if (Environment.GetEnvironmentVariable("VISOR_OPEN_PANEL") == "1") // test hook: open the quick-settings panel
        {
            var t = new System.Windows.Forms.Timer { Interval = 1200 };
            t.Tick += (_, _) => { t.Dispose(); (_panel ??= new ControlCenter(this)).Toggle(); };
            t.Start();
        }
        foreach (var c in Config.Widgets.ToList()) Spawn(c);

        if (Environment.GetEnvironmentVariable("VISOR_JARVIS_ASK") is { Length: > 0 } ask)
        {
            // Several turns separated by "|" make a scripted conversation: each is asked when the previous answer is done.
            var turns = new Queue<string>(ask.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            bool first = true;
            t.Tick += (_, _) =>
            {
                if (Jarvis == null) return;
                bool ready = first || Jarvis.AwaitingReply || (Jarvis.State == JarvisState.Idle && !Config.JarvisConversation);
                if (!ready) return;
                first = false;
                t.Interval = 300;
                if (turns.Count == 0) { t.Stop(); return; }
                Jarvis.AskText(turns.Dequeue());
            };
            t.Start();
        }
        if (Environment.GetEnvironmentVariable("VISOR_JARVIS_DEMO") == "1")
        {
            var demo = new System.Windows.Forms.Timer { Interval = 1500 };
            demo.Tick += (_, _) => { demo.Stop(); Jarvis?.Demo(); };
            demo.Start();
        }

        _ticker.Tick += (_, _) => Tick();
        AlignTicker();
        _ticker.Start();

        if (isNew)
        {
            Config.Save();
            _tray.ShowBalloonTip(4000, "Visor is running",
                "Hover the notch at the top of the screen. Add widgets from this tray icon.", ToolTipIcon.Info);
        }
    }

    /// <summary>Fire just after each wall-clock second so the clocks flip exactly on time.</summary>
    private void AlignTicker() => _ticker.Interval = Math.Max(50, 1000 - DateTime.Now.Millisecond + 10);

    private void Tick()
    {
        AlignTicker();
        _notch?.OnTick();
        Jarvis?.Watchdog();
        foreach (var w in _widgets) w.Tick();

        // Shortly after start, and then every 10 minutes, hand unused memory back to Windows.
        if (++_ticks == 5 || _ticks % 600 == 0) Native.TrimMemory();
    }

    // ---------- Menu ----------

    private ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        var title = new ToolStripMenuItem("Visor") { Enabled = false, Font = new Font(m.Font, FontStyle.Bold) };

        var add = new ToolStripMenuItem("Add widget");
        foreach (var (type, name) in WidgetTypes)
            add.DropDownItems.Add(name, null, (_, _) => AddWidget(type));

        var lockItem = new ToolStripMenuItem("Lock widgets", null, (_, _) => SetLocked(!Config.WidgetsLocked));
        var notchItem = new ToolStripMenuItem("Show notch", null, (_, _) => ToggleNotch());
        var fsItem = new ToolStripMenuItem("Hide notch in fullscreen apps", null, (_, _) =>
        {
            Config.HideNotchInFullscreen = !Config.HideNotchInFullscreen;
            SaveConfig();
        });
        var avoidItem = new ToolStripMenuItem("Move notch away from buttons and text", null, (_, _) =>
        {
            Config.NotchAvoidsContent = !Config.NotchAvoidsContent;
            SaveConfig();
            _notch?.SettingsChanged();
        });
        var crowdItem = new ToolStripMenuItem("Hide notch when there's no free space", null, (_, _) =>
        {
            Config.NotchHidesWhenCrowded = !Config.NotchHidesWhenCrowded;
            SaveConfig();
            _notch?.SettingsChanged();
        });
        var recentItem = new ToolStripMenuItem("Show last background app beside notch", null, (_, _) =>
        {
            Config.NotchShowsRecentApp = !Config.NotchShowsRecentApp;
            SaveConfig();
            _notch?.SettingsChanged();
        });
        var jarvisMenu = new ToolStripMenuItem("Jarvis");
        var talkItem = new ToolStripMenuItem("Talk to Jarvis", null, (_, _) => Jarvis?.Toggle()) { ShortcutKeyDisplayString = "Ctrl+Alt+J" };
        var wakeItem = new ToolStripMenuItem("Listen for \"Jarvis\" (uses the mic all the time)", null, (_, _) => ToggleWakeWord());
        var commandsItem = new ToolStripMenuItem("Voice commands\u2026", null, (_, _) => OpenCommands());
        var convoItem = new ToolStripMenuItem("Conversation mode (keep listening after an answer)", null, (_, _) => ToggleConversation());
        var recordItem = new ToolStripMenuItem("Keep my last 30 requests as audio (to tune recognition)", null, (_, _) => ToggleRecordings());
        var keyItem = new ToolStripMenuItem("Set Claude API key\u2026", null, (_, _) =>
        {
            using var dlg = new KeyDialog(Jarvis.LoadKey(Config) != null);
            if (dlg.ShowDialog() == DialogResult.OK && dlg.Key != null) Jarvis?.SaveKey(dlg.Key);
        });
        var localBrain = new ToolStripMenuItem("Answer with the built-in model (offline, free)", null, (_, _) => SetBrain("local"));
        var claudeBrain = new ToolStripMenuItem("Answer with Claude (needs API key)", null, (_, _) => SetBrain("claude"));
        var agentBrain = new ToolStripMenuItem("Answer with OpenJarvis (agent; needs a model server)", null, (_, _) => SetBrain("openjarvis"));
        var agentSettings = new ToolStripMenuItem("OpenJarvis settings\u2026", null, (_, _) => OpenOpenJarvisSettings());
        jarvisMenu.DropDownItems.AddRange(new ToolStripItem[]
        {
            talkItem, wakeItem, convoItem, commandsItem, new ToolStripSeparator(), localBrain, agentBrain, claudeBrain, keyItem,
            new ToolStripSeparator(), agentSettings, recordItem,
        });
        var voiceItem = new ToolStripMenuItem("Name & voice\u2026", null, (_, _) => OpenVoiceSettings());
        jarvisMenu.DropDownItems.Insert(jarvisMenu.DropDownItems.IndexOf(commandsItem) + 1, voiceItem);
        jarvisMenu.DropDownOpening += (_, _) =>
        {
            jarvisMenu.Text = Persona.Name;
            talkItem.Text = $"Talk to {Persona.Name}";
            wakeItem.Text = $"Listen for \"{Persona.Name}\" (uses the mic all the time)";
            bool claude = string.Equals(Config.JarvisBrain, "claude", StringComparison.OrdinalIgnoreCase);
            agentBrain.Checked = UsesOpenJarvis;
            recordItem.Checked = Config.SaveRecordings;
            convoItem.Checked = Config.JarvisConversation;
            localBrain.Checked = !claude && !UsesOpenJarvis;
            claudeBrain.Checked = claude;
        };
        var autoItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutostart());

        m.Items.AddRange(new ToolStripItem[]
        {
            title,
            new ToolStripSeparator(),
            jarvisMenu,
            WallpaperMenu(),
            new ToolStripSeparator(),
            add,
            lockItem,
            new ToolStripSeparator(),
            notchItem,
            avoidItem,
            crowdItem,
            recentItem,
            fsItem,
            autoItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Open settings folder", null, (_, _) => OpenSettingsFolder()),
            new ToolStripMenuItem("About Visor\u2026", null, (_, _) => ShowAbout()),
            new ToolStripMenuItem("Quit Visor", null, (_, _) => Exit()),
        });

        m.Opening += (_, _) =>
        {
            lockItem.Checked = Config.WidgetsLocked;
            notchItem.Checked = Config.NotchEnabled;
            fsItem.Checked = Config.HideNotchInFullscreen;
            wakeItem.Checked = Config.JarvisWakeWord;
            avoidItem.Checked = Config.NotchAvoidsContent;
            crowdItem.Checked = Config.NotchHidesWhenCrowded;
            crowdItem.Enabled = Config.NotchAvoidsContent;
            recentItem.Checked = Config.NotchShowsRecentApp;
            try { autoItem.Checked = Autostart.IsEnabled; } catch { }
        };
        return m;
    }

    /// <summary>
    /// Shows a menu through NotifyIcon's own routine: it calls SetForegroundWindow first,
    /// so the menu closes properly when you click elsewhere, even from non-activating windows.
    /// </summary>
    public void PopupMenu(ContextMenuStrip m)
    {
        if (ShowContextMenuMethod == null) { m.Show(Cursor.Position); return; }
        _tray.ContextMenuStrip = m;
        try { ShowContextMenuMethod.Invoke(_tray, null); }
        finally { _tray.ContextMenuStrip = _menu; }
    }

    public void ShowMainMenu() => PopupMenu(_menu);

    // ---------- Actions (shared by the menu and the quick-settings panel) ----------

    internal void ToggleNotch()
    {
        Config.NotchEnabled = !Config.NotchEnabled;
        SetNotch(Config.NotchEnabled);
        SaveConfig();
    }

    internal void ToggleWallpaper() => _wallpaper?.SetEnabled(!Config.Wallpaper.Enabled);

    internal void ToggleWakeWord()
    {
        Config.JarvisWakeWord = !Config.JarvisWakeWord;
        if (Jarvis?.TrySetWakeWord(Config.JarvisWakeWord) == false)
            MessageBox.Show("The microphone or Windows speech recognizer isn't available.", "Visor");
        SaveConfig();
    }

    internal void ToggleRecordings()
    {
        Config.SaveRecordings = !Config.SaveRecordings;
        SaveConfig();
        Jarvis?.ApplyRecordingOption();
        if (Config.SaveRecordings)
            MessageBox.Show("Visor will keep your last 30 spoken requests, with what it heard, in\n" + Jarvis.RecordingsDir +
                            "\n\nThey stay on this PC. Turn this off to stop recording.", "Visor");
    }

    internal void ToggleConversation()
    {
        Config.JarvisConversation = !Config.JarvisConversation;
        SaveConfig();
    }

    internal void ToggleAutostart()
    {
        try { Autostart.Set(!Autostart.IsEnabled); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Visor"); }
    }

    /// <summary>"local", "claude" or "openjarvis".</summary>
    internal void SetBrain(string brain)
    {
        Config.JarvisBrain = brain;
        SaveConfig();
        if (brain != "openjarvis") return;
        if (Visor.Assistant.OpenJarvis.JarvisHost.CheckInstall(Config.OpenJarvis) is { } problem)
            MessageBox.Show(problem + "\n\nSetup steps are in README.md (\"OpenJarvis backend\").", "Visor", MessageBoxButtons.OK, MessageBoxIcon.Information);
        else if (Config.OpenJarvis.AutoStart) Jarvis?.OpenJarvisHost.WarmUp();
    }

    internal void OpenSettingsFolder()
    {
        Directory.CreateDirectory(AppConfig.Dir);
        System.Diagnostics.Process.Start("explorer.exe", $"\"{AppConfig.Dir}\"");
    }

    internal void OpenWallpaperSettings()
    {
        if (_wallpaper == null) return;
        if (_wallpaperForm is { IsDisposed: false }) { _wallpaperForm.Activate(); return; }
        _wallpaperForm = new WallpaperSettingsForm(_wallpaper);
        _wallpaperForm.FormClosed += (_, _) => _wallpaperForm = null;
        _wallpaperForm.Show();
    }

    // ---------- Notch ----------

    private void SetNotch(bool on)
    {
        if (on && _notch == null)
        {
            _notch = new NotchWindow(this);
            if (Jarvis != null) _notch.AttachAssistant(Jarvis);
            _notch.Show();
        }
        else if (!on && _notch != null)
        {
            _notch.Close();
            _notch.Dispose();
            _notch = null;
        }
    }

    // ---------- Widgets ----------

    private DesktopWidget? Create(WidgetConfig c) => c.Type switch
    {
        "clock" => new ClockWidget(this, c),
        "system" => new SystemWidget(this, c),
        "calendar" => new CalendarWidget(this, c),
        "network" => new NetworkWidget(this, c),
        "drives" => new DrivesWidget(this, c),
        "notes" => new NotesWidget(this, c),
        _ => null,
    };

    private void Spawn(WidgetConfig c)
    {
        var w = Create(c);
        if (w == null) return;
        _widgets.Add(w);
        w.Show();
    }

    public void AddWidget(string type)
    {
        var wa = Screen.PrimaryScreen!.WorkingArea;
        int n = _widgets.Count % 6;
        var c = new WidgetConfig { Type = type, X = wa.Left + wa.Width / 2 - 150 + n * 24, Y = wa.Top + wa.Height / 3 + n * 24 };
        Config.Widgets.Add(c);
        Spawn(c);
        SaveConfig();
    }

    public void RemoveWidget(DesktopWidget w)
    {
        Config.Widgets.Remove(w.Cfg);
        _widgets.Remove(w);
        w.Close();
        w.Dispose();
        SystemStats.WantNetwork = _widgets.OfType<NetworkWidget>().Any();
        SystemStats.WantDrives = _widgets.OfType<DrivesWidget>().Any();
        SaveConfig();
    }

    public void SetLocked(bool locked)
    {
        Config.WidgetsLocked = locked;
        SaveConfig();
    }

    private void AddDefaultWidgets()
    {
        var wa = Screen.PrimaryScreen!.WorkingArea;
        float s = Native.SystemScale;
        int m = (int)(40 * s);
        Config.Widgets.Add(new WidgetConfig { Type = "clock", X = wa.Left + m, Y = wa.Top + (int)(70 * s) });
        Config.Widgets.Add(new WidgetConfig { Type = "system", X = wa.Left + m, Y = wa.Top + (int)(220 * s) });
        Config.Widgets.Add(new WidgetConfig { Type = "calendar", X = wa.Right - m - (int)(270 * s), Y = wa.Top + (int)(70 * s) });
    }

    public void SaveConfig() => Config.Save();

    private VoiceSettingsForm? _voiceForm;

    internal void OpenVoiceSettings()
    {
        if (Jarvis == null) return;
        if (_voiceForm is { IsDisposed: false }) { _voiceForm.Activate(); return; }
        _voiceForm = new VoiceSettingsForm(Config, Jarvis, SaveConfig);
        _voiceForm.FormClosed += (_, _) => { _voiceForm = null; Jarvis?.ApplyPersona(); }; // drop an unsaved test voice
        _voiceForm.Show();
    }

    private CommandsForm? _commandsForm;

    internal void OpenCommands()
    {
        if (_commandsForm is { IsDisposed: false }) { _commandsForm.Activate(); return; }
        var list = Config.JarvisCommands;
        if (list.Count == 0)
        {
            // An example to start from (only saved if the user presses Save).
            list = new List<VoiceCommand>
            {
                new()
                {
                    Name = "Game time",
                    Phrases = { "open genshin", "start genshin", "game time" },
                    Reply = "Launching Genshin. Have fun.",
                    Steps =
                    {
                        new CommandStep { Type = StepType.Open, Value = "Genshin Impact" },
                        new CommandStep { Type = StepType.Wait, Value = "3000" },
                        new CommandStep { Type = StepType.Open, Value = "Spotify" },
                        new CommandStep { Type = StepType.Wait, Value = "4000" },
                        new CommandStep { Type = StepType.Media, Value = "play_pause" },
                    },
                },
            };
        }
        _commandsForm = new CommandsForm(list, saved =>
        {
            Config.JarvisCommands = saved;
            SaveConfig();
            Jarvis?.CommandsChanged();
        }, cmd => Jarvis?.TestCommand(cmd));
        _commandsForm.FormClosed += (_, _) => _commandsForm = null;
        _commandsForm.Show();
    }

    private ToolStripMenuItem WallpaperMenu()
    {
        var menu = new ToolStripMenuItem("Live wallpaper");
        var show = new ToolStripMenuItem("Show ASCII wallpaper", null, (_, _) => ToggleWallpaper());
        var settings = new ToolStripMenuItem("Wallpaper settings\u2026", null, (_, _) => OpenWallpaperSettings());
        var lockScreen = new ToolStripMenuItem("Use as lock screen picture", null, (_, _) =>
        {
            if (_wallpaper == null) return;
            string msg = _wallpaper.SetLockScreen(!Config.Wallpaper.LockScreen);
            _tray.ShowBalloonTip(3000, "Visor", msg, ToolTipIcon.Info);
        });
        menu.DropDownItems.AddRange(new ToolStripItem[] { show, settings, lockScreen });
        menu.DropDownOpening += (_, _) =>
        {
            show.Checked = Config.Wallpaper.Enabled;
            lockScreen.Checked = Config.Wallpaper.LockScreen;
        };
        return menu;
    }

    private bool UsesOpenJarvis => string.Equals(Config.JarvisBrain, "openjarvis", StringComparison.OrdinalIgnoreCase);
    private Visor.Assistant.OpenJarvis.OpenJarvisSettingsForm? _ojForm;

    private void OpenOpenJarvisSettings()
    {
        if (Jarvis == null) return;
        if (_ojForm is { IsDisposed: false }) { _ojForm.Activate(); return; }
        _ojForm = new Visor.Assistant.OpenJarvis.OpenJarvisSettingsForm(Config, Jarvis.OpenJarvisHost, SaveConfig);
        _ojForm.FormClosed += (_, _) => _ojForm = null;
        _ojForm.Show();
    }

    internal static void ShowAbout()
    {
        string notices = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        var answer = MessageBox.Show(
            "Visor: notch, widgets, live wallpaper and a voice assistant for Windows.\n\n" +
            "The optional OpenJarvis agent backend is OpenJarvis by the Open Jarvis Contributors " +
            "(https://github.com/open-jarvis/OpenJarvis), licensed under the Apache License 2.0. " +
            "Visor runs it unmodified as a separate local process.\n\n" +
            "Speech: Whisper (whisper.cpp, MIT), Piper (MIT), NAudio (MIT). Cloned voices: Coqui XTTS-v2 (CPML, non-commercial).\n\n" +
            "Open the third-party notices?",
            "About Visor", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (answer == DialogResult.Yes && File.Exists(notices))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(notices) { UseShellExecute = true });
    }

    internal void Exit()
    {
        _panel?.Dispose();
        _ticker.Stop();
        SystemStats.Stop();
        _hotkey?.Dispose();
        Jarvis?.Tools?.Dispose();
        Jarvis?.Dispose(); // also stops the OpenJarvis backend it started
        _ojForm?.Close();
        _wallpaperForm?.Close();
        _wallpaper?.Dispose(); // removes the windows and repaints the original wallpaper
        XttsSpeaker.Shutdown(); // the voice-clone server Visor started
        SaveConfig();
        foreach (var w in _widgets.ToList()) { w.Close(); w.Dispose(); }
        _widgets.Clear();
        SetNotch(false);
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }
}
