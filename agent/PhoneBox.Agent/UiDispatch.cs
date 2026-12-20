using System.Windows.Forms;

namespace PhoneBox.Agent;

/// <summary>Marshal work onto the tray STA UI thread (WebView2 / WinForms windows).</summary>
public static class UiDispatch
{
    private static Control? _invoker;

    public static void Register(Control invoker) => _invoker = invoker;

    public static bool IsReady => _invoker is { IsHandleCreated: true };

    /// <summary>Run on the UI thread and wait for a result (API handlers call this).</summary>
    public static T Run<T>(Func<T> work, TimeSpan? timeout = null)
    {
        var invoker = _invoker;
        if (invoker is { IsHandleCreated: true })
        {
            T? result = default;
            Exception? error = null;
            using var done = new ManualResetEventSlim(false);
            try
            {
                invoker.BeginInvoke(() =>
                {
                    try { result = work(); }
                    catch (Exception ex) { error = ex; }
                    finally { done.Set(); }
                });
            }
            catch
            {
                return RunOnNewSta(work);
            }
            if (!done.Wait(timeout ?? TimeSpan.FromSeconds(90)))
                throw new TimeoutException("UI thread did not respond");
            if (error is not null) throw error;
            return result!;
        }
        return RunOnNewSta(work);
    }

    private static T RunOnNewSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                result = work();
            }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
            // Keep the STA alive while any PhoneBox Agents window is open.
            if (AiAgentsHost.HasOpenWindow)
                Application.Run();
        })
        {
            IsBackground = true,
            Name = "phonebox-ui",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!done.Wait(TimeSpan.FromSeconds(90)))
            throw new TimeoutException("UI thread did not start");
        if (error is not null) throw error;
        return result!;
    }
}
