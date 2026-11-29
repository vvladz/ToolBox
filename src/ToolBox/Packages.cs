using System.Text;
using System.Text.Json.Serialization;

namespace ToolBox;

internal sealed record Installed(string Generation, SourceInfo Source, Dictionary<string, string> Commands);
internal sealed class Catalog
{
    [JsonRequired] public Dictionary<string, Installed> Packages { get; set; } = new(Files.Names);
    [JsonRequired] public Dictionary<string, string> Shims { get; set; } = new(Files.CommandNames);

    public static Catalog Read(Locations paths)
    {
        if (!Files.EntryExists(paths.CatalogFile)) return new();
        var data = Files.ReadJson<Catalog>(paths.CatalogFile);
        if (data.Packages == null || data.Shims == null) throw new InvalidDataException("Invalid package catalog.");
        data.Packages = new(data.Packages, Files.Names);
        data.Shims = new(data.Shims, Files.CommandNames);
        foreach (var (name, digest) in data.Shims)
        {
            Files.Name(name);
            if (Files.Names.Equals(name, "toolbox") || digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid command ownership record.");
        }
        var published = new HashSet<string>(Files.CommandNames);
        foreach (var (id, pkg) in data.Packages.ToArray())
        {
            Files.Name(id);
            if (pkg?.Generation is not { Length: 64 } || !pkg.Generation.All(char.IsAsciiHexDigit) || pkg.Source == null || pkg.Commands == null)
                throw new InvalidDataException($"Invalid package record for '{id}'.");
            foreach (var (name, relative) in pkg.Commands)
            {
                Files.Name(name);
                if (Files.Names.Equals(name, "toolbox") || !published.Add(name))
                    throw new InvalidDataException($"Invalid active command '{name}' in the package catalog.");
                Files.Inside(Content(paths, id, pkg), relative);
            }
            data.Packages[id] = pkg with { Commands = new(pkg.Commands, Files.CommandNames) };
        }
        return data;
    }

    public static string VersionDir(Locations p, string id, string generation) => Path.Combine(p.Packages, Files.Name(id), generation);
    public static string Content(Locations p, string id, Installed package) => Path.Combine(VersionDir(p, id, package.Generation), "files");

    public (string Id, Installed Package, string Path)? Resolve(Locations paths, string command)
    {
        foreach (var (id, pkg) in Packages)
            if (pkg.Commands.TryGetValue(command, out string? relative))
                return (id, pkg, Files.Inside(Content(paths, id, pkg), relative));
        return null;
    }

    public static FileStream Lease(Locations p, string id, string gen) =>
        new(Path.Combine(VersionDir(p, id, gen), "in-use"), FileMode.Open, FileAccess.Read, FileShare.Read);
}

internal sealed class Publisher(Locations paths)
{
    internal string ShimPath(string name) => Path.Combine(paths.Bin, Files.Name(name) + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private static byte[] WindowsShim(Locations paths)
    {
        if (Self.AssemblyFile.Length == 0) return File.ReadAllBytes(Self.Image);
        // A development apphost resolves its embedded DLL path relative to its own directory.
        // Keep the managed companions together in a private directory under the shim root.
        string source = Path.GetDirectoryName(Self.AssemblyFile)!;
        string baseName = Path.GetFileName(Self.AssemblyFile);
        byte[] host = File.ReadAllBytes(Path.ChangeExtension(Self.AssemblyFile, ".exe"));
        string key = Files.HashFile(Self.AssemblyFile)[..20];
        string relative = ".toolbox-runtime/" + key;
        string dest = Path.Combine(paths.Bin, relative);
        Directory.CreateDirectory(dest);
        foreach (string name in new[] { baseName, "toolbox.deps.json", "toolbox.runtimeconfig.json", "YamlDotNet.dll" })
        {
            string target = Path.Combine(dest, name);
            if (!File.Exists(target)) File.Copy(Path.Combine(source, name), target);
        }
        var original = Encoding.UTF8.GetBytes(baseName + "\0");
        int offset = host.AsSpan().IndexOf(original);
        byte[] replacement = Encoding.UTF8.GetBytes(relative + "/" + baseName + "\0");
        if (offset < 0 || host.AsSpan(offset + original.Length, replacement.Length - original.Length).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Unrecognized development apphost. Use dotnet publish to build a release executable.");
        replacement.CopyTo(host, offset);
        return host;
    }

    internal void Ensure(Catalog catalog, IEnumerable<string> commands)
    {
        Directory.CreateDirectory(paths.Bin);
        foreach (string cmd in commands)
        {
            string path = ShimPath(cmd);
            if (Files.EntryExists(path))
            {
                if (!catalog.Shims.TryGetValue(cmd, out string? expected) || Files.Link(path) || Files.HashFile(path) != expected)
                    throw new IOException($"Command '{cmd}' already exists and is not owned by this installation.");
                continue;
            }
            byte[] contents;
            if (OperatingSystem.IsWindows()) contents = WindowsShim(paths);
            else
            {
                var self = Self.Command("_exec", cmd);
                string Quote(string v) => "'" + v.Replace("'", "'\\''") + "'";
                // Installed commands use the stable entry point across manual reinstalls.
                string program = File.Exists(paths.InstallationFile) ? Path.Combine(paths.Bin, "toolbox") : self.FileName;
                string args = File.Exists(paths.InstallationFile) ? "_exec " + Quote(cmd) : string.Join(' ', self.ArgumentList.Select(Quote));
                contents = Encoding.UTF8.GetBytes("#!/bin/sh\nexec " + Quote(program) + " " + args + " \"$@\"\n");
            }
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, contents);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                catalog.Shims[cmd] = Files.HashFile(tmp);
                Files.WriteJson(paths.CatalogFile, catalog);
                File.Move(tmp, path);
            }
            finally { File.Delete(tmp); }
        }
    }

