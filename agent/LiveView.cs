using System.Buffers.Binary;
using System.Diagnostics;

namespace Shellbridge;

/// <summary>
/// What the live view sends: which monitor (-1: all), how wide, at most how many frames a second, and the H.264
/// bitrate. With <see cref="Auto"/> the bitrate follows the connection between <see cref="LiveStream.MinBitrate"/>
/// and <see cref="MaxBitrate"/>, starting at <see cref="Bitrate"/>, and the width steps down when it is low.
/// </summary>
sealed record StreamSettings(int Monitor, int MaxWidth, int Fps, int Bitrate, bool Auto, int MaxBitrate);

/// <summary>The screen area the live view shows, in physical virtual-desktop pixels.</summary>
sealed record ScreenRegion(int X, int Y, int Width, int Height);

/// <summary>
/// The live view's frames, on a thread of their own. Captures a monitor with Desktop Duplication (GDI for all
/// monitors at once, or when duplication is not available) and sends it as H.264 from <see cref="H264Encoder"/>,
/// one binary message at a time, each only after the relay acknowledged the last. A keyframe when asked to
/// (<see cref="Refresh"/>) or when the settings or size change; after a change of more than a few tiles the same
/// frame is encoded for another second, so the picture sharpens. Without an encoder (Windows N, an error) the
/// live view says why and sends nothing.
/// <para>
/// Auto: the bitrate is the lowest of the cap, the PC's upload and the viewers' download. Upload: per second,
/// the time frames spent waiting for the relay's acknowledgement beyond the shortest wait (the round trip) is
/// time the link was busy; mostly busy means full, so the bitrate drops to 85% of what got through, and mostly
/// idle while the bitrate was used means room, so it rises by 10% a second. Download: the relay's estimate from
/// its viewers' receipts (<see cref="SetRate"/>). The encoder takes a new bitrate as it runs; the width steps down
/// to 1280 or 960 pixels when the bitrate is low, and back up only when there is clearly room (a new encoder, so a keyframe).
/// </para>
/// A message is [type 2, flags, width (u16), height (u16), bitrate in kbit/s (u16)] then the Annex B data; numbers
/// little-endian. Flags: 1 = a keyframe (the message alone gives the whole picture), 2 = Desktop Duplication.
/// </summary>
sealed class LiveStream(Func<StreamSettings> settings, Action<byte[]> send, Func<CancellationToken, bool> waitAck,
    Action<string?> blocked, Action<ScreenRegion> region)
{
    public const byte VideoType = 2;
    public const byte FullFlag = 1, DuplicationFlag = 2;
    public const int MinBitrate = 250_000;
    const int Tile = 64;
    const int SmallChange = 4; // a change of at most this many tiles (a caret, a clock) is not sharpened

    volatile bool refresh;
    volatile int relayRate; // the relay's estimate for its viewers, bits a second (0: none yet)

    /// <summary>The next message must give the whole picture (a viewer joined, or fell behind).</summary>
    public void Refresh() => refresh = true;

    /// <summary>The relay's estimate of what its viewers can take (Auto).</summary>
    public void SetRate(int bitsPerSecond) => relayRate = bitsPerSecond;

    public void Run(CancellationToken token)
    {
        Com.InitializeThread();
        DesktopDuplication? duplication = null;
        var duplicationKey = (Monitor: int.MinValue, Width: 0);
        var duplicationFailed = false;
        H264Encoder? encoder = null;
        StreamSettings? failedFor = null;
        byte[] frame = [], sentFrame = [];
        int fw = 0, fh = 0, sw = 0, sh = 0;
        StreamSettings? sent = null;
        bool[] dirty = [];
        var repeats = 0;
        string? blockedMessage = null;
        var clock = Stopwatch.StartNew();
        var rate = new AutoRate(clock);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var s = settings();
                var started = clock.ElapsedMilliseconds;
                var interval = Math.Max(1, 1000 / s.Fps);
                if (s != rate.Settings) rate.Reset(s);
                var width = s.Auto ? rate.Width(s.MaxWidth, relayRate) : s.MaxWidth;
                var bitrate = s.Auto ? rate.Bitrate(relayRate) : s.Bitrate;

                if (failedFor is not null)
                {
                    if (s == failedFor)
                    {
                        token.WaitHandle.WaitOne(1000);
                        continue;
                    }
                    failedFor = null; // new settings: try again
                    blocked(null);
                }

                // ---- capture
                var captured = false;
                var viaDuplication = false;
                try
                {
                    Desktop.EnsureInteractive();
                    if ((s.Monitor, width) != duplicationKey)
                    {
                        duplication?.Dispose();
                        duplication = null;
                        if (s.Monitor != duplicationKey.Monitor) duplicationFailed = false;
                        duplicationKey = (s.Monitor, width);
                    }
                    if (duplication is null && !duplicationFailed && s.Monitor >= 0)
                    {
                        var monitors = ScreenCapture.Monitors();
                        if (s.Monitor >= monitors.Count) throw new ArgumentException($"There is no monitor {s.Monitor}: this PC has {monitors.Count}.");
                        var m = monitors[s.Monitor];
                        try
                        {
                            duplication = DesktopDuplication.Create(m.X, m.Y, m.Width, m.Height);
                            region(new ScreenRegion(m.X, m.Y, m.Width, m.Height));
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            duplicationFailed = true; // GDI from now on, for this monitor
                            Trace.WriteLine("Desktop Duplication unavailable: " + e.Message);
                        }
                    }
                    if (duplication is not null)
                    {
                        viaDuplication = true;
                        try
                        {
                            // Waits for a change, at most a frame interval; a new duplication hands over the screen at once.
                            captured = duplication.Next(interval, width, ref frame, out var w, out var h);
                            if (captured) (fw, fh) = (w, h);
                        }
                        catch (DuplicationLostException)
                        {
                            duplication.Dispose();
                            duplication = null; // made again next round
                            continue;
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            duplication.Dispose();
                            duplication = null;
                            duplicationFailed = true;
                            Trace.WriteLine("Desktop Duplication failed: " + e.Message);
                            continue;
                        }
                    }
                    else
                    {
                        (fw, fh) = ScreenCapture.CaptureFrame(s.Monitor, width, ref frame, out var r);
                        region(new ScreenRegion(r.X, r.Y, r.Width, r.Height));
                        captured = true;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Locked, a UAC prompt, the sign-in screen: say why, and send a whole picture once it is back.
                    if (e.Message != blockedMessage)
                    {
                        blockedMessage = e.Message;
                        blocked(e.Message);
                    }
                    duplication?.Dispose();
                    duplication = null;
                    sent = null;
                    token.WaitHandle.WaitOne(1000);
                    continue;
                }
                if (blockedMessage is not null)
                {
                    blockedMessage = null;
                    blocked(null);
                }
                if (fw == 0) continue; // nothing captured yet

                // ---- encode
                int ew = fw & ~1, eh = fh & ~1;
                var whole = refresh || sent != s || fw != sw || fh != sh; // new settings come with a new stream: a keyframe
                byte[]? data = null;
                var key = false;
                try
                {
                    var fresh = false;
                    if (encoder is null || encoder.Width != ew || encoder.Height != eh || encoder.Fps != s.Fps)
                    {
                        encoder?.Dispose();
                        encoder = null;
                        encoder = H264Encoder.Create(ew, eh, s.Fps, bitrate);
                        (fresh, whole) = (true, true);
                    }
                    else if (Math.Abs(bitrate - encoder.Bitrate) > encoder.Bitrate / 10 && !encoder.SetBitrate(bitrate)
                        && Math.Abs(bitrate - encoder.Bitrate) > encoder.Bitrate / 4)
                    {
                        // This encoder cannot change its bitrate as it runs: a new one (with a keyframe).
                        encoder.Dispose();
                        encoder = null;
                        encoder = H264Encoder.Create(ew, eh, s.Fps, bitrate);
                        (fresh, whole) = (true, true);
                    }
                    var changedTiles = whole || !captured ? 0 : CountChanged(frame, sentFrame, fw, fh, sw, sh, ref dirty);
                    if (whole || changedTiles > 0)
                    {
                        refresh = false;
                        if (whole && !fresh && !encoder.ForceKeyFrame())
                        {
                            encoder.Dispose();
                            encoder = null;
                            encoder = H264Encoder.Create(ew, eh, s.Fps, bitrate); // a new encoder starts with a keyframe
                        }
                        data = encoder.Encode(frame, fw * 4, out key);
                        if (whole && !key) refresh = true; // no keyframe yet: ask again next round
                        Copy(frame, ref sentFrame, fw, fh);
                        (sw, sh, sent) = (fw, fh, s);
                        repeats = whole || changedTiles > SmallChange ? s.Fps : 0; // a second more of the same frame sharpens it
                    }
                    else if (repeats > 0)
                    {
                        repeats--;
                        data = encoder.Encode(sentFrame, sw * 4, out key);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    encoder?.Dispose();
                    encoder = null;
                    failedFor = s;
                    blocked("This PC cannot encode the live view's video (H.264): " + e.Message);
                    continue;
                }
                if (data is not null)
                {
                    var message = VideoMessage((byte)((viaDuplication ? DuplicationFlag : 0) | (key ? FullFlag : 0)), ew, eh, encoder!.Bitrate, data);
                    var t0 = clock.ElapsedMilliseconds;
                    send(message);
                    waitAck(token); // carries on without it after 10 s
                    rate.Sent(message.Length, clock.ElapsedMilliseconds - t0, encoder.Bitrate);
                }

                // ---- at most Fps frames a second (Desktop Duplication already waited for a change)
                var wait = interval - (int)(clock.ElapsedMilliseconds - started);
                if (wait > 0 && !(viaDuplication && !captured)) token.WaitHandle.WaitOne(wait);
            }
        }
        finally
        {
            encoder?.Dispose();
            duplication?.Dispose();
        }
    }

    /// <summary>
    /// The Auto bitrate and width (see the class): the PC's upload measured from the relay's acknowledgements,
    /// capped by the relay's estimate for its viewers and by the settings' maximum.
    /// </summary>
    sealed class AutoRate(Stopwatch clock)
    {
        public StreamSettings? Settings { get; private set; }
        double uplink;
        long windowStart, busy, bytes, lastDown;
        long minWait = long.MaxValue, minWaitAt;
        int width;
        long lowSince = -1, highSince = -1;

        public void Reset(StreamSettings s)
        {
            var fresh = Settings is null || Settings.Auto != s.Auto || Settings.MaxBitrate != s.MaxBitrate || Settings.MaxWidth != s.MaxWidth;
            Settings = s;
            if (!fresh) return;
            uplink = s.Bitrate;
            width = 0;
            (windowStart, busy, bytes, lowSince, highSince) = (0, 0, 0, -1, -1);
        }

        public int Bitrate(int relay)
        {
            var b = Math.Min(uplink, Settings!.MaxBitrate);
            if (relay > 0) b = Math.Min(b, relay);
            return (int)Math.Max(MinBitrate, b);
        }

        /// <summary>
        /// The width for this bitrate: 960 under 0.7 Mbit/s, 1280 under 1.8, else the maximum; down after 2 s below,
        /// up after 8 s at 1.5 times the step, so a bitrate that wavers around a step does not keep changing the size.
        /// </summary>
        public int Width(int max, int relay)
        {
            var b = Bitrate(relay);
            var want = Math.Min(max, b < 700_000 ? 960 : b < 1_800_000 ? 1280 : max);
            if (width == 0) width = want;
            var now = clock.ElapsedMilliseconds;
            if (want < width)
            {
                if (lowSince < 0) lowSince = now;
                if (now - lowSince >= 2000) width = want;
            }
            else
            {
                lowSince = -1;
            }
            if (want > width && b > (width < 1280 ? 700_000 : 1_800_000) * 1.5)
            {
                if (highSince < 0) highSince = now;
                if (now - highSince >= 8000) width = want;
            }
            else
            {
                highSince = -1;
            }
            return width;
        }

        /// <summary>A message went out: its size, how long the relay took to acknowledge it, the bitrate it was encoded at.</summary>
        public void Sent(int size, long waited, int bitrate)
        {
            var now = clock.ElapsedMilliseconds;
            if (waited < minWait || now - minWaitAt > 10_000)
            {
                minWait = waited; // about the round trip: the shortest wait lately
                minWaitAt = now;
            }
            if (windowStart == 0) windowStart = now;
            busy += Math.Max(0, waited - minWait);
            bytes += size;
            var span = now - windowStart;
            if (span < 1000) return;
            var max = Settings!.MaxBitrate;
            if (busy > span * 6 / 10)
            {
                // Mostly waiting: the upload is full. Below what got through, so the queue drains.
                var through = bytes * 8.0 * 1000 / busy;
                uplink = Math.Clamp(Math.Min(uplink, through * 0.85), MinBitrate, max);
                lastDown = now;
            }
            else if (busy < span * 3 / 10 && bytes * 8.0 * 1000 / span > bitrate * 0.5 && now - lastDown > 3000)
            {
                uplink = Math.Min(max, Math.Max(uplink, bitrate) * 1.1); // room, and the bitrate was used: a little more
            }
            (windowStart, busy, bytes) = (now, 0, 0);
        }
    }

    /// <summary>How many tiles changed since the last frame sent (all of them when the size changed).</summary>
    static int CountChanged(byte[] a, byte[] b, int w, int h, int bw, int bh, ref bool[] dirty)
    {
        int tx = (w + Tile - 1) / Tile, ty = (h + Tile - 1) / Tile;
        if (w != bw || h != bh) return tx * ty;
        if (dirty.Length != tx * ty) dirty = new bool[tx * ty];
        var count = 0;
        for (var j = 0; j < ty; j++)
        {
            int y0 = j * Tile, y1 = Math.Min(h, y0 + Tile);
            for (var i = 0; i < tx; i++)
            {
                int x0 = i * Tile, length = (Math.Min(w, x0 + Tile) - x0) * 4;
                var changed = false;
                for (var y = y0; y < y1 && !changed; y++)
                {
                    var offset = (y * w + x0) * 4;
                    changed = !a.AsSpan(offset, length).SequenceEqual(b.AsSpan(offset, length));
                }
                dirty[j * tx + i] = changed;
                if (changed) count++;
            }
        }
        return count;
    }

    static void Copy(byte[] from, ref byte[] to, int w, int h)
    {
        var length = w * h * 4;
        if (to.Length < length) to = new byte[length];
        from.AsSpan(0, length).CopyTo(to);
    }

    static byte[] VideoMessage(byte flags, int w, int h, int bitrate, byte[] data)
    {
        var message = new byte[8 + data.Length];
        message[0] = VideoType;
        message[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(6), (ushort)Math.Min(65_535, bitrate / 1000));
        data.CopyTo(message, 8);
        return message;
    }
}
