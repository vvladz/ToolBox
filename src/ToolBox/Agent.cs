using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ToolBox;

internal sealed record AgentRequest(string Operation, string? Id = null, string[]? Present = null, string[]? Accepted = null, int? TargetPid = null);
internal sealed record ProcessStatus(string Id, string State, int? Pid, int? ExitCode, string? Detail);
internal sealed record AgentReply(bool Ok, string? Message = null, ProcessStatus[]? Processes = null, int? Pid = null);
internal sealed record LiveEvent(DateTimeOffset Timestamp, string Source, string Stream, string Message);

internal sealed class LiveEvents
{
    private readonly ConcurrentDictionary<int, Channel<LiveEvent>> clients = new();
    private int next;
    public async Task Subscribe(string? id, Func<LiveEvent, Task> write, CancellationToken ct, Func<Task>? ready = null)
    {
        int key = Interlocked.Increment(ref next);
        var queue = Channel.CreateBounded<LiveEvent>(new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        clients[key] = queue;
        try
        {
            if (ready != null) await ready();
            await foreach (var ev in queue.Reader.ReadAllAsync(ct))
                if (id == null || Files.Names.Equals(ev.Source, id)) await write(ev);
        }
        finally { clients.TryRemove(key, out _); queue.Writer.TryComplete(); }
    }

    public void Emit(string source, string stream, string text)
    {
        if (clients.IsEmpty) return;
        var ev = new LiveEvent(DateTimeOffset.UtcNow, source, stream, stream == "agent" ? Secrets.Redact(text) : text);
        foreach (var client in clients) client.Value.Writer.TryWrite(ev);
    }

    public async Task Drain(StreamReader reader, string source, string stream)
    {
        var line = new StringBuilder();
        var chars = new char[2048];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(chars)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    if (chars[i] == '\n') { Emit(source, stream, line.ToString().TrimEnd('\r')); line.Clear(); }
                    else
                    {
                        line.Append(chars[i]);
                        if (line.Length >= 16384) { Emit(source, stream, line.ToString()); line.Clear(); }
                    }
                }
            }
            if (line.Length > 0) Emit(source, stream, line.ToString());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
}

internal sealed class Supervisor(Locations paths, LiveEvents events)
{
    private sealed class Slot(string id, ProcessSpec spec)
    {
        public string Id { get; } = id;
        public ProcessSpec Spec = spec;
        public OwnedProcess? Child;
        public FileStream? Lease;
        public Task Output = Task.CompletedTask;
        public string? Signature, Owner, Error;
        public int? LastExit;
        public long Epoch;
        public bool Desired;
        public bool OwnCommand;
    }

    private readonly Dictionary<string, Slot> slots = new(Files.Names);
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource ending = new();

    public async Task<AgentReply> Handle(AgentRequest req)
    {
        await gate.WaitAsync();
        try
        {
            if (req.Operation == "status")
                return new(true, Processes: slots.Values.OrderBy(s => s.Id, Files.Names).Select(s =>
                    new ProcessStatus(s.Id, s.Child != null ? "running" : s.Error != null ? "failed" : "stopped", s.Child?.Process.Id, s.LastExit, s.Error)).ToArray(),
                    Pid: Environment.ProcessId);
            if (req.Operation == "apply") return await Reconcile(req);
            if (req.Id == null || !slots.TryGetValue(req.Id, out var slot)) return new(false, "Unknown managed process.");
            switch (req.Operation)
            {
                case "stop": await Stop(slot); return new(true, $"{slot.Id} stopped.");
                case "restart": await Stop(slot); goto case "start";
                case "start":
                    slot.Desired = true;
                    if (slot.Child == null)
                    {
                        try { await Spawn(slot, Catalog.Read(paths)); }
                        catch (Exception e) { slot.Error = Files.NonSecretError(e); events.Emit(slot.Id, "agent", slot.Error); throw; }
                    }
                    return new(true, $"{slot.Id} running.");
                default: return new(false, "Unknown agent request.");
            }
        }
        catch (Exception e) { return new(false, Files.NonSecretError(e)); }
        finally { gate.Release(); }
    }

