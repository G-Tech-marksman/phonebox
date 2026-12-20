using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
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

    /// <summary>Writable for SYSTEM and the interactive user — next to the installed agent when possible.</summary>
    public static string HelperLogPath()
    {
        try
        {
            var dir = Path.GetDirectoryName(AgentExePath());
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return Path.Combine(dir, "hyperv-helper.log");
        }
        catch { /* fall through */ }
        return Path.Combine(Path.GetTempPath(), "PhoneBox-hyperv-helper.log");
    }

    public static object Status()
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, installed = false, running = false, error = "Windows only" };
        var installed = TaskInstalled();
        var running = IsRunning();
        var lastLog = ReadLastLogLines(8);
        return new
        {
            ok = running,
            installed,
            running,
            task = TaskName,
            exe = AgentExePath(),
            log = HelperLogPath(),
            lastLog,
            hint = running
                ? "Helper is running as SYSTEM — the Hyper-V widget can list VMs."
                : installed
                    ? "Helper is installed but not running. Click Start (approve UAC), or reinstall. See hyperv-helper.log next to PhoneBoxAgent.exe."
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
            var resp = await CallAsync("""{"op":"ping"}""", ct, timeoutMs: 1500);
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
        => await RequestElevatedAsync("--hyperv-helper-install", ct, "install");

    /// <summary>UAC elevation: schtasks /Run needs admin for a SYSTEM task.</summary>
    public static async Task<object> RequestElevatedStartAsync(CancellationToken ct)
        => await RequestElevatedAsync("--hyperv-helper-start", ct, "start");

    public static async Task<object> RequestElevatedUninstallAsync(CancellationToken ct)
        => await RequestElevatedAsync("--hyperv-helper-uninstall", ct, "uninstall");

    private static async Task<object> RequestElevatedAsync(string arg, CancellationToken ct, string label)
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, error = "Windows only" };
        try
        {
            var exe = AgentExePath();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arg,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            using var p = Process.Start(psi);
            if (p is null) return new { ok = false, error = "Could not start elevated " + label };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(90));
            await p.WaitForExitAsync(linked.Token);
            // Give the pipe a moment after start/install.
            var running = false;
            for (var i = 0; i < 20 && !running; i++)
            {
                await Task.Delay(250, ct);
                running = await PingAsync(ct);
            }
            var logTail = ReadLastLogLines(6);
            if (label == "uninstall")
            {
                return new
                {
                    ok = p.ExitCode == 0,
                    exitCode = p.ExitCode,
                    running = IsRunning(),
                    log = HelperLogPath(),
                    lastLog = logTail,
                    error = p.ExitCode == 0 ? null : "Elevated uninstall failed (exit " + p.ExitCode + ").",
                };
            }
            return new
            {
                ok = p.ExitCode == 0 && running,
                exitCode = p.ExitCode,
                running,
                log = HelperLogPath(),
                lastLog = logTail,
                error = p.ExitCode == 0
                    ? (running ? null : "Task ran but the helper pipe is not answering. Check " + HelperLogPath() + " and Task Scheduler › " + TaskName)
                    : "Elevated " + label + " failed (exit " + p.ExitCode + "). Approve UAC. Details: " + (logTail ?? "(no log yet)"),
            };
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new { ok = false, error = "UAC cancelled — approve the prompt to " + label + " the Hyper-V helper" };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    /// <summary>Must run elevated. Creates a boot SYSTEM task from XML (reliable paths) and starts it.</summary>
    public static int InstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        var exe = AgentExePath();
        if (!File.Exists(exe))
        {
            Log("install: missing exe " + exe);
            return 3;
        }
        try
        {
            _ = RunTool("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
            var xmlPath = Path.Combine(Path.GetTempPath(), "PhoneBoxHyperVHelper-" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(xmlPath, BuildTaskXml(exe), Encoding.Unicode);
            try
            {
                var create = RunTool("schtasks.exe", ["/Create", "/TN", TaskName, "/XML", xmlPath, "/F"]);
                Log("install: create exit=" + create.Code + " out=" + Trunc(create.Out) + " err=" + Trunc(create.Err));
                if (create.Code != 0)
                {
                    // Fallback: plain /TR without nested escapes (XML is preferred).
                    create = RunTool("schtasks.exe",
                    [
                        "/Create", "/TN", TaskName,
                        "/TR", "\"" + exe + "\" --hyperv-helper",
                        "/SC", "ONSTART",
                        "/RU", "SYSTEM",
                        "/RL", "HIGHEST",
                        "/F",
                    ]);
                    Log("install: fallback create exit=" + create.Code + " out=" + Trunc(create.Out) + " err=" + Trunc(create.Err));
                    if (create.Code != 0) return 4;
                }
            }
            finally
            {
                try { File.Delete(xmlPath); } catch { /* ignore */ }
            }

            var start = StartElevatedCore();
            return start == 0 ? 0 : start == 5 ? 5 : 6;
        }
        catch (Exception ex)
        {
            Log("install: exception " + ex.Message);
            return 4;
        }
    }

    /// <summary>Must run elevated. schtasks /Run for SYSTEM tasks requires admin.</summary>
    public static int StartElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (!TaskInstalled())
        {
            Log("start: task not installed");
            return 3;
        }
        return StartElevatedCore();
    }

    private static int StartElevatedCore()
    {
        var run = RunTool("schtasks.exe", ["/Run", "/TN", TaskName]);
        Log("start: run exit=" + run.Code + " out=" + Trunc(run.Out) + " err=" + Trunc(run.Err));
        if (run.Code != 0) return 5;
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (IsRunning())
            {
                Log("start: pipe up after " + ((i + 1) * 250) + "ms");
                return 0;
            }
        }
        Log("start: task launched but pipe not answering (ACL or process crash). See Task Scheduler last run result.");
        return 6;
    }

    public static int UninstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        _ = RunTool("schtasks.exe", ["/End", "/TN", TaskName]);
        var del = RunTool("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
        Log("uninstall: delete exit=" + del.Code + " err=" + Trunc(del.Err));
        return del.Code == 0 || del.Err.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }

    /// <summary>Non-elevated Start — usually fails for SYSTEM tasks; Settings uses elevated start instead.</summary>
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
        Log("helper: starting pipe server " + PipeName + " as " + Environment.UserName + " pid=" + Environment.ProcessId);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = CreateServerPipe();
                Log("helper: waiting for connection");
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                await using var writer = new StreamWriter(server, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct);
                var response = await HandleLineAsync(line);
                await writer.WriteLineAsync(response.AsMemory(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log("helper: loop error " + ex.GetType().Name + ": " + ex.Message);
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
        Log("helper: stopped");
    }

    private static NamedPipeServerStream CreateServerPipe()
    {
        if (OperatingSystem.IsWindows())
            return CreateServerPipeWindows();
        return new NamedPipeServerStream(
            PipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateServerPipeWindows()
    {
        // Default SYSTEM pipe ACL blocks the interactive user agent — allow Authenticated Users to connect.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }

    private static string BuildTaskXml(string exe)
    {
        var workDir = Path.GetDirectoryName(exe) ?? AppPaths.InstallDir;
        static string X(string s) => s
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
        return
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo><Description>PhoneBox Hyper-V helper (SYSTEM named pipe for Get-VM)</Description></RegistrationInfo>\r\n" +
            "  <Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>true</Hidden>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <Priority>7</Priority>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec>\r\n" +
            "    <Command>" + X(exe) + "</Command>\r\n" +
            "    <Arguments>--hyperv-helper</Arguments>\r\n" +
            "    <WorkingDirectory>" + X(workDir) + "</WorkingDirectory>\r\n" +
            "  </Exec></Actions>\r\n" +
            "</Task>\r\n";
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
        await client.ConnectAsync(Math.Min(timeoutMs, 4000), linked.Token);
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

    private static void Log(string message)
    {
        try
        {
            var line = DateTime.Now.ToString("s") + " " + message + Environment.NewLine;
            File.AppendAllText(HelperLogPath(), line);
        }
        catch { /* never throw from logging */ }
    }

    private static string? ReadLastLogLines(int maxLines)
    {
        try
        {
            var path = HelperLogPath();
            if (!File.Exists(path)) return null;
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0) return null;
            var start = Math.Max(0, lines.Length - maxLines);
            return string.Join(" | ", lines.Skip(start));
        }
        catch { return null; }
    }

    private static string Trunc(string? s, int max = 180)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        foreach (var line in s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Length > 0) return line;
        return null;
    }
}
