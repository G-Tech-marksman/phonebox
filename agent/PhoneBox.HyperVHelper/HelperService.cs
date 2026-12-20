using System.ServiceProcess;

namespace PhoneBox.HyperVHelper;

internal sealed class HelperService : ServiceBase
{
    public const string ServiceNameConst = "phone-box-helper";
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public HelperService()
    {
        ServiceName = ServiceNameConst;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        Log.Write("service OnStart pid=" + Environment.ProcessId);
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => PipeServer.RunAsync(_cts.Token), _cts.Token);
    }

    protected override void OnStop() => StopLoop("OnStop");
    protected override void OnShutdown() => StopLoop("OnShutdown");

    private void StopLoop(string reason)
    {
        Log.Write("service " + reason);
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(8)); } catch { /* ignore */ }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }
}
