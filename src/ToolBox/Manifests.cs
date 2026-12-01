using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace ToolBox;

internal sealed record Recipe(string? Shell, string? Run, string? File, Dictionary<string, string> Env);
internal sealed record PackageSpec(string Type, string Input, string Version, string? Asset, string? Sha256,
    string? Token, Recipe? Build, Dictionary<string, string> Expose, Dictionary<string, string> Shortcuts);
internal sealed record ProcessSpec(string Command, string[] Args, string WorkingDirectory, Dictionary<string, string> Env,
    bool Autostart, string Restart, TimeSpan Delay, TimeSpan Timeout);
internal sealed record Manifest(string Id, string File, PackageSpec? Package, ProcessSpec? Process);

internal sealed class ManifestSet
{
    public HashSet<string> Present { get; } = new(Files.Names);
    public Dictionary<string, Manifest> Valid { get; } = new(Files.Names);
    public Dictionary<string, string> Errors { get; } = new(Files.Names);

    public static ManifestSet Load(Locations paths, string? only = null)
    {
        var set = new ManifestSet();
        var secrets = new Secrets(paths);
        var toolsDirectory = new DirectoryInfo(paths.Tools);
        string root = toolsDirectory.ResolveLinkTarget(true)?.FullName ?? toolsDirectory.FullName;
        var files = Directory.GetFiles(root, "*.yaml");
        foreach (string file in files.Order(StringComparer.Ordinal))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (only != null && !Files.Names.Equals(only, id)) continue;
            set.Present.Add(id);
            try
            {
                Files.Name(id);
                set.Valid[id] = Parse(id, file, secrets);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { set.Errors[id] = Files.NonSecretError(ex); }
        }
        if (only != null && !set.Present.Contains(only)) set.Errors[only] = "Manifest not found.";
        return set;
    }

    private static (string File, YamlMappingNode Root) ReadDocument(string path)
    {
        string file = new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path;
        using var reader = File.OpenText(file);
        var yaml = new YamlStream();
        try { yaml.Load(reader); }
        catch (YamlDotNet.Core.YamlException ex) { throw new InvalidDataException($"Invalid YAML at line {ex.Start.Line} in '{file}'."); }
        if (yaml.Documents.Count != 1) throw new InvalidDataException("Expected one YAML document.");
        return (file, Mapping(yaml.Documents[0].RootNode, "manifest"));
    }

