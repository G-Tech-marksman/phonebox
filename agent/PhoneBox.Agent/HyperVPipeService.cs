using System.ServiceProcess;

namespace PhoneBox.Agent;

/// <summary>
/// Classic Windows ServiceBase host for the Hyper-V named-pipe helper.
/// The generic Host + WinExe path often reports Running without opening the pipe.
/// </summary>
internal sealed class HyperVPipeService : ServiceBase
{
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Mutex? _mutex;

    public HyperVPipeService()
    {
        ServiceName = HyperVHelper.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            HyperVHelper.LogLine("service: OnStart pid=" + Environment.ProcessId + " user=" + Environment.UserName);
            HyperVHelper.CleanupLegacyTaskPublic();
            HyperVHelper.KillStrayHelpersPublic(exceptPid: Environment.ProcessId);
            Thread.Sleep(300);

            _mutex = new Mutex(true, @"Global\PhoneBox.HyperV.Helper", out var createdNew);
            if (!createdNew)
            {
                HyperVHelper.LogLine("service: mutex already held — another helper is active");
                // Still try to serve; previous holder may be dying.
            }

            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => HyperVHelper.RunServerAsync(_cts.Token), _cts.Token);
            HyperVHelper.LogLine("service: pipe loop started");
        }
        catch (Exception ex)
        {
            HyperVHelper.LogLine("service: OnStart failed " + ex);
            ExitCode = 1;
            Stop();
            throw;
        }
    }

    protected override void OnStop() => Shutdown("OnStop");

    protected override void OnShutdown() => Shutdown("OnShutdown");

    private void Shutdown(string reason)
    {
        HyperVHelper.LogLine("service: " + reason);
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(8)); } catch { /* ignore */ }
        try { _mutex?.ReleaseMutex(); } catch { /* ignore */ }
        try { _mutex?.Dispose(); } catch { /* ignore */ }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
        _mutex = null;
    }
}
