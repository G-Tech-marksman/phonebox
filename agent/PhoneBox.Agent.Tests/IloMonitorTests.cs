using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class IloMonitorTests
{
    [Theory]
    [InlineData("192.168.1.100", "https://192.168.1.100")]
    [InlineData("https://ilo.example/", "https://ilo.example")]
    [InlineData("http://10.0.0.5", "http://10.0.0.5")]
    public void NormalizeUrl_adds_https_when_missing(string input, string expected) =>
        Assert.Equal(expected, IloMonitor.NormalizeUrl(input));

    [Theory]
    [InlineData("OK", "OK")]
    [InlineData("ok", "OK")]
    [InlineData("Warning", "Warning")]
    [InlineData("Critical", "Critical")]
    [InlineData("", "Unknown")]
    [InlineData(null, "Unknown")]
    public void NormalizeHealth_maps_common_values(string? input, string expected) =>
        Assert.Equal(expected, IloMonitor.NormalizeHealth(input));

    [Fact]
    public async Task FetchRedfish_builds_cpu_and_storage_snapshot()
    {
        using var server = new RedfishStub();
        var cfg = new IloConfig
        {
            Enabled = true,
            Url = server.Url,
            Username = "admin",
            Password = "password",
            TrustCertificate = true,
        };
        var snap = await IloMonitor.FetchRedfishAsync(cfg, CancellationToken.None);
        Assert.True(snap.Configured);
        Assert.True(snap.Available);
        Assert.Null(snap.Error);
        Assert.Equal(2, snap.Cpu!.Sockets);
        Assert.Equal(32, snap.Cpu.TotalCores);
        Assert.Equal(44, snap.Cpu.TemperaturesC["01-CPU 1"]);
        Assert.Equal(46, snap.Cpu.TemperaturesC["02-CPU 2"]);
        Assert.Equal(4, snap.Storage!.TotalDrives);
        Assert.Equal(4, snap.Storage.HealthCounts["OK"]);
        Assert.Equal("Drive 1I:1:1", snap.Storage.Drives[0].Name);
    }

    [Fact]
    public async Task TestAsync_reports_summary()
    {
        using var server = new RedfishStub();
        var result = await IloMonitor.TestAsync(new IloConfig
        {
            Url = server.Url,
            Username = "admin",
            Password = "password",
            TrustCertificate = true,
        });
        Assert.StartsWith("OK —", result);
        Assert.Contains("2 CPU", result);
        Assert.Contains("32 cores", result);
        Assert.Contains("4 drives", result);
    }

    /// <summary>Minimal Redfish surface matching what IloMonitor reads.</summary>
    private sealed class RedfishStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();

        public string Url { get; }

        public RedfishStub()
        {
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(Listen);
        }

        private async Task Listen()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private static async Task Handle(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            var method = ctx.Request.HttpMethod;
            string? json = path switch
            {
                "/redfish/v1/SessionService/Sessions" when method == "POST" => """{"Id":"1"}""",
                "/redfish/v1/Systems" => Members("/redfish/v1/Systems/1"),
                "/redfish/v1/Chassis" => Members("/redfish/v1/Chassis/1"),
                "/redfish/v1/Systems/1/Processors" => """
                    {"Members":[{"TotalCores":16,"Socket":"Cpu1"},{"TotalCores":16,"Socket":"Cpu2"}]}
                    """,
                "/redfish/v1/Chassis/1/Thermal" => """
                    {"Temperatures":[
                      {"Name":"01-CPU 1","ReadingCelsius":44},
                      {"Name":"02-CPU 2","ReadingCelsius":46},
                      {"Name":"Inlet Ambient","ReadingCelsius":22}
                    ]}
                    """,
                "/redfish/v1/Systems/1/Storage" => Members("/redfish/v1/Systems/1/Storage/0"),
                "/redfish/v1/Systems/1/Storage/0" => """
                    {"Drives":[
                      {"@odata.id":"/redfish/v1/Chassis/1/Drives/0"},
                      {"@odata.id":"/redfish/v1/Chassis/1/Drives/1"},
                      {"@odata.id":"/redfish/v1/Chassis/1/Drives/2"},
                      {"@odata.id":"/redfish/v1/Chassis/1/Drives/3"}
                    ]}
                    """,
                "/redfish/v1/Chassis/1/Drives/0" => Drive("0", 1),
                "/redfish/v1/Chassis/1/Drives/1" => Drive("1", 2),
                "/redfish/v1/Chassis/1/Drives/2" => Drive("2", 3),
                "/redfish/v1/Chassis/1/Drives/3" => Drive("3", 4),
                _ => null,
            };

            ctx.Response.StatusCode = json is null ? 404 : 200;
            if (path == "/redfish/v1/SessionService/Sessions" && method == "POST")
                ctx.Response.Headers["X-Auth-Token"] = "test-token";
            if (json is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
            ctx.Response.Close();
        }

        private static string Members(params string[] ids) =>
            JsonSerializer.Serialize(new
            {
                Members = ids.Select(id => new Dictionary<string, string> { ["@odata.id"] = id }).ToArray(),
            });

        private static string Drive(string id, int n) =>
            $"{{\"Id\":\"{id}\",\"Name\":\"Drive 1I:1:{n}\",\"Status\":{{\"Health\":\"OK\"}}}}";

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
