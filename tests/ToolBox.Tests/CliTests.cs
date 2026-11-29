using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace ToolBox.Tests;

public sealed class CliTests
{
    [Fact]
    public async Task LocalPublicationIsTransactionalAndPreservesArguments()
    {
        await using var s = new Sandbox();
        string source = Directory.CreateDirectory(Path.Combine(s.Root, "source")).FullName;
        Sandbox.CopyProbe(source);
        string config = $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(source)}\n  expose:\n    probe: ToolBox.Tests\n";
        s.Yaml("probe", config);
        await s.Ok("apply");
        string command = Path.Combine(s.Bin, "probe" + Sandbox.Extension);
        string[] args = ["", "two words", "q\"uote", @"ending\", "%PATH% & $", "тест"];
        var run = await s.Run(command, ["echo", .. args]);
        Assert.True(run.Code == 23, run.Error);
        Assert.Equal(args, JsonSerializer.Deserialize<string[]>(run.Out.Trim()));
        Assert.Contains("probe-stderr", run.Error);
        string original = File.ReadAllText(s.Catalog);
        File.WriteAllText(Path.Combine(source, "data file.txt"), "version two");
        await s.Ok("apply");
        Assert.Equal(original, File.ReadAllText(s.Catalog));
        await s.Ok("update", "probe");
        string updated = File.ReadAllText(s.Catalog);
        Assert.NotEqual(original, updated);
        s.Yaml("probe", config.Replace("probe: ToolBox.Tests", "probe: missing-executable"));
        Assert.NotEqual(0, (await s.Cli("update")).Code);
        Assert.Equal(updated, File.ReadAllText(s.Catalog));
        s.Yaml("probe", "package: [");
        Assert.NotEqual(0, (await s.Cli("apply")).Code);
        Assert.True(File.Exists(command));
        string elsewhere = Path.Combine(s.Root, "missing tools");
        Directory.Move(s.Tools, elsewhere);
        Assert.NotEqual(0, (await s.Cli("apply")).Code);
        Assert.True(File.Exists(command));
        Directory.Move(elsewhere, s.Tools);
        File.Delete(Path.Combine(s.Tools, "probe.yaml"));
        await s.Ok("apply");
        Assert.False(File.Exists(command));
        Assert.False(Directory.Exists(Path.Combine(s.Pkg, "probe")));
        Assert.True(File.Exists(Path.Combine(source, "data file.txt")));
    }

    [Fact]
    public async Task PlatformRecipesAndForeignCommands()
    {
        await using var s = new Sandbox();
        string marker = Path.Combine(s.Root, "count");
        File.WriteAllText(Path.Combine(s.Config, "secrets.json"), """{"test":{"value":"private-test-value"}}""");
        string yaml = """
            package:
              source:
                type: script
                env:
                  CHECK: "${secrets.test.value}"
                  COUNT: MARKER
                scripts:
                  windows:
                    shell: pwsh
                    run: |
                      if ($env:CHECK -ne 'private-test-value') { exit 9 }
                      Add-Content -LiteralPath $env:COUNT -Value ok
                      Set-Content -LiteralPath (Join-Path $env:TOOLBOX_OUTPUT 'payload') -Value 'ok'
                  linux:
                    shell: sh
                    run: |
                      set -eu
                      test "$CHECK" = 'private-test-value'
                      echo ok >> "$COUNT"
                      echo ok > "$TOOLBOX_OUTPUT/payload"
              expose:
                sample: payload
            """.Replace("MARKER", Sandbox.Q(marker));
        s.Yaml("builder", yaml);
        Directory.CreateDirectory(s.Bin);
        string alias = Path.Combine(s.Bin, "sample" + Sandbox.Extension);
        File.WriteAllText(alias, "foreign");
        Assert.NotEqual(0, (await s.Cli("apply")).Code);
        Assert.Equal("foreign", File.ReadAllText(alias));
        File.Delete(alias);
        await s.Ok("apply");
        await s.Ok("apply");
        Assert.Equal(2, File.ReadAllLines(marker).Length);
        await s.Ok("update");
        Assert.Equal(3, File.ReadAllLines(marker).Length);
        string catalog = File.ReadAllText(s.Catalog);
        Assert.DoesNotContain("private-test-value", catalog);
        s.Yaml("builder", yaml.Replace("Add-Content -LiteralPath", "[Console]::Error.WriteLine($env:CHECK)\n          exit 17\n          Add-Content -LiteralPath")
            .Replace("set -eu", "echo \"$CHECK\" >&2\n          exit 17\n          set -eu"));
        var fail = await s.Cli("update");
        Assert.NotEqual(0, fail.Code);
        Assert.Contains("17", fail.Error);
        Assert.Contains("[redacted]", fail.Error);
        Assert.Equal(catalog, File.ReadAllText(s.Catalog));
        Assert.DoesNotContain("private-test-value", fail.Error);
    }

