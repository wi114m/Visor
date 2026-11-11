namespace Visor.Assistant;

/// <summary>The assistant's name (its wake word) and voice: Piper neural voices or Windows voices, and speed.</summary>
internal sealed class VoiceSettingsForm : Form
{
    private static readonly Color Back = Color.FromArgb(24, 26, 31), Field = Color.FromArgb(38, 41, 48), Dim = Color.FromArgb(170, 176, 186);

    /// <summary>Downloadable Piper voices (rhasspy/piper-voices on Hugging Face): id, description, approx MB.</summary>
    private static readonly (string Id, string Label, int Mb)[] Catalog =
    {
        ("en_GB-alan-medium", "British male (Alan)", 61),
        ("en_GB-northern_english_male-medium", "Northern English male", 61),
        ("en_US-ryan-medium", "American male (Ryan)", 61),
        ("en_US-joe-medium", "American male (Joe)", 61),
        ("en_GB-jenny_dioco-medium", "British female (Jenny)", 61),
        ("en_US-amy-medium", "American female (Amy)", 61),
        ("en_US-lessac-medium", "American female (Lessac)", 61),
    };

    private readonly AppConfig _config;
    private readonly Jarvis _jarvis;
    private readonly Action _save;
    private readonly TextBox _name;
    private readonly ComboBox _voice, _more;
    private readonly TrackBar _speed;
    private readonly Label _speedValue, _status;
    private readonly Button _download;
    private readonly List<string> _voiceIds = new();

