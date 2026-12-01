using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using static Shellbridge.Errors;

namespace Shellbridge;

/// <summary>
/// One session's WebSocket to the relay: connects with the agent key, says hello, keeps the connection open
/// (reconnecting as needed, with the same routing id, secret and code) and sends replies and live view frames, one
/// message at a time. The relay's welcome and errors are handled here; every other message goes to the
/// <see cref="RequestDispatcher"/>.
/// </summary>
sealed class RelayConnection(Uri relay, string agentKey, SystemInfo info, SessionCode code, SessionState state)
{
    static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly SemaphoreSlim sendLock = new(1, 1);
    // The routing id is random and never shown; the code is what the person reads out.
    string sid = SessionCode.Random(16);
    ClientWebSocket? ws;
    bool everConnected;
    string? lastProblem;

    public async Task RunAsync(RequestDispatcher requests, CancellationToken token)
    {
        var delay = 1;
        while (!state.Ended && !token.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Shellbridge-Key", agentKey);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws = socket;
            var welcomed = false;
            Ui.Status(UiState.Busy, everConnected ? "Reconnecting…" : "Connecting…");
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.ConnectAsync(relay, cts.Token);
                }
                await SendHello();
                welcomed = await ReceiveLoop(socket, requests, token);
                requests.ConnectionClosed();
            }
            catch (Exception) when (state.Ended || token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                var problem = Describe(e);
                Ui.Status(UiState.Warn, "Can't reach the server, retrying…");
                if (problem != lastProblem) Ui.Activity("Can't reach the server: " + problem, "retrying");
                lastProblem = problem;
            }
            if (state.Ended || token.IsCancellationRequested) return;
            if (welcomed)
            {
                delay = 1;
                Ui.Status(UiState.Warn, "Connection lost, reconnecting…");
                Ui.Activity("Connection lost", "reconnecting");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = Math.Min(delay * 2, 30);
        }
    }

    /// <summary>Starts a polite close of the socket; the session is already ending, and the caller cancels the token.</summary>
    public void Close()
    {
        var socket = ws;
        try
        {
            if (socket?.State == WebSocketState.Open)
                _ = socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None)
                    .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException or WebSocketException)
        {
            // The connection loop disposed the socket meanwhile (it stops at once after the helper's end).
        }
    }

    Task SendHello() => Send(w =>
    {
        w.WriteString("t", "hello");
        w.WriteString("sid", sid);
        w.WriteString("secret", secret);
        w.WriteString("codeHash", code.Hash(sid));
        w.WriteString("host", info.Host);
        w.WriteString("user", info.User);
        w.WriteString("os", info.Os);
        w.WriteString("pc", info.Pc);
        w.WriteBoolean("elevated", info.Elevated);
        w.WriteBoolean("service", UserSession.Helper); // Start with Windows: secure screens and Ctrl+Alt+Del
        w.WriteString("ps", info.PowerShell);
        w.WriteString("agent", Program.Version); // the relay accepts only its own version
    });

    /// <summary>Reads messages until the socket closes; returns whether the relay welcomed us.</summary>
    async Task<bool> ReceiveLoop(ClientWebSocket socket, RequestDispatcher requests, CancellationToken token)
    {
        var welcomed = false;
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !state.Ended)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (r.MessageType == WebSocketMessageType.Close) return welcomed;
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            if (r.MessageType != WebSocketMessageType.Text || state.Ended) continue;

            using var doc = JsonDocument.Parse(message.ToArray());
            var m = doc.RootElement;
            var type = m.TryGetProperty("t", out var t) ? t.GetString() : null;
            var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

            if (type == "welcome")
            {
                welcomed = true;
                lastProblem = null;
                if (!everConnected)
                {
                    Ui.Session(code.Display, code.Fixed);
                    Ui.Activity("Connected, waiting for your helper", "");
                }
                else
                {
                    Ui.Status(UiState.Ok, "Connected");
                    Ui.Activity("Reconnected", "");
                }
                everConnected = true;
                continue;
            }
            if (type == "error")
            {
                var errorCode = m.TryGetProperty("code", out var c) ? c.GetString() : null;
                var errorText = m.TryGetProperty("message", out var msg) ? msg.GetString() : errorCode;
                if (errorCode == "sid_taken")
                {
                    sid = SessionCode.Random(16);
                }
                else if (errorCode == "outdated")
                {
                    // Retrying cannot help: the server accepts only its own version. Update, or ask for the current exe.
                    _ = Task.Run(() => Updater.OnOutdatedAsync(errorText ?? ""));
                    return welcomed;
                }
                else
                {
                    Ui.Fail("Refused by the server", "The server refused the connection: " + errorText);
                }
                continue;
            }
            // Everything else is for the session: the live view's flow control, and requests behind the code check.
            if (!await requests.HandleAsync(type, id, m)) return welcomed; // the helper ended the session
        }
        return welcomed;
    }

    public async Task SendBinary(byte[] data)
    {
        var socket = ws;
        if (socket is null || socket.State != WebSocketState.Open) throw new InvalidOperationException("not connected");
        await sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        finally
        {
            sendLock.Release();
        }
    }

    /// <summary>Sends a JSON message; a failure is only reported in the window (unless the session is ending).</summary>
    public async Task TrySend(Action<Utf8JsonWriter> write)
    {
        try
        {
            await Send(write);
        }
        catch (Exception e)
        {
            if (!state.Ended) Ui.Activity("Could not send a reply: " + Describe(e), "lost");
        }
    }

    async Task Send(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        var socket = ws;
        if (socket is null || socket.State != WebSocketState.Open) throw new InvalidOperationException("not connected");
        await sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            sendLock.Release();
        }
    }
}
