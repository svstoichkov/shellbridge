using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Shellbridge;

/// <summary>
/// "Start with Windows": the person at the PC can make it always reachable. Ticking the box (in an elevated
/// agent, after they confirm) copies the exe to Program Files, stores a session code that stays the same (HKLM,
/// admin-only write), lets services send Ctrl+Alt+Del (the SoftwareSASGeneration policy) and installs the
/// Windows service (<see cref="ServiceHost"/>), which runs the agent as SYSTEM in the session on the screen from
/// boot. That agent (the helper) starts a session at once, with that code and without the idle end. Unticking
/// removes the service, the code, the policy change and the installed copy.
/// The installed copy lives in Program Files because the service runs it as SYSTEM: an exe in a folder the user
/// can write to (Downloads) could be swapped by any program for one that then gets those rights.
/// Before 1.17.0 a scheduled task started it elevated at sign-in; such a PC moves to the service by itself.
/// </summary>
static partial class AlwaysOn
{
    internal const string KeyPath = @"SOFTWARE\shellbridge";
    const string TaskName = "shellbridge";
    const string MutexName = @"Local\shellbridge-always-on";
    const string PolicyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    const string SasValue = "SoftwareSASGeneration";

    /// <summary>Posted to the running window to bring it up (allowed through to the helper's SYSTEM window).</summary>
    public static readonly uint ShowMessage = RegisterWindowMessageW("ShellbridgeShow");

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
            Code = code is { Length: 6 } && code.All(c => SessionCode.Alphabet.Contains(c)) ? code : null;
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
        try
        {
            instance.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Owned by another thread (Main took it on the UI thread): closing the handle frees it all the same.
        }
        instance.Dispose();
        instance = null;
    }

    /// <summary>
    /// Brings the running always-on agent's window to the front (it may belong to SYSTEM: the helper). Every
    /// shellbridge window gets the message, since another copy may be open too; only the always-on one reacts.
    /// </summary>
    public static void ShowRunning()
    {
        AllowSetForegroundWindow(-1); // ASFW_ANY: so it may come to the front
        for (var w = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "ShellbridgeWindow", null); w != IntPtr.Zero; w = FindWindowExW(IntPtr.Zero, w, "ShellbridgeWindow", null))
            PostMessageW(w, ShowMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Starts the installed copy as the always-on agent, shown, with its window in front.</summary>
    public static void StartInstalled()
    {
        var psi = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = InstallDir };
        psi.ArgumentList.Add("--autostart");
        psi.ArgumentList.Add("--show");
        Process.Start(psi)?.Dispose();
    }

    /// <summary>
    /// Turns Start with Windows on: install, fixed code, Ctrl+Alt+Del policy, the service (which starts the helper,
    /// its window open). Elevated only; throws on failure. This process then hands over and exits.
    /// </summary>
    public static void TurnOn()
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException("Run shellbridge as administrator to change this.");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where this exe is");
        Directory.CreateDirectory(InstallDir);
        if (!RunningInstalled) Install(exe);
        else if (!File.Exists(InstalledExe)) Install(movedSelf ?? exe);
        RemoveTask();
        var code = SessionCode.New();
        using (var key = Registry.LocalMachine.CreateSubKey(KeyPath, true))
        {
            key.SetValue("Code", code);
            key.SetValue("ShowNext", 1, RegistryValueKind.DWord);
        }
        Code = code;
        AllowServiceSas();
        StopOtherCopies();
        ServiceHost.Install(InstalledExe);
    }

    /// <summary>
    /// A PC that had Start with Windows before 1.17.0 (the scheduled task) moves to the service, keeping its code.
    /// Run by the installed copy started by that task (elevated), typically right after it updated itself.
    /// </summary>
    public static void MoveToService()
    {
        if (!Environment.IsPrivilegedProcess || Code is null) throw new InvalidOperationException("not elevated, or Start with Windows is off");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where this exe is");
        Directory.CreateDirectory(InstallDir);
        if (!RunningInstalled) Install(exe);
        AllowServiceSas();
        StopOtherCopies();
        ServiceHost.Install(InstalledExe);
        RemoveTask();
    }

    /// <summary>
    /// Stops installed copies other than this one (the old task's always-on agent, possibly renamed by an update):
    /// the helper must hold the session's always-on lock.
    /// </summary>
    static void StopOtherCopies()
    {
        foreach (var p in Process.GetProcessesByName("shellbridge"))
        {
            using (p)
            {
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    var path = p.MainModule?.FileName;
                    if (path is not null && string.Equals(Path.GetDirectoryName(path), InstallDir, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(true);
                        p.WaitForExit(5000);
                    }
                }
                catch (Exception)
                {
                    // gone, or not ours to stop
                }
            }
        }
    }

    /// <summary>
    /// Turns Start with Windows off: the fixed code, the policy change, the installed copy and the service. Run by
    /// the helper (or an elevated agent); in the helper, removing the service stops it, and with it this process.
    /// </summary>
    public static void TurnOff()
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException("Run shellbridge as administrator to change this.");
        try
        {
            RemoveTask();
            RestoreSas();
            Registry.LocalMachine.DeleteSubKeyTree(KeyPath, false);
            Code = null;
            ReleaseInstance();
            RemoveInstall();
        }
        finally
        {
            ServiceHost.Uninstall(); // whatever failed above: the service goes (last, since it stops the helper)
        }
    }

    /// <summary>The scheduled task of Start with Windows before 1.17.0, if there is one.</summary>
    static void RemoveTask()
    {
        try
        {
            Schtasks("/Delete", "/TN", TaskName, "/F");
        }
        catch (InvalidOperationException) when (!TaskExists())
        {
            // none
        }
    }

    /// <summary>
    /// Lets services send Ctrl+Alt+Del (SoftwareSASGeneration: 1 services, 2 Ease of Access apps, 3 both), keeping
    /// whatever it allowed before, which is remembered (absent: -1) so that unticking puts it back.
    /// </summary>
    static void AllowServiceSas()
    {
        using var policy = Registry.LocalMachine.CreateSubKey(PolicyPath, true);
        var before = policy.GetValue(SasValue) is int v ? v : -1;
        using (var key = Registry.LocalMachine.CreateSubKey(KeyPath, true))
        {
            if (key.GetValue("SasBefore") is null) key.SetValue("SasBefore", before, RegistryValueKind.DWord);
        }
        policy.SetValue(SasValue, (before < 0 ? 0 : before) | 1, RegistryValueKind.DWord);
    }

    static void RestoreSas()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            if (key?.GetValue("SasBefore") is not int before) return;
            using var policy = Registry.LocalMachine.CreateSubKey(PolicyPath, true);
            if (before < 0) policy.DeleteValue(SasValue, false);
            else policy.SetValue(SasValue, before, RegistryValueKind.DWord);
        }
        catch (Exception)
        {
            // left as it is
        }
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) // the installed copy is running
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
    private static partial IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string? replacement, uint flags);
}
