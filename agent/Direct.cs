using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Shellbridge;

/// <summary>
/// The direct live view (prototype): WebRTC connections with the admin panels that watch, made with libdatachannel
/// (linked into the exe, see agent/native) and set up through the relay, one per panel (by the relay's viewer id).
/// <para>
/// Frames go over the open channels the relay lists (stream_route), and to the relay while it says a viewer without
/// one remains. The panels acknowledge each frame (`got`, in order on a reliable channel). The next frame is made
/// only once every channel the last one went to has received the one before it (at most two on their way, at most a
/// second's wait), as the relay's acknowledgement paces frames there: under a full upload frames come less often
/// instead of queueing up (SCTP alone would hold up to its send buffer, seconds at a few Mbit/s). Per panel as the
/// relay does per viewer: one that is still sending, or whose oldest unreceived frame is <see cref="MaxLagMs"/> past
/// its round trip, gets nothing more until it has caught up, then a keyframe. The receipts also give each panel's
/// delay and round trip; once a second that makes Auto's estimate for them, as the relay's rateTick does for its own
/// viewers, and goes to each panel (`stats`) for its stats line.
/// </para>
/// The panel that controls the PC sends its mouse and keyboard over its channel once the relay says so (control_direct;
/// the panel learns it from this side, so its input never arrives before the agent takes it): batches as the relay
/// would pass them, without Ctrl+Alt+Del, which stays on the relay.
/// </summary>
sealed class DirectViewers(string relayHost, Action<string, Action<Utf8JsonWriter>> signal, Action refresh,
    Action<JsonElement> control, Action estimateChanged, Func<double> relayWait)
{
    const int MaxLagMs = 1500;
    const int MaxControlEvents = 200, MaxControlText = 1000;

    readonly object gate = new();
    readonly Dictionary<string, DirectLink> links = [];
    readonly Stopwatch clock = Stopwatch.StartNew();
    HashSet<string> route = [];
    bool relay = true;
    string? controlViewer;
    Timer? timer;
    long lastRefresh = -10_000;
    // Auto, the direct viewers' side (as the relay's rateTick)
    bool auto;
    double rate, maxRate = 8_000_000;
    long rateDownAt, holdUntil;
    volatile int estimate;

    /// <summary>Whether frames also go to the relay.</summary>
    public bool Relay
    {
        get
        {
            lock (gate) return relay;
        }
    }

    /// <summary>Auto: what the direct viewers can take, bits a second; 0 when there are none (or not Auto).</summary>
    public int Estimate => estimate;

    /// <summary>A new stream or new settings: Auto starts again from its bitrate.</summary>
    public void Reset(StreamSettings s)
    {
        lock (gate)
        {
            auto = s.Auto;
            rate = s.Bitrate;
            maxRate = s.MaxBitrate;
            rateDownAt = clock.ElapsedMilliseconds;
            holdUntil = 0;
        }
    }

    /// <summary>The relay passes on a panel's offer (with what ICE needs), one of its candidates, or that it left.</summary>
    public void Signal(JsonElement m)
    {
        if (!m.TryGetProperty("viewer", out var v) || v.GetString() is not { Length: > 0 and <= 32 } viewer) return;
        if (m.TryGetProperty("close", out var close) && close.ValueKind == JsonValueKind.True)
        {
            Close(viewer);
        }
        else if (m.TryGetProperty("desc", out var desc) && desc.ValueKind == JsonValueKind.Object
            && desc.TryGetProperty("type", out var type) && type.GetString() == "offer"
            && desc.TryGetProperty("sdp", out var sdp) && sdp.GetString() is { } offer)
        {
            Close(viewer);
            var link = DirectLink.Create(viewer, offer, IceServers(m),
                (answer, kind) => signal(viewer, w =>
                {
                    w.WriteStartObject("desc");
                    w.WriteString("type", kind);
                    w.WriteString("sdp", answer);
                    w.WriteEndObject();
                }),
                (cand, mid) => signal(viewer, w =>
                {
                    w.WriteStartObject("candidate");
                    w.WriteString("candidate", cand);
                    w.WriteString("mid", mid);
                    w.WriteEndObject();
                }),
                OnText, OnDrained, OnClosed);
            lock (gate)
            {
                links[viewer] = link;
                timer ??= new Timer(_ => Tick(), null, 1000, 1000);
            }
        }
        else if (m.TryGetProperty("candidate", out var cand) && cand.ValueKind == JsonValueKind.Object
            && cand.TryGetProperty("candidate", out var c) && c.GetString() is { Length: > 0 } candidate)
        {
            DirectLink? link;
            lock (gate) links.TryGetValue(viewer, out link);
            link?.AddCandidate(candidate, cand.TryGetProperty("mid", out var mid) ? mid.GetString() ?? "" : "");
        }
    }

    /// <summary>
    /// STUN at the host this agent reaches the relay by (the relay's port), other STUN servers, and TURN with the
    /// relay's credentials, as libdatachannel takes them (turn:user:password@host:port, percent-encoded).
    /// </summary>
    List<string> IceServers(JsonElement m)
    {
        var servers = new List<string>();
        if (!m.TryGetProperty("ice", out var ice) || ice.ValueKind != JsonValueKind.Object) return servers;
        if (ice.TryGetProperty("stunPort", out var port) && port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out var p) && p is > 0 and < 65536)
            servers.Add($"stun:{relayHost}:{p}");
        if (ice.TryGetProperty("stun", out var stun) && stun.ValueKind == JsonValueKind.Array)
            servers.AddRange(stun.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                .OfType<string>().Where(u => u.StartsWith("stun:", StringComparison.Ordinal)).Take(4));
        if (ice.TryGetProperty("turn", out var turn) && turn.ValueKind == JsonValueKind.Object
            && turn.TryGetProperty("username", out var user) && user.GetString() is { } u
            && turn.TryGetProperty("credential", out var cred) && cred.GetString() is { } pass
            && turn.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in urls.EnumerateArray().Take(4))
            {
                if (e.ValueKind != JsonValueKind.String || e.GetString() is not { } url) continue;
                var colon = url.IndexOf(':');
                var scheme = colon > 0 ? url[..colon] : "";
                if (scheme is not ("turn" or "turns")) continue;
                servers.Add($"{scheme}:{Uri.EscapeDataString(u)}:{Uri.EscapeDataString(pass)}@{url[(colon + 1)..]}");
            }
        }
        return servers;
    }

    /// <summary>Where frames go: the channels of these viewers, and the relay or not.</summary>
    public void SetRoute(IEnumerable<string> direct, bool toRelay)
    {
        lock (gate)
        {
            route = [.. direct];
            relay = toRelay;
            foreach (var (viewer, link) in links) if (route.Contains(viewer)) link.NeedKey = true;
        }
        Refresh(force: true); // the next frame, on the new paths, gives the whole picture
        estimateChanged();
    }

    /// <summary>The panel whose channel carries control (null: none); it learns it from this side.</summary>
    public void SetControlViewer(string? viewer)
    {
        DirectLink? before, after;
        lock (gate)
        {
            if (viewer == controlViewer) return;
            links.TryGetValue(controlViewer ?? "", out before);
            controlViewer = viewer;
            links.TryGetValue(viewer ?? "", out after);
        }
        before?.SendText("{\"t\":\"control_direct\",\"on\":false}");
        after?.SendText("{\"t\":\"control_direct\",\"on\":true}");
    }

    /// <summary>
    /// Sends a frame over the routed channels that can take it now; true when it should go to the relay too. The
    /// links it went to are listed in <paramref name="sent"/>, to wait for.
    /// </summary>
    public bool Send(byte[] message, List<DirectLink> sent)
    {
        sent.Clear();
        var whole = message.Length > 1 && (message[1] & LiveStream.FullFlag) != 0;
        var now = clock.ElapsedMilliseconds;
        var wantKey = false;
        bool toRelay;
        lock (gate)
        {
            toRelay = relay;
            foreach (var viewer in route)
            {
                if (!links.TryGetValue(viewer, out var link) || !link.Open) continue;
                var oldest = link.OldestAt;
                if (link.NeedKey && !whole)
                {
                    if (oldest is null && !link.Busy) wantKey = true; // caught up: a keyframe for it
                    continue;
                }
                var late = oldest is { } at && now - at > link.MinDelay + MaxLagMs;
                if (link.Busy || late || (link.NeedKey && oldest is not null))
                {
                    if (!link.NeedKey) link.Skipped = true; // Auto: it cannot keep up
                    link.NeedKey = true;
                    continue;
                }
                if (link.Send(message, now))
                {
                    link.NeedKey = false;
                    sent.Add(link);
                }
                else
                {
                    link.NeedKey = true;
                }
            }
        }
        if (wantKey) Refresh(force: false);
        return toRelay;
    }

    /// <summary>
    /// Waits until each link a frame went to has received the frame before it (and handed this one to the network), at
    /// most a second in all.
    /// </summary>
    public static void WaitSent(List<DirectLink> sent, CancellationToken token)
    {
        var deadline = Environment.TickCount64 + 1000;
        foreach (var link in sent)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0 || !link.WaitCaughtUp(TimeSpan.FromMilliseconds(left), token)) return;
        }
    }

    void Close(string viewer)
    {
        DirectLink? link;
        lock (gate)
        {
            if (links.Remove(viewer, out link) && viewer == controlViewer) controlViewer = null;
        }
        link?.Dispose();
    }

    /// <summary>The stream stopped: every connection goes.</summary>
    public void CloseAll()
    {
        List<DirectLink> all;
        lock (gate)
        {
            all = [.. links.Values];
            links.Clear();
            route = [];
            relay = true;
            controlViewer = null;
            timer?.Dispose();
            timer = null;
            estimate = 0;
        }
        foreach (var link in all) link.Dispose();
    }

    void Refresh(bool force)
    {
        var now = clock.ElapsedMilliseconds;
        if (!force && now - Interlocked.Read(ref lastRefresh) < 500) return;
        Interlocked.Exchange(ref lastRefresh, now);
        refresh();
    }

    void OnText(DirectLink link, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object) return;
            switch (m.TryGetProperty("t", out var t) ? t.GetString() : null)
            {
                case "got":
                    link.Receipt(clock.ElapsedMilliseconds);
                    break;
                case "control":
                    lock (gate)
                    {
                        if (link.Viewer != controlViewer || !links.TryGetValue(link.Viewer, out var current) || current != link) return;
                    }
                    if (ValidControl(m)) control(m.Clone());
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>What the relay would pass on (cleanControl's limits): events only, no Ctrl+Alt+Del, short text.</summary>
    static bool ValidControl(JsonElement m)
    {
        if (m.TryGetProperty("end", out _) || !m.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return false;
        if (events.GetArrayLength() is 0 or > MaxControlEvents) return false;
        foreach (var e in events.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("k", out var k) || k.ValueKind != JsonValueKind.String) return false;
            if (k.GetString() == "sas") return false;
            if (k.GetString() == "text" && (!e.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.String || v.GetString()!.Length > MaxControlText)) return false;
        }
        return true;
    }

    void OnDrained(DirectLink link)
    {
        bool waits;
        lock (gate) waits = link.NeedKey && route.Contains(link.Viewer) && link.OldestAt is null;
        if (waits) Refresh(force: false);
    }

    void OnClosed(DirectLink link)
    {
        // Its frames stop until the panel tells the relay, which puts them back there.
        lock (gate)
        {
            if (route.Contains(link.Viewer)) link.NeedKey = true;
        }
    }

    /// <summary>
    /// Once a second, Auto's estimate for the direct viewers (the relay's rateTick, per link): one that skipped a frame,
    /// has one unacknowledged for 2 s or lags its round trip by over 400 ms cuts it to 70% (or 85% of what it received,
    /// when lower), one lagging over 150 ms by 10%; one whose lag is falling holds it; when all keep up for 4 s it rises
    /// by 15%. Each panel gets its delay and lag for its stats line.
    /// </summary>
    void Tick()
    {
        try
        {
            var now = clock.ElapsedMilliseconds;
            List<DirectLink> open, routed;
            double current;
            bool hold;
            lock (gate)
            {
                open = [.. links.Values.Where(l => l.Open)];
                routed = [.. open.Where(l => route.Contains(l.Viewer))];
                current = rate;
                hold = now < holdUntil;
            }
            var cut = double.PositiveInfinity;
            double drain = 0, maxLag = 0;
            var anySkipped = false;
            var waited = relayWait(); // how long the relay took to take each frame, this last second
            foreach (var link in open)
            {
                var s = link.Tick(now);
                link.SendText($"{{\"t\":\"stats\",\"delay\":{s.Delay:0},\"lag\":{s.Lag:0},\"through\":{s.Through:0},\"unacked\":{s.Unacked},"
                    + $"\"stuck\":{(s.Stuck ? "true" : "false")},\"skipped\":{(s.Skipped ? "true" : "false")},\"estimate\":{estimate},\"relayWait\":{waited:0}}}");
                if (!routed.Contains(link)) continue;
                maxLag = Math.Max(maxLag, s.Lag);
                anySkipped |= s.Skipped;
                if (s.Skipped || ((s.Stuck || s.Lag > 400) && !s.Improving))
                {
                    cut = Math.Min(cut, Math.Min(current * 0.7, s.Through > 0 ? s.Through * 0.85 : double.PositiveInfinity));
                    if (s.Through > 0 && s.Through * 0.85 < current * 0.7) drain = Math.Max(drain, Math.Min(s.Unacked * 8.0 * 1000 / s.Through, 10_000));
                }
                else if (s.Lag > 150 && !s.Improving)
                {
                    cut = Math.Min(cut, Math.Min(current, Math.Max(current * 0.9, s.Through * 0.85)));
                }
                else if (s.Lag > 150 || s.Stuck)
                {
                    hold = true;
                }
            }
            lock (gate)
            {
                if (routed.Count == 0 || !auto)
                {
                    estimate = 0;
                }
                else
                {
                    if (cut != double.PositiveInfinity && (!hold || anySkipped))
                    {
                        rate = cut;
                        rateDownAt = now;
                        if (drain > 0) holdUntil = now + (long)drain;
                    }
                    else if (hold || cut != double.PositiveInfinity)
                    {
                        rateDownAt = now;
                    }
                    else if (maxLag < 60 && now - rateDownAt > 4000)
                    {
                        rate *= 1.15;
                    }
                    rate = Math.Clamp(rate, LiveStream.MinBitrate, maxRate);
                    estimate = (int)rate;
                }
            }
            estimateChanged();
        }
        catch (Exception e)
        {
            Trace.WriteLine("direct tick: " + e.Message);
        }
    }
}

/// <summary>
/// One panel's WebRTC connection (libdatachannel): the panel offers a data channel, answered here. Frames go there in
/// pieces no larger than the panel takes, each with a first byte that is 1 on a frame's last piece; the panel sends
/// text messages back (receipts, control). A frame counts as passed on once libdatachannel's queue for the channel is
/// empty and the panel has received the frame before it.
/// </summary>
sealed unsafe class DirectLink : IDisposable
{
    const int StateFailed = 4, StateClosed = 5;
    const int MaxPiece = 256 * 1024; // what browsers take in one message; the panel's own limit when lower
    const int LocalMaxMessage = 64 * 1024; // what the panel sends is small; this also lets SCTP's send buffer be small
    // SCTP's send buffer (libdatachannel's default is 1 MB): frames wait there before the queue counts them as
    // pending, so at a few Mbit/s a full one is seconds of delay before anything here notices.
    const int SctpSendBuffer = 256 * 1024;

    static readonly ConcurrentDictionary<int, DirectLink> Peers = new();
    static readonly ConcurrentDictionary<int, DirectLink> Channels = new();
    static int initialized;

    public readonly string Viewer;
    readonly int pc;
    readonly Action<string, string> description; // sdp, type
    readonly Action<string, string> candidate; // candidate, mid
    readonly Action<DirectLink, string> text;
    readonly Action<DirectLink> drainedCallback, closedCallback;
    readonly ManualResetEventSlim drained = new(true);
    readonly ManualResetEventSlim caughtUp = new(true); // at most one frame on its way
    volatile int dc = -1;
    volatile bool open;
    int disposed;

    // Receipts, in order: the time and size of each frame sent and not yet received.
    readonly object receipts = new();
    readonly Queue<(long At, int Bytes)> inflight = new();
    long unacked, acked;
    double? delay, curMin, prevMin, lastLag;
    long minBucket = -1;
    double minDelay;

    /// <summary>Waits for a keyframe (it joined, fell behind, or its path changed). Guarded by the owner's lock.</summary>
    public bool NeedKey = true;

    /// <summary>Skipped a frame since the last tick (Auto). Guarded by the owner's lock.</summary>
    public bool Skipped;

    DirectLink(string viewer, int pc, Action<string, string> description, Action<string, string> candidate,
        Action<DirectLink, string> text, Action<DirectLink> drained, Action<DirectLink> closed)
    {
        Viewer = viewer;
        this.pc = pc;
        this.description = description;
        this.candidate = candidate;
        this.text = text;
        drainedCallback = drained;
        closedCallback = closed;
    }

    /// <summary>The data channel is open: frames can go this way.</summary>
    public bool Open => open && Volatile.Read(ref disposed) == 0;

    /// <summary>libdatachannel still holds data for the channel.</summary>
    public bool Busy => !drained.IsSet;

    /// <summary>When the oldest frame not yet received was sent (null: none).</summary>
    public long? OldestAt
    {
        get
        {
            lock (receipts) return inflight.Count > 0 ? inflight.Peek().At : null;
        }
    }

    /// <summary>The round trip: the shortest delay over the last 30 to 60 s.</summary>
    public double MinDelay
    {
        get
        {
            lock (receipts) return minDelay;
        }
    }

    /// <summary>Answers a panel's offer; the answer and this side's candidates come through the callbacks.</summary>
    public static DirectLink Create(string viewer, string offer, IReadOnlyList<string> iceServers,
        Action<string, string> description, Action<string, string> candidate,
        Action<DirectLink, string> text, Action<DirectLink> drained, Action<DirectLink> closed)
    {
        if (Interlocked.Exchange(ref initialized, 1) == 0)
        {
            Rtc.InitLogger(Rtc.LogWarning, &OnLog);
            var sctp = new Rtc.SctpSettings { SendBufferSize = SctpSendBuffer };
            Rtc.SetSctpSettings(&sctp); // before the first connection
        }
        var strings = new List<IntPtr>();
        try
        {
            var servers = stackalloc byte*[Math.Max(1, iceServers.Count)];
            for (var i = 0; i < iceServers.Count; i++)
            {
                var s = Marshal.StringToCoTaskMemUTF8(iceServers[i]);
                strings.Add(s);
                servers[i] = (byte*)s;
            }
            var config = new Rtc.Configuration { IceServers = servers, IceServersCount = iceServers.Count, MaxMessageSize = LocalMaxMessage };
            var pc = Rtc.CreatePeerConnection(&config); // copies the configuration
            if (pc < 0) throw new InvalidOperationException($"libdatachannel could not make a peer connection ({pc})");
            var link = new DirectLink(viewer, pc, description, candidate, text, drained, closed);
            Peers[pc] = link;
            Rtc.SetLocalDescriptionCallback(pc, &OnDescription);
            Rtc.SetLocalCandidateCallback(pc, &OnCandidate);
            Rtc.SetStateChangeCallback(pc, &OnState);
            Rtc.SetDataChannelCallback(pc, &OnDataChannel);
            var r = Rtc.SetRemoteDescription(pc, offer, "offer"); // the answer follows by itself
            if (r < 0)
            {
                link.Dispose();
                throw new InvalidOperationException($"libdatachannel refused the panel's offer ({r})");
            }
            return link;
        }
        finally
        {
            foreach (var s in strings) Marshal.FreeCoTaskMem(s);
        }
    }

    public void AddCandidate(string cand, string mid)
    {
        if (Volatile.Read(ref disposed) == 0) Rtc.AddRemoteCandidate(pc, cand, mid);
    }

    /// <summary>Queues one frame, in pieces; false when the channel is not open (or failed).</summary>
    public bool Send(byte[] message, long now)
    {
        var id = dc;
        if (!Open || id < 0) return false;
        var max = Rtc.GetRemoteMaxMessageSize(pc);
        var piece = Math.Clamp(max > 0 ? max : 16 * 1024, 1024, MaxPiece) - 1;
        var buffer = new byte[Math.Min(piece, message.Length) + 1];
        drained.Reset();
        fixed (byte* b = buffer)
        {
            for (var at = 0; at < message.Length; at += piece)
            {
                var n = Math.Min(piece, message.Length - at);
                b[0] = (byte)(at + n >= message.Length ? 1 : 0);
                message.AsSpan(at, n).CopyTo(buffer.AsSpan(1));
                if (Rtc.SendMessage(id, b, n + 1) < 0)
                {
                    drained.Set();
                    return false;
                }
            }
        }
        lock (receipts)
        {
            inflight.Enqueue((now, message.Length));
            unacked += message.Length;
            if (inflight.Count > 2000)
            {
                inflight.Clear(); // far behind
                unacked = 0;
            }
            if (inflight.Count > 1) caughtUp.Reset();
        }
        if (Rtc.GetBufferedAmount(id) <= 0) drained.Set();
        return true;
    }

    /// <summary>A text message to the panel (JSON).</summary>
    public void SendText(string json)
    {
        var id = dc;
        if (!Open || id < 0) return;
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        fixed (byte* b = bytes) Rtc.SendMessage(id, b, -1);
    }

    /// <summary>The panel received the oldest frame on its way: how long it took gives its delay and round trip.</summary>
    public void Receipt(long now)
    {
        lock (receipts)
        {
            if (!inflight.TryDequeue(out var f)) return;
            if (inflight.Count <= 1) caughtUp.Set();
            unacked = Math.Max(0, unacked - f.Bytes);
            acked += f.Bytes;
            double d = now - f.At;
            delay = delay is { } x ? x * 0.8 + d * 0.2 : d;
            var bucket = now / 30_000;
            if (minBucket != bucket)
            {
                prevMin = curMin ?? d;
                curMin = d;
                minBucket = bucket;
            }
            else
            {
                curMin = Math.Min(curMin ?? d, d);
            }
            minDelay = Math.Min(prevMin ?? d, curMin.Value);
        }
    }

    public readonly record struct TickStats(double Through, double Delay, double Lag, bool Stuck, bool Skipped, bool Improving, long Unacked);

    /// <summary>The last second: bits received, delay, lag behind the round trip; resets the counts.</summary>
    public TickStats Tick(long now)
    {
        lock (receipts)
        {
            var through = acked * 8.0;
            acked = 0;
            var lag = delay is { } d ? Math.Max(0, d - minDelay) : 0;
            var stuck = inflight.Count > 0 && now - inflight.Peek().At > 2000;
            var improving = lastLag is { } l && lag < l * 0.9;
            lastLag = lag;
            var skipped = Skipped;
            Skipped = false;
            return new TickStats(through, delay ?? 0, lag, stuck, skipped, improving, unacked);
        }
    }

    /// <summary>Waits until libdatachannel has handed everything queued to the network and at most one frame is on its way.</summary>
    public bool WaitCaughtUp(TimeSpan timeout, CancellationToken token)
    {
        try
        {
            var started = Environment.TickCount64;
            if (!drained.Wait(timeout, token)) return !Open;
            var left = timeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
            return (left > TimeSpan.Zero && caughtUp.Wait(left, token)) || !Open;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        open = false;
        Peers.TryRemove(pc, out _);
        var id = dc;
        if (id >= 0)
        {
            Channels.TryRemove(id, out _);
            Rtc.DeleteDataChannel(id);
        }
        Rtc.DeletePeerConnection(pc);
        drained.Set();
        caughtUp.Set();
    }

    void Closed()
    {
        if (!open) return;
        open = false;
        drained.Set();
        caughtUp.Set();
        Run(() => closedCallback(this));
    }

    static void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Trace.WriteLine("direct link: " + e.Message); // never into libdatachannel's thread
        }
    }

    static string Str(byte* s) => s is null ? "" : Marshal.PtrToStringUTF8((IntPtr)s) ?? "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnLog(int level, byte* message) => Trace.WriteLine("libdatachannel: " + Str(message));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDescription(int pc, byte* sdp, byte* type, void* ptr)
    {
        if (Peers.TryGetValue(pc, out var link))
        {
            var (s, t) = (Str(sdp), Str(type));
            Run(() => link.description(s, t));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnCandidate(int pc, byte* cand, byte* mid, void* ptr)
    {
        if (Peers.TryGetValue(pc, out var link))
        {
            var c = Str(cand);
            if (c.StartsWith("a=", StringComparison.Ordinal)) c = c[2..]; // as a browser takes it
            var m = Str(mid);
            Run(() => link.candidate(c, m));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnState(int pc, int state, void* ptr)
    {
        if ((state == StateFailed || state == StateClosed) && Peers.TryGetValue(pc, out var link)) link.Closed();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDataChannel(int pc, int dc, void* ptr)
    {
        if (!Peers.TryGetValue(pc, out var link) || link.dc >= 0)
        {
            Rtc.DeleteDataChannel(dc); // one channel per connection
            return;
        }
        link.dc = dc;
        Channels[dc] = link;
        Rtc.SetOpenCallback(dc, &OnOpen);
        Rtc.SetClosedCallback(dc, &OnClosed);
        Rtc.SetMessageCallback(dc, &OnMessage);
        Rtc.SetBufferedAmountLowThreshold(dc, 0);
        Rtc.SetBufferedAmountLowCallback(dc, &OnDrained);
        if (Rtc.IsOpen(dc) != 0) link.open = true; // already open when it arrived
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnOpen(int dc, void* ptr)
    {
        if (Channels.TryGetValue(dc, out var link)) link.open = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnClosed(int dc, void* ptr)
    {
        if (Channels.TryGetValue(dc, out var link)) link.Closed();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnMessage(int dc, byte* message, int size, void* ptr)
    {
        // Text arrives with a negative size (null-terminated); the panel sends nothing binary.
        if (size >= 0 || !Channels.TryGetValue(dc, out var link)) return;
        var s = Str(message);
        Run(() => link.text(link, s));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDrained(int dc, void* ptr)
    {
        if (!Channels.TryGetValue(dc, out var link)) return;
        link.drained.Set();
        Run(() => link.drainedCallback(link));
    }
}

/// <summary>libdatachannel's C API (rtc/rtc.h), linked statically: DirectPInvoke in the project.</summary>
static unsafe partial class Rtc
{
    const string Lib = "datachannel";
    public const int LogWarning = 3;

    /// <summary>rtcConfiguration.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Configuration
    {
        public byte** IceServers;
        public int IceServersCount;
        public byte* ProxyServer;
        public byte* BindAddress;
        public int CertificateType;
        public int IceTransportPolicy;
        public byte EnableIceTcp, EnableIceUdpMux, DisableAutoNegotiation, ForceMediaTransport;
        public ushort PortRangeBegin, PortRangeEnd;
        public int Mtu;
        public int MaxMessageSize;
    }

    /// <summary>rtcSctpSettings: 0 is libdatachannel's default for each.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SctpSettings
    {
        public int RecvBufferSize, SendBufferSize, MaxChunksOnQueue, InitialCongestionWindow, MaxBurst, CongestionControlModule;
        public int DelayedSackTimeMs, MinRetransmitTimeoutMs, MaxRetransmitTimeoutMs, InitialRetransmitTimeoutMs, MaxRetransmitAttempts, HeartbeatIntervalMs;
    }

    [LibraryImport(Lib, EntryPoint = "rtcInitLogger")]
    public static partial void InitLogger(int level, delegate* unmanaged[Cdecl]<int, byte*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetSctpSettings")]
    public static partial int SetSctpSettings(SctpSettings* settings);

    [LibraryImport(Lib, EntryPoint = "rtcCreatePeerConnection")]
    public static partial int CreatePeerConnection(Configuration* config);

    [LibraryImport(Lib, EntryPoint = "rtcDeletePeerConnection")]
    public static partial int DeletePeerConnection(int pc);

    [LibraryImport(Lib, EntryPoint = "rtcSetLocalDescriptionCallback")]
    public static partial int SetLocalDescriptionCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetLocalCandidateCallback")]
    public static partial int SetLocalCandidateCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetStateChangeCallback")]
    public static partial int SetStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetDataChannelCallback")]
    public static partial int SetDataChannelCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetRemoteDescription", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetRemoteDescription(int pc, string sdp, string type);

    [LibraryImport(Lib, EntryPoint = "rtcAddRemoteCandidate", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int AddRemoteCandidate(int pc, string cand, string mid);

    [LibraryImport(Lib, EntryPoint = "rtcGetRemoteMaxMessageSize")]
    public static partial int GetRemoteMaxMessageSize(int pc);

    [LibraryImport(Lib, EntryPoint = "rtcSetOpenCallback")]
    public static partial int SetOpenCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetClosedCallback")]
    public static partial int SetClosedCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetMessageCallback")]
    public static partial int SetMessageCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetBufferedAmountLowCallback")]
    public static partial int SetBufferedAmountLowCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [LibraryImport(Lib, EntryPoint = "rtcSetBufferedAmountLowThreshold")]
    public static partial int SetBufferedAmountLowThreshold(int id, int amount);

    [LibraryImport(Lib, EntryPoint = "rtcSendMessage")]
    public static partial int SendMessage(int id, byte* data, int size);

    [LibraryImport(Lib, EntryPoint = "rtcGetBufferedAmount")]
    public static partial int GetBufferedAmount(int id);

    [LibraryImport(Lib, EntryPoint = "rtcIsOpen")]
    public static partial byte IsOpen(int id);

    [LibraryImport(Lib, EntryPoint = "rtcDeleteDataChannel")]
    public static partial int DeleteDataChannel(int dc);
}
