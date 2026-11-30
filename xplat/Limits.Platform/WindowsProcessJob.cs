using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DesktopWidgets.Limits.Platform
{
    public static class WindowsProcessJob
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcesses;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
        static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out ExtendedLimits info, uint length, IntPtr returned);

        public static bool CurrentJobHasNoLimits() =>
            QueryInformationJobObject(IntPtr.Zero, 9, out var info, (uint)Marshal.SizeOf<ExtendedLimits>(), IntPtr.Zero)
            && info.Basic.Flags == 0;

        // The handle belongs to one collection request. Closing it also terminates any remaining job members.
        internal static SafeFileHandle Create(int maximum)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
            if (job.IsInvalid)
            {
                var error = new Win32Exception();
                job.Dispose();
                throw error;
            }
            const uint activeProcessLimit = 0x8, killOnJobClose = 0x2000;
            var info = new ExtendedLimits();
            info.Basic.Flags = killOnJobClose | (maximum > 0 ? activeProcessLimit : 0);
            info.Basic.ActiveProcesses = (uint)Math.Max(0, maximum);
            if (SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<ExtendedLimits>())) return job;
            var failure = new Win32Exception();
            job.Dispose();
            throw failure;
        }

    }
}
