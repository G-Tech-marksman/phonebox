using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace PhoneBox.Panel;

public sealed class MainForm : Form
{
    private readonly PairingStore _store = new();
    private readonly string _version;
    private readonly string _deviceId;
    private readonly string _deviceModel;
    private readonly FlowLayoutPanel _stack = new();
    private readonly Label _empty;
    private readonly Dictionary<string, SessionPane> _panes = new(StringComparer.OrdinalIgnoreCase);
    private string? _userDataRoot;
    private string? _panelRoot;
    private SessionPane? _focused;
    private bool _ready;

    public MainForm()
    {
        _version = typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "0.9.29";
        _deviceId = DeviceId();
        _deviceModel = DeviceModel();

        Text = "PhoneBox Panel";
        Width = 960;
        Height = 720;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        Icon = LoadIcon();

        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add("Sessions…", null, (_, _) => BeginInvoke(ShowSessionsDialog));
        file.DropDownItems.Add("Backup / Restore…", null, (_, _) => BeginInvoke(() => _ = BackupRestoreAsync()));
        file.DropDownItems.Add("Connect / Pair…", null, (_, _) => BeginInvoke(() => _ = ShowPairDialogAsync()));
        file.DropDownItems.Add("Reconnect all", null, (_, _) => BeginInvoke(ReconnectAll));
        file.DropDownItems.Add("Reload layouts", null, (_, _) => BeginInvoke(() => _ = ReloadAllAsync()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Exit", null, (_, _) => Close());
        var view = new ToolStripMenuItem("View");
        view.DropDownItems.Add("Previous page\tLeft", null, (_, _) =>
            BeginInvoke(() => _ = FocusedOrAllScript("window.onAndroidKey && window.onAndroidKey('prev')")));
        view.DropDownItems.Add("Next page\tRight", null, (_, _) =>
            BeginInvoke(() => _ = FocusedOrAllScript("window.onAndroidKey && window.onAndroidKey('next')")));
        view.DropDownItems.Add("All pages\tO", null, (_, _) =>
            BeginInvoke(() => _ = FocusedOrAllScript(
                "window.onAndroidKey && document.dispatchEvent(new KeyboardEvent('keydown',{key:'o'}))")));
        var help = new ToolStripMenuItem("Help");
        help.DropDownItems.Add("Check for updates…", null, (_, _) =>
        {
            using var dlg = new UpdateDialog();
            dlg.ShowDialog(this);
        });
        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add("About", null, (_, _) =>
            MessageBox.Show(
                "PhoneBox Panel — Windows desk monitor client.\n\n" +
                "Same role as PhoneBox.apk: connects to PhoneBox agents to view and control.\n" +
                "Sessions stack on one screen (show/hide without removing pairing).\n\n" +
                $"Version {PanelUpdater.CurrentVersion}",
                "About PhoneBox Panel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information));
        menu.Items.Add(file);
        menu.Items.Add(view);
        menu.Items.Add(help);
        MainMenuStrip = menu;
        Controls.Add(menu);
        menu.SendToBack();

        _stack.Dock = DockStyle.Fill;
        _stack.AutoScroll = true;
        _stack.FlowDirection = FlowDirection.TopDown;
        _stack.WrapContents = false;
        _stack.BackColor = Color.Black;
        _stack.Padding = new Padding(0);
        _stack.Resize += (_, _) => RelayoutPaneWidths();
        Controls.Add(_stack);

        _empty = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.Gray,
            Font = new Font("Segoe UI", 11f),
            Text = "No sessions shown.\nFile → Sessions… to add or show a pairing.",
            BackColor = Color.Black,
            Visible = false,
        };
        Controls.Add(_empty);
        _empty.BringToFront();

        Load += async (_, _) => await InitAsync();
        FormClosed += (_, _) =>
        {
            foreach (var pane in _panes.Values.ToList())
                pane.Shutdown();
            _panes.Clear();
        };
    }

    private async Task InitAsync()
    {
        try
        {
            _userDataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PhoneBox", "panel-webview");
            Directory.CreateDirectory(_userDataRoot);
            // Touch WebView2 once so a missing runtime fails fast with a clear message.
            _ = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(_userDataRoot, "_boot"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "WebView2 Runtime is required.\nInstall the Evergreen runtime from Microsoft, then relaunch.\n\n" + ex.Message,
                "PhoneBox Panel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        var wwwRoot = WwwAssets.Resolve();
        if (wwwRoot is null)
        {
            MessageBox.Show(
                "Panel UI assets (www) are missing from this build.\n" +
                "Re-download PhoneBoxPanel from the latest release (or the zip that includes www).",
                "PhoneBox Panel",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _panelRoot = EnsureAssetLayout(wwwRoot);
        _ready = true;

        // Finish Load first — modal dialogs / WebView init during Load can freeze the form.
        BeginInvoke(new Action(() => _ = FinishOpenAsync()));
    }

    private async Task FinishOpenAsync()
    {
        try
        {
            await SyncPanesAsync().ConfigureAwait(true);
            if (_store.Pcs.Count == 0)
                ShowSessionsDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Panel failed to open sessions:\n" + ex.Message,
                "PhoneBox Panel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Create panes for shown sessions; tear down hidden/removed ones. Never replaces siblings.</summary>
    private async Task SyncPanesAsync()
    {
        if (!_ready || _userDataRoot is null || _panelRoot is null) return;

        var pcs = _store.Pcs.ToList();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pc in pcs)
        {
            if (!pc.Shown) continue;
            keep.Add(pc.Id);
            if (_panes.TryGetValue(pc.Id, out var existing))
            {
                existing.UpdatePc(pc);
                continue;
            }
            var pane = CreatePane(pc);
            _panes[pc.Id] = pane;
            _stack.Controls.Add(pane);
            try
            {
                await pane.StartAsync(_userDataRoot).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    $"Could not open session “{pc.Name}”:\n{ex.Message}",
                    "PhoneBox Panel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        foreach (var id in _panes.Keys.ToList())
        {
            if (keep.Contains(id)) continue;
            if (_panes.Remove(id, out var pane))
            {
                _stack.Controls.Remove(pane);
                if (ReferenceEquals(_focused, pane)) _focused = null;
                pane.Shutdown();
                pane.Dispose();
            }
        }

        // Keep stack order matching store order (shown only).
        var order = pcs.Where(p => p.Shown).Select(p => p.Id).ToList();
        for (var i = 0; i < order.Count; i++)
        {
            if (_panes.TryGetValue(order[i], out var pane) && _stack.Controls.IndexOf(pane) != i)
                _stack.Controls.SetChildIndex(pane, i);
        }

        RelayoutPaneWidths();
        UpdateEmptyState();
        if (_focused is null && _panes.Count > 0)
            FocusPane(_panes.Values.First().SessionId);
        else
            RefreshFocusChrome();
    }

    private SessionPane CreatePane(PairingStore.Pc pc) => new(
        pc,
        _store,
        _deviceId,
        _deviceModel,
        _version,
        _panelRoot!,
        () => BeginInvoke(() => _ = ShowPairDialogAsync()),
        id => BeginInvoke(() => FocusPane(id)),
        id => BeginInvoke(() => _ = ForgetSessionAsync(id, openIfEmpty: true)),
        pane => BeginInvoke(() => FocusPane(pane.SessionId)));

    private void RelayoutPaneWidths()
    {
        var w = Math.Max(320, _stack.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
        var shown = _panes.Count;
        var h = shown <= 1
            ? Math.Max(400, _stack.ClientSize.Height - 8)
            : Math.Max(400, Math.Min(520, (_stack.ClientSize.Height - 16) / Math.Min(shown, 2)));
        foreach (var pane in _panes.Values)
        {
            pane.Width = w;
            pane.Height = h;
        }
    }

    private void UpdateEmptyState()
    {
        var any = _panes.Count > 0;
        _stack.Visible = any;
        _empty.Visible = !any;
        if (!any) _empty.BringToFront();
    }

    private void FocusPane(string id)
    {
        _store.Select(id);
        if (!_panes.TryGetValue(id, out var pane))
        {
            // Hidden: show it then focus.
            if (_store.SetShown(id, true))
                _ = ShowThenFocusAsync(id);
            return;
        }
        _focused = pane;
        RefreshFocusChrome();
        try
        {
            _stack.ScrollControlIntoView(pane);
            pane.Focus();
        }
        catch { /* ignore */ }
    }

    private async Task ShowThenFocusAsync(string id)
    {
        await SyncPanesAsync().ConfigureAwait(true);
        FocusPane(id);
    }

    private void RefreshFocusChrome()
    {
        foreach (var pane in _panes.Values)
            pane.SetFocused(ReferenceEquals(pane, _focused));
    }

    private async void ShowSessionsDialog()
    {
        using var dlg = new SessionsDialog(
            _store,
            // Claim only — never create WebViews while the modal Sessions dialog is open (that hung Add).
            link => PairAsync(link, reopenOnFailure: false, syncPanes: false),
            id =>
            {
                FocusPane(id);
                return Task.CompletedTask;
            },
            () => ShowPairDialogAsync(reopenOnFailure: false, syncPanes: false),
            // Show/hide only updates the store here; panes sync after the modal closes.
            _ => Task.CompletedTask,
            async id =>
            {
                // Removing a pane under the modal is safe; creating one is not.
                await ForgetSessionAsync(id, openIfEmpty: false).ConfigureAwait(true);
            },
            () => Task.CompletedTask);
        dlg.ShowDialog(this);
        // Start/refresh panes only after the modal closes (WebView2 under ShowDialog hung Add).
        await SyncPanesAsync().ConfigureAwait(true);
    }

    private async Task BackupRestoreAsync()
    {
        using var dlg = new BackupRestoreDialog(_store);
        dlg.ShowDialog(this);
        if (dlg.Restored)
            await SyncPanesAsync().ConfigureAwait(true);
    }

    private async Task ShowPairDialogAsync(bool reopenOnFailure = true, bool syncPanes = true)
    {
        using var dlg = new PairDialog(_store, _store.Active);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (dlg.Outcome == PairDialog.OutcomeKind.UpdateEndpoint)
        {
            var pc = _store.Pcs.FirstOrDefault(p =>
                p.Id.Equals(dlg.UpdatedFingerprint, StringComparison.OrdinalIgnoreCase));
            if (pc is null)
            {
                MessageBox.Show(this, "Updated endpoint, but no session found.", "PhoneBox Panel");
                return;
            }
            if (syncPanes)
            {
                await SyncPanesAsync().ConfigureAwait(true);
                if (_panes.TryGetValue(pc.Id, out var pane))
                    pane.Reconnect();
                FocusPane(pc.Id);
            }
            MessageBox.Show(this,
                $"Host/port updated for “{pc.Name}”.\nNow using {string.Join(", ", pc.Hosts)}:{pc.Port}",
                "PhoneBox Panel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (dlg.Result is null) return;
        var link = dlg.Result;
        var check = MessageBox.Show(
            this,
            $"Add session “{link.Pc}”?\n\nHosts: {string.Join(", ", link.Hosts)}\nPort: {link.Port}\n\nConfirm code (must match Settings):\n{link.Check}",
            "Confirm pairing",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question);
        if (check != DialogResult.OK) return;
        await PairAsync(link, reopenOnFailure, syncPanes).ConfigureAwait(true);
    }

    private async Task PairAsync(PairLink.Link link, bool reopenOnFailure = true, bool syncPanes = true)
    {
        UseWaitCursor = true;
        try
        {
            // Claim off the UI thread so HTTPS timeouts cannot freeze the form.
            var deviceId = _deviceId;
            var deviceModel = _deviceModel;
            var version = _version;
            var pc = await Task.Run(async () =>
            {
                using var claim = new AgentClient(deviceId, deviceModel, version);
                return await claim.ClaimAsync(link).ConfigureAwait(false);
            }).ConfigureAwait(true);
            pc.Shown = true;
            _store.Upsert(pc, makeActive: true);
            if (syncPanes)
            {
                await SyncPanesAsync().ConfigureAwait(true);
                FocusPane(pc.Id);
            }
        }
        catch (Exception ex)
        {
            if (reopenOnFailure)
            {
                MessageBox.Show(this, "Pairing failed:\n" + ex.Message, "PhoneBox Panel",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                await ShowPairDialogAsync(reopenOnFailure: true, syncPanes).ConfigureAwait(true);
            }
            else throw;
        }
        finally { UseWaitCursor = false; }
    }

    private void ReconnectAll()
    {
        foreach (var pane in _panes.Values)
        {
            try { pane.Reconnect(); }
            catch { /* continue others */ }
        }
    }

    private async Task ReloadAllAsync()
    {
        // Soft reload of layouts/config; use Reconnect all to re-sync widget JS from the agent.
        foreach (var pane in _panes.Values)
        {
            try
            {
                await pane.ExecScriptAsync(
                    "window.dispatchEvent(new Event('phonebox-desktop-ready'))").ConfigureAwait(true);
            }
            catch { /* ignore */ }
        }
    }

    private async Task FocusedOrAllScript(string script)
    {
        if (_focused is { IsReady: true })
        {
            await _focused.ExecScriptAsync(script).ConfigureAwait(true);
            return;
        }
        foreach (var pane in _panes.Values)
        {
            try { await pane.ExecScriptAsync(script).ConfigureAwait(true); }
            catch { /* ignore */ }
        }
    }

    private async Task ForgetSessionAsync(string id, bool openIfEmpty = true)
    {
        _store.Forget(id);
        await SyncPanesAsync().ConfigureAwait(true);
        if (openIfEmpty && _panes.Count == 0 && _store.Pcs.Count == 0)
            ShowSessionsDialog();
    }

    private static string EnsureAssetLayout(string wwwDir)
    {
        var norm = wwwDir.Replace('\\', '/').TrimEnd('/');
        if (norm.EndsWith("/assets/www", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(Path.Combine(wwwDir, "..", ".."));

        var localRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneBox", "panel-assets");
        if (norm.StartsWith(localRoot.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && norm.EndsWith("/assets/www", StringComparison.OrdinalIgnoreCase))
            return localRoot;

        var dest = Path.Combine(localRoot, "assets", "www");
        Directory.CreateDirectory(dest);
        foreach (var src in Directory.EnumerateFiles(wwwDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(wwwDir, src);
            var dst = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            if (!File.Exists(dst) || File.GetLastWriteTimeUtc(src) > File.GetLastWriteTimeUtc(dst))
                File.Copy(src, dst, overwrite: true);
        }
        return localRoot;
    }

    private static string DeviceId()
    {
        var seed = Environment.MachineName + "|" + Environment.UserName + "|phonebox-panel";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string DeviceModel()
    {
        var model = $"Windows {Environment.MachineName}";
        var clean = new string(model.Where(c => c is >= ' ' and <= '~').Take(40).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "Windows" : clean;
    }

    private static Icon? LoadIcon()
    {
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "phonebox.ico");
            if (File.Exists(ico)) return new Icon(ico);
        }
        catch { }
        return null;
    }
}
