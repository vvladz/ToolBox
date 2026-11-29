using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ToolBox;

internal static class Commands
{
    internal static IEnumerable<string> SearchDirectories(string? path = null, string? workingDirectory = null)
    {
        string cwd = workingDirectory ?? Environment.CurrentDirectory;
        return (path ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => OperatingSystem.IsWindows() ? Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')) : dir)
            .Select(dir => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.Length == 0 ? "." : dir, cwd)));
    }

    internal static string Locate(string command, string? path = null, string? workingDirectory = null, string? excludeDirectory = null)
    {
        var candidates = Path.IsPathFullyQualified(command) ? new[] { command } :
            SearchDirectories(path, workingDirectory)
                .Where(dir => !string.Equals(dir, excludeDirectory, Files.PathComparison))
                .Select(dir => Path.Combine(dir, command));
        foreach (var file in candidates)
        {
            if (File.Exists(file) && (!OperatingSystem.IsLinux() || UnixHost.Executable(file))) return file;
            if (OperatingSystem.IsWindows() && File.Exists(file + ".exe")) return file + ".exe";
            if (OperatingSystem.IsWindows() && File.Exists(file + ".com")) return file + ".com";
        }
        throw new FileNotFoundException($"Executable '{command}' was not found.");
    }

    internal static ProcessStartInfo StartInfo(string target, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(target) { UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<int> Run(string file, string[] args, CancellationToken ct)
    {
        using var process = Process.Start(StartInfo(file, args)) ?? throw new IOException($"Could not start '{file}'.");
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }

    internal static async Task RunChecked(string file, string[] args, CancellationToken ct)
    {
        int code = await Run(file, args, ct);
        if (code != 0) throw new IOException($"{Path.GetFileName(file)} {args[0]} exited with code {code}.");
    }

    internal static async Task<int> Forward(string target, string[] args, FileStream? lease = null)
    {
        using (lease)
        {
            if (OperatingSystem.IsLinux())
            {
                if (lease != null) UnixHost.Inherit(lease);
                return UnixHost.Exec(target, args);
            }
            using var child = Process.Start(StartInfo(target, args)) ?? throw new IOException("Could not start command.");
            ConsoleCancelEventHandler handler = (_, e) => e.Cancel = true;
            Console.CancelKeyPress += handler;
            try { await child.WaitForExitAsync(); return child.ExitCode; }
            finally { Console.CancelKeyPress -= handler; }
        }
    }
}

internal sealed class OwnedProcess(Process process, StreamReader output, StreamReader error, SafeFileHandle? job) : IDisposable
{
    public Process Process { get; } = process;
    public StreamReader Output { get; } = output;
    public StreamReader Error { get; } = error;

    public static async Task<OwnedProcess> Start(string executable, ProcessSpec spec, Locations paths, string? leaseFile)
    {
        var info = Commands.StartInfo(executable, spec.Args);
        info.WorkingDirectory = spec.WorkingDirectory;
        foreach (var (key, value) in spec.Env) info.Environment[key] = value;
        info.Environment["PATH"] = paths.Bin + Path.PathSeparator + info.Environment["PATH"];
        if (OperatingSystem.IsWindows()) return WindowsHost.Own(info);
        using var ready = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var group = Self.Command("_group", ready.GetClientHandleAsString(), leaseFile ?? "", executable);
        foreach (var arg in spec.Args) group.ArgumentList.Add(arg);
        group.WorkingDirectory = spec.WorkingDirectory;
        foreach (var (key, value) in info.Environment) group.Environment[key] = value;
        group.RedirectStandardOutput = group.RedirectStandardError = group.RedirectStandardInput = true;
        var child = Process.Start(group) ?? throw new IOException("Could not start process group.");
        try
        {
            ready.DisposeLocalCopyOfClientHandle();
            child.StandardInput.Close();
            using var reader = new StreamReader(ready);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? readyLine = await reader.ReadLineAsync(timeout.Token);
            if (readyLine != "ready") throw new IOException(readyLine ?? "Process group exited during startup.");
            // Successful exec closes the acknowledgement descriptor before the program starts.
            if (await reader.ReadLineAsync(timeout.Token) is { } error) throw new IOException(error);
            return new(child, child.StandardOutput, child.StandardError, null);
        }
        catch
        {
            await UnixHost.StopGroup(child, TimeSpan.Zero);
            child.Dispose();
            throw;
        }
    }

    public async Task Stop(TimeSpan timeout)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Process.HasExited && timeout > TimeSpan.Zero && Process.CloseMainWindow())
                await Task.WhenAny(Process.WaitForExitAsync(), Task.Delay(timeout));
            WindowsHost.Terminate(job!);
        }
        else await UnixHost.StopGroup(Process, timeout);
        await Process.WaitForExitAsync();
    }

    public void Dispose()
    {
        job?.Dispose();
        Output.Dispose(); Error.Dispose(); Process.Dispose();
    }
}

