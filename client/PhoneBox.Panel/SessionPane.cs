using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PhoneBox.Panel;

/// <summary>One paired agent session: header + live panel WebView (does not replace siblings).</summary>
public sealed class SessionPane : UserControl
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
    private readonly Label _title = new();
    private readonly PairingStore _store;
    private readonly string _bridgeKey = Guid.NewGuid().ToString();
    private readonly string _deviceId;
    private readonly string _deviceModel;
    private readonly string _version;
    private readonly string _panelRoot;
    private readonly Action _openManualPair;
    private readonly Action<string> _onSelectPc;
    private readonly Action<string> _onForgetPc;
    private readonly Action<SessionPane> _onFocused;

    private AgentClient? _client;
    private AgentStream? _stream;
    private Bridge? _bridge;
    private bool _webReady;
    private PairingStore.Pc _pc;

    public string SessionId => _pc.Id;
    public string SessionName => _pc.Name;
    public bool IsReady => _webReady;

    public SessionPane(
        PairingStore.Pc pc,
        PairingStore store,
        string deviceId,
        string deviceModel,
        string version,
        string panelRoot,
        Action openManualPair,
        Action<string> onSelectPc,
        Action<string> onForgetPc,
        Action<SessionPane> onFocused)
    {
        _pc = pc;
        _store = store;
        _deviceId = deviceId;
        _deviceModel = deviceModel;
        _version = version;
        _panelRoot = panelRoot;
        _openManualPair = openManualPair;
        _onSelectPc = onSelectPc;
        _onForgetPc = onForgetPc;
        _onFocused = onFocused;

        Height = 500;
        MinimumSize = new Size(320, 360);
        BackColor = Color.Black;
        Margin = new Padding(0, 0, 0, 8);

        var header = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Top,
            Height = 32,
            BackColor = Color.FromArgb(28, 28, 32),
            Padding = new Padding(8, 4, 8, 4),
        };
        _title.AutoSize = false;
        _title.Dock = DockStyle.Fill;
        _title.ForeColor = Color.WhiteSmoke;
        _title.TextAlign = ContentAlignment.MiddleLeft;
        _title.Font = new Font("Segoe UI", 9.75f, FontStyle.Bold);
        UpdateTitle();
        header.Controls.Add(_title);
        header.Click += (_, _) => _onFocused(this);
        _title.Click += (_, _) => _onFocused(this);

        Controls.Add(_web);
        Controls.Add(header);
    }

    public void UpdatePc(PairingStore.Pc pc)
    {
        _pc = pc;
        UpdateTitle();
    }

    public void SetFocused(bool focused)
    {
        _title.ForeColor = focused ? Color.White : Color.Gainsboro;
        ((System.Windows.Forms.Panel)_title.Parent!).BackColor = focused
            ? Color.FromArgb(40, 70, 110)
            : Color.FromArgb(28, 28, 32);
    }

    private void UpdateTitle()
    {
        var host = _pc.Hosts.FirstOrDefault() ?? "";
        _title.Text = string.IsNullOrEmpty(host)
            ? _pc.Name
            : $"{_pc.Name}  ·  {host}:{_pc.Port}";
    }

    public async Task StartAsync(string userDataRoot)
    {
        _client = new AgentClient(_deviceId, _deviceModel, _version);
        // Instant bind on UI thread — never sync-probe (that froze Panel open in gtech.62).
        _client.UsePaired(_pc);

        // WebView2 needs a created HWND before EnsureCoreWebView2Async.
        if (!IsHandleCreated) CreateHandle();
        _web.CreateControl();

        // Per-session profile avoids multi-WebView contention on one user-data folder.
        var folder = Path.Combine(userDataRoot, "s-" + SafeFolder(_pc.Id));
        Directory.CreateDirectory(folder);
        var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder).ConfigureAwait(true);
        await _web.EnsureCoreWebView2Async(env).ConfigureAwait(true);
        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsZoomControlEnabled = true;

        core.SetVirtualHostNameToFolderMapping(
            AssetHost, _panelRoot, CoreWebView2HostResourceAccessKind.Allow);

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
            if (!e.IsSuccess || _client is null || !_client.IsConnected) return;
            try
            {
                _ = _web.ExecuteScriptAsync(
                    "window.onAgentStream && window.__phoneboxDesktop && " +
                    "window.dispatchEvent(new Event('phonebox-desktop-ready'))");
            }
            catch { /* ignore */ }
        };
        _web.GotFocus += (_, _) => _onFocused(this);
        _web.Click += (_, _) => _onFocused(this);

        var langs = JsonSerializer.Serialize(new[] { System.Globalization.CultureInfo.CurrentUICulture.Name });
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"window.__phoneboxKey='{_bridgeKey}';window.__phoneboxLanguages={langs};window.__phoneboxDesktop=true;");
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

        var desktopNav = ReadEmbedded("PhoneBox.Panel.DesktopNav.js");
        if (!string.IsNullOrEmpty(desktopNav))
            await core.AddScriptToExecuteOnDocumentCreatedAsync(desktopNav);

        _bridge = new Bridge(
            () => _bridgeKey,
            _store,
            _client,
            _openManualPair,
            _onSelectPc,
            _onForgetPc,
            _version);
        core.AddHostObjectToScript("phoneboxBridge", _bridge);
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            (() => {
              try {
                const h = chrome.webview.hostObjects.sync.phoneboxBridge;
                window.Android = h;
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
                    catch { /* disposed */ }
                });
            }
            catch { /* ignore */ }
        });
        _stream.Start();
        // Pull widget JS/CSS from the agent when Settings › Updates advanced the agent version.
        _ = SyncWwwAndNavigateAsync(refineEndpoint: true);
    }

    private async Task RefineEndpointAsync()
    {
        if (_client is null) return;
        try
        {
            var before = _client.BaseUrl;
            await _client.UsePairedAsync(_pc).ConfigureAwait(true);
            if (!string.Equals(before, _client.BaseUrl, StringComparison.Ordinal))
            {
                _stream?.Stop();
                _stream?.Start();
            }
        }
        catch { /* keep instant bind */ }
    }

    private async Task SyncWwwAndNavigateAsync(bool refineEndpoint)
    {
        if (_client is null || !_webReady || _web.CoreWebView2 is null) return;
        // Paint bundled/local UI first (pre–gtech.75 behavior). Waiting on agent www sync left the
        // WebView blank for a long time and looked like a broken Panel vs the previous build.
        NavigatePanel();
        try
        {
            if (refineEndpoint) await RefineEndpointAsync().ConfigureAwait(true);
            var changed = await PanelWwwSync.TrySyncAsync(_client).ConfigureAwait(true);
            if (!changed) return;
            try
            {
                await _web.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache
                    | CoreWebView2BrowsingDataKinds.CacheStorage).ConfigureAwait(true);
            }
            catch { /* older runtime / profile busy */ }
            NavigatePanel(PanelWwwSync.CurrentStamp());
        }
        catch { /* keep what we already showed */ }
    }

    public void NavigatePanel(string? cacheBust = null)
    {
        if (!_webReady || _web.CoreWebView2 is null) return;
        var q = string.IsNullOrEmpty(cacheBust) ? "" : "?v=" + Uri.EscapeDataString(cacheBust);
        _web.CoreWebView2.Navigate($"https://{AssetHost}/assets/www/index.html{q}");
    }

    public void Reconnect()
    {
        if (_client is null) return;
        _stream?.Stop();
        _client.UsePaired(_pc);
        _stream?.Start();
        _ = SyncWwwAndNavigateAsync(refineEndpoint: true);
    }

    private static string SafeFolder(string id)
    {
        var s = new string(id.Where(c => char.IsAsciiLetterOrDigit(c)).Take(16).ToArray());
        return string.IsNullOrEmpty(s) ? "session" : s.ToLowerInvariant();
    }

    public Task ExecScriptAsync(string script)
    {
        if (!_webReady || _web.CoreWebView2 is null) return Task.CompletedTask;
        return _web.ExecuteScriptAsync(script);
    }

    public void Shutdown()
    {
        _stream?.Dispose();
        _stream = null;
        _client?.Dispose();
        _client = null;
        try { _web.Dispose(); } catch { /* ignore */ }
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
        var client = _client;
        _ = Task.Run(async () =>
        {
            try
            {
                if (client is null || !client.IsConnected)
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
                var (status, ct, bytes) = await client.ProxyAsync(method, pathAndQuery, body, contentType).ConfigureAwait(false);
                if (status is < 100 or > 599 || status is >= 300 and < 400) status = 502;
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
                    catch { /* disposed */ }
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

    private static string? ReadEmbedded(string name)
    {
        try
        {
            var asm = typeof(SessionPane).Assembly;
            using var s = asm.GetManifestResourceStream(name);
            if (s is null) return null;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        catch { return null; }
    }
}
