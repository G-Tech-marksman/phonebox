using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PhoneBox.HyperVHelper;

/// <summary>
/// LocalSystem Hyper-V helper endpoint. Uses loopback TCP (not a named pipe) so the
/// interactive tray agent can reach Session-0 without pipe ACL failures.
/// Protocol: one UTF-8 JSON line request → one JSON line response, then close.
/// First property may be <c>token</c> matching ProgramData endpoint file.
/// </summary>
internal static class PipeServer
{
    public const string PipeName = "PhoneBox.HyperV"; // legacy name kept for logs/docs
    /// <summary>Loopback-only helper port — kept far from Settings HTTP :1766.</summary>
    public const int DefaultPort = 27865;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task RunAsync(CancellationToken ct = default)
    {
        Log.Write("endpoint starting as " + Environment.UserName + " pid=" + Environment.ProcessId);
        using var mutex = new Mutex(true, @"Global\PhoneBox.HyperV.Helper", out var created);
        if (!created)
            Log.Write("mutex already held — continuing anyway");

        var (port, token) = EndpointFile.Ensure();
        Log.Write("endpoint listen 127.0.0.1:" + port);

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            Log.WriteReady(true);
            Log.Write("endpoint ready, waiting for connection");

            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Log.Write("accept " + ex.GetType().Name + ": " + ex.Message);
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using (client)
                            await HandleClientAsync(client, token, ct);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("client " + ex.GetType().Name + ": " + ex.Message);
                    }
                }, ct);
            }
        }
        finally
        {
            try { listener?.Stop(); } catch { /* ignore */ }
            Log.WriteReady(false);
            Log.Write("endpoint stopped");
            try { mutex.ReleaseMutex(); } catch { /* ignore */ }
        }
    }

    private static async Task HandleClientAsync(TcpClient client, string token, CancellationToken ct)
    {
        Log.Write("client connected from " + client.Client.RemoteEndPoint);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.UTF8, 4096, leaveOpen: true) { AutoFlush = true };
        var line = await reader.ReadLineAsync(ct);
        var response = HandleLine(line, token);
        await writer.WriteLineAsync(response.AsMemory(), ct);
        await writer.FlushAsync(ct);
    }

    private static string HandleLine(string? line, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(line))
            return """{"ok":false,"error":"empty request"}""";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var got = root.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (!string.Equals(got, expectedToken, StringComparison.Ordinal))
                return """{"ok":false,"error":"unauthorized"}""";
            var op = root.TryGetProperty("op", out var o) ? o.GetString() : null;
            return op switch
            {
                "ping" => """{"ok":true}""",
                "list" => HandleList(),
                "act" => HandleAct(root),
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
            _ => "Restart-VM",
        };
        var force = action is "stop" or "restart" ? " -Force" : "";
        var (code, output, error) = RunPowerShell("Import-Module Hyper-V -ErrorAction Stop; " + verb + " -Name " + safe + force);
        if (code != 0)
            return JsonSerializer.Serialize(new { ok = false, error = FirstLine(error) ?? FirstLine(output) ?? action + " failed" }, JsonOpts);
        return """{"ok":true}""";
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

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        foreach (var line in s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Length > 0) return line;
        return null;
    }
}

/// <summary>%ProgramData%\PhoneBox\hyperv-helper.endpoint — port + token for loopback TCP.</summary>
internal static class EndpointFile
{
    public static string Path =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PhoneBox",
            "hyperv-helper.endpoint");

    public static (int Port, string Token) Ensure()
    {
        try
        {
            var existing = Read();
            if (existing is not null) return existing.Value;
        }
        catch { /* recreate */ }

        var port = PipeServer.DefaultPort;
        var token = Guid.NewGuid().ToString("N");
        Write(port, token);
        return (port, token);
    }

    public static (int Port, string Token)? Read()
    {
        var path = Path;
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
        return null;
    }

    public static void Write(int port, string token)
    {
        var path = Path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "port=" + port + Environment.NewLine + "token=" + token + Environment.NewLine);
        try { HardenAcl(path); } catch { /* best effort */ }
    }

    private static void HardenAcl(string path)
    {
        var fi = new FileInfo(path);
        var sec = fi.GetAccessControl();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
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
}

internal static class Log
{
    private static string LogPath()
    {
        var dir = System.IO.Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(dir)) return System.IO.Path.Combine(dir, "hyperv-helper.log");
        return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PhoneBox-hyperv-helper.log");
    }

    private static string ReadyPath() =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "hyperv-helper.ready");

    public static void Write(string message)
    {
        try { File.AppendAllText(LogPath(), DateTime.Now.ToString("s") + " " + message + Environment.NewLine); }
        catch { /* ignore */ }
    }

    public static void WriteReady(bool ready)
    {
        try
        {
            var path = ReadyPath();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            if (!ready) { File.Delete(path); return; }
            File.WriteAllText(path, DateTime.UtcNow.ToString("o") + " pid=" + Environment.ProcessId + Environment.NewLine);
        }
        catch { /* ignore */ }
    }
}
