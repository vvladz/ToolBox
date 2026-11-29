using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ToolBox;

namespace ToolBox.Tests;

internal static class Probe
{
    public static async Task<int> Main(string[] args)
    {
        switch (args)
        {
            case ["echo", ..]:
                Console.WriteLine(JsonSerializer.Serialize(args[1..]));
                Console.Error.WriteLine("probe-stderr");
                return 23;
            case ["burst", var gate, var complete]:
                while (!File.Exists(gate)) await Task.Delay(25);
                string line = new('x', 1024);
                for (int i = 0; i < 4096; i++)
                {
                    Console.Out.WriteLine(line);
                    Console.Error.WriteLine(line);
                }
                File.WriteAllText(complete, Environment.ProcessId.ToString());
                return 0;
            case ["worker", var journal]:
                using (var file = new FileStream(journal, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                using (var log = new StreamWriter(file)) log.WriteLine(Environment.ProcessId + " " + Environment.GetEnvironmentVariable("PROBE_VALUE"));
                for (; ; )
                {
                    Console.WriteLine("\u001b[32mtick-out\u001b[0m"); Console.Error.WriteLine("tick-err");
                    await Task.Delay(100);
                }
            case ["family", var journal, var mode] when OperatingSystem.IsWindows():
                var start = Commands.StartInfo(Environment.ProcessPath!, ["worker", journal]);
                int pid = StartWindows(start, mode);
                File.WriteAllText(journal + ".created.tmp", pid.ToString());
                File.Move(journal + ".created.tmp", journal + ".created", true);
                await Task.Delay(Timeout.Infinite);
                return 0;
            default: return 2;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Start
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, Cx, Cy, Fill, Flags; public short Show, ReservedSize; public nint Other, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Created { public nint Process, Thread; public int Pid, Tid; }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string file, System.Text.StringBuilder args, nint pa, nint ta, bool inherit, uint flags,
        nint env, string? cwd, ref Start start, out Created created);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    private static int StartWindows(ProcessStartInfo info, string mode)
    {
        var start = new Start { Size = Marshal.SizeOf<Start>() };
        var args = new System.Text.StringBuilder(string.Join(' ', new[] { info.FileName }.Concat(info.ArgumentList).Select(WindowsHost.Quote)));
        uint flags = mode switch { "detached" => 8u, "breakaway" => 0x01000008u, _ => 0u };
        if (!CreateProcessW(info.FileName, args, 0, 0, false, flags, 0, null, ref start, out var child))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        CloseHandle(child.Process); CloseHandle(child.Thread);
        return child.Pid;
    }
}
