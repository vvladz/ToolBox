using System.IO.Pipes;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class TransportTests
{
    [Fact]
    public async Task UrlUpdateUsesConditionalHttpThroughCli()
    {
        await using var s = new Sandbox();
        using var end = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int requests = 0, notModified = 0, version = 1;
        string payload = Path.Combine(s.Root, "zip-content");
        Sandbox.CopyProbe(payload);
        byte[] Archive(int number)
        {
            File.WriteAllText(Path.Combine(payload, "version.txt"), number.ToString());
            using var buffer = new MemoryStream();
            ZipFile.CreateFromDirectory(payload, buffer);
            return buffer.ToArray();
        }
        var archives = new[] { Archive(1), Archive(2) };
        async Task Serve()
        {
            try
            {
                while (!end.IsCancellationRequested)
                {
                    using var socket = await listener.AcceptTcpClientAsync(end.Token);
                    await using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    var lines = new List<string>();
                    while (await reader.ReadLineAsync(end.Token) is { Length: > 0 } line) lines.Add(line);
                    Interlocked.Increment(ref requests);
                    int n = Volatile.Read(ref version);
                    string etag = $"\"v{n}\"";
                    bool cached = lines.Any(x => x.Equals("If-None-Match: " + etag, StringComparison.OrdinalIgnoreCase));
                    if (cached) Interlocked.Increment(ref notModified);
                    byte[] body = cached ? [] : archives[n - 1];
                    string headers = $"HTTP/1.1 {(cached ? "304 Not Modified" : "200 OK")}\r\nETag: {etag}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), end.Token);
                    await stream.WriteAsync(body, end.Token);
                }
            }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { }
        }
        var server = Serve();
        try
        {
            s.Yaml("download", $"package:\n  source:\n    type: download\n    url: http://127.0.0.1:{port}/payload.zip\n  expose:\n    fetch-tool: ToolBox.Tests\n");
            await s.Ok("apply");
            var invoked = await s.Run(Path.Combine(s.Bin, "fetch-tool" + Sandbox.Extension), "echo", "from URL");
            Assert.True(invoked.Code == 23, invoked.Error);
            Assert.Contains("from URL", invoked.Out);
            string first = File.ReadAllText(s.Catalog);
            await s.Ok("apply");
            Assert.Equal(1, Volatile.Read(ref requests));
            await s.Ok("update");
            Assert.Equal(1, Volatile.Read(ref notModified));
            Assert.Equal(first, File.ReadAllText(s.Catalog));
            Volatile.Write(ref version, 2);
            s.Yaml("broken", "package:\n  source:\n    type: local\n    path: missing-file\n");
            Assert.NotEqual(0, (await s.Cli("update")).Code);
            Assert.NotEqual(first, File.ReadAllText(s.Catalog));
            Assert.Equal(3, Volatile.Read(ref requests));
        }
        finally { end.Cancel(); await server; }
    }

    [Fact]
    public async Task SlowMonitorDoesNotBlockEitherProcessPipeOrShutdown()
    {
        await using var s = new Sandbox { AgentMayRun = true };
        string gate = Path.Combine(s.Root, "go"), complete = Path.Combine(s.Root, "complete");
        s.Yaml("flood", $"process:\n  command: {Sandbox.Q(Sandbox.ProbeFile)}\n  args: [burst, {Sandbox.Q(gate)}, {Sandbox.Q(complete)}]\n  autostart: true\n  stop_timeout: 0.15\n");
        await s.Ok("agent", "start");
        await s.WithProfile(async () =>
        {
            var paths = new Locations();
            using var client = new NamedPipeClientStream(".", paths.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await client.ConnectAsync(ct.Token);
            if (OperatingSystem.IsWindows()) AssertTokenOwnerOnly(client);
            using var reader = AgentWire.Reader(client);
            using var writer = AgentWire.Writer(client);
            await AgentWire.Send(writer, new AgentRequest("monitor"), ct.Token);
            Assert.True((await AgentWire.Read<AgentReply>(reader, ct.Token)).Ok);
            File.WriteAllText(gate, "");
            await Sandbox.Until(() => File.Exists(complete), "both output pipes drained with an unread monitor");
            await s.Ok("agent", "stop");
        });
    }

    [SupportedOSPlatform("windows")]
    private static void AssertTokenOwnerOnly(NamedPipeClientStream client)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var granted = client.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<PipeAccessRule>().Where(rule => rule.AccessControlType == AccessControlType.Allow).ToArray();
        Assert.NotEmpty(granted);
        // CurrentUserOnly grants access to the token owner, which can be a group for elevated accounts.
        Assert.All(granted, rule => Assert.Equal(identity.Owner, rule.IdentityReference));
    }
}
