using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class HyperVHelperTests
{
    [Fact]
    public void StatusOnNonWindowsReportsWindowsOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        var json = System.Text.Json.JsonSerializer.Serialize(HyperVHelper.Status());
        Assert.Contains("Windows only", json, StringComparison.Ordinal);
    }

    [Fact]
    public void PipeAndServiceNamesAreStable()
    {
        Assert.Equal("PhoneBox.HyperV", HyperVHelper.PipeName);
        Assert.Equal("phone-box-helper", HyperVHelper.ServiceName);
        Assert.Equal("PhoneBoxHyperVHelper", HyperVHelper.TaskName);
        Assert.Equal("PhoneBoxHyperVHelper.exe", HyperVHelper.DedicatedHelperExeName);
        Assert.Equal(27865, HyperVHelper.HelperTcpPort);
        Assert.NotEqual(1766, HyperVHelper.HelperTcpPort);
    }

    [Theory]
    [InlineData(@"C:\PhoneBox\PhoneBoxHyperVHelper.exe", @"C:\PhoneBox\PhoneBoxHyperVHelper.exe")]
    [InlineData(@"C:\Program Files\PhoneBox\PhoneBoxHyperVHelper.exe", @"""C:\Program Files\PhoneBox\PhoneBoxHyperVHelper.exe""")]
    [InlineData(@"C:\PhoneBox\PhoneBoxAgent.exe", @"C:\PhoneBox\PhoneBoxAgent.exe --hyperv-helper")]
    [InlineData(@"C:\Program Files\PhoneBox\PhoneBoxAgent.exe", @"""C:\Program Files\PhoneBox\PhoneBoxAgent.exe"" --hyperv-helper")]
    public void ServiceBinPathQuotesAndArgs(string exe, string expected)
        => Assert.Equal(expected, HyperVHelper.ServiceBinPath(exe));

    [Theory]
    [InlineData(@"CommandLine=""C:\app\PhoneBoxAgent.exe"" --hyperv-helper", true)]
    [InlineData(@"C:\app\PhoneBoxAgent.exe --hyperv-helper", true)]
    [InlineData(@"C:\app\PhoneBoxAgent.exe --hyperv-helper-install", false)]
    [InlineData(@"C:\app\PhoneBoxAgent.exe --hyperv-helper-start", false)]
    [InlineData(@"C:\app\PhoneBoxAgent.exe --hyperv-helper-uninstall", false)]
    [InlineData(@"C:\app\PhoneBoxAgent.exe", false)]
    [InlineData("", false)]
    public void LegacyHelperCommandLineIsExactToken(string cl, bool expected)
        => Assert.Equal(expected, HyperVHelper.IsLegacyHelperCommandLine(cl));

    [Theory]
    [InlineData("STATE              : 4  RUNNING", true)]
    [InlineData("STATE              : 2  START_PENDING", true)]
    [InlineData("STATE              : 3  STOP_PENDING", true)]
    [InlineData("STATE              : 1  STOPPED", false)]
    [InlineData("UNKNOWN", false)]
    [InlineData("", false)]
    public void ServiceStateLooksActiveParsesScOutput(string state, bool expected)
        => Assert.Equal(expected, HyperVHelper.ServiceStateLooksActive(state));
}