    public VoiceSettingsForm(AppConfig config, Jarvis jarvis, Action save)
    {
        _config = config;
        _jarvis = jarvis;
        _save = save;

        Text = "Assistant name & voice - Visor";
        Icon = Theme.MakeAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(520, 380);
        BackColor = Back;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        int x = 20, w = 480, y = 18;
        Label Cap(string t) { var l = new Label { Text = t, ForeColor = Dim, AutoSize = true, Location = new Point(x, y) }; Controls.Add(l); y += 22; return l; }

        Cap("Name (you call the assistant by it, e.g. \"Friday, open downloads\")");
        _name = new TextBox { Location = new Point(x, y), Width = 220, Text = Persona.Name, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        Controls.Add(_name);
        y += 40;

        Cap("Voice");
        _voice = new ComboBox { Location = new Point(x, y), Width = w, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Field, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        Controls.Add(_voice);
        y += 40;

        var speedCap = Cap("Speed");
        _speedValue = new Label { ForeColor = Dim, AutoSize = true, Location = new Point(x + w - 40, speedCap.Top) };
        Controls.Add(_speedValue);
        _speed = new TrackBar { Location = new Point(x - 6, y), Width = w + 12, Minimum = 5, Maximum = 20, TickFrequency = 5, Value = (int)Math.Round(Math.Clamp(config.VoiceSpeed, 0.5f, 2f) * 10), BackColor = Back };
        _speed.ValueChanged += (_, _) => _speedValue.Text = $"{_speed.Value / 10f:0.0}x";
        _speedValue.Text = $"{_speed.Value / 10f:0.0}x";
        Controls.Add(_speed);
        y += 52;

        Cap("More neural voices (download once, about 60 MB each, from the Piper project on Hugging Face)");
        _more = new ComboBox { Location = new Point(x, y), Width = 340, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Field, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        _download = MakeButton("Download", new Point(x + 350, y - 1), 130);
        _download.Click += async (_, _) => await DownloadSelected();
        Controls.Add(_more);
        y += 40;
        _status = new Label { ForeColor = Dim, AutoSize = false, Location = new Point(x, y), Size = new Size(w, 20) };
        Controls.Add(_status);

        var clone = MakeButton("Clone from file\u2026", new Point(x + 110, ClientSize.Height - 50), 140);
        clone.Enabled = XttsSpeaker.Installed;
        clone.Click += async (_, _) =>
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Audio or video with the voice (10-30 s of clean speech is ideal)",
                Filter = "Audio and video|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.mp3;*.wav;*.m4a;*.ogg;*.flac|All files|*.*",
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            string name = Path.GetFileNameWithoutExtension(dlg.FileName);
            _status.Text = "Extracting the voice\u2026";
            clone.Enabled = false;
            try
            {
                string made = await Task.Run(() => XttsSpeaker.CloneFromFile(dlg.FileName, name));
                _status.Text = $"Cloned voice \"{made}\" is ready. Press Test to hear it (the first time takes about a minute to load).";
                FillVoices("xtts:" + made);
            }
            catch (Exception ex) { _status.Text = ex.Message; }
            finally { clone.Enabled = true; }
        };
        var test = MakeButton("Test", new Point(x, ClientSize.Height - 50), 100);
        test.Click += (_, _) => _jarvis.PreviewVoice(SelectedVoice, _speed.Value / 10f, $"Hello, I'm {CurrentName}. How can I help?");
        var saveButton = MakeButton("Save", new Point(ClientSize.Width - 20 - 100 - 10 - 100, ClientSize.Height - 50), 100);
        saveButton.BackColor = Theme.Accent;
        saveButton.ForeColor = Theme.OnAccent;
        saveButton.Click += (_, _) =>
        {
            _config.AssistantName = CurrentName;
            _config.AssistantVoice = SelectedVoice;
            _config.VoiceSpeed = _speed.Value / 10f;
            _save();
            _jarvis.ApplyPersona();
            Close();
        };
        var cancel = MakeButton("Cancel", new Point(ClientSize.Width - 20 - 100, ClientSize.Height - 50), 100);
        cancel.Click += (_, _) => Close();

        FillVoices(config.AssistantVoice);
    }

    private string CurrentName => string.IsNullOrWhiteSpace(_name.Text) ? "Jarvis" : _name.Text.Trim();
    private string SelectedVoice => _voice.SelectedIndex >= 0 ? _voiceIds[_voice.SelectedIndex] : "";

    private Button MakeButton(string text, Point at, int width)
    {
        var b = new Button { Text = text, Location = at, Size = new Size(width, 30), FlatStyle = FlatStyle.Flat, BackColor = Field, ForeColor = Color.White };
        b.FlatAppearance.BorderColor = Color.FromArgb(70, 74, 82);
        Controls.Add(b);
        return b;
    }

    private void FillVoices(string select)
    {
        _voice.Items.Clear();
        _voiceIds.Clear();
        if (XttsSpeaker.Installed)
            foreach (var v in XttsSpeaker.Voices())
            {
                _voice.Items.Add($"Cloned: {v}");
                _voiceIds.Add("xtts:" + v);
            }
        var piper = PiperSpeaker.EngineInstalled ? PiperSpeaker.InstalledVoices() : new List<string>();
        foreach (var v in piper)
        {
            var label = Catalog.FirstOrDefault(c => c.Id == v).Label ?? v;
            _voice.Items.Add($"Neural: {label}");
            _voiceIds.Add("piper:" + v);
        }
        foreach (var v in VoiceEngine.WindowsVoices())
        {
            _voice.Items.Add($"Windows: {v}");
            _voiceIds.Add("sapi:" + v);
        }
        string effective = VoiceEngine.Resolve(select);
        int i = _voiceIds.IndexOf(effective);
        _voice.SelectedIndex = i >= 0 ? i : (_voice.Items.Count > 0 ? 0 : -1);

        _more.Items.Clear();
        foreach (var c in Catalog.Where(c => !piper.Contains(c.Id))) _more.Items.Add($"{c.Label}  (~{c.Mb} MB)");
        _more.Enabled = _download.Enabled = _more.Items.Count > 0 && PiperSpeaker.EngineInstalled;
        if (_more.Items.Count > 0) _more.SelectedIndex = 0;
        if (!PiperSpeaker.EngineInstalled) _status.Text = "Neural voices need the Piper engine in %AppData%\\Visor\\piper.";
    }

    private async Task DownloadSelected()
    {
        var piper = PiperSpeaker.InstalledVoices();
        var missing = Catalog.Where(c => !piper.Contains(c.Id)).ToList();
        if (_more.SelectedIndex < 0 || _more.SelectedIndex >= missing.Count) return;
        var (id, label, _) = missing[_more.SelectedIndex];
        var parts = id.Split('-');                     // en_GB-alan-medium
        string lang = parts[0], speaker = parts[1], quality = parts[2], family = lang.Split('_')[0];
        string url = $"https://huggingface.co/rhasspy/piper-voices/resolve/main/{family}/{lang}/{speaker}/{quality}/{id}.onnx";
        Directory.CreateDirectory(PiperSpeaker.VoicesDir);
        string model = Path.Combine(PiperSpeaker.VoicesDir, id + ".onnx");

        _download.Enabled = false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await Fetch(http, url + ".json", model + ".json", null);
            await Fetch(http, url, model + ".part", p => _status.Text = $"Downloading {label}: {p:0}%");
            File.Move(model + ".part", model, overwrite: true);
            _status.Text = $"{label} is ready.";
            FillVoices("piper:" + id);
        }
        catch (Exception ex)
        {
            _status.Text = "Download failed: " + ex.Message;
            try { File.Delete(model + ".json"); } catch { }
        }
        finally { _download.Enabled = true; }
    }

    private static async Task Fetch(HttpClient http, string url, string path, Action<double>? progress)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1, done = 0;
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(path);
        var buf = new byte[81920];
        int n, tick = 0;
        while ((n = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n));
            done += n;
            if (progress != null && total > 0 && ++tick % 20 == 0) progress(done * 100.0 / total);
        }
    }
}
