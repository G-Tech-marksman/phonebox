using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record BmcDrive(
    string Id,
    string Name,
    string? Model,
    string? MediaType,
    string? Protocol,
    string? Health,
    string? State,
    long? CapacityBytes);

public sealed record BmcCpuTemp(string Name, double TempC);

public sealed record BmcMemoryModule(
    string Id,
    string Name,
    string? Health,
    string? State,
    long? CapacityMiB);

public sealed record BmcServerSnap(
    string Id,
    string Name,
    string Vendor,
    string Host,
    int Port,
    bool Ok,
    string? Error,
    string? Model,
    string? PowerState,
    double? CpuTempC,
    string? CpuTempName,
    int? CpuSockets,
    int? CpuCores,
    IReadOnlyList<BmcCpuTemp> CpuTemps,
    int? MemoryGiB,
    string? MemoryHealth,
    IReadOnlyList<BmcMemoryModule> MemoryModules,
    IReadOnlyList<BmcDrive> Drives,
    long Updated);

public sealed record BmcSnapshot(IReadOnlyList<BmcServerSnap> Servers, long Updated);

/// <summary>
/// HP iLO / Dell iDRAC (and other BMCs) over Redfish: CPU, memory size/health, and drive size/type/health for the
/// Servers monitors widgets. Credentials stay in config.json (owner-only file); they are never sent to the phone.
/// BMC TLS is often self-signed, so certificate errors are accepted only for the configured host:port.
/// </summary>
public sealed class BmcMonitor(ConfigStore config, ILogger<BmcMonitor> log) : BackgroundService
{
    public const int MaxServers = 16;
    public const int DefaultPort = 443;
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RefreshWhileWatched = TimeSpan.FromSeconds(12);

    private volatile BmcSnapshot _snap = new([], 0);
    private long _lastRequest;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
    private readonly object _clientsLock = new();

