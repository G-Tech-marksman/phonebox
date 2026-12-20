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
    }
}
