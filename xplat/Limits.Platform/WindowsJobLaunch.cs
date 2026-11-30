using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DesktopWidgets.Limits.Platform;

// Assign the job and restrict inherited handles in the same CreateProcess call.
// Keep the child suspended only until the managed Process has opened its own handle.
[SupportedOSPlatform("windows")]
internal static class WindowsJobLaunch
{
    internal static readonly object InheritanceGate = new();

    [StructLayout(LayoutKind.Sequential)]
    struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Created { public nint Process, Thread; public int Id, ThreadId; }

    [DllImport("kernel32", SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint attribute, nint values, nuint size, nint old, nint returned);
    [DllImport("kernel32")]
    static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string file, StringBuilder command, nint ps, nint ts, bool inherit, uint flags,
        nint environment, string directory, ref Startup startup, out Created created);
    [DllImport("kernel32", SetLastError = true)]
    static extern uint ResumeThread(nint thread);

    static string Quote(string value)
    {
        if (value.Length != 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"')) return value;
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') result.Append('\\', slashes + 1);
            result.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    public static unsafe Process Start(ProcessStartInfo info, SafeFileHandle job, AnonymousPipeServerStream input,
        AnonymousPipeServerStream output, AnonymousPipeServerStream error, Action<Process> beforeResume = null)
    {
        nint* handles = stackalloc nint[] { input.ClientSafePipeHandle.DangerousGetHandle(),
            output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle() };
        nint jobHandle = job.DangerousGetHandle();
        nuint bytes = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref bytes);
        nint list = Marshal.AllocHGlobal(checked((int)bytes));
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(list, 2, 0, ref bytes);
            if (!initialized || !UpdateProcThreadAttribute(list, 0, 0x20002, (nint)handles, (nuint)(3 * IntPtr.Size), 0, 0)
                || !UpdateProcThreadAttribute(list, 0, 0x2000D, (nint)(&jobHandle), (nuint)IntPtr.Size, 0, 0))
                throw new Win32Exception();
            var startup = new Startup { Size = sizeof(Startup), Flags = 0x100, Input = handles[0], Output = handles[1],
                Error = handles[2], Attributes = list };
            var command = new StringBuilder(Quote(info.FileName)).Append(' ').Append(info.ArgumentList.Count > 0
                ? string.Join(" ", info.ArgumentList.Select(Quote)) : info.Arguments);
            string env = string.Join('\0', info.Environment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Key + "=" + kv.Value)) + "\0\0";
            Created child;
            const uint noWindow = 0x08000000, extendedStartup = 0x80000, unicodeEnvironment = 0x400, suspended = 4;
            fixed (char* environment = env)
                if (!CreateProcess(info.FileName, command, 0, 0, true, noWindow | extendedStartup | unicodeEnvironment | suspended,
                    (nint)environment, info.WorkingDirectory, ref startup, out child)) throw new Win32Exception();
            using var nativeProcess = new SafeFileHandle(child.Process, true);
            using var nativeThread = new SafeFileHandle(child.Thread, true);
            var process = Process.GetProcessById(child.Id);
            try
            {
                _ = process.SafeHandle;
                beforeResume?.Invoke(process);
                if (ResumeThread(nativeThread.DangerousGetHandle()) == uint.MaxValue) throw new Win32Exception();
                return process;
            }
            catch { process.Dispose(); throw; }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            GC.KeepAlive(job);
        }
    }
}
