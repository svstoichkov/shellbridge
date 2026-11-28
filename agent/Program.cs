using System.Buffers;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace Shellbridge;

static class Program
{
    public const string Version = "1.1.0";

    static int Main(string[] args)
    {
        Native.KeepAwake(); // on the main (UI) thread, which lives as long as the agent

        // The relay address and agent key are built in (agent/build.ps1); --relay and --key override them.
        var relay = BuildSetting("Shellbridge.Relay");
        var key = BuildSetting("Shellbridge.AgentKey");
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--relay" && i + 1 < args.Length) relay = args[++i];
            else if (args[i] == "--key" && i + 1 < args.Length) key = args[++i];
        }

        var info = SystemInfo.Read();
        MainWindow.Create(info);
        if (!Uri.TryCreate(relay, UriKind.Absolute, out var relayUri) || relayUri.Scheme is not ("wss" or "ws") || string.IsNullOrWhiteSpace(key))
            Ui.Fail("Not configured", "No relay is configured. Build with agent/build.ps1 -Relay wss://… -AgentKey …, or run with --relay wss://… --key ….");
        else
            _ = Task.Run(() => RunAsync(relayUri, key, info));

        var code = MainWindow.Run();
        // Closing the window ends access: exiting closes the job that holds PowerShell.
        Environment.Exit(code);
        return code;
    }

    static async Task RunAsync(Uri relay, string key, SystemInfo info)
    {
        Ui.Status(UiState.Busy, "Starting…");
        var ps = new PowerShellHost();
        try
        {
            await ps.StartAsync();
        }
        catch (Exception e)
        {
            Ui.Fail("PowerShell could not start", e.Message);
            return;
        }
        await new Agent(relay, key, ps, info with { PowerShell = ps.Version }).RunAsync();
    }

    static string BuildSetting(string name) =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == name)?.Value ?? "";
}

sealed record SystemInfo(string Host, string User, string Os, bool Elevated, string PowerShell)
{
    public static SystemInfo Read() => new(
        Environment.MachineName,
        $"{Environment.UserDomainName}\\{Environment.UserName}",
        OsName(),
        Environment.IsPrivilegedProcess,
        "");

    static string OsName()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var name = k?.GetValue("ProductName") as string ?? "Windows";
            var build = k?.GetValue("CurrentBuildNumber") as string ?? "";
            var display = k?.GetValue("DisplayVersion") as string;
            var ubr = k?.GetValue("UBR") is int u ? $".{u}" : "";
            // ProductName still says Windows 10 on Windows 11.
            if (int.TryParse(build, out var b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
            return $"{name}{(display is null ? "" : " " + display)} (build {build}{ubr})";
        }
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }
}

/// <summary>Keeps one WebSocket to the relay open (reconnecting as needed) and serves its requests.</summary>
sealed class Agent(Uri relay, string agentKey, PowerShellHost ps, SystemInfo info)
{
    const string SidAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly SemaphoreSlim screenLock = new(1, 1);
    string sid = NewSid();
    ClientWebSocket? ws;
    bool everConnected;
    string? lastProblem;
    volatile bool ended;

    static string NewSid() =>
        string.Concat(Enumerable.Range(0, 6).Select(_ => SidAlphabet[RandomNumberGenerator.GetInt32(SidAlphabet.Length)]));

    static string Display(string s) => s.Length == 6 ? $"{s[..3]}-{s[3..]}" : s;

