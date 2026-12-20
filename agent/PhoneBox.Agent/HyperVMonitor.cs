using System.Diagnostics;
using System.Text;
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
/// Optional account under Settings › Servers monitors › Hyper-V when the agent user lacks Hyper-V rights.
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

        var hv = config.Get().HyperV ?? new HyperVConfig();
        if (!hv.Enabled)
        {
            _snap = new(false, "Hyper-V is turned off in Settings › Servers monitors › Hyper-V", [], Now());
            return;
        }

        // Prefer SYSTEM helper (service phone-box-helper). If the service exists, do not fall back to
        // Get-VM as the tray user — that only produces a misleading "access denied / Install helper" message.
        if (RunnerOverride is null && OperatingSystem.IsWindows())
        {
            var helperUp = await HyperVHelper.PingAsync(ct);
            if (!helperUp && HyperVHelper.ServiceInstalled())
            {
                for (var i = 0; i < 4 && !helperUp; i++)
                {
                    await Task.Delay(400, ct);
                    helperUp = await HyperVHelper.PingAsync(ct);
                }
            }
            if (helperUp)
            {
                var (ok, err, raw) = await HyperVHelper.ListAsync(ct);
                if (!ok)
                {
                    _snap = new(false, FriendlyError(err ?? "Hyper-V helper list failed"), [], Now());
                    return;
                }
                _snap = new(true, null, ParseVms(raw ?? ""), Now());
                return;
            }
            if (HyperVHelper.ServiceInstalled())
            {
                _snap = new(false,
                    "Service phone-box-helper is installed but not answering. In services.msc restart PhoneBox Hyper-V Helper, or Settings › Hyper-V › Start. Check " + HyperVHelper.HelperLogPath(),
                    [], Now());
                return;
            }
        }

        var script = BuildListScript(hv);
        var (code, output, error) = await Exec(ct, hv, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script);
        if (code != 0)
        {
            _snap = new(false, FriendlyError(FirstLine(error) ?? FirstLine(output) ?? "Get-VM failed"), [], Now());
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

    public async Task<object> TestAsync(HyperVConfig? body, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() && RunnerOverride is null)
            return new { ok = false, error = "Hyper-V is only available on Windows" };
        var hv = NormalizeProbe(body) ?? config.Get().HyperV ?? new HyperVConfig();
        if (string.IsNullOrEmpty(hv.Password) && !string.IsNullOrWhiteSpace((config.Get().HyperV?.Password)))
            hv.Password = config.Get().HyperV!.Password;
        try
        {
            if (RunnerOverride is null && OperatingSystem.IsWindows())
            {
                var helperUp = await HyperVHelper.PingAsync(ct);
                if (!helperUp && HyperVHelper.ServiceInstalled())
                {
                    for (var i = 0; i < 4 && !helperUp; i++)
                    {
                        await Task.Delay(400, ct);
                        helperUp = await HyperVHelper.PingAsync(ct);
                    }
                }
                if (helperUp)
                {
                    var (ok, err, raw) = await HyperVHelper.ListAsync(ct);
                    if (!ok)
                        return new { ok = false, error = FriendlyError(err ?? "helper failed"), detail = err, helper = true };
                    var hvms = ParseVms(raw ?? "");
                    return new { ok = true, count = hvms.Count, running = hvms.Count(v => v.State == "running"), names = hvms.Take(8).Select(v => v.Name).ToArray(), helper = true };
                }
                if (HyperVHelper.ServiceInstalled())
                {
                    return new
                    {
                        ok = false,
                        error = "phone-box-helper is running in services.msc but the named pipe is not answering. Restart the service (or Settings › Start). Log: " + HyperVHelper.HelperLogPath(),
                        detail = "pipe ping failed",
                        helper = true,
                        service = HyperVHelper.ServiceName,
                    };
                }
            }

            var script = BuildListScript(hv);
            var (code, output, error) = await Exec(ct, hv, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script);
            if (code != 0)
            {
                var raw = FirstLine(error) ?? FirstLine(output) ?? "Get-VM failed";
                return new { ok = false, error = FriendlyError(raw), detail = raw, helper = false };
            }
            var vms = ParseVms(output);
            return new { ok = true, count = vms.Count, running = vms.Count(v => v.State == "running"), names = vms.Take(8).Select(v => v.Name).ToArray(), helper = false };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = FriendlyError(ex.Message), detail = ex.Message };
        }
    }

    public async Task<string?> ActAsync(string id, string action)
    {
        if (!OperatingSystem.IsWindows() && RunnerOverride is null)
            return "Hyper-V is only available on Windows";
        if (!ControlAllowed()) return "starting and stopping VMs is turned off in the widget's settings";
        if (action is not ("start" or "stop" or "restart")) return "unknown action";
        var hv = config.Get().HyperV ?? new HyperVConfig();
        if (!hv.Enabled) return "Hyper-V is turned off in Settings › Servers monitors › Hyper-V";
        if (_snap.Updated == 0) await RefreshColdCacheAsync();
        var vm = _snap.Vms.FirstOrDefault(v =>
            v.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            || v.Name.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (vm is null) return "unknown VM";
        if (!ControlAllowed()) return "starting and stopping VMs is turned off in the widget's settings";

        string? fail = null;
        if (RunnerOverride is null && OperatingSystem.IsWindows() && await HyperVHelper.PingAsync(CancellationToken.None))
        {
            var (ok, err) = await HyperVHelper.ActAsync(vm.Name, action, CancellationToken.None);
            log.LogInformation("hyperv helper {Action} {Name}: {Result}", action, vm.Name, ok ? "ok" : err);
            if (!ok) fail = FriendlyError(err ?? $"Hyper-V {action} failed");
        }
        else
        {
            var script = BuildActScript(hv, action, vm.Name);
            var (code, _, error) = await Exec(CancellationToken.None, hv,
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script);
            log.LogInformation("hyperv {Action} {Name}: {Result}", action, vm.Name, code == 0 ? "ok" : error);
            if (code != 0) fail = FriendlyError(FirstLine(error) ?? $"Hyper-V {action} failed");
        }
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (await _gate.WaitAsync(TimeSpan.FromSeconds(25)))
        {
            try { await RefreshCore(CancellationToken.None); }
            catch { }
            finally { _gate.Release(); }
        }
        return fail;
    }

    private Task<(int Code, string Out, string Err)> Exec(CancellationToken ct, HyperVConfig hv, params string[] args) =>
        RunnerOverride is { } fn ? fn(ct, args) : Run(ct, hv, args);

    private static async Task<(int Code, string Out, string Err)> Run(CancellationToken ct, HyperVConfig hv, params string[] args)
    {
        // Local alternate account: CreateProcessWithLogonW + redirected stdout often returns
        // Access denied (even with System32 cwd). Run without redirects; capture via files under
        // Windows\Temp\PhoneBoxHyperV. Same Windows user → skip run-as (it cannot bypass UAC).
        if (UsesLocalRunAs(hv) && OperatingSystem.IsWindows() && !IsSameWindowsUser(hv.Username))
            return await RunAsLocalUserAsync(ct, hv, args);

        return await RunRedirectedAsync(ct, args);
    }

    private static async Task<(int Code, string Out, string Err)> RunRedirectedAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(PowerShellExePath())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppPaths.NeutralCwd,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process p;
        try { p = Process.Start(psi)!; }
        catch (Exception ex) { return (1, "", ex.Message); }

        using (p)
        {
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
    }

    /// <summary>
    /// Start PowerShell as another local account without stdout redirects (those break logon
    /// process create). Script writes stdout/stderr to files in a shared Temp folder.
    /// </summary>
    private static async Task<(int Code, string Out, string Err)> RunAsLocalUserAsync(
        CancellationToken ct, HyperVConfig hv, string[] args)
    {
        var dir = EnsureRunAsWorkDir();
        var id = Guid.NewGuid().ToString("N");
        var outPath = Path.Combine(dir, "out-" + id + ".txt");
        var errPath = Path.Combine(dir, "err-" + id + ".txt");
        var scriptPath = Path.Combine(dir, "run-" + id + ".ps1");
        var command = ExtractCommand(args);
        await File.WriteAllTextAsync(scriptPath, WrapCommandToFiles(command, outPath, errPath), ct);

        var psi = new ProcessStartInfo(PowerShellExePath())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            // Intentionally no RedirectStandard* — required for reliable CreateProcessWithLogonW.
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        ApplyRunAs(psi, hv.Username, hv.Password!);

        try
        {
            using var p = Process.Start(psi)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                throw;
            }
            var output = File.Exists(outPath) ? await File.ReadAllTextAsync(outPath, ct) : "";
            var error = File.Exists(errPath) ? await File.ReadAllTextAsync(errPath, ct) : "";
            return (p.ExitCode, output, error);
        }
        catch (Exception ex)
        {
            return (1, "", ex.Message);
        }
        finally
        {
            TryDelete(scriptPath);
            TryDelete(outPath);
            TryDelete(errPath);
        }
    }

    /// <summary>Local host + username/password → run PowerShell as that account (not -Credential).</summary>
    internal static bool UsesLocalRunAs(HyperVConfig hv) =>
        string.IsNullOrWhiteSpace(hv.ComputerName)
        && !string.IsNullOrWhiteSpace(hv.Username)
        && !string.IsNullOrEmpty(hv.Password);

    /// <summary>True when Settings username is the same Windows account that runs the agent.</summary>
    internal static bool IsSameWindowsUser(string? username)
    {
        var (user, domain) = SplitUser(username ?? "");
        if (!user.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(domain) || domain == ".") return true;
        return domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || domain.Equals(Environment.UserDomainName, StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyRunAs(ProcessStartInfo psi, string username, string password)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (user, domain) = SplitUser(username);
        psi.UserName = user;
        if (!string.IsNullOrEmpty(domain)) psi.Domain = domain;
        psi.Password = ToSecure(password);
        psi.LoadUserProfile = true;
    }

    /// <summary>Shared folder both accounts can read/write (not per-user Temp, not System32).</summary>
    internal static string RunAsWorkingDirectory() => EnsureRunAsWorkDir();

    internal static string EnsureRunAsWorkDir()
    {
        var root = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "PhoneBoxHyperV")
            : Path.Combine(AppPaths.NeutralCwd, "PhoneBoxHyperV");
        Directory.CreateDirectory(root);
        return root;
    }

    internal static string PowerShellExePath()
    {
        if (!OperatingSystem.IsWindows()) return "powershell";
        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(ps) ? ps : "powershell.exe";
    }

    internal static string ExtractCommand(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] is "-Command" or "/Command") return args[i + 1];
        return string.Join(" ", args);
    }

    internal static string WrapCommandToFiles(string command, string outPath, string errPath) =>
        "$ErrorActionPreference = 'Stop'\n" +
        "try {\n" +
        "  $__j = $( " + command + " )\n" +
        "  [System.IO.File]::WriteAllText(" + PsQuote(outPath) + ", [string]$__j)\n" +
        "  exit 0\n" +
        "} catch {\n" +
        "  [System.IO.File]::WriteAllText(" + PsQuote(errPath) + ", $_.Exception.Message)\n" +
        "  exit 1\n" +
        "}\n";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// DOMAIN\user, .\user, user@domain, or bare local user (treated as .\user).
    /// </summary>
    internal static (string User, string Domain) SplitUser(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.StartsWith(".\\", StringComparison.Ordinal))
            return (s[2..], ".");
        if (s.Contains('\\'))
        {
            var i = s.IndexOf('\\');
            var domain = s[..i];
            var user = s[(i + 1)..];
            if (domain == ".") return (user, ".");
            return (user, domain);
        }
        if (s.Contains('@')) return (s, "");
        // Bare local account — Domain "." is required for ProcessStartInfo on Windows.
        return (s, ".");
    }

    private static System.Security.SecureString ToSecure(string password)
    {
        var ss = new System.Security.SecureString();
        foreach (var c in password) ss.AppendChar(c);
        ss.MakeReadOnly();
        return ss;
    }

    internal static string BuildListScript(HyperVConfig hv) =>
        BuildModulePrefix() + BuildVmPipe(hv) + " | Select-Object Name,Id,State,Status," +
        "@{N='Uptime';E={ if ($_.Uptime) { $_.Uptime.ToString() } else { $null } }} | ConvertTo-Json -Compress";

    private static string BuildActScript(HyperVConfig hv, string action, string vmName)
    {
        var safe = PsQuote(vmName);
        var verb = action switch
        {
            "start" => "Start-VM",
            "stop" => "Stop-VM",
            "restart" => "Restart-VM",
            _ => "Start-VM",
        };
        var force = action is "stop" or "restart" ? " -Force" : "";
        return BuildModulePrefix() + BuildPrefix(hv) + $"{verb} -Name {safe}{force}" + BuildSplatSuffix(hv);
    }

    private static string BuildVmPipe(HyperVConfig hv) => BuildPrefix(hv) + "Get-VM" + BuildSplatSuffix(hv);

    private static string BuildModulePrefix() =>
        "Import-Module Hyper-V -ErrorAction Stop; ";

    /// <summary>
    /// Remote host only: inject PSCredential. Local alternate accounts use process run-as instead
    /// (CIM rejects -Credential on localhost).
    /// </summary>
    private static string BuildPrefix(HyperVConfig hv)
    {
        var host = EffectiveHost(hv);
        if (string.IsNullOrEmpty(host)) return "";
        var user = CredentialUserName(hv.Username);
        var pass = hv.Password;
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass)) return "";
        return "$__hvSec = ConvertTo-SecureString " + PsQuote(pass) + " -AsPlainText -Force; "
            + "$__hvCred = New-Object System.Management.Automation.PSCredential (" + PsQuote(user) + ", $__hvSec); ";
    }

    private static string BuildSplatSuffix(HyperVConfig hv)
    {
        var host = EffectiveHost(hv);
        if (string.IsNullOrEmpty(host)) return "";
        var sb = new StringBuilder();
        sb.Append(" -ComputerName ").Append(PsQuote(host));
        if (!string.IsNullOrWhiteSpace(hv.Username) && !string.IsNullOrEmpty(hv.Password))
            sb.Append(" -Credential $__hvCred");
        return sb.ToString();
    }

    /// <summary>Remote computer name only. Empty = this PC (local Get-VM / optional run-as).</summary>
    internal static string EffectiveHost(HyperVConfig hv) => (hv.ComputerName ?? "").Trim();

    /// <summary>PSCredential user for remoting: bare names become .\name.</summary>
    internal static string CredentialUserName(string? username)
    {
        var s = (username ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.Contains('\\') || s.Contains('@')) return s;
        return ".\\" + s;
    }

    private static string PsQuote(string value) =>
        "'" + (value ?? "").Replace("'", "''", StringComparison.Ordinal) + "'";

    private static HyperVConfig? NormalizeProbe(HyperVConfig? body)
    {
        if (body is null) return null;
        return new HyperVConfig
        {
            Enabled = body.Enabled,
            ComputerName = (body.ComputerName ?? "").Trim(),
            Username = (body.Username ?? "").Trim(),
            Password = body.Password,
        };
    }

    internal static string FriendlyError(string? msg)
    {
        var m = (msg ?? "").Trim();
        if (m.Length == 0) return "Hyper-V request failed";
        if (m.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
            || (m.Contains("Get-VM", StringComparison.OrdinalIgnoreCase) && m.Contains("not found", StringComparison.OrdinalIgnoreCase))
            || (m.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) && m.Contains("not installed", StringComparison.OrdinalIgnoreCase)))
            return "Hyper-V is not installed or the Hyper-V PowerShell module is unavailable";
        if (m.Contains("cannot be used for local connections", StringComparison.OrdinalIgnoreCase))
            return "Hyper-V cannot take credentials for a local connection. Leave Computer name empty and enter .\\username + password (agent runs PowerShell as that account), or put the agent account in Hyper-V Administrators.";
        if (m.Contains("user name", StringComparison.OrdinalIgnoreCase) && m.Contains("not valid", StringComparison.OrdinalIgnoreCase))
            return "That Windows username is not valid here. For a local account use .\\AccountName (or AccountName). For domain use DOMAIN\\user or user@domain.";
        if (m.Contains("trying to start process", StringComparison.OrdinalIgnoreCase)
            || (m.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) && m.Contains("powershell", StringComparison.OrdinalIgnoreCase)))
            return "Could not start PowerShell as that account (Windows Secondary Logon / Access denied). Prefer: add your signed-in user to Hyper-V Administrators (no password needed), or leave Computer name empty and use a different local .\\AccountName + password. Ensure the Secondary Logon service (seclogon) is running.";
        if (m.Contains("Logon failure", StringComparison.OrdinalIgnoreCase)
            || m.Contains("unknown user name", StringComparison.OrdinalIgnoreCase)
            || m.Contains("bad password", StringComparison.OrdinalIgnoreCase)
            || m.Contains("The user name or password is incorrect", StringComparison.OrdinalIgnoreCase))
            return "Windows rejected that username/password. Check .\\AccountName and password, and that Secondary Logon (seclogon) is running.";
        if (m.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || m.Contains("0x80070005", StringComparison.OrdinalIgnoreCase)
            || m.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase)
            || m.Contains("access denied", StringComparison.OrdinalIgnoreCase))
            return "Hyper-V access denied. Open Settings › Servers monitors › Hyper-V and click Install helper (UAC once). The SYSTEM helper feeds the widget without password run-as.";
        return m;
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