    private static Manifest Parse(string id, string entry, Secrets secrets)
    {
        var (file, root) = ReadDocument(entry);
        if (Child(root, "ref") is { } reference)
        {
            if (root.Children.Count != 1) throw new InvalidDataException("'ref' must be the only field.");
            string relative = Scalar(reference);
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || Uri.TryCreate(relative, UriKind.Absolute, out _))
                throw new InvalidDataException("'ref' must be a relative file path.");
            if (!string.Equals(Path.GetExtension(relative), ".yaml", Files.PathComparison))
                throw new InvalidDataException("'ref' must point to a .yaml file.");
            (file, root) = ReadDocument(Path.GetFullPath(relative, Path.GetDirectoryName(file)!));
            if (Child(root, "ref") != null)
                throw new InvalidDataException("'ref' must point directly to a manifest with 'package' or 'process'.");
        }
        Keys(root, "vars", "package", "process");
        string directory = Path.GetDirectoryName(file)!;
        var vars = Strings(Child(root, "vars"));
        string Expand(string input) => secrets.Expand(input, directory, vars);
        string Public(string input) => secrets.Expand(input, directory, vars, allowSecret: false);
        var package = Child(root, "package") is { } p ? ReadPackage(p, directory, Expand, Public) : null;
        var process = Child(root, "process") is { } proc ? ReadProcess(proc, directory, Expand) : null;
        if (package == null && process == null) throw new InvalidDataException("Expected package or process.");
        return new(id, file, package, process);
    }

    private static PackageSpec ReadPackage(YamlNode node, string directory, Func<string, string> expand, Func<string, string> publicValue)
    {
        var map = Mapping(node, "package");
        Keys(map, "source", "expose", "shortcuts");
        var src = Mapping(Child(map, "source"), "package.source");
        string type = Required(src, "type");
        string Value(string key) => expand(Required(src, key));
        string? Opt(string key) => Optional(src, key) is { } value ? expand(value) : null;
        Recipe? recipe = null;
        string input;
        switch (type)
        {
            case "github":
                Keys(src, "type", "repo", "version", "asset", "sha256", "token");
                input = Value("repo");
                if (!Regex.IsMatch(input, @"^[\w.-]+/[\w.-]+$")) throw new InvalidDataException("Expected owner/repository.");
                break;
            case "download":
                Keys(src, "type", "url", "sha256");
                input = Value("url");
                if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                    throw new InvalidDataException("Expected an HTTP(S) download URL.");
                break;
            case "local":
                Keys(src, "type", "path", "sha256");
                input = Path.GetFullPath(Value("path"), directory);
                break;
            case "script":
                Keys(src, "type", "scripts", "shell", "run", "file", "env");
                input = "script";
                var commonEnv = Expanded(Child(src, "env"), expand);
                var active = src;
                if (Child(src, "scripts") is { } scripts)
                {
                    if (Child(src, "shell") != null || Child(src, "run") != null || Child(src, "file") != null)
                        throw new InvalidDataException("Choose one script form.");
                    var variants = Mapping(scripts, "scripts");
                    Keys(variants, "windows", "linux");
                    active = Mapping(Child(variants, Locations.Platform), $"scripts.{Locations.Platform}");
                    Keys(active, "shell", "run", "file", "env");
                    foreach (var pair in Expanded(Child(active, "env"), expand)) commonEnv[pair.Key] = pair.Value;
                }
                string? body = Optional(active, "run"), file = Optional(active, "file"), shell = Optional(active, "shell");
                if ((body == null) == (file == null)) throw new InvalidDataException("Choose exactly one of run or file.");
                if (body != null && string.IsNullOrWhiteSpace(shell)) throw new InvalidDataException("An inline recipe requires a shell.");
                recipe = new(shell == null ? null : expand(shell), body,
                    file == null ? null : Path.GetFullPath(expand(file), directory), commonEnv);
                break;
            default: throw new InvalidDataException($"Unknown package source '{type}'.");
        }
        var expose = Expanded(Child(map, "expose"), publicValue);
        foreach (var (name, path) in expose)
        {
            Files.Name(name);
            if (Files.IsToolBoxCommand(name) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expose a command name without .exe; toolbox is reserved.");
            Files.Inside(directory, path);
        }
        var shortcuts = new Dictionary<string, string>(Expanded(Child(map, "shortcuts"), publicValue), Files.Names);
        foreach (var (name, path) in shortcuts)
        {
            MenuShortcuts.ValidateName(name);
            Files.Inside(directory, path);
        }
        string? sha = Opt("sha256");
        if (sha != null && !Regex.IsMatch(sha, "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("Invalid SHA-256.");
        return new(type, input, Opt("version") ?? "latest", Opt("asset"), sha, Opt("token"), recipe, expose, shortcuts);
    }

    private static ProcessSpec ReadProcess(YamlNode node, string directory, Func<string, string> expand)
    {
        var p = Mapping(node, "process");
        Keys(p, "command", "args", "working_directory", "env", "autostart", "restart", "restart_delay", "stop_timeout");
        string restart = Optional(p, "restart") ?? "never";
        if (restart is not ("never" or "on-failure" or "always")) throw new InvalidDataException("Invalid restart policy.");
        var args = Child(p, "args") switch
        {
            null => Array.Empty<string>(),
            YamlSequenceNode items => items.Select(x => expand(Scalar(x))).ToArray(),
            _ => throw new InvalidDataException("args must be a sequence.")
        };
        string cmd = expand(Required(p, "command"));
        if (cmd.Contains('/') || cmd.Contains('\\')) cmd = Path.GetFullPath(cmd, directory);
        return new(cmd, args, Path.GetFullPath(expand(Optional(p, "working_directory") ?? "."), directory),
            Expanded(Child(p, "env"), expand), bool.Parse(Optional(p, "autostart") ?? "false"), restart,
            Seconds(p, "restart_delay", 2, 0.1), Seconds(p, "stop_timeout", 5, 0));
    }

    private static TimeSpan Seconds(YamlMappingNode map, string key, double fallback, double min)
    {
        double seconds = Optional(map, key) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : fallback;
        if (!double.IsFinite(seconds) || seconds < min || seconds > 86400) throw new InvalidDataException($"Invalid {key} in seconds.");
        return TimeSpan.FromSeconds(seconds);
    }

    private static YamlMappingNode Mapping(YamlNode? n, string name) => n as YamlMappingNode ?? throw new InvalidDataException($"Expected mapping '{name}'.");
    private static string Scalar(YamlNode n) => n is YamlScalarNode { Value: { } value } ? value : throw new InvalidDataException("Expected a scalar value.");
    private static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
    private static string? Optional(YamlMappingNode map, string key) => Child(map, key) is { } c ? Scalar(c) : null;
    private static string Required(YamlMappingNode map, string key) => Optional(map, key) is { Length: > 0 } s ? s : throw new InvalidDataException($"Missing '{key}'.");
    private static void Keys(YamlMappingNode map, params string[] allowed)
    {
        foreach (var key in map.Children.Keys)
            if (!allowed.Contains(Scalar(key), StringComparer.Ordinal)) throw new InvalidDataException($"Unknown field '{Scalar(key)}'.");
    }
    private static Dictionary<string, string> Strings(YamlNode? n) => n == null ? new() :
        Mapping(n, "key/value map").Children.ToDictionary(kv => Scalar(kv.Key), kv => Scalar(kv.Value), StringComparer.Ordinal);

    private static Dictionary<string, string> Expanded(YamlNode? n, Func<string, string> expand) =>
        Strings(n).ToDictionary(kv => kv.Key, kv => expand(kv.Value), StringComparer.Ordinal);
}

internal sealed partial class Secrets(Locations locations)
{
    private JsonElement? store;
    private static readonly ConcurrentDictionary<string, byte> Known = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\$\{([^{}]+)\}")]
    private static partial Regex References();

    public string Expand(string input, string dir, Dictionary<string, string> variables, bool allowSecret = true)
    {
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        string Walk(string s) => References().Replace(s, match =>
        {
            string key = match.Groups[1].Value;
            if (key.StartsWith("vars.", StringComparison.Ordinal))
            {
                string name = key[5..];
                if (!variables.TryGetValue(name, out string? value)) throw new InvalidDataException($"Unknown variable '{name}'.");
                if (!visiting.Add(name)) throw new InvalidDataException($"Variable cycle at '{name}'.");
                try { return Walk(value); } finally { visiting.Remove(name); }
            }
            if (key.StartsWith("env.", StringComparison.Ordinal))
                return Environment.GetEnvironmentVariable(key[4..]) ?? throw new InvalidDataException($"Unknown environment variable '{key[4..]}'.");
            if (key.StartsWith("secrets.", StringComparison.Ordinal))
            {
                if (!allowSecret) throw new InvalidDataException("A secret cannot be published as an executable path.");
                store ??= Files.ReadJson<JsonElement>(Path.Combine(locations.Config, "secrets.json"));
                var node = store.Value;
                foreach (string part in key[8..].Split('.'))
                    if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(part, out node))
                        throw new InvalidDataException($"Missing secret '{key}'.");
                string value = node.GetString() ?? throw new InvalidDataException($"Expected string for '{key}'.");
                if (value.Length > 0) Known.TryAdd(value, 0);
                return value;
            }
            return key switch
            {
                "HOME" => Locations.Home,
                "OS" => Locations.Platform,
                "ARCH" => "x64",
                "MANIFEST_DIR" => dir,
                _ => throw new InvalidDataException($"Unknown substitution '{key}'.")
            };
        });
        return Walk(input);
    }

    public static string Redact(string text)
    {
        foreach (string secret in Known.Keys.OrderByDescending(x => x.Length))
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return text;
    }
}
