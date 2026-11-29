using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Shellbridge;

/// <summary>
/// Start with Windows as a Windows service (LocalSystem, automatic start), so the PC is reachable from boot,
/// before anyone signs in, and the helper can see and control the sign-in screen, the lock screen and UAC
/// prompts. Session 0, where services run, has no screen, so the service only supervises: it starts this exe
/// with --helper as SYSTEM in the session on the PC's screen (the console session), starts it again when it
/// exits or when that session changes (sign-in, sign-out, switching user), sends Ctrl+Alt+Del when the helper
/// asks (named event, SYSTEM only), and exits when the helper installed an update so that the service manager
/// starts it again from the new exe (its failure actions). The helper is the agent itself: window, session,
/// PowerShell (as the signed-in person) and screen.
/// </summary>
static unsafe partial class ServiceHost
{
    public const string Name = "shellbridge";
    const string DisplayName = "shellbridge remote support";
    const string Description = "Keeps this PC reachable for remote support with its fixed session code, also before anyone signs in. Turn it off with Start with Windows in the shellbridge window.";
    const string SasEventName = @"Global\shellbridge-sas";
    const string RestartEventName = @"Global\shellbridge-restart";
    const string OnlySystem = "D:P(A;;GA;;;SY)";

    const uint ServiceWin32OwnProcess = 0x10;
    const uint StateStopped = 1, StateStartPending = 2, StateStopPending = 3, StateRunning = 4;
    const uint AcceptStop = 0x1, AcceptShutdown = 0x4, AcceptSessionChange = 0x80;
    const uint ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5, ControlSessionChange = 0xE;
    const uint ConsoleConnect = 1, SessionLogon = 5, SessionLogoff = 6;
    const uint NoSession = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceTableEntry
    {
        public IntPtr Name;
        public IntPtr Main;
    }

    static IntPtr statusHandle;
    static IntPtr stopEvent, checkEvent, sasEvent, restartEvent;
    static volatile bool sessionChanged;

    // ---------------------------------------------------------------- running as the service

