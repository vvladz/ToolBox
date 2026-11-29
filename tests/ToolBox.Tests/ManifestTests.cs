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
    public async Task MachineReferenceKeepsItsIdAndSurvivesAnUnavailableManifest()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string shared = Directory.CreateDirectory(Path.Combine(s.Root, "Drive", "manifests")).FullName;
        string machines = Directory.CreateDirectory(Path.Combine(s.Root, "Drive", "machines")).FullName;
        await LinkToolsDirectory(s, Path.Combine(machines, "laptop-a"));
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
        string target = Path.Combine(s.Config, "common.yml");
        File.WriteAllText(target, "package:\n  source:\n    type: script\n    shell: sh\n    file: build.sh");
        s.Yaml("first", "ref: ../common.yml");
        s.Yaml("second", "ref: ../common.yml");
        s.Yaml("mixed", "ref: ../common.yml\nvars: {}");
        s.Yaml("chain", "ref: first.yaml");
        s.Yaml("absolute", $"ref: {Sandbox.Q(target)}");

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
    public async Task BadVariablesAndDuplicateIdsAreIsolated()
    {
        await using var s = new Sandbox();
        s.Yaml("cycle", "vars:\n  a: '${vars.b}'\n  b: '${vars.a}'\nprocess:\n  command: '${vars.a}'\n");
        s.Yaml("good", "process:\n  command: dotnet\n");
        string duplicate = Path.Combine(s.Tools, "GOOD.yml");
        File.WriteAllText(duplicate, "process:\n  command: dotnet\n");
        var list = await s.Cli("list");
        Assert.NotEqual(0, list.Code);
        Assert.Contains("Variable cycle", list.Out);
        Assert.Contains("Duplicate manifest ID", list.Out);
        File.Delete(duplicate);
        var targeted = await s.Ok("update", "GOOD");
        Assert.DoesNotContain("cycle", targeted.Error);
        Assert.Contains("Manifest not found", (await s.Cli("update", "absent")).Error);
    }
}
