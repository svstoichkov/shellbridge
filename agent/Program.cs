using System.Reflection;
using System.Runtime.InteropServices;

// The exe usually runs elevated from the Downloads folder: our P/Invokes load system DLLs
// from System32 only, never from the exe's folder (see Native.LoadDllsFromSystem32Only).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Shellbridge;

static class Program
{
    public const string Version = "1.23.1";

    static int Main(string[] args)
    {
        Native.LoadDllsFromSystem32Only(); // first, before anything loads a DLL by name
        if (args is ["--service", ..]) return ServiceHost.Run(); // Start with Windows: the service, in session 0
        if (args is ["--read-clipboard"]) return Clipboard.PrintForHelper(); // started by the service's helper, as the signed-in person
        Native.KeepAwake(); // on the main (UI) thread, which lives as long as the agent

        // The relay address and agent key are built in (agent/build.ps1); --relay and --key override them.
        var relay = BuildSetting("Shellbridge.Relay");
        var key = BuildSetting("Shellbridge.AgentKey");
        var startNow = false;
        var autostart = false;
        var show = false;
        var idleMinutes = 60;
        var updateMinutes = 15;
        var idleStart = false;
        string? updatedFrom = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--relay" && i + 1 < args.Length) relay = args[++i];
            else if (args[i] == "--key" && i + 1 < args.Length) key = args[++i];
            else if (args[i] == "--start") startNow = true;
            else if (args[i] == "--autostart") autostart = true; // started with Windows by the scheduled task (before 1.17.0)
            else if (args[i] == "--helper") UserSession.Helper = true; // started by the service, as SYSTEM, in the session on the screen
            else if (args[i] == "--show") show = true; // with --autostart: open the window instead of the notification area
            else if (args[i] == "--tray") trayFlag = true; // for testing: the always-on window behaviour without Start with Windows
            else if (args[i] == "--idle-minutes" && i + 1 < args.Length && int.TryParse(args[++i], out var m)) idleMinutes = Math.Clamp(m, 1, 1440);
            else if (args[i] == "--updated" && i + 1 < args.Length) updatedFrom = args[++i]; // set by the version this one replaced
            else if (args[i] == "--idle") idleStart = true; // set by the updater: no session was on, so start none
            else if (args[i] == "--update-minutes" && i + 1 < args.Length && int.TryParse(args[++i], out var u)) updateMinutes = Math.Clamp(u, 1, 1440);
        }

        var info = SystemInfo.Read();

        // Start with Windows: the service's helper is the always-on agent of the session on the screen, the copy
        // installed in Program Files, which starts its session with the PC's fixed code at once.
        AlwaysOn.Load();
        if (AlwaysOn.Active && !UserSession.Helper)
        {
            if (ServiceHost.IsInstalled())
            {
                // Run by the person while the service's helper is up (or the old task's leftover): show that one.
                if (!autostart) AlwaysOn.ShowRunning();
                return 0;
            }
            if (autostart || AlwaysOn.RunningInstalled)
            {
                // Start with Windows from before 1.17.0 (a scheduled task) becomes the service.
                try
                {
                    AlwaysOn.MoveToService();
                    return 0;
                }
                catch (Exception)
                {
                    // carries on as before; tried again at the next start
                }
            }
        }
        if (UserSession.Helper && !AlwaysOn.Active)
        {
            // A service without its fixed code (half removed): finish removing it rather than run as SYSTEM.
            try
            {
                ServiceHost.Uninstall();
            }
            catch (Exception)
            {
            }
            return 0;
        }
        if (AlwaysOn.Active)
        {
            if (!AlwaysOn.TakeInstance(waitForPrevious: updatedFrom is not null || UserSession.Helper))
            {
                AlwaysOn.ShowRunning();
                return 0;
            }
            if (!AlwaysOn.RunningInstalled && File.Exists(AlwaysOn.InstalledExe))
            {
                AlwaysOn.ReleaseInstance();
                try
                {
                    AlwaysOn.StartInstalled();
                    return 0;
                }
                catch (Exception)
                {
                    AlwaysOn.TakeInstance(false); // carry on as this copy
                }
            }
            startNow = !idleStart; // an update while its session was ended on purpose does not start one
        }
        else if (autostart)
        {
            return 0; // the task outlived Start with Windows
        }

        // The always-on copy lives in the notification area: closing hides it, and at sign-in it starts there.
        var tray = AlwaysOn.Active || trayFlag;
        MainWindow.Create(info, trayMode: tray, startHidden: (autostart || trayFlag || UserSession.Helper) && !show);
        MainWindow.AlwaysOnRequested = SetAlwaysOn;
        if (!Uri.TryCreate(relay, UriKind.Absolute, out var relayUri) || relayUri.Scheme is not ("wss" or "ws") || string.IsNullOrWhiteSpace(key))
        {
            Ui.Fail("Not configured", "No relay is configured. Build with agent/build.ps1 -Relay wss://… -AgentKey …, or run with --relay wss://… --key ….");
            Ui.DisableStart();
        }
        else
        {
            Session.Configure(relayUri, key, info, TimeSpan.FromMinutes(idleMinutes));
            MainWindow.StartRequested = Session.Start;
            MainWindow.EndRequested = () => Session.End(
                "You ended the session. Remote access is off, and nothing is left running. Press Start session to begin a new one with a new code.",
                "You ended the session");
            // A newer version, if the relay offers one, is installed before anything else (see Updater).
            Updater.Configure(relayUri, BuildSetting("Shellbridge.UpdateKey"), args);
            Updater.Started(updatedFrom);
            _ = Task.Run(async () =>
            {
                await Updater.CheckAtStartAsync(startNow);
                if (startNow) Session.Start();
            });
            _ = Updater.WatchWhileIdleAsync(TimeSpan.FromMinutes(updateMinutes));
        }

        var code = MainWindow.Run();
        // Closing the window ends access: exiting closes the job that holds PowerShell.
        Environment.Exit(code);
        return code;
    }

    /// <summary>The Start with Windows box was ticked (after the person confirmed) or unticked. Off the UI thread.</summary>
    static void SetAlwaysOn(bool on)
    {
        try
        {
            if (on)
            {
                AlwaysOn.TurnOn();
                Ui.Activity("Start with Windows is on: this PC is now always reachable with a fixed code", "done");
                // The service's helper takes over: it is the one Windows starts, and the one that updates.
                Session.End("Starting the shellbridge service…", "Handing over to the service", UiState.Busy, "Starting…");
                Thread.Sleep(500); // lets the window show the last row
                Environment.Exit(0);
            }
            else
            {
                var wasOn = Session.IsActive;
                Ui.Activity("Turning Start with Windows off: the fixed code stops working and shellbridge closes", "");
                if (wasOn) Session.End("Start with Windows is off: this PC is no longer always reachable.", "The always-on session ended");
                AlwaysOn.TurnOff(); // the helper: removing the service stops this process
                Ui.TrayMode(trayFlag);
            }
        }
        catch (Exception e)
        {
            Ui.Activity("Could not change Start with Windows: " + e.Message, "failed");
        }
        finally
        {
            Ui.AlwaysOn(AlwaysOn.Code is not null);
        }
    }

    static bool trayFlag;

    static string BuildSetting(string name) =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == name)?.Value ?? "";
}