    public BmcSnapshot Snapshot()
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        return _snap;
    }

    public async Task<BmcSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (_snap.Updated == 0)
            await Task.WhenAny(RefreshOnceAsync(), Task.Delay(2500, ct));
        return _snap;
    }

    /// <summary>One-shot probe for Settings › Servers monitors › Test (does not use the cache).</summary>
    public static async Task<object> TestAsync(BmcServerConfig body, CancellationToken ct = default)
    {
        var server = NormalizeProbe(body);
        if (server is null)
            return new { ok = false, error = "Enter a host (and usually a username and password)" };
        try
        {
            using var client = NewClient(server);
            var snap = await FetchServerAsync(client, server, ct);
            return new
            {
                ok = snap.Ok,
                error = snap.Error,
                model = snap.Model,
                powerState = snap.PowerState,
                cpuTempC = snap.CpuTempC,
                cpuTempName = snap.CpuTempName,
                cpuSockets = snap.CpuSockets,
                cpuCores = snap.CpuCores,
                cpuTemps = snap.CpuTemps.Select(t => new { t.Name, t.TempC }).ToList(),
                memoryGiB = snap.MemoryGiB,
                memoryHealth = snap.MemoryHealth,
                memoryModuleCount = snap.MemoryModules.Count,
                memoryHealthCounts = HealthCounts(snap.MemoryModules.Select(m => m.Health)),
                memoryModules = snap.MemoryModules.Select(m => new
                {
                    m.Name,
                    m.Health,
                    m.State,
                    m.CapacityMiB,
                }).ToList(),
                driveCount = snap.Drives.Count,
                healthCounts = HealthCounts(snap.Drives),
                drives = snap.Drives.Select(d => new
                {
                    d.Name,
                    d.Model,
                    d.MediaType,
                    d.Protocol,
                    d.Health,
                    d.State,
                    d.CapacityBytes,
                }).ToList(),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new { ok = false, error = UserError(ex) };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRequest) < 45_000)
            {
                try { await RefreshOnceAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log.LogDebug(ex, "BMC refresh failed");
                }
                await Task.Delay(RefreshWhileWatched, ct);
            }
            else await Task.Delay(500, ct);
        }
    }

    private async Task RefreshOnceAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            var cfg = config.Get().Bmc ?? new BmcConfig();
            var servers = (cfg.Servers ?? []).Where(s => s is { Enabled: true } && !string.IsNullOrWhiteSpace(s.Host)).Take(MaxServers).ToList();
            if (servers.Count == 0)
            {
                PruneClients([]);
                _snap = new([], Now());
                return;
            }

            var tasks = servers.Select(async s =>
            {
                try
                {
                    var client = ClientFor(s);
                    return await FetchServerAsync(client, s, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    return EmptyFail(s, UserError(ex));
                }
            });
            var list = await Task.WhenAll(tasks);
            PruneClients(servers.Select(s => ClientKey(s)));
            _snap = new(list, Now());
        }
        finally
        {
            _gate.Release();
        }
    }

    private HttpClient ClientFor(BmcServerConfig s)
    {
        var key = ClientKey(s);
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(key, out var existing)) return existing;
            var client = NewClient(s);
            _clients[key] = client;
            return client;
        }
    }

    private void PruneClients(IEnumerable<string> keep)
    {
        var set = keep as HashSet<string> ?? keep.ToHashSet(StringComparer.Ordinal);
        lock (_clientsLock)
        {
            foreach (var key in _clients.Keys.ToList())
            {
                if (set.Contains(key)) continue;
                if (_clients.Remove(key, out var c)) c.Dispose();
            }
        }
    }

    private static string ClientKey(BmcServerConfig s) =>
        $"{(s.Id ?? "").Trim()}|{HostOf(s)}|{PortOf(s)}|{(s.Username ?? "").Trim()}|{(s.Password ?? "").Length}";

    private static HttpClient NewClient(BmcServerConfig s)
    {
        var host = HostOf(s);
        var port = PortOf(s);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            // BMC boards almost always use a self-signed or hostname-mismatched cert.
            ServerCertificateCustomValidationCallback = (req, _, _, errors) =>
                AcceptBmcCertificate(req.RequestUri, host, port, errors),
        };
        var client = new HttpClient(handler) { Timeout = HttpTimeout };
        var user = (s.Username ?? "").Trim();
        var pass = s.Password ?? "";
        if (user.Length > 0 || pass.Length > 0)
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("OData-Version", "4.0");
        return client;
    }

    internal static bool AcceptBmcCertificate(Uri? uri, string expectedHost, int expectedPort, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host.Trim('[', ']');
        if (!host.Equals(expectedHost, StringComparison.OrdinalIgnoreCase)) return false;
        var port = uri.IsDefaultPort ? 443 : uri.Port;
        return port == expectedPort;
    }

    private static async Task<BmcServerSnap> FetchServerAsync(HttpClient client, BmcServerConfig s, CancellationToken ct)
    {
        var baseUri = BaseUri(s);
        // Service root proves Redfish + auth; then Systems / Chassis for temp and drives.
        using var rootResp = await client.GetAsync(new Uri(baseUri, "redfish/v1/"), ct);
        if (rootResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return EmptyFail(s, "Login failed (check username and password)");
        if (!rootResp.IsSuccessStatusCode)
            return EmptyFail(s, $"Redfish root HTTP {(int)rootResp.StatusCode}");

        await using var rootStream = await rootResp.Content.ReadAsStreamAsync(ct);
        using var rootDoc = await JsonDocument.ParseAsync(rootStream, cancellationToken: ct);

        string? model = Str(rootDoc.RootElement, "Product", "Name", "Vendor");
        var vendorHint = DetectVendor(s.Vendor, model, rootDoc.RootElement);

        var systems = await FollowCollectionAsync(client, baseUri, rootDoc.RootElement, "Systems", ct);
        var chassis = await FollowCollectionAsync(client, baseUri, rootDoc.RootElement, "Chassis", ct);

        string? power = null;
        string? sysModel = null;
        foreach (var sys in systems.Take(3))
        {
            power ??= Str(sys, "PowerState");
            sysModel ??= Str(sys, "Model", "Name");
        }
        model ??= sysModel;

        var (cpuTemp, cpuName) = await ReadCpuTempAsync(client, baseUri, chassis, systems, ct);
        var cpuTemps = await ReadAllCpuTempsAsync(client, baseUri, chassis, systems, ct);
        if (cpuTemp is null && cpuTemps.Count > 0)
        {
            cpuTemp = cpuTemps[0].TempC;
            cpuName = cpuTemps[0].Name;
        }
        var (sockets, cores) = await ReadProcessorsAsync(client, baseUri, systems, ct);
        var (memoryGiB, memoryHealth, memoryModules) = await ReadMemoryAsync(client, baseUri, systems, ct);
        var drives = await ReadDrivesAsync(client, baseUri, systems, chassis, ct);

        return new BmcServerSnap(
            Id: string.IsNullOrWhiteSpace(s.Id) ? HostOf(s) : s.Id.Trim(),
            Name: DisplayName(s),
            Vendor: vendorHint,
            Host: HostOf(s),
            Port: PortOf(s),
            Ok: true,
            Error: null,
            Model: model,
            PowerState: power,
            CpuTempC: cpuTemp,
            CpuTempName: cpuName,
            CpuSockets: sockets,
            CpuCores: cores,
            CpuTemps: cpuTemps,
            MemoryGiB: memoryGiB,
            MemoryHealth: memoryHealth,
            MemoryModules: memoryModules,
            Drives: drives,
            Updated: Now());
    }

    private static async Task<(double? Temp, string? Name)> ReadCpuTempAsync(
        HttpClient client, Uri baseUri, List<JsonElement> chassis, List<JsonElement> systems, CancellationToken ct)
    {
        // Prefer Chassis Thermal (iLO / iDRAC classic Redfish), then Sensors, then System metrics.
        foreach (var ch in chassis.Take(4))
        {
            var thermal = await GetLinkedAsync(client, baseUri, ch, "Thermal", ct)
                ?? await GetLinkedAsync(client, baseUri, ch, "ThermalSubsystem", ct);
            if (thermal is { } t)
            {
                var hit = PickCpuTemp(t);
                if (hit.Temp is not null) return hit;
            }
            var sensors = await GetLinkedAsync(client, baseUri, ch, "Sensors", ct);
            if (sensors is { } sen)
            {
                var hit = PickCpuTempFromSensors(sen);
                if (hit.Temp is not null) return hit;
            }
        }
        foreach (var sys in systems.Take(2))
        {
            var metrics = await GetLinkedAsync(client, baseUri, sys, "Metrics", ct);
            if (metrics is { } m)
            {
                var t = Num(m, "CPUTemperatureCelsius", "CpuTemperatureCelsius", "TemperatureCelsius");
                if (t is not null) return (t, "CPU");
            }
        }
        return (null, null);
    }

    /// <summary>All CPU-like temperature sensors (iLO often has one per socket: "01-CPU 1", "02-CPU 2").</summary>
    private static async Task<IReadOnlyList<BmcCpuTemp>> ReadAllCpuTempsAsync(
        HttpClient client, Uri baseUri, List<JsonElement> chassis, List<JsonElement> systems, CancellationToken ct)
    {
        var found = new Dictionary<string, BmcCpuTemp>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name, double? reading)
        {
            if (reading is null || double.IsNaN(reading.Value) || string.IsNullOrWhiteSpace(name)) return;
            if (CpuTempScore(name, null) <= 0) return;
            found[name] = new BmcCpuTemp(name, reading.Value);
        }

        foreach (var ch in chassis.Take(4))
        {
            var thermal = await GetLinkedAsync(client, baseUri, ch, "Thermal", ct)
                ?? await GetLinkedAsync(client, baseUri, ch, "ThermalSubsystem", ct);
            if (thermal is { } t && t.TryGetProperty("Temperatures", out var temps) && temps.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in temps.EnumerateArray())
                {
                    var name = Str(el, "Name", "MemberId", "PhysicalContext");
                    var reading = Num(el, "ReadingCelsius", "Reading");
                    var status = StatusHealth(el);
                    if (status is "Absent" or "Disabled") continue;
                    if (CpuTempScore(name ?? "", Str(el, "PhysicalContext")) <= 0) continue;
                    Add(name, reading);
                }
            }
            var sen = await GetLinkedAsync(client, baseUri, ch, "Sensors", ct);
            if (sen is { } sensors)
            {
                foreach (var (n, v) in EnumerateSensorCpuTemps(sensors))
                    Add(n, v);
            }
        }
        foreach (var sys in systems.Take(3))
        {
            var metrics = await GetLinkedAsync(client, baseUri, sys, "Metrics", ct);
            if (metrics is { } m)
            {
                var t = Num(m, "CPUTemperatureCelsius", "CpuTemperatureCelsius", "TemperatureCelsius");
                if (t is not null) Add("CPU", t);
            }
        }
        return found.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<(string Name, double Temp)> EnumerateSensorCpuTemps(JsonElement sensors)
    {
        var list = new List<JsonElement>();
        if (sensors.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray())
                if (m.ValueKind == JsonValueKind.Object) list.Add(m);
        }
        else if (sensors.ValueKind == JsonValueKind.Object)
            list.Add(sensors);

        foreach (var s in list)
        {
            var name = Str(s, "Name", "Id", "PhysicalContext") ?? "";
            var reading = Num(s, "Reading", "ReadingCelsius");
            var unit = Str(s, "ReadingUnits", "Units");
            if (reading is null) continue;
            if (unit is not null && !unit.Contains("Cel", StringComparison.OrdinalIgnoreCase)
                && !unit.Contains("°", StringComparison.Ordinal) && !unit.Equals("C", StringComparison.OrdinalIgnoreCase))
                continue;
            if (CpuTempScore(name, Str(s, "PhysicalContext")) <= 0) continue;
            yield return (name, reading.Value);
        }
    }

    private static async Task<(int? Sockets, int? Cores)> ReadProcessorsAsync(
        HttpClient client, Uri baseUri, List<JsonElement> systems, CancellationToken ct)
    {
        var sockets = 0;
        var cores = 0;
        foreach (var sys in systems.Take(3))
        {
            var procs = await GetLinkedAsync(client, baseUri, sys, "Processors", ct);
            if (procs is null) continue;
            if (!procs.Value.TryGetProperty("Members", out var members) || members.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var m in members.EnumerateArray())
            {
                JsonElement? proc = m.ValueKind == JsonValueKind.Object ? m : null;
                if (proc is { } p0 && !p0.TryGetProperty("TotalCores", out _)
                    && p0.TryGetProperty("@odata.id", out var id) && id.GetString() is { Length: > 0 } href)
                    proc = await GetJsonAsync(client, Resolve(baseUri, href), ct);
                if (proc is not { } p) continue;
                sockets++;
                if (Num(p, "TotalCores") is { } n)
                    cores += (int)n;
            }
        }
        return sockets > 0 ? (sockets, cores) : (null, null);
    }

    /// <summary>
    /// System MemorySummary (total GiB + health rollup) plus present DIMMs under Systems/*/Memory.
    /// HPE may omit Status on a failed DIMM and only set Oem.Hpe.DIMMStatus.
    /// </summary>
    private static async Task<(int? MemoryGiB, string? Health, IReadOnlyList<BmcMemoryModule> Modules)> ReadMemoryAsync(
        HttpClient client, Uri baseUri, List<JsonElement> systems, CancellationToken ct)
    {
        int? totalGiB = null;
        string? summaryHealth = null;
        var modules = new Dictionary<string, BmcMemoryModule>(StringComparer.OrdinalIgnoreCase);

        foreach (var sys in systems.Take(3))
        {
            if (sys.TryGetProperty("MemorySummary", out var summary) && summary.ValueKind == JsonValueKind.Object)
            {
                var gib = Num(summary, "TotalSystemMemoryGiB", "TotalSystemPersistentMemoryGiB");
                if (gib is > 0) totalGiB ??= (int)Math.Round(gib.Value);
                summaryHealth ??= StatusHealth(summary)
                    ?? (summary.TryGetProperty("Status", out var st) && st.ValueKind == JsonValueKind.Object
                        ? Str(st, "HealthRollup", "HealthRollUp", "Health")
                        : null);
            }

            // Oem.Hpe.AggregateHealthStatus.Memory on some iLO builds.
            if (summaryHealth is null && sys.TryGetProperty("Oem", out var oem) && oem.ValueKind == JsonValueKind.Object)
            {
                foreach (var brand in new[] { "Hpe", "Hp", "HPE", "HP" })
                {
                    if (!oem.TryGetProperty(brand, out var hpe) || hpe.ValueKind != JsonValueKind.Object) continue;
                    if (hpe.TryGetProperty("AggregateHealthStatus", out var agg) && agg.ValueKind == JsonValueKind.Object
                        && agg.TryGetProperty("Memory", out var memAgg))
                    {
                        summaryHealth = StatusHealth(memAgg)
                            ?? (memAgg.ValueKind == JsonValueKind.Object && memAgg.TryGetProperty("Status", out var ms)
                                ? Str(ms, "Health", "HealthRollup", "HealthRollUp")
                                : null);
                        if (summaryHealth is not null) break;
                    }
                }
            }

            var memCol = await GetLinkedAsync(client, baseUri, sys, "Memory", ct);
            if (memCol is null) continue;
            if (!memCol.Value.TryGetProperty("Members", out var members) || members.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var m in members.EnumerateArray().Take(64))
            {
                JsonElement? mod = m.ValueKind == JsonValueKind.Object ? m : null;
                var href = ODataId(m);
                if (href is not null && (mod is null || !mod.Value.TryGetProperty("CapacityMiB", out _)))
                    mod = await GetJsonAsync(client, Resolve(baseUri, href), ct);
                if (mod is not { } dimm) continue;
                AddMemoryModule(modules, dimm);
            }
        }

        if (totalGiB is null && modules.Count > 0)
        {
            var sumMiB = modules.Values.Sum(x => x.CapacityMiB ?? 0);
            if (sumMiB > 0) totalGiB = (int)Math.Max(1, Math.Round(sumMiB / 1024d));
        }

        var moduleHealth = WorstHealth(modules.Values.Select(x => x.Health));
        var health = WorseHealth(summaryHealth, moduleHealth);
        var list = modules.Values
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
        return (totalGiB, health, list);
    }

    private static void AddMemoryModule(Dictionary<string, BmcMemoryModule> modules, JsonElement d)
    {
        var hpeStatus = OemHpeDimmStatus(d);
        if (string.Equals(hpeStatus, "NotPresent", StringComparison.OrdinalIgnoreCase)) return;
        var state = StatusState(d);
        // Empty / absent slots — skip unless HPE DIMMStatus says the module is present.
        if (hpeStatus is null
            && (string.Equals(state, "Absent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "Disabled", StringComparison.OrdinalIgnoreCase)))
            return;

        var health = StatusHealth(d) ?? MapHpeDimmStatus(hpeStatus);
        var id = Str(d, "Id", "SerialNumber", "Name", "DeviceLocator") ?? Guid.NewGuid().ToString("n");
        var name = Str(d, "DeviceLocator", "Name", "Id") ?? id;
        long? cap = null;
        var mib = Num(d, "CapacityMiB", "VolatileSizeMiB", "SizeMiB");
        if (mib is > 0) cap = (long)mib.Value;
        modules[id] = new BmcMemoryModule(id, name, health, state ?? hpeStatus, cap);
    }

    private static string? OemHpeDimmStatus(JsonElement d)
    {
        if (!d.TryGetProperty("Oem", out var oem) || oem.ValueKind != JsonValueKind.Object) return null;
        foreach (var brand in new[] { "Hpe", "Hp", "HPE", "HP" })
        {
            if (!oem.TryGetProperty(brand, out var hpe) || hpe.ValueKind != JsonValueKind.Object) continue;
            var s = Str(hpe, "DIMMStatus", "DimmStatus");
            if (s is not null) return s;
        }
        return null;
    }

    private static string? MapHpeDimmStatus(string? status) => status?.Trim() switch
    {
        null or "" => null,
        "GoodInUse" or "GoodPartiallyInUse" or "PresentSpare" => "OK",
        "PresentUnused" or "AddedButUnused" or "UpgradedButUnused" => "Warning",
        "Degraded" or "MapOutConfiguration" or "ExpectedButMissing" or "DoesNotMatch"
            or "NotSupported" or "ConfigurationError" or "Other" => "Critical",
        "Unknown" or "Null" => null,
        _ => null,
    };

    private static string? WorstHealth(IEnumerable<string?> healths)
    {
        string? worst = null;
        foreach (var h in healths)
            worst = WorseHealth(worst, h);
        return worst;
    }

    private static string? WorseHealth(string? a, string? b)
    {
        static int Rank(string? h) => StringComparer.OrdinalIgnoreCase.Equals(h, "Critical") ? 3
            : StringComparer.OrdinalIgnoreCase.Equals(h, "Warning") ? 2
            : StringComparer.OrdinalIgnoreCase.Equals(h, "OK") ? 1
            : 0;
        return Rank(b) > Rank(a) ? b : a;
    }

    private static Dictionary<string, int> HealthCounts(IReadOnlyList<BmcDrive> drives) =>
        HealthCounts(drives.Select(d => d.Health));

    private static Dictionary<string, int> HealthCounts(IEnumerable<string?> healths)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["OK"] = 0, ["Warning"] = 0, ["Critical"] = 0, ["Unknown"] = 0,
        };
        foreach (var health in healths)
        {
            var h = (health ?? "").Trim() switch
            {
                var x when x.Equals("OK", StringComparison.OrdinalIgnoreCase) => "OK",
                var x when x.Equals("Warning", StringComparison.OrdinalIgnoreCase) => "Warning",
                var x when x.Equals("Critical", StringComparison.OrdinalIgnoreCase) => "Critical",
                _ => "Unknown",
            };
            map[h] = map.GetValueOrDefault(h) + 1;
        }
        return map;
    }

    private static (double? Temp, string? Name) PickCpuTemp(JsonElement thermal)
    {
        if (!thermal.TryGetProperty("Temperatures", out var temps) || temps.ValueKind != JsonValueKind.Array)
            return (null, null);
        BmcTempCand? best = null;
        foreach (var t in temps.EnumerateArray())
        {
            var name = Str(t, "Name", "MemberId", "PhysicalContext") ?? "";
            var reading = Num(t, "ReadingCelsius", "Reading");
            if (reading is null || double.IsNaN(reading.Value)) continue;
            var status = StatusHealth(t);
            if (status is "Absent" or "Disabled") continue;
            var score = CpuTempScore(name, Str(t, "PhysicalContext"));
            if (score <= 0) continue;
            if (best is null || score > best.Score)
                best = new BmcTempCand(score, reading.Value, name);
        }
        return best is null ? (null, null) : (best.Temp, best.Name);
    }

    private static (double? Temp, string? Name) PickCpuTempFromSensors(JsonElement sensors)
    {
        // Collection: Members → @odata.id, or inline sensor objects.
        var list = new List<JsonElement>();
        if (sensors.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray())
                if (m.ValueKind == JsonValueKind.Object) list.Add(m);
        }
        else if (sensors.ValueKind == JsonValueKind.Object)
            list.Add(sensors);

        BmcTempCand? best = null;
        foreach (var s in list)
        {
            var name = Str(s, "Name", "Id", "PhysicalContext") ?? "";
            var reading = Num(s, "Reading", "ReadingCelsius");
            var unit = Str(s, "ReadingUnits", "Units");
            if (reading is null) continue;
            // Skip non-temperature sensors when units are present.
            if (unit is not null && !unit.Contains("Cel", StringComparison.OrdinalIgnoreCase)
                && !unit.Contains("°", StringComparison.Ordinal) && !unit.Equals("C", StringComparison.OrdinalIgnoreCase))
                continue;
            var score = CpuTempScore(name, Str(s, "PhysicalContext"));
            if (score <= 0) continue;
            if (best is null || score > best.Score)
                best = new BmcTempCand(score, reading.Value, name);
        }
        return best is null ? (null, null) : (best.Temp, best.Name);
    }

    private static int CpuTempScore(string name, string? context)
    {
        var blob = $"{name} {context}".ToLowerInvariant();
        if (blob.Contains("inlet") || blob.Contains("exhaust") || blob.Contains("ambient") || blob.Contains("chassis")
            || blob.Contains("psu") || blob.Contains("power supply") || blob.Contains("dimm") || blob.Contains("hdd")
            || blob.Contains("disk") || blob.Contains("nvme") || blob.Contains("raid"))
            return 0;
        if (blob.Contains("cpu") || blob.Contains("processor") || blob.Contains("soc"))
            return blob.Contains("temp") || context is not null ? 100 : 80;
        if (context is not null && context.Contains("CPU", StringComparison.OrdinalIgnoreCase)) return 90;
        return 0;
    }

    private static async Task<IReadOnlyList<BmcDrive>> ReadDrivesAsync(
        HttpClient client, Uri baseUri, List<JsonElement> systems, List<JsonElement> chassis, CancellationToken ct)
    {
        var drives = new Dictionary<string, BmcDrive>(StringComparer.OrdinalIgnoreCase);

        foreach (var sys in systems.Take(3))
        {
            // Standard Redfish Storage (iLO 6 / iDRAC / some iLO 5 firmware).
            var storage = await GetLinkedAsync(client, baseUri, sys, "Storage", ct);
            if (storage is not null)
                await CollectDrivesFromStorageAsync(client, baseUri, storage.Value, drives, ct);

            // HPE iLO 4/5 Smart Storage: physical disks live under ArrayControllers/*/DiskDrives
            // (the iLO UI "Drives" page). Standard Systems/*/Storage often has no Drives members.
            await CollectHpeSmartStorageDrivesAsync(client, baseUri, sys, drives, ct);
        }

        foreach (var ch in chassis.Take(4))
        {
            // Some iDRAC / chassis builds expose drives under Chassis.Links.Drives or Chassis/Drives.
            if (ch.TryGetProperty("Links", out var links) && links.ValueKind == JsonValueKind.Object
                && links.TryGetProperty("Drives", out var driveLinks) && driveLinks.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in driveLinks.EnumerateArray().Take(32))
                {
                    var uri = ODataId(link) ?? (link.ValueKind == JsonValueKind.String ? link.GetString() : null);
                    if (uri is null) continue;
                    var driveEl = await GetJsonAsync(client, Resolve(baseUri, uri), ct);
                    if (driveEl is { } d) AddDrive(drives, d);
                }
            }
            var chassisDrives = await GetLinkedAsync(client, baseUri, ch, "Drives", ct);
            if (chassisDrives is not null)
                await CollectMembersAsDrivesAsync(client, baseUri, chassisDrives.Value, drives, ct);
        }

        return drives.Values
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
    }

    /// <summary>
    /// HPE iLO Smart Storage physical drives:
    /// <c>/redfish/v1/Systems/{id}/SmartStorage/ArrayControllers/{n}/DiskDrives</c>
    /// (also UnconfiguredDrives). Linked from System.SmartStorage or System.Oem.Hpe.Links.
    /// </summary>
    private static async Task CollectHpeSmartStorageDrivesAsync(
        HttpClient client, Uri baseUri, JsonElement system, Dictionary<string, BmcDrive> drives, CancellationToken ct)
    {
        var controllerUris = new List<string>();

        var smart = await GetLinkedAsync(client, baseUri, system, "SmartStorage", ct);
        if (smart is null && system.TryGetProperty("Oem", out var oem) && oem.ValueKind == JsonValueKind.Object)
        {
            foreach (var brand in new[] { "Hpe", "Hp", "HPE", "HP" })
            {
                if (!oem.TryGetProperty(brand, out var hpe) || hpe.ValueKind != JsonValueKind.Object) continue;
                smart = await GetLinkedAsync(client, baseUri, hpe, "SmartStorage", ct);
                if (smart is null && hpe.TryGetProperty("Links", out var oemLinks) && oemLinks.ValueKind == JsonValueKind.Object)
                    smart = await GetLinkedAsync(client, baseUri, oemLinks, "SmartStorage", ct);
                if (smart is not null) break;
            }
        }

        // Absolute fallback from the system URI (iLO always uses Systems/1/SmartStorage/…).
        if (smart is null)
        {
            var sysId = ODataId(system);
            if (sysId is not null)
            {
                var smartUri = sysId.TrimEnd('/') + "/SmartStorage";
                smart = await GetJsonAsync(client, Resolve(baseUri, smartUri), ct);
            }
        }
        if (smart is null) return;

        var controllers = await GetLinkedAsync(client, baseUri, smart.Value, "ArrayControllers", ct);
        if (controllers is null && smart.Value.TryGetProperty("Links", out var smartLinks) && smartLinks.ValueKind == JsonValueKind.Object)
            controllers = await GetLinkedAsync(client, baseUri, smartLinks, "ArrayControllers", ct);
        if (controllers is null)
        {
            var smartId = ODataId(smart.Value) ?? (ODataId(system)?.TrimEnd('/') + "/SmartStorage");
            if (smartId is not null)
                controllers = await GetJsonAsync(client, Resolve(baseUri, smartId.TrimEnd('/') + "/ArrayControllers"), ct);
        }
        if (controllers is null) return;

        if (controllers.Value.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray().Take(16))
            {
                var href = ODataId(m);
                if (href is not null) controllerUris.Add(href);
            }
        }

        foreach (var ctrlUri in controllerUris.Distinct(StringComparer.OrdinalIgnoreCase).Take(16))
        {
            var ctrl = await GetJsonAsync(client, Resolve(baseUri, ctrlUri), ct);
            if (ctrl is null) continue;

            foreach (var leaf in new[] { "DiskDrives", "UnconfiguredDrives", "PhysicalDrives" })
            {
                var col = await GetLinkedAsync(client, baseUri, ctrl.Value, leaf, ct);
                if (col is null && ctrl.Value.TryGetProperty("Links", out var ctrlLinks) && ctrlLinks.ValueKind == JsonValueKind.Object)
                    col = await GetLinkedAsync(client, baseUri, ctrlLinks, leaf, ct)
                        ?? await GetLinkedAsync(client, baseUri, ctrlLinks, "PhysicalDrives", ct);
                if (col is null)
                    col = await GetJsonAsync(client, Resolve(baseUri, ctrlUri.TrimEnd('/') + "/" + leaf), ct);
                if (col is not null)
                    await CollectMembersAsDrivesAsync(client, baseUri, col.Value, drives, ct);
            }
        }
    }

    private static async Task CollectMembersAsDrivesAsync(
        HttpClient client, Uri baseUri, JsonElement collection, Dictionary<string, BmcDrive> drives, CancellationToken ct)
    {
        if (collection.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray().Take(64))
            {
                var href = ODataId(m);
                if (href is null)
                {
                    if (m.ValueKind == JsonValueKind.Object) AddDrive(drives, m);
                    continue;
                }
                var el = await GetJsonAsync(client, Resolve(baseUri, href), ct);
                if (el is { } d) AddDrive(drives, d);
            }
            return;
        }
        // Single drive resource mistaken for a collection.
        if (collection.TryGetProperty("Id", out _) || collection.TryGetProperty("CapacityMiB", out _)
            || collection.TryGetProperty("CapacityBytes", out _) || collection.TryGetProperty("MediaType", out _))
            AddDrive(drives, collection);
    }

    private static async Task CollectDrivesFromStorageAsync(
        HttpClient client, Uri baseUri, JsonElement storage, Dictionary<string, BmcDrive> drives, CancellationToken ct)
    {
        // Storage may be a collection (Members) or a single Storage resource with Drives / StorageControllers.
        var resources = new List<JsonElement>();
        if (storage.TryGetProperty("Members", out var members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in members.EnumerateArray().Take(16))
            {
                var href = ODataId(m);
                if (href is null)
                {
                    if (m.ValueKind == JsonValueKind.Object) resources.Add(m);
                    continue;
                }
                var el = await GetJsonAsync(client, Resolve(baseUri, href), ct);
                if (el is { } e) resources.Add(e);
            }
        }
        else resources.Add(storage);

        foreach (var res in resources)
        {
            if (res.TryGetProperty("Drives", out var driveArr) && driveArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in driveArr.EnumerateArray().Take(64))
                {
                    var href = ODataId(link);
                    if (href is null)
                    {
                        if (link.ValueKind == JsonValueKind.Object) AddDrive(drives, link);
                        continue;
                    }
                    var el = await GetJsonAsync(client, Resolve(baseUri, href), ct);
                    if (el is { } d) AddDrive(drives, d);
                }
            }
            if (res.TryGetProperty("StorageControllers", out var ctrls) && ctrls.ValueKind == JsonValueKind.Array)
            {
                foreach (var ctrl in ctrls.EnumerateArray().Take(8))
                {
                    // Controllers sometimes embed Status only; drives are siblings under Storage.Drives.
                    _ = ctrl;
                }
            }
        }
    }

    private static void AddDrive(Dictionary<string, BmcDrive> drives, JsonElement d)
    {
        var id = Str(d, "SerialNumber", "Id", "Name") ?? Guid.NewGuid().ToString("n");
        // iLO Smart Storage often names every drive "HpeSmartStorageDiskDrive"; prefer bay Location.
        var name = Str(d, "Location", "Name", "Id") ?? id;
        if (name.StartsWith("HpeSmartStorage", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Disk Drive", StringComparison.OrdinalIgnoreCase))
            name = Str(d, "Location", "SerialNumber", "Id") ?? name;
        var model = Str(d, "Model");
        var protocol = Str(d, "Protocol", "InterfaceType");
        var media = NormalizeMediaType(Str(d, "MediaType"), protocol, model, name, d);
        var health = StatusHealth(d);
        var state = StatusState(d) ?? Str(d, "StatusIndicator", "HotspareType", "DiskDriveUse");
        drives[id] = new BmcDrive(id, name, model, media, protocol, health, state, CapacityOf(d));
    }

    /// <summary>Redfish Drive.CapacityBytes; HPE Smart Storage uses CapacityMiB / CapacityGB.</summary>
    private static long? CapacityOf(JsonElement d)
    {
        if (d.TryGetProperty("CapacityBytes", out var capEl) && capEl.ValueKind == JsonValueKind.Number
            && capEl.TryGetInt64(out var c) && c > 0)
            return c;
        // Prefer MiB (exact) before CapacityGB (marketing GB on HPE DiskDrives).
        var mib = Num(d, "CapacityMiB", "CapacityMB");
        if (mib is > 0) return (long)(mib.Value * 1024d * 1024d);
        var gib = Num(d, "CapacityGiB");
        if (gib is > 0) return (long)(gib.Value * 1024d * 1024d * 1024d);
        var gb = Num(d, "CapacityGB");
        if (gb is > 0) return (long)(gb.Value * 1_000_000_000d); // decimal GB as HPE reports
        return null;
    }

    /// <summary>
    /// Prefer Redfish MediaType (HDD/SSD/SMR). When missing, infer SSD from NVMe/Protocol or name/model cues.
    /// RotationSpeedRPM / RotationalSpeedRpm of 0 also usually means SSD.
    /// </summary>
    private static string? NormalizeMediaType(string? media, string? protocol, string? model, string? name, JsonElement d)
    {
        var m = (media ?? "").Trim();
        if (!string.IsNullOrEmpty(m))
        {
            var u = m.ToUpperInvariant();
            if (u is "SSD" or "HDD" or "SMR") return u;
            if (u.Contains("SSD", StringComparison.Ordinal)) return "SSD";
            if (u.Contains("HDD", StringComparison.Ordinal) || u.Contains("HARD", StringComparison.Ordinal)) return "HDD";
            if (u.Contains("SMR", StringComparison.Ordinal)) return "SMR";
            return m;
        }
        var proto = (protocol ?? "").ToUpperInvariant();
        if (proto.Contains("NVME", StringComparison.Ordinal)) return "SSD";
        var rpm = Num(d, "RotationSpeedRPM", "RotationalSpeedRpm", "RotationSpeed");
        if (rpm is 0) return "SSD";
        if (rpm is > 0) return "HDD";
        var blob = $"{model} {name}".ToUpperInvariant();
        if (blob.Contains("SSD", StringComparison.Ordinal) || blob.Contains("NVME", StringComparison.Ordinal)) return "SSD";
        if (blob.Contains("HDD", StringComparison.Ordinal)) return "HDD";
        return null;
    }

    private static async Task<List<JsonElement>> FollowCollectionAsync(
        HttpClient client, Uri baseUri, JsonElement root, string prop, CancellationToken ct)
    {
        var list = new List<JsonElement>();
        if (!root.TryGetProperty(prop, out var link)) return list;
        var href = ODataId(link);
        if (href is null) return list;
        var col = await GetJsonAsync(client, Resolve(baseUri, href), ct);
        if (col is null) return list;
        if (!col.Value.TryGetProperty("Members", out var members) || members.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var m in members.EnumerateArray().Take(12))
        {
            var memberHref = ODataId(m);
            if (memberHref is null)
            {
                if (m.ValueKind == JsonValueKind.Object) list.Add(m);
                continue;
            }
            var el = await GetJsonAsync(client, Resolve(baseUri, memberHref), ct);
            if (el is { } e) list.Add(e);
        }
        return list;
    }

    private static async Task<JsonElement?> GetLinkedAsync(
        HttpClient client, Uri baseUri, JsonElement parent, string prop, CancellationToken ct)
    {
        if (!parent.TryGetProperty(prop, out var link)) return null;
        var href = ODataId(link);
        if (href is null) return link.ValueKind == JsonValueKind.Object ? link.Clone() : null;
        return await GetJsonAsync(client, Resolve(baseUri, href), ct);
    }

    private static async Task<JsonElement?> GetJsonAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var resp = await client.GetAsync(uri, ct);
        if (!resp.IsSuccessStatusCode) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    private static Uri BaseUri(BmcServerConfig s)
    {
        var host = HostOf(s);
        var port = PortOf(s);
        var builder = new UriBuilder("https", host, port);
        return builder.Uri;
    }

    private static Uri Resolve(Uri baseUri, string href)
    {
        if (Uri.TryCreate(href, UriKind.Absolute, out var abs)) return abs;
        return new Uri(baseUri, href.StartsWith('/') ? href : "/" + href);
    }

    private static string? ODataId(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String) return el.GetString();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("@odata.id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString();
        return null;
    }

    private static string? Str(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var p)) continue;
            if (p.ValueKind == JsonValueKind.String)
            {
                var s = p.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    private static double? Num(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var p)) continue;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) && double.IsFinite(d)) return d;
            if (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                return parsed;
        }
        return null;
    }

    private static string? StatusHealth(JsonElement el)
    {
        if (!el.TryGetProperty("Status", out var st) || st.ValueKind != JsonValueKind.Object) return null;
        return Str(st, "Health", "HealthRollup");
    }

    private static string? StatusState(JsonElement el)
    {
        if (!el.TryGetProperty("Status", out var st) || st.ValueKind != JsonValueKind.Object) return null;
        return Str(st, "State");
    }

    private static string DetectVendor(string? configured, string? model, JsonElement root)
    {
        var c = (configured ?? "").Trim().ToLowerInvariant();
        if (c is "ilo" or "hp" or "hpe") return "ilo";
        if (c is "idrac" or "dell") return "idrac";
        var blob = $"{model} {Str(root, "Vendor", "Product", "Name")}".ToLowerInvariant();
        if (blob.Contains("idrac") || blob.Contains("dell")) return "idrac";
        if (blob.Contains("ilo") || blob.Contains("hewlett") || blob.Contains("hpe") || blob.Contains("hp ")) return "ilo";
        return string.IsNullOrEmpty(c) ? "redfish" : c;
    }

    private static BmcServerConfig? NormalizeProbe(BmcServerConfig? body)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Host)) return null;
        return new BmcServerConfig
        {
            Id = string.IsNullOrWhiteSpace(body.Id) ? "test" : body.Id.Trim(),
            Name = body.Name?.Trim() ?? "",
            Vendor = body.Vendor?.Trim() ?? "",
            Host = HostOf(body),
            Port = PortOf(body),
            Username = body.Username?.Trim() ?? "",
            Password = body.Password ?? "",
            Enabled = true,
        };
    }

    private static BmcServerSnap EmptyFail(BmcServerConfig s, string error) => new(
        Id: string.IsNullOrWhiteSpace(s.Id) ? HostOf(s) : s.Id.Trim(),
        Name: DisplayName(s),
        Vendor: (s.Vendor ?? "").Trim().ToLowerInvariant() switch
        {
            "ilo" or "hp" or "hpe" => "ilo",
            "idrac" or "dell" => "idrac",
            _ => "redfish",
        },
        Host: HostOf(s),
        Port: PortOf(s),
        Ok: false,
        Error: error,
        Model: null,
        PowerState: null,
        CpuTempC: null,
        CpuTempName: null,
        CpuSockets: null,
        CpuCores: null,
        CpuTemps: [],
        MemoryGiB: null,
        MemoryHealth: null,
        MemoryModules: [],
        Drives: [],
        Updated: Now());

    private static string DisplayName(BmcServerConfig s) =>
        string.IsNullOrWhiteSpace(s.Name) ? HostOf(s) : s.Name.Trim();

    private static string HostOf(BmcServerConfig s)
    {
        var h = (s.Host ?? "").Trim();
        // Users sometimes paste https://host:443/ — strip scheme/path; port is a separate field.
        if (h.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(h, UriKind.Absolute, out var u))
                h = u.Host;
            else
                h = h[(h.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0].Split(':')[0];
        }
        else if (h.Contains('/'))
            h = h.Split('/')[0];
        if (h.Contains(':') && !h.StartsWith('[')) // host:port pasted into Host
        {
            var parts = h.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out _)) h = parts[0];
        }
        return h.Trim().TrimEnd('.');
    }

    private static int PortOf(BmcServerConfig s) => s.Port is > 0 and <= 65535 ? s.Port : DefaultPort;

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string UserError(Exception ex) => ex switch
    {
        HttpRequestException http => http.InnerException?.Message ?? http.Message,
        TaskCanceledException => "Timed out reaching the BMC (check address, port, and network)",
        _ => ex.Message,
    };

    private sealed record BmcTempCand(int Score, double Temp, string Name);

    public override void Dispose()
    {
        lock (_clientsLock)
        {
            foreach (var c in _clients.Values) c.Dispose();
            _clients.Clear();
        }
        base.Dispose();
    }
}
