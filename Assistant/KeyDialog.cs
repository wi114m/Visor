namespace Visor.Assistant;

/// <summary>Lets the user paste their Claude API key. It's stored encrypted for this Windows user only.</summary>
internal sealed class KeyDialog : Form
{
    private readonly TextBox _key;
    public string? Key { get; private set; }

    public KeyDialog(bool hasKey)
    {
        Text = "Claude API key - Visor";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(460, 178);
        BackColor = Color.FromArgb(28, 30, 36);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10f);
        Icon = Theme.MakeAppIcon();
        TopMost = true;

        var info = new Label
        {
            Text = "Jarvis answers questions with Claude. Paste an API key from the Claude Console.\n" +
                   "It's encrypted for your Windows account and saved in Visor's settings.",
            Location = new Point(16, 14), Size = new Size(428, 44), ForeColor = Color.FromArgb(190, 255, 255, 255),
        };
        var link = new LinkLabel
        {
            Text = "Open the Claude Console", Location = new Point(16, 60), AutoSize = true,
            LinkColor = Theme.Accent, ActiveLinkColor = Theme.Accent,
        };
        link.LinkClicked += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://console.anthropic.com/settings/keys") { UseShellExecute = true }); } catch { }
        };
        _key = new TextBox
        {
            Location = new Point(16, 88), Width = 428, UseSystemPasswordChar = true,
            BackColor = Color.FromArgb(40, 43, 50), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = hasKey ? "A key is saved. Paste a new one to replace it." : "sk-ant-...",
        };
        var save = new Button
        {
            Text = "Save key", Location = new Point(344, 130), Size = new Size(100, 32), FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Accent, ForeColor = Theme.OnAccent, DialogResult = DialogResult.OK,
        };
        save.FlatAppearance.BorderSize = 0;
        save.Click += (_, _) => Key = _key.Text;
        var remove = new Button
        {
            Text = "Remove key", Location = new Point(232, 130), Size = new Size(104, 32), FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White, DialogResult = DialogResult.OK, Visible = hasKey,
        };
        remove.FlatAppearance.BorderColor = Color.FromArgb(80, 255, 255, 255);
        remove.Click += (_, _) => Key = "";

        Controls.AddRange(new Control[] { info, link, _key, save, remove });
        AcceptButton = save;
    }
}
