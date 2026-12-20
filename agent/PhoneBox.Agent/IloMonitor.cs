using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record IloDrive(string? Id, string? Name, string Health);

public sealed record IloCpu(int Sockets, int TotalCores, IReadOnlyDictionary<string, double> TemperaturesC);

public sealed record IloStorage(int TotalDrives, IReadOnlyDictionary<string, int> HealthCounts, IReadOnlyList<IloDrive> Drives);

/// <summary>
/// Snapshot for the iLO widget. Credentials never leave this computer; the phone only sees this payload.
/// Shape matches the common HPE iLO / ilorest metrics JSON (cpu + storage).
/// </summary>
public sealed record IloSnapshot(
    bool Configured,
    bool Available,
    string? Error,
    string? Host,
    IloCpu? Cpu,
    IloStorage? Storage,
    long Updated);

/// <summary>
/// HPE iLO (and compatible BMC) metrics over Redfish for the iLO widget. Polls only while a phone is asking.
/// Address and password stay in Settings › General; they never go to the phone.
/// </summary>
public sealed class IloMonitor(ConfigStore config, ILogger<IloMonitor> log) : BackgroundService
{
    private volatile IloSnapshot _snap = new(false, false, null, null, null, null, 0);
    private long _lastRequest;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Optional for tests: replace the Redfish fetch.</summary>
    internal Func<IloConfig, CancellationToken, Task<IloSnapshot>>? FetchOverride { get; set; }

