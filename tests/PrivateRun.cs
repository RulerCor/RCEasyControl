using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

class PrivateRun
{
    static int Main(string[] args)
    {
        var desktopName = "RCEasyControl-RangeChecks-" + Guid.NewGuid().ToString("N");
        var desktop = CreateDesktop(desktopName, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception();
        IntPtr job = IntPtr.Zero;
        try
        {
            var exe = Path.GetFullPath(args[0]);
            var cmd = new StringBuilder("\"" + exe + "\"" + (args.Length == 2 ? " " + args[1] : ""));
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = desktopName,
                Flags = 0x100,
                Input = GetStdHandle(-10),
                Output = GetStdHandle(-11),
                Error = GetStdHandle(-12)
            };
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                throw new Win32Exception();
            var limits = new JobLimits { Flags = 0x2000 };
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()))
                throw new Win32Exception();
            ProcessInfo child;
            if (!CreateProcess(exe, cmd, IntPtr.Zero, IntPtr.Zero, true, 4, IntPtr.Zero, Path.GetDirectoryName(exe), ref startup, out child))
                throw new Win32Exception();
            try
            {
                if (!AssignProcessToJobObject(job, child.Process))
                {
                    var error = new Win32Exception();
                    TerminateProcess(child.Process, 1);
                    throw error;
                }
                if (ResumeThread(child.Thread) == uint.MaxValue)
                    throw new Win32Exception();
                if (WaitForSingleObject(child.Process, 90000) != 0)
                    throw new TimeoutException();
                int exit;
                if (!GetExitCodeProcess(child.Process, out exit))
                    throw new Win32Exception();
                return exit;
            }
            finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
        }
        finally
        {
            if (job != IntPtr.Zero)
                CloseHandle(job);
            CloseDesktop(desktop);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharWidth, CharHeight, Fill, Flags;
        public short Show, Count;
        public IntPtr Bytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo
    {
        public IntPtr Process, Thread; public int ProcessId, ThreadId;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr WorkingSetMin, WorkingSetMax;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr process, IntPtr thread,
        bool inherit, uint flags, IntPtr env, string directory, ref StartupInfo startup, out ProcessInfo child);
    [DllImport("kernel32", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr process, uint exit);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr process, out int exit);
}
