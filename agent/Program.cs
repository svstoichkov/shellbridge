using System.Buffers;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace Shellbridge;

static class Program
{
    public const string Version = "1.0.0";

    static async Task<int> Main(string[] args)
    {
        Native.KeepAwake(); // on the main thread, which lives as long as the agent

        // The relay address and agent key are built in (agent/build.ps1); --relay and --key override them.
        var relay = BuildSetting("Shellbridge.Relay");
        var key = BuildSetting("Shellbridge.AgentKey");
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--relay" && i + 1 < args.Length) relay = args[++i];
            else if (args[i] == "--key" && i + 1 < args.Length) key = args[++i];
        }

        Ui.Init();
        if (!Uri.TryCreate(relay, UriKind.Absolute, out var relayUri) || relayUri.Scheme is not ("wss" or "ws") || string.IsNullOrWhiteSpace(key))
        {
            Ui.Line("No relay is configured. Build with agent/build.ps1 -Relay wss://… -AgentKey …, or run with --relay wss://… --key ….", ConsoleColor.Red);
            Ui.WaitForEnter();
            return 2;
        }
        var info = SystemInfo.Read();
        Ui.Banner(info);
        Ui.Line("Starting PowerShell…");

        using var ps = new PowerShellHost();
        try
        {
            await ps.StartAsync();
        }
        catch (Exception e)
        {
            Ui.Line("Could not start PowerShell: " + e.Message, ConsoleColor.Red);
            Ui.WaitForEnter();
            return 1;
        }

