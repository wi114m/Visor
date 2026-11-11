namespace Visor.Assistant;

/// <summary>Editor for user voice commands: phrases on the left, an ordered list of steps on the right.</summary>
internal sealed class CommandsForm : Form
{
    private static readonly Color Back = Color.FromArgb(24, 26, 31), Field = Color.FromArgb(38, 41, 48), Dim = Color.FromArgb(170, 176, 186);

    private readonly List<VoiceCommand> _commands;
    private readonly Action<List<VoiceCommand>> _save;
    private readonly Action<VoiceCommand> _test;
    private readonly ListBox _list;
    private readonly TextBox _name, _phrases, _reply;
    private readonly CheckBox _enabled;
    private readonly DataGridView _steps;
    private VoiceCommand? _current;
    private bool _loading;

    public CommandsForm(List<VoiceCommand> commands, Action<List<VoiceCommand>> save, Action<VoiceCommand> test)
    {
        // Work on a copy; nothing changes until "Save".
        _commands = System.Text.Json.JsonSerializer.Deserialize<List<VoiceCommand>>(System.Text.Json.JsonSerializer.Serialize(commands)) ?? new();
        _save = save;
        _test = test;

        Text = "Voice commands - Visor";
        Icon = Theme.MakeAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(900, 560);
        ClientSize = new Size(960, 600);
        BackColor = Back;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        // ---- Left: command list
        _list = new ListBox { Location = new Point(16, 16), Size = new Size(230, 480), BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.None, Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left, IntegralHeight = false };
        _list.SelectedIndexChanged += (_, _) => Select(_list.SelectedIndex);
        var add = Button("Add command", new Point(16, 506), 112);
        add.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        add.Click += (_, _) =>
        {
            Commit();
            _commands.Add(new VoiceCommand { Name = "New command", Phrases = { "open something" }, Steps = { new CommandStep() } });
            RefreshList(_commands.Count - 1);
        };
        var remove = Button("Delete", new Point(134, 506), 112);
        remove.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        remove.Click += (_, _) =>
        {
            if (_current == null) return;
            _commands.Remove(_current);
            _current = null;
            RefreshList(Math.Max(0, _list.SelectedIndex - 1));
        };
        Controls.AddRange(new Control[] { _list, add, remove });

        // ---- Right: editor
        int x = 266, w = 676;
        Label Cap(string t, int y) { var l = new Label { Text = t, ForeColor = Dim, AutoSize = true, Location = new Point(x, y) }; Controls.Add(l); return l; }
        Cap("Name", 16);
        _name = new TextBox { Location = new Point(x, 36), Width = 420, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        _enabled = new CheckBox { Text = "Enabled", Location = new Point(x + 440, 37), ForeColor = Color.White, AutoSize = true };
        Cap("Phrases that trigger it, one per line (English, said after \"Jarvis\" or with Ctrl+Alt+J)", 70);
        _phrases = new TextBox { Location = new Point(x, 90), Size = new Size(w, 64), Multiline = true, ScrollBars = ScrollBars.Vertical, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        Cap("Jarvis says (optional)", 164);
        _reply = new TextBox { Location = new Point(x, 184), Width = w, BackColor = Field, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        Cap("Steps, run top to bottom", 218);
        Controls.AddRange(new Control[] { _name, _enabled, _phrases, _reply });

        _steps = new DataGridView
        {
            Location = new Point(x, 238), Size = new Size(w, 214), BackgroundColor = Field, BorderStyle = BorderStyle.None,
            AllowUserToAddRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, EnableHeadersVisualStyles = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, GridColor = Back,
        };
        _steps.DefaultCellStyle.BackColor = Field;
        _steps.DefaultCellStyle.ForeColor = Color.White;
        _steps.DefaultCellStyle.SelectionBackColor = Color.FromArgb(60, 90, 130);
        _steps.ColumnHeadersDefaultCellStyle.BackColor = Back;
        _steps.ColumnHeadersDefaultCellStyle.ForeColor = Dim;
        var typeCol = new DataGridViewComboBoxColumn { HeaderText = "Action", Name = "Type", FillWeight = 22, FlatStyle = FlatStyle.Flat };
        typeCol.Items.AddRange(Enum.GetNames<StepType>());
        _steps.Columns.Add(typeCol);
        _steps.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "What (path, URL, name, key combo, ms, text)", Name = "Value", FillWeight = 58 });
        _steps.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Arguments / times", Name = "Args", FillWeight = 18 });
        // "..." in every row: pick the exact file (exe, picture, video, playlist...) this step should open.
        _steps.Columns.Add(new DataGridViewButtonColumn { HeaderText = "", Name = "Pick", Text = "\u2026", UseColumnTextForButtonValue = true, FillWeight = 6, FlatStyle = FlatStyle.Flat });
        _steps.CellContentClick += (_, e) =>
        {
            if (e.RowIndex < 0 || _steps.Columns[e.ColumnIndex].Name != "Pick") return;
            _steps.CurrentCell = _steps.Rows[e.RowIndex].Cells[1];
            Browse(folder: false);
        };
        Controls.Add(_steps);

        int by = 462;
        var addStep = Button("Add step", new Point(x, by), 96);
        addStep.Click += (_, _) => { _steps.Rows.Add(nameof(StepType.Open), "", ""); };
        var delStep = Button("Remove", new Point(x + 102, by), 80);
        delStep.Click += (_, _) => { foreach (DataGridViewRow r in _steps.SelectedRows) _steps.Rows.Remove(r); };
        var up = Button("↑", new Point(x + 188, by), 36);
        up.Click += (_, _) => MoveRow(-1);
        var down = Button("↓", new Point(x + 230, by), 36);
        down.Click += (_, _) => MoveRow(1);
        var browse = Button("Browse file…", new Point(x + 272, by), 110);
        browse.Click += (_, _) => Browse(folder: false);
        var browseDir = Button("Browse folder…", new Point(x + 388, by), 120);
        browseDir.Click += (_, _) => Browse(folder: true);
        foreach (var b in new[] { addStep, delStep, up, down, browse, browseDir }) b.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

        var help = new Label
        {
            ForeColor = Dim, AutoSize = false, Location = new Point(x, by + 38), Size = new Size(w, 40), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Text = "Open: pick the exact file with \u2026 (it is run/opened itself: exe, picture, video, playlist), a folder, a URL (spotify:, steam://...) or a name like \"Genshin Impact\".  Run: an .exe with arguments.  " +
                   "Media: play_pause, next, prev, mute, volume_up, volume_down.  Keys: e.g. ctrl+alt+t.  Wait: milliseconds.  Say: text.",
        };
        Controls.Add(help);

        var testButton = Button("Test", new Point(ClientSize.Width - 16 - 96 - 8 - 96 - 8 - 96, ClientSize.Height - 46), 96);
        testButton.Click += (_, _) => { Commit(); if (_current != null) _test(_current); };
        var saveButton = Button("Save", new Point(ClientSize.Width - 16 - 96 - 8 - 96, ClientSize.Height - 46), 96);
        saveButton.BackColor = Theme.Accent;
        saveButton.ForeColor = Theme.OnAccent;
        saveButton.Click += (_, _) => { Commit(); _save(_commands); Close(); };
        var cancel = Button("Cancel", new Point(ClientSize.Width - 16 - 96, ClientSize.Height - 46), 96);
        cancel.Click += (_, _) => Close();
        foreach (var b in new[] { testButton, saveButton, cancel }) b.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

        RefreshList(0);
    }

    private Button Button(string text, Point at, int width)
    {
        var b = new Button { Text = text, Location = at, Size = new Size(width, 30), FlatStyle = FlatStyle.Flat, BackColor = Field, ForeColor = Color.White };
        b.FlatAppearance.BorderColor = Color.FromArgb(70, 74, 82);
        Controls.Add(b);
        return b;
    }

    private void RefreshList(int select)
    {
        _loading = true;
        _list.Items.Clear();
        foreach (var c in _commands) _list.Items.Add((c.Enabled ? "" : "(off) ") + c.Name);
        _loading = false;
        if (_commands.Count == 0) { _current = null; LoadCommand(null); return; }
        _list.SelectedIndex = Math.Clamp(select, 0, _commands.Count - 1);
    }

    private void Select(int index)
    {
        if (_loading) return;
        Commit();
        _current = index >= 0 && index < _commands.Count ? _commands[index] : null;
        LoadCommand(_current);
    }

    private void LoadCommand(VoiceCommand? c)
    {
        _loading = true;
        _name.Text = c?.Name ?? "";
        _enabled.Checked = c?.Enabled ?? false;
        _phrases.Text = c == null ? "" : string.Join(Environment.NewLine, c.Phrases);
        _reply.Text = c?.Reply ?? "";
        _steps.Rows.Clear();
        if (c != null) foreach (var s in c.Steps) _steps.Rows.Add(s.Type.ToString(), s.Value, s.Args ?? "");
        foreach (Control ctl in new Control[] { _name, _enabled, _phrases, _reply, _steps }) ctl.Enabled = c != null;
        _loading = false;
    }

    /// <summary>Copies the editor fields back into the selected command.</summary>
    private void Commit()
    {
        if (_current == null || _loading) return;
        _steps.EndEdit();
        _current.Name = string.IsNullOrWhiteSpace(_name.Text) ? "Command" : _name.Text.Trim();
        _current.Enabled = _enabled.Checked;
        _current.Phrases = _phrases.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        _current.Reply = string.IsNullOrWhiteSpace(_reply.Text) ? null : _reply.Text.Trim();
        _current.Steps = _steps.Rows.Cast<DataGridViewRow>().Select(r => new CommandStep
        {
            Type = Enum.TryParse<StepType>(r.Cells[0].Value as string, out var t) ? t : StepType.Open,
            Value = (r.Cells[1].Value as string ?? "").Trim(),
            Args = string.IsNullOrWhiteSpace(r.Cells[2].Value as string) ? null : ((string)r.Cells[2].Value).Trim(),
        }).ToList();
        int i = _commands.IndexOf(_current);
        if (i >= 0 && i < _list.Items.Count)
        {
            _loading = true;
            _list.Items[i] = (_current.Enabled ? "" : "(off) ") + _current.Name;
            _loading = false;
        }
    }

    private void MoveRow(int delta)
    {
        if (_steps.CurrentRow is not { } row) return;
        int from = row.Index, to = from + delta;
        if (to < 0 || to >= _steps.Rows.Count) return;
        _steps.Rows.RemoveAt(from);
        _steps.Rows.Insert(to, row);
        _steps.ClearSelection();
        _steps.Rows[to].Selected = true;
        _steps.CurrentCell = _steps.Rows[to].Cells[0];
    }

    private void Browse(bool folder)
    {
        if (_steps.CurrentRow is not { } row) { _steps.Rows.Add(nameof(StepType.Open), "", ""); row = _steps.Rows[^1]; }
        string? path = null;
        if (folder)
        {
            using var dlg = new FolderBrowserDialog();
            if (dlg.ShowDialog(this) == DialogResult.OK) path = dlg.SelectedPath;
        }
        else
        {
            using var dlg = new OpenFileDialog { Filter = "Programs and files|*.*", Title = "Choose a program or file" };
            if (dlg.ShowDialog(this) == DialogResult.OK) path = dlg.FileName;
        }
        if (path == null) return;
        row.Cells[1].Value = path;
        // Any picked file is opened as itself (Open runs exes too); keep Run if the user chose it for arguments.
        if ((row.Cells[0].Value as string) is not nameof(StepType.Open) and not nameof(StepType.Run)) row.Cells[0].Value = nameof(StepType.Open);
    }
}
