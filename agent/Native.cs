using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Shellbridge;

static partial class Native
{
    const uint EsContinuous = 0x80000000;
    const uint EsSystemRequired = 0x00000001;

    /// <summary>Keeps the PC from sleeping while the session is open (this thread's lifetime).</summary>
    public static void KeepAwake() => SetThreadExecutionState(EsContinuous | EsSystemRequired);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetInformationJobObject(IntPtr job, int infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool TerminateJobObject(IntPtr job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>
/// A Windows job that kills every process in it when it is disposed or when this
/// agent exits, so PowerShell and anything it started never outlive the window.
/// </summary>
sealed class Job : IDisposable
{
    const int JobObjectExtendedLimitInformationClass = 9;
    const uint KillOnJobClose = 0x2000;
    IntPtr handle;

    public Job()
    {
        handle = Native.CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        var info = new Native.JobObjectExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = KillOnJobClose;
        var size = (uint)Unsafe.SizeOf<Native.JobObjectExtendedLimitInformation>();
        if (!Native.SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ref info, size))
            throw new Win32Exception();
    }

    public void Add(Process process)
    {
        if (!Native.AssignProcessToJobObject(handle, process.Handle)) throw new Win32Exception();
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero) return;
        Native.TerminateJobObject(handle, 1);
        Native.CloseHandle(handle);
        handle = IntPtr.Zero;
    }
}
