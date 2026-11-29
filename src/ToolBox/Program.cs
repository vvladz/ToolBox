using System.Reflection;

namespace ToolBox;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += interrupt;
        try
        {
            var paths = new Locations();
            using var versionLease = Installation.UseRunningRelease(paths);
            if (!Self.IsDotnet && string.Equals(Path.GetDirectoryName(Self.Image), paths.Bin, Files.PathComparison))
            {
                string name = Path.GetFileNameWithoutExtension(Self.Image);
                bool primary = Files.Names.Equals(name, "toolbox");
                if (!primary) args = ["_exec", name, .. args];
                if (File.Exists(paths.InstallationFile))
                    return await Commands.Forward(Installation.Read(paths).Executable(paths), args);
            }
            return await Run(paths, args, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine($"toolbox: {Files.NonSecretError(ex)}"); return 1; }
        finally { Console.CancelKeyPress -= interrupt; }
    }

    private static async Task<int> Run(Locations paths, string[] args, CancellationToken ct)
    {
        if (args is ["_group", _, _, _, ..] && OperatingSystem.IsLinux()) return UnixHost.GroupExec(args[1..]);
        if (args is ["_agent"]) return await AgentServer.Run(paths, true, ct);
        if (args is ["_exec", var name, ..])
        {
            for (int attempt = 0; ; attempt++)
            {
                var target = Catalog.Read(paths).Resolve(paths, name) ?? throw new IOException($"No active command '{name}'.");
                FileStream lease;
                try { lease = Catalog.Lease(paths, target.Id, target.Package.Generation); }
                catch (IOException) when (attempt < 2) { continue; }
                return await Commands.Forward(target.Path, args[2..], lease);
            }
        }
        if (args is ["install", "--help"] or ["help", "install"])
        {
            Console.WriteLine("""
                toolbox install

                Install or repair this published ToolBox executable for the current user.
                Register agent startup and daily package updates at 03:00 local time
                with Windows Task Scheduler or the systemd user manager, when available.
                Apply existing manifests and start the agent.
                """);
            return 0;
        }
        if (args.Length == 0 || args.Contains("--help") || args is ["help"])
        {
            Console.WriteLine("""
                ToolBox — user tools and background processes

                  toolbox install                 Install ToolBox, register tasks, apply manifests and start the agent
                  toolbox list                    Show manifest and package state
                  toolbox apply                   Apply manifests using installed versions
                  toolbox update [id]             Apply manifests and update packages
                  toolbox start|stop|restart ID   Control one process
                  toolbox status                  Show managed processes
                  toolbox agent run|start|stop|restart|status
                  toolbox agent monitor [id]      Follow new events (Ctrl+C to disconnect)
                """);
            return 0;
        }
        if (args is ["--version"]) { Console.WriteLine("ToolBox " + typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion); return 0; }
        switch (args)
        {
            case ["list"]:
                var set = ManifestSet.Load(paths);
                var catalog = Catalog.Read(paths);
                Console.WriteLine($"{"TOOL",-22} {"PACKAGE",-14} PROCESS");
                foreach (string id in set.Present.Concat(catalog.Packages.Keys).Distinct(Files.Names).Order(Files.Names))
                {
                    set.Valid.TryGetValue(id, out var tool);
                    catalog.Packages.TryGetValue(id, out var installed);
                    string version = installed?.Source.Revision?.Split(" / ")[0] ?? installed?.Generation[..12] ?? (tool?.Package == null ? "—" : "missing");
                    string detail = tool?.Process == null ? "—" : tool.Process.Autostart ? "autostart" : "manual";
                    if (set.Errors.TryGetValue(id, out var error)) detail = "invalid: " + error;
                    else if (!set.Present.Contains(id)) detail = "manifest removed";
                    Console.WriteLine($"{id,-22} {version,-14} {detail}");
                }
                return set.Errors.Count == 0 ? 0 : 1;
            case ["apply"] or ["update"] or ["update", _]:
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                    return await new Packages(paths, http).Apply(args[0] == "update", args.Length == 2 ? Files.Name(args[1]) : null, ct);
            case ["install"]: return await Installation.Install(paths, ct);
            case ["agent", "run"]: return await AgentServer.Run(paths, false, ct);
            case ["agent", "start"]: return await AgentClient.Start(paths, ct);
            case ["agent", "stop"]: return await AgentClient.Stop(paths, ct);
            case ["agent", "restart"]:
                await AgentClient.Stop(paths, ct);
                return await AgentClient.Start(paths, ct);
            case ["agent", "monitor"]: return await AgentClient.Monitor(paths, null, ct);
            case ["agent", "monitor", var id]: return await AgentClient.Monitor(paths, Files.Name(id), ct);
            case ["agent", "status"]:
            case ["status"]:
                var status = await AgentClient.TryRequest(paths, new("status"), ct);
                if (status == null) return AgentClient.Offline();
                Console.WriteLine($"Agent running (PID {status.Pid})");
                if (args.Length == 1)
                {
                    Console.WriteLine($"{"PROCESS",-22} {"STATE",-10} {"PID",-8} DETAIL");
                    foreach (var p in status.Processes ?? [])
                        Console.WriteLine($"{p.Id,-22} {p.State,-10} {p.Pid,-8} {p.Detail ?? (p.ExitCode == null ? "" : $"exit {p.ExitCode}")}");
                }
                return 0;
            case [var op, var id] when op is "start" or "stop" or "restart":
                var reply = await AgentClient.TryRequest(paths, new(op, Files.Name(id)), ct);
                if (reply == null) return AgentClient.Offline();
                (reply.Ok ? Console.Out : Console.Error).WriteLine(reply.Message);
                return reply.Ok ? 0 : 1;
            default:
                Console.Error.WriteLine("Unknown command, option, or missing argument. Run 'toolbox --help'.");
                return 2;
        }
    }
}
