namespace PhoneBox.Panel;

/// <summary>Local Backup / Restore of Panel sessions (panel-client.json).</summary>
internal sealed class BackupRestoreDialog : Form
{
    private readonly PairingStore _store;
    private readonly Label _status = new();

    /// <summary>True when a restore completed successfully.</summary>
    public bool Restored { get; private set; }

    public BackupRestoreDialog(PairingStore store)
    {
        _store = store;
        Text = "Backup / Restore";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(420, 180);
        Font = new Font("Segoe UI", 9.75f);
        ShowInTaskbar = false;

        var intro = new Label
        {
            AutoSize = false,
            Location = new Point(16, 12),
            Size = new Size(388, 48),
            Text =
                "Save or load a local copy of all Panel sessions (hosts, tokens, show/hide). " +
                "Keep backups private — they can reconnect to your agents.",
        };
        Controls.Add(intro);

        var backup = new Button
        {
            Text = "Backup…",
            Location = new Point(16, 72),
            Size = new Size(120, 32),
        };
        backup.Click += (_, _) => DoBackup();
        Controls.Add(backup);

        var restore = new Button
        {
            Text = "Restore…",
            Location = new Point(148, 72),
            Size = new Size(120, 32),
        };
        restore.Click += (_, _) => DoRestore();
        Controls.Add(restore);

        var close = new Button
        {
            Text = "Close",
            DialogResult = DialogResult.Cancel,
            Location = new Point(324, 72),
            Size = new Size(80, 32),
        };
        CancelButton = close;
        Controls.Add(close);

        _status.Location = new Point(16, 120);
        _status.Size = new Size(388, 40);
        _status.ForeColor = Color.DimGray;
        _status.Text = $"Current sessions: {_store.Pcs.Count}";
        Controls.Add(_status);
    }

    private void DoBackup()
    {
        _status.ForeColor = Color.Firebrick;
        using var dlg = new SaveFileDialog
        {
            Title = "Backup Panel sessions",
            Filter = "PhoneBox Panel backup (*.json)|*.json|All files (*.*)|*.*",
            FileName = $"phonebox-panel-sessions-{DateTime.Now:yyyyMMdd-HHmm}.json",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _store.BackupTo(dlg.FileName);
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Backup saved ({_store.Pcs.Count} session(s)).\n{dlg.FileName}";
        }
        catch (Exception ex)
        {
            _status.Text = "Backup failed: " + ex.Message;
        }
    }

    private void DoRestore()
    {
        _status.ForeColor = Color.Firebrick;
        using var dlg = new OpenFileDialog
        {
            Title = "Restore Panel sessions",
            Filter = "PhoneBox Panel backup (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var confirm = MessageBox.Show(
            this,
            "Replace all current Panel sessions with this backup?\n\nCurrent pairings will be overwritten.",
            "Restore sessions",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;
        try
        {
            var n = _store.RestoreFrom(dlg.FileName);
            Restored = true;
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Restored {n} session(s).";
        }
        catch (Exception ex)
        {
            _status.Text = "Restore failed: " + ex.Message;
        }
    }
}
