using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToolBox;

internal sealed record Installation(string Digest, string BootstrapDigest)
{
    // Previously installed launchers and command shims still read their original metadata.
    [JsonExtensionData] public Dictionary<string, JsonElement>? PreviousFields { get; init; }

    private static string ExecutableName => OperatingSystem.IsWindows() ? "toolbox.exe" : "toolbox";
    public string Executable(Locations paths) => Path.Combine(paths.Data, "releases", Digest, ExecutableName);

    public static Installation Read(Locations paths)
    {
        var state = Files.ReadJson<Installation>(paths.InstallationFile);
        if (state.Digest is not { Length: 64 } || !state.Digest.All(char.IsAsciiHexDigit) ||
            state.BootstrapDigest is not { Length: 64 } || !state.BootstrapDigest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid ToolBox installation record.");
        return state;
    }

    internal static async Task<int> Install(Locations paths, CancellationToken ct)
    {
        if (Self.AssemblyFile.Length != 0) throw new InvalidOperationException("Installation requires the published single-file executable.");
        await using var locked = await Files.Lock(Path.Combine(paths.State, "self.lock"), TimeSpan.FromMinutes(5), ct);
        var old = File.Exists(paths.InstallationFile) ? Read(paths) : null;
        if (old == null && !File.Exists(paths.CatalogFile) && !Files.EntryExists(paths.Tools))
            Directory.CreateDirectory(paths.Tools);
        _ = Directory.GetFiles(paths.Tools);
        string digest = Files.HashFile(Self.Image);
        Directory.CreateDirectory(paths.Bin);
        string entry = Path.Combine(paths.Bin, ExecutableName);
        bool hasEntry = Files.EntryExists(entry);
        if (hasEntry && (old == null || Files.Link(entry) || Files.HashFile(entry) != old.BootstrapDigest))
            throw new IOException($"A different executable already owns {entry}.");
        var current = old ?? new Installation(digest, digest);
        if (!hasEntry) current = current with { BootstrapDigest = digest };
        var next = current with { Digest = digest };
        next.Stage(paths, Self.Image);
        if (!hasEntry)
        {
            Files.WriteJson(paths.InstallationFile, current);
            CopyExecutable(Self.Image, entry);
        }
        bool systemd = await Integration.Register(paths, entry, ct);
        var running = await AgentClient.TryRequest(paths, new("status"), ct);
        if (running?.Pid is int pid && (old?.Digest != digest || systemd && !await Integration.ServiceRuns(pid, ct)))
            await AgentClient.Stop(paths, ct, pid);
        Files.WriteJson(paths.InstallationFile, next);
        int applied = await Commands.Run(next.Executable(paths), ["apply"], ct);
        if (systemd)
        {
            await Commands.RunChecked("systemctl", ["--user", "start", "toolbox-agent.service"], ct);
            await AgentClient.WaitForStart(paths, ct);
        }
        else await Commands.RunChecked(next.Executable(paths), ["agent", "start"], ct);
        CleanReleases(paths, next);
        Console.WriteLine($"ToolBox installed in {entry}.");
        if (!Commands.SearchDirectories().Any(dir => string.Equals(dir, paths.Bin, Files.PathComparison)))
            Console.WriteLine($"To run ToolBox commands by name, add {paths.Bin} to your user PATH.");
        return applied;
    }

    private void Stage(Locations paths, string source)
    {
        string target = Executable(paths);
        string dir = Directory.CreateDirectory(Path.GetDirectoryName(target)!).FullName;
        string lease = Path.Combine(dir, "in-use");
        if (!File.Exists(lease)) using (File.Open(lease, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        if (File.Exists(target))
        {
            if (Files.HashFile(target) != Digest) throw new InvalidDataException("Installed release checksum mismatch.");
            return;
        }
        CopyExecutable(source, target);
    }

    internal static FileStream? UseRunningRelease(Locations p)
    {
        string dir = Path.GetDirectoryName(Self.Image)!;
        if (!string.Equals(Path.GetDirectoryName(dir), Path.Combine(p.Data, "releases"), Files.PathComparison)) return null;
        return File.Open(Path.Combine(dir, "in-use"), FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static void CleanReleases(Locations p, Installation active)
    {
        string root = Path.Combine(p.Data, "releases");
        foreach (string dir in Directory.EnumerateDirectories(root))
        {
            string digest = Path.GetFileName(dir);
            if (digest == active.Digest || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit) || Files.Link(dir)) continue;
            string lease = Path.Combine(dir, "in-use");
            if (!File.Exists(lease) || Files.Link(lease)) continue;
            try
            {
                using (File.Open(lease, FileMode.Open, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None))
                {
                    File.Delete(Path.Combine(dir, ExecutableName));
                    File.Delete(lease);
                }
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (IOException) { /* A CLI or agent still holds this release. */ }
            catch (UnauthorizedAccessException) { /* Windows may still be unloading the image. */ }
        }
    }

    private static void CopyExecutable(string source, string target)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }
}
