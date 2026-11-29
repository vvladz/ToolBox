using System.Diagnostics;
using System.Text.Json;
using ToolBox;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ToolBox.Tests;

internal sealed record Result(int Code, string Out, string Error);
internal sealed class Sandbox : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ToolBox test " + Guid.NewGuid().ToString("N"));
    public string Config => OperatingSystem.IsWindows() ? Path.Combine(Root, "roaming", "ToolBox") : Path.Combine(Root, "config", "toolbox");
    public string Tools => Path.Combine(Config, "tools");
    public string Bin => OperatingSystem.IsWindows() ? Path.Combine(Root, "local", "ToolBox", "bin") : Path.Combine(Root, ".local", "bin");
    public string State => OperatingSystem.IsWindows() ? Path.Combine(Root, "local", "ToolBox", "state") : Path.Combine(Root, "state", "toolbox");
    public string Pkg => OperatingSystem.IsWindows() ? Path.Combine(Root, "local", "ToolBox", "packages") : Path.Combine(Root, "data", "toolbox", "packages");
    public string Catalog => Path.Combine(State, "packages.json");
    public static string Extension => OperatingSystem.IsWindows() ? ".exe" : "";
    public static string ProbeFile => Path.Combine(AppContext.BaseDirectory, "ToolBox.Tests" + Extension);
    public string Toolbox { get; }
    public bool AgentMayRun;

    public Sandbox()
    {
        Directory.CreateDirectory(Tools);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ToolBox.slnx"))) dir = dir.Parent;
        if (dir == null) throw new InvalidOperationException("Could not locate solution.");
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        Toolbox = Environment.GetEnvironmentVariable("TOOLBOX_TEST_BINARY") ??
            Path.Combine(dir.FullName, "src", "ToolBox", "bin", configuration, "net11.0", "toolbox" + Extension);
    }
    public void Yaml(string id, string yaml) => File.WriteAllText(Path.Combine(Tools, id + ".yaml"), yaml);
    public static string Q(string text) => JsonSerializer.Serialize(text);
    public static string CopyProbe(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "ToolBox.Tests*"))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "toolbox.dll"), Path.Combine(directory, "toolbox.dll"));
        return Path.Combine(directory, "ToolBox.Tests" + Extension);
    }
    public Process Start(string image, params string[] args)
    {
        var info = Commands.StartInfo(image, args);
        info.WorkingDirectory = Root;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.CreateNoWindow = true;
        foreach (var pair in Profile()) info.Environment[pair.Key] = pair.Value;
        return Process.Start(info)!;
    }
    private Dictionary<string, string> Profile() => new()
    {
        ["APPDATA"] = Path.Combine(Root, "roaming"),
        ["LOCALAPPDATA"] = Path.Combine(Root, "local"),
        ["HOME"] = Root,
        ["XDG_CONFIG_HOME"] = Path.Combine(Root, "config"),
        ["XDG_STATE_HOME"] = Path.Combine(Root, "state"),
        ["XDG_DATA_HOME"] = Path.Combine(Root, "data"),
        ["XDG_CACHE_HOME"] = Path.Combine(Root, "cache")
    };
    public async Task WithProfile(Func<Task> work)
    {
        var profile = Profile();
        var old = profile.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in profile) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            await work();
        }
        finally { foreach (var pair in old) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }
    public Task<Result> Cli(params string[] args) => Run(Toolbox, args);
    public async Task<Result> Run(string image, params string[] args)
    {
        using var p = Start(image, args);
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
        catch { if (!p.HasExited) p.Kill(true); throw; }
        return new(p.ExitCode, await output.WaitAsync(TimeSpan.FromSeconds(4)), await error.WaitAsync(TimeSpan.FromSeconds(4)));
    }
    public async Task<Result> Ok(params string[] args)
    {
        var result = await Cli(args);
        Assert.True(result.Code == 0, string.Join(' ', args) + "\n" + result.Out + result.Error);
        return result;
    }
    public async ValueTask DisposeAsync()
    {
        if (AgentMayRun) await Cli("agent", "stop");
        for (int i = 0; ; i++)
        {
            try { Files.RemoveOwnedEntry(Root); return; }
            catch (IOException) when (i < 4) { await Task.Delay(100); }
        }
    }
    public static async Task Until(Func<bool> condition, string description)
    {
        IOException? last = null;
        for (int i = 0; i < 150; i++)
        {
            try { if (condition()) return; }
            catch (IOException e) { last = e; }
            await Task.Delay(50);
        }
        throw new TimeoutException(description, last);
    }
    public static string ReadJournal(string path)
    {
        // A newly started worker may open this file for append while a test polls it.
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
    public static string[] JournalLines(string path) => ReadJournal(path).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    public static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }
}