    public async Task RunAsync()
    {
        var delay = 1;
        while (!ended)
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("X-Shellbridge-Key", agentKey);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws = socket;
            var welcomed = false;
            Ui.Status(UiState.Busy, everConnected ? "Reconnecting…" : "Connecting…");
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    await socket.ConnectAsync(relay, cts.Token);
                await SendHello();
                welcomed = await ReceiveLoop(socket);
            }
            catch (Exception e) when (!ended)
            {
                var problem = Describe(e);
                Ui.Status(UiState.Warn, "Can't reach the server, retrying…");
                if (problem != lastProblem) Ui.Activity("Can't reach the server: " + problem, "retrying");
                lastProblem = problem;
            }
            if (ended) break;
            if (welcomed)
            {
                delay = 1;
                Ui.Status(UiState.Warn, "Connection lost, reconnecting…");
                Ui.Activity("Connection lost", "reconnecting");
            }
            await Task.Delay(TimeSpan.FromSeconds(delay));
            delay = Math.Min(delay * 2, 30);
        }
    }

    Task SendHello() => Send(w =>
    {
        w.WriteString("t", "hello");
        w.WriteNumber("v", 1);
        w.WriteString("sid", sid);
        w.WriteString("secret", secret);
        w.WriteString("host", info.Host);
        w.WriteString("user", info.User);
        w.WriteString("os", info.Os);
        w.WriteBoolean("elevated", info.Elevated);
        w.WriteString("ps", info.PowerShell);
        w.WriteString("agent", Program.Version);
        w.WriteStartArray("caps");
        w.WriteStringValue("exec");
        w.WriteStringValue("screen");
        w.WriteStringValue("input");
        w.WriteEndArray();
    });

    /// <summary>Reads messages until the socket closes; returns whether the relay welcomed us.</summary>
    async Task<bool> ReceiveLoop(ClientWebSocket socket)
    {
        var welcomed = false;
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) return welcomed;
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            if (r.MessageType != WebSocketMessageType.Text) continue;

            using var doc = JsonDocument.Parse(message.ToArray());
            var m = doc.RootElement;
            var type = m.TryGetProperty("t", out var t) ? t.GetString() : null;
            var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            switch (type)
            {
                case "welcome":
                    welcomed = true;
                    lastProblem = null;
                    sid = m.GetProperty("sid").GetString() ?? sid;
                    Ui.Session(Display(sid));
                    Ui.Activity(everConnected ? "Reconnected" : "Connected to the server", "");
                    everConnected = true;
                    break;
                case "error":
                    var code = m.TryGetProperty("code", out var c) ? c.GetString() : null;
                    if (code == "sid_taken") sid = NewSid();
                    else Ui.Fail("Refused by the server", "The server refused the connection: " + (m.TryGetProperty("message", out var msg) ? msg.GetString() : code));
                    break;
                case "exec" when id is not null:
                    var cmd = m.GetProperty("cmd").GetString() ?? "";
                    var timeout = Int(m, "timeout") ?? 120;
                    _ = Task.Run(() => Exec(id, cmd, timeout));
                    break;
                case "reset" when id is not null:
                    _ = Task.Run(() => Reset(id));
                    break;
                case "screenshot" when id is not null:
                    var req = new CaptureRequest(Int(m, "monitor"), Int(m, "x"), Int(m, "y"), Int(m, "width"), Int(m, "height"), Int(m, "maxWidth") ?? 1280);
                    _ = Task.Run(() => Screenshot(id, req));
                    break;
                case "input" when id is not null:
                    var action = m.Clone();
                    _ = Task.Run(() => Input(id, action));
                    break;
                case "end":
                    await End(id, socket);
                    return welcomed;
            }
        }
        return welcomed;
    }

    async Task Exec(string id, string cmd, int timeout)
    {
        var row = Ui.Activity("> " + cmd, "running…");
        var r = await ps.ExecAsync(cmd, timeout);
        var secs = $"{r.DurationMs / 1000.0:0.0} s";
        Ui.Result(row, r.TimedOut ? $"time limit, {secs}" : r.Note is not null ? $"restarted, {secs}" : r.HadErrors ? $"errors, {secs}" : $"done, {secs}");
        await TrySend(w =>
        {
            w.WriteString("t", "result");
            w.WriteString("id", id);
            w.WriteString("output", r.Output);
            w.WriteBoolean("hadErrors", r.HadErrors);
            if (r.ExitCode is int x) w.WriteNumber("exitCode", x);
            else w.WriteNull("exitCode");
            w.WriteNumber("durationMs", r.DurationMs);
            w.WriteBoolean("timedOut", r.TimedOut);
            w.WriteBoolean("truncated", r.Truncated);
            if (r.Note is not null) w.WriteString("note", r.Note);
        });
    }

    async Task Reset(string id)
    {
        await ps.ResetAsync();
        Ui.Activity("Restarted PowerShell", "done");
        await TrySend(w =>
        {
            w.WriteString("t", "reset_done");
            w.WriteString("id", id);
            w.WriteString("note", $"PowerShell restarted (version {ps.Version}).");
        });
    }

    async Task Screenshot(string id, CaptureRequest req)
    {
        await screenLock.WaitAsync();
        try
        {
            var shot = ScreenCapture.Capture(req);
            Ui.Activity("Viewed the screen", $"{shot.ImageWidth}×{shot.ImageHeight}");
            await TrySend(w =>
            {
                w.WriteString("t", "shot");
                w.WriteString("id", id);
                w.WriteBoolean("ok", true);
                w.WriteBase64String("png", shot.Png);
                w.WriteNumber("x", shot.X);
                w.WriteNumber("y", shot.Y);
                w.WriteNumber("width", shot.Width);
                w.WriteNumber("height", shot.Height);
                w.WriteNumber("imageWidth", shot.ImageWidth);
                w.WriteNumber("imageHeight", shot.ImageHeight);
                w.WriteStartObject("cursor");
                w.WriteNumber("x", shot.CursorX);
                w.WriteNumber("y", shot.CursorY);
                w.WriteEndObject();
                w.WriteStartArray("monitors");
                foreach (var mon in shot.Monitors)
                {
                    w.WriteStartObject();
                    w.WriteNumber("x", mon.X);
                    w.WriteNumber("y", mon.Y);
                    w.WriteNumber("width", mon.Width);
                    w.WriteNumber("height", mon.Height);
                    w.WriteBoolean("primary", mon.Primary);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            });
        }
        catch (Exception e)
        {
            Ui.Activity("Tried to view the screen", "failed");
            await TrySend(w =>
            {
                w.WriteString("t", "shot");
                w.WriteString("id", id);
                w.WriteBoolean("ok", false);
                w.WriteString("error", e.Message);
            });
        }
        finally
        {
            screenLock.Release();
        }
    }

    async Task Input(string id, JsonElement m)
    {
        await screenLock.WaitAsync();
        string? error = null;
        var action = m.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        try
        {
            int X() => Int(m, "x") ?? throw new ArgumentException("x is required");
            int Y() => Int(m, "y") ?? throw new ArgumentException("y is required");
            var button = m.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
            switch (action)
            {
                case "click":
                    var count = Int(m, "count") ?? 1;
                    InputSim.Click(X(), Y(), button, count);
                    Ui.Activity($"{(count == 2 ? "Double-clicked" : button == "right" ? "Right-clicked" : "Clicked")} at {X()}, {Y()}", "done");
                    break;
                case "move":
                    InputSim.Move(X(), Y());
                    Ui.Activity($"Moved the mouse to {X()}, {Y()}", "done");
                    break;
                case "drag":
                    var x2 = Int(m, "x2") ?? throw new ArgumentException("x2 is required");
                    var y2 = Int(m, "y2") ?? throw new ArgumentException("y2 is required");
                    InputSim.Drag(X(), Y(), x2, y2, button);
                    Ui.Activity($"Dragged from {X()}, {Y()} to {x2}, {y2}", "done");
                    break;
                case "scroll":
                    var amount = Int(m, "amount") ?? -3;
                    var horizontal = m.TryGetProperty("horizontal", out var hz) && hz.ValueKind == JsonValueKind.True;
                    InputSim.Scroll(X(), Y(), amount, horizontal);
                    Ui.Activity($"Scrolled {(horizontal ? (amount > 0 ? "right" : "left") : (amount > 0 ? "up" : "down"))} at {X()}, {Y()}", "done");
                    break;
                case "type":
                    var text = m.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                    InputSim.Type(text);
                    Ui.Activity($"Typed \"{(text.Length > 60 ? text[..59] + "…" : text)}\"", "done");
                    break;
                case "key":
                    var keys = m.TryGetProperty("keys", out var k) ? k.GetString() ?? "" : "";
                    Ui.Activity($"Pressed {InputSim.Keys(keys)}", "done");
                    break;
                default:
                    throw new ArgumentException($"unknown input action '{action}'");
            }
        }
        catch (Exception e)
        {
            error = e.Message;
            Ui.Activity($"Tried to {action}", "failed");
        }
        finally
        {
            screenLock.Release();
        }
        await TrySend(w =>
        {
            w.WriteString("t", "input_done");
            w.WriteString("id", id);
            w.WriteBoolean("ok", error is null);
            if (error is not null) w.WriteString("error", error);
        });
    }

    async Task End(string? id, ClientWebSocket socket)
    {
        ended = true;
        if (id is not null)
        {
            await TrySend(w =>
            {
                w.WriteString("t", "end_ack");
                w.WriteString("id", id);
            });
        }
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ended", CancellationToken.None);
        }
        catch
        {
            // Already closed.
        }
        ps.Dispose();
        Ui.Activity("Your helper ended the session", "");
        Ui.Ended("Your helper ended the session. Remote access is off, and nothing is left running. You can close this window.");
    }

    static int? Int(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    async Task TrySend(Action<Utf8JsonWriter> write)
    {
        try
        {
            await Send(write);
        }
        catch (Exception e)
        {
            Ui.Activity("Could not send a reply: " + Describe(e), "lost");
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

    static string Describe(Exception e)
    {
        while (e.InnerException is not null) e = e.InnerException;
        return e.Message;
    }
}
