using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace ToolBox.Tests;

public sealed class ProcessTests
{
    [WindowsTheory]
    [InlineData("ordinary")]
    [InlineData("detached")]
    [InlineData("breakaway")]
    public async Task WindowsJobLifetime(string mode)
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string journal = Path.Combine(s.Root, "children");
        s.Yaml("family", $"process:\n  command: {Sandbox.Q(Sandbox.ProbeFile)}\n  args: [family, {Sandbox.Q(journal)}, {mode}]\n  autostart: true\n  stop_timeout: 0.2\n");
        Process? child = null;
        try
        {
            await s.Ok("agent", "start");
            await Sandbox.Until(() => File.Exists(journal + ".created"), "grandchild creation: " + mode);
            child = Process.GetProcessById(int.Parse(File.ReadAllText(journal + ".created")));
            await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(' '), "grandchild did not start: " + mode);
            var status = (await s.Ok("status")).Out;
            int agent = int.Parse(Regex.Match(status, @"Agent running \(PID (\d+)\)").Groups[1].Value);
            int leader = int.Parse(Regex.Match(status, @"family\s+running\s+(\d+)").Groups[1].Value);
            // Kill only the agent. Job handle closure must do the actual cleanup.
            using (var owner = Process.GetProcessById(agent)) { owner.Kill(); await owner.WaitForExitAsync(); }
            await Sandbox.Until(() => !Sandbox.Alive(leader), "leader survived job closure");
            if (mode == "breakaway") Assert.False(child.HasExited);
            else await Sandbox.Until(() => child.HasExited, "ordinary descendant survived job closure");
        }
        finally
        {
            if (child == null && mode == "breakaway")
            {
                await s.Cli("agent", "stop");
                if (File.Exists(journal + ".created"))
                {
                    int pid = int.Parse(File.ReadAllText(journal + ".created"));
                    if (Sandbox.Alive(pid)) child = Process.GetProcessById(pid);
                }
            }
            using (child)
                if (child != null && !child.HasExited && child.MainModule?.FileName == Sandbox.ProbeFile)
                { child.Kill(); await child.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task IndependentShellMayExitAfterAgentIsReady()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        Result result;
        if (OperatingSystem.IsWindows())
        {
            string path = s.Toolbox.Replace("'", "''");
            result = await s.Run("pwsh", "-NoProfile", "-NonInteractive", "-Command", $"& '{path}' agent start\nexit $LASTEXITCODE");
        }
        else result = await s.Run("/bin/sh", "-c", "\"$1\" agent start", "sh", s.Toolbox);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Agent running", (await s.Ok("agent", "status")).Out);
    }

    [Fact]
    public async Task UnrelatedProcessesAndInvalidManifestsKeepTheirPids()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string first = Path.Combine(s.Root, "one.pid"), second = Path.Combine(s.Root, "two.pid");
        string Yaml(string journal) => $"process:\n  command: {Sandbox.Q(Sandbox.ProbeFile)}\n  args: [worker, {Sandbox.Q(journal)}]\n  autostart: true\n  stop_timeout: 0.1\n";
        s.Yaml("one", Yaml(first)); s.Yaml("two", Yaml(second));
        await s.Ok("agent", "start");
        await Sandbox.Until(() => File.Exists(first) && File.Exists(second) && Sandbox.ReadJournal(first).Contains(' ') && Sandbox.ReadJournal(second).Contains(' '), "initial workers");
        int pidOne = int.Parse(Sandbox.JournalLines(first)[0].Split(' ')[0]);
        int pidTwo = int.Parse(Sandbox.JournalLines(second)[0].Split(' ')[0]);
        s.Yaml("one", "process: [");
        s.Yaml("two", Yaml(second) + "  env:\n    PROBE_VALUE: updated\n");
        Assert.NotEqual(0, (await s.Cli("apply")).Code);
        await Sandbox.Until(() => Sandbox.ReadJournal(second).Contains("updated"), "changed worker");
        Assert.True(Sandbox.Alive(pidOne));
        Assert.False(Sandbox.Alive(pidTwo));
        File.Delete(Path.Combine(s.Tools, "one.yaml"));
        await s.Ok("update", "two");
        Assert.True(Sandbox.Alive(pidOne));
        await s.Ok("update");
        await Sandbox.Until(() => !Sandbox.Alive(pidOne), "removed process-only manifest");
    }
}
