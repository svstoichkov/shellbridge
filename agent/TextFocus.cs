using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// While a phone controls the PC: whether the control with keyboard focus takes typing (a text box, a document, a
/// terminal), so the admin panel can open the phone's keyboard. UI Automation is asked every 200 ms on a thread of
/// its own, so an app that hangs delays only this; <c>report</c> gets the first answer and every change.
/// </summary>
sealed unsafe partial class TextFocusWatch(Action<bool> report)
{
    static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    static readonly Guid IID_IUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    const int ControlTypeProperty = 30003, IsKeyboardFocusableProperty = 30009, IsEnabledProperty = 30010,
        IsTextPatternAvailableProperty = 30040, IsValuePatternAvailableProperty = 30043, ValueIsReadOnlyProperty = 30046,
        IsTextEditPatternAvailableProperty = 30149;
    const int EditType = 50004, TextType = 50020, DocumentType = 50030;
    const ushort VtI4 = 3, VtBool = 11;

    [StructLayout(LayoutKind.Sequential)]
    struct Variant
    {
        public ushort Type;
        ushort reserved1, reserved2, reserved3;
        public long Value;
        IntPtr record;
    }

    int generation; // each Start runs one thread, which ends once this moves on

    public void Start()
    {
        lock (this)
        {
            if ((generation & 1) == 1) return; // running
            var g = ++generation;
            new Thread(() => Run(g)) { IsBackground = true, Name = "text focus" }.Start();
        }
    }

    public void Stop()
    {
        lock (this)
        {
            if ((generation & 1) == 1) generation++;
        }
    }

    bool Current(int g) => Volatile.Read(ref generation) == g;

    void Run(int g)
    {
        Com.InitializeThread();
        IntPtr uia = IntPtr.Zero;
        bool? last = null;
        try
        {
            while (Current(g))
            {
                var editable = false;
                try
                {
                    Desktop.EnsureInteractive(); // the service's helper follows the screen showing; a locked PC has no text field
                    if (uia == IntPtr.Zero)
                    {
                        var clsid = CLSID_CUIAutomation;
                        var iid = IID_IUIAutomation;
                        Com.Check(Com.CoCreateInstance(&clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, &iid, &uia), "CoCreateInstance(CUIAutomation)");
                    }
                    editable = FocusedTakesText(uia);
                }
                catch (Exception e) when (e is InvalidOperationException or ComCallException)
                {
                    // no answer counts as no text field
                }
                if (editable != last && Current(g))
                {
                    last = editable;
                    report(editable);
                }
                Thread.Sleep(200);
            }
        }
        finally
        {
            Com.Release(ref uia);
        }
    }

    /// <summary>
    /// Text boxes (Edit) and documents that are not read-only, such as Notepad (a browser's page is a read-only
    /// document); terminals, which are focusable Text with the text pattern (Windows Terminal); anything else that
    /// supports text editing, such as an editable area of a web page.
    /// </summary>
    static bool FocusedTakesText(IntPtr uia)
    {
        IntPtr element;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Com.Slot(uia, 8))(uia, &element) < 0 || element == IntPtr.Zero) // GetFocusedElement
            return false;
        try
        {
            if (Bool(element, IsEnabledProperty) == false) return false;
            if (Bool(element, IsValuePatternAvailableProperty) == true && Bool(element, ValueIsReadOnlyProperty) == true) return false;
            return Int(element, ControlTypeProperty) switch
            {
                EditType => true,
                DocumentType => Bool(element, IsValuePatternAvailableProperty) == true || Bool(element, IsTextEditPatternAvailableProperty) == true,
                TextType => Bool(element, IsKeyboardFocusableProperty) == true && Bool(element, IsTextPatternAvailableProperty) == true,
                _ => Bool(element, IsTextEditPatternAvailableProperty) == true,
            };
        }
        finally
        {
            Com.Release(ref element);
        }
    }

    /// <summary>A property through IUIAutomationElement::GetCurrentPropertyValue; null when the element does not have it.</summary>
    static long? Property(IntPtr element, int id, ushort type)
    {
        Variant v = default;
        if (((delegate* unmanaged[Stdcall]<IntPtr, int, Variant*, int>)Com.Slot(element, 10))(element, id, &v) < 0) return null;
        var value = v.Type == type ? v.Value : (long?)null;
        VariantClear(&v); // an unsupported property comes back as an object to release
        return value;
    }

    static bool? Bool(IntPtr element, int id) => Property(element, id, VtBool) is { } v ? (short)v != 0 : null;

    static int? Int(IntPtr element, int id) => Property(element, id, VtI4) is { } v ? (int)v : null;

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(Variant* variant);
}
