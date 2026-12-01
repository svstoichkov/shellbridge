namespace Shellbridge;

/// <summary>
/// One support session at a time. Start creates a new session code and PowerShell and
/// connects to the relay; End disconnects and kills PowerShell and everything it started.
/// The window stays open either way.
/// </summary>
static class Session
{
    static readonly object Gate = new();
    static Uri relay = null!;
    static string key = "";
    static SystemInfo info = null!;
    static TimeSpan idleLimit;
    static CancellationTokenSource? cts;
    static Agent? agent;
    static Shells? ps;

    public static bool IsActive
    {
        get
        {
            lock (Gate) return cts is not null;
        }
    }

    public static void Configure(Uri relayUri, string agentKey, SystemInfo systemInfo, TimeSpan idle)
    {
        relay = relayUri;
        key = agentKey;
        info = systemInfo;
        idleLimit = idle;
    }

    public static void Start()
    {
        lock (Gate)
        {
            if (cts is not null) return;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Ui.Starting();
            Ui.Activity("Session started", "");
            _ = Task.Run(() => RunAsync(token));
        }
    }

    static async Task RunAsync(CancellationToken token)
    {
        // The main shell starts up front, so a PC where PowerShell cannot run says so at once.
        var shells = new Shells();
        Shells.Shell main;
        try
        {
            main = await shells.GetOrCreateAsync(Shells.Main);
        }
        catch (Exception e)
        {
            shells.Dispose();
            if (token.IsCancellationRequested) return;
            End("PowerShell could not start, so the session did not begin: " + e.Message, "PowerShell could not start", UiState.Error, "Could not start");
            return;
        }

        Agent a;
        lock (Gate)
        {
            if (token.IsCancellationRequested)
            {
                shells.Dispose(); // ended while starting
                return;
            }
            ps = shells;
            agent = a = new Agent(relay, key, shells, info with { PowerShell = main.Host.Version }, idleLimit, AlwaysOn.Active ? AlwaysOn.Code : null);
        }
        await a.RunAsync(token);
    }

    public static void End(string message, string activity, UiState state = UiState.Ended, string status = "Session ended")
    {
        CancellationTokenSource? c;
        Agent? a;
        Shells? p;
        lock (Gate)
        {
            if (cts is null) return;
            (c, a, p) = (cts, agent, ps);
            (cts, agent, ps) = (null, null, null);
        }
        try
        {
            a?.Close();
            c.Cancel();
        }
        finally
        {
            // Whatever happened above, the session is over: PowerShell goes and the window says so.
            p?.Dispose(); // kills every PowerShell session and everything they started
            Ui.Activity(activity, "");
            Ui.Idle(state, status, message);
        }
    }
}
