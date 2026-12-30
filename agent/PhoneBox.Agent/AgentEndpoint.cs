namespace PhoneBox.Agent;

/// <summary>A separate local port allows development checks beside an installed agent.</summary>
public sealed record AgentEndpoint(int Port = LanConfig.FixedPort)
{
    /// <summary>Local Settings UI (HTTP on loopback). Same TCP port as Wi-Fi HTTPS on non-loopback addresses.</summary>
    public string SettingsUrl => $"http://127.0.0.1:{Port}/";

    /// <summary>
    /// Distinct from the legacy 8765 mutex so an orphaned old agent (or abandoned mutex) on 8765 cannot make the
    /// 1766 instance exit before it listens — that looked like "The agent did not answer" in setup.
    /// On Windows use <c>Global\</c> so Session 0 (Windows service) and an interactive launch share one mutex.
    /// </summary>
    public string MutexName
    {
        get
        {
            var local = Port == LanConfig.FixedPort
                ? @"Local\PhoneBox.Agent.1766"
                : Port == 8765
                    ? @"Local\PhoneBox.Agent"
                    : $@"Local\PhoneBox.Agent.{Port}";
            if (!OperatingSystem.IsWindows()) return local;
            return local.StartsWith(@"Local\", StringComparison.Ordinal)
                ? @"Global\" + local[@"Local\".Length..]
                : local;
        }
    }

    public static AgentEndpoint FromArgs(string[] args)
    {
        var positions = args.Select((arg, i) => (arg, i)).Where(x => x.arg == "--port").ToArray();
        if (positions.Length == 0) return new();
        var index = positions[0].i;
        if (positions.Length != 1 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out var port) || port is < 1024 or > 65535)
            throw new ArgumentException("--port requires one integer between 1024 and 65535");
        return new(port);
    }
}
