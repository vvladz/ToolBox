using Xunit;

namespace ToolBox.Tests;

public sealed class ManifestTests
{
    [Fact]
    public async Task UnrecognizedCatalogIsNeverReplacedByAnEmptyState()
    {
        await using var s = new Sandbox();
        Directory.CreateDirectory(s.State);
        const string unknown = "{\"unrecognized\":true}";
        File.WriteAllText(s.Catalog, unknown);
        Assert.NotEqual(0, (await s.Cli("apply")).Code);
        Assert.Equal(unknown, File.ReadAllText(s.Catalog));
    }

    [Fact]
    public async Task LinkedManifestDirectoryUsesExternalRelativePathsAndSurvivesBrokenLink()
    {
        await using var s = new Sandbox();
        string external = Directory.CreateDirectory(Path.Combine(s.Root, "my config repo")).FullName;
        string files = Path.Combine(external, "tools");
        await LinkToolsDirectory(s, files);
        File.WriteAllText(Path.Combine(external, "my binary"), "example");
        s.Yaml("app", "package:\n  source:\n    type: local\n    path: ../my binary\n  expose:\n    testcmd: my binary\n");
        await s.Ok("apply");
        string original = File.ReadAllText(s.Catalog);
        Directory.Move(files, files + ".unavailable");
        Assert.NotEqual(0, (await s.Cli("update")).Code);
        Assert.Equal(original, File.ReadAllText(s.Catalog));
        Assert.True(File.Exists(Path.Combine(s.Bin, "testcmd" + Sandbox.Extension)));
        Directory.Move(files + ".unavailable", files);
        File.Delete(Path.Combine(files, "app.yaml"));
        await s.Ok("apply");
        Assert.False(File.Exists(Path.Combine(s.Bin, "testcmd" + Sandbox.Extension)));
        Directory.Delete(s.Tools);
    }

    [Fact]
    public async Task ReferencingEntryKeepsItsIdAndSurvivesAnUnavailableManifest()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string shared = Directory.CreateDirectory(Path.Combine(s.Root, "external", "manifests")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(s.Root, "external", "nested")).FullName;
        await LinkToolsDirectory(s, Path.Combine(nested, "tools"));
        s.Yaml("my-jq", "ref: ../../manifests/jq.yaml");
        Sandbox.CopyProbe(Path.Combine(shared, "payload"));
        string target = Path.Combine(shared, "jq.yaml");
        File.WriteAllText(target, """
            package:
              source:
                type: local
                path: payload
              expose:
                jq: ToolBox.Tests
            process:
              command: jq
              args: [worker, starts.log]
              env:
                PROBE_VALUE: '${MANIFEST_DIR}'
              autostart: true
              stop_timeout: 0.1
            """);

        await s.Ok("update", "my-jq");
        Assert.Contains("my-jq", (await s.Ok("list")).Out);
        await s.Ok("agent", "start");
        string journal = Path.Combine(shared, "starts.log");
        await Sandbox.Until(() => File.Exists(journal) && Sandbox.ReadJournal(journal).Contains(shared), "process in the shared manifest directory");
        string catalog = File.ReadAllText(s.Catalog);
        string status = (await s.Ok("status")).Out;
        Assert.Matches(@"my-jq\s+running", status);

        File.Move(target, target + ".offline");
        var failed = await s.Cli("apply");
        Assert.Equal(1, failed.Code);
        Assert.Contains("my-jq:", failed.Error);
        Assert.Equal(catalog, File.ReadAllText(s.Catalog));
        Assert.Equal(status, (await s.Ok("status")).Out);
        string command = Path.Combine(s.Bin, "jq" + Sandbox.Extension);
        Assert.True(File.Exists(command));

