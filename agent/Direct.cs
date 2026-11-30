using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// The direct live view (prototype): a WebRTC connection with the admin panel that watches, made with libdatachannel
/// (linked into the exe, see agent/native) and set up through the relay. The panel offers a data channel; the relay
/// passes the offer here, and this side's answer and candidates back. Once the channel is open and the relay says so
/// (stream_direct), frames go there instead of to the relay, in pieces no larger than the panel takes, each with a
/// first byte that is 1 on a frame's last piece. A frame counts as passed on once libdatachannel's queue for the
/// channel is empty, as the relay acknowledges one: the live view's Auto bitrate then follows this path's capacity.
/// </summary>
sealed unsafe class DirectLink : IDisposable
{
    const int StateFailed = 4, StateClosed = 5;
    const int MaxPiece = 256 * 1024; // what browsers take in one message; the panel's own limit when lower

    static readonly ConcurrentDictionary<int, DirectLink> Peers = new();
    static readonly ConcurrentDictionary<int, DirectLink> Channels = new();
    static int logging;

    readonly int pc;
    readonly Action<string, string> description; // sdp, type
    readonly Action<string, string> candidate; // candidate, mid
    readonly Action closed;
    readonly ManualResetEventSlim drained = new(true);
    volatile int dc = -1;
    volatile bool open;
    int disposed;

    DirectLink(int pc, Action<string, string> description, Action<string, string> candidate, Action closed)
    {
        this.pc = pc;
        this.description = description;
        this.candidate = candidate;
        this.closed = closed;
    }

    /// <summary>The data channel is open: frames can go this way.</summary>
    public bool Open => open && Volatile.Read(ref disposed) == 0;

    /// <summary>Answers the panel's offer; the answer and this side's candidates come through the callbacks.</summary>
    public static DirectLink Create(string offer, IReadOnlyList<string> iceServers,
        Action<string, string> description, Action<string, string> candidate, Action closed)
    {
        if (Interlocked.Exchange(ref logging, 1) == 0) Rtc.InitLogger(Rtc.LogWarning, &OnLog);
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
            var config = new Rtc.Configuration { IceServers = servers, IceServersCount = iceServers.Count };
            var pc = Rtc.CreatePeerConnection(&config); // copies the configuration
            if (pc < 0) throw new InvalidOperationException($"libdatachannel could not make a peer connection ({pc})");
            var link = new DirectLink(pc, description, candidate, closed);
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

    /// <summary>Queues one frame, in pieces; false when the channel is not open (or failed), so it goes to the relay.</summary>
    public bool Send(byte[] message)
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
        if (Rtc.GetBufferedAmount(id) <= 0) drained.Set();
        return true;
    }

    /// <summary>Waits until libdatachannel has handed everything queued to the network (at most 10 s).</summary>
    public bool WaitDrained(CancellationToken token)
    {
        try
        {
            return drained.Wait(TimeSpan.FromSeconds(10), token) || !Open;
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
    }

    void Closed()
    {
        if (!open) return;
        open = false;
        drained.Set();
        Run(closed);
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
    static void OnDrained(int dc, void* ptr)
    {
        if (Channels.TryGetValue(dc, out var link)) link.drained.Set();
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

    [LibraryImport(Lib, EntryPoint = "rtcInitLogger")]
    public static partial void InitLogger(int level, delegate* unmanaged[Cdecl]<int, byte*, void> cb);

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
