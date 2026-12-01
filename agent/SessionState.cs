namespace Shellbridge;

/// <summary>
/// What the parts of one session share: whether it is ending (requests are no longer served, and what fails from
/// then on is not reported in the window), and when the helper last did something, for the idle end.
/// </summary>
sealed class SessionState
{
    volatile bool ended;
    long lastActivity = Environment.TickCount64;

    public bool Ended => ended;

    /// <summary>The session is ending: <see cref="Agent.Close"/>, or the helper's end.</summary>
    public void End() => ended = true;

    /// <summary>The helper did something (a request with the code, or a command or screen action finishing).</summary>
    public void Touch() => Volatile.Write(ref lastActivity, Environment.TickCount64);

    /// <summary>
    /// Ends the session after idleLimit without activity, counted from the start, so a window
    /// left open does not keep a working code forever. A running command or screen action counts as activity
    /// (<paramref name="busy"/>).
    /// </summary>
    public async Task WatchIdleAsync(TimeSpan idleLimit, Func<bool> busy, CancellationToken token)
    {
        try
        {
            while (!ended)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                if (busy()) Touch();
                if (Environment.TickCount64 - Volatile.Read(ref lastActivity) < idleLimit.TotalMilliseconds) continue;
                var limit = idleLimit.TotalMinutes >= 120 && idleLimit.TotalMinutes % 60 == 0
                    ? $"{idleLimit.TotalHours:0} hours" : idleLimit.TotalMinutes == 60 ? "an hour" : $"{idleLimit.TotalMinutes:0} minutes";
                _ = Task.Run(() => Session.End(
                    $"The session ended by itself after {limit} without activity. Remote access is off, and nothing is left running. Press Start session to begin a new one with a new code.",
                    $"Ended after {limit} without activity"));
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
