namespace Shellbridge;

/// <summary>
/// One session's agent: its code, its connection to the relay (kept open, reconnecting as needed) and the
/// requests it serves, each of which must carry the code (checked in <see cref="RequestDispatcher"/> alone).
/// </summary>
sealed class Agent
{
    readonly SessionState state = new();
    readonly Shells shells;
    readonly TimeSpan idleLimit;
    readonly SessionCode code;
    readonly RelayConnection relay;
    readonly ScreenRequests screen;
    readonly LiveViewRequests liveView;
    readonly FileRequests files;
    readonly RequestDispatcher requests;

    /// <param name="fixedCode">With Start with Windows on, the PC's fixed code (and no idle end); otherwise null, for a new one every session.</param>
    public Agent(Uri relayUri, string agentKey, Shells shells, SystemInfo info, TimeSpan idleLimit, string? fixedCode)
    {
        this.shells = shells;
        this.idleLimit = idleLimit;
        code = new SessionCode(fixedCode);
        relay = new RelayConnection(relayUri, agentKey, info, code, state);
        screen = new ScreenRequests(relay, state);
        files = new FileRequests(relay);
        liveView = new LiveViewRequests(relay, state, files);
        requests = new RequestDispatcher(relay, code, state, new ShellRequests(relay, shells, state), screen, liveView, files);
    }

    public async Task RunAsync(CancellationToken token)
    {
        if (!code.Fixed) _ = state.WatchIdleAsync(idleLimit, () => shells.List().Any(s => s.Busy) || screen.Busy, token);
        await relay.RunAsync(requests, token);
    }

    /// <summary>Stops serving requests and starts a polite close; the caller cancels the token.</summary>
    public void Close()
    {
        state.End();
        liveView.StopStream(null);
        files.AbortAll();
        relay.Close();
    }
}
