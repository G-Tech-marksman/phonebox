using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PhoneBox.HyperVHelper;

/// <summary>Named pipe PhoneBox.HyperV — ping / list / act for Get-VM as LocalSystem.</summary>
internal static class PipeServer
{
    public const string PipeName = "PhoneBox.HyperV";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task RunAsync(CancellationToken ct = default)
    {
        Log.Write("pipe starting as " + Environment.UserName + " pid=" + Environment.ProcessId);
        using var mutex = new Mutex(true, @"Global\PhoneBox.HyperV.Helper", out var created);
        if (!created)
            Log.Write("mutex already held — continuing anyway");

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = await CreateWithRetryAsync(ct);
                Log.WriteReady(true);
                Log.Write("pipe ready, waiting for connection");
                while (!ct.IsCancellationRequested)
                {
                    await server.WaitForConnectionAsync(ct);
                    Log.Write("client connected");
                    var recreate = false;
                    try
                    {
                        using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                        await using var writer = new StreamWriter(server, Encoding.UTF8, 4096, leaveOpen: true) { AutoFlush = true };
                        var line = await reader.ReadLineAsync(ct);
                        var response = await HandleAsync(line);
                        await writer.WriteLineAsync(response.AsMemory(), ct);
                        await writer.FlushAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Log.Write("request " + ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        try
                        {
                            if (server.IsConnected) server.Disconnect();
                        }
                        catch (Exception ex)
                        {
                            Log.Write("disconnect " + ex.Message);
                            recreate = true;
                        }
                    }
                    if (recreate) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log.WriteReady(false);
                Log.Write("loop " + ex.GetType().Name + ": " + ex.Message);
                try { await Task.Delay(750, ct); } catch { break; }
            }
            finally
            {
                try { server?.Dispose(); } catch { /* ignore */ }
            }
        }
        Log.WriteReady(false);
        Log.Write("pipe stopped");
        try { mutex.ReleaseMutex(); } catch { /* ignore */ }
    }

    private static async Task<NamedPipeServerStream> CreateWithRetryAsync(CancellationToken ct)
    {
        for (var i = 1; i <= 10; i++)
        {
            try { return Create(); }
            catch (IOException ex) when (ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("pipe busy attempt " + i);
                await Task.Delay(300 * i, ct);
            }
        }
        return Create();
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream Create()
    {
        // Session-0 LocalSystem → interactive user agent. Mirror agent ACL + Authenticated Users.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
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
            pipeSecurity: security);
    }

    private static Task<string> HandleAsync(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return Task.FromResult("""{"ok":false,"error":"empty request"}""");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var o) ? o.GetString() : null;
            return Task.FromResult(op switch
            {
                "ping" => """{"ok":true}""",
                "list" => HandleList(),
                "act" => HandleAct(root),
                _ => """{"ok":false,"error":"unknown op"}""",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts));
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

internal static class Log
{
    private static string LogPath()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(dir)) return Path.Combine(dir, "hyperv-helper.log");
        return Path.Combine(Path.GetTempPath(), "PhoneBox-hyperv-helper.log");
    }

    private static string ReadyPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "hyperv-helper.ready");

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
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!ready) { File.Delete(path); return; }
            File.WriteAllText(path, DateTime.UtcNow.ToString("o") + " pid=" + Environment.ProcessId + Environment.NewLine);
        }
        catch { /* ignore */ }
    }
}
