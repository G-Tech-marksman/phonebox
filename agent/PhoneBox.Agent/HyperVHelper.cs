using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// LocalSystem Hyper-V helper: a scheduled task runs <c>PhoneBoxAgent.exe --hyperv-helper</c> so Get-VM
/// works without UAC or Secondary Logon. The tray agent talks to it over a named pipe; Settings installs it once (UAC).
/// </summary>
public static class HyperVHelper
{
    public const string PipeName = "PhoneBox.HyperV";
    public const string TaskName = "PhoneBoxHyperVHelper";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string AgentExePath()
    {
        var installed = Path.Combine(AppPaths.InstallDir, "PhoneBoxAgent.exe");
        if (OperatingSystem.IsWindows() && File.Exists(installed)) return installed;
        return Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "PhoneBoxAgent.exe" : "PhoneBoxAgent");
    }

    public static object Status()
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, installed = false, running = false, error = "Windows only" };
        var installed = TaskInstalled();
        var running = IsRunning();
        return new
        {
            ok = running,
            installed,
            running,
            task = TaskName,
            exe = AgentExePath(),
            hint = running
                ? "Helper is running as SYSTEM — the Hyper-V widget can list VMs."
                : installed
                    ? "Helper is installed but not running. Click Start or Install again."
                    : "Install the Hyper-V helper once (UAC). It runs as SYSTEM so the widget gets VM data without password run-as.",
        };
    }

    public static bool IsRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return PingAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch { return false; }
    }

    public static async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            var resp = await CallAsync("""{"op":"ping"}""", ct, timeoutMs: 800);
            using var doc = JsonDocument.Parse(resp);
            return doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    public static async Task<(bool Ok, string? Error, string? RawJson)> ListAsync(CancellationToken ct)
    {
        var resp = await CallAsync("""{"op":"list"}""", ct, timeoutMs: 20_000);
        using var doc = JsonDocument.Parse(resp);
        var root = doc.RootElement;
        var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        var err = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var raw = root.TryGetProperty("raw", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        return (ok, err, raw);
    }

    public static async Task<(bool Ok, string? Error)> ActAsync(string vmName, string action, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { op = "act", name = vmName, action }, JsonOpts);
        var resp = await CallAsync(payload, ct, timeoutMs: 60_000);
        using var doc = JsonDocument.Parse(resp);
        var root = doc.RootElement;
        var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        var err = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        return (ok, err);
    }

    /// <summary>UAC elevation: re-launch this exe with --hyperv-helper-install as admin.</summary>
    public static async Task<object> RequestElevatedInstallAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, error = "Windows only" };
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = AgentExePath(),
                Arguments = "--hyperv-helper-install",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(AgentExePath()) ?? AppContext.BaseDirectory,
            };
            using var p = Process.Start(psi);
            if (p is null) return new { ok = false, error = "Could not start elevated installer" };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(90));
            await p.WaitForExitAsync(linked.Token);
            var running = await PingAsync(ct);
            return new
            {
                ok = p.ExitCode == 0 && running,
                exitCode = p.ExitCode,
                running,
                error = p.ExitCode == 0
                    ? (running ? null : "Installed but helper did not start — try Start, or check Task Scheduler › PhoneBoxHyperVHelper")
                    : "Elevated install failed (exit " + p.ExitCode + "). Approve UAC and run as Administrator.",
            };
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new { ok = false, error = "UAC cancelled — approve the prompt to install the Hyper-V helper" };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    public static async Task<object> RequestElevatedUninstallAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, error = "Windows only" };
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = AgentExePath(),
                Arguments = "--hyperv-helper-uninstall",
                UseShellExecute = true,
                Verb = "runas",
            };
            using var p = Process.Start(psi);
            if (p is null) return new { ok = false, error = "Could not start elevated uninstall" };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(60));
            await p.WaitForExitAsync(linked.Token);
            return new { ok = p.ExitCode == 0, exitCode = p.ExitCode, running = IsRunning() };
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new { ok = false, error = "UAC cancelled" };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    /// <summary>Must run elevated. Creates ONSTART SYSTEM task and starts it.</summary>
    public static int InstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        var exe = AgentExePath();
        if (!File.Exists(exe)) return 3;
        // /TR: quoted exe path + args (spaces-safe).
        var tr = "\\\"" + exe + "\\\" --hyperv-helper";
        _ = RunTool("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
        var create = RunTool("schtasks.exe",
        [
            "/Create", "/TN", TaskName,
            "/TR", tr,
            "/SC", "ONSTART",
            "/RU", "SYSTEM",
            "/RL", "HIGHEST",
            "/F",
        ]);
        if (create.Code != 0)
        {
            // Fallback without escaped quotes (paths without spaces).
            create = RunTool("schtasks.exe",
            [
                "/Create", "/TN", TaskName,
                "/TR", exe + " --hyperv-helper",
                "/SC", "ONSTART",
                "/RU", "SYSTEM",
                "/RL", "HIGHEST",
                "/F",
            ]);
        }
        if (create.Code != 0) return 4;
        var run = RunTool("schtasks.exe", ["/Run", "/TN", TaskName]);
        if (run.Code != 0) return 5;
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (IsRunning()) return 0;
        }
        return 6; // task created but pipe not up yet
    }

    public static int UninstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        _ = RunTool("schtasks.exe", ["/End", "/TN", TaskName]);
        var del = RunTool("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
        return del.Code == 0 || del.Err.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }

    public static bool StartTask()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!TaskInstalled()) return false;
        var run = RunTool("schtasks.exe", ["/Run", "/TN", TaskName]);
        if (run.Code != 0) return false;
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (IsRunning()) return true;
        }
        return IsRunning();
    }

    public static bool TaskInstalled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var q = RunTool("schtasks.exe", ["/Query", "/TN", TaskName]);
        return q.Code == 0;
    }

    /// <summary>Named-pipe server (LocalSystem). Blocks until cancelled.</summary>
    public static async Task RunServerAsync(CancellationToken ct = default)
    {
        // Avoid a second tray/settings instance when the task starts this exe.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                await using var writer = new StreamWriter(server, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct);
                var response = await HandleLineAsync(line);
                await writer.WriteLineAsync(response.AsMemory(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch
            {
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    private static async Task<string> HandleLineAsync(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return """{"ok":false,"error":"empty request"}""";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var opEl) ? opEl.GetString() : null;
            return op switch
            {
                "ping" => """{"ok":true}""",
                "list" => await Task.FromResult(HandleList()),
                "act" => await Task.FromResult(HandleAct(root)),
                _ => """{"ok":false,"error":"unknown op"}""",
            };
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    private static string HandleList()
    {
        var script =
            "Import-Module Hyper-V -ErrorAction Stop; " +
            "Get-VM | Select-Object Name,Id,State,Status," +
            "@{N='Uptime';E={ if ($_.Uptime) { $_.Uptime.ToString() } else { $null } }} | ConvertTo-Json -Compress";
        var (code, output, error) = RunPowerShell(script);
        if (code != 0)
            return JsonSerializer.Serialize(new { ok = false, error = FirstLine(error) ?? FirstLine(output) ?? "Get-VM failed" }, JsonOpts);
        return JsonSerializer.Serialize(new { ok = true, raw = output ?? "" }, JsonOpts);
    }

    private static string HandleAct(JsonElement root)
    {
        var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
        var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
        if (string.IsNullOrWhiteSpace(name) || action is not ("start" or "stop" or "restart"))
            return """{"ok":false,"error":"name and action (start|stop|restart) required"}""";
        var safe = "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'";
        var verb = action switch
        {
            "start" => "Start-VM",
            "stop" => "Stop-VM",
            "restart" => "Restart-VM",
            _ => "Start-VM",
        };
        var force = action is "stop" or "restart" ? " -Force" : "";
        var script = "Import-Module Hyper-V -ErrorAction Stop; " + verb + " -Name " + safe + force;
        var (code, output, error) = RunPowerShell(script);
        if (code != 0)
            return JsonSerializer.Serialize(new { ok = false, error = FirstLine(error) ?? FirstLine(output) ?? action + " failed" }, JsonOpts);
        return """{"ok":true}""";
    }

    private static async Task<string> CallAsync(string requestJson, CancellationToken ct, int timeoutMs)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeoutMs);
        await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(Math.Min(timeoutMs, 3000), linked.Token);
        await using var writer = new StreamWriter(client, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await writer.WriteLineAsync(requestJson.AsMemory(), linked.Token);
        var resp = await reader.ReadLineAsync(linked.Token);
        if (resp is null) throw new IOException("Hyper-V helper closed the pipe");
        return resp;
    }

    private static (int Code, string Out, string Err) RunPowerShell(string command)
    {
        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(ps)) ps = "powershell.exe";
        var psi = new ProcessStartInfo(ps)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout, stderr);
    }

    private static (int Code, string Out, string Err) RunTool(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(60_000);
            return (p.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (1, "", ex.Message);
        }
    }

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        foreach (var line in s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Length > 0) return line;
        return null;
    }
}
