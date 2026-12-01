using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Shellbridge;

/// <summary>
/// The helper: this exe started by the service (Start with Windows) with --helper, as SYSTEM, in the session on
/// the PC's screen. It is the agent as usual, except that it follows the input desktop for the screen (so it sees
/// and controls the sign-in screen, the lock screen and UAC prompts), runs PowerShell as the person signed in to
/// that session (elevated when they are an administrator) or, at the sign-in screen, as SYSTEM, and asks the
/// service for Ctrl+Alt+Del and for a restart after an update.
/// </summary>
static unsafe partial class UserSession
{
    /// <summary>Whether this process is the service's helper.</summary>
    public static bool Helper { get; set; }

    static uint Session => ProcessIdToSessionId((uint)Environment.ProcessId, out var s) ? s : 0;

    /// <summary>DOMAIN\user signed in to this session; null at the sign-in screen.</summary>
    public static string? SignedIn()
    {
        var user = Query(5); // WTSUserName
        if (string.IsNullOrEmpty(user)) return null;
        var domain = Query(7); // WTSDomainName
        return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
    }

    static string? Query(int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, Session, infoClass, out var buffer, out _)) return null;
        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    /// <summary>
    /// The token PowerShell runs with: the signed-in person's, the elevated half when UAC split it (they are an
    /// administrator). Zero when nobody is signed in: PowerShell then runs as SYSTEM, like this process. The
    /// caller closes it.
    /// </summary>
    public static IntPtr PowerShellToken(out bool elevated)
    {
        if (!WTSQueryUserToken(Session, out var token))
        {
            elevated = true;
            return IntPtr.Zero;
        }
        int type, length;
        if (GetTokenInformation(token, 18 /* TokenElevationType */, &type, sizeof(int), &length) && type == 3 /* limited */)
        {
            IntPtr linked;
            if (GetTokenInformation(token, 19 /* TokenLinkedToken */, &linked, sizeof(IntPtr), &length))
            {
                CloseHandle(token);
                elevated = true;
                return linked; // a primary token: this process holds SeTcbPrivilege
            }
        }
        using var identity = new WindowsIdentity(token);
        elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        return token;
    }

    /// <summary>Whether PowerShell will run elevated (as SYSTEM, or as an administrator), for the window and the relay.</summary>
    public static bool PowerShellElevated()
    {
        var token = PowerShellToken(out var elevated);
        if (token != IntPtr.Zero) CloseHandle(token);
        return elevated;
    }

    /// <summary>The signed-in person's own token (not elevated), or zero when nobody is. The caller closes it.</summary>
    public static IntPtr SignedInToken() => WTSQueryUserToken(Session, out var token) ? token : IntPtr.Zero;

    /// <summary>The Desktop folder of whoever is signed in (wherever it was moved, OneDrive's too), or null when nobody is.</summary>
    public static string? DesktopFolder()
    {
        if (!WTSQueryUserToken(Session, out var token)) return null;
        try
        {
            var desktop = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"); // FOLDERID_Desktop
            if (SHGetKnownFolderPath(&desktop, 0, token, out var path) != 0) return null;
            try
            {
                return Marshal.PtrToStringUni(path);
            }
            finally
            {
                Marshal.FreeCoTaskMem(path);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(Guid* folder, uint flags, IntPtr token, out IntPtr path);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(IntPtr token, int infoClass, void* info, int length, int* returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(IntPtr handle);
}

/// <summary>Starting a process with a given token (CreateProcessAsUser): the service's helper, and PowerShell as the signed-in person.</summary>
static unsafe partial class UserProcess
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public uint Length;
        public IntPtr Descriptor;
        public int Inherit;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public uint cb;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Count;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    public readonly record struct Started(IntPtr Process, int Id, SafeFileHandle? Stdout, SafeFileHandle? Stderr);

    /// <summary>
    /// Starts exe as the owner of <paramref name="token"/> on winsta0\default. With <paramref name="redirect"/>: no
    /// window, stdin at end-of-file and stdout and stderr readable here. With a job: added to it before it runs.
    /// The caller closes Started.Process.
    /// </summary>
    public static Started Create(IntPtr token, string exe, IReadOnlyList<string> args, string? directory, IntPtr environment, bool redirect, Job? job = null)
    {
        var line = new StringBuilder(Quote(exe));
        foreach (var a in args) line.Append(' ').Append(Quote(a));
        var command = (line + "\0").ToCharArray();
        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero, errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
        try
        {
            var si = new StartupInfo { cb = (uint)sizeof(StartupInfo) };
            if (redirect)
            {
                Pipe(out inRead, out inWrite, childReads: true);
                Pipe(out outRead, out outWrite, childReads: false);
                Pipe(out errRead, out errWrite, childReads: false);
                si.Flags = 0x100 | 0x1; // STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW
                si.ShowWindow = 0; // SW_HIDE
                si.StdInput = inRead;
                si.StdOutput = outWrite;
                si.StdError = errWrite;
            }
            var flags = 0x400u /* CREATE_UNICODE_ENVIRONMENT */ | (redirect ? 0x08000000u /* CREATE_NO_WINDOW */ : 0) | (job is not null ? 0x4u /* CREATE_SUSPENDED */ : 0);
            ProcessInformation pi;
            fixed (char* desktop = "winsta0\\default", cmd = command)
            {
                si.Desktop = (IntPtr)desktop;
                if (!CreateProcessAsUserW(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, redirect ? 1 : 0, flags, environment, directory, &si, &pi))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"could not start {Path.GetFileName(exe)}");
            }
            if (job is not null)
            {
                try
                {
                    job.Add(pi.Process);
                }
                catch
                {
                    TerminateProcess(pi.Process, 1);
                    UserSession.CloseHandle(pi.Thread);
                    UserSession.CloseHandle(pi.Process);
                    throw;
                }
                ResumeThread(pi.Thread);
            }
            UserSession.CloseHandle(pi.Thread);
            var started = new Started(pi.Process, (int)pi.ProcessId,
                redirect ? new SafeFileHandle(outRead, true) : null, redirect ? new SafeFileHandle(errRead, true) : null);
            outRead = errRead = IntPtr.Zero; // owned by the SafeFileHandles now
            return started;
        }
        finally
        {
            // The child's ends, and stdin's write end: closing it gives the child end-of-file at once.
            foreach (var h in new[] { inRead, inWrite, outWrite, errWrite, outRead, errRead })
                if (h != IntPtr.Zero) UserSession.CloseHandle(h);
        }
    }

    /// <summary>An anonymous pipe whose child end can be inherited and whose other end cannot.</summary>
    static void Pipe(out IntPtr read, out IntPtr write, bool childReads)
    {
        var sa = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Inherit = 1 };
        IntPtr r, w;
        if (!CreatePipe(&r, &w, &sa, 0)) throw new Win32Exception();
        (read, write) = (r, w);
        SetHandleInformation(childReads ? w : r, 1 /* HANDLE_FLAG_INHERIT */, 0);
    }

    /// <summary>The environment block of the token's owner; release it with <see cref="FreeEnvironment"/>.</summary>
    public static IntPtr Environment(IntPtr token)
    {
        IntPtr env;
        return CreateEnvironmentBlock(&env, token, 0) ? env : IntPtr.Zero;
    }

    public static void FreeEnvironment(IntPtr env)
    {
        if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
    }

    /// <summary>The token owner's profile folder (C:\Users\name).</summary>
    public static string? ProfileFolder(IntPtr token)
    {
        uint size = 260;
        var buffer = stackalloc char[260];
        return GetUserProfileDirectoryW(token, buffer, &size) ? new string(buffer) : null;
    }

    /// <summary>A private pipe server that SYSTEM and the given user (the PowerShell it starts for them) may open.</summary>
    public static NamedPipeServerStream PipeFor(string name, string userSid)
    {
        IntPtr sd;
        if (!ServiceHost.ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:P(A;;GA;;;SY)(A;;GA;;;{userSid})", 1, &sd, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var sa = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Descriptor = sd };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name,
                0x3 /* PIPE_ACCESS_DUPLEX */ | 0x40000000 /* FILE_FLAG_OVERLAPPED */ | 0x80000 /* FILE_FLAG_FIRST_PIPE_INSTANCE */,
                0x8 /* PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS */, 1, 65536, 65536, 0, &sa);
            if (handle == new IntPtr(-1)) throw new Win32Exception();
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, new SafePipeHandle(handle, true));
        }
        finally
        {
            ServiceHost.LocalFree(sd);
        }
    }

    /// <summary>One argument as CommandLineToArgvW reads it back.</summary>
    static string Quote(string a)
    {
        if (a.Length > 0 && a.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return a;
        var sb = new StringBuilder("\"");
        for (var i = 0; i < a.Length; i++)
        {
            var slashes = 0;
            while (i < a.Length && a[i] == '\\')
            {
                slashes++;
                i++;
            }
            if (i == a.Length)
            {
                sb.Append('\\', slashes * 2);
                break;
            }
            if (a[i] == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
            else sb.Append('\\', slashes).Append(a[i]);
        }
        return sb.Append('"').ToString();
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(IntPtr token, string application, char* commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        int inheritHandles, uint flags, IntPtr environment, string? directory, StartupInfo* startup, ProcessInformation* info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(IntPtr* read, IntPtr* write, SecurityAttributes* attributes, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances, uint outSize, uint inSize, uint timeout, SecurityAttributes* attributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(IntPtr thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(IntPtr* environment, IntPtr token, int inherit);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(IntPtr environment);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetUserProfileDirectoryW(IntPtr token, char* directory, uint* size);
}
