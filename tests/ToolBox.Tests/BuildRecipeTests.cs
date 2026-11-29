using Xunit;

namespace ToolBox.Tests;

public sealed class BuildRecipeTests
{
    [Fact]
    public async Task ExternalRecipeIsRelativeToTheManifest()
    {
        await using var s = new Sandbox();
        bool win = OperatingSystem.IsWindows();
        string script = Path.Combine(s.Config, win ? "build from file.ps1" : "build from file.sh");
        string content = win ? "Set-Content -LiteralPath (Join-Path $env:TOOLBOX_OUTPUT artifact) -Value $env:TOOLBOX_RID" :
            "set -eu\nprintf '%s' \"$TOOLBOX_RID\" > \"$TOOLBOX_OUTPUT/artifact\"\n";
        File.WriteAllText(script, content);
        s.Yaml("external", $"package:\n  source:\n    type: script\n    shell: {(win ? "pwsh" : "sh")}\n    file: ../{Path.GetFileName(script)}\n");
        await s.Ok("apply");
        string file = Directory.EnumerateFiles(Path.Combine(s.Pkg, "external"), "artifact", SearchOption.AllDirectories).Single();
        Assert.Equal(win ? "win-x64" : "linux-x64", File.ReadAllText(file).Trim());
    }

    [Fact]
    public async Task RecipeClonesAndPublishesRealSdkApplication()
    {
        await using var s = new Sandbox();
        string repo = Directory.CreateDirectory(Path.Combine(s.Root, "example source repository")).FullName;
        File.WriteAllText(Path.Combine(repo, "Example.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <None Update="message.txt" CopyToOutputDirectory="Always" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(repo, "Program.cs"), """
            using System;
            using System.IO;
            Console.WriteLine(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "message.txt")) + " " + args[0]);
            return 17;
            """);
        File.WriteAllText(Path.Combine(repo, "message.txt"), "compiled");
        async Task Git(params string[] args)
        {
            var git = await s.Run("git", ["-C", repo, "-c", "user.name=ToolBox test", "-c", "user.email=test@localhost", .. args]);
            Assert.True(git.Code == 0, git.Error);
        }
        await Git("init", "-b", "main");
        await Git("add", ".");
        await Git("commit", "-m", "Test project");
        string gitObject = Directory.EnumerateFiles(Path.Combine(repo, ".git", "objects"), "*", SearchOption.AllDirectories).First();
        var originalAttributes = File.GetAttributes(gitObject);
        s.Yaml("example", """
            package:
              source:
                type: script
                env:
                  RECIPE_REPO: SOURCE_REPO
                scripts:
                  windows:
                    shell: pwsh
                    run: |
                      git clone --quiet -- "$env:RECIPE_REPO" src
                      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                      dotnet publish src/Example.csproj -c Release --disable-build-servers -o "$env:TOOLBOX_OUTPUT"
                      exit $LASTEXITCODE
                  linux:
                    shell: sh
                    run: |
                      set -eu
                      git clone --quiet -- "$RECIPE_REPO" src
                      dotnet publish src/Example.csproj -c Release --disable-build-servers -o "$TOOLBOX_OUTPUT"
              expose:
                from-source: Example
            """.Replace("SOURCE_REPO", Sandbox.Q(repo)));
        await s.Ok("apply");
        var example = await s.Run(Path.Combine(s.Bin, "from-source" + Sandbox.Extension), "two words");
        Assert.True(example.Code == 17, example.Error);
        Assert.Equal("compiled two words", example.Out.Trim());
        Assert.Equal(originalAttributes, File.GetAttributes(gitObject));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Directory.GetParent(s.Pkg)!.FullName, "staging")));
    }
}
