using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App;

internal static class UpdateLauncher
{
    public static ProcessStartInfo Command(string path, params string[] arguments)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task Run(string path, TimeSpan timeout, params string[] args)
    {
        using var p = Process.Start(Command(path, args));
        using var timer = new CancellationTokenSource(timeout);
        try { await p.WaitForExitAsync(timer.Token); }
        catch (OperationCanceledException)
        {
            if (!p.HasExited) p.Kill(true);
            await p.WaitForExitAsync();
            throw new TimeoutException("Истекло время ожидания " + Path.GetFileName(path));
        }
        if (p.ExitCode != 0) throw new IOException($"{Path.GetFileName(path)}: код выхода {p.ExitCode}.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public short Show, Bytes;
        public IntPtr Data, In, Out, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Child { public IntPtr Process, Thread; public uint Pid, Tid; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string exe, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr environment, string directory, ref Startup startup, out Child child);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
    [DllImport(SystemLibrary)] static extern int posix_spawnattr_init(out IntPtr attr);
    [DllImport(SystemLibrary)] static extern int posix_spawnattr_destroy(ref IntPtr attr);
    [DllImport(SystemLibrary)] static extern int posix_spawnattr_setflags(ref IntPtr attr, short flags);
    [DllImport(SystemLibrary)] static extern IntPtr _NSGetEnviron();
    [DllImport(SystemLibrary)] static extern int posix_spawn(out int pid, string path, IntPtr actions, ref IntPtr attr,
        [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] argv, IntPtr env);

    public static void StartWindows(string stage, bool recover = false)
    {
        string exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string script = Path.Combine(stage, "apply-update.ps1");
        string command = $"\"{exe}\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"" + (recover ? " -Recover" : "");
        var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
        const uint breakawayFromJob = 0x01000000, noWindow = 0x08000000;
        bool Launch(uint flags, out Child child) => CreateProcessW(exe, new StringBuilder(command), IntPtr.Zero,
            IntPtr.Zero, false, flags | noWindow, IntPtr.Zero, Path.GetTempPath(), ref startup, out child);
        if (!Launch(breakawayFromJob, out var child))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            if (error.NativeErrorCode != 5) throw error;
            // An ordinary child remains in the job. An unlimited job does not kill it when the widget exits.
            if (!WindowsProcessJob.CurrentJobHasNoLimits())
                throw new IOException("Windows запретила запуск отдельного помощника обновления. Если виджет запущен из ограниченной среды (Job Object), откройте его из Проводника и повторите установку.", error);
            if (!Launch(0, out child)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        CloseHandle(child.Thread);
        CloseHandle(child.Process);
    }

    public static void StartMacSession(string[] arguments)
    {
        static void Check(int error) { if (error != 0) throw new Win32Exception(error); }
        Check(posix_spawnattr_init(out var attr));
        try
        {
            const short newSession = 0x0400, closeDescriptors = 0x4000;
            Check(posix_spawnattr_setflags(ref attr, newSession | closeDescriptors));
            Check(posix_spawn(out _, "/bin/bash", IntPtr.Zero, ref attr,
                ["/bin/bash", .. arguments, null], Marshal.ReadIntPtr(_NSGetEnviron())));
        }
        finally { posix_spawnattr_destroy(ref attr); }
    }
}
