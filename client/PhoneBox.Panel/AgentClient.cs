using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Panel;

/// <summary>Pair/claim + authenticated agent HTTP (mirrors Android AgentLink / MainActivity proxy).</summary>
public sealed class AgentClient : IDisposable
{
    private readonly HttpClientHandler _handler;
    private string? _expectedFp;
    private string? _token;
    private string? _baseUrl;
    private string _deviceId;
    private string _deviceModel;
    private string _appVersion;

    public AgentClient(string deviceId, string deviceModel, string appVersion)
    {
        _deviceId = deviceId;
        _deviceModel = deviceModel;
        _appVersion = appVersion;
        _handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = ValidateCert,
            AllowAutoRedirect = false,
        };
        Http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBoxPanel/" + appVersion);
    }

    public HttpClient Http { get; }

    public string? BaseUrl => _baseUrl;
    public string? Token => _token;
    public bool IsConnected => !string.IsNullOrEmpty(_baseUrl) && !string.IsNullOrEmpty(_token);

    /// <summary>
    /// Instant bind — no network. Prefer this on the UI thread (startup must not freeze).
    /// Fork agents speak HTTP+token on the panel port; HTTPS is refined by <see cref="UsePairedAsync"/>.
    /// </summary>
    public void UsePaired(PairingStore.Pc pc)
    {
        _token = pc.Token;
        var host = pc.Hosts.FirstOrDefault() ?? "127.0.0.1";
        _baseUrl = $"http://{host}:{pc.Port}";
        _expectedFp = null;
    }

    /// <summary>
    /// Probe hosts with a short overall budget (does not block the UI for a full HttpClient timeout).
    /// </summary>
    public async Task UsePairedAsync(PairingStore.Pc pc, CancellationToken ct = default)
    {
        _token = pc.Token;
        _baseUrl = null;
        _expectedFp = pc.Id.Length == 64 ? pc.Id.ToLowerInvariant() : null;
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(TimeSpan.FromSeconds(3));
        foreach (var host in pc.Hosts)
        {
            foreach (var scheme in new[] { "https", "http" })
            {
                if (overall.IsCancellationRequested) break;
                var url = $"{scheme}://{host}:{pc.Port}";
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                    probeCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
                    using var probe = new HttpRequestMessage(HttpMethod.Get, url + "/api/status");
                    ApplyPanelHeaders(probe);
                    probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pc.Token);
                    using var resp = await Http.SendAsync(probe, probeCts.Token).ConfigureAwait(false);
                    if ((int)resp.StatusCode is >= 200 and < 500)
                    {
                        _baseUrl = url;
                        if (scheme == "http") _expectedFp = null;
                        return;
                    }
                }
                catch { /* try next */ }
            }
        }
        var fallback = pc.Hosts.FirstOrDefault() ?? "127.0.0.1";
        _baseUrl = $"http://{fallback}:{pc.Port}";
        _expectedFp = null;
    }

    public async Task<PairingStore.Pc> ClaimAsync(PairLink.Link link, CancellationToken ct = default)
    {
        Exception? last = null;
        // HTTP first (fork agents on :1766). Short budgets — never sit on the 60s HttpClient timeout.
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(TimeSpan.FromSeconds(8));
        foreach (var host in link.Hosts)
        {
            foreach (var scheme in new[] { "http", "https" })
            {
                if (overall.IsCancellationRequested) break;
                _expectedFp = scheme == "https" ? link.Fingerprint : null;
                var baseUrl = $"{scheme}://{host}:{link.Port}";
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(3));
                    using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/pair/claim");
                    req.Headers.TryAddWithoutValidation("X-PhoneBox-Model", _deviceModel);
                    req.Content = new StringContent(
                        JsonSerializer.Serialize(new { code = link.Code }),
                        Encoding.UTF8,
                        "application/json");
                    using var resp = await Http.SendAsync(req, attempt.Token).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync(attempt.Token).ConfigureAwait(false);
                    if ((int)resp.StatusCode == 403)
                        throw new InvalidOperationException("Pairing code rejected (expired or already used).");
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Claim failed ({(int)resp.StatusCode}): {Truncate(body)}");
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    var token = root.GetProperty("token").GetString()
                        ?? throw new InvalidOperationException("Claim response missing token");
                    var fp = root.TryGetProperty("fingerprint", out var fpEl) ? fpEl.GetString() : null;
                    if (!string.IsNullOrEmpty(fp) &&
                        !fp.Equals(link.Fingerprint, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Certificate fingerprint mismatch.");
                    var port = root.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var p) ? p : link.Port;
                    var hosts = new List<string>(link.Hosts);
                    if (root.TryGetProperty("hosts", out var hostsEl) && hostsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var h in hostsEl.EnumerateArray())
                        {
                            var s = h.GetString();
                            if (!string.IsNullOrEmpty(s) && PairLink.IsAllowedHost(s) && !hosts.Contains(s))
                                hosts.Add(s);
                        }
                    }
                    hosts = hosts.Take(8).ToList();
                    _token = token;
                    _baseUrl = baseUrl;
                    _expectedFp = scheme == "https" ? link.Fingerprint : null;
                    return new PairingStore.Pc
                    {
                        Id = link.Fingerprint.ToLowerInvariant(),
                        Name = link.Pc,
                        Hosts = hosts,
                        Port = port,
                        Token = token,
                    };
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    last = new TimeoutException($"Timed out reaching {baseUrl} for pairing.");
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase) ||
                        ex.Message.Contains("mismatch", StringComparison.OrdinalIgnoreCase))
                        throw;
                }
            }
        }
        throw last ?? new InvalidOperationException("Unable to reach agent for pairing.");
    }

    public async Task<(int Status, string ContentType, byte[] Body)> ProxyAsync(
        string method,
        string pathAndQuery,
        byte[]? body,
        string? contentType,
        CancellationToken ct = default)
    {
        if (!IsConnected || _baseUrl is null || _token is null)
            throw new InvalidOperationException("Not connected");
        var path = pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery;
        if (path.StartsWith("/agent/", StringComparison.OrdinalIgnoreCase))
            path = path["/agent".Length..];
        using var req = new HttpRequestMessage(new HttpMethod(method), _baseUrl + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        ApplyPanelHeaders(req);
        if (body is { Length: > 0 })
        {
            req.Content = new ByteArrayContent(body);
            if (!string.IsNullOrEmpty(contentType))
                req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }
        else if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            req.Content = new ByteArrayContent([]);
            if (!string.IsNullOrEmpty(contentType))
                req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var ctOut = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        return ((int)resp.StatusCode, ctOut, bytes);
    }

    private void ApplyPanelHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("X-PhoneBox-Panel", "1");
        req.Headers.TryAddWithoutValidation("X-PhoneBox-App", _appVersion);
        req.Headers.TryAddWithoutValidation("X-PhoneBox-Device", _deviceId);
        req.Headers.TryAddWithoutValidation("X-PhoneBox-Model", _deviceModel);
    }

    private bool ValidateCert(HttpRequestMessage request, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (cert is null) return false;
        if (!string.IsNullOrEmpty(_expectedFp))
        {
            var fp = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
            return fp == _expectedFp;
        }
        // Token-authenticated reconnect: accept self-signed agent certs.
        return true;
    }

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";

    public void Dispose()
    {
        Http.Dispose();
        _handler.Dispose();
    }
}
