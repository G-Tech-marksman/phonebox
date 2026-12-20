using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class HyperVTests
{
    [Theory]
    [InlineData("You do not have permission to complete this task.", true)]
    [InlineData("Access is denied.", true)]
    [InlineData("Get-VM : The term 'Get-VM' is not recognized", false)]
    public void FriendlyErrorMapsPermission(string raw, bool permission)
    {
        var msg = HyperVMonitor.FriendlyError(raw);
        if (permission)
            Assert.Contains("Hyper-V Administrators", msg, StringComparison.OrdinalIgnoreCase);
        else
            Assert.Contains("not installed", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseSingleVmObject()
    {
        const string raw = """
        {"Name":"web-01","Id":"11111111-1111-1111-1111-111111111111","State":"Running","Status":"Operating normally","Uptime":"02:15:30"}
        """;
        var vms = HyperVMonitor.ParseVms(raw);
        var vm = Assert.Single(vms);
        Assert.Equal("11111111-1111-1111-1111-111111111111", vm.Id);
        Assert.Equal("web-01", vm.Name);
        Assert.Equal("running", vm.State);
        Assert.Equal("Operating normally", vm.Status);
        Assert.Equal("02:15:30", vm.Uptime);
    }

    [Fact]
    public void ParseArrayOrdersRunningFirstAndNormalizesStates()
    {
        const string raw = """
        [
          {"Name":"db-off","Id":"22222222-2222-2222-2222-222222222222","State":3,"Status":"Operating normally","Uptime":null},
          {"Name":"app-on","Id":"33333333-3333-3333-3333-333333333333","State":"Running","Status":"Operating normally","Uptime":"1.00:00:00"},
          {"Name":"paused-lab","Id":"44444444-4444-4444-4444-444444444444","State":"Paused","Status":"Operating normally","Uptime":"00:10:00"}
        ]
        """;
        var vms = HyperVMonitor.ParseVms(raw);
        Assert.Equal(3, vms.Count);
        Assert.Equal("app-on", vms[0].Name);
        Assert.Equal("running", vms[0].State);
        Assert.Equal("paused-lab", vms[1].Name);
        Assert.Equal("paused", vms[1].State);
        Assert.Equal("db-off", vms[2].Name);
        Assert.Equal("off", vms[2].State);
        Assert.Null(vms[2].Uptime);
    }

    [Fact]
    public async Task SnapshotAndActUsePowerShellOverride()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-hyperv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfgPath = Path.Combine(dir, "config.json");
            File.WriteAllText(cfgPath, """
                {
                  "pages": [
                    { "id": "p1", "title": "Main", "enabled": true, "widgets": [ { "id": "h1", "type": "hyperv", "x": 0, "y": 0, "w": 6, "h": 4, "options": { "control": true } } ] }
                  ]
                }
                """);
            var started = false;
            var mon = new HyperVMonitor(new ConfigStore(cfgPath), NullLogger<HyperVMonitor>.Instance)
            {
                RunnerOverride = (_, args) =>
                {
                    var cmd = string.Join(' ', args);
                    if (cmd.Contains("Get-VM", StringComparison.Ordinal))
                    {
                        return Task.FromResult((0, """
                            [{"Name":"lab-vm","Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","State":"Off","Status":"Operating normally","Uptime":null}]
                            """, ""));
                    }
                    if (cmd.Contains("Start-VM", StringComparison.Ordinal) && cmd.Contains("lab-vm", StringComparison.Ordinal))
                    {
                        started = true;
                        return Task.FromResult((0, "", ""));
                    }
                    return Task.FromResult((1, "", "unexpected: " + cmd));
                },
            };

            var snap = await mon.SnapshotAsync();
            Assert.True(snap.Available);
            Assert.Null(snap.Error);
            var vm = Assert.Single(snap.Vms);
            Assert.Equal("lab-vm", vm.Name);
            Assert.Equal("off", vm.State);

            Assert.True(mon.ControlAllowed());
            Assert.Null(await mon.ActAsync(vm.Id, "start"));
            Assert.True(started);
            Assert.Equal("unknown VM", await mon.ActAsync("missing", "stop"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LocalCredentialsUseRunAsNotLocalhostCredential()
    {
        var hv = new HyperVConfig { Username = @".\hyper", Password = "secret" };
        Assert.Equal("", HyperVMonitor.EffectiveHost(hv));
        Assert.True(HyperVMonitor.UsesLocalRunAs(hv));
        var script = HyperVMonitor.BuildListScript(hv);
        Assert.Contains("Import-Module Hyper-V", script, StringComparison.Ordinal);
        Assert.Contains("Get-VM", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-ComputerName", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-Credential", script, StringComparison.Ordinal);
        Assert.Equal(("hyper", "."), HyperVMonitor.SplitUser(@".\hyper"));
        Assert.Equal(("k64102338_t2", "."), HyperVMonitor.SplitUser("k64102338_t2"));
    }

    [Fact]
    public void RemoteCredentialsStayInScript()
    {
        var hv = new HyperVConfig { ComputerName = "hv-host", Username = "k64102338_t2", Password = "secret" };
        Assert.Equal("hv-host", HyperVMonitor.EffectiveHost(hv));
        Assert.False(HyperVMonitor.UsesLocalRunAs(hv));
        Assert.Equal(@".\k64102338_t2", HyperVMonitor.CredentialUserName("k64102338_t2"));
        var script = HyperVMonitor.BuildListScript(hv);
        Assert.Contains("-ComputerName 'hv-host'", script, StringComparison.Ordinal);
        Assert.Contains("-Credential $__hvCred", script, StringComparison.Ordinal);
        Assert.Contains(@"ConvertTo-SecureString 'secret'", script, StringComparison.Ordinal);
        Assert.Contains(@".\k64102338_t2", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("User credentials cannot be used for local connections.", "local connection")]
    [InlineData("Get-VM : The user name 'k64102338_t2' is not valid.", "not valid")]
    [InlineData("An error occurred trying to start process 'powershell.exe' with working directory 'C:\\WINDOWS\\system32'. Access is denied.", "Secondary Logon")]
    public void FriendlyErrorMapsCredentialMistakes(string raw, string expect)
    {
        Assert.Contains(expect, HyperVMonitor.FriendlyError(raw), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RunAsWorkDirIsSharedPhoneBoxTempNotUserProfile()
    {
        var cwd = HyperVMonitor.RunAsWorkingDirectory();
        Assert.Contains("PhoneBoxHyperV", cwd, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AppData", cwd, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WrapCommandToFilesCapturesOutput()
    {
        var wrap = HyperVMonitor.WrapCommandToFiles("Get-VM | ConvertTo-Json", @"C:\Windows\Temp\PhoneBoxHyperV\out.txt", @"C:\Windows\Temp\PhoneBoxHyperV\err.txt");
        Assert.Contains("WriteAllText", wrap, StringComparison.Ordinal);
        Assert.Contains("Get-VM | ConvertTo-Json", wrap, StringComparison.Ordinal);
        Assert.Contains("PhoneBoxHyperV", wrap, StringComparison.Ordinal);
    }

    [Fact]
    public void SameWindowsUserDetection()
    {
        Assert.True(HyperVMonitor.IsSameWindowsUser(Environment.UserName));
        Assert.True(HyperVMonitor.IsSameWindowsUser(".\\" + Environment.UserName));
        Assert.False(HyperVMonitor.IsSameWindowsUser("OtherLocalHyperVAdmin"));
    }

    [Fact]
    public async Task SnapshotLocalAccountScriptHasNoCredential()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-hyperv-cred-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfgPath = Path.Combine(dir, "config.json");
            File.WriteAllText(cfgPath, """
                {
                  "hyperV": { "enabled": true, "username": ".\\hyper", "password": "p@ss" },
                  "pages": [
                    { "id": "p1", "title": "Main", "enabled": true, "widgets": [ { "id": "h1", "type": "hyperv", "x": 0, "y": 0, "w": 6, "h": 4 } ] }
                  ]
                }
                """);
            string? seen = null;
            var mon = new HyperVMonitor(new ConfigStore(cfgPath), NullLogger<HyperVMonitor>.Instance)
            {
                RunnerOverride = (_, args) =>
                {
                    seen = string.Join(' ', args);
                    return Task.FromResult((0, """
                        {"Name":"lab-vm","Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","State":"Running","Status":"ok","Uptime":"01:00:00"}
                        """, ""));
                },
            };
            var snap = await mon.SnapshotAsync();
            Assert.True(snap.Available);
            Assert.DoesNotContain("-ComputerName", seen, StringComparison.Ordinal);
            Assert.DoesNotContain("-Credential", seen, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ActRejectedWhenControlOff()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-hyperv-ctl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfgPath = Path.Combine(dir, "config.json");
            File.WriteAllText(cfgPath, """
                {
                  "pages": [
                    { "id": "p1", "title": "Main", "enabled": true, "widgets": [ { "id": "h1", "type": "hyperv", "x": 0, "y": 0, "w": 6, "h": 4, "options": { "control": false } } ] }
                  ]
                }
                """);
            var mon = new HyperVMonitor(new ConfigStore(cfgPath), NullLogger<HyperVMonitor>.Instance)
            {
                RunnerOverride = (_, _) => Task.FromResult((0, """
                    {"Name":"lab-vm","Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","State":"Running","Status":"ok","Uptime":"01:00:00"}
                    """, "")),
            };
            await mon.SnapshotAsync();
            Assert.False(mon.ControlAllowed());
            Assert.Equal("starting and stopping VMs is turned off in the widget's settings", await mon.ActAsync("lab-vm", "stop"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
