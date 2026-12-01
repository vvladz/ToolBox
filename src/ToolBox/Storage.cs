using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ToolBox;

internal sealed class Locations
{
    public string Config { get; }
    public string Data { get; }
    public string State { get; }
    public string Cache { get; }
    public string Bin { get; }
    public string ApplicationsMenu { get; init; }
    public string Tools => Path.Combine(Config, "tools");
    public string Packages => Path.Combine(Data, "packages");
    public string CatalogFile => Path.Combine(State, "packages.json");
    public string InstallationFile => Path.Combine(State, "installation.json");
    public string Endpoint { get; }
    public static string Platform => OperatingSystem.IsWindows() ? "windows" : "linux";
    public static string Rid => OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
    public static string Home => OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HOME") is { } home && Path.IsPathFullyQualified(home)
        ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public Locations()
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("ToolBox supports Windows x64 and Linux x64.");
        if (OperatingSystem.IsWindows())
        {
            Config = Path.Combine(Setting("APPDATA", Environment.SpecialFolder.ApplicationData), "ToolBox");
            Data = Path.Combine(Setting("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData), "ToolBox");
            Bin = Path.Combine(Data, "bin");
            ApplicationsMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs,
                Environment.SpecialFolderOption.DoNotVerify), "ToolBox");
            State = Path.Combine(Data, "state");
            Cache = Path.Combine(Data, "cache");
        }
        else
        {
            Config = Xdg("XDG_CONFIG_HOME", ".config");
            Data = Xdg("XDG_DATA_HOME", ".local/share");
            State = Xdg("XDG_STATE_HOME", ".local/state");
            Cache = Xdg("XDG_CACHE_HOME", ".cache");
            Bin = Path.Combine(Home, ".local", "bin");
            ApplicationsMenu = Path.Combine(Path.GetDirectoryName(Data)!, "applications");
        }
        string user = Environment.UserName, session = "";
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            user = identity.User!.Value;
            session = process.SessionId.ToString();
        }
        Endpoint = "toolbox-" + Files.HashText(user + "\n" + session + "\n" + State)[..28];
    }

    private static string Setting(string name, Environment.SpecialFolder fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } path ? Path.GetFullPath(path) : Environment.GetFolderPath(fallback);

    private static string Xdg(string name, string suffix)
    {
        string? setting = Environment.GetEnvironmentVariable(name);
        return Path.Combine(setting != null && Path.IsPathFullyQualified(setting) ? setting : Path.Combine(Home, suffix), "toolbox");
    }
}

internal static partial class Files
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    internal static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static readonly StringComparer Names = StringComparer.FromComparison(PathComparison);

    internal static bool IsToolBoxCommand(string name) => name.Equals("toolbox", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,95}$", RegexOptions.CultureInvariant)]
    private static partial Regex PortableName();

    public static string Name(string value)
    {
        if (!PortableName().IsMatch(value) || value.EndsWith('.') ||
            Regex.IsMatch(value.Split('.')[0], @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])$", RegexOptions.IgnoreCase))
            throw new InvalidDataException($"Invalid tool or command name '{value}'.");
        return value;
    }

    public static string Inside(string root, string relative)
    {
        string path = relative.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':') ||
            path.Split('/').Any(x => x.Length == 0 || x.EndsWith('.') || x.EndsWith(' ') ||
                Regex.IsMatch(x.Split('.')[0], @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])$", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("Expected a relative path within the package.");
        return Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
    }

    public static string HashText(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static T ReadJson<T>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try { return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException($"Empty JSON file '{path}'."); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid JSON in '{path}' at line {(ex.LineNumber ?? 0) + 1}.", ex); }
    }

    public static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }

    public static async Task<FileStream> Lock(string path, TimeSpan timeout, CancellationToken cancel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (watch.Elapsed < timeout) { await Task.Delay(100, cancel); }
        }
    }

    public static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public static bool Link(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    public static void RemoveOwnedEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        bool directory = attributes.HasFlag(FileAttributes.Directory);
        if (directory && !attributes.HasFlag(FileAttributes.ReparsePoint))
            foreach (string item in Directory.EnumerateFileSystemEntries(path)) RemoveOwnedEntry(item);
        try
        {
            if (directory) Directory.Delete(path);
            else File.Delete(path);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attributes.HasFlag(FileAttributes.ReadOnly))
        {
            WindowsHost.RemoveReadOnly(path);
        }
    }
    [GeneratedRegex(@"\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\))")]
    private static partial Regex Ansi();
    public static string Plain(string text) => text.Contains('\u001b') ? Ansi().Replace(text, "") : text;
    public static string NonSecretError(Exception e) => Plain(Secrets.Redact(e.Message));
}

internal static class Self
{
    public static string Image => Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate ToolBox.");
    public static string AssemblyFile
    {
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location selects the published single-file path.")]
        get => typeof(Self).Assembly.Location;
    }
    public static bool IsDotnet => string.Equals(Path.GetFileNameWithoutExtension(Image), "dotnet", StringComparison.OrdinalIgnoreCase);

    public static ProcessStartInfo Command(params string[] args)
    {
        var start = new ProcessStartInfo(Image) { UseShellExecute = false };
        if (IsDotnet) start.ArgumentList.Add(AssemblyFile);
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }
}
