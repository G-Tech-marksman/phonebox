using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PhoneBox.Panel;

public sealed class MainForm : Form
{
    private const string AssetHost = "appassets.androidplatform.net";
    private const string PanelHeader = "X-PhoneBox-Panel";
    private static readonly HashSet<string> ReadOnlyImages = new(StringComparer.OrdinalIgnoreCase)
    {
        "/agent/api/art", "/agent/api/procs/icon", "/agent/api/controls/radio-logo",
        "/agent/api/apps/icon", "/agent/api/discord/img", "/agent/api/shortcuts/icon",
        "/agent/api/steam/cover", "/agent/api/wallpaper",
    };

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly PairingStore _store = new();
    private readonly string _bridgeKey = Guid.NewGuid().ToString();
    private readonly string _version;
    private readonly string _deviceId;
    private AgentClient _client;
    private AgentStream? _stream;
    private Bridge? _bridge;
    private bool _webReady;

    public MainForm()
    {
        _version = typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "0.9.29";
        _deviceId = DeviceId();
        _client = new AgentClient(_deviceId, DeviceModel(), _version);

        Text = "PhoneBox Panel";
        // Phone landscape aspect (~12×6 design canvas) so left/right widget layout matches Android
        Width = 960;
        Height = 540;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        Icon = LoadIcon();

        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add("Sessions…", null, (_, _) => BeginInvoke(ShowSessionsDialog));
        file.DropDownItems.Add("Connect / Pair…", null, (_, _) => BeginInvoke(() => _ = ShowPairDialogAsync()));
        file.DropDownItems.Add("Reconnect", null, (_, _) => BeginInvoke(() => _ = ReconnectAsync()));
        file.DropDownItems.Add("Reload layout from agent", null, (_, _) =>
            BeginInvoke(() => _ = _web.ExecuteScriptAsync(
                "window.dispatchEvent(new Event('phonebox-desktop-ready'))")));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Exit", null, (_, _) => Close());
        var view = new ToolStripMenuItem("View");
        view.DropDownItems.Add("Previous page\tLeft", null, (_, _) =>
            BeginInvoke(() => _ = _web.ExecuteScriptAsync("window.onAndroidKey && window.onAndroidKey('prev')")));
        view.DropDownItems.Add("Next page\tRight", null, (_, _) =>
            BeginInvoke(() => _ = _web.ExecuteScriptAsync("window.onAndroidKey && window.onAndroidKey('next')")));
        view.DropDownItems.Add("All pages\tO", null, (_, _) =>
            BeginInvoke(() => _ = _web.ExecuteScriptAsync(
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
                "Same role as PhoneBox.apk: connects to a PhoneBox agent to view and control.\n" +
                "This is not the agent EXE (which runs on the PC being monitored).\n\n" +
                $"Version {PanelUpdater.CurrentVersion}",
                "About PhoneBox Panel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information));
        menu.Items.Add(file);
        menu.Items.Add(view);
        menu.Items.Add(help);
        MainMenuStrip = menu;
        Controls.Add(menu);
        Controls.Add(_web);
        menu.SendToBack();

        Load += async (_, _) => await InitAsync();
        FormClosed += (_, _) =>
        {
            _stream?.Dispose();
            _client.Dispose();
        };
    }

    private async Task InitAsync()
    {
        try
        {
            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PhoneBox", "panel-webview");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await _web.EnsureCoreWebView2Async(env);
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

        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsZoomControlEnabled = true;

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

        // Match Android path: https://appassets.androidplatform.net/assets/www/index.html
        var panelRoot = EnsureAssetLayout(wwwRoot);
        core.SetVirtualHostNameToFolderMapping(
            AssetHost, panelRoot, CoreWebView2HostResourceAccessKind.Allow);

        // All + Fetch/XHR: some WebView2 builds do not fire All for window.fetch
        foreach (var ctx in new[]
                 {
                     CoreWebView2WebResourceContext.All,
                     CoreWebView2WebResourceContext.Fetch,
                     CoreWebView2WebResourceContext.XmlHttpRequest,
                 })
            core.AddWebResourceRequestedFilter($"https://{AssetHost}/agent/*", ctx);
        core.WebResourceRequested += OnWebResourceRequested;
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess || !_client.IsConnected) return;
            // After the panel UI loads, ask it to pull /config (quotas, sessions, system, …)
            try
            {
                _ = _web.ExecuteScriptAsync(
                    "window.onAgentStream && window.__phoneboxDesktop && " +
                    "window.dispatchEvent(new Event('phonebox-desktop-ready'))");
            }
            catch { /* ignore */ }
        };

        var langs = JsonSerializer.Serialize(new[] { System.Globalization.CultureInfo.CurrentUICulture.Name });
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"window.__phoneboxKey='{_bridgeKey}';window.__phoneboxLanguages={langs};window.__phoneboxDesktop=true;");
        // SSE from the host → panel (PostWebMessage survives large state frames better than ExecuteScriptAsync)
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            (() => {
              try {
                chrome.webview.addEventListener('message', (e) => {
                  const m = e.data;
                  if (!m || m.type !== 'agent-stream') return;
                  window.onAgentStream && window.onAgentStream(m.event, m.data);
                });
              } catch (err) { console.error('PhoneBox stream bridge', err); }
            })();
            """);
        // Mouse/trackpad page sliding (Android maps mouse→touch; WebView2 does not)
        var desktopNav = ReadEmbedded("PhoneBox.Panel.DesktopNav.js");
        if (!string.IsNullOrEmpty(desktopNav))
            await core.AddScriptToExecuteOnDocumentCreatedAsync(desktopNav);

        _bridge = new Bridge(
            () => _bridgeKey,
            _store,
            _client,
            () => BeginInvoke(() => _ = ShowPairDialogAsync()),
            id => BeginInvoke(() => _ = SwitchPcAsync(id)),
            () => BeginInvoke(() => _ = AfterForgetAsync()),
            _version);
        // Host object → JS shim as window.Android (same name the panel expects)
        core.AddHostObjectToScript("phoneboxBridge", _bridge);
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            (() => {
              try {
                const h = chrome.webview.hostObjects.sync.phoneboxBridge;
                window.Android = h;
                // Route /agent/* through the host bridge. Virtual-host + WebResourceRequested often
                // never returns /api/config, so the panel kept FALLBACK_PAGES instead of the Android layout.
                const origFetch = window.fetch.bind(window);
                window.fetch = async (input, init = {}) => {
                  try {
                    const url = typeof input === 'string' ? input : (input && input.url) || '';
                    const u = new URL(url, location.href);
                    if (u.pathname.startsWith('/agent/')) {
                      const method = (init.method || (typeof input !== 'string' && input.method) || 'GET').toUpperCase();
                      let body = '';
                      if (init.body != null)
                        body = typeof init.body === 'string' ? init.body : await new Response(init.body).text();
                      let ct = '';
                      const hdrs = init.headers;
                      if (hdrs) {
                        if (typeof hdrs.get === 'function') ct = hdrs.get('Content-Type') || hdrs.get('content-type') || '';
                        else ct = hdrs['Content-Type'] || hdrs['content-type'] || '';
                      }
                      const raw = h.agentProxy(window.__phoneboxKey || '', method, u.pathname + u.search, body, ct);
                      const r = JSON.parse(raw);
                      if (r.b64) {
                        const bin = Uint8Array.from(atob(r.body || ''), (c) => c.charCodeAt(0));
                        return new Response(bin, { status: r.status || 200, headers: { 'Content-Type': r.ct || 'application/octet-stream' } });
                      }
                      return new Response(r.body || '', { status: r.status || 200, headers: { 'Content-Type': r.ct || 'application/json' } });
                    }
                  } catch (err) { console.error('PhoneBox agentProxy', err); }
                  return origFetch(input, init);
                };
              } catch (e) { console.error('PhoneBox bridge', e); }
            })();
            """);

        _webReady = true;
        _stream = new AgentStream(_client, (ev, data) =>
        {
            if (!_webReady) return;
            // PostWebMessageAsJson: event name + raw SSE data string (panel JSON.parses data)
            var payload = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["type"] = "agent-stream",
                ["event"] = ev,
                ["data"] = data,
            });
            try
            {
                BeginInvoke(() =>
                {
                    try { _web.CoreWebView2?.PostWebMessageAsJson(payload); }
                    catch { /* webview disposed */ }
                });
            }
            catch { /* ignore */ }
        });

        if (_store.Active is { } pc)
        {
            try
            {
                _client.UsePaired(pc);
                _stream.Start();
                NavigatePanel();
                return;
            }
            catch { /* fall through to sessions */ }
        }
        ShowSessionsDialog();
    }

    private void NavigatePanel()
    {
        // Same URL as Android (no ?device=): AgentClient sends X-PhoneBox-Device from this PC's id.
        // ?device=windows made the page advertise a different id than the proxy actually sent.
        _web.CoreWebView2.Navigate($"https://{AssetHost}/assets/www/index.html");
    }

    private void ShowSessionsDialog()
    {
        using var dlg = new SessionsDialog(
            _store,
            link => PairAsync(link, reopenOnFailure: false),
            SwitchPcAsync,
            () => ShowPairDialogAsync(reopenOnFailure: false));
        dlg.ShowDialog(this);
    }

    private async Task ShowPairDialogAsync(bool reopenOnFailure = true)
    {
        using var dlg = new PairDialog(_store, _store.Active);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (dlg.Outcome == PairDialog.OutcomeKind.UpdateEndpoint)
        {
            var pc = _store.Pcs.FirstOrDefault(p =>
                p.Id.Equals(dlg.UpdatedFingerprint, StringComparison.OrdinalIgnoreCase));
            if (pc is null)
            {
                MessageBox.Show(this, "Updated endpoint, but no active PC found.", "PhoneBox Panel");
                return;
            }
            _store.Select(pc.Id);
            await ReconnectAsync().ConfigureAwait(true);
            MessageBox.Show(this,
                $"Host/port updated for “{pc.Name}”.\nNow using {string.Join(", ", pc.Hosts)}:{pc.Port}",
                "PhoneBox Panel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (dlg.Result is null) return;
        var link = dlg.Result;
        var check = MessageBox.Show(
            this,
            $"Pair with “{link.Pc}”?\n\nHosts: {string.Join(", ", link.Hosts)}\nPort: {link.Port}\n\nConfirm code (must match Settings):\n{link.Check}",
            "Confirm pairing",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question);
        if (check != DialogResult.OK) return;
        await PairAsync(link, reopenOnFailure).ConfigureAwait(true);
    }

    private async Task PairAsync(PairLink.Link link, bool reopenOnFailure = true)
    {
        UseWaitCursor = true;
        try
        {
            _stream?.Stop();
            var pc = await _client.ClaimAsync(link).ConfigureAwait(true);
            _store.Upsert(pc, makeActive: true);
            _stream?.Start();
            if (_webReady) NavigatePanel();
            else MessageBox.Show(this, "Paired. Restart the panel if the UI did not load.", "PhoneBox Panel");
        }
        catch (Exception ex)
        {
            if (reopenOnFailure)
            {
                MessageBox.Show(this, "Pairing failed:\n" + ex.Message, "PhoneBox Panel",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                await ShowPairDialogAsync(reopenOnFailure: true).ConfigureAwait(true);
            }
            else throw;
        }
        finally { UseWaitCursor = false; }
    }

    private async Task ReconnectAsync()
    {
        if (_store.Active is null)
        {
            ShowSessionsDialog();
            return;
        }
        try
        {
            _stream?.Stop();
            _client.UsePaired(_store.Active);
            _stream?.Start();
            if (_webReady) NavigatePanel();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Reconnect failed:\n" + ex.Message, "PhoneBox Panel",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        await Task.CompletedTask;
    }

    private async Task SwitchPcAsync(string id)
    {
        var pc = _store.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (pc is null) return;
        _store.Select(id);
        _stream?.Stop();
        _client.UsePaired(pc);
        _stream?.Start();
        if (_webReady) NavigatePanel();
        await Task.CompletedTask;
    }

    /// <summary>After the panel JS forgets a PC: reconnect to the new active, or open Sessions.</summary>
    private async Task AfterForgetAsync()
    {
        if (_store.Active is { } pc)
        {
            await SwitchPcAsync(pc.Id).ConfigureAwait(true);
            return;
        }
        _stream?.Stop();
        ShowSessionsDialog();
        await Task.CompletedTask;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (!uri.Host.Equals(AssetHost, StringComparison.OrdinalIgnoreCase)) return;
        if (!uri.AbsolutePath.StartsWith("/agent/", StringComparison.OrdinalIgnoreCase)) return;

        var headers = e.Request.Headers;
        var hasPanel = false;
        foreach (var h in headers)
        {
            if (h.Key.Equals(PanelHeader, StringComparison.OrdinalIgnoreCase)) { hasPanel = true; break; }
        }
        var isImageGet = e.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)
            && ReadOnlyImages.Contains(uri.AbsolutePath);
        if (!hasPanel && !isImageGet)
        {
            e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(
                new MemoryStream([]), 403, "Forbidden", "Content-Type: text/plain\r\nCache-Control: no-store");
            return;
        }

        byte[]? body = null;
        string? contentType = null;
        if (e.Request.Content is not null)
        {
            using var ms = new MemoryStream();
            e.Request.Content.CopyTo(ms);
            body = ms.ToArray();
            contentType = headers.Contains("Content-Type") ? headers.GetHeader("Content-Type") : null;
        }

        var pathAndQuery = uri.PathAndQuery;
        var method = e.Request.Method;
        var deferral = e.GetDeferral();
        _ = Task.Run(async () =>
        {
            try
            {
                if (!_client.IsConnected)
                {
                    BeginInvoke(() =>
                    {
                        e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(
                            new MemoryStream(Encoding.UTF8.GetBytes("""{"error":"not paired"}""")),
                            503, "Not Paired", "Content-Type: application/json\r\nCache-Control: no-store");
                        deferral.Complete();
                    });
                    return;
                }
                var (status, ct, bytes) = await _client.ProxyAsync(method, pathAndQuery, body, contentType).ConfigureAwait(false);
                if (status is < 100 or > 599 || status is >= 300 and < 400) status = 502;
                // Trailing CRLF required; expose Content-Type so fetch() sees JSON (loadConfig needs r.config)
                if (string.IsNullOrWhiteSpace(ct) || ct.Contains("octet-stream", StringComparison.OrdinalIgnoreCase))
                {
                    var looksJson = bytes.Length > 0 && (bytes[0] == (byte)'{' || bytes[0] == (byte)'[');
                    if (looksJson) ct = "application/json; charset=utf-8";
                }
                var header = $"Content-Type: {ct}\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\n";
                BeginInvoke(() =>
                {
                    try
                    {
                        e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(
                            new MemoryStream(bytes), status, status < 400 ? "OK" : "Error", header);
                    }
                    catch { /* webview disposed */ }
                    finally { deferral.Complete(); }
                });
            }
            catch (Exception ex)
            {
                var err = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message }));
                BeginInvoke(() =>
                {
                    try
                    {
                        e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(
                            new MemoryStream(err), 502, "Error",
                            "Content-Type: application/json\r\nCache-Control: no-store");
                    }
                    catch { }
                    finally { deferral.Complete(); }
                });
            }
        });
    }

    /// <summary>Ensure virtual-host root has assets/www/… so Android URLs work unchanged.</summary>
    private static string EnsureAssetLayout(string wwwDir)
    {
        var norm = wwwDir.Replace('\\', '/').TrimEnd('/');
        if (norm.EndsWith("/assets/www", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(Path.Combine(wwwDir, "..", ".."));

        // Already under LocalAppData/panel-assets/assets/www from embedded extract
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

    private static string? ReadEmbedded(string name)
    {
        try
        {
            var asm = typeof(MainForm).Assembly;
            using var s = asm.GetManifestResourceStream(name);
            if (s is null) return null;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        catch { return null; }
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
