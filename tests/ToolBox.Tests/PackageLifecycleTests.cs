using Xunit;

namespace ToolBox.Tests;

public sealed class PackageLifecycleTests
{
    [Fact]
    public async Task TargetedUpdateRefreshesRunningConsumersOfThatPackage()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string source = Path.Combine(s.Root, "portable");
        Sandbox.CopyProbe(source);
        string journal = Path.Combine(s.Root, "consumer.pids");
        s.Yaml("provider", $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(source)}\n  expose:\n    probe-command: ToolBox.Tests\n");
        s.Yaml("consumer", $"process:\n  command: probe-command\n  args: [worker, {Sandbox.Q(journal)}]\n  autostart: false\n  stop_timeout: 0.1\n");
        await s.Ok("apply");
        await s.Ok("agent", "start");
        await s.Ok("start", "consumer");
        await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(' '), "manual consumer start");
        File.WriteAllText(Path.Combine(source, "version.txt"), "two");
        await s.Ok("update", "provider");
        await Sandbox.Until(() => Sandbox.JournalLines(journal).Length == 2, "consumer switched generation");
        Assert.NotEqual(Sandbox.JournalLines(journal)[0], Sandbox.JournalLines(journal)[1]);
        await s.Ok("stop", "consumer");
        File.WriteAllText(Path.Combine(source, "version.txt"), "three");
        await s.Ok("update", "provider");
        Assert.Equal(2, Sandbox.JournalLines(journal).Length);
        Assert.Matches(@"consumer\s+stopped", (await s.Ok("status")).Out);
    }

    [Fact]
    public async Task LaunchFailureAfterPublicationKeepsNewPackageActive()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string source = Path.Combine(s.Root, "package");
        string probe = Sandbox.CopyProbe(source);
        string journal = Path.Combine(s.Root, "started");
        s.Yaml("app", $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(source)}\n  expose:\n    app: ToolBox.Tests\nprocess:\n  command: app\n  args: [worker, {Sandbox.Q(journal)}]\n  autostart: true\n  stop_timeout: 0.1\n");
        await s.Ok("apply");
        await s.Ok("agent", "start");
        await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(' '), "original package process");
        string before = File.ReadAllText(s.Catalog);
        File.WriteAllText(probe, "unusable binary");
        var failed = await s.Cli("update");
        Assert.NotEqual(0, failed.Code);
        string after = File.ReadAllText(s.Catalog);
        Assert.NotEqual(before, after);
        Assert.Contains("failed", (await s.Ok("status")).Out);
        Assert.True(File.Exists(Path.Combine(s.Bin, "app" + Sandbox.Extension)));
        Assert.Equal(after, File.ReadAllText(s.Catalog));
    }

    [Fact]
    public async Task UpdateSwitchesRunningGenerationAndDefersCleanupForPublishedCommand()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string source = Path.Combine(s.Root, "portable");
        Sandbox.CopyProbe(source);
        string journal = Path.Combine(s.Root, "managed.pids"), external = Path.Combine(s.Root, "manual.pid");
        s.Yaml("managed", $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(source)}\n  expose:\n    run-probe: ToolBox.Tests\nprocess:\n  command: run-probe\n  args: [worker, {Sandbox.Q(journal)}]\n  autostart: true\n  stop_timeout: 0.15\n");
        await s.Ok("apply");
        await s.Ok("agent", "start");
        await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(' '), "managed command");
        string alias = Path.Combine(s.Bin, "run-probe" + Sandbox.Extension);
        using var outside = s.Start(alias, "worker", external);
        try
        {
            await Sandbox.Until(() => File.Exists(external) && Sandbox.ReadJournal(external).Contains(' '), "published command");
            string store = Path.Combine(s.Pkg, "managed");
            string old = Assert.Single(Directory.GetDirectories(store));
            File.WriteAllText(Path.Combine(source, "resource.txt"), "second version");
            await s.Ok("update");
            await Sandbox.Until(() => Sandbox.JournalLines(journal).Length == 2, "updated process");
            Assert.Equal(2, Directory.GetDirectories(store).Length);
            Assert.True(File.Exists(Path.Combine(old, "files", "ToolBox.Tests.dll")));
            Assert.False(outside.HasExited);
            File.Delete(Path.Combine(s.Tools, "managed.yaml"));
            await s.Ok("apply");
            Assert.DoesNotContain("managed", (await s.Ok("status")).Out);
            Assert.True(File.Exists(Path.Combine(old, "files", "ToolBox.Tests.dll")));
            if (File.Exists(alias)) Assert.NotEqual(0, (await s.Run(alias, "echo", "x")).Code);
        }
        finally
        {
            if (!outside.HasExited) outside.Kill(true);
            await outside.WaitForExitAsync();
        }
        await s.Ok("apply");
        Assert.False(File.Exists(alias));
        Assert.False(Directory.Exists(Path.Combine(s.Pkg, "managed")));
    }

    [Fact]
    public async Task TwoPackagesCanSwapAliasesAndRetainThemWhenOnePreparationFails()
    {
        await using var s = new Sandbox();
        string src = Path.Combine(s.Root, "payload");
        File.WriteAllText(src, "ready");
        string Spec(string cmd, string path) => $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(path)}\n  expose:\n    {cmd}: payload\n";
        s.Yaml("a", Spec("first", src));
        s.Yaml("b", Spec("second", src));
        await s.Ok("apply");
        s.Yaml("a", Spec("second", src));
        s.Yaml("b", Spec("first", src));
        await s.Ok("apply");
        async Task CheckOwners() => await s.WithProfile(() =>
        {
            var paths = new ToolBox.Locations();
            var state = ToolBox.Catalog.Read(paths);
            Assert.Equal("a", state.Resolve(paths, "second")?.Id);
            Assert.Equal("b", state.Resolve(paths, "first")?.Id);
            return Task.CompletedTask;
        });
        await CheckOwners();
        s.Yaml("a", Spec("first", src + ".missing"));
        s.Yaml("b", Spec("second", src));
        Assert.NotEqual(0, (await s.Cli("update")).Code);
        await CheckOwners();
    }

    [Fact]
    public async Task OnePassTransfersNameFromRemovedManifest()
    {
        await using var s = new Sandbox();
        string file = Path.Combine(s.Root, "payload");
        File.WriteAllText(file, "sample");
        string settings = $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(file)}\n  expose:\n    shared: payload\n";
        s.Yaml("before", settings);
        await s.Ok("apply");
        File.Move(Path.Combine(s.Tools, "before.yaml"), Path.Combine(s.Tools, "after.yaml"));
        await s.Ok("update");
        Assert.True(Directory.Exists(Path.Combine(s.Pkg, "after")));
        Assert.False(Directory.Exists(Path.Combine(s.Pkg, "before")));
        Assert.True(File.Exists(Path.Combine(s.Bin, "shared" + Sandbox.Extension)));
    }
}
