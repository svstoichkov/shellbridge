using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using static Shellbridge.Win32;

namespace Shellbridge;

sealed record MonitorInfo(int X, int Y, int Width, int Height, bool Primary);

sealed record CaptureRequest(int? Monitor, int? X, int? Y, int? Width, int? Height, int MaxWidth);

sealed record Screenshot(byte[] Png, int X, int Y, int Width, int Height, int ImageWidth, int ImageHeight,
    int CursorX, int CursorY, IReadOnlyList<MonitorInfo> Monitors);

/// <summary>
/// Screen capture in physical pixels (the process is per-monitor DPI aware), so screenshot
/// coordinates and input coordinates are the same virtual-desktop pixels.
/// </summary>
static unsafe class ScreenCapture
{
    const uint SrcCopy = 0x00CC0020, CaptureBlt = 0x40000000;

    /// <summary>Widest image sent, whatever maxWidth asks for (the relay caps it too), so replies stay well under its message limit.</summary>
    public const int MaxImageWidth = 4096;

    public static (int X, int Y, int Width, int Height) VirtualScreen() =>
        (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    /// <summary>Monitors, primary first.</summary>
    public static List<MonitorInfo> Monitors()
    {
        var list = new List<MonitorInfo>();
        var handle = GCHandle.Alloc(list);
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, null, &OnMonitor, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return list.OrderByDescending(m => m.Primary).ToList();
    }

    [UnmanagedCallersOnly]
    static int OnMonitor(IntPtr monitor, IntPtr hdc, RECT* clip, IntPtr data)
    {
        var list = (List<MonitorInfo>)GCHandle.FromIntPtr(data).Target!;
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(monitor, &mi))
            list.Add(new MonitorInfo(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height, (mi.dwFlags & 1) != 0));
        return 1;
    }

    public static Screenshot Capture(CaptureRequest req)
    {
        Desktop.EnsureInteractive();
        var monitors = Monitors();
        var (x, y, w, h) = Region(req, monitors);
        return Grab(x, y, w, h, req.MaxWidth, SrcCopy | CaptureBlt, (bits, iw, ih, ci) =>
        {
            var png = Png.EncodeBgra(new ReadOnlySpan<byte>((void*)bits, iw * ih * 4), iw, ih);
            return new Screenshot(png, x, y, w, h, iw, ih, ci.ptScreenPos.X, ci.ptScreenPos.Y, monitors);
        });
    }

    /// <summary>
    /// A live view frame: a monitor (-1: the whole desktop) scaled to at most maxWidth, with the cursor,
    /// as top-down BGRA in <paramref name="buffer"/> (grown as needed). Without CAPTUREBLT: on a composited
    /// desktop it adds nothing here and makes the cursor flicker when captured several times a second.
    /// </summary>
    public static (int Width, int Height) CaptureFrame(int monitor, int maxWidth, ref byte[] buffer, out (int X, int Y, int Width, int Height) region)
    {
        Desktop.EnsureInteractive();
        var (x, y, w, h) = region = Region(new CaptureRequest(monitor, null, null, null, null, maxWidth), Monitors());
        var target = buffer;
        var size = Grab(x, y, w, h, maxWidth, SrcCopy, (bits, iw, ih, _) =>
        {
            var length = iw * ih * 4;
            if (target.Length < length) target = new byte[length];
            new ReadOnlySpan<byte>((void*)bits, length).CopyTo(target);
            return (iw, ih);
        });
        buffer = target;
        return size;
    }

