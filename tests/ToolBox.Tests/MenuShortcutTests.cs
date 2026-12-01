using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class MenuShortcutTests
{
    private static Locations Profile(Sandbox s) => OperatingSystem.IsWindows()
        ? new Locations { ApplicationsMenu = Path.Combine(s.Root, "Start Menu", "Programs", "ToolBox") }
        : new Locations();

    [Fact]
    public void DesktopEntryKeepsReservedCharactersInOneLiteralArgument()
    {
        string entry = MenuShortcuts.DesktopEntry("Viewer", "/opt/apps/50% $name \"test\"=`file`");
        string exec = entry.Split('\n').Single(line => line.StartsWith("Exec=", StringComparison.Ordinal));
        Assert.StartsWith("Exec=/bin/sh -c ", exec);
        Assert.EndsWith("""
            "/opt/apps/50%% \\$name \\"test\\"=\\`file\\`"
            """, exec);
    }

    [Fact]
    public async Task MenuEntryFollowsTheInstalledVersionAndItsManifest()
    {
        await using var s = new Sandbox();
        await s.WithProfile(async () =>
        {
            var paths = Profile(s);
            using var http = new HttpClient();
            var packages = new Packages(paths, http);
            string input = Directory.CreateDirectory(Path.Combine(s.Root, "input", "bin")).FullName;
            string executable = Path.Combine(input, "Viewer" + Sandbox.Extension);
            File.Copy(Sandbox.ProbeFile, executable);
            string source = $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(Path.GetDirectoryName(input)!)}\n";
            string spec = source + "  shortcuts:\n    Image Viewer: bin/Viewer\n";
            s.Yaml("viewer", spec);
            Assert.Equal(0, await packages.Apply(false, null, default));
            string link = Assert.Single(Directory.GetFiles(paths.ApplicationsMenu));
            string Target() => Path.Combine(Catalog.Content(paths, "viewer", Catalog.Read(paths).Packages["viewer"]), "bin", Path.GetFileName(executable));
            string original = Target();
            CheckMenuEntry(link, original);
            Assert.Empty(Directory.GetFiles(s.Bin));

            var written = File.GetLastWriteTimeUtc(link);
            File.WriteAllText(Path.Combine(input, "version.txt"), "second");
            Assert.Equal(0, await packages.Apply(false, null, default));
            Assert.Equal(written, File.GetLastWriteTimeUtc(link));
            Assert.Equal(original, Target());
            File.Delete(link);
            Assert.Equal(0, await packages.Apply(false, null, default));
            CheckMenuEntry(link, original);
            Assert.Equal(0, await packages.Apply(true, "viewer", default));
            Assert.NotEqual(original, Target());
            CheckMenuEntry(link, Target());

            s.Yaml("viewer", source);
            Assert.Equal(0, await packages.Apply(false, null, default));
            Assert.False(File.Exists(link));
            Assert.True(File.Exists(Target()));
            s.Yaml("viewer", spec);
            Assert.Equal(0, await packages.Apply(false, null, default));
            Assert.True(File.Exists(link));
            File.Delete(Path.Combine(s.Tools, "viewer.yaml"));
            Assert.Equal(0, await packages.Apply(false, null, default));
            Assert.False(File.Exists(link));
        });
    }

    private static void CheckMenuEntry(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("Image Viewer.lnk", Path.GetFileName(link));
            CheckShellLink(link, target);
        }
        else
        {
            Assert.EndsWith(".desktop", link);
            string[] lines = File.ReadAllLines(link);
            Assert.Contains("[Desktop Entry]", lines);
            Assert.Contains("Type=Application", lines);
            Assert.Contains("Name=Image Viewer", lines);
            Assert.Contains($"Exec=\"{target}\"", lines);
            Assert.Contains("Path=" + Path.GetDirectoryName(target), lines);
            Assert.Contains("Terminal=false", lines);
            Assert.True(File.GetUnixFileMode(target).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckShellLink(string file, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic link = shell.CreateShortcut(file);
            try
            {
                Assert.Equal(target, (string)link.TargetPath, ignoreCase: true);
                Assert.Equal(Path.GetDirectoryName(target), (string)link.WorkingDirectory, ignoreCase: true);
                Assert.Equal(target + ",0", ((string)link.IconLocation).Replace(", 0", ",0"), ignoreCase: true);
            }
            finally { Marshal.FinalReleaseComObject((object)link); }
        }
        finally { Marshal.FinalReleaseComObject((object)shell); }
    }

    [Fact]
    public async Task FailedPublicationPreservesWorkingAndForeignShortcuts()
    {
        await using var s = new Sandbox();
        await s.WithProfile(async () =>
        {
            var paths = Profile(s);
            using var http = new HttpClient();
            var packages = new Packages(paths, http);
            var menu = new MenuShortcuts(paths);
            string input = Directory.CreateDirectory(Path.Combine(s.Root, "input")).FullName;
            File.Copy(Sandbox.ProbeFile, Path.Combine(input, "Viewer" + Sandbox.Extension));
            string spec = $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(input)}\n  shortcuts:\n";
            s.Yaml("one", spec + "    Image Viewer: Viewer\n    Second View: Viewer");
            Assert.Equal(0, await packages.Apply(false, null, default));
            string view = menu.FilePath("Image Viewer"), other = menu.FilePath("Second View");
            var original = Catalog.Read(paths).Packages["one"];
            string target = Path.Combine(Catalog.Content(paths, "one", original), "Viewer" + Sandbox.Extension);

            s.Yaml("two", spec + "    Image Viewer: Viewer");
            Assert.Equal(1, await packages.Apply(false, null, default));
            Assert.Equal(1, await packages.Apply(true, "two", default));
            Assert.False(Catalog.Read(paths).Packages.ContainsKey("two"));
            CheckMenuEntry(view, target);

            File.WriteAllText(other, "user file");
            File.WriteAllText(Path.Combine(input, "version.txt"), "second");
            Assert.Equal(1, await packages.Apply(true, "one", default));
            Assert.Equal(original.Generation, Catalog.Read(paths).Packages["one"].Generation);
            CheckMenuEntry(view, target);
            File.Delete(Path.Combine(s.Tools, "two.yaml"));
            File.Delete(Path.Combine(s.Tools, "one.yaml"));
            Assert.Equal(0, await packages.Apply(false, null, default));
            Assert.False(File.Exists(view));
            Assert.Equal("user file", File.ReadAllText(other));

            s.Yaml("two", spec + "    Second View: Viewer");
            Assert.Equal(1, await packages.Apply(false, null, default));
            Assert.Equal("user file", File.ReadAllText(other));
            Assert.False(Catalog.Read(paths).Packages.ContainsKey("two"));
        });
    }
}
