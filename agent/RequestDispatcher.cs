using System.Text.Json;

namespace Shellbridge;

/// <summary>
/// The one place that checks the session code. Every request from the relay must carry it, and the request
/// handlers (<see cref="ShellRequests"/>, <see cref="ScreenRequests"/>, <see cref="LiveViewRequests"/>) are
/// reached only from here, behind that check. frame_ack is the live view's flow control, not a request, and is
/// handled before it.
/// </summary>
sealed class RequestDispatcher(RelayConnection relay, SessionCode code, SessionState state,
    ShellRequests shells, ScreenRequests screen, LiveViewRequests liveView, FileRequests files)
{
    /// <summary>
    /// Handles one message from the relay, other than welcome and error. <paramref name="m"/> is valid only until
    /// this returns: what runs on afterwards copies what it needs. False once the helper ended the session.
    /// </summary>
    public async Task<bool> HandleAsync(string? type, string? id, JsonElement m)
    {
        if (type == "frame_ack")
        {
            // Flow control for the live view, not a request: the relay has passed on the last frame.
            liveView.ReleaseAck();
            return true;
        }
        if (id is null || type is null) return true;

        // Every request must carry this session's code; the relay checks it too.
        if (!code.Matches(m))
        {
            Ui.Activity($"Refused a request ({type}) without this session's code", "refused");
            await relay.TrySend(w =>
            {
                w.WriteString("t", "denied");
                w.WriteString("id", id);
                w.WriteString("error", "refused by the PC: the request did not carry this session's code");
            });
            return true;
        }
        state.Touch();

        switch (type)
        {
            case "verify":
                Ui.Status(UiState.Ok, "Your helper is connected");
                Ui.Activity("Your helper connected with the session code", "");
                await relay.TrySend(w =>
                {
                    w.WriteString("t", "verified");
                    w.WriteString("id", id);
                });
                break;
            case "exec":
                shells.Exec(id, m);
                break;
            case "reset":
                shells.Reset(id, m);
                break;
            case "shells":
                await shells.ListAsync(id);
                break;
            case "close_shell":
                await shells.CloseAsync(id, m);
                break;
            case "screenshot":
                screen.Screenshot(id, m);
                break;
            case "input":
                screen.Input(id, m);
                break;
            case "stream_start":
                await liveView.StartAsync(id, m);
                break;
            case "control":
                liveView.QueueControl(m);
                break;
            case "stream_refresh":
                liveView.Refresh();
                break;
            case "stream_rate":
                liveView.SetRate(m);
                break;
            case "file_put" or "file_chunk" or "file_end" or "file_get" or "file_next" or "file_abort":
                await files.HandleAsync(type, id, m);
                break;
            case "stream_stop":
                await liveView.StopAsync(id);
                break;
            case "end":
                await relay.TrySend(w =>
                {
                    w.WriteString("t", "end_ack");
                    w.WriteString("id", id);
                });
                state.End(); // so the connection loop stops instead of reporting a lost connection
                _ = Task.Run(() => Session.End(
                    "Your helper ended the session. Remote access is off, and nothing is left running. Press Start session to begin a new one with a new code.",
                    "Your helper ended the session"));
                return false;
        }
        return true;
    }

    /// <summary>The connection closed: the live view stops (the relay starts it again after a reconnect if someone still watches).</summary>
    public void ConnectionClosed()
    {
        liveView.StopStream(null);
        files.AbortAll(); // the relay forgot them
    }
}
