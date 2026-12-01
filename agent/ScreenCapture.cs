using System.ComponentModel;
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