    internal void Clean(Catalog catalog)
    {
        foreach (string name in catalog.Shims.Keys.ToArray())
        {
            if (catalog.Resolve(paths, name) != null) continue;
            string file = ShimPath(name);
            try
            {
                if (Files.EntryExists(file) && !Files.Link(file) && Files.HashFile(file) == catalog.Shims[name]) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"{name}: command is busy. Cleanup will retry.");
                continue;
            }
            catalog.Shims.Remove(name);
            Files.WriteJson(paths.CatalogFile, catalog);
        }
    }
}

internal sealed class Packages(Locations paths, HttpClient http)
{
    public async Task<int> Apply(bool update, string? only, CancellationToken ct)
    {
        await using var locked = await Files.Lock(Path.Combine(paths.State, "package.lock"), TimeSpan.FromMinutes(10), ct);
        var manifests = ManifestSet.Load(paths, only);
        var catalog = Catalog.Read(paths);
        var publisher = new Publisher(paths);
        var artifacts = new Artifacts(http);
        var errors = new Dictionary<string, string>(manifests.Errors, Files.Names);
        var ready = new Dictionary<string, Installed?>(Files.Names);
        if (only == null)
            foreach (string id in catalog.Packages.Keys.Where(id => !manifests.Present.Contains(id)))
                ready[id] = null;

        var conflicts = manifests.Valid.Values.SelectMany(m => m.Package?.Expose.Keys.Select(c => (m.Id, Name: c)) ?? [])
            .GroupBy(x => x.Name, Files.CommandNames).Where(g => g.Count() > 1);
        foreach (var group in conflicts)
            foreach (var entry in group) errors[entry.Id] = $"Command '{entry.Name}' is declared by multiple tools.";

        Directory.CreateDirectory(paths.Packages);
        string staging = Directory.CreateDirectory(Path.Combine(paths.Data, "staging")).FullName;
        foreach (string abandoned in Directory.EnumerateDirectories(staging))
            if (Guid.TryParseExact(Path.GetFileName(abandoned), "N", out _) && !Files.Link(abandoned) &&
                File.Exists(Path.Combine(abandoned, ".toolbox-stage"))) ClearStage(abandoned);

        foreach (var (id, tool) in manifests.Valid.OrderBy(x => x.Key, Files.Names))
        {
            if (errors.ContainsKey(id)) continue;
            try { ready[id] = await Prepare(tool, catalog.Packages.GetValueOrDefault(id), update, artifacts, staging, ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            { errors[id] = Files.NonSecretError(ex); }
        }

        RejectOccupiedNames(catalog, ready, errors);
        foreach (var (id, candidate) in ready.ToArray())
        {
            if (candidate == null) continue;
            try { publisher.Ensure(catalog, candidate.Commands.Keys); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                errors[id] = Files.NonSecretError(e);
                ready.Remove(id);
                catalog = Catalog.Read(paths);
            }
        }
        // A failed publication retains its old aliases. Recheck transfers before switching the catalog.
        RejectOccupiedNames(catalog, ready, errors);
        var summary = new List<string>();
        foreach (var (id, candidate) in ready)
        {
            if (candidate == null)
            {
                if (catalog.Packages.Remove(id)) summary.Add($"{id,-20} removed");
                continue;
            }
            var previous = catalog.Packages.GetValueOrDefault(id);
            string action = previous == null ? "installed" : previous.Generation != candidate.Generation ? "updated" : "current";
            catalog.Packages[id] = candidate;
            summary.Add($"{id,-20} {action}");
        }
        Files.WriteJson(paths.CatalogFile, catalog);
        foreach (string line in summary) Console.WriteLine(line);

        try
        {
            var request = new AgentRequest("apply", Id: only, Present: manifests.Present.ToArray(),
                Accepted: ready.Keys.Where(manifests.Present.Contains).ToArray());
            var agent = await AgentClient.TryRequest(paths, request, ct);
            if (agent is { Ok: false }) errors["agent"] = agent.Message ?? "Process reconciliation failed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors["agent"] = Files.NonSecretError(ex); }

        try { publisher.Clean(catalog); }
        catch (IOException ex) { errors["commands"] = Files.NonSecretError(ex); }
        Reclaim(catalog, only, manifests, errors);
        foreach (var error in errors) Console.Error.WriteLine($"{error.Key}: {error.Value}");
        return errors.Count == 0 ? 0 : 1;
    }

    private async Task<Installed?> Prepare(Manifest tool, Installed? old, bool update, Artifacts artifacts, string staging, CancellationToken ct)
    {
        if (tool.Package == null) return null;
        bool installed = old != null && Directory.Exists(Catalog.Content(paths, tool.Id, old));
        Installed Existing() => old! with { Commands = Artifacts.Exports(Catalog.Content(paths, tool.Id, old!), tool.Package) };
        if (installed && !update) return Existing();

        string stage = Directory.CreateDirectory(Path.Combine(staging, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(stage, ".toolbox-stage"), tool.Id);
            string work = Directory.CreateDirectory(Path.Combine(stage, "work")).FullName;
            string payload = Directory.CreateDirectory(Path.Combine(stage, "files")).FullName;
            var built = await artifacts.Prepare(tool, work, payload, installed ? old : null, ct);
            if (built == null) return Existing();

            string target = Catalog.VersionDir(paths, tool.Id, built.Generation);
            string owner = tool.Id + ":" + built.Generation;
            if (!Directory.Exists(target))
            {
                string version = Directory.CreateDirectory(Path.Combine(stage, "version")).FullName;
                Directory.Move(payload, Path.Combine(version, "files"));
                File.WriteAllBytes(Path.Combine(version, "in-use"), []);
                File.WriteAllText(Path.Combine(version, "owner"), owner);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(version, target);
            }
            else if (Files.Link(target) || !File.Exists(Path.Combine(target, "owner")) ||
                !Files.Names.Equals(File.ReadAllText(Path.Combine(target, "owner")), owner))
                throw new IOException($"Generation directory for '{tool.Id}' is not owned by ToolBox.");
            return new(built.Generation, built.Source, built.Commands);
        }
        finally { ClearStage(stage); }
    }

    private static void RejectOccupiedNames(Catalog catalog, Dictionary<string, Installed?> ready, Dictionary<string, string> errors)
    {
        var owners = catalog.Packages.SelectMany(p => p.Value.Commands.Keys.Select(name => (name, p.Key)))
            .ToDictionary(x => x.name, x => x.Key, Files.CommandNames);
        int before;
        do
        {
            before = ready.Count;
            foreach (var (id, candidate) in ready.ToArray())
            {
                if (candidate == null) continue;
                foreach (string name in candidate.Commands.Keys)
                {
                    if (!owners.TryGetValue(name, out var owner) || Files.Names.Equals(owner, id)) continue;
                    if (ready.TryGetValue(owner, out var replacement) && replacement?.Commands.ContainsKey(name) != true) continue;
                    errors[id] = $"Command '{name}' still belongs to '{owner}'.";
                    ready.Remove(id);
                    break;
                }
            }
        } while (ready.Count != before);
    }

    private void Reclaim(Catalog catalog, string? only, ManifestSet manifests, Dictionary<string, string> errors)
    {
        foreach (string idDir in Directory.EnumerateDirectories(paths.Packages))
        {
            string id = Path.GetFileName(idDir);
            if (only != null && !Files.Names.Equals(only, id)) continue;
            if (Files.Link(idDir)) { errors[id] = "Unexpected link in the package store."; continue; }
            catalog.Packages.TryGetValue(id, out var active);
            if (active == null && manifests.Errors.ContainsKey(id)) continue;
            bool reclaimed = false;
            foreach (string version in Directory.EnumerateDirectories(idDir))
            {
                string gen = Path.GetFileName(version);
                if (gen == active?.Generation || gen.Length != 64 || !gen.All(char.IsAsciiHexDigit) || Files.Link(version)) continue;
                try
                {
                    string marker = Path.Combine(version, "owner");
                    if (!File.Exists(marker) || Files.Link(marker) || !Files.Names.Equals(File.ReadAllText(marker), id + ":" + gen)) continue;
                    string lease = Path.Combine(version, "in-use");
                    using (File.Open(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None))
                    {
                        string contents = Path.Combine(version, "files");
                        if (OperatingSystem.IsWindows() && Directory.Exists(contents))
                            foreach (string file in Artifacts.PackageFiles(contents))
                                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                        foreach (string child in Directory.EnumerateFileSystemEntries(version))
                            if (child != marker && child != lease) Files.RemoveOwnedEntry(child);
                        File.Delete(marker);
                        File.Delete(lease);
                    }
                    Directory.Delete(version);
                    reclaimed = true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Console.Error.WriteLine($"{id}: version is busy. Cleanup will retry."); }
            }
            if (reclaimed && !Directory.EnumerateFileSystemEntries(idDir).Any()) Directory.Delete(idDir);
        }
    }

    private static void ClearStage(string root)
    {
        try
        {
            if (Files.Link(root)) return;
            string marker = Path.Combine(root, ".toolbox-stage");
            foreach (string item in Directory.EnumerateFileSystemEntries(root))
                if (item != marker) Files.RemoveOwnedEntry(item);
            File.Delete(marker);
            Directory.Delete(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Temporary build files are busy. Cleanup will retry."); }
    }
}
