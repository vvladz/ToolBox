using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ToolBox;

internal sealed record MenuFile(string Target, string Hash, string? PreviousHash = null)
{
    internal bool Owns(string digest) => digest == Hash || digest == PreviousHash;
}

internal sealed class MenuShortcuts(Locations paths)
{
    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw new InvalidDataException($"Invalid shortcut name '{name}'.");
        Files.Inside(".", name);
    }

    internal string FilePath(string name)
    {
        ValidateName(name);
        if (!Path.IsPathFullyQualified(paths.ApplicationsMenu)) throw new IOException("Cannot locate the user's applications menu.");
        string file = OperatingSystem.IsWindows() ? name + ".lnk" : "io.github.vvladz.ToolBox.app" + Files.HashText(name) + ".desktop";
        return Path.Combine(paths.ApplicationsMenu, file);
    }

    internal void Ensure(Catalog catalog, string name, string target)
    {
        string path = FilePath(name);
        var known = catalog.MenuFiles.GetValueOrDefault(name);
        string? existing = null;
        if (Files.EntryExists(path))
        {
            if (known == null || Files.Link(path) || Directory.Exists(path)) throw Conflict();
            existing = Files.HashFile(path);
            if (!known.Owns(existing)) throw Conflict();
            if (existing == known.Hash && string.Equals(known.Target, target, Files.PathComparison))
            {
                if (known.PreviousHash != null) Save(known with { PreviousHash = null });
                return;
            }
        }

        Directory.CreateDirectory(paths.ApplicationsMenu);
        string temp = Path.Combine(paths.ApplicationsMenu, "." + Guid.NewGuid().ToString("N") + (OperatingSystem.IsWindows() ? ".lnk" : ".tmp"));
        try
        {
            if (OperatingSystem.IsWindows()) WriteShellLink(temp, target);
            else File.WriteAllText(temp, DesktopEntry(name, target));
            var next = new MenuFile(target, Files.HashFile(temp));
            if (existing != null && (Files.Link(path) || Files.HashFile(path) != existing)) throw Conflict();
            // Until the atomic replace completes, a retry can see either owned file.
            Save(next with { PreviousHash = existing });
            File.Move(temp, path, overwrite: existing != null);
            if (existing != null) Save(next);
        }
        finally { File.Delete(temp); }

        IOException Conflict() => new($"Shortcut '{name}' already exists and is not owned by this installation.");
        void Save(MenuFile file)
        {
            catalog.MenuFiles[name] = file;
            Files.WriteJson(paths.CatalogFile, catalog);
        }
    }

    internal bool Reconcile(Catalog catalog, Dictionary<string, string> errors)
    {
        bool complete = true;
        var active = new HashSet<string>(Files.Names);
        foreach (var (id, package) in catalog.Packages)
        {
            foreach (var (name, relative) in package.Shortcuts)
            {
                active.Add(name);
                string target = Files.Inside(Catalog.Content(paths, id, package), relative);
                var known = catalog.MenuFiles.GetValueOrDefault(name);
                if (known != null && known.PreviousHash == null && string.Equals(known.Target, target, Files.PathComparison)) continue;
                try { Ensure(catalog, name, target); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errors.TryAdd(id, Files.NonSecretError(ex));
                    complete = false;
                }
            }
        }
        foreach (var (name, known) in catalog.MenuFiles.ToArray())
        {
            if (active.Contains(name)) continue;
            try
            {
                string path = FilePath(name);
                if (Files.EntryExists(path) && !Files.Link(path) && !Directory.Exists(path) && known.Owns(Files.HashFile(path)))
                    File.Delete(path);
                catalog.MenuFiles.Remove(name);
                Files.WriteJson(paths.CatalogFile, catalog);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors[$"Shortcut '{name}'"] = Files.NonSecretError(ex);
                complete = false;
            }
        }
        return complete;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteShellLink(string path, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try
            {
                link.TargetPath = target;
                link.WorkingDirectory = Path.GetDirectoryName(target)!;
                link.IconLocation = target + ",0";
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject((object)link); }
        }
        finally { Marshal.FinalReleaseComObject((object)shell); }
    }

    internal static string DesktopEntry(string name, string target)
    {
        static string Value(string s) => s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
        // Exec applies its argument quoting rules after desktop-entry string escapes.
        static string Argument(string s)
        {
            string quoted = s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$").Replace("%", "%%");
            return "\"" + Value(quoted) + "\"";
        }
        string exec = Argument(target);
        // '=' is reserved in the program name, and GIO looks it up before expanding '%%'.
        // Pass such paths as data to a fixed exec command.
        if (target.Contains('=') || target.Contains('%'))
            exec = "/bin/sh -c " + Argument("exec \"$0\" \"$@\"") + " " + exec;
        return $"[Desktop Entry]\nType=Application\nName={Value(name)}\nExec={exec}\n" +
            $"Path={Value(Path.GetDirectoryName(target)!)}\nTerminal=false\nCategories=Utility;\n";
    }
}
