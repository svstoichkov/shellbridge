using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// Desktop Duplication (DXGI 1.2): the GPU's own copy of one monitor, handed over only when something on it
/// changed, so an unchanged screen costs nothing. Cheaper than GDI capture, and it sees what GPU-drawn windows
/// show. Frames are copied to a CPU-readable texture, then scaled and given the cursor like a GDI capture
/// (<see cref="ScreenCapture.ScaleFrame"/>). Any failure to set it up leaves the caller on GDI capture.
/// </summary>
sealed unsafe partial class DesktopDuplication : IDisposable
{
    static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    public const int WaitTimeout = unchecked((int)0x887A0027); // DXGI_ERROR_WAIT_TIMEOUT
    const int AccessLost = unchecked((int)0x887A0026); // DXGI_ERROR_ACCESS_LOST
    const int NotFound = unchecked((int)0x887A0002); // DXGI_ERROR_NOT_FOUND
    const uint FormatB8G8R8A8 = 87; // DXGI_FORMAT_B8G8R8A8_UNORM

    IntPtr device, context, duplication, staging;
    readonly int x, y, width, height;

    [StructLayout(LayoutKind.Sequential)]
    struct OutputDesc
    {
        public fixed char DeviceName[32];
        public Win32.RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DuplicationDesc
    {
        public uint Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
        public uint Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FrameInfo
    {
        public long LastPresentTime, LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced, ProtectedContentMaskedOut;
        public int PointerX, PointerY, PointerVisible;
        public uint TotalMetadataBufferSize, PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MappedSubresource
    {
        public IntPtr Data;
        public uint RowPitch, DepthPitch;
    }

    DesktopDuplication(int x, int y, int width, int height)
    {
        (this.x, this.y, this.width, this.height) = (x, y, width, height);
    }

    /// <summary>Duplicates the monitor at this desktop rectangle; throws, with the reason, when Windows cannot.</summary>
    public static DesktopDuplication Create(int x, int y, int width, int height)
    {
        var d = new DesktopDuplication(x, y, width, height);
        try
        {
            d.Open();
            return d;
        }
        catch
        {
            d.Dispose();
            throw;
        }
    }

    void Open()
    {
        IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
        try
        {
            var iid = IID_IDXGIFactory1;
            Com.Check(CreateDXGIFactory1(&iid, &factory), "CreateDXGIFactory1");
            if (!FindOutput(factory, out adapter, out output)) throw new InvalidOperationException("no DXGI output matches this monitor");
            int level;
            IntPtr dev, ctx;
            Com.Check(D3D11CreateDevice(adapter, 0 /* D3D_DRIVER_TYPE_UNKNOWN */, IntPtr.Zero, 0, IntPtr.Zero, 0, 7 /* D3D11_SDK_VERSION */, &dev, &level, &ctx), "D3D11CreateDevice");
            (device, context) = (dev, ctx);
            Com.Check(Com.QueryInterface(output, IID_IDXGIOutput1, out output1), "IDXGIOutput1");
            IntPtr dup;
            Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Com.Slot(output1, 22))(output1, device, &dup), "DuplicateOutput");
            duplication = dup;
            DuplicationDesc desc;
            ((delegate* unmanaged[Stdcall]<IntPtr, DuplicationDesc*, void>)Com.Slot(duplication, 7))(duplication, &desc);
            if (desc.Format != FormatB8G8R8A8) throw new InvalidOperationException($"the desktop format {desc.Format} is not 32-bit BGRA (HDR?)");
            if (desc.Rotation > 1) throw new InvalidOperationException("the monitor is rotated");
            if (desc.Width != width || desc.Height != height) throw new InvalidOperationException("the duplicated size does not match the monitor");
        }
        finally
        {
            Com.Release(ref output1);
            Com.Release(ref output);
            Com.Release(ref adapter);
            Com.Release(ref factory);
        }
    }

