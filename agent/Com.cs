using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// Calling COM interfaces without the runtime's COM interop, which native AOT does not have: through each
/// object's vtable, by slot number (the order of the methods in the Windows SDK headers, IUnknown's three first).
/// </summary>
static unsafe partial class Com
{
    public static IntPtr Slot(IntPtr obj, int slot) => (*(IntPtr**)obj)[slot];

    public static void Release(ref IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, 2))(obj);
        obj = IntPtr.Zero;
    }

    public static int QueryInterface(IntPtr obj, Guid iid, out IntPtr result)
    {
        IntPtr p;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(obj, 0))(obj, &iid, &p);
        result = hr >= 0 ? p : IntPtr.Zero;
        return hr;
    }

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new ComCallException(what, hr);
    }

    /// <summary>COM for the calling thread, multithreaded (the live view's own thread).</summary>
    public static void InitializeThread() => CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint flags);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(Guid* clsid, IntPtr outer, uint context, Guid* iid, IntPtr* result);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(IntPtr memory);
}

sealed class ComCallException(string what, int hr) : Exception($"{what} failed (0x{hr:X8})")
{
    public int HResult32 { get; } = hr;
}
