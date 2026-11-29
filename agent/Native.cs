using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Shellbridge;

static partial class Native
{
    const uint EsContinuous = 0x80000000;
    const uint EsSystemRequired = 0x00000001;

    /// <summary>Keeps the PC from sleeping while the session is open (this thread's lifetime).</summary>
    public static void KeepAwake() => SetThreadExecutionState(EsContinuous | EsSystemRequired);

    const uint LoadLibrarySearchSystem32 = 0x00000800;

    /// <summary>
    /// DLLs loaded by name from now on (by Windows components such as comctl32, and by .NET)
    /// come from System32 only, not from the exe's folder: a DLL planted next to the exe in
    /// Downloads must never run in this (usually elevated) process. Static imports are covered
    /// by the /DEPENDENTLOADFLAG linker setting, our own P/Invokes by DefaultDllImportSearchPaths.
    /// </summary>
    public static void LoadDllsFromSystem32Only()
    {
        if (!SetDefaultDllDirectories(LoadLibrarySearchSystem32)) throw new Win32Exception();
        // .NET's own P/Invokes (TLS, sockets, processes, pipes, registry...) look in the exe's
        // folder first, by full path, which even bypasses KnownDLLs. Route every assembly that
        // calls into Windows through a resolver that loads from System32 by full path instead.
        foreach (var assembly in new[]
        {
            typeof(object).Assembly, typeof(SHA256).Assembly, typeof(SslStream).Assembly, typeof(HttpClient).Assembly,
            typeof(Socket).Assembly, typeof(Dns).Assembly, typeof(NetworkInterface).Assembly, typeof(IPAddress).Assembly,
            typeof(ClientWebSocket).Assembly, typeof(WebSocket).Assembly, typeof(Process).Assembly,
            typeof(NamedPipeServerStream).Assembly, typeof(Registry).Assembly, typeof(WindowsIdentity).Assembly,
            typeof(ObjectSecurity).Assembly, typeof(Native).Assembly,
        }.Distinct())
        {
            NativeLibrary.SetDllImportResolver(assembly, FromSystem32);
        }
    }

    static IntPtr FromSystem32(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var file = Path.GetFileName(name);
        if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) file += ".dll";
        var path = Path.Combine(Environment.SystemDirectory, file);
        return NativeLibrary.TryLoad(path, out var handle)
            ? handle
            : throw new DllNotFoundException($"{file} is not in {Environment.SystemDirectory}");
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint flags);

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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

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

    public void Add(Process process) => Add(process.Handle);

    public void Add(IntPtr process)
    {
        if (!Native.AssignProcessToJobObject(handle, process)) throw new Win32Exception();
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero) return;
        Native.TerminateJobObject(handle, 1);
        Native.CloseHandle(handle);
        handle = IntPtr.Zero;
    }
}