    /// <summary>
    /// A Desktop Duplication image (32-bit BGRA rows <paramref name="pitch"/> bytes apart, of the monitor at x, y)
    /// scaled to at most maxWidth, with the cursor drawn in, into <paramref name="buffer"/> like <see cref="CaptureFrame"/>.
    /// </summary>
    public static (int Width, int Height) ScaleFrame(IntPtr bits, int pitch, int w, int h, int x, int y, int maxWidth, ref byte[] buffer)
    {
        var scale = Math.Min(1.0, Math.Clamp(maxWidth, 64, MaxImageWidth) / (double)w);
        var iw = Math.Max(1, (int)Math.Round(w * scale));
        var ih = Math.Max(1, (int)Math.Round(h * scale));
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = iw, biHeight = -ih, biPlanes = 1, biBitCount = 32 },
        };
        IntPtr dibBits;
        var dib = CreateDIBSection(mem, &bmi, 0, &dibBits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        try
        {
            if (dib == IntPtr.Zero) throw new Win32Exception("could not allocate the frame bitmap");
            var source = new BITMAPINFO
            {
                Header = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = pitch / 4, biHeight = -h, biPlanes = 1, biBitCount = 32 },
            };
            SetStretchBltMode(mem, iw == w && ih == h ? 3 /* COLORONCOLOR */ : 4 /* HALFTONE */);
            SetBrushOrgEx(mem, 0, 0, null);
            if (StretchDIBits(mem, 0, 0, iw, ih, 0, 0, w, h, bits, &source, 0, SrcCopy) == 0) throw new InvalidOperationException("could not scale the frame");
            var ci = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
            if (GetCursorInfo(&ci) && (ci.flags & 1) != 0) DrawCursor(mem, ci, x, y, scale);
            GdiFlush();
            var length = iw * ih * 4;
            if (buffer.Length < length) buffer = new byte[length];
            new ReadOnlySpan<byte>((void*)dibBits, length).CopyTo(buffer);
            return (iw, ih);
        }
        finally
        {
            SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    static (int X, int Y, int Width, int Height) Region(CaptureRequest req, List<MonitorInfo> monitors)
    {
        var (vx, vy, vw, vh) = VirtualScreen();
        if (req.Width is > 0 && req.Height is > 0)
        {
            var x = Math.Clamp(req.X ?? vx, vx, vx + vw - 1);
            var y = Math.Clamp(req.Y ?? vy, vy, vy + vh - 1);
            return (x, y, Math.Min(req.Width.Value, vx + vw - x), Math.Min(req.Height.Value, vy + vh - y));
        }
        if (req.Monitor == -1) return (vx, vy, vw, vh);
        var index = req.Monitor ?? 0;
        if (index < 0 || index >= monitors.Count)
            throw new ArgumentException($"There is no monitor {index}: this PC has {monitors.Count} (0 is the primary; -1 captures all).");
        var m = monitors[index];
        return (m.X, m.Y, m.Width, m.Height);
    }

    delegate T BitsReader<T>(IntPtr bits, int imageWidth, int imageHeight, CURSORINFO cursor);

    /// <summary>Copies a screen region, scaled down to maxWidth, with the cursor drawn in, into a 32-bit top-down DIB and hands its bits to <paramref name="read"/>.</summary>
    static T Grab<T>(int x, int y, int w, int h, int maxWidth, uint rop, BitsReader<T> read)
    {
        var scale = Math.Min(1.0, Math.Clamp(maxWidth, 64, MaxImageWidth) / (double)w);
        var iw = Math.Max(1, (int)Math.Round(w * scale));
        var ih = Math.Max(1, (int)Math.Round(h * scale));

        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = iw, biHeight = -ih, biPlanes = 1, biBitCount = 32,
            },
        };
        IntPtr bits;
        var dib = CreateDIBSection(mem, &bmi, 0, &bits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        try
        {
            if (dib == IntPtr.Zero) throw new Win32Exception("could not allocate the screenshot bitmap");
            bool ok;
            if (iw == w && ih == h)
            {
                ok = BitBlt(mem, 0, 0, w, h, screen, x, y, rop);
            }
            else
            {
                SetStretchBltMode(mem, 4); // HALFTONE
                SetBrushOrgEx(mem, 0, 0, null);
                ok = StretchBlt(mem, 0, 0, iw, ih, screen, x, y, w, h, rop);
            }
            if (!ok) throw new InvalidOperationException("Windows refused the screen capture (the screen may be locked).");

            var ci = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
            var hasCursor = GetCursorInfo(&ci) && (ci.flags & 1) != 0;
            if (hasCursor) DrawCursor(mem, ci, x, y, scale);

            GdiFlush();
            return read(bits, iw, ih, ci);
        }
        finally
        {
            SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    static void DrawCursor(IntPtr hdc, CURSORINFO ci, int x, int y, double scale)
    {
        int hx = 0, hy = 0;
        ICONINFO ii;
        if (GetIconInfo(ci.hCursor, &ii))
        {
            hx = (int)ii.xHotspot;
            hy = (int)ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
        var cx = (int)Math.Round((ci.ptScreenPos.X - x) * scale) - hx;
        var cy = (int)Math.Round((ci.ptScreenPos.Y - y) * scale) - hy;
        DrawIconEx(hdc, cx, cy, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3); // DI_NORMAL
    }
}

/// <summary>Checks that the normal desktop is showing, not the UAC prompt, lock screen or sign-in screen.</summary>
static unsafe class Desktop
{
    public const string SecureMessage =
        "The PC is showing a secure screen (a UAC prompt, the lock screen or the sign-in screen), which cannot be seen or controlled remotely. Ask the person at the PC to deal with it.";

    public const string LockedMessage =
        "The PC is locked: the lock screen is showing. Ask the person at the PC to sign in; the session stays on meanwhile.";

    public static void EnsureInteractive()
    {
        if (UserSession.Helper)
        {
            FollowInput(); // SYSTEM sees and controls the secure screens too
            return;
        }
        // The lock screen runs on the normal desktop, so the desktop check below does not see it.
        if (IsLocked()) throw new InvalidOperationException(LockedMessage);
        var desk = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
        if (desk == IntPtr.Zero) throw new InvalidOperationException(SecureMessage);
        try
        {
            var name = stackalloc char[64];
            uint needed;
            if (GetUserObjectInformationW(desk, 2, name, 128, &needed)) // UOI_NAME
            {
                var s = new string(name);
                if (!s.Equals("Default", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(SecureMessage);
            }
        }
        finally
        {
            CloseDesktop(desk);
        }
    }

    [ThreadStatic] static IntPtr attached;
    [ThreadStatic] static string? attachedName;

    /// <summary>
    /// The service's helper (SYSTEM) moves the calling thread to whichever desktop is showing: the normal one, or
    /// the secure one of the sign-in screen, the lock screen, UAC prompts and Ctrl+Alt+Del, so capture and input
    /// reach it. The threads that call this own no windows (the window has its own thread), as SetThreadDesktop requires.
    /// </summary>
    static void FollowInput()
    {
        var desk = OpenInputDesktop(0, false, 0x10000000 /* GENERIC_ALL */);
        if (desk == IntPtr.Zero) throw new InvalidOperationException("The screen being shown cannot be opened.");
        var name = Name(desk);
        if (attached != IntPtr.Zero && name == attachedName)
        {
            CloseDesktop(desk);
            return;
        }
        if (!SetThreadDesktop(desk))
        {
            CloseDesktop(desk);
            throw new InvalidOperationException("Could not switch to the screen being shown.");
        }
        if (attached != IntPtr.Zero) CloseDesktop(attached);
        (attached, attachedName) = (desk, name);
    }

    static string Name(IntPtr desk)
    {
        var name = stackalloc char[64];
        uint needed;
        return GetUserObjectInformationW(desk, 2 /* UOI_NAME */, name, 128, &needed) ? new string(name) : "";
    }

    /// <summary>Whether this Windows session is locked (WTSSessionInfoEx, SessionFlags 0 = locked).</summary>
    public static bool IsLocked()
    {
        const int WTSSessionInfoEx = 25;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, 0xFFFFFFFF /* this session */, WTSSessionInfoEx, out var buffer, out var bytes))
            return false;
        try
        {
            // WTSINFOEXW: Level (uint), then the WTSINFOEX_LEVEL_W union, 8-byte aligned because
            // WTSINFOEX_LEVEL1_W holds LARGE_INTEGERs: SessionId at 8, SessionState at 12 (0 = WTSActive,
            // which is not "locked"), SessionFlags at 16.
            if (bytes < 20 || Marshal.ReadInt32(buffer, 0) != 1) return false;
            return Marshal.ReadInt32(buffer, 16) == 0; // WTS_SESSIONSTATE_LOCK
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }
}

/// <summary>Minimal PNG encoder: 8-bit RGB, per-row Sub/Up filter, zlib from the BCL.</summary>
static class Png
{
    static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var stride = width * 3;
        var filtered = new byte[(stride + 1) * height];
        var prev = new byte[stride];
        var cur = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var src = bgra.Slice(y * width * 4, width * 4);
            for (int i = 0, o = 0; i < src.Length; i += 4, o += 3)
            {
                cur[o] = src[i + 2];
                cur[o + 1] = src[i + 1];
                cur[o + 2] = src[i];
            }
            // Pick Sub or Up, whichever leaves smaller values (the usual heuristic).
            long sumSub = 0, sumUp = 0;
            for (var i = 0; i < stride; i++)
            {
                int sub = (sbyte)(cur[i] - (i >= 3 ? cur[i - 3] : 0));
                int up = (sbyte)(cur[i] - prev[i]);
                sumSub += sub < 0 ? -sub : sub;
                sumUp += up < 0 ? -up : up;
            }
            var row = y * (stride + 1);
            var useUp = y > 0 && sumUp < sumSub;
            filtered[row] = (byte)(useUp ? 2 : 1);
            for (var i = 0; i < stride; i++)
                filtered[row + 1 + i] = (byte)(cur[i] - (useUp ? prev[i] : (i >= 3 ? cur[i - 3] : 0)));
            (prev, cur) = (cur, prev);
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)width);
        WriteBE(ihdr, 4, (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // truecolor RGB
        Chunk(ms, "IHDR", ihdr);
        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true)) z.Write(filtered);
            Chunk(ms, "IDAT", idat.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    static void Chunk(Stream s, string type, byte[] data)
    {
        var header = new byte[8];
        WriteBE(header, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) header[4 + i] = (byte)type[i];
        s.Write(header);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, header.AsSpan(4, 4)), data) ^ 0xFFFFFFFF;
        var tail = new byte[4];
        WriteBE(tail, 0, crc);
        s.Write(tail);
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    static void WriteBE(byte[] b, int offset, uint v)
    {
        b[offset] = (byte)(v >> 24);
        b[offset + 1] = (byte)(v >> 16);
        b[offset + 2] = (byte)(v >> 8);
        b[offset + 3] = (byte)v;
    }
}
