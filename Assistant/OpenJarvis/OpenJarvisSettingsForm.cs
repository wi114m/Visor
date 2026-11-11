using System.Diagnostics;

namespace Visor.Assistant.OpenJarvis;

/// <summary>Port, engine, model, agent, autostart and paths of the OpenJarvis backend, plus an install check.</summary>
internal sealed class OpenJarvisSettingsForm : Form
{
    private static readonly Color Back = Color.FromArgb(24, 26, 31), Field = Color.FromArgb(38, 41, 48), Dim = Color.FromArgb(170, 176, 186);

    private readonly AppConfig _config;
    private readonly JarvisHost _host;
    private readonly Action _save;
    private readonly TextBox _repo, _uv, _engine, _model;
    private readonly NumericUpDown _port, _toolsPort;
    private readonly ComboBox _agent;
    private readonly CheckBox _autoStart;
    private readonly Label _status;

    public OpenJarvisSettingsForm(AppConfig config, JarvisHost host, Action save)
    {
        _config = config;
        _host = host;
        _save = save;
        var s = config.OpenJarvis;
        s.Normalize();

        Text = "OpenJarvis settings - Visor";
        Icon = Theme.MakeAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(560, 520);
        BackColor = Back;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        int x = 20, w = 520, y = 16;
        void Cap(string t) { Controls.Add(new Label { Text = t, ForeColor = Dim, AutoSize = true, Location = new Point(x, y) }); y += 22; }
        TextBox Box(string value, int width) { var b = new TextBox { Location = new Point(x, y), Width = width, Text = value, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle }; Controls.Add(b); return b; }

        Cap("OpenJarvis folder (empty = the jarvis folder next to Visor)");
        _repo = Box(s.RepoPath, w - 90);
        Browse(_repo, folder: true);
        y += 40;

        Cap("uv.exe (empty = find on PATH; only needed to install)");
        _uv = Box(s.UvPath, w - 90);
        Browse(_uv, folder: false);
        y += 40;

        Cap("Engine and model (tool use needs at least a 3B model, e.g. qwen2.5:3b)");
        _engine = Box(s.Engine, 120);
        _model = new TextBox { Location = new Point(x + 130, y), Width = 220, Text = s.Model, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        Controls.Add(_model);
        y += 40;

        Cap("Agent: orchestrator uses tools (can act on the PC); simple only talks, but answers faster");
        _agent = new ComboBox { Location = new Point(x, y), Width = 180, DropDownStyle = ComboBoxStyle.DropDown, BackColor = Field, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        _agent.Items.AddRange(new object[] { "orchestrator", "simple", "react" });
        _agent.Text = s.Agent;
        Controls.Add(_agent);
        y += 40;

        Cap("Backend port and Visor tool port (both on 127.0.0.1 only)");
        _port = new NumericUpDown { Location = new Point(x, y), Width = 100, Minimum = 1024, Maximum = 65535, Value = s.Port, BackColor = Field, ForeColor = Color.White };
        _toolsPort = new NumericUpDown { Location = new Point(x + 110, y), Width = 100, Minimum = 1024, Maximum = 65535, Value = s.ToolsPort, BackColor = Field, ForeColor = Color.White };
        Controls.Add(_port);
        Controls.Add(_toolsPort);
        y += 40;

        _autoStart = new CheckBox { Text = "Start the backend with Visor (otherwise on the first question; saves memory)", Checked = s.AutoStart, AutoSize = true, Location = new Point(x, y), ForeColor = Color.White };
        Controls.Add(_autoStart);
        y += 36;

        _status = new Label { ForeColor = Dim, AutoSize = false, Location = new Point(x, y), Size = new Size(w, 70) };
        Controls.Add(_status);

        var check = MakeButton("Check", new Point(x, ClientSize.Height - 50), 90);
        check.Click += async (_, _) => await CheckAsync();
        var log = MakeButton("Open log", new Point(x + 100, ClientSize.Height - 50), 100);
        log.Click += (_, _) =>
        {
            if (File.Exists(JarvisHost.LogFile)) Process.Start(new ProcessStartInfo(JarvisHost.LogFile) { UseShellExecute = true });
            else _status.Text = "No log yet: the backend hasn't been started.";
        };
        var saveButton = MakeButton("Save", new Point(ClientSize.Width - 220, ClientSize.Height - 50), 100);
        saveButton.Click += (_, _) => Save();
        var cancel = MakeButton("Cancel", new Point(ClientSize.Width - 110, ClientSize.Height - 50), 90);
        cancel.Click += (_, _) => Close();
        AcceptButton = saveButton;
        CancelButton = cancel;

        Shown += async (_, _) => await CheckAsync();
    }

    private void Browse(TextBox target, bool folder)
    {
        var b = MakeButton("…", new Point(target.Right + 10, target.Top - 1), 70);
        b.Click += (_, _) =>
        {
            if (folder)
            {
                using var dlg = new FolderBrowserDialog { Description = "The OpenJarvis folder (with pyproject.toml)", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.SelectedPath;
            }
            else
            {
                using var dlg = new OpenFileDialog { Filter = "uv.exe|uv.exe|Programs|*.exe" };
                if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.FileName;
            }
        };
    }

    private OpenJarvisSettings Collect()
    {
        var s = new OpenJarvisSettings
        {
            RepoPath = _repo.Text, UvPath = _uv.Text, Engine = _engine.Text.Trim(), Model = _model.Text.Trim(),
            Agent = _agent.Text.Trim(), Port = (int)_port.Value, ToolsPort = (int)_toolsPort.Value, AutoStart = _autoStart.Checked,
        };
        s.Normalize();
        return s;
    }

    private async Task CheckAsync()
    {
        var s = Collect();
        if (JarvisHost.CheckInstall(s) is { } problem) { _status.Text = problem; return; }
        string where = JarvisHost.FindRepo(s)!;
        _status.Text = $"Installed in {where}. " + (await _host.HealthyAsync()
            ? $"The backend is running on port {_config.OpenJarvis.Port}."
            : "The backend isn't running; it starts with the first question" + (s.AutoStart ? " or with Visor." : "."));
    }

    private void Save()
    {
        _config.OpenJarvis = Collect();
        _save();
        _host.Stop(); // the next question starts it with the new settings
        if (_config.OpenJarvis.AutoStart && string.Equals(_config.JarvisBrain, "openjarvis", StringComparison.OrdinalIgnoreCase))
            _host.WarmUp();
        Close();
    }

    private Button MakeButton(string text, Point at, int width)
    {
        var b = new Button { Text = text, Location = at, Size = new Size(width, 30), FlatStyle = FlatStyle.Flat, BackColor = Field, ForeColor = Color.White };
        b.FlatAppearance.BorderColor = Color.FromArgb(70, 74, 82);
        Controls.Add(b);
        return b;
    }
}