    private async Task<AgentReply> Reconcile(AgentRequest req)
    {
        var set = ManifestSet.Load(paths, req.Id);
        var catalog = Catalog.Read(paths);
        var accepted = req.Accepted?.ToHashSet(Files.Names);
        var present = req.Present?.ToHashSet(Files.Names);
        var errors = new List<string>();
        async Task ApplyState(Slot slot, bool run)
        {
            try
            {
                if (!run)
                {
                    if (slot.Child != null || slot.Desired) await Stop(slot);
                    return;
                }
                if (slot.Child != null && Launch(slot, catalog).Signature == slot.Signature) return;
                await Stop(slot);
                slot.Desired = true;
                await Spawn(slot, catalog);
            }
            catch (Exception e)
            {
                slot.Error = Files.NonSecretError(e);
                events.Emit(slot.Id, "agent", slot.Error);
                errors.Add($"{slot.Id}: {slot.Error}");
            }
        }
        if (req.Id == null)
        {
            foreach (var id in slots.Keys.Where(id => !set.Present.Contains(id) && (present == null || !present.Contains(id))).ToArray())
            { await Stop(slots[id]); slots.Remove(id); }
        }
        foreach (var (id, manifest) in set.Valid)
        {
            if (accepted != null && !accepted.Contains(id)) continue;
            slots.TryGetValue(id, out var slot);
            if (manifest.Process == null)
            {
                if (slot != null) { await Stop(slot); slots.Remove(id); }
                continue;
            }
            slot ??= slots[id] = new(id, manifest.Process);
            slot.Spec = manifest.Process;
            slot.OwnCommand = manifest.Package?.Expose.Keys.Contains(slot.Spec.Command, Files.CommandNames) == true;
            await ApplyState(slot, slot.Spec.Autostart);
        }
        if (req.Id is { } selected && accepted?.Contains(selected) == true)
        {
            // A different manifest can run a published command. Refresh its executable while
            // preserving its last applied configuration and any manual start/stop decision.
            foreach (var slot in slots.Values)
            {
                if (slot.Child == null || Files.Names.Equals(slot.Id, selected)) continue;
                var owner = catalog.Resolve(paths, slot.Spec.Command)?.Id;
                if (!Files.Names.Equals(selected, slot.Owner) && !Files.Names.Equals(selected, owner)) continue;
                await ApplyState(slot, true);
            }
        }
        foreach (var pair in set.Errors) errors.Add($"{pair.Key}: {pair.Value}");
        return new(errors.Count == 0, errors.Count == 0 ? "Processes applied." : string.Join(Environment.NewLine, errors));
    }

    private (string File, string Signature, string? Owner, string? Generation) Launch(Slot slot, Catalog catalog)
    {
        var spec = slot.Spec;
        var managed = Path.IsPathFullyQualified(spec.Command) ? null : catalog.Resolve(paths, spec.Command);
        if (slot.OwnCommand && !Files.Names.Equals(managed?.Id, slot.Id))
            throw new FileNotFoundException($"Package '{slot.Id}' has not published '{spec.Command}'.");
        string? exclude = catalog.Shims.ContainsKey(spec.Command) ? paths.Bin : null;
        string file = managed?.Path ?? Commands.Locate(spec.Command, spec.Env.GetValueOrDefault("PATH"), spec.WorkingDirectory, exclude);
        string signature = Files.HashText(JsonSerializer.Serialize(new
        {
            file,
            spec.Args,
            spec.WorkingDirectory,
            Env = spec.Env.OrderBy(p => p.Key, StringComparer.Ordinal),
            Gen = managed?.Package.Generation
        }));
        return (file, signature, managed?.Id, managed?.Package.Generation);
    }

    private async Task Spawn(Slot slot, Catalog catalog)
    {
        var launch = Launch(slot, catalog);
        var lease = launch.Owner == null ? null : Catalog.Lease(paths, launch.Owner, launch.Generation!);
        try { slot.Child = await OwnedProcess.Start(launch.File, slot.Spec, paths, lease?.Name); }
        catch { lease?.Dispose(); throw; }
        slot.Lease = lease;
        slot.Owner = launch.Owner;
        slot.Signature = launch.Signature;
        slot.Error = null; slot.LastExit = null;
        var child = slot.Child;
        slot.Output = Task.WhenAll(events.Drain(child.Output, slot.Id, "stdout"), events.Drain(child.Error, slot.Id, "stderr"));
        events.Emit(slot.Id, "agent", $"Started (PID {child.Process.Id})");
        _ = Observe(slot, child, ++slot.Epoch);
    }

