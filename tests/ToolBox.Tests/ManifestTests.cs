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
        Directory.Move(s.Tools, files);
        if (OperatingSystem.IsWindows())
        {
            string script = Path.Combine(s.Root, "junction.ps1");
            File.WriteAllText(script, "param($Link,$Target)\n$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path $Link -Target $Target | Out-Null");
            var linked = await s.Run("pwsh", "-NoProfile", "-File", script, s.Tools, files);
            Assert.True(linked.Code == 0, linked.Error);
        }
        else Directory.CreateSymbolicLink(s.Tools, files);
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
