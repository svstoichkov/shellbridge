using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Shellbridge;

/// <summary>
/// "Start with Windows": the person at the PC can make it always reachable. Ticking the box (in an elevated
/// agent, after they confirm) copies the exe to Program Files, registers a scheduled task that starts it
/// elevated at their sign-in, and stores a session code that stays the same (HKLM, admin-only write). An
/// agent started that way starts a session at once, with that code and without the idle end. Unticking
/// removes the task, the code and the installed copy.
/// The installed copy lives in Program Files because the task runs it elevated: an exe in a folder the user
/// can write to (Downloads) could be swapped by any program for one that then gets administrator rights.
/// </summary>
static partial class AlwaysOn
{
    const string KeyPath = @"SOFTWARE\shellbridge";
    const string TaskName = "shellbridge";
    const string MutexName = @"Local\shellbridge-always-on";

    static Mutex? instance;
    static string? movedSelf; // where TurnOff renamed this exe while it ran as the installed copy

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "shellbridge");

    public static string InstalledExe => Path.Combine(InstallDir, "shellbridge.exe");

    /// <summary>The PC's fixed session code while Start with Windows is on; null when it is off.</summary>
    public static string? Code { get; private set; }

    /// <summary>Whether this agent uses the fixed code: Start with Windows is on and the agent is elevated.</summary>
    public static bool Active => Code is not null && Environment.IsPrivilegedProcess;

    public static bool RunningInstalled =>
        Environment.ProcessPath is { } p && string.Equals(Path.GetFullPath(p), InstalledExe, StringComparison.OrdinalIgnoreCase);

    public static void Load()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            var code = key?.GetValue("Code") as string;
            Code = code is { Length: 6 } && code.All(c => Agent.CodeAlphabet.Contains(c)) ? code : null;
        }
        catch (Exception)
        {
            Code = null;
        }
    }

    /// <summary>
    /// Becomes the one always-on agent of this Windows session. A new version started by the updater waits
    /// for the one it replaces to exit; anything else gives up at once.
    /// </summary>
    public static bool TakeInstance(bool waitForPrevious)
    {
        var m = new Mutex(false, MutexName);
        bool owned;
        try
        {
            owned = m.WaitOne(waitForPrevious ? 15_000 : 0);
        }
        catch (AbandonedMutexException)
        {
            owned = true; // the previous one exited without releasing it
        }
        if (!owned)
        {
            m.Dispose();
            return false;
        }
        instance = m;
        return true;
    }

    public static void ReleaseInstance()
    {
        if (instance is null) return;
        instance.ReleaseMutex();
        instance.Dispose();
        instance = null;
    }

    /// <summary>Brings the running always-on agent's window to the front.</summary>
    public static void ShowRunning()
    {
        var other = FindWindowW("ShellbridgeWindow", null);
        if (other == IntPtr.Zero) return;
        ShowWindow(other, 9); // SW_RESTORE
        SetForegroundWindow(other);
    }

    /// <summary>Starts the installed copy as the always-on agent, shown, with its window in front.</summary>
    public static void StartInstalled()
    {
        var psi = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = InstallDir };
        psi.ArgumentList.Add("--autostart");
        psi.ArgumentList.Add("--show");
        Process.Start(psi)?.Dispose();
    }

    /// <summary>Turns Start with Windows on: install, scheduled task, fixed code. Elevated only; throws on failure.</summary>
    public static void TurnOn()
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException("Run shellbridge as administrator to change this.");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where this exe is");
        Directory.CreateDirectory(InstallDir);
        if (!RunningInstalled) Install(exe);
        else if (!File.Exists(InstalledExe)) Install(movedSelf ?? exe); // unticked and ticked again in the installed copy

        var user = WindowsIdentity.GetCurrent();
        var xml = TaskXml(user.User?.Value ?? throw new InvalidOperationException("cannot tell who is signed in"), InstalledExe);
        // Written where only administrators can write, so nothing can swap the definition before schtasks reads it.
        var file = Path.Combine(InstallDir, "task.xml");
        File.WriteAllText(file, xml, Encoding.Unicode);
        try
        {
            Schtasks("/Create", "/TN", TaskName, "/XML", file, "/F");
        }
        finally
        {
            File.Delete(file);
        }

        var code = Agent.NewCode();
        using (var key = Registry.LocalMachine.CreateSubKey(KeyPath, true))
        {
            key.SetValue("Code", code);
        }
        Code = code;
    }

    /// <summary>Turns Start with Windows off: removes the task, the fixed code and the installed copy.</summary>
    public static void TurnOff()
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException("Run shellbridge as administrator to change this.");
        try
        {
            Schtasks("/Delete", "/TN", TaskName, "/F");
        }
        catch (InvalidOperationException) when (!TaskExists())
        {
            // already gone
        }
        Registry.LocalMachine.DeleteSubKeyTree(KeyPath, false);
        Code = null;
        ReleaseInstance();
        RemoveInstall();
    }

    /// <summary>Copies this exe into Program Files; an installed copy that is running is renamed out of the way.</summary>
    static void Install(string exe)
    {
        var fresh = InstalledExe + ".new";
        File.Copy(exe, fresh, true);
        try
        {
            File.Move(fresh, InstalledExe, true);
        }
        catch (IOException)
        {
            var old = $"{InstalledExe}.old-{Environment.ProcessId}";
            File.Move(InstalledExe, old);
            File.Move(fresh, InstalledExe);
        }
    }

    /// <summary>
    /// Deletes the installed copy, or marks it for deletion at the next restart while it runs. The running exe is
    /// renamed first, so ticking the box again before a restart installs a copy that the restart leaves alone.
    /// </summary>
    static void RemoveInstall()
    {
        if (!Directory.Exists(InstallDir)) return;
        if (RunningInstalled && File.Exists(InstalledExe))
        {
            movedSelf = $"{InstalledExe}.old-{Environment.ProcessId}";
            File.Move(InstalledExe, movedSelf, true);
        }
        foreach (var file in Directory.GetFiles(InstallDir))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception)
            {
                MoveFileExW(file, null, 0x4); // MOVEFILE_DELAY_UNTIL_REBOOT
            }
        }
        try
        {
            Directory.Delete(InstallDir);
        }
        catch (Exception)
        {
            MoveFileExW(InstallDir, null, 0x4);
        }
    }

    /// <summary>
    /// The task: at this user's sign-in, run the installed exe elevated in their session, with no time limit,
    /// on battery too, at normal priority (tasks default to below normal).
    /// </summary>
    static string TaskXml(string sid, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>shellbridge: keeps this PC reachable for remote support with its fixed session code. Turn it off with Start with Windows in the shellbridge window.</Description>
          </RegistrationInfo>
          <Triggers>
            <LogonTrigger>
              <Enabled>true</Enabled>
              <UserId>{SecurityElement.Escape(sid)}</UserId>
            </LogonTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>{SecurityElement.Escape(sid)}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <StartWhenAvailable>false</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
            <IdleSettings>
              <StopOnIdleEnd>false</StopOnIdleEnd>
              <RestartOnIdle>false</RestartOnIdle>
            </IdleSettings>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <Hidden>false</Hidden>
            <RunOnlyIfIdle>false</RunOnlyIfIdle>
            <WakeToRun>false</WakeToRun>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>4</Priority>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>"{SecurityElement.Escape(exe)}"</Command>
              <Arguments>--autostart</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    static bool TaskExists()
    {
        try
        {
            Schtasks("/Query", "/TN", TaskName);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    static void Schtasks(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("schtasks.exe did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(30_000))
        {
            p.Kill();
            throw new InvalidOperationException("schtasks.exe did not finish");
        }
        if (p.ExitCode != 0) throw new InvalidOperationException($"schtasks {args[0]} failed: {(error.Trim().Length > 0 ? error.Trim() : output.Result.Trim())}");
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindWindowW(string className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hwnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string? replacement, uint flags);
}
