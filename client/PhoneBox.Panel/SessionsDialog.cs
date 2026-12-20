namespace PhoneBox.Panel;

/// <summary>
/// Manage paired agent sessions: list, switch, remove, and add via paste pairing link
/// (or the full Connect / Pair dialog).
/// </summary>
public sealed class SessionsDialog : Form
{
    private readonly PairingStore _store;
    private readonly ListView _list;
    private readonly TextBox _link;
    private readonly Label _status;
    private readonly Func<PairLink.Link, Task> _pairAsync;
    private readonly Func<string, Task> _switchAsync;
    private readonly Func<Task> _openFullPair;

    public SessionsDialog(
        PairingStore store,
        Func<PairLink.Link, Task> pairAsync,
        Func<string, Task> switchAsync,
        Func<Task> openFullPair)
    {
        _store = store;
        _pairAsync = pairAsync;
        _switchAsync = switchAsync;
        _openFullPair = openFullPair;

        Text = "Sessions";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 420);
        Font = new Font("Segoe UI", 9.75f);

        var intro = new Label
        {
            AutoSize = false,
            Location = new Point(16, 12),
            Size = new Size(528, 36),
            Text = "Paired agents this Panel can switch between. Paste a phonebox://pair link to add one, or use Add with fields…",
        };
        Controls.Add(intro);

        Controls.Add(new Label
        {
            Text = "Paste pairing link",
            Location = new Point(16, 52),
            AutoSize = true,
        });
        _link = new TextBox
        {
            Location = new Point(16, 74),
            Size = new Size(400, 52),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            PlaceholderText = "phonebox://pair?v=1&fp=…&port=1766&h=…&c=…&pc=…",
        };
        Controls.Add(_link);

        var paste = new Button
        {
            Text = "Paste",
            Location = new Point(424, 74),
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
            Location = new Point(488, 74),
            Size = new Size(56, 52),
        };
        addLink.Click += async (_, _) => await AddFromLinkAsync();
        Controls.Add(addLink);

        _list = new ListView
        {
            Location = new Point(16, 140),
            Size = new Size(528, 200),
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        _list.Columns.Add("Name", 180);
        _list.Columns.Add("Host", 220);
        _list.Columns.Add("Port", 60);
        _list.Columns.Add("", 50); // Active
        _list.DoubleClick += async (_, _) => await SwitchSelectedAsync();
        Controls.Add(_list);

        _status = new Label
        {
            Location = new Point(16, 348),
            Size = new Size(360, 24),
            ForeColor = Color.Firebrick,
            Text = "",
        };
        Controls.Add(_status);

        var addFields = new Button
        {
            Text = "Add with fields…",
            Location = new Point(16, 376),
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

        var useBtn = new Button
        {
            Text = "Switch",
            Location = new Point(250, 376),
            Size = new Size(80, 28),
        };
        useBtn.Click += async (_, _) => await SwitchSelectedAsync();
        Controls.Add(useBtn);

        var remove = new Button
        {
            Text = "Remove",
            Location = new Point(338, 376),
            Size = new Size(80, 28),
        };
        remove.Click += async (_, _) => await RemoveSelectedAsync();
        Controls.Add(remove);

        var close = new Button
        {
            Text = "Close",
            DialogResult = DialogResult.Cancel,
            Location = new Point(464, 376),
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
        _list.Items.Clear();
        var activeId = _store.Active?.Id;
        foreach (var pc in _store.Pcs)
        {
            var host = pc.Hosts.FirstOrDefault() ?? "";
            var item = new ListViewItem(pc.Name);
            item.SubItems.Add(host);
            item.SubItems.Add(pc.Port.ToString());
            item.SubItems.Add(pc.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase) ? "●" : "");
            item.Tag = pc.Id;
            if (pc.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase))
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
        Enabled = false;
        try
        {
            await _pairAsync(link).ConfigureAwait(true);
            _link.Text = "";
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Added “{link.Pc}”.";
            RefreshList();
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Pairing failed: " + ex.Message;
        }
        finally
        {
            Enabled = true;
            UseWaitCursor = false;
        }
    }

    private async Task SwitchSelectedAsync()
    {
        _status.Text = "";
        var id = SelectedId();
        if (id is null)
        {
            _status.Text = "Select a session first.";
            return;
        }
        if (_store.Active?.Id.Equals(id, StringComparison.OrdinalIgnoreCase) == true)
        {
            _status.ForeColor = Color.DarkGreen;
            _status.Text = "Already the active session.";
            return;
        }
        if (!_store.Select(id))
        {
            _status.Text = "Session not found.";
            RefreshList();
            return;
        }
        UseWaitCursor = true;
        try
        {
            await _switchAsync(id).ConfigureAwait(true);
            _status.ForeColor = Color.DarkGreen;
            _status.Text = "Switched.";
            RefreshList();
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Switch failed: " + ex.Message;
        }
        finally { UseWaitCursor = false; }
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

        var wasActive = _store.Active?.Id.Equals(id, StringComparison.OrdinalIgnoreCase) == true;
        _store.Forget(id);
        RefreshList();

        if (wasActive && _store.Active is { } next)
        {
            await _switchAsync(next.Id).ConfigureAwait(true);
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Removed. Now using “{next.Name}”.";
            RefreshList();
        }
        else if (wasActive)
        {
            _status.ForeColor = Color.DarkOrange;
            _status.Text = "Removed. No sessions left — use Add to pair.";
        }
        else
        {
            _status.ForeColor = Color.DarkGreen;
            _status.Text = "Removed.";
        }
    }
}
