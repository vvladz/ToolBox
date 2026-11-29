using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class ArtifactTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> serve) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(serve(request));
    }

    private static byte[] Zip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("release/bin/probe" + Sandbox.Extension).Open());
            writer.Write("version 1");
        }
        return buffer.ToArray();
    }

    private static Manifest Tool(PackageSpec p, Sandbox s) => new("pkg", Path.Combine(s.Tools, "pkg.yaml"), p, null);
    private static PackageSpec Package(string type, string input) =>
        new(type, input, "latest", null, null, null, null, new() { ["probe"] = "probe" });
    private static (string Work, string Output) Stage(Sandbox s)
    {
        string stage = Path.Combine(s.Root, Guid.NewGuid().ToString("N"));
        return (Directory.CreateDirectory(Path.Combine(stage, "work")).FullName, Directory.CreateDirectory(Path.Combine(stage, "files")).FullName);
    }

    [Fact]
    public async Task ConditionalDownloadAndChecksum()
    {
        await using var s = new Sandbox();
        var zip = Zip();
        string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zip));
        int downloaded = 0;
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Equal("https://downloads.example/tool.zip", req.RequestUri!.AbsoluteUri);
            if (req.Headers.IfNoneMatch.Any()) return new(HttpStatusCode.NotModified);
            downloaded++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        }));
        var a = new Artifacts(http);
        var tool = Tool(Package("download", "https://downloads.example/tool.zip") with { Sha256 = sha }, s);
        var first = Stage(s);
        var build = await a.Prepare(tool, first.Work, first.Output, null, default);
        Assert.NotNull(build);
        var exports = Artifacts.Exports(first.Output, tool.Package!);
        Assert.Equal("release/bin/probe" + Sandbox.Extension, exports["probe"]);
        var next = Stage(s);
        Assert.Null(await a.Prepare(tool, next.Work, next.Output, new(build.Generation, build.Source, exports), default));
        Assert.Equal(1, downloaded);
        var bad = Tool(tool.Package! with { Sha256 = new string('0', 64) }, s);
        var last = Stage(s);
        await Assert.ThrowsAsync<InvalidDataException>(() => a.Prepare(bad, last.Work, last.Output, null, default));
    }

    [Fact]
    public async Task GitHubTagAmbiguityAndExplicitAsset()
    {
        await using var s = new Sandbox();
        string os = Locations.Platform;
        string archive = $"demo-{os}-x64.zip";
        var zip = Zip();
        var names = new[] { archive, $"other-{os}-x64.zip", "demo-sha256.txt" };
        var release = new
        {
            tag_name = "v1",
            assets = names.Select((name, i) => new
            {
                name,
                id = i + 1,
                updated_at = "2026-01-01",
                browser_download_url = "https://downloads.example/" + name,
                url = $"https://api.github.com/assets/{i + 1}",
                digest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zip))
            })
        };
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                Assert.Equal("/repos/example/tool/releases/tags/v1", request.RequestUri.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(release)) };
            }
            Assert.Null(request.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
        }));
        var source = Package("github", "example/tool") with { Version = "v1" };
        var a = new Artifacts(http);
        var (work, output) = Stage(s);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => a.Prepare(Tool(source, s), work, output, null, default));
        Assert.Contains("found 2", error.Message);
        source = source with { Asset = archive };
        var built = await a.Prepare(Tool(source, s), work, output, null, default);
        Assert.NotNull(built);
        Assert.StartsWith("v1 /", built.Source.Revision);
        Assert.Null(await a.Prepare(Tool(source, s), work, output, new(built.Generation, built.Source, new()), default));
    }

    [Fact]
    public async Task LocalTarGzThroughCli()
    {
        await using var s = new Sandbox();
        string input = Path.Combine(s.Root, "package.tar.gz");
        using (var file = File.Create(input))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var tar = new TarWriter(gzip))
        {
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes("version"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "bundle/bin/sample") { DataStream = bytes });
        }
        s.Yaml("sample", $"package:\n  source:\n    type: local\n    path: {Sandbox.Q(input)}\n  expose:\n    sample: bundle/bin/sample\n");
        await Task.WhenAll(s.Ok("apply"), s.Ok("update"));
        Assert.Single(Directory.GetDirectories(Path.Combine(s.Pkg, "sample")));
        Assert.True(File.Exists(Path.Combine(s.Bin, "sample" + Sandbox.Extension)));
        foreach (var bad in new[] { "../outside", "/root", @"C:\outside", @"folder\..\other" })
            Assert.Throws<InvalidDataException>(() => Files.Inside(s.Root, bad));
    }
}