    private async Task Observe(Slot slot, OwnedProcess child, long epoch)
    {
        try
        {
            await child.Process.WaitForExitAsync(ending.Token);
            await gate.WaitAsync(ending.Token);
            try
            {
                if (slot.Epoch != epoch) return;
                int code = child.Process.ExitCode;
                slot.LastExit = code;
                await child.Stop(TimeSpan.Zero); // clean ordinary descendants even when the leader exits first
                await Release(slot);
                events.Emit(slot.Id, "agent", $"Exited ({code})");
                if (!slot.Desired || slot.Spec.Restart == "never" || (slot.Spec.Restart == "on-failure" && code == 0)) return;
            }
            finally { gate.Release(); }
            await Task.Delay(slot.Spec.Delay, ending.Token);
            await gate.WaitAsync(ending.Token);
            try { if (slot.Epoch == epoch && slot.Desired) await Spawn(slot, Catalog.Read(paths)); }
            finally { gate.Release(); }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { events.Emit(slot.Id, "agent", Files.NonSecretError(e)); }
    }

    private static async Task Release(Slot slot)
    {
        await Task.WhenAny(slot.Output, Task.Delay(300));
        slot.Child?.Dispose(); slot.Child = null;
        slot.Lease?.Dispose(); slot.Lease = null;
    }

    private async Task Stop(Slot slot)
    {
        slot.Desired = false; slot.Epoch++;
        if (slot.Child != null)
        {
            await slot.Child.Stop(slot.Spec.Timeout);
            slot.LastExit = slot.Child.Process.ExitCode;
            await Release(slot);
            events.Emit(slot.Id, "agent", "Stopped");
        }
        slot.Error = null;
    }

    public async Task Shutdown()
    {
        ending.Cancel();
        await gate.WaitAsync();
        try { await Task.WhenAll(slots.Values.Select(Stop)); }
        finally { gate.Release(); }
    }
}

internal static class AgentWire
{
    internal static StreamReader Reader(Stream stream) => new(stream, new UTF8Encoding(false), false, 4096, true);
    internal static StreamWriter Writer(Stream stream) => new(stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
    internal static Task Send<T>(StreamWriter writer, T item, CancellationToken ct) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(item, Files.Json).AsMemory(), ct);
    internal static async Task<T> Read<T>(StreamReader reader, CancellationToken ct)
    {
        string? line = await reader.ReadLineAsync(ct);
        if (line == null) throw new EndOfStreamException("Agent disconnected.");
        return JsonSerializer.Deserialize<T>(line, Files.Json) ?? throw new InvalidDataException("Invalid agent message.");
    }
}

internal static class AgentServer
{
    public static async Task<int> Run(Locations paths, bool background, CancellationToken cancel)
    {
        if (background && OperatingSystem.IsLinux()) UnixHost.Detach();
        using var instance = await Files.Lock(Path.Combine(paths.State, paths.Endpoint + ".lock"), TimeSpan.Zero, cancel);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var signal = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, x => { x.Cancel = true; done.Cancel(); }) : null;
        var events = new LiveEvents();
        var supervisor = new Supervisor(paths, events);
        var display = background ? Task.CompletedTask : events.Subscribe(null, ev => { Display(ev); return Task.CompletedTask; }, done.Token);
        var tasks = new ConcurrentDictionary<int, Task>();
        int next = 0;
        try
        {
            var init = await supervisor.Handle(new("apply"));
            events.Emit("agent", "agent", init.Ok ? "Started" : "Started: " + init.Message);
            while (!done.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(paths.Endpoint, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(done.Token); }
                catch { pipe.Dispose(); throw; }
                int key = ++next;
                var task = Serve(pipe, supervisor, events, done);
                tasks[key] = task;
                _ = task.ContinueWith(t => tasks.TryRemove(key, out var removed), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (done.IsCancellationRequested) { }
        finally
        {
            done.Cancel();
            await supervisor.Shutdown();
            try { await Task.WhenAll(tasks.Values.Append(display)); } catch (OperationCanceledException) { }
        }
        return 0;
    }

    private static async Task Serve(NamedPipeServerStream pipe, Supervisor supervisor, LiveEvents events, CancellationTokenSource done)
    {
        using (pipe)
        using (var reader = AgentWire.Reader(pipe))
        using (var writer = AgentWire.Writer(pipe))
        {
            try
            {
                var request = await AgentWire.Read<AgentRequest>(reader, done.Token);
                if (request.Operation == "monitor")
                {
                    using var subscription = CancellationTokenSource.CreateLinkedTokenSource(done.Token);
                    var stream = events.Subscribe(request.Id, ev => AgentWire.Send(writer, ev, subscription.Token), subscription.Token,
                        () => AgentWire.Send(writer, new AgentReply(true), subscription.Token));
                    var disconnect = reader.ReadLineAsync(subscription.Token).AsTask();
                    await Task.WhenAny(stream, disconnect);
                    subscription.Cancel();
                    try { await Task.WhenAll(stream, disconnect); } catch (OperationCanceledException) { }
                }
                else if (request.Operation == "shutdown")
                {
                    if (request.TargetPid != null && request.TargetPid != Environment.ProcessId)
                    {
                        await AgentWire.Send(writer, new AgentReply(false, "Agent instance changed."), done.Token);
                        return;
                    }
                    await AgentWire.Send(writer, new AgentReply(true, "Stopping agent.", Pid: Environment.ProcessId), done.Token);
                    done.Cancel();
                }
                else await AgentWire.Send(writer, await supervisor.Handle(request), done.Token);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or JsonException) { }
        }
    }

    internal static void Display(LiveEvent ev)
    {
        string text = $"{ev.Timestamp.ToLocalTime():HH:mm:ss} [{ev.Source,-12}] {ev.Stream,-6} {ev.Message}";
        Console.WriteLine(Console.IsOutputRedirected ? Files.Plain(text) : text);
    }
}

internal static class AgentClient
{
    private static async Task<NamedPipeClientStream?> Connect(Locations paths, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", paths.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(250, ct); return pipe; }
        catch (TimeoutException) { pipe.Dispose(); return null; }
        catch { pipe.Dispose(); throw; }
    }

    internal static async Task<AgentReply?> TryRequest(Locations paths, AgentRequest request, CancellationToken ct)
    {
        using var pipe = await Connect(paths, ct);
        if (pipe == null) return null;
        using var reader = AgentWire.Reader(pipe);
        using var writer = AgentWire.Writer(pipe);
        await AgentWire.Send(writer, request, ct);
        return await AgentWire.Read<AgentReply>(reader, ct);
    }

    internal static async Task<int> Monitor(Locations paths, string? id, CancellationToken ct)
    {
        using var pipe = await Connect(paths, ct);
        if (pipe == null) return Offline();
        using var reader = AgentWire.Reader(pipe);
        using var writer = AgentWire.Writer(pipe);
        await AgentWire.Send(writer, new AgentRequest("monitor", id), ct);
        await AgentWire.Read<AgentReply>(reader, ct);
        try
        {
            while (!ct.IsCancellationRequested) AgentServer.Display(await AgentWire.Read<LiveEvent>(reader, ct));
        }
        catch (EndOfStreamException) { }
        return 0;
    }

    internal static int Offline() { Console.Error.WriteLine("Agent is stopped. Run: toolbox agent start"); return 1; }

    internal static async Task<int> Start(Locations paths, CancellationToken ct)
    {
        if (await TryRequest(paths, new("status"), ct) is not null) { Console.WriteLine("Agent already running."); return 0; }
        var info = Self.Command("_agent");
        if (OperatingSystem.IsWindows()) WindowsHost.Detached(info);
        else
        {
            // The runtime can duplicate standard descriptors before the child reaches setsid.
            // Give it private streams so none of those copies keeps the caller's terminal or pipes open.
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            using var child = Process.Start(info) ?? throw new IOException("Could not launch the agent.");
            child.StandardInput.Close();
            child.StandardOutput.Close();
            child.StandardError.Close();
        }
        await WaitForStart(paths, ct);
        return 0;
    }

    internal static async Task WaitForStart(Locations paths, CancellationToken ct)
    {
        var time = Stopwatch.StartNew();
        while (time.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await TryRequest(paths, new("status"), ct) is { } reply) { Console.WriteLine($"Agent started (PID {reply.Pid})."); return; }
            await Task.Delay(70, ct);
        }
        throw new IOException("Agent did not become ready. Run 'toolbox agent run' to see diagnostics.");
    }

    internal static async Task<int> Stop(Locations paths, CancellationToken ct, int? expectedPid = null)
    {
        var reply = await TryRequest(paths, new("shutdown", TargetPid: expectedPid), ct);
        if (reply is { Ok: false }) throw new IOException(reply.Message);
        if (reply?.Pid is int pid)
        {
            try { using var process = Process.GetProcessById(pid); await process.WaitForExitAsync(ct); }
            catch (ArgumentException) { }
        }
        Console.WriteLine("Agent stopped.");
        return 0;
    }
}