    [Fact]
    public async Task AgentHonorsStopThenApplyAndStreamsBothPipes()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string journal = Path.Combine(s.Root, "pids");
        const string value = "worker-private-fixture";
        const string reference = "${secrets.worker.value}";
        File.WriteAllText(Path.Combine(s.Config, "secrets.json"), JsonSerializer.Serialize(new { worker = new { value } }));
        s.Yaml("worker", $"process:\n  command: {Sandbox.Q(Sandbox.ProbeFile)}\n  args: [worker, {Sandbox.Q(journal)}]\n  autostart: true\n  restart: always\n  restart_delay: 0.2\n  stop_timeout: 0.2\n  env:\n    PROBE_VALUE: '{reference}'\n");
        string witness = Path.Combine(s.Root, "witness.pids");
        s.Yaml("witness", $"process:\n  command: {Sandbox.Q(Sandbox.ProbeFile)}\n  args: [worker, {Sandbox.Q(witness)}]\n  stop_timeout: 0.1\n");
        var offline = await s.Cli("start", "worker");
        Assert.NotEqual(0, offline.Code);
        Assert.Contains("toolbox agent start", offline.Error);
        Assert.False(File.Exists(journal));
        await Task.WhenAll(s.Ok("agent", "start"), s.Ok("agent", "start"));
        await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(value), "initial worker");
        await s.Ok("start", "witness");
        await Sandbox.Until(() => File.Exists(witness) && Sandbox.ReadJournal(witness).Contains(' '), "witness environment");
        Assert.DoesNotContain(value, Sandbox.ReadJournal(witness));
        Assert.DoesNotContain(value, (await s.Ok("status")).Out);
        await s.Ok("stop", "witness");
        using (var monitor = s.Start(s.Toolbox, "agent", "monitor", "worker"))
        {
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var lines = new List<string>();
            while (!lines.Any(l => l.Contains("tick-err")) || !lines.Any(l => l.Contains("tick-out")))
                lines.Add(await monitor.StandardOutput.ReadLineAsync(timer.Token) ?? throw new EndOfStreamException());
            Assert.DoesNotContain(lines, l => l.Contains("Started"));
            Assert.DoesNotContain(lines, l => l.Contains('\u001b'));
            monitor.Kill(); await monitor.WaitForExitAsync();
        }
        int first = int.Parse(Sandbox.JournalLines(journal)[0].Split(' ')[0]);
        await s.Ok("stop", "worker");
        await Sandbox.Until(() => !Sandbox.Alive(first), "worker stop");
        await Task.Delay(400);
        Assert.Single(Sandbox.JournalLines(journal));
        await s.Ok("apply");
        await Sandbox.Until(() => Sandbox.JournalLines(journal).Length == 2, "autostart restored");
        await s.Ok("update");
        Assert.Equal(2, Sandbox.JournalLines(journal).Length);
        using (var crash = Process.GetProcessById(int.Parse(Sandbox.JournalLines(journal)[1].Split(' ')[0]))) crash.Kill();
        await Sandbox.Until(() => Sandbox.JournalLines(journal).Length == 3, "restart policy");
        string yaml = File.ReadAllText(Path.Combine(s.Tools, "worker.yaml")).Replace("autostart: true", "autostart: false");
        s.Yaml("worker", yaml);
        await s.Ok("apply");
        Assert.Contains("stopped", (await s.Ok("status")).Out);
        await s.Ok("start", "worker");
        await s.Ok("update", "worker");
        Assert.Contains("stopped", (await s.Ok("status")).Out);
        File.Delete(Path.Combine(s.Tools, "worker.yaml"));
        await s.Ok("apply");
        Assert.DoesNotContain("worker", (await s.Ok("status")).Out);
    }
}