    bool FindOutput(IntPtr factory, out IntPtr adapter, out IntPtr output)
    {
        for (uint a = 0; ; a++)
        {
            IntPtr ad;
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Com.Slot(factory, 7))(factory, a, &ad); // EnumAdapters
            if (hr == NotFound) break;
            Com.Check(hr, "EnumAdapters");
            for (uint o = 0; ; o++)
            {
                IntPtr op;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Com.Slot(ad, 7))(ad, o, &op); // EnumOutputs
                if (hr < 0) break;
                OutputDesc od;
                if (((delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Com.Slot(op, 7))(op, &od) >= 0 // GetDesc
                    && od.DesktopCoordinates.Left == x && od.DesktopCoordinates.Top == y
                    && od.DesktopCoordinates.Width == width && od.DesktopCoordinates.Height == height)
                {
                    (adapter, output) = (ad, op);
                    return true;
                }
                Com.Release(ref op);
            }
            Com.Release(ref ad);
        }
        (adapter, output) = (IntPtr.Zero, IntPtr.Zero);
        return false;
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the screen or the cursor to change; when it did, scales the new
    /// image to at most maxWidth, draws the cursor and copies it into <paramref name="buffer"/> as top-down BGRA.
    /// False when nothing changed. Throws <see cref="DuplicationLostException"/> when the duplication must be
    /// made again (a desktop switch, a mode change, a UAC prompt).
    /// </summary>
    public bool Next(int timeoutMs, int maxWidth, ref byte[] buffer, out int imageWidth, out int imageHeight)
    {
        imageWidth = imageHeight = 0;
        FrameInfo info;
        IntPtr resource;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, FrameInfo*, IntPtr*, int>)Com.Slot(duplication, 8))(duplication, (uint)timeoutMs, &info, &resource);
        if (hr == WaitTimeout) return false;
        if (hr == AccessLost) throw new DuplicationLostException();
        Com.Check(hr, "AcquireNextFrame");
        IntPtr texture = IntPtr.Zero;
        try
        {
            Com.Check(Com.QueryInterface(resource, IID_ID3D11Texture2D, out texture), "ID3D11Texture2D");
            if (staging == IntPtr.Zero)
            {
                Texture2DDesc desc;
                ((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, void>)Com.Slot(texture, 10))(texture, &desc); // GetDesc
                desc.MipLevels = 1;
                desc.ArraySize = 1;
                desc.SampleCount = 1;
                desc.SampleQuality = 0;
                desc.Usage = 3; // D3D11_USAGE_STAGING
                desc.BindFlags = 0;
                desc.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
                desc.MiscFlags = 0;
                IntPtr st;
                Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, IntPtr, IntPtr*, int>)Com.Slot(device, 5))(device, &desc, IntPtr.Zero, &st), "CreateTexture2D");
                staging = st;
            }
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Com.Slot(context, 47))(context, staging, texture); // CopyResource
        }
        finally
        {
            Com.Release(ref texture);
            Com.Release(ref resource);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Com.Slot(duplication, 14))(duplication); // ReleaseFrame
        }

        MappedSubresource mapped;
        Com.Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, MappedSubresource*, int>)Com.Slot(context, 14))(context, staging, 0, 1 /* D3D11_MAP_READ */, 0, &mapped), "Map");
        try
        {
            (imageWidth, imageHeight) = ScreenCapture.ScaleFrame(mapped.Data, (int)mapped.RowPitch, width, height, x, y, maxWidth, ref buffer);
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Com.Slot(context, 15))(context, staging, 0); // Unmap
        }
        return true;
    }

    public void Dispose()
    {
        Com.Release(ref staging);
        Com.Release(ref duplication);
        Com.Release(ref context);
        Com.Release(ref device);
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* iid, IntPtr* factory);

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint levels,
        uint sdkVersion, IntPtr* device, int* featureLevel, IntPtr* context);
}

/// <summary>The duplication stopped (desktop switch, display mode change, UAC prompt): make a new one.</summary>
sealed class DuplicationLostException() : Exception("the desktop duplication was lost");
