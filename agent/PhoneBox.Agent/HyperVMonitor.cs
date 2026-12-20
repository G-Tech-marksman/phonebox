using System.Diagnostics;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record HyperVVm(
    string Id,
    string Name,
    string State,
    string Status,
    string? Uptime);

public sealed record HyperVSnapshot(bool Available, string? Error, IReadOnlyList<HyperVVm> Vms, long Updated);

/// <summary>
/// Hyper-V virtual machines for the Hyper-V widget (Windows only): <c>Get-VM</c> while a phone is watching.
/// Start / stop / restart only when a Hyper-V widget has "Allow start / stop" turned on.
/// </summary>
public sealed class HyperVMonitor(ConfigStore config, ILogger<HyperVMonitor> log) : BackgroundService
{
    private volatile HyperVSnapshot _snap = new(false, null, [], 0);
    private long _lastRequest;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal Func<CancellationToken, string[], Task<(int Code, string Out, string Err)>>? RunnerOverride { get; init; }

    public HyperVSnapshot Snapshot()
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        return _snap;
    }

    public async Task<HyperVSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (_snap.Updated == 0)
            await Task.WhenAny(RefreshColdCacheAsync(), Task.Delay(2500, ct));
        return _snap;
    }

    private async Task RefreshColdCacheAsync()
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (_snap.Updated == 0)
            {
                try { await RefreshCore(CancellationToken.None); }
                catch (Exception ex) { _snap = _snap with { Error = ex.Message }; }
            }
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRequest) < 30_000)
            {
                try { await Refresh(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _snap = _snap with { Error = ex.Message }; }
                await Task.Delay(5000, ct);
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
        if (!OperatingSystem.IsWindows() && RunnerOverride is null)
        {
            _snap = new(false, "Hyper-V is only available on Windows", [], Now());
            return;
        }

        // Name + State cover the widget; Id for actions; Status/Uptime for the subtitle.
        var script = "Get-VM | Select-Object Name,Id,State,Status," +
                     "@{N='Uptime';E={ if ($_.Uptime) { $_.Uptime.ToString() } else { $null } }} | ConvertTo-Json -Compress";
        var (code, output, error) = await Exec(ct, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script);
        if (code != 0)
        {
            var msg = FirstLine(error) ?? FirstLine(output) ?? "Get-VM failed";
            if (msg.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("Get-VM", StringComparison.OrdinalIgnoreCase)
                   && msg.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                   && msg.Contains("not installed", StringComparison.OrdinalIgnoreCase))
                msg = "Hyper-V is not installed or the Hyper-V PowerShell module is unavailable";
            _snap = new(false, msg, [], Now());
            return;
        }

        var list = ParseVms(output);
        _snap = new(true, null, list, Now());
    }

    public static IReadOnlyList<HyperVVm> ParseVms(string raw)
    {
        var list = new List<HyperVVm>();
        foreach (var j in EnumerateJson(raw))
        {
            var name = Str(j, "Name") ?? "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            var id = Str(j, "Id") ?? name;
            var state = NormalizeState(Str(j, "State"));
            var status = Str(j, "Status") ?? "";
            var uptime = Str(j, "Uptime");
            if (string.IsNullOrWhiteSpace(uptime)) uptime = null;
            list.Add(new HyperVVm(id, name, state, status, uptime));
        }
        return list
            .OrderBy(v => v.State == "running" ? 0 : v.State is "paused" or "saved" ? 1 : 2)
            .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool ControlAllowed() =>
        config.Get().Widgets(enabledPagesOnly: true).Any(w => w.Type == "hyperv" && w.Bool("control") == true);

    public async Task<string?> ActAsync(string id, string action)
    {
        if (!OperatingSystem.IsWindows() && RunnerOverride is null)
            return "Hyper-V is only available on Windows";
        if (!ControlAllowed()) return "starting and stopping VMs is turned off in the widget's settings";
        if (action is not ("start" or "stop" or "restart")) return "unknown action";
        if (_snap.Updated == 0) await RefreshColdCacheAsync();
        var vm = _snap.Vms.FirstOrDefault(v =>
            v.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            || v.Name.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (vm is null) return "unknown VM";
        if (!ControlAllowed()) return "starting and stopping VMs is turned off in the widget's settings";

        // Escape single quotes for PowerShell single-quoted strings.
        var safe = vm.Name.Replace("'", "''", StringComparison.Ordinal);
        var script = action switch
        {
            "start" => $"Start-VM -Name '{safe}'",
            "stop" => $"Stop-VM -Name '{safe}' -Force",
            "restart" => $"Restart-VM -Name '{safe}' -Force",
            _ => "",
        };
        var (code, _, error) = await Exec(CancellationToken.None,
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script);
        log.LogInformation("hyperv {Action} {Name}: {Result}", action, vm.Name, code == 0 ? "ok" : error);
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (await _gate.WaitAsync(TimeSpan.FromSeconds(25)))
        {
            try { await RefreshCore(CancellationToken.None); }
            catch { }
            finally { _gate.Release(); }
        }
        return code == 0 ? null : FirstLine(error) ?? $"Hyper-V {action} failed";
    }

    private Task<(int Code, string Out, string Err)> Exec(CancellationToken ct, params string[] args) =>
        RunnerOverride is { } fn ? fn(ct, args) : Run(ct, args);

    private static async Task<(int Code, string Out, string Err)> Run(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppPaths.NeutralCwd,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await p.WaitForExitAsync(timeout.Token);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
    }

    private static string NormalizeState(string? state)
    {
        var s = (state ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "running" or "2" => "running",
            "off" or "3" => "off",
            "paused" or "9" => "paused",
            "saved" or "6" => "saved",
            "starting" or "4" => "starting",
            "stopping" or "5" => "stopping",
            "saving" or "7" => "saving",
            "pausing" or "8" => "pausing",
            "resuming" or "10" => "resuming",
            "restoring" or "11" => "restoring",
            _ => string.IsNullOrEmpty(s) ? "unknown" : s,
        };
    }

    private static IEnumerable<JsonElement> EnumerateJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        var trimmed = raw.Trim();
        // Single object when only one VM exists.
        if (trimmed.StartsWith('{'))
        {
            JsonDocument? one = null;
            try { one = JsonDocument.Parse(trimmed); } catch { }
            if (one is not null)
            {
                using (one)
                {
                    if (one.RootElement.ValueKind == JsonValueKind.Object)
                        yield return one.RootElement.Clone();
                }
                yield break;
            }
        }
        if (trimmed.StartsWith('['))
        {
            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(trimmed); } catch { }
            if (doc is not null)
            {
                using (doc)
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        foreach (var item in doc.RootElement.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.Object)
                                yield return item.Clone();
                }
            }
        }
    }

    private static string? Str(JsonElement j, string name) =>
        j.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()
        : j.TryGetProperty(name, out p) && p.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
            ? p.ToString()
            : null;

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        foreach (var line in s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Length > 0) return line;
        return null;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
