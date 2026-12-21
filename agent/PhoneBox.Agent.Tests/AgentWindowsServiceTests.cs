using PhoneBox.Agent;
using Xunit;

public class AgentWindowsServiceTests
{
    [Fact]
    public void ServiceConstantsMatchScName()
    {
        Assert.Equal("phone-box-agent", AgentWindowsService.ServiceName);
        Assert.Equal("PhoneBox Agent", AgentWindowsService.ServiceDisplayName);
        Assert.Equal("--service", AgentWindowsService.ServiceArg);
    }

    [Theory]
    [InlineData(@"C:\PhoneBox\PhoneBoxAgent.exe", @"C:\PhoneBox\PhoneBoxAgent.exe --service")]
    [InlineData(@"C:\Program Files\PhoneBox\PhoneBoxAgent.exe", @"""C:\Program Files\PhoneBox\PhoneBoxAgent.exe"" --service")]
    public void ServiceBinPathQuotesAndArgs(string exe, string expected)
        => Assert.Equal(expected, AgentWindowsService.ServiceBinPath(exe));

    [Theory]
    [InlineData("STATE              : 4  RUNNING", true)]
    [InlineData("STATE              : 2  START_PENDING", true)]
    [InlineData("STATE              : 1  STOPPED", false)]
    [InlineData("UNKNOWN", false)]
    public void ServiceStateLooksActive(string state, bool expected)
        => Assert.Equal(expected, AgentWindowsService.ServiceStateLooksActive(state));

    [Fact]
    public void StatusIsWindowsOnlyShape()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(AgentWindowsService.Status());
        Assert.Contains("installed", json);
        if (OperatingSystem.IsWindows())
            Assert.Contains("phone-box-agent", json);
        else
            Assert.Contains("Windows only", json);
    }
}
