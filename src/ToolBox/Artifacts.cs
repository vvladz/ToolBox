using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ToolBox;

internal sealed record SourceInfo(string Kind, string Description, string Identity, string? Revision = null,
    string? ETag = null, DateTimeOffset? Modified = null);
internal sealed record BuiltPackage(string Generation, SourceInfo Source, Dictionary<string, string> Commands);

internal sealed class Artifacts(HttpClient http)
{
    public async Task<BuiltPackage?> Prepare(Manifest tool, string work, string output, Installed? old, CancellationToken ct)
    {
        var p = tool.Package!;
        string identity = Files.HashText(string.Join("\n", p.Type, p.Input, p.Version, p.Asset, p.Sha256));
        string describe = p.Type == "download" ? new Uri(p.Input).GetLeftPart(UriPartial.Path) : p.Input;
        if (p.Type == "download") { var uri = new UriBuilder(describe) { UserName = "", Password = "" }; describe = uri.Uri.AbsoluteUri; }
        var source = new SourceInfo(p.Type, Secrets.Redact(describe), identity);
        var prior = old?.Source.Identity == identity ? old.Source : null;
        switch (p.Type)
        {
            case "local":
                FileSystemInfo inputInfo = Directory.Exists(p.Input) ? new DirectoryInfo(p.Input) : new FileInfo(p.Input);
                string local = inputInfo.ResolveLinkTarget(true)?.FullName ?? inputInfo.FullName;
                if (Directory.Exists(local))
                {
                    if (p.Sha256 != null) throw new InvalidDataException("sha256 must refer to a file or archive.");
                    if (output.StartsWith(Path.TrimEndingDirectorySeparator(local) + Path.DirectorySeparatorChar, Files.PathComparison))
                        throw new InvalidDataException("The local source contains the package staging directory.");
                    CopyDirectory(local, output, ct);
                }
                else await Unpack(local, Path.GetFileName(p.Input), output, p.Sha256, ct);
                break;
            case "script":
                await Build(tool, work, output, ct);
                break;
            case "download":
            case "github":
                var url = p.Input;
                string name;
                string? sha = p.Sha256;
                bool authenticatedAsset = false;
                if (p.Type == "github")
                {
                    var asset = await Release(p, prior, ct);
                    if (asset == null || prior?.Revision == asset.Revision) return null;
                    source = source with { Revision = asset.Revision, ETag = asset.ETag };
                    url = asset.Url;
                    name = asset.Name;
                    sha ??= asset.Sha256;
                    authenticatedAsset = p.Token != null;
                }
                else name = Uri.UnescapeDataString(new Uri(url).Segments[^1]);
                using (var request = Request(url, authenticatedAsset ? p.Token : null, "application/octet-stream"))
                {
                    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    transfer.CancelAfter(http.Timeout);
                    if (p.Type == "download" && prior != null)
                    {
                        if (EntityTagHeaderValue.TryParse(prior.ETag, out var etag)) request.Headers.IfNoneMatch.Add(etag);
                        if (prior.Modified != null) request.Headers.IfModifiedSince = prior.Modified;
                    }
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, transfer.Token);
                    if (response.StatusCode == HttpStatusCode.NotModified && prior != null) return null;
                    response.EnsureSuccessStatusCode();
                    string temp = Path.Combine(work, "download");
                    await using (var file = File.Create(temp)) await response.Content.CopyToAsync(file, transfer.Token);
                    if (p.Type == "download") source = source with
                    {
                        ETag = response.Headers.ETag is { } tag ? Secrets.Redact(tag.ToString()) : null,
                        Modified = response.Content.Headers.LastModified
                    };
                    await Unpack(temp, name, output, sha, ct);
                }
                break;
        }
        var exports = Exports(output, p);
        return new(Fingerprint(output, ct), source, exports);
    }

    private sealed record Asset(string Name, string Url, string Revision, string? Sha256, string? ETag);
    private async Task<Asset?> Release(PackageSpec p, SourceInfo? prior, CancellationToken ct)
    {
        string release = p.Version == "latest" ? "latest" : "tags/" + Uri.EscapeDataString(p.Version);
        using var request = Request($"https://api.github.com/repos/{p.Input}/releases/{release}", p.Token, "application/vnd.github+json");
        if (EntityTagHeaderValue.TryParse(prior?.ETag, out var etag)) request.Headers.IfNoneMatch.Add(etag);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotModified && prior != null) return null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests || (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
            throw new IOException("GitHub API rate limit reached. Retry later or configure source.token for this repository.");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        var root = doc.RootElement;
        var assets = root.GetProperty("assets").EnumerateArray().Where(asset =>
        {
            string name = asset.GetProperty("name").GetString()!;
            return p.Asset != null ? FileSystemName.MatchesSimpleExpression(p.Asset, name, true) : Candidate(name);
        }).ToList();
        if (assets.Count != 1)
            throw new InvalidDataException($"Expected one matching GitHub asset, found {assets.Count}. Set source.asset explicitly.");
        var a = assets[0];
        string? digest = a.TryGetProperty("digest", out var digestNode) ? digestNode.GetString() : null;
        string tag = Secrets.Redact(root.GetProperty("tag_name").GetString()!);
        return new(a.GetProperty("name").GetString()!, a.GetProperty(p.Token == null ? "browser_download_url" : "url").GetString()!,
            $"{tag} / {a.GetProperty("id").GetInt64()} / {a.GetProperty("updated_at").GetString()} / {digest}",
            digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true ? digest[7..] : null,
            response.Headers.ETag?.ToString());
    }

    private static bool Candidate(string name)
    {
        name = name.ToLowerInvariant();
        bool os = OperatingSystem.IsWindows() ? Regex.IsMatch(name, @"(?:windows|win[-_.]?(?:x64|64)|win32)") : name.Contains("linux");
        bool cpu = Regex.IsMatch(name, @"(?:x86[_-]64|amd64|x64|win64)");
        return os && cpu && !Regex.IsMatch(name, @"(?:checksum|sha(?:256|512)|debug|symbols|\.sig$|\.asc$|\.msi$|\.deb$|\.rpm$|\.7z$|\.tar\.xz$)");
    }

    internal static HttpRequestMessage Request(string uri, string? token, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("ToolBox/0.1");
        request.Headers.Accept.ParseAdd(accept);
        if (token != null)
        {
            if (request.RequestUri is not { Scheme: "https", Host: "api.github.com" })
                throw new InvalidDataException("GitHub credentials require the GitHub API.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    private static async Task Build(Manifest tool, string work, string output, CancellationToken ct)
    {
        var recipe = tool.Package!.Build!;
        string? shell = recipe.Shell;
        if (shell != null && (shell.Contains('/') || shell.Contains('\\')) && !Path.IsPathFullyQualified(shell))
            shell = Path.GetFullPath(shell, Path.GetDirectoryName(tool.File)!);
        string? interpreter = Path.GetFileNameWithoutExtension(shell)?.ToLowerInvariant();
        bool powershell = interpreter is "pwsh" or "powershell";
        string extension = powershell ? ".ps1" : interpreter == "cmd" ? ".cmd" : ".sh";
        string script = recipe.File ?? Path.Combine(Path.GetDirectoryName(work)!, "recipe" + extension);
        if (recipe.Run != null) await File.WriteAllTextAsync(script, recipe.Run.Replace("\r\n", "\n"), new UTF8Encoding(powershell), ct);
        else if (!File.Exists(script)) throw new FileNotFoundException("Build script file not found.", script);
        var start = new ProcessStartInfo(shell ?? script)
        {
            WorkingDirectory = work,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        if (powershell)
        {
            start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-File");
        }
        if (interpreter == "cmd") { start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); }
        if (shell != null) start.ArgumentList.Add(script);
        foreach (var (name, value) in recipe.Env) start.Environment[name] = value;
        start.Environment["TOOLBOX_WORK"] = work;
        start.Environment["TOOLBOX_OUTPUT"] = output;
        start.Environment["TOOLBOX_CONFIG"] = tool.File;
        start.Environment["TOOLBOX_OS"] = Locations.Platform;
        start.Environment["TOOLBOX_ARCH"] = "x64";
        start.Environment["TOOLBOX_RID"] = Locations.Rid;
        using var process = Process.Start(start) ?? throw new IOException("Could not start build shell.");
        process.StandardInput.Close();
        using var cancellation = ct.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var stdout = DiagnosticTail(process.StandardOutput, ct);
        var stderr = DiagnosticTail(process.StandardError, ct);
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(ct));
        if (process.ExitCode != 0)
        {
            string detail = await stderr;
            if (detail.Length == 0) detail = await stdout;
            throw new InvalidDataException($"Build recipe exited with code {process.ExitCode}." +
                (detail.Length == 0 ? "" : Environment.NewLine + Secrets.Redact(detail)));
        }
    }

    private static async Task<string> DiagnosticTail(StreamReader reader, CancellationToken ct)
    {
        const int limit = 2048;
        var tail = new StringBuilder(limit);
        var chunk = new char[limit];
        int count;
        while ((count = await reader.ReadAsync(chunk, ct)) != 0)
        {
            int excess = tail.Length + count - limit;
            if (excess > 0) tail.Remove(0, excess);
            tail.Append(chunk, 0, count);
        }
        return tail.ToString().Trim();
    }

    private static async Task Unpack(string file, string name, string output, string? sha, CancellationToken ct)
    {
        if (Files.Link(file)) throw new InvalidDataException("Linked input files are unsupported.");
        if (sha != null && !string.Equals(Files.HashFile(file), sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 mismatch.");
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(file);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string path = ArchivePath(output, entry.FullName);
                int type = (entry.ExternalAttributes >> 16) & 0xf000;
                if (type is not (0 or 0x4000 or 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Archive links and special files are unsupported.");
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var target = new FileStream(path, FileMode.CreateNew))
                await using (var content = entry.Open()) await content.CopyToAsync(target, ct);
                if (!OperatingSystem.IsWindows() && entry.ExternalAttributes >> 16 != 0)
                    File.SetUnixFileMode(path, (UnixFileMode)((entry.ExternalAttributes >> 16) & 0x1ff));
            }
        }
        else if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await using var raw = File.OpenRead(file);
            await using var gzip = new GZipStream(raw, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            {
                string path = ArchivePath(output, entry.Name);
                if (entry.EntryType == TarEntryType.Directory) { Directory.CreateDirectory(path); continue; }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw new InvalidDataException("Archive links and special files are unsupported.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var target = new FileStream(path, FileMode.CreateNew))
                    if (entry.DataStream != null) await entry.DataStream.CopyToAsync(target, ct);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, entry.Mode & (UnixFileMode)0x1ff);
            }
        }
        else
        {
            string dest = Files.Inside(output, name);
            File.Copy(file, dest);
        }
    }

    private static string ArchivePath(string root, string entry)
    {
        string path = entry.Replace('\\', '/').TrimEnd('/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path == ".") return root;
        return Files.Inside(root, path);
    }

    private static void CopyDirectory(string src, string dest, CancellationToken ct)
    {
        if (Files.Link(src)) throw new InvalidDataException("Linked package inputs are unsupported.");
        foreach (string path in Directory.EnumerateFileSystemEntries(src))
        {
            ct.ThrowIfCancellationRequested();
            if (Files.Link(path)) throw new InvalidDataException("Linked package inputs are unsupported.");
            string target = Path.Combine(dest, Path.GetFileName(path));
            if (Directory.Exists(path)) { Directory.CreateDirectory(target); CopyDirectory(path, target, ct); }
            else File.Copy(path, target);
        }
    }

    internal static IEnumerable<string> PackageFiles(string root)
    {
        foreach (string item in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            if (Files.Link(item)) throw new InvalidDataException("Package outputs cannot contain links.");
            if (Directory.Exists(item)) { foreach (string child in PackageFiles(item)) yield return child; }
            else yield return item;
        }
    }

    internal static string Fingerprint(string root, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count = 0;
        foreach (string file in PackageFiles(root))
        {
            ct.ThrowIfCancellationRequested();
            count++;
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\0"));
            if (!OperatingSystem.IsWindows()) hash.AppendData(BitConverter.GetBytes((int)File.GetUnixFileMode(file)));
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        if (count == 0) throw new InvalidDataException("The package contains no files.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static Dictionary<string, string> Exports(string root, PackageSpec p)
    {
        var commands = new Dictionary<string, string>(Files.CommandNames);
        foreach (var (name, target) in p.Expose)
        {
            string path = Files.Inside(root, target);
            string suffix = OperatingSystem.IsWindows() && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : "";
            if (!File.Exists(path) && File.Exists(path + suffix)) path += suffix;
            if (!File.Exists(path) && !target.Contains('/') && !target.Contains('\\'))
            {
                var candidates = PackageFiles(root).Where(f => string.Equals(Path.GetFileName(f), target, Files.PathComparison) ||
                    string.Equals(Path.GetFileName(f), target + suffix, Files.PathComparison)).Take(2).ToList();
                if (candidates.Count != 1) throw new InvalidDataException($"Expected one executable for '{name}', found {candidates.Count}.");
                path = candidates[0];
            }
            if (!File.Exists(path)) throw new InvalidDataException($"Missing executable for '{name}'.");
            for (string? current = path; current != null && !string.Equals(root, current, Files.PathComparison); current = Path.GetDirectoryName(current))
                if (Files.Link(current)) throw new InvalidDataException($"Linked executable path for '{name}'.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
            commands.Add(name, Path.GetRelativePath(root, path).Replace('\\', '/'));
        }
        return commands;
    }
}
