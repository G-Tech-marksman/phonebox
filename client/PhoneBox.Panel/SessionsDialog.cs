namespace PhoneBox.Panel;

/// <summary>
/// Manage paired agent sessions: add/remove, show/hide in the stacked multi-session view,
/// and paste pairing link support. Sessions never replace each other on screen.
/// </summary>
public sealed class SessionsDialog : Form
{
    private readonly PairingStore _store;
    private readonly ListView _list;
    private readonly TextBox _link;
    private readonly Label _status;
    private readonly Func<PairLink.Link, Task> _pairAsync;
    private readonly Func<string, Task> _focusAsync;
    private readonly Func<Task> _openFullPair;
    private readonly Func<string, Task> _onShownChanged;
    private readonly Func<string, Task> _onRemoved;
    private readonly Func<Task> _onStoreMutated;

    public SessionsDialog(
        PairingStore store,
        Func<PairLink.Link, Task> pairAsync,
        Func<string, Task> focusAsync,
        Func<Task> openFullPair,
        Func<string, Task> onShownChanged,
        Func<string, Task> onRemoved,
        Func<Task> onStoreMutated)
    {
        _store = store;
        _pairAsync = pairAsync;
        _focusAsync = focusAsync;
        _openFullPair = openFullPair;
        _onShownChanged = onShownChanged;
        _onRemoved = onRemoved;
        _onStoreMutated = onStoreMutated;

        Text = "Sessions";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(580, 480);
        Font = new Font("Segoe UI", 9.75f);

        var intro = new Label
        {
            AutoSize = false,
            Location = new Point(16, 12),
            Size = new Size(548, 40),
            Text =
                "All shown sessions appear stacked on the main window (nothing replaces another). " +
                "Hide keeps the pairing; Remove forgets it. Paste a phonebox://pair link to add.",
        };
        Controls.Add(intro);

        Controls.Add(new Label
        {
            Text = "Paste pairing link",
            Location = new Point(16, 56),
            AutoSize = true,
        });
        _link = new TextBox
        {
            Location = new Point(16, 78),
            Size = new Size(420, 52),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            PlaceholderText = "phonebox://pair?v=1&fp=…&port=1766&h=…&c=…&pc=…",
        };
        Controls.Add(_link);

        var paste = new Button
        {
            Text = "Paste",
            Location = new Point(444, 78),
            Size = new Size(56, 52),
        };
        paste.Click += (_, _) =>
        {
            try
            {
                if (Clipboard.ContainsText())
                    _link.Text = Clipboard.GetText().Trim();
            }
            catch { /* clipboard busy */ }
        };
        Controls.Add(paste);

        var addLink = new Button
        {
            Text = "Add",
            Location = new Point(508, 78),
            Size = new Size(56, 52),
        };
        addLink.Click += async (_, _) => await AddFromLinkAsync();
        Controls.Add(addLink);

        _list = new ListView
        {
            Location = new Point(16, 144),
            Size = new Size(548, 200),
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        _list.Columns.Add("Name", 170);
        _list.Columns.Add("Host", 200);
        _list.Columns.Add("Port", 50);
        _list.Columns.Add("Visible", 70);
        _list.DoubleClick += async (_, _) => await FocusSelectedAsync();
        Controls.Add(_list);

        _status = new Label
        {
            Location = new Point(16, 352),
            Size = new Size(548, 24),
            ForeColor = Color.Firebrick,
            Text = "",
        };
        Controls.Add(_status);

        var addFields = new Button
        {
            Text = "Add with fields…",
            Location = new Point(16, 388),
            Size = new Size(120, 28),
        };
        addFields.Click += async (_, _) =>
        {
            Hide();
            try { await _openFullPair().ConfigureAwait(true); }
            finally
            {
                Show();
                RefreshList();
            }
        };
        Controls.Add(addFields);

        var showHide = new Button
        {
            Text = "Show / Hide",
            Location = new Point(150, 388),
            Size = new Size(100, 28),
        };
        showHide.Click += async (_, _) => await ToggleShownAsync();
        Controls.Add(showHide);

        var focusBtn = new Button
        {
            Text = "Focus",
            Location = new Point(260, 388),
            Size = new Size(70, 28),
        };
        focusBtn.Click += async (_, _) => await FocusSelectedAsync();
        Controls.Add(focusBtn);

        var remove = new Button
        {
            Text = "Remove",
            Location = new Point(340, 388),
            Size = new Size(80, 28),
        };
        remove.Click += async (_, _) => await RemoveSelectedAsync();
        Controls.Add(remove);

        var backup = new Button
        {
            Text = "Backup / Restore…",
            Location = new Point(16, 428),
            Size = new Size(150, 28),
        };
        backup.Click += async (_, _) => await BackupRestoreAsync();
        Controls.Add(backup);

        var close = new Button
        {
            Text = "Close",
            DialogResult = DialogResult.Cancel,
            Location = new Point(484, 428),
            Size = new Size(80, 28),
        };
        CancelButton = close;
        Controls.Add(close);

        Shown += (_, _) =>
        {
            RefreshList();
            TryPrefillClipboard();
        };
    }

    private void TryPrefillClipboard()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_link.Text)) return;
            if (!Clipboard.ContainsText()) return;
            var t = Clipboard.GetText().Trim();
            if (PairLink.Parse(t) is not null)
                _link.Text = t;
        }
        catch { /* ignore */ }
    }

    private void RefreshList()
    {
        _list.BeginUpdate();
        var selected = SelectedId();
        _list.Items.Clear();
        foreach (var pc in _store.Pcs)
        {
            var host = pc.Hosts.FirstOrDefault() ?? "";
            var item = new ListViewItem(pc.Name);
            item.SubItems.Add(host);
            item.SubItems.Add(pc.Port.ToString());
            item.SubItems.Add(pc.Shown ? "Shown" : "Hidden");
            item.Tag = pc.Id;
            if (selected is not null && pc.Id.Equals(selected, StringComparison.OrdinalIgnoreCase))
                item.Selected = true;
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        if (_list.SelectedItems.Count == 0 && _list.Items.Count > 0)
            _list.Items[0].Selected = true;
    }

    private string? SelectedId()
    {
        if (_list.SelectedItems.Count == 0) return null;
        return _list.SelectedItems[0].Tag as string;
    }

    private async Task AddFromLinkAsync()
    {
        _status.Text = "";
        _status.ForeColor = Color.Firebrick;
        var link = PairLink.Parse(_link.Text);
        if (link is null)
        {
            _status.Text = "Paste a valid phonebox://pair (or https …/pair#…) link.";
            return;
        }

        var check = MessageBox.Show(
            this,
            $"Add session “{link.Pc}”?\n\nHosts: {string.Join(", ", link.Hosts)}\nPort: {link.Port}\n\nConfirm code (must match Settings):\n{link.Check}",
            "Confirm pairing",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question);
        if (check != DialogResult.OK) return;

        UseWaitCursor = true;
        _status.Text = "Pairing…";
        _status.ForeColor = Color.DimGray;
        try
        {
            // Claim only while this modal is open; pane WebViews start after Sessions closes.
            await _pairAsync(link).ConfigureAwait(true);
            _link.Text = "";
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Added “{link.Pc}”. Close this dialog to show it in the stack.";
            RefreshList();
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Pairing failed: " + ex.Message;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private async Task ToggleShownAsync()
    {
        _status.Text = "";
        var id = SelectedId();
        if (id is null)
        {
            _status.Text = "Select a session first.";
            return;
        }
        var pc = _store.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (pc is null)
        {
            RefreshList();
            return;
        }
        var next = !pc.Shown;
        if (!_store.SetShown(id, next))
        {
            _status.Text = "Session not found.";
            RefreshList();
            return;
        }
        await _onShownChanged(id).ConfigureAwait(true);
        _status.ForeColor = Color.DarkGreen;
        _status.Text = next
            ? $"Will show “{pc.Name}” when you close Sessions."
            : $"Hidden “{pc.Name}” (pairing kept). Close Sessions to apply.";
        RefreshList();
    }

    private async Task FocusSelectedAsync()
    {
        _status.Text = "";
        var id = SelectedId();
        if (id is null)
        {
            _status.Text = "Select a session first.";
            return;
        }
        var pc = _store.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (pc is not null && !pc.Shown)
        {
            _store.SetShown(id, true);
            await _onShownChanged(id).ConfigureAwait(true);
        }
        await _focusAsync(id).ConfigureAwait(true);
        _status.ForeColor = Color.DarkGreen;
        _status.Text = "Focused (other sessions stay visible).";
        RefreshList();
    }

    private async Task RemoveSelectedAsync()
    {
        _status.Text = "";
        var id = SelectedId();
        if (id is null)
        {
            _status.Text = "Select a session first.";
            return;
        }
        var pc = _store.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var name = pc?.Name ?? id[..Math.Min(8, id.Length)];
        var confirm = MessageBox.Show(
            this,
            $"Remove session “{name}”?\n\nThis forgets the pairing on this Panel (the agent is unchanged).",
            "Remove session",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;

        await _onRemoved(id).ConfigureAwait(true);
        _status.ForeColor = Color.DarkGreen;
        _status.Text = "Removed.";
        RefreshList();
    }

    private async Task BackupRestoreAsync()
    {
        using var dlg = new BackupRestoreDialog(_store);
        dlg.ShowDialog(this);
        RefreshList();
        if (dlg.Restored)
        {
            await _onStoreMutated().ConfigureAwait(true);
            _status.ForeColor = Color.DarkGreen;
            _status.Text = "Restored — stacked view refreshed.";
        }
    }
}
