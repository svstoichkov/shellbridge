using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

// The exe usually runs elevated from the Downloads folder: our P/Invokes load system DLLs
// from System32 only, never from the exe's folder (see Native.LoadDllsFromSystem32Only).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Shellbridge;

static class Program
{
    public const string Version = "1.21.3";

    static int Main(string[] args)
    {
        Native.LoadDllsFromSystem32Only(); // first, before anything loads a DLL by name
        if (args is ["--service", ..]) return ServiceHost.Run(); // Start with Windows: the service, in session 0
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

/// <summary>The screen area the live view shows, in physical virtual-desktop pixels.</summary>
sealed record ScreenRegion(int X, int Y, int Width, int Height);


sealed record SystemInfo(string Host, string User, string Os, bool Elevated, string PowerShell, string Pc)
{
    // The service's helper is SYSTEM: it reports whoever is signed in to its session, and whether PowerShell runs elevated.
    public static SystemInfo Read() => new(
        Environment.MachineName,
        UserSession.Helper ? UserSession.SignedIn() ?? "nobody signed in" : $"{Environment.UserDomainName}\\{Environment.UserName}",
        OsName(),
        UserSession.Helper ? UserSession.PowerShellElevated() : Environment.IsPrivilegedProcess,
        "",
        PcId());

    /// <summary>
    /// Tells this PC apart in the admin panel across sessions: a hash of Windows' machine id and the computer
    /// name (so cloned PCs with their own names stay apart), never the id itself.
    /// </summary>
    static string PcId()
    {
        string? machine = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machine = k?.GetValue("MachineGuid") as string;
        }
        catch
        {
            // Unreadable: the computer name alone.
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"shellbridge-pc\n{machine}\n{Environment.MachineName.ToUpperInvariant()}"));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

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

/// <summary>
/// One session's connection to the relay: keeps the WebSocket open (reconnecting as needed)
/// and serves requests, each of which must carry this session's code.
/// </summary>
sealed class Agent(Uri relay, string agentKey, Shells shells, SystemInfo info, TimeSpan idleLimit, string? fixedCode)
{
    public const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly SemaphoreSlim screenLock = new(1, 1);
    // Live view: frames go out while the relay's admin panel watches (LiveStream, on its own thread), one at a time.
    readonly object streamGate = new();
    readonly SemaphoreSlim frameAck = new(0, 1);
    CancellationTokenSource? streamCts;
    LiveStream? liveStream;
    StreamSettings streamSettings = new(0, 1280, 20, 1_500_000, false, 1_500_000);
    // The direct live view (prototype): WebRTC connections with the watching panels (DirectViewers); the frame just sent
    // went to the relay (lastRelay) and over these channels (lastDirect); the relay's Auto estimate for its own viewers.
    DirectViewers? direct;
    readonly List<DirectLink> lastDirect = [];
    bool lastRelay;
    volatile int relayEstimate;
    long relayWaitSum, relayWaitCount; // ms the relay took to take frames, for the direct panels' stats
    // Live control from the admin panel: positions arrive as fractions of the live view's frame, this region.
    volatile ScreenRegion? streamRegion;
    volatile bool controlling;
    bool controlBlockedReported;
    TextFocusWatch? textFocus; // while a phone controls: whether a text field has focus, for its keyboard
    // Control runs on a thread of its own, in order: typing from a phone is paced, which must not hold up the frames.
    readonly BlockingCollection<JsonElement> controlQueue = new();
    Thread? controlThread;
    // The routing id is random and never shown; the code is what the person reads out.
    string sid = Random(16);
    // With Start with Windows on, the PC's fixed code (and no idle end); otherwise a new one every session.
    readonly string code = fixedCode ?? NewCode();
    ClientWebSocket? ws;
    bool everConnected;
    string? lastProblem;
    volatile bool ended;
    long lastActivity = Environment.TickCount64;

    public static string NewCode() => Random(6);

    static string Random(int length) =>
        string.Concat(Enumerable.Range(0, length).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]));

