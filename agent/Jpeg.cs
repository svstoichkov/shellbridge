using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// JPEG encoding for the live view, by GDI+ (gdiplus.dll from System32, through its flat API):
/// PNG frames of a busy screen are several times larger.
/// </summary>
static unsafe partial class Jpeg
{
    const int PixelFormat32bppRGB = 0x00022009; // BGRX, the layout of a 32-bit DIB
    static readonly Guid JpegEncoder = new("557cf401-1a04-11d3-9a73-0000f81ef32e");
    static readonly Guid QualityParameter = new("1d5be4b5-fa4a-452d-9cdd-5db35105e7eb");
    static readonly object Gate = new();
    static IntPtr token;

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        public int SuppressBackgroundThread, SuppressExternalCodecs;
    }

    // EncoderParameters holding one EncoderParameter; the array starts at 8 because EncoderParameter holds a pointer.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct EncoderParameters
    {
        [FieldOffset(0)] public uint Count;
        [FieldOffset(8)] public Guid Guid;
        [FieldOffset(24)] public uint NumberOfValues;
        [FieldOffset(28)] public uint Type;
        [FieldOffset(32)] public IntPtr Value;
    }

    /// <summary>Encodes a top-down 32-bit BGRA image (the first width × height × 4 bytes of <paramref name="bgra"/>).</summary>
    public static byte[] EncodeBgra(byte[] bgra, int width, int height, int quality) => EncodeBgra(bgra, width * 4, 0, 0, width, height, quality);

    /// <summary>Encodes the rectangle at x, y of a top-down 32-bit BGRA image whose rows are <paramref name="stride"/> bytes apart.</summary>
    public static byte[] EncodeBgra(byte[] bgra, int stride, int x, int y, int width, int height, int quality)
    {
        if (x < 0 || y < 0 || width < 1 || height < 1 || x * 4 + width * 4 > stride || (long)(y + height - 1) * stride + (x + width) * 4 > bgra.Length)
            throw new ArgumentException("the rectangle is outside the image");
        lock (Gate)
        {
            if (token == IntPtr.Zero)
            {
                var input = new StartupInput { GdiplusVersion = 1 };
                IntPtr t;
                Check(GdiplusStartup(&t, &input, IntPtr.Zero), "GdiplusStartup");
                token = t;
            }
            fixed (byte* bits = bgra)
            {
                IntPtr bitmap;
                Check(GdipCreateBitmapFromScan0(width, height, stride, PixelFormat32bppRGB, (IntPtr)(bits + (long)y * stride + x * 4), &bitmap), "GdipCreateBitmapFromScan0");
                IntPtr stream = IntPtr.Zero;
                try
                {
                    var hr = CreateStreamOnHGlobal(IntPtr.Zero, 1, &stream);
                    if (hr < 0) throw new InvalidOperationException($"CreateStreamOnHGlobal failed (0x{hr:X8})");
                    var q = (uint)Math.Clamp(quality, 1, 100);
                    var encoder = JpegEncoder;
                    var parameters = new EncoderParameters
                    {
                        Count = 1, Guid = QualityParameter, NumberOfValues = 1, Type = 4 /* EncoderParameterValueTypeLong */, Value = (IntPtr)(&q),
                    };
                    Check(GdipSaveImageToStream(bitmap, stream, &encoder, &parameters), "GdipSaveImageToStream");

                    // IStream::Seek(0, STREAM_SEEK_CUR) gives the size written (vtable slot 5).
                    var vtable = *(IntPtr**)stream;
                    ulong size;
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)vtable[5])(stream, 0, 1, &size);
                    if (hr < 0) throw new InvalidOperationException($"IStream::Seek failed (0x{hr:X8})");
                    IntPtr memory;
                    hr = GetHGlobalFromStream(stream, &memory);
                    if (hr < 0) throw new InvalidOperationException($"GetHGlobalFromStream failed (0x{hr:X8})");
                    var data = GlobalLock(memory);
                    if (data == IntPtr.Zero) throw new InvalidOperationException("GlobalLock failed");
                    try
                    {
                        return new ReadOnlySpan<byte>((void*)data, checked((int)size)).ToArray();
                    }
                    finally
                    {
                        GlobalUnlock(memory);
                    }
                }
                finally
                {
                    if (stream != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)stream)[2])(stream); // IUnknown::Release
                    GdipDisposeImage(bitmap);
                }
            }
        }
    }

    static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"{what} failed (GDI+ status {status})");
    }

    [LibraryImport("gdiplus.dll")]
    private static partial int GdiplusStartup(IntPtr* token, StartupInput* input, IntPtr output);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, IntPtr scan0, IntPtr* bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipSaveImageToStream(IntPtr image, IntPtr stream, Guid* clsid, EncoderParameters* parameters);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDisposeImage(IntPtr image);

    [LibraryImport("ole32.dll")]
    private static partial int CreateStreamOnHGlobal(IntPtr hGlobal, int deleteOnRelease, IntPtr* stream);

    [LibraryImport("ole32.dll")]
    private static partial int GetHGlobalFromStream(IntPtr stream, IntPtr* hGlobal);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalLock(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr memory);
}
