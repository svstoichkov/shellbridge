using System.Buffers.Binary;
using System.Diagnostics;

namespace Shellbridge;

/// <summary>
/// What the live view sends: which monitor (-1: all), how wide, at most how many frames a second, and how:
/// JPEG tiles of what changed (at Quality), or H.264 video (at Bitrate bits a second).
/// </summary>
sealed record StreamSettings(int Monitor, int MaxWidth, int Fps, int Quality, bool Video, int Bitrate);

/// <summary>
/// The live view's frames, on a thread of their own. Captures a monitor with Desktop Duplication (GDI for all
/// monitors at once, or when duplication is not available), and sends what changed, one binary message at a
/// time, each only after the relay acknowledged the last:
/// <list type="bullet">
/// <item>Tiles (type 1): JPEGs of the 64-pixel tiles that changed, merged into rectangles; the whole frame when
/// most of it changed, when asked to (<see cref="Refresh"/>) or when the settings or size change. Once the
/// screen has been still for a moment, the tiles that changed are sent again at a higher quality.</item>
/// <item>Video (type 2): H.264 from <see cref="H264Encoder"/>; a keyframe when asked to or when the settings or
/// size change. After a change the same frame is encoded for another second, so the picture sharpens. Without
/// an encoder (Windows N, a failure) the stream carries on as tiles.</item>
/// </list>
/// A message is [type, flags, width (u16), height (u16)] then, for tiles, [count (u16)] and per tile
/// [x, y, width, height (u16 each), length (u32), JPEG], or for video the Annex B data; numbers little-endian.
/// Flags: 1 = the message alone gives the whole picture (a whole frame, a keyframe), 2 = captured by Desktop Duplication.
/// </summary>
sealed class LiveStream(Func<StreamSettings> settings, Action<byte[]> send, Func<CancellationToken, bool> waitAck,
    Action<string?> blocked, Action<ScreenRegion> region, Action<string> note)
{
    public const byte TilesType = 1, VideoType = 2;
    public const byte FullFlag = 1, DuplicationFlag = 2;
    const int Tile = 64;
    const int SettleMs = 400; // still for this long: send the changed tiles again, sharper
    const int RefineQuality = 90;
    const int MaxRects = 16; // more separate changes than this are sent as their bounding rectangle
    const int SmallChange = 4; // video: a change of at most this many tiles (a caret, a clock) is not sharpened

    volatile bool refresh;

    /// <summary>The next message must give the whole picture (a viewer joined, or fell behind).</summary>
    public void Refresh() => refresh = true;

    readonly record struct Rect(int X, int Y, int Width, int Height);

    public void Run(CancellationToken token)
    {
        Com.InitializeThread();
        DesktopDuplication? duplication = null;
        var duplicationMonitor = int.MinValue;
        var duplicationFailed = false;
        H264Encoder? encoder = null;
        var videoFailed = false;
        byte[] frame = [], sentFrame = [];
        int fw = 0, fh = 0, sw = 0, sh = 0;
        StreamSettings? sent = null;
        var sentVideo = false;
        bool[] dirty = [], refine = [];
        var refinePending = false;
        long lastChange = 0;
        var repeats = 0;
        string? blockedMessage = null;
        var clock = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var s = settings();
                var started = clock.ElapsedMilliseconds;
                var interval = Math.Max(1, 1000 / s.Fps);

                // ---- capture
                var captured = false;
                var viaDuplication = false;
                try
                {
                    Desktop.EnsureInteractive();
                    if (s.Monitor != duplicationMonitor)
                    {
                        duplication?.Dispose();
                        duplication = null;
                        duplicationFailed = false;
                        duplicationMonitor = s.Monitor;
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
                            captured = duplication.Next(interval, s.MaxWidth, ref frame, out var w, out var h);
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
                        (fw, fh) = ScreenCapture.CaptureFrame(s.Monitor, s.MaxWidth, ref frame, out var r);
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

                var flags = viaDuplication ? DuplicationFlag : (byte)0;
                var whole = refresh || sent != s || fw != sw || fh != sh || sentVideo != (s.Video && !videoFailed);

                // ---- video
                if (s.Video && !videoFailed)
                {
                    int ew = fw & ~1, eh = fh & ~1;
                    byte[]? data = null;
                    var key = false;
                    try
                    {
                        var fresh = false;
                        if (encoder is null || encoder.Width != ew || encoder.Height != eh || encoder.Fps != s.Fps || encoder.Bitrate != s.Bitrate)
                        {
                            encoder?.Dispose();
                            encoder = null;
                            encoder = H264Encoder.Create(ew, eh, s.Fps, s.Bitrate);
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
                                encoder = H264Encoder.Create(ew, eh, s.Fps, s.Bitrate); // a new encoder starts with a keyframe
                            }
                            data = encoder.Encode(frame, fw * 4, out key);
                            if (whole && !key) refresh = true; // no keyframe yet: ask again next round
                            Copy(frame, ref sentFrame, fw, fh);
                            (sw, sh, sent, sentVideo) = (fw, fh, s, true);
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
                        videoFailed = true;
                        note("Video is not available on this PC (" + e.Message + "), so the live view sends images");
                        continue;
                    }
                    if (data is not null) Send(VideoMessage((byte)(flags | (key ? FullFlag : 0)), ew, eh, data), token);
                }
                // ---- tiles
                else
                {
                    if (encoder is not null)
                    {
                        encoder.Dispose();
                        encoder = null;
                    }
                    int tx = (fw + Tile - 1) / Tile, ty = (fh + Tile - 1) / Tile;
                    if (dirty.Length != tx * ty) dirty = new bool[tx * ty];
                    if (whole)
                    {
                        refresh = false;
                        Send(TilesMessage((byte)(flags | FullFlag), frame, fw, fh, [new Rect(0, 0, fw, fh)], s.Quality), token);
                        Copy(frame, ref sentFrame, fw, fh);
                        (sw, sh, sent, sentVideo) = (fw, fh, s, false);
                        refine = new bool[tx * ty];
                        if (s.Quality < RefineQuality - 5)
                        {
                            Array.Fill(refine, true);
                            refinePending = true;
                        }
                        lastChange = clock.ElapsedMilliseconds;
                    }
                    else if (captured && DirtyTiles(frame, sentFrame, fw, fh, dirty) is var count and > 0)
                    {
                        var rects = Rects(dirty, tx, ty, fw, fh);
                        var full = count * Tile * Tile >= fw * fh * 6 / 10;
                        if (full) rects = [new Rect(0, 0, fw, fh)];
                        Send(TilesMessage((byte)(flags | (full ? FullFlag : 0)), frame, fw, fh, rects, s.Quality), token);
                        Copy(frame, ref sentFrame, fw, fh);
                        if (s.Quality < RefineQuality - 5)
                        {
                            for (var i = 0; i < dirty.Length; i++) refine[i] |= dirty[i];
                            refinePending = true;
                        }
                        lastChange = clock.ElapsedMilliseconds;
                    }
                    else if (refinePending && clock.ElapsedMilliseconds - lastChange >= SettleMs)
                    {
                        refinePending = false;
                        var rects = Rects(refine, tx, ty, sw, sh);
                        Array.Clear(refine);
                        var all = rects.Count == 1 && rects[0] == new Rect(0, 0, sw, sh);
                        if (rects.Count > 0) Send(TilesMessage((byte)(flags | (all ? FullFlag : 0)), sentFrame, sw, sh, rects, RefineQuality), token);
                    }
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

    void Send(byte[] message, CancellationToken token)
    {
        send(message);
        waitAck(token); // carries on without it after 10 s
    }

    /// <summary>How many tiles changed since the last frame sent (all of them when the size changed).</summary>
    static int CountChanged(byte[] a, byte[] b, int w, int h, int bw, int bh, ref bool[] dirty)
    {
        int tiles = ((w + Tile - 1) / Tile) * ((h + Tile - 1) / Tile);
        if (w != bw || h != bh) return tiles;
        if (dirty.Length != tiles) dirty = new bool[tiles];
        return DirtyTiles(a, b, w, h, dirty);
    }

    static void Copy(byte[] from, ref byte[] to, int w, int h)
    {
        var length = w * h * 4;
        if (to.Length < length) to = new byte[length];
        from.AsSpan(0, length).CopyTo(to);
    }

    /// <summary>Marks the tiles in which <paramref name="a"/> and <paramref name="b"/> differ; returns how many.</summary>
    static int DirtyTiles(byte[] a, byte[] b, int w, int h, bool[] dirty)
    {
        int tx = (w + Tile - 1) / Tile, ty = (h + Tile - 1) / Tile, count = 0;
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

    /// <summary>The marked tiles as rectangles: runs along each row of tiles, joined with the same run in the next row.</summary>
    static List<Rect> Rects(bool[] mask, int tx, int ty, int w, int h)
    {
        var rects = new List<Rect>();
        var open = new List<(int X0, int X1, int Y0)>();
        for (var j = 0; j <= ty; j++)
        {
            var next = new List<(int X0, int X1, int Y0)>();
            for (var i = 0; j < ty && i < tx;)
            {
                if (!mask[j * tx + i])
                {
                    i++;
                    continue;
                }
                var start = i;
                while (i < tx && mask[j * tx + i]) i++;
                var k = open.FindIndex(o => o.X0 == start && o.X1 == i);
                if (k >= 0)
                {
                    next.Add(open[k]);
                    open.RemoveAt(k);
                }
                else
                {
                    next.Add((start, i, j));
                }
            }
            foreach (var o in open)
            {
                int x = o.X0 * Tile, y = o.Y0 * Tile;
                rects.Add(new Rect(x, y, Math.Min(w, o.X1 * Tile) - x, Math.Min(h, j * Tile) - y));
            }
            open = next;
        }
        if (rects.Count > MaxRects)
        {
            int x0 = rects.Min(r => r.X), y0 = rects.Min(r => r.Y);
            int x1 = rects.Max(r => r.X + r.Width), y1 = rects.Max(r => r.Y + r.Height);
            rects = [new Rect(x0, y0, x1 - x0, y1 - y0)];
        }
        return rects;
    }

    static byte[] TilesMessage(byte flags, byte[] image, int w, int h, List<Rect> rects, int quality)
    {
        var jpegs = rects.Select(r => Jpeg.EncodeBgra(image, w * 4, r.X, r.Y, r.Width, r.Height, quality)).ToList();
        var message = new byte[8 + jpegs.Sum(j => 12 + j.Length)];
        var span = message.AsSpan();
        span[0] = TilesType;
        span[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], (ushort)rects.Count);
        var o = 8;
        for (var i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            BinaryPrimitives.WriteUInt16LittleEndian(span[o..], (ushort)r.X);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(o + 2)..], (ushort)r.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(o + 4)..], (ushort)r.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(o + 6)..], (ushort)r.Height);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(o + 8)..], (uint)jpegs[i].Length);
            jpegs[i].CopyTo(span[(o + 12)..]);
            o += 12 + jpegs[i].Length;
        }
        return message;
    }

    static byte[] VideoMessage(byte flags, int w, int h, byte[] data)
    {
        var message = new byte[6 + data.Length];
        message[0] = VideoType;
        message[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), (ushort)h);
        data.CopyTo(message, 6);
        return message;
    }
}