    public IloSnapshot Snapshot()
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        return _snap;
    }

    public async Task<IloSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (_snap.Updated == 0)
            await Task.WhenAny(RefreshColdAsync(), Task.Delay(2500, ct));
        return _snap;
    }

    private async Task RefreshColdAsync()
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (_snap.Updated == 0)
            {
                try { await RefreshCore(CancellationToken.None); }
                catch (Exception ex) { _snap = UnconfiguredOrError(config.Get().Ilo, ex.Message); }
            }
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRequest) < 45_000)
            {
                try { await Refresh(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _snap = UnconfiguredOrError(config.Get().Ilo, ex.Message);
                }
                await Task.Delay(8_000, ct);
            }
            else await Task.Delay(500, ct);
        }
    }

    private async Task Refresh(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try { await RefreshCore(ct); }
        finally { _gate.Release(); }
    }

    private async Task RefreshCore(CancellationToken ct)
    {
        var ilo = config.Get().Ilo ?? new IloConfig();
        if (!ilo.Enabled || string.IsNullOrWhiteSpace(ilo.Url) || string.IsNullOrWhiteSpace(ilo.Username))
        {
            _snap = new(false, false,
                ilo.Enabled ? "Set the iLO address and username in Settings › General" : "Turn on iLO in Settings › General",
                HostOf(ilo.Url), null, null, Now());
            return;
        }

        if (FetchOverride is not null)
        {
            _snap = await FetchOverride(ilo, ct);
            return;
        }

        try
        {
            _snap = await FetchRedfishAsync(ilo, ct);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "ilo refresh failed");
            _snap = new(true, false, UserError(ex), HostOf(ilo.Url), _snap.Cpu, _snap.Storage, Now());
        }
    }

    private static IloSnapshot UnconfiguredOrError(IloConfig? ilo, string error) =>
        new(ilo is { Enabled: true } && !string.IsNullOrWhiteSpace(ilo.Url), false, error, HostOf(ilo?.Url), null, null, Now());

    /// <summary>Settings › Test with possibly unsaved fields.</summary>
    public static async Task<string> TestAsync(IloConfig body, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body.Url)) return "Enter the iLO address";
            if (string.IsNullOrWhiteSpace(body.Username)) return "Enter the iLO username";
            if (string.IsNullOrWhiteSpace(body.Password)) return "Enter the iLO password";
            var snap = await FetchRedfishAsync(body, ct);
            if (!snap.Available) return snap.Error ?? "No answer from iLO";
            var cores = snap.Cpu?.TotalCores ?? 0;
            var drives = snap.Storage?.TotalDrives ?? 0;
            return $"OK — {snap.Cpu?.Sockets ?? 0} CPU · {cores} cores · {drives} drives";
        }
        catch (Exception ex) { return UserError(ex); }
    }

    internal static async Task<IloSnapshot> FetchRedfishAsync(IloConfig ilo, CancellationToken ct)
    {
        var baseUrl = NormalizeUrl(ilo.Url!);
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = ilo.TrustCertificate
                ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                : null,
            AutomaticDecompression = DecompressionMethods.All,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12), BaseAddress = new Uri(baseUrl) };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox-iLO/1");

        var auth = new Auth(ilo.Username!, ilo.Password ?? "", await OpenSessionAsync(http, ilo.Username!, ilo.Password ?? "", ct));
        try
        {
            var systemPath = await FirstMemberPathAsync(http, auth, "/redfish/v1/Systems", ct) ?? "/redfish/v1/Systems/1";
            var chassisPath = await FirstMemberPathAsync(http, auth, "/redfish/v1/Chassis", ct) ?? "/redfish/v1/Chassis/1";

            var (sockets, cores) = await ReadProcessorsAsync(http, auth, systemPath.TrimEnd('/') + "/Processors", ct);
            var temps = await ReadTemperaturesAsync(http, auth, chassisPath.TrimEnd('/') + "/Thermal", ct);
            var drives = await ReadDrivesAsync(http, auth, systemPath.TrimEnd('/') + "/Storage", chassisPath.TrimEnd('/') + "/Drives", ct);

            var health = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["OK"] = 0, ["Warning"] = 0, ["Critical"] = 0, ["Unknown"] = 0,
            };
            foreach (var d in drives)
            {
                var h = NormalizeHealth(d.Health);
                health[h] = health.GetValueOrDefault(h) + 1;
            }

            return new IloSnapshot(
                Configured: true,
                Available: true,
                Error: null,
                Host: HostOf(baseUrl),
                Cpu: new IloCpu(sockets, cores, temps),
                Storage: new IloStorage(drives.Count, health, drives),
                Updated: Now());
        }
        finally
        {
            if (auth.Token is not null)
                await CloseSessionAsync(http, auth.Token, ct);
        }
    }

    private sealed record Auth(string User, string Pass, string? Token);

    private static async Task<string?> OpenSessionAsync(HttpClient http, string user, string pass, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/redfish/v1/SessionService/Sessions");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { UserName = user, Password = pass }),
                Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            if (res.Headers.TryGetValues("X-Auth-Token", out var vals))
                return vals.FirstOrDefault();
        }
        catch { /* fall back to basic auth */ }
        return null;
    }

    private static async Task CloseSessionAsync(HttpClient http, string token, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, "/redfish/v1/SessionService/Sessions");
            req.Headers.TryAddWithoutValidation("X-Auth-Token", token);
            await http.SendAsync(req, ct);
        }
        catch { /* best-effort logout */ }
    }

    private static void ApplyAuth(HttpRequestMessage req, Auth auth)
    {
        if (!string.IsNullOrEmpty(auth.Token))
            req.Headers.TryAddWithoutValidation("X-Auth-Token", auth.Token);
        else
        {
            var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{auth.User}:{auth.Pass}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
        }
    }

    private static async Task<string?> FirstMemberPathAsync(HttpClient http, Auth auth, string collection, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(http, auth, collection, ct);
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("Members", out var members) || members.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var m in members.EnumerateArray())
        {
            if (m.TryGetProperty("@odata.id", out var id) && id.GetString() is { Length: > 0 } path)
                return path;
        }
        return null;
    }

    private static async Task<(int Sockets, int Cores)> ReadProcessorsAsync(HttpClient http, Auth auth, string path, CancellationToken ct)
    {
        using var coll = await GetJsonAsync(http, auth, path, ct);
        if (coll is null) return (0, 0);
        var sockets = 0;
        var cores = 0;
        if (coll.RootElement.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray())
            {
                JsonDocument? proc = null;
                try
                {
                    if (m.TryGetProperty("TotalCores", out _) || m.TryGetProperty("Socket", out _))
                        proc = JsonDocument.Parse(m.GetRawText());
                    else if (m.TryGetProperty("@odata.id", out var id) && id.GetString() is { } href)
                        proc = await GetJsonAsync(http, auth, href, ct);
                    if (proc is null) continue;
                    sockets++;
                    if (proc.RootElement.TryGetProperty("TotalCores", out var tc) && tc.TryGetInt32(out var n))
                        cores += n;
                }
                finally { proc?.Dispose(); }
            }
        }
        return (sockets, cores);
    }

    private static async Task<Dictionary<string, double>> ReadTemperaturesAsync(HttpClient http, Auth auth, string path, CancellationToken ct)
    {
        var temps = new Dictionary<string, double>(StringComparer.Ordinal);
        using var doc = await GetJsonAsync(http, auth, path, ct);
        if (doc is null || !doc.RootElement.TryGetProperty("Temperatures", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return temps;
        foreach (var sensor in arr.EnumerateArray())
        {
            var name = sensor.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
            if (name.Length == 0 || name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) < 0) continue;
            double? reading = null;
            if (sensor.TryGetProperty("ReadingCelsius", out var rc) && rc.ValueKind == JsonValueKind.Number)
                reading = rc.GetDouble();
            else if (sensor.TryGetProperty("CurrentReading", out var cr) && cr.ValueKind == JsonValueKind.Number)
                reading = cr.GetDouble();
            if (reading is null) continue;
            temps[name] = reading.Value;
        }
        return temps;
    }

    private static async Task<List<IloDrive>> ReadDrivesAsync(HttpClient http, Auth auth, string storagePath, string chassisDrives, CancellationToken ct)
    {
        var drives = new List<IloDrive>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var storage = await GetJsonAsync(http, auth, storagePath, ct);
        if (storage is not null && storage.RootElement.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray())
            {
                var href = m.TryGetProperty("@odata.id", out var id) ? id.GetString() : null;
                using var ctrl = href is null ? null : await GetJsonAsync(http, auth, href, ct);
                if (ctrl is null) continue;
                if (!ctrl.RootElement.TryGetProperty("Drives", out var dlist) || dlist.ValueKind != JsonValueKind.Array) continue;
                foreach (var dref in dlist.EnumerateArray())
                {
                    var dHref = dref.TryGetProperty("@odata.id", out var did) ? did.GetString() : null;
                    if (dHref is null || !seen.Add(dHref)) continue;
                    using var drive = await GetJsonAsync(http, auth, dHref, ct);
                    if (drive is not null) drives.Add(ParseDrive(drive.RootElement));
                }
            }
        }

        if (drives.Count == 0)
        {
            using var chassis = await GetJsonAsync(http, auth, chassisDrives, ct);
            if (chassis is not null && chassis.RootElement.TryGetProperty("Members", out var cMembers) && cMembers.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in cMembers.EnumerateArray())
                {
                    var href = m.TryGetProperty("@odata.id", out var id) ? id.GetString() : null;
                    if (href is null || !seen.Add(href)) continue;
                    using var drive = await GetJsonAsync(http, auth, href, ct);
                    if (drive is not null) drives.Add(ParseDrive(drive.RootElement));
                    else if (m.TryGetProperty("Status", out _)) drives.Add(ParseDrive(m));
                }
            }
        }

        return drives;
    }

    private static IloDrive ParseDrive(JsonElement el)
    {
        var id = el.TryGetProperty("Id", out var i) ? i.GetString() : null;
        var name = el.TryGetProperty("Name", out var n) ? n.GetString() : null;
        var health = "Unknown";
        if (el.TryGetProperty("Status", out var st) && st.ValueKind == JsonValueKind.Object
            && st.TryGetProperty("Health", out var h) && h.GetString() is { Length: > 0 } hs)
            health = NormalizeHealth(hs);
        return new IloDrive(id, name, health);
    }

    internal static string NormalizeHealth(string? health) => health?.Trim() switch
    {
        null or "" => "Unknown",
        var h when h.Equals("OK", StringComparison.OrdinalIgnoreCase) => "OK",
        var h when h.Equals("Warning", StringComparison.OrdinalIgnoreCase) => "Warning",
        var h when h.Equals("Critical", StringComparison.OrdinalIgnoreCase) => "Critical",
        _ => "Unknown",
    };

    private static async Task<JsonDocument?> GetJsonAsync(HttpClient http, Auth auth, string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        ApplyAuth(req, auth);
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    internal static string NormalizeUrl(string url)
    {
        var u = url.Trim().TrimEnd('/');
        if (!u.Contains("://", StringComparison.Ordinal))
            u = "https://" + u;
        return u;
    }

    internal static string? HostOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try { return new Uri(NormalizeUrl(url)).Host; }
        catch { return url.Trim(); }
    }

    private static string UserError(Exception ex) => ex switch
    {
        TaskCanceledException => "iLO did not answer in time",
        HttpRequestException => "Could not reach iLO (check address, TLS, and network)",
        UriFormatException => "Invalid iLO address",
        _ => ex.Message,
    };

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
