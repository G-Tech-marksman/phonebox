using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Windows service <c>phone-box-agent</c>: LocalSystem auto-start so the agent listens after reboot
/// without an interactive login (pairing / Settings HTTP / phone Wi-Fi). Mirrors
/// <see cref="HyperVHelper"/> install via <c>sc.exe</c> + elevated <c>--install-service</c>.
/// </summary>
public static class AgentWindowsService
{
    public const string ServiceName = "phone-box-agent";
    public const string ServiceDisplayName = "PhoneBox Agent";
    public const string ServiceArg = "--service";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static volatile bool _serviceMode;

    /// <summary>True when this process was started for SCM (<c>--service</c>) or marked as such.</summary>
    public static bool IsServiceMode => _serviceMode;

    public static void MarkServiceMode() => _serviceMode = true;

    /// <summary>Test helper: clear the process-wide service-mode flag.</summary>
    internal static void ResetServiceModeForTests() => _serviceMode = false;

    public static string ProfilePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "agent-service.json");

    public static string LogPath()
    {
        try
        {
            var dir = Path.GetDirectoryName(AgentExePath());
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return Path.Combine(dir, "agent-service.log");
        }
        catch { /* fall through */ }
        return Path.Combine(Path.GetTempPath(), "PhoneBox-agent-service.log");
    }

    public static string AgentExePath()
    {
        var installed = Path.Combine(AppPaths.InstallDir, "PhoneBoxAgent.exe");
        if (OperatingSystem.IsWindows() && File.Exists(installed)) return installed;
        return Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "PhoneBoxAgent.exe");
    }

    /// <summary>
    /// Load ProgramData profile so LocalSystem uses the installing user's config/install folders
    /// (pairing token, Settings, Updates). Safe no-op when missing.
    /// </summary>
    public static void ApplyProfilePaths()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var path = ProfilePath();
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var profile = JsonSerializer.Deserialize<ServiceProfile>(json, JsonOpts);
            if (profile is null) return;
            if (!string.IsNullOrWhiteSpace(profile.ConfigDir) && !string.IsNullOrWhiteSpace(profile.LocalDir))
                AppPaths.ApplyWindowsServiceProfile(profile.ConfigDir, profile.LocalDir);
        }
        catch (Exception ex)
        {
            Log("profile: " + ex.Message);
        }
    }

    public static object Status()
    {
        if (!OperatingSystem.IsWindows())
            return new { ok = false, installed = false, running = false, error = "Windows only" };
        var installed = ServiceInstalled();
        var state = QueryServiceState();
        var running = ServiceStateLooksActive(state);
        return new
        {
            ok = running,
            installed,
            running,
            service = ServiceName,
            serviceState = state,
            serviceMode = IsServiceMode,
            exe = AgentExePath(),
            profile = ProfilePath(),
            configDir = AppPaths.ConfigDir,
            installDir = AppPaths.InstallDir,
            hint = running
                ? "Service phone-box-agent is running — agent stays up after reboot (no Windows login required)."
                : installed
                    ? "Service phone-box-agent is installed but not running. Click Start (UAC)."
                    : "Install once (UAC) — creates Windows service phone-box-agent (LocalSystem, auto-start).",
        };
    }

    public static async Task<object> RequestElevatedInstallAsync(CancellationToken ct)
        => await RequestElevatedAsync("--install-service", ct, "install");

    public static async Task<object> RequestElevatedStartAsync(CancellationToken ct)
        => await RequestElevatedAsync("--start-service", ct, "start");

    public static async Task<object> RequestElevatedUninstallAsync(CancellationToken ct)
        => await RequestElevatedAsync("--uninstall-service", ct, "uninstall");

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
            // Give SCM a moment to report state after install/start.
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(250, ct);
                if (label == "uninstall")
                {
                    if (!ServiceInstalled()) break;
                }
                else if (ServiceStateLooksActive(QueryServiceState())) break;
            }
            if (label == "uninstall")
            {
                var gone = !ServiceInstalled();
                return new { ok = gone, installed = !gone, running = false, exitCode = p.ExitCode };
            }
            var st = Status();
            return new
            {
                ok = p.ExitCode == 0 && ServiceStateLooksActive(QueryServiceState()),
                exitCode = p.ExitCode,
                status = st,
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    /// <summary>Must run elevated. Creates/updates phone-box-agent and starts it.</summary>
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
            WriteProfileFromCurrentUser();
            ApplyProfilePaths();

            // Prefer service over Startup-folder shortcut (login-only).
            TryRemoveStartupShortcut();

            StopServiceQuiet();
            // Stop interactive tray instances holding :1766 (not this elevated installer process).
            KillOtherAgents(exceptPid: Environment.ProcessId);
            Thread.Sleep(400);

            var binPath = ServiceBinPath(exe);
            Log("install: exe=" + exe + " binPath=" + binPath);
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

            _ = RunTool("sc.exe", ["description", ServiceName,
                "PhoneBox desktop agent (LocalSystem). Starts at boot without Windows login; Settings at http://127.0.0.1:1766"]);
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

    public static int StartElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (!ServiceInstalled())
        {
            Log("start: service not installed");
            return 3;
        }
        return StartElevatedCore();
    }

    private static int StartElevatedCore()
    {
        var start = RunTool("sc.exe", ["start", ServiceName]);
        Log("start: sc start exit=" + start.Code + " out=" + Trunc(start.Out) + " err=" + Trunc(start.Err));
        var already = (start.Out + start.Err).Contains("1056", StringComparison.Ordinal)
                      || (start.Out + start.Err).Contains("already been started", StringComparison.OrdinalIgnoreCase);
        if (start.Code != 0 && !already) return 5;

        for (var i = 0; i < 80; i++)
        {
            Thread.Sleep(250);
            if (ServiceStateLooksActive(QueryServiceState()))
            {
                Log("start: service active after " + ((i + 1) * 250) + "ms");
                return 0;
            }
        }
        Log("start: service not active. state=" + QueryServiceState());
        return 6;
    }

    public static int UninstallElevated()
    {
        if (!OperatingSystem.IsWindows()) return 2;
        StopServiceQuiet();
        Thread.Sleep(400);
        var del = RunTool("sc.exe", ["delete", ServiceName]);
        Log("uninstall: sc delete exit=" + del.Code + " err=" + Trunc(del.Err));
        var ok = del.Code == 0
                 || del.Err.Contains("1060", StringComparison.Ordinal)
                 || del.Out.Contains("1060", StringComparison.Ordinal)
                 || (del.Out + del.Err).Contains("does not exist", StringComparison.OrdinalIgnoreCase);
        try { File.Delete(ProfilePath()); } catch { /* ignore */ }
        return ok ? 0 : 1;
    }

    public static bool ServiceInstalled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var q = RunTool("sc.exe", ["query", ServiceName]);
        return q.Code == 0;
    }

    /// <summary>
    /// After self-update / Restart under the service: schedule SCM to start us again once this process has exited.
    /// (A clean SERVICE_STOPPED does not trigger failure-restart actions.)
    /// </summary>
    public static void ScheduleRestartAfterExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = "/c timeout /t 2 /nobreak >nul & \"" + sc + "\" start " + ServiceName,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            _ = Process.Start(psi);
            Log("restart: scheduled sc start " + ServiceName);
        }
        catch (Exception ex)
        {
            Log("restart: schedule failed " + ex.Message);
        }
    }

    /// <summary>sc.exe ImagePath: quoted exe + <c>--service</c>.</summary>
    internal static string ServiceBinPath(string exe)
    {
        var quoted = exe.Contains(' ', StringComparison.Ordinal) ? "\"" + exe + "\"" : exe;
        return quoted + " " + ServiceArg;
    }

    internal static bool ServiceStateLooksActive(string state)
    {
        if (string.IsNullOrWhiteSpace(state) || state == "UNKNOWN") return false;
        var u = state.ToUpperInvariant();
        if (u.Contains("STOPPED", StringComparison.Ordinal)) return false;
        return u.Contains("RUNNING", StringComparison.Ordinal)
               || u.Contains("PENDING", StringComparison.Ordinal);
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

    private static void WriteProfileFromCurrentUser()
    {
        var configDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(configDir) || string.IsNullOrEmpty(localDir))
            throw new InvalidOperationException("Could not resolve ApplicationData / LocalApplicationData for service profile");
        var profile = new ServiceProfile
        {
            ConfigDir = Path.Combine(configDir, AppPaths.AppName),
            LocalDir = Path.Combine(localDir, AppPaths.AppName),
            WrittenUtc = DateTime.UtcNow.ToString("o"),
            User = Environment.UserName,
        };
        var path = ProfilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(profile, JsonOpts), new UTF8Encoding(false));
        Log("install: wrote profile " + path + " config=" + profile.ConfigDir + " local=" + profile.LocalDir);
    }

    private static void TryRemoveStartupShortcut()
    {
        try
        {
            if (File.Exists(AppPaths.StartupShortcut))
            {
                File.Delete(AppPaths.StartupShortcut);
                Log("install: removed Startup shortcut " + AppPaths.StartupShortcut);
            }
        }
        catch (Exception ex)
        {
            Log("install: Startup shortcut " + ex.Message);
        }
    }

    private static void KillOtherAgents(int exceptPid)
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("PhoneBoxAgent"))
            {
                try
                {
                    if (p.Id == exceptPid) continue;
                    Log("install: stopping interactive agent pid=" + p.Id);
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(8000);
                }
                catch (Exception ex)
                {
                    Log("install: kill pid=" + p.Id + " " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Log("install: KillOtherAgents " + ex.Message);
        }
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
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine;
            File.AppendAllText(LogPath(), line);
        }
        catch { /* ignore */ }
    }

    private static string Trunc(string? s, int max = 200)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private sealed class ServiceProfile
    {
        public string ConfigDir { get; set; } = "";
        public string LocalDir { get; set; } = "";
        public string? WrittenUtc { get; set; }
        public string? User { get; set; }
    }
}