        await new Agent(relayUri, key, ps, info with { PowerShell = ps.Version }).RunAsync();
        Ui.WaitForEnter();
        return 0;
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
    string sid = NewSid();
    ClientWebSocket? ws;
    bool everConnected;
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
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    await socket.ConnectAsync(relay, cts.Token);
                await SendHello();
                welcomed = await ReceiveLoop(socket);
            }
            catch (Exception e) when (!ended)
            {
                Ui.Line("Cannot reach the server: " + Describe(e), ConsoleColor.Yellow);
            }
            if (ended) break;
            if (welcomed)
            {
                delay = 1;
                Ui.Line("Connection lost. Reconnecting…", ConsoleColor.Yellow);
                Ui.Title("Remote support — reconnecting");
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
            switch (type)
            {
                case "welcome":
                    welcomed = true;
                    sid = m.GetProperty("sid").GetString() ?? sid;
                    Ui.Line(everConnected ? "Reconnected." : $"Connected. Session code: {Display(sid)}", ConsoleColor.Green);
                    Ui.Title($"Remote support — connected ({Display(sid)})");
                    everConnected = true;
                    break;
                case "error":
                    var code = m.TryGetProperty("code", out var c) ? c.GetString() : null;
                    if (code == "sid_taken") sid = NewSid();
                    else Ui.Line("The server refused the connection: " + (m.TryGetProperty("message", out var msg) ? msg.GetString() : code), ConsoleColor.Red);
                    break;
                case "exec":
                    var id = m.GetProperty("id").GetString()!;
                    var cmd = m.GetProperty("cmd").GetString() ?? "";
                    var timeout = m.TryGetProperty("timeout", out var to) && to.TryGetInt32(out var ti) ? ti : 120;
                    _ = Task.Run(() => Exec(id, cmd, timeout));
                    break;
                case "reset":
                    var rid = m.GetProperty("id").GetString()!;
                    _ = Task.Run(() => Reset(rid));
                    break;
                case "end":
                    await End(m.TryGetProperty("id", out var eid) ? eid.GetString() : null, socket);
                    return welcomed;
            }
        }
        return welcomed;
    }

    async Task Exec(string id, string cmd, int timeout)
    {
        Ui.Command(cmd);
        var r = await ps.ExecAsync(cmd, timeout);
        Ui.Result(r);
        try
        {
            await Send(w =>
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
        catch (Exception e)
        {
            Ui.Detail("could not send the result: " + Describe(e), ConsoleColor.Yellow);
        }
    }

    async Task Reset(string id)
    {
        await ps.ResetAsync();
        Ui.Line("PowerShell was restarted by the helper.", ConsoleColor.DarkGray);
        try
        {
            await Send(w =>
            {
                w.WriteString("t", "reset_done");
                w.WriteString("id", id);
                w.WriteString("note", $"PowerShell restarted (version {ps.Version}).");
            });
        }
        catch
        {
            // The relay times the request out.
        }
    }

    async Task End(string? id, ClientWebSocket socket)
    {
        ended = true;
        if (id is not null)
        {
            try
            {
                await Send(w =>
                {
                    w.WriteString("t", "end_ack");
                    w.WriteString("id", id);
                });
            }
            catch
            {
                // Closing anyway.
            }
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
        Ui.Line("The helper ended the session. Remote access is off; you can close this window.", ConsoleColor.Green);
        Ui.Title("Remote support — ended");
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

static class Ui
{
    static readonly object Gate = new();
    const int Indent = 12;

    public static void Init()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        try { Native.DisableQuickEdit(); } catch { }
        Title("Remote support");
    }

    public static void Title(string text)
    {
        try { Console.Title = text; } catch { }
    }

    public static void Banner(SystemInfo info)
    {
        var rule = "  " + new string('─', 64);
        lock (Gate)
        {
            Console.WriteLine();
            Write("  Remote support", ConsoleColor.Cyan);
            Console.WriteLine($"  · shellbridge {Program.Version}");
            Console.WriteLine(rule);
            Console.WriteLine($"  This PC:  {info.Host} · {info.User} · {(info.Elevated ? "administrator" : "not administrator")}");
            Console.WriteLine();
            Console.WriteLine("  While this window is open, your helper can run commands on this PC.");
            Console.WriteLine("  Every command appears below. Close this window to end remote access.");
            Console.WriteLine(rule);
        }
    }

    public static void Line(string text, ConsoleColor? color = null)
    {
        lock (Gate)
        {
            Console.Write($"  {DateTime.Now:HH:mm:ss}  ");
            Write(text, color);
            Console.WriteLine();
        }
    }

    public static void Detail(string text, ConsoleColor? color = null)
    {
        lock (Gate)
        {
            Console.Write(new string(' ', Indent));
            Write(text, color);
            Console.WriteLine();
        }
    }

    public static void Command(string cmd)
    {
        var lines = cmd.Trim().Split('\n');
        var first = lines[0].TrimEnd('\r');
        if (first.Length > 100) first = first[..99] + "…";
        Line("> " + first + (lines.Length > 1 ? $"   (+{lines.Length - 1} more lines)" : ""), ConsoleColor.White);
    }

    public static void Result(ExecResult r)
    {
        var secs = $"{r.DurationMs / 1000.0:0.0} s";
        if (r.TimedOut) Detail($"stopped at the time limit ({secs}); PowerShell restarted", ConsoleColor.Yellow);
        else if (r.Note is not null) Detail($"{(r.HadErrors ? "finished with errors" : "done")} · {secs} · PowerShell restarted", ConsoleColor.Yellow);
        else if (r.HadErrors) Detail($"finished with errors · {secs}", ConsoleColor.Yellow);
        else Detail($"done · {secs}", ConsoleColor.DarkGray);
    }

    public static void WaitForEnter()
    {
        try
        {
            Console.WriteLine();
            Console.WriteLine("  Press Enter to close.");
            Console.ReadLine();
        }
        catch
        {
            // No console input.
        }
    }

    static void Write(string text, ConsoleColor? color)
    {
        if (color is not { } c)
        {
            Console.Write(text);
            return;
        }
        try
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = c;
            Console.Write(text);
            Console.ForegroundColor = old;
        }
        catch
        {
            Console.Write(text);
        }
    }
}
