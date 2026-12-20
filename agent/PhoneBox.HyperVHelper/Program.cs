using System.ServiceProcess;
using PhoneBox.HyperVHelper;

// Dedicated Hyper-V helper EXE — not the tray agent.
//   (no args / service)  → ServiceBase under SCM (phone-box-helper)
//   --console            → foreground pipe for debugging
if (args.Contains("--console", StringComparer.OrdinalIgnoreCase))
{
    await PipeServer.RunAsync();
    return;
}

if (!Environment.UserInteractive)
{
    ServiceBase.Run(new HelperService());
    return;
}

Console.WriteLine("PhoneBoxHyperVHelper — run as Windows service phone-box-helper, or pass --console");
await PipeServer.RunAsync();