        File.Move(target + ".offline", target);
        File.Delete(Path.Combine(s.Tools, "my-jq.yaml"));
        await s.Ok("apply");
        Assert.False(File.Exists(command));
        Assert.False(Directory.Exists(Path.Combine(s.Pkg, "my-jq")));
        Assert.DoesNotContain("my-jq", (await s.Ok("status")).Out);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task ReferencesResolveOneFullManifestPerEntry()
    {
        await using var s = new Sandbox();
        string target = Path.Combine(s.Config, "common.yaml");
        File.WriteAllText(target, "package:\n  source:\n    type: script\n    shell: sh\n    file: build.sh");
        s.Yaml("first", "ref: ../common.yaml");
        s.Yaml("second", "ref: ../common.yaml");
        s.Yaml("mixed", "ref: ../common.yaml\nvars: {}");
        s.Yaml("chain", "ref: first.yaml");
        s.Yaml("absolute", $"ref: {Sandbox.Q(target)}");
        File.Copy(target, Path.ChangeExtension(target, ".yml"));
        s.Yaml("extension", "ref: ../common.yml");

        await s.WithProfile(() =>
        {
            var set = ManifestSet.Load(new Locations());
            Assert.Equal(new[] { "first", "second" }, set.Valid.Keys.Order().ToArray());
            foreach (var (id, manifest) in set.Valid)
            {
                Assert.Equal(id, manifest.Id);
                Assert.Equal(target, manifest.File);
                Assert.Equal(Path.Combine(s.Config, "build.sh"), manifest.Package!.Build!.File);
            }
            Assert.Contains("only field", set.Errors["mixed"]);
            Assert.Contains("directly", set.Errors["chain"]);
            Assert.Contains("relative", set.Errors["absolute"]);
            Assert.Contains(".yaml", set.Errors["extension"]);
            return Task.CompletedTask;
        });
    }

    private static async Task LinkToolsDirectory(Sandbox s, string target)
    {
        Directory.Move(s.Tools, target);
        if (OperatingSystem.IsWindows())
        {
            string script = Path.Combine(s.Root, "junction.ps1");
            File.WriteAllText(script, "param($Link,$Target)\n$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path $Link -Target $Target | Out-Null");
            var linked = await s.Run("pwsh", "-NoProfile", "-File", script, s.Tools, target);
            Assert.True(linked.Code == 0, linked.Error);
        }
        else Directory.CreateSymbolicLink(s.Tools, target);
    }

    [Fact]
    public async Task OnlyYamlEntriesAreLoadedAndBadVariablesAreIsolated()
    {
        await using var s = new Sandbox();
        s.Yaml("cycle", "vars:\n  a: '${vars.b}'\n  b: '${vars.a}'\nprocess:\n  command: '${vars.a}'\n");
        s.Yaml("good", "process:\n  command: dotnet\n");
        File.WriteAllText(Path.Combine(s.Tools, "good.yml"), "bad: field");
        File.WriteAllText(Path.Combine(s.Tools, "ignored.yml"), "process:\n  command: dotnet");
        var list = await s.Cli("list");
        Assert.NotEqual(0, list.Code);
        Assert.Contains("Variable cycle", list.Out);
        Assert.DoesNotContain("ignored", list.Out);
        var targeted = await s.Ok("update", "good");
        Assert.DoesNotContain("cycle", targeted.Error);
        Assert.Contains("Manifest not found", (await s.Cli("update", "absent")).Error);
    }

    [Fact]
    public async Task PackageAndProcessIdsFollowPlatformCaseRules()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string payload = Path.Combine(s.Root, "payload");
        File.WriteAllText(payload, "example");
        string manifest = $"""
            package:
              source:
                type: local
                path: {Sandbox.Q(payload)}
            process:
              command: {Sandbox.Q(Sandbox.ProbeFile)}
              args: [worker, starts.log]
              stop_timeout: 0.1
            """;
        s.Yaml("Watcher", manifest);
        if (OperatingSystem.IsLinux()) s.Yaml("watcher", manifest);
        await s.Ok("apply");
        await s.Ok("agent", "start");
        Assert.Matches(@"(?m)^Watcher\s", (await s.Ok("list")).Out);
        await s.Ok("start", "watcher");
        string status = (await s.Ok("status")).Out;
        if (OperatingSystem.IsWindows())
        {
            Assert.Matches(@"Watcher\s+running", status);
            await s.Ok("update", "WATCHER");
        }
        else
        {
            Assert.Matches(@"Watcher\s+stopped", status);
            Assert.Matches(@"watcher\s+running", status);
            Assert.NotEqual(0, (await s.Cli("update", "WATCHER")).Code);
            File.Delete(Path.Combine(s.Tools, "watcher.yaml"));
            await s.Ok("apply");
            Assert.True(Directory.Exists(Path.Combine(s.Pkg, "Watcher")));
            Assert.False(Directory.Exists(Path.Combine(s.Pkg, "watcher")));
        }
    }
}
