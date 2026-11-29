using System.Xml.Linq;
using ToolBox;
using Xunit;

namespace ToolBox.Tests;

internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Windows Job Objects"; }
}

public sealed class PlatformTests
{
    [Fact]
    public void UserSchedulesUseLocalThreeAmAndStableExecutable()
    {
        const string command = @"C:\User Space\ToolBox\bin\toolbox.exe";
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        foreach (bool daily in new[] { false, true })
        {
            var task = Integration.TaskDefinition(command, "S-1-5-21-123", daily);
            Assert.Equal(command, task.Descendants(ns + "Command").Single().Value);
            Assert.Equal("InteractiveToken", task.Descendants(ns + "LogonType").Single().Value);
            Assert.Equal("LeastPrivilege", task.Descendants(ns + "RunLevel").Single().Value);
            Assert.Equal(daily ? "update" : "agent start", task.Descendants(ns + "Arguments").Single().Value);
            Assert.Equal("false", task.Descendants(ns + "StartWhenAvailable").Single().Value);
            if (daily)
            {
                Assert.EndsWith("T03:00:00", task.Descendants(ns + "StartBoundary").Single().Value);
                Assert.Equal("1", task.Descendants(ns + "DaysInterval").Single().Value);
            }
        }
        var units = Integration.UnitDefinitions("/home/test user/.local/bin/toolbox", new Locations());
        Assert.Contains("OnCalendar=*-*-* 03:00:00", units["toolbox-maintenance.timer"]);
        Assert.Contains("StandardOutput=null", units["toolbox-agent.service"]);
        Assert.Contains("Persistent=false", units["toolbox-maintenance.timer"]);
        Assert.Contains("ExecStart=\"/home/test user/.local/bin/toolbox\" agent run", units["toolbox-agent.service"]);
        Assert.Contains("ExecStart=\"/home/test user/.local/bin/toolbox\" update\n", units["toolbox-maintenance.service"]);
    }
}