    /// <summary>Hands this process to the service manager (shellbridge.exe --service); returns when the service stops.</summary>
    public static int Run()
    {
        var name = Marshal.StringToHGlobalUni(Name);
        try
        {
            var table = stackalloc ServiceTableEntry[2];
            table[0] = new ServiceTableEntry { Name = name, Main = (IntPtr)(delegate* unmanaged<uint, IntPtr, void>)&ServiceMain };
            table[1] = default;
            return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastPInvokeError(); // 1063: not started as a service
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    [UnmanagedCallersOnly]
    static void ServiceMain(uint argc, IntPtr argv)
    {
        fixed (char* n = Name)
        {
            statusHandle = RegisterServiceCtrlHandlerExW(n, &Handler, IntPtr.Zero);
        }
        if (statusHandle == IntPtr.Zero) return;
        Report(StateStartPending, 0);
        try
        {
            stopEvent = CreateEventW(IntPtr.Zero, 1, 0, null);
            checkEvent = CreateEventW(IntPtr.Zero, 0, 0, null);
            sasEvent = SystemEvent(SasEventName);
            restartEvent = SystemEvent(RestartEventName);
            Report(StateRunning, 0);
            Supervise();
        }
        catch (Exception)
        {
            // fall through to stopped; the failure actions start it again
        }
        Report(StateStopped, 0);
    }

    [UnmanagedCallersOnly]
    static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ControlStop or ControlShutdown:
                Report(StateStopPending, 0);
                SetEvent(stopEvent);
                return 0;
            case ControlSessionChange:
                if (eventType is ConsoleConnect or SessionLogon or SessionLogoff) sessionChanged = true;
                SetEvent(checkEvent);
                return 0;
            case ControlInterrogate:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    static void Report(uint state, uint exitCode)
    {
        var s = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == StateRunning ? AcceptStop | AcceptShutdown | AcceptSessionChange : 0,
            Win32ExitCode = exitCode,
            WaitHint = state is StateStartPending or StateStopPending ? 10_000u : 0,
        };
        SetServiceStatus(statusHandle, &s);
    }

    /// <summary>Keeps one helper running in the console session until the service stops.</summary>
    static void Supervise()
    {
        IntPtr helper = IntPtr.Zero;
        uint helperSession = NoSession;
        long startedAt = 0;
        var events = stackalloc IntPtr[4] { stopEvent, checkEvent, sasEvent, restartEvent };
        try
        {
            while (true)
            {
                var console = WTSGetActiveConsoleSessionId();
                var alive = helper != IntPtr.Zero && WaitForSingleObject(helper, 0) == 0x102; // WAIT_TIMEOUT: still running
                var restart = sessionChanged;
                sessionChanged = false;
                if (!alive || restart || helperSession != console)
                {
                    Stop(ref helper);
                    if (console != NoSession)
                    {
                        // One that keeps failing at once is started again, but not in a tight loop.
                        if (Environment.TickCount64 - startedAt < 10_000 && !restart) WaitForSingleObject(stopEvent, 5000);
                        if (WaitForSingleObject(stopEvent, 0) == 0) break;
                        try
                        {
                            helper = StartHelper(console);
                            helperSession = console;
                            startedAt = Environment.TickCount64;
                        }
                        catch (Exception)
                        {
                            helperSession = NoSession;
                        }
                    }
                }
                var wait = WaitForMultipleObjects(4, events, 0, 2000);
                if (wait == 0) break; // stop
                if (wait == 2) SendSAS(0); // Ctrl+Alt+Del for the helper
                if (wait == 3)
                {
                    // The helper installed a new exe: exit as a failure, so the service manager starts the new one.
                    Stop(ref helper);
                    Environment.Exit(3);
                }
            }
        }
        finally
        {
            Stop(ref helper);
        }
    }

    static void Stop(ref IntPtr process)
    {
        if (process == IntPtr.Zero) return;
        TerminateProcess(process, 0);
        WaitForSingleObject(process, 5000);
        CloseHandle(process);
        process = IntPtr.Zero;
    }

    /// <summary>Starts this exe with --helper as SYSTEM in the given session, on its interactive desktop.</summary>
    static IntPtr StartHelper(uint session)
    {
        IntPtr own = IntPtr.Zero, token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0xF01FF /* TOKEN_ALL_ACCESS */, &own)) throw new Win32Exception();
            if (!DuplicateTokenEx(own, 0xF01FF, IntPtr.Zero, 1 /* SecurityIdentification */, 1 /* TokenPrimary */, &token)) throw new Win32Exception();
            if (!SetTokenInformation(token, 12 /* TokenSessionId */, &session, sizeof(uint))) throw new Win32Exception();
            var exe = AlwaysOn.InstalledExe;
            var show = TakeShowNext();
            return UserProcess.Create(token, exe, show ? ["--helper", "--show"] : ["--helper"], AlwaysOn.InstallDir, environment: IntPtr.Zero, redirect: false).Process;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (own != IntPtr.Zero) CloseHandle(own);
        }
    }

    /// <summary>Ticking the box asks for the first helper's window to open (not just its notification area icon).</summary>
    static bool TakeShowNext()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(AlwaysOn.KeyPath, true);
            if (key?.GetValue("ShowNext") is not int v || v == 0) return false;
            key.DeleteValue("ShowNext", false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static IntPtr SystemEvent(string name)
    {
        IntPtr sd;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(OnlySystem, 1, &sd, IntPtr.Zero)) throw new Win32Exception();
        try
        {
            var sa = new UserProcess.SecurityAttributes { Length = (uint)sizeof(UserProcess.SecurityAttributes), Descriptor = sd };
            var e = CreateEventW((IntPtr)(&sa), 0, 0, name);
            if (e == IntPtr.Zero) throw new Win32Exception();
            return e;
        }
        finally
        {
            LocalFree(sd);
        }
    }

    // ---------------------------------------------------------------- asked by the helper

    /// <summary>Asks the service to send Ctrl+Alt+Del. Only a SYSTEM process (the helper) can.</summary>
    public static bool SignalSas() => Signal(SasEventName);

    /// <summary>Asks the service to start again from the exe the updater just put in place.</summary>
    public static bool SignalRestart() => Signal(RestartEventName);

    static bool Signal(string name)
    {
        var e = OpenEventW(0x0002 /* EVENT_MODIFY_STATE */, 0, name);
        if (e == IntPtr.Zero) return false;
        try
        {
            return SetEvent(e);
        }
        finally
        {
            CloseHandle(e);
        }
    }

    // ---------------------------------------------------------------- install and remove

    public static bool IsInstalled()
    {
        var scm = OpenSCManagerW(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, Name, 0x0004 /* SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero) return false;
            CloseServiceHandle(svc);
            return true;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>Creates (or updates) the service for this exe, set to start with Windows and to restart after a failure, and starts it.</summary>
    public static void Install(string exe)
    {
        var scm = OpenSCManagerW(null, null, 0xF003F /* SC_MANAGER_ALL_ACCESS */);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot open the service manager");
        try
        {
            var binary = $"\"{exe}\" --service";
            var svc = CreateServiceW(scm, Name, DisplayName, 0xF01FF /* SERVICE_ALL_ACCESS */, ServiceWin32OwnProcess, 2 /* SERVICE_AUTO_START */,
                1 /* SERVICE_ERROR_NORMAL */, binary, null, IntPtr.Zero, null, null, null);
            if (svc == IntPtr.Zero)
            {
                if (Marshal.GetLastPInvokeError() != 1073) throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot create the service"); // ERROR_SERVICE_EXISTS
                svc = OpenServiceW(scm, Name, 0xF01FF);
                if (svc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot open the service");
                if (!ChangeServiceConfigW(svc, ServiceWin32OwnProcess, 2, 1, binary, null, IntPtr.Zero, null, null, null, DisplayName))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot change the service");
            }
            try
            {
                fixed (char* d = Description)
                {
                    var description = d;
                    ChangeServiceConfig2W(svc, 1 /* SERVICE_CONFIG_DESCRIPTION */, &description);
                }
                // Restart after any failure: 2, 5, then 10 s; the count resets after a day.
                var actions = stackalloc uint[6] { 1, 2000, 1, 5000, 1, 10_000 }; // SC_ACTION_RESTART, delay
                var failure = new FailureActions { ResetPeriod = 86_400, ActionCount = 3, Actions = (IntPtr)actions };
                if (!ChangeServiceConfig2W(svc, 2 /* SERVICE_CONFIG_FAILURE_ACTIONS */, &failure))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot set the service's recovery");
                var nonCrash = 1;
                ChangeServiceConfig2W(svc, 4 /* SERVICE_CONFIG_FAILURE_ACTIONS_FLAG */, &nonCrash);
                if (!StartServiceW(svc, 0, IntPtr.Zero) && Marshal.GetLastPInvokeError() != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot start the service");
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>Deletes the service and stops it. Called from the helper, it ends with the helper being stopped.</summary>
    public static void Uninstall()
    {
        var scm = OpenSCManagerW(null, null, 0x0001);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot open the service manager");
        try
        {
            var svc = OpenServiceW(scm, Name, 0x10000 | 0x0020 | 0x0004 /* DELETE | SERVICE_STOP | SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero)
            {
                if (Marshal.GetLastPInvokeError() == 1060) return; // ERROR_SERVICE_DOES_NOT_EXIST
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot open the service");
            }
            try
            {
                if (!DeleteService(svc) && Marshal.GetLastPInvokeError() != 1072) // ERROR_SERVICE_MARKED_FOR_DELETE
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "cannot delete the service");
                ServiceStatus status;
                ControlService(svc, ControlStop, &status);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMessage, Command;
        public uint ActionCount;
        public IntPtr Actions;
    }

    // ---------------------------------------------------------------- interop

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(ServiceTableEntry* table);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial IntPtr RegisterServiceCtrlHandlerExW(char* name, delegate* unmanaged<uint, uint, IntPtr, IntPtr, uint> handler, IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(IntPtr handle, ServiceStatus* status);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateServiceW(IntPtr scm, string name, string displayName, uint access, uint type, uint start, uint errorControl,
        string binary, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfigW(IntPtr svc, uint type, uint start, uint errorControl, string binary, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? account, string? password, string displayName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig2W(IntPtr svc, uint level, void* info);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceW(IntPtr svc, uint argc, IntPtr argv);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(IntPtr svc, uint control, ServiceStatus* status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteService(IntPtr svc);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, IntPtr* token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int impersonation, int type, IntPtr* newToken);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(IntPtr token, int infoClass, void* info, int length);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, IntPtr* descriptor, IntPtr size);

    [LibraryImport("kernel32.dll")]
    internal static partial IntPtr LocalFree(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateEventW(IntPtr attributes, int manualReset, int initialState, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenEventW(uint access, int inherit, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(IntPtr handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForMultipleObjects(uint count, IntPtr* handles, int waitAll, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("sas.dll")]
    private static partial void SendSAS(int asUser);
}