    static string Display(string s) => s.Length == 6 ? $"{s[..3]}-{s[3..]}" : s;

    static string Normalize(string? s) => new((s ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    string CodeHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sid}:{code}"))).ToLowerInvariant();

    bool CodeMatches(JsonElement m)
    {
        if (!m.TryGetProperty("code", out var c) || c.ValueKind != JsonValueKind.String) return false;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(c.GetString())));
        var mine = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        return CryptographicOperations.FixedTimeEquals(given, mine);
    }

    /// <summary>The helper did something (a request with the code, or a command or screen action finishing).</summary>
    void Touch() => Volatile.Write(ref lastActivity, Environment.TickCount64);

    /// <summary>
    /// Ends the session after idleLimit without activity, counted from the start, so a window
    /// left open does not keep a working code forever. A running command or screen action counts as activity.
    /// </summary>
    async Task WatchIdleAsync(CancellationToken token)
    {
        try
        {
            while (!ended)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                if (shells.List().Any(s => s.Busy) || screenLock.CurrentCount == 0) Touch();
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

    public async Task RunAsync(CancellationToken token)
    {
        if (fixedCode is null) _ = WatchIdleAsync(token);
        var delay = 1;
        while (!ended && !token.IsCancellationRequested)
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
                welcomed = await ReceiveLoop(socket, token);
                StopStream(null); // the relay starts it again after a reconnect if someone still watches
            }
            catch (Exception) when (ended || token.IsCancellationRequested)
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
            if (ended || token.IsCancellationRequested) return;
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

    /// <summary>Stops serving requests and starts a polite close; the caller cancels the token.</summary>
    public void Close()
    {
        ended = true;
        StopStream(null);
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
        w.WriteString("codeHash", CodeHash);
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
    async Task<bool> ReceiveLoop(ClientWebSocket socket, CancellationToken token)
    {
        var welcomed = false;
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ended)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (r.MessageType == WebSocketMessageType.Close) return welcomed;
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            if (r.MessageType != WebSocketMessageType.Text || ended) continue;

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
                    Ui.Session(Display(code), fixedCode is not null);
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
                    sid = Random(16);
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
            if (type == "frame_ack")
            {
                // Flow control for the live view, not a request: the relay has passed on the last frame.
                ReleaseAck();
                continue;
            }
            if (id is null || type is null) continue;

            // Every request must carry this session's code; the relay checks it too.
            if (!CodeMatches(m))
            {
                Ui.Activity($"Refused a request ({type}) without this session's code", "refused");
                await TrySend(w =>
                {
                    w.WriteString("t", "denied");
                    w.WriteString("id", id);
                    w.WriteString("error", "refused by the PC: the request did not carry this session's code");
                });
                continue;
            }
            Touch();

            switch (type)
            {
                case "verify":
                    Ui.Status(UiState.Ok, "Your helper is connected");
                    Ui.Activity("Your helper connected with the session code", "");
                    await TrySend(w =>
                    {
                        w.WriteString("t", "verified");
                        w.WriteString("id", id);
                    });
                    break;
                case "exec":
                    var cmd = m.GetProperty("cmd").GetString() ?? "";
                    var timeout = Int(m, "timeout") ?? 120;
                    var execShell = ShellName(m);
                    _ = Task.Run(() => Exec(id, execShell, cmd, timeout));
                    break;
                case "reset":
                    var resetShell = ShellName(m);
                    _ = Task.Run(() => Reset(id, resetShell));
                    break;
                case "shells":
                    await TrySend(w =>
                    {
                        w.WriteString("t", "shell_list");
                        w.WriteString("id", id);
                        w.WriteStartArray("shells");
                        foreach (var s in shells.List())
                        {
                            w.WriteStartObject();
                            w.WriteString("name", s.Name);
                            w.WriteBoolean("busy", s.Busy);
                            w.WriteString("cwd", s.Host.Cwd);
                            w.WriteString("startedAt", s.StartedAt.ToString("O"));
                            if (s.LastCommandAt is { } last) w.WriteString("lastCommandAt", last.ToString("O"));
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    });
                    break;
                case "close_shell":
                    var closeShell = ShellName(m);
                    var closed = shells.Close(closeShell);
                    if (closed) Ui.Activity($"Closed PowerShell session [{closeShell}]", "done");
                    await TrySend(w =>
                    {
                        w.WriteString("t", "shell_closed");
                        w.WriteString("id", id);
                        w.WriteBoolean("closed", closed);
                    });
                    break;
                case "screenshot":
                    var req = new CaptureRequest(Int(m, "monitor"), Int(m, "x"), Int(m, "y"), Int(m, "width"), Int(m, "height"), Int(m, "maxWidth") ?? 1280);
                    _ = Task.Run(() => Screenshot(id, req));
                    break;
                case "input":
                    var action = m.Clone();
                    _ = Task.Run(() => Input(id, action));
                    break;
                case "stream_start":
                    var startBitrate = Math.Clamp(Int(m, "bitrate") ?? 1_500_000, LiveStream.MinBitrate, 20_000_000);
                    StartStream(new StreamSettings(
                        Math.Clamp(Int(m, "monitor") ?? 0, -1, 15),
                        Math.Clamp(Int(m, "maxWidth") ?? 1280, 320, ScreenCapture.MaxImageWidth),
                        Math.Clamp(Int(m, "fps") ?? 20, 1, 60),
                        startBitrate,
                        m.TryGetProperty("auto", out var auto) && auto.ValueKind == JsonValueKind.True,
                        Math.Clamp(Int(m, "maxBitrate") ?? startBitrate, startBitrate, 20_000_000)));
                    var monitors = ScreenCapture.Monitors();
                    await TrySend(w =>
                    {
                        w.WriteString("t", "stream_started");
                        w.WriteString("id", id);
                        w.WriteStartArray("monitors");
                        foreach (var mon in monitors)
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
                    break;
                case "control":
                    if (controlThread is null)
                    {
                        controlThread = new Thread(RunControl) { IsBackground = true, Name = "live control" };
                        controlThread.Start();
                    }
                    controlQueue.Add(m.Clone());
                    break;
                case "stream_refresh":
                    liveStream?.Refresh(); // a viewer joined or fell behind: the next frame gives the whole picture
                    break;
                case "stream_rate":
                    relayEstimate = Math.Clamp(Int(m, "bitrate") ?? 0, 0, 20_000_000); // Auto: what the relay's viewers can take
                    UpdateEstimate();
                    break;
                case "rtc":
                    try
                    {
                        Direct.Signal(m);
                    }
                    catch (Exception e)
                    {
                        Trace.WriteLine("direct live view: " + Describe(e));
                    }
                    break;
                case "stream_route":
                    Direct.SetRoute(m.TryGetProperty("direct", out var routed) && routed.ValueKind == JsonValueKind.Array
                        ? [.. routed.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).OfType<string>().Take(16)]
                        : [], !(m.TryGetProperty("relay", out var toRelay) && toRelay.ValueKind == JsonValueKind.False));
                    break;
                case "control_direct":
                    Direct.SetControlViewer(m.TryGetProperty("viewer", out var cv) && cv.ValueKind == JsonValueKind.String ? cv.GetString() : null);
                    break;
                case "stream_stop":
                    StopStream("Your helper stopped watching your screen");
                    await TrySend(w =>
                    {
                        w.WriteString("t", "stream_stopped");
                        w.WriteString("id", id);
                    });
                    break;
                case "end":
                    await TrySend(w =>
                    {
                        w.WriteString("t", "end_ack");
                        w.WriteString("id", id);
                    });
                    ended = true; // so the connection loop stops instead of reporting a lost connection
                    _ = Task.Run(() => Session.End(
                        "Your helper ended the session. Remote access is off, and nothing is left running. Press Start session to begin a new one with a new code.",
                        "Your helper ended the session"));
                    return welcomed;
            }
        }
        return welcomed;
    }

    static string ShellName(JsonElement m) =>
        m.TryGetProperty("shell", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } name ? name : Shells.Main;

    static string Prefix(string shell) => shell.Equals(Shells.Main, StringComparison.OrdinalIgnoreCase) ? "" : $"[{shell}] ";

    Task Failed(string id, string error) => TrySend(w =>
    {
        w.WriteString("t", "failed");
        w.WriteString("id", id);
        w.WriteString("error", error);
    });

    async Task Exec(string id, string shellName, string cmd, int timeout)
    {
        if (!Shells.ValidName(shellName))
        {
            await Failed(id, $"'{shellName}' is not a valid shell name (1–24 letters, digits, dashes or underscores)");
            return;
        }
        Shells.Shell shell;
        try
        {
            var isNew = shells.Find(shellName) is null;
            shell = await shells.GetOrCreateAsync(shellName);
            if (isNew) Ui.Activity($"Opened PowerShell session [{shell.Name}]", "done");
        }
        catch (Exception e)
        {
            if (!ended) await Failed(id, $"could not open PowerShell session '{shellName}': {e.Message}");
            return;
        }

        var row = Ui.Activity(Prefix(shell.Name) + "> " + cmd, "running…");
        shell.Begin();
        ExecResult r;
        try
        {
            r = await shell.Host.ExecAsync(cmd, timeout);
        }
        finally
        {
            shell.Done();
            Touch();
        }
        if (ended) return;
        var secs = $"{r.DurationMs / 1000.0:0.0} s";
        Ui.Result(row, r.TimedOut ? $"time limit, {secs}" : r.Note is not null ? $"restarted, {secs}" : r.HadErrors ? $"errors, {secs}" : $"done, {secs}");
        await TrySend(w =>
        {
            w.WriteString("t", "result");
            w.WriteString("id", id);
            w.WriteString("shell", shell.Name);
            if (r.Cwd is not null) w.WriteString("cwd", r.Cwd);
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

    async Task Reset(string id, string shellName)
    {
        if (shells.Find(shellName) is not { } shell)
        {
            await Failed(id, $"there is no PowerShell session named '{shellName}'");
            return;
        }
        await shell.Host.ResetAsync();
        Ui.Activity($"{Prefix(shell.Name)}Restarted PowerShell", "done");
        await TrySend(w =>
        {
            w.WriteString("t", "reset_done");
            w.WriteString("id", id);
            w.WriteString("note", $"PowerShell session '{shell.Name}' restarted (version {shell.Host.Version}).");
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
                WriteShot(w, shot);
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
            Touch();
        }
    }

    static void WriteShot(Utf8JsonWriter w, Screenshot shot)
    {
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
    }

    /// <summary>
    /// A batch of mouse and keyboard actions, run in order, then optionally a screenshot of
    /// the result: a whole act-and-look step in one round trip. Stops at the first failing
    /// action; the screenshot is still taken, so the helper sees what happened.
    /// </summary>
    async Task Input(string id, JsonElement m)
    {
        await screenLock.WaitAsync();
        string? error = null, shotError = null;
        var done = 0;
        Screenshot? shot = null;
        try
        {
            try
            {
                if (!m.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() == 0)
                    throw new ArgumentException("actions is required");
                foreach (var action in actions.EnumerateArray())
                {
                    RunAction(action);
                    done++;
                }
            }
            catch (Exception e)
            {
                error = $"action {done + 1}: {e.Message}";
                Ui.Activity($"An action failed: {e.Message}", "failed");
            }

            if (m.TryGetProperty("screenshot", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    Thread.Sleep(Math.Clamp(Int(s, "settleMs") ?? 300, 0, 5000)); // let the screen repaint
                    shot = ScreenCapture.Capture(new CaptureRequest(Int(s, "monitor"), Int(s, "x"), Int(s, "y"), Int(s, "width"), Int(s, "height"), Int(s, "maxWidth") ?? 1280));
                    Ui.Activity("Viewed the screen", $"{shot.ImageWidth}×{shot.ImageHeight}");
                }
                catch (Exception e)
                {
                    shotError = e.Message;
                }
            }
        }
        finally
        {
            screenLock.Release();
            Touch();
        }
        await TrySend(w =>
        {
            w.WriteString("t", "input_done");
            w.WriteString("id", id);
            w.WriteBoolean("ok", error is null);
            w.WriteNumber("done", done);
            if (error is not null) w.WriteString("error", error);
            if (shotError is not null) w.WriteString("shotError", shotError);
            if (shot is not null)
            {
                w.WriteStartObject("shot");
                WriteShot(w, shot);
                w.WriteEndObject();
            }
        });
    }

    static void RunAction(JsonElement m)
    {
        var action = m.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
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
                // A path through two or more points: the button stays down from the first to the last.
                if (!m.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array || pts.GetArrayLength() < 2)
                    throw new ArgumentException("drag needs points: at least two [x, y] pairs");
                var path = pts.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2 && p[0].TryGetInt32(out var px) && p[1].TryGetInt32(out var py)
                    ? (px, py) : throw new ArgumentException("each point is an [x, y] pair of integers")).ToList();
                InputSim.DragPath(path, button);
                Ui.Activity(path.Count == 2
                    ? $"Dragged from {path[0].px}, {path[0].py} to {path[1].px}, {path[1].py}"
                    : $"Dragged through {path.Count} points from {path[0].px}, {path[0].py}", "done");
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
            case "wait":
                Thread.Sleep(Math.Clamp(Int(m, "ms") ?? 500, 0, 10_000));
                break;
            default:
                throw new ArgumentException($"unknown input action '{action}'");
        }
    }

    static int? Int(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    // ---------------------------------------------------------------- live view

    /// <summary>Starts sending frames, or changes the settings of the frames being sent.</summary>
    void StartStream(StreamSettings settings)
    {
        lock (streamGate)
        {
            streamSettings = settings;
            Direct.Reset(settings);
            if (streamCts is not null) return; // the loop picks up the new settings
            streamCts = new CancellationTokenSource();
            var token = streamCts.Token;
            Ui.Activity("Your helper is watching your screen live", "");
            Ui.Status(UiState.Ok, "Your helper is watching your screen");
            var stream = liveStream = new LiveStream(() => streamSettings, SendFrame, WaitForAck, StreamBlocked, r => streamRegion = r);
            new Thread(() => RunStream(stream, token)) { IsBackground = true, Name = "live view" }.Start();
        }
    }

    void RunStream(LiveStream stream, CancellationToken token)
    {
        try
        {
            stream.Run(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            if (!ended && !token.IsCancellationRequested) Ui.Activity("The live view stopped: " + Describe(e), "error");
            lock (streamGate)
            {
                if (streamCts?.Token == token)
                {
                    streamCts = null;
                    liveStream = null;
                }
            }
        }
    }

    void SendFrame(byte[] message)
    {
        while (frameAck.Wait(0)) { } // a late ack from before
        lastRelay = Direct.Send(message, lastDirect); // over the routed channels that can take it now
        if (lastRelay) SendBinary(message).GetAwaiter().GetResult();
    }

    /// <summary>The relay's acknowledgement (when the frame went there), then the direct panels' receipts (at most a second).</summary>
    bool WaitForAck(CancellationToken token)
    {
        var ok = true;
        if (lastRelay)
        {
            var started = Environment.TickCount64;
            try
            {
                ok = frameAck.Wait(TimeSpan.FromSeconds(10), token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            Interlocked.Add(ref relayWaitSum, Environment.TickCount64 - started);
            Interlocked.Increment(ref relayWaitCount);
        }
        DirectViewers.WaitSent(lastDirect, token);
        return ok;
    }

    DirectViewers Direct => direct ??= new DirectViewers(relay.Host,
        (viewer, write) => _ = TrySend(w =>
        {
            w.WriteString("t", "rtc");
            w.WriteString("viewer", viewer);
            write(w);
        }),
        () => liveStream?.Refresh(),
        m => controlQueue.Add(m),
        UpdateEstimate,
        () =>
        {
            var n = Interlocked.Exchange(ref relayWaitCount, 0);
            var sum = Interlocked.Exchange(ref relayWaitSum, 0);
            return n > 0 ? (double)sum / n : 0;
        });

    /// <summary>Auto: the lower of the relay's estimate for its viewers (while frames go there) and the direct viewers'.</summary>
    void UpdateEstimate()
    {
        var d = direct;
        var fromRelay = d is null || d.Relay ? relayEstimate : 0;
        var fromDirect = d?.Estimate ?? 0;
        liveStream?.SetRate(fromRelay > 0 && fromDirect > 0 ? Math.Min(fromRelay, fromDirect) : Math.Max(fromRelay, fromDirect));
    }

    void ReportTextFocus(bool editable) => TrySend(m =>
    {
        m.WriteString("t", "text_focus");
        m.WriteBoolean("editable", editable);
    }).GetAwaiter().GetResult();

    void StreamBlocked(string? error) => TrySend(m =>
    {
        m.WriteString("t", "stream_status");
        m.WriteString("state", error is null ? "on" : "blocked");
        if (error is not null) m.WriteString("error", error);
    }).GetAwaiter().GetResult();

    /// <summary>Stops the frames; <paramref name="activity"/> says so in the window (null when the session or connection ends anyway).</summary>
    void StopStream(string? activity)
    {
        CancellationTokenSource? c;
        lock (streamGate)
        {
            c = streamCts;
            streamCts = null;
            liveStream = null;
        }
        direct?.CloseAll();
        if (c is null) return;
        c.Cancel();
        streamRegion = null; // no live view, no control
        textFocus?.Stop();
        var wasControlling = controlling;
        controlling = false;
        if (activity is not null && !ended)
        {
            if (wasControlling) Ui.Activity("Your helper released control of the mouse and keyboard", "");
            Ui.Activity(activity, "");
            Ui.Status(UiState.Ok, "Your helper is connected");
        }
    }

    /// <summary>
    /// Runs control batches in the panel's order. They come through the relay and, while the panel controls over its
    /// direct channel, over that, which can overtake the relay; each carries the panel's control session (epoch) and a
    /// number. One that comes early waits for those before it, at most 200 ms (then the missing ones are given up on).
    /// Messages without them (the relay ending control, Ctrl+Alt+Del) run at once.
    /// </summary>
    void RunControl()
    {
        var held = new SortedDictionary<long, JsonElement>();
        long epoch = long.MinValue, next = 0, heldSince = 0;
        while (true)
        {
            var wait = held.Count == 0 ? Timeout.Infinite : (int)Math.Max(0, 200 - (Environment.TickCount64 - heldSince));
            var gaveUp = false;
            if (controlQueue.TryTake(out var m, wait))
            {
                if (ControlOrder(m) is not { } order)
                {
                    RunControlBatch(m);
                    continue;
                }
                if (order.Epoch != epoch)
                {
                    (epoch, next) = (order.Epoch, order.Seq); // a new control session
                    held.Clear();
                }
                if (order.Seq < next) continue; // given up on already
                held[order.Seq] = m;
            }
            else if (controlQueue.IsCompleted)
            {
                return;
            }
            else if (held.Count > 0)
            {
                next = held.Keys.First(); // waited long enough for the missing ones
                gaveUp = true;
            }
            while (held.Remove(next, out var ready))
            {
                RunControlBatch(ready);
                next++;
            }
            if (held.Count == 0) heldSince = 0;
            else if (heldSince == 0 || gaveUp) heldSince = Environment.TickCount64;
        }
    }

    static (long Epoch, long Seq)? ControlOrder(JsonElement m) =>
        m.TryGetProperty("epoch", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var epoch)
        && m.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var seq) && seq >= 0
            ? (epoch, seq) : null;

    void RunControlBatch(JsonElement m)
    {
        try
        {
            Control(m);
        }
        catch (Exception e)
        {
            if (!ended) Ui.Activity("Your helper's input failed: " + Describe(e), "error");
        }
    }

    /// <summary>
    /// Live control from the admin panel: a batch of mouse and keyboard events, sent at once, and text typed on a
    /// phone, a character at a time. Only while the live view runs (positions are fractions of its frame). Not
    /// listed one by one: the window says that the helper has control, and when they release it.
    /// </summary>
    void Control(JsonElement m)
    {
        if (m.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.True)
        {
            textFocus?.Stop();
            if (!controlling) return;
            controlling = false;
            Ui.Activity("Your helper released control of the mouse and keyboard", "");
            Ui.Status(UiState.Ok, streamCts is not null ? "Your helper is watching your screen" : "Your helper is connected");
            return;
        }
        var region = streamRegion;
        if (region is null || !m.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return;
        if (!controlling)
        {
            controlling = true;
            controlBlockedReported = false;
            Ui.Activity("Your helper took control of the mouse and keyboard", "");
            Ui.Status(UiState.Ok, "Your helper is controlling this PC");
        }
        // A phone controlling asks whether a text field has focus, to open its keyboard.
        if (m.TryGetProperty("textFocus", out var tf) && tf.ValueKind == JsonValueKind.True) (textFocus ??= new TextFocusWatch(ReportTextFocus)).Start();
        else textFocus?.Stop();
        if (UserSession.Helper)
        {
            try
            {
                Desktop.EnsureInteractive(); // onto the desktop showing: the sign-in, lock or UAC screen too
            }
            catch (InvalidOperationException)
            {
                // Flush reports it
            }
        }
        var inputs = new List<Win32.INPUT>();
        var sent = true;
        void Flush()
        {
            if (inputs.Count > 0) sent &= InputSim.SendLive(inputs);
            inputs.Clear();
        }
        var sas = false;
        foreach (var e in events.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var kind = e.TryGetProperty("k", out var k) ? k.GetString() : null;
            switch (kind)
            {
                case "move" when Fraction(e, "x") is { } fx && Fraction(e, "y") is { } fy:
                    inputs.Add(InputSim.LiveMove(region.X + (int)Math.Round(fx * (region.Width - 1)), region.Y + (int)Math.Round(fy * (region.Height - 1))));
                    break;
                case "down" or "up":
                    inputs.Add(InputSim.LiveButton(Math.Clamp(Int(e, "b") ?? 0, 0, 2), kind == "up"));
                    break;
                case "wheel" when Int(e, "d") is int delta:
                    inputs.Add(InputSim.LiveWheel(Math.Clamp(delta, -2400, 2400), e.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.True));
                    break;
                case "key" when Int(e, "s") is int scan && scan is > 0 and < 0x80:
                    inputs.Add(InputSim.LiveKey(scan, e.TryGetProperty("e", out var x) && x.ValueKind == JsonValueKind.True,
                        e.TryGetProperty("up", out var up) && up.ValueKind == JsonValueKind.True));
                    break;
                case "text" when e.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String:
                    Flush(); // what came before goes first
                    sent &= InputSim.SendLiveText(v.GetString()!); // typed on a phone
                    break;
                case "sas":
                    sas = true;
                    break;
            }
        }
        if (sas)
        {
            // Only the service may send Ctrl+Alt+Del (Windows' rule).
            if (UserSession.Helper && ServiceHost.SignalSas()) Ui.Activity("Your helper pressed Ctrl+Alt+Del", "");
            else Ui.Activity("Your helper tried Ctrl+Alt+Del, which needs Start with Windows", "blocked");
        }
        Flush();
        if (!sent && !controlBlockedReported)
        {
            controlBlockedReported = true;
            Ui.Activity("Windows blocked your helper's input (a window running as administrator, or a secure screen)", "blocked");
        }
    }

    static double? Fraction(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? Math.Clamp(d, 0, 1) : null;

    void ReleaseAck()
    {
        try
        {
            frameAck.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    async Task SendBinary(byte[] data)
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

    async Task TrySend(Action<Utf8JsonWriter> write)
    {
        try
        {
            await Send(write);
        }
        catch (Exception e)
        {
            if (!ended) Ui.Activity("Could not send a reply: " + Describe(e), "lost");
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