internal static class UnixHost
{
    [DllImport("libc", SetLastError = true)] private static extern int access(string file, int mode);
    internal static bool Executable(string file) => access(file, 1) == 0;
    [DllImport("libc", SetLastError = true)] private static extern int setpgid(int pid, int pgid);
    [DllImport("libc", SetLastError = true)] private static extern int setsid();
    [DllImport("libc", SetLastError = true)] private static extern int execv(string path, IntPtr argv);
    [DllImport("libc", SetLastError = true)] private static extern int kill(int target, int signal);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int cmd, int arg);
    [DllImport("libc", SetLastError = true)] private static extern int dup2(int source, int target);

    public static void Inherit(FileStream lease)
    {
        if (fcntl(lease.SafeFileHandle.DangerousGetHandle().ToInt32(), 2, 0) < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public static int GroupExec(string[] args)
    {
        using var ready = new AnonymousPipeClientStream(PipeDirection.Out, args[0]);
        using var writer = new StreamWriter(ready, new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            if (fcntl(ready.SafePipeHandle.DangerousGetHandle().ToInt32(), 2, 1) < 0 || setpgid(0, 0) < 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            using var lease = args[1].Length == 0 ? null : new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (lease != null) Inherit(lease);
            writer.WriteLine("ready");
            return Exec(args[2], args[3..]);
        }
        catch (Exception e) { writer.WriteLine(Files.NonSecretError(e)); return 126; }
    }

    public static int Exec(string file, string[] args)
    {
        var strings = new[] { file }.Concat(args).Select(Marshal.StringToCoTaskMemUTF8).Append(IntPtr.Zero).ToArray();
        IntPtr array = Marshal.AllocHGlobal(strings.Length * IntPtr.Size);
        try
        {
            Marshal.Copy(strings, 0, array, strings.Length);
            execv(file, array);
            int errno = Marshal.GetLastPInvokeError();
            throw new Win32Exception(errno, $"Could not execute '{file}': {new Win32Exception(errno).Message}");
        }
        finally { Marshal.FreeHGlobal(array); foreach (var ptr in strings) Marshal.FreeCoTaskMem(ptr); }
    }

    public static void Detach()
    {
        if (setsid() < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var dev = new FileStream("/dev/null", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        for (int fd = 0; fd < 3; fd++)
            if (dup2(dev.SafeFileHandle.DangerousGetHandle().ToInt32(), fd) < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static async Task StopGroup(Process p, TimeSpan timeout)
    {
        int pgid = -p.Id;
        if (kill(pgid, 15) < 0 && !p.HasExited)
        {
            // A request can arrive before the group trampoline starts. Stop the leader as well.
            kill(p.Id, 15);
            kill(pgid, 15);
        }
        var timer = Stopwatch.StartNew();
        while (kill(pgid, 0) == 0 && timer.Elapsed < timeout) await Task.Delay(40);
        if (kill(pgid, 0) == 0) kill(pgid, 9);
        if (!p.HasExited) kill(p.Id, 9);
    }
}

internal static class WindowsHost
{
    private const uint Suspended = 4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
    [StructLayout(LayoutKind.Sequential)] private struct Security { public int Size; public nint Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize; public nint Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupEx { public Startup Info; public nint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct Created { public nint Process, Thread; public int Pid, Tid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime; public uint Flags; public nuint Min, Max; public uint Active;
        public nuint Affinity; public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public Limits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string application, StringBuilder arguments, nint processAttributes, nint threadAttributes, bool inherit,
        uint flags, nint environment, string? cwd, ref StartupEx startup, out Created result);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref Security sa, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(nint sa, nint name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobLimits value, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32", SetLastError = true)] private static extern bool IsProcessInJob(nint process, nint job, out bool inJob);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(nint job, int type, out JobLimits limits, uint size, out uint returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint creation, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int info, ref uint value, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);

    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    internal static void RemoveReadOnly(string path)
    {
        // A local Git clone may hard-link objects. Removing the directory entry must preserve
        // the read-only attributes of the same object in the source repository.
        using var file = CreateFileW(path, 0x10000, 7, 0, 3, 0x02200000, 0);
        uint disposition = 0x01 | 0x10; // DELETE | IGNORE_READONLY_ATTRIBUTE
        if (file.IsInvalid || !SetFileInformationByHandle(file, 21, ref disposition, sizeof(uint)))
            throw new IOException($"Could not remove '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }
    internal static string Quote(string arg)
    {
        var quoted = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') quoted.Append('\\', slashes * 2 + 1);
            else quoted.Append('\\', slashes);
            quoted.Append(c); slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }
    private static StringBuilder Arguments(ProcessStartInfo info) =>
        new(string.Join(" ", new[] { info.FileName }.Concat(info.ArgumentList).Select(Quote)));

    internal static void Detached(ProcessStartInfo info)
    {
        uint flags = NoWindow;
        Check(IsProcessInJob(-1, 0, out bool inJob));
        if (inJob)
        {
            Check(QueryInformationJobObject(0, 9, out var limits, (uint)Marshal.SizeOf<JobLimits>(), out _));
            if ((limits.Basic.Flags & 0x2000) != 0 && (limits.Basic.Flags & 0x1000) == 0)
            {
                if ((limits.Basic.Flags & 0x0800) == 0)
                    throw new InvalidOperationException("The parent job requires its children to exit with it. Use 'toolbox agent run' in this session.");
                flags |= 0x01000000; // Only when the owning job explicitly permits a detached lifetime.
            }
        }
        var startup = new StartupEx { Info = new() { Size = Marshal.SizeOf<Startup>() } };
        Check(CreateProcessW(info.FileName, Arguments(info), 0, 0, false, flags, 0, null, ref startup, out var child));
        using var process = new SafeFileHandle(child.Process, true);
        using var thread = new SafeFileHandle(child.Thread, true);
    }

    internal static void Terminate(SafeFileHandle job) => Check(TerminateJobObject(job, 1));

    internal static OwnedProcess Own(ProcessStartInfo info)
    {
        var job = CreateJobObjectW(0, 0);
        var sa = new Security { Size = Marshal.SizeOf<Security>(), Inherit = 1 };
        var keep = new List<IDisposable>();
        nint list = 0, values = 0, env = 0;
        bool initialized = false;
        try
        {
            Check(!job.IsInvalid);
            var limits = new JobLimits { Basic = new() { Flags = 0x2000 | 0x0800 } }; // KILL_ON_JOB_CLOSE | BREAKAWAY_OK
            Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()));
            (SafeFileHandle Read, SafeFileHandle Write) Pipe(bool childReads)
            {
                Check(CreatePipe(out var read, out var write, ref sa, 0));
                keep.Add(read); keep.Add(write);
                Check(SetHandleInformation(childReads ? write : read, 1, 0));
                return (read, write);
            }
            var input = Pipe(true); var stdout = Pipe(false); var stderr = Pipe(false);
            nuint size = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref size);
            list = Marshal.AllocHGlobal((nint)size);
            Check(InitializeProcThreadAttributeList(list, 1, 0, ref size)); initialized = true;
            nint[] handles = [input.Read.DangerousGetHandle(), stdout.Write.DangerousGetHandle(), stderr.Write.DangerousGetHandle()];
            values = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            Marshal.Copy(handles, 0, values, handles.Length);
            Check(UpdateProcThreadAttribute(list, 0, 0x20002, values, (nuint)(handles.Length * IntPtr.Size), 0, 0));
            var start = new StartupEx
            {
                Attributes = list,
                Info = new()
                {
                    Size = Marshal.SizeOf<StartupEx>(),
                    Flags = 0x100,
                    Input = handles[0],
                    Output = handles[1],
                    Error = handles[2]
                }
            };
            string block = string.Join('\0', info.Environment.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Key + "=" + x.Value)) + "\0";
            env = Marshal.StringToHGlobalUni(block);
            Check(CreateProcessW(info.FileName, Arguments(info), 0, 0, true, Suspended | UnicodeEnvironment | ExtendedStartup | NoWindow,
                env, info.WorkingDirectory, ref start, out var created));
            using var ph = new SafeFileHandle(created.Process, true);
            using var th = new SafeFileHandle(created.Thread, true);
            try
            {
                Check(AssignProcessToJobObject(job, ph));
                var process = Process.GetProcessById(created.Pid); keep.Add(process);
                _ = process.SafeHandle;
                var output = new StreamReader(new FileStream(stdout.Read, FileAccess.Read));
                var error = new StreamReader(new FileStream(stderr.Read, FileAccess.Read));
                Check(ResumeThread(th) != uint.MaxValue);
                keep.Remove(process); keep.Remove(stdout.Read); keep.Remove(stderr.Read);
                return new(process, output, error, job);
            }
            catch { TerminateProcess(ph, 1); throw; }
        }
        catch { job.Dispose(); throw; }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list); Marshal.FreeHGlobal(values); Marshal.FreeHGlobal(env);
            foreach (var item in keep) item.Dispose();
        }
    }
}
