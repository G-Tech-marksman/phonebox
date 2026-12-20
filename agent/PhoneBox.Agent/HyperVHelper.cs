using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
namespace PhoneBox.Agent;

/// <summary>
/// LocalSystem Hyper-V helper: Windows service <c>phone-box-helper</c> runs
/// <c>PhoneBoxHyperVHelper.exe</c> (dedicated) so Get-VM works without UAC. The tray agent
/// talks to it over a named pipe; Settings installs the service once (UAC).
/// Falls back to <c>PhoneBoxAgent.exe --hyperv-helper</c> when the dedicated EXE is missing.
/// </summary>
public static class HyperVHelper
{
    public const string PipeName = "PhoneBox.HyperV";
    /// <summary>Windows service name (services.msc / sc.exe).</summary>
    public const string ServiceName = "phone-box-helper";
    public const string ServiceDisplayName = "PhoneBox Hyper-V Helper";
    /// <summary>Legacy scheduled task from gtech.88–.91 — removed on install.</summary>
    public const string TaskName = "PhoneBoxHyperVHelper";
    public const string DedicatedHelperExeName = "PhoneBoxHyperVHelper.exe";
    /// <summary>Loopback TCP for dedicated helper — not Settings :1766.</summary>
    public const int HelperTcpPort = 27865;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string EndpointFilePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "hyperv-helper.endpoint");

    public static string AgentExePath()
    {
        var installed = Path.Combine(AppPaths.InstallDir, "PhoneBoxAgent.exe");
        if (OperatingSystem.IsWindows() && File.Exists(installed)) return installed;
        return Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "PhoneBoxAgent.exe" : "PhoneBoxAgent");
    }

    /// <summary>Dedicated helper beside the agent, or agent EXE for legacy <c>--hyperv-helper</c>.</summary>
    public static string HelperExePath()
    {
        var agent = AgentExePath();
        var dir = Path.GetDirectoryName(agent);
        if (!string.IsNullOrEmpty(dir))
        {
            var dedicated = Path.Combine(dir, DedicatedHelperExeName);
            if (File.Exists(dedicated)) return dedicated;
        }
        var besideBase = Path.Combine(AppContext.BaseDirectory, DedicatedHelperExeName);
        if (File.Exists(besideBase)) return besideBase;
        return agent;
    }

    public static bool UsesDedicatedHelper() =>
        Path.GetFileName(HelperExePath()).Equals(DedicatedHelperExeName, StringComparison.OrdinalIgnoreCase);

    public static string HelperLogPath()
    {
        try
        {
            var dir = Path.GetDirectoryName(HelperExePath()) ?? Path.GetDirectoryName(AgentExePath());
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
        var installed = ServiceInstalled();
        var running = IsRunning();
        var svc = QueryServiceState();
        var lastLog = ReadLastLogLines(8);
        return new
        {
            ok = running,
            installed,
            running,
            service = ServiceName,
            serviceState = svc,
            readyMarker = File.Exists(ReadyMarkerPath()),
            task = TaskName,
            exe = HelperExePath(),
            agentExe = AgentExePath(),
            dedicated = UsesDedicatedHelper(),
            transport = TryReadEndpoint() is { } ep ? "tcp:" + ep.Port : "pipe",
            endpoint = EndpointFilePath(),
            log = HelperLogPath(),
            lastPingError = _lastPingError,
            lastLog,
            hint = running
                ? "Service phone-box-helper is running — the Hyper-V widget can list VMs."
                : installed
                    ? "Service phone-box-helper is installed but not answering. Click Start (UAC), or check services.msc and hyperv-helper.log."
                    : "Install helper once (UAC) — creates Windows service phone-box-helper (LocalSystem).",
        };
    }

    private static string? _lastPingError;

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
            var resp = await CallAsync("""{"op":"ping"}""", ct, timeoutMs: 2500);
            using var doc = JsonDocument.Parse(resp);
            var ok = doc.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            if (ok) _lastPingError = null;
            else _lastPingError = "ping returned not-ok";
            return ok;
        }
        catch (Exception ex)
        {
            _lastPingError = ex.GetType().Name + ": " + ex.Message;
            try { Log("ping fail: " + _lastPingError); } catch { /* ignore */ }
            return false;
        }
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

    public static async Task<object> RequestElevatedInstallAsync(CancellationToken ct)
        => await RequestElevatedAsync("--hyperv-helper-install", ct, "install");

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
            linked.CancelAfter(TimeSpan.FromSeconds(120));
            await p.WaitForExitAsync(linked.Token);
            var running = false;
            for (var i = 0; i < 40 && !running; i++)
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
                    service = ServiceName,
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
                service = ServiceName,
                log = HelperLogPath(),
                lastLog = logTail,
                error = p.ExitCode == 0
                    ? (running ? null : "Service started but the helper pipe is not answering. Check services.msc › " + ServiceName + " and " + HelperLogPath())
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

    /// <summary>Must run elevated. Creates/updates Windows service phone-box-helper and starts it.</summary>
    public static int InstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        var helperExe = HelperExePath();
        if (!File.Exists(helperExe))
        {
            Log("install: missing helper exe " + helperExe);
            return 3;
        }
        try
        {
            // Drop legacy scheduled task + any stuck helper processes holding the pipe.
            CleanupLegacyTask();
            StopServiceQuiet();
            KillStrayHelpers(exceptPid: Environment.ProcessId);
            Thread.Sleep(400);

            // Loopback TCP endpoint (port 27865 — not Settings 1766) + shared token.
            WriteEndpointFile(HelperTcpPort, Guid.NewGuid().ToString("N"));
            Log("install: endpoint " + EndpointFilePath() + " port=" + HelperTcpPort);

            var binPath = ServiceBinPath(helperExe);
            Log("install: helper=" + helperExe + " dedicated=" + UsesDedicatedHelper() + " binPath=" + binPath);
            if (ServiceInstalled())
            {
                var cfg = RunTool("sc.exe", ["config", ServiceName, "binPath=", binPath, "start=", "auto", "obj=", "LocalSystem"]);
                Log("install: sc config exit=" + cfg.Code + " out=" + Trunc(cfg.Out) + " err=" + Trunc(cfg.Err));
                if (cfg.Code != 0)
                {
                    StopServiceQuiet();
                    _ = RunTool("sc.exe", ["delete", ServiceName]);
                    Thread.Sleep(500);
                    if (!CreateService(binPath)) return 4;
                }
            }
            else if (!CreateService(binPath))
            {
                return 4;
            }

            _ = RunTool("sc.exe", ["description", ServiceName, "PhoneBox Hyper-V helper (LocalSystem loopback TCP for Get-VM)"]);
            _ = RunTool("sc.exe", ["failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/5000"]);
            var qc = RunTool("sc.exe", ["qc", ServiceName]);
            Log("install: sc qc " + Trunc(qc.Out, 400));

            return StartElevatedCore();
        }
        catch (Exception ex)
        {
            Log("install: exception " + ex.Message);
            return 4;
        }
    }

    /// <summary>
    /// sc.exe ImagePath. Dedicated <c>PhoneBoxHyperVHelper.exe</c> needs no args (ServiceBase under SCM).
    /// Legacy agent path appends <c>--hyperv-helper</c>. Quote the exe only when the path contains spaces.
    /// </summary>
    internal static string ServiceBinPath(string helperExe)
    {
        // Path.GetFileName is OS-sensitive; Windows install paths must parse on Linux CI too.
        var normalized = helperExe.Replace('\\', '/');
        var dedicated = normalized.EndsWith("/" + DedicatedHelperExeName, StringComparison.OrdinalIgnoreCase)
                        || normalized.Equals(DedicatedHelperExeName, StringComparison.OrdinalIgnoreCase);
        if (dedicated)
            return helperExe.Contains(' ', StringComparison.Ordinal) ? "\"" + helperExe + "\"" : helperExe;
        return helperExe.Contains(' ', StringComparison.Ordinal)
            ? "\"" + helperExe + "\" --hyperv-helper"
            : helperExe + " --hyperv-helper";
    }

    private static bool CreateService(string binPath)
    {
        var create = RunTool("sc.exe",
        [
            "create", ServiceName,
            "binPath=", binPath,
            "start=", "auto",
            "obj=", "LocalSystem",
            "DisplayName=", ServiceDisplayName,
        ]);
        Log("install: sc create exit=" + create.Code + " out=" + Trunc(create.Out) + " err=" + Trunc(create.Err));
        return create.Code == 0;
    }

    public static int StartElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (!ServiceInstalled())
        {
            Log("start: service not installed");
            return 3;
        }
        if (IsRunning())
        {
            Log("start: pipe already up (skip kill)");
            return 0;
        }

        var state = QueryServiceState();
        // Service already hosting the dedicated EXE — never Kill() it; wait or soft-restart via SCM.
        if (ServiceStateLooksActive(state))
        {
            Log("start: service active (" + Trunc(state, 80) + ") — waiting for pipe, no process kill");
            for (var i = 0; i < 80; i++)
            {
                Thread.Sleep(250);
                if (IsRunning())
                {
                    Log("start: pipe up after wait " + ((i + 1) * 250) + "ms");
                    return 0;
                }
            }
            Log("start: service active but pipe dead — soft restart via sc stop/start");
            StopServiceQuiet();
            Thread.Sleep(600);
            return StartElevatedCore();
        }

        // Only when the service is stopped: clear orphaned helper EXEs holding the pipe name.
        KillStrayHelpers(exceptPid: Environment.ProcessId);
        Thread.Sleep(300);
        return StartElevatedCore();
    }

    private static int StartElevatedCore()
    {
        if (IsRunning())
        {
            Log("start: pipe already up");
            return 0;
        }

        var start = RunTool("sc.exe", ["start", ServiceName]);
        Log("start: sc start exit=" + start.Code + " out=" + Trunc(start.Out) + " err=" + Trunc(start.Err));
        var already = (start.Out + start.Err).Contains("1056", StringComparison.Ordinal)
                      || (start.Out + start.Err).Contains("already been started", StringComparison.OrdinalIgnoreCase);
        if (start.Code != 0 && !already) return 5;

        for (var i = 0; i < 80; i++)
        {
            Thread.Sleep(250);
            if (IsRunning())
            {
                Log("start: pipe up after " + ((i + 1) * 250) + "ms");
                return 0;
            }
        }
        Log("start: service launched but pipe not answering. state=" + QueryServiceState() + " log=" + HelperLogPath());
        return 6;
    }

    public static int UninstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        CleanupLegacyTask();
        StopServiceQuiet();
        KillStrayHelpers(exceptPid: Environment.ProcessId);
        Thread.Sleep(400);
        var del = RunTool("sc.exe", ["delete", ServiceName]);
        Log("uninstall: sc delete exit=" + del.Code + " err=" + Trunc(del.Err));
        var ok = del.Code == 0
                 || del.Err.Contains("1060", StringComparison.Ordinal)
                 || del.Out.Contains("1060", StringComparison.Ordinal)
                 || (del.Out + del.Err).Contains("does not exist", StringComparison.OrdinalIgnoreCase);
        return ok ? 0 : 1;
    }

    /// <summary>Non-elevated start attempt (usually needs admin for LocalSystem service).</summary>
    public static bool StartTask()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!ServiceInstalled()) return false;
        var run = RunTool("sc.exe", ["start", ServiceName]);
        if (run.Code != 0 && !(run.Out + run.Err).Contains("1056", StringComparison.Ordinal)) return false;
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (IsRunning()) return true;
        }
        return IsRunning();
    }

    public static bool TaskInstalled() => ServiceInstalled();

    public static bool ServiceInstalled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var q = RunTool("sc.exe", ["query", ServiceName]);
        return q.Code == 0;
    }

    /// <summary>
    /// Entry for <c>--hyperv-helper</c>: classic ServiceBase under SCM (non-interactive),
    /// or a foreground pipe loop when launched manually for debugging.
    /// </summary>
    public static void RunAsService()
    {
        Log("helper: RunAsService interactive=" + Environment.UserInteractive + " user=" + Environment.UserName + " pid=" + Environment.ProcessId);
#if WINDOWS_AGENT
        if (!Environment.UserInteractive)
        {
            System.ServiceProcess.ServiceBase.Run(new HyperVPipeService());
            return;
        }
#endif
        // Manual/debug: run the pipe until cancelled (Ctrl+C not hooked — process lifetime).
        CleanupLegacyTask();
        KillStrayHelpers(exceptPid: Environment.ProcessId);
        RunServerAsync().GetAwaiter().GetResult();
    }

    internal static void LogLine(string message) => Log(message);
    internal static void CleanupLegacyTaskPublic() => CleanupLegacyTask();
    internal static void KillStrayHelpersPublic(int exceptPid) => KillStrayHelpers(exceptPid);

    public static string ReadyMarkerPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "hyperv-helper.ready");

    private static void WriteReadyMarker(bool ready)
    {
        try
        {
            var path = ReadyMarkerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!ready) { File.Delete(path); return; }
            File.WriteAllText(path, DateTime.UtcNow.ToString("o") + " pid=" + Environment.ProcessId + Environment.NewLine);
        }
        catch (Exception ex) { Log("helper: ready marker " + ex.Message); }
    }

    /// <summary>Named-pipe server (LocalSystem). One pipe instance, reconnect after each client.</summary>
    public static async Task RunServerAsync(CancellationToken ct = default)
    {
        Log("helper: starting pipe server " + PipeName + " as " + Environment.UserName + " pid=" + Environment.ProcessId);
        KillStrayHelpers(exceptPid: Environment.ProcessId);
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = await CreateServerPipeWithRetryAsync(ct);
                WriteReadyMarker(true);
                Log("helper: pipe created, waiting for connection");
                while (!ct.IsCancellationRequested)
                {
                    await server.WaitForConnectionAsync(ct);
                    var recreate = false;
                    try
                    {
                        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                        await using var writer = new StreamWriter(server, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
                        var line = await reader.ReadLineAsync(ct);
                        var response = await HandleLineAsync(line);
                        await writer.WriteLineAsync(response.AsMemory(), ct);
                        try { await writer.FlushAsync(ct); } catch { /* ignore */ }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Log("helper: request error " + ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        try
                        {
                            if (server.IsConnected)
                                server.Disconnect();
                        }
                        catch (Exception ex)
                        {
                            Log("helper: disconnect " + ex.Message);
                            recreate = true;
                        }
                    }
                    if (recreate) break; // recreate outer pipe instance
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                WriteReadyMarker(false);
                Log("helper: loop error " + ex.GetType().Name + ": " + ex.Message);
                KillStrayHelpers(exceptPid: Environment.ProcessId);
                try { await Task.Delay(750, ct); } catch { break; }
            }
            finally
            {
                try { server?.Dispose(); } catch { /* ignore */ }
            }
        }
        WriteReadyMarker(false);
        Log("helper: stopped");
    }

    private static async Task<NamedPipeServerStream> CreateServerPipeWithRetryAsync(CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                return CreateServerPipe();
            }
            catch (IOException ex) when (ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
            {
                Log("helper: pipe busy on create attempt " + attempt + " — killing strays");
                KillStrayHelpers(exceptPid: Environment.ProcessId);
                await Task.Delay(400 * attempt, ct);
            }
        }
        return CreateServerPipe();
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
        var security = new PipeSecurity();
        // Session-0 service → interactive user agent: allow Everyone to connect (local machine only).
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            PipeAccessRights.FullControl,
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

    private static void CleanupLegacyTask()
    {
        _ = RunTool("schtasks.exe", ["/End", "/TN", TaskName]);
        var del = RunTool("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
        Log("cleanup: legacy task delete exit=" + del.Code);
    }

    private static void StopServiceQuiet()
    {
        var stop = RunTool("sc.exe", ["stop", ServiceName]);
        Log("stop: sc stop exit=" + stop.Code + " out=" + Trunc(stop.Out));
        for (var i = 0; i < 40; i++)
        {
            var state = QueryServiceState();
            if (state is null or "STOPPED" or "1" or "UNKNOWN") break;
            Thread.Sleep(250);
        }
    }

    private static string QueryServiceState()
    {
        var q = RunTool("sc.exe", ["query", ServiceName]);
        if (q.Code != 0) return "UNKNOWN";
        foreach (var line in (q.Out + "\n" + q.Err).Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("STATE", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return "UNKNOWN";
    }

    /// <summary>True when sc STATE looks like RUNNING / START_PENDING / STOP_PENDING (not stopped).</summary>
    internal static bool ServiceStateLooksActive(string state)
    {
        if (string.IsNullOrWhiteSpace(state) || state == "UNKNOWN") return false;
        var u = state.ToUpperInvariant();
        if (u.Contains("STOPPED", StringComparison.Ordinal)) return false;
        // sc.exe: 2=START_PENDING 3=STOP_PENDING 4=RUNNING
        return u.Contains("RUNNING", StringComparison.Ordinal)
               || u.Contains("PENDING", StringComparison.Ordinal);
    }

    /// <summary>PID of phone-box-helper from <c>sc queryex</c>, or null.</summary>
    internal static int? TryGetServicePid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var q = RunTool("sc.exe", ["queryex", ServiceName]);
        if (q.Code != 0) return null;
        foreach (var line in (q.Out + "\n" + q.Err).Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith("PID", StringComparison.OrdinalIgnoreCase)) continue;
            var colon = t.IndexOf(':');
            if (colon < 0) continue;
            var num = t[(colon + 1)..].Trim();
            if (int.TryParse(num, out var pid) && pid > 0) return pid;
        }
        return null;
    }

    /// <summary>
    /// Kill stuck pipe owners: orphaned <c>PhoneBoxHyperVHelper</c> (never the live service PID),
    /// and legacy <c>PhoneBoxAgent.exe --hyperv-helper</c> only (never -install / -start / -uninstall).
    /// </summary>
    private static void KillStrayHelpers(int exceptPid)
    {
        try
        {
            var servicePid = TryGetServicePid();
            foreach (var p in Process.GetProcessesByName("PhoneBoxHyperVHelper"))
            {
                try
                {
                    if (p.Id == exceptPid) continue;
                    if (servicePid is int spid && p.Id == spid)
                    {
                        Log("cleanup: skip dedicated helper pid=" + p.Id + " (phone-box-helper service)");
                        continue;
                    }
                    Log("cleanup: killing orphan dedicated helper pid=" + p.Id);
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    Log("cleanup: kill dedicated pid=" + p.Id + " " + ex.Message);
                }
            }

            foreach (var p in Process.GetProcessesByName("PhoneBoxAgent"))
            {
                try
                {
                    if (p.Id == exceptPid) continue;
                    var wmic = RunTool("wmic.exe",
                    [
                        "process", "where", "ProcessId=" + p.Id, "get", "CommandLine", "/VALUE",
                    ]);
                    var cl = wmic.Out ?? "";
                    if (!IsLegacyHelperCommandLine(cl))
                        continue;
                    Log("cleanup: killing stray helper pid=" + p.Id + " cmd=" + Trunc(cl));
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    Log("cleanup: kill pid=" + p.Id + " " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Log("cleanup: KillStrayHelpers " + ex.Message);
        }
    }

    /// <summary>
    /// True only for the legacy pipe host arg <c>--hyperv-helper</c>, not install/start/uninstall.
    /// </summary>
    internal static bool IsLegacyHelperCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        // Whole-token match: "--hyperv-helper" must not be a prefix of -install/-start/-uninstall.
        foreach (var raw in commandLine.Split([' ', '\t', '\r', '\n', '"', '='], StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Equals("--hyperv-helper", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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

        // Prefer loopback TCP (dedicated helper). Fall back to legacy named pipe.
        var endpoint = TryReadEndpoint();
        if (endpoint is { } ep)
        {
            var payload = InjectToken(requestJson, ep.Token);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, ep.Port, linked.Token);
            await using var stream = tcp.GetStream();
            await using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            await writer.WriteLineAsync(payload.AsMemory(), linked.Token);
            var resp = await reader.ReadLineAsync(linked.Token);
            if (resp is null) throw new IOException("Hyper-V helper closed the TCP connection");
            return resp;
        }

        await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(Math.Min(timeoutMs, 4000), linked.Token);
        await using var pipeWriter = new StreamWriter(client, Encoding.UTF8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
        using var pipeReader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await pipeWriter.WriteLineAsync(requestJson.AsMemory(), linked.Token);
        var pipeResp = await pipeReader.ReadLineAsync(linked.Token);
        if (pipeResp is null) throw new IOException("Hyper-V helper closed the pipe");
        return pipeResp;
    }

    private static string InjectToken(string requestJson, string token)
    {
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var buf = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject())
                buf[p.Name] = p.Value.Clone();
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("token", token);
                foreach (var (k, v) in buf)
                {
                    if (k.Equals("token", StringComparison.OrdinalIgnoreCase)) continue;
                    writer.WritePropertyName(k);
                    v.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch
        {
            return requestJson;
        }
    }

    internal static (int Port, string Token)? TryReadEndpoint()
    {
        try
        {
            var path = EndpointFilePath();
            if (!File.Exists(path)) return null;
            int? port = null;
            string? token = null;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (key.Equals("port", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out var p))
                    port = p;
                else if (key.Equals("token", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                    token = val;
            }
            if (port is int po && po is > 0 and < 65536 && !string.IsNullOrEmpty(token))
                return (po, token);
        }
        catch { /* ignore */ }
        return null;
    }

    private static void WriteEndpointFile(int port, string token)
    {
        var path = EndpointFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "port=" + port + Environment.NewLine + "token=" + token + Environment.NewLine);
        Log("install: wrote endpoint port=" + port);
        if (OperatingSystem.IsWindows())
            HardenEndpointAclWindows(path);
    }

    [SupportedOSPlatform("windows")]
    private static void HardenEndpointAclWindows(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                sec.RemoveAccessRule(rule);
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            fi.SetAccessControl(sec);
        }
        catch (Exception ex) { Log("install: endpoint acl " + ex.Message); }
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
