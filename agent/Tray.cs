using System.Runtime.InteropServices;

namespace Shellbridge;

/// <summary>
/// The notification area icon of an always-on agent (Start with Windows): the window hides there instead
/// of closing, and starts there at sign-in. Clicking the icon opens the window; its menu has Open and Quit.
/// </summary>
static unsafe partial class Tray
{
    public const uint CallbackMessage = 0x8002; // WM_APP + 2
    public const int CommandOpen = 1, CommandQuit = 2;

    const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;

    static bool added;

    /// <summary>Sent to every top-level window when Explorer (re)starts: the icon must be added again.</summary>
    public static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

    public static bool Added => added;

    [StructLayout(LayoutKind.Sequential)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    static NOTIFYICONDATAW Data(IntPtr hwnd) => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = hwnd, uID = 1 };

    static void Copy(string text, char* target, int capacity)
    {
        var span = new Span<char>(target, capacity);
        span.Clear();
        text.AsSpan(0, Math.Min(text.Length, capacity - 1)).CopyTo(span);
    }

    public static void Add(IntPtr hwnd, IntPtr icon, string tip)
    {
        var d = Data(hwnd);
        d.uFlags = NifMessage | NifIcon | NifTip;
        d.uCallbackMessage = CallbackMessage;
        d.hIcon = icon;
        Copy(tip, d.szTip, 128);
        added = Shell_NotifyIconW(NimAdd, &d) || Shell_NotifyIconW(NimModify, &d);
    }

    public static void Remove(IntPtr hwnd)
    {
        if (!added) return;
        var d = Data(hwnd);
        Shell_NotifyIconW(NimDelete, &d);
        added = false;
    }

    /// <summary>A notification from the icon (a toast on Windows 10 and 11).</summary>
    public static void Notify(IntPtr hwnd, string title, string text)
    {
        if (!added) return;
        var d = Data(hwnd);
        d.uFlags = NifInfo;
        d.dwInfoFlags = 0x1; // NIIF_INFO
        Copy(title, d.szInfoTitle, 64);
        Copy(text, d.szInfo, 256);
        Shell_NotifyIconW(NimModify, &d);
    }

    /// <summary>The icon's menu at the pointer; returns the command chosen, or 0.</summary>
    public static int ShowMenu(IntPtr hwnd, bool quit = true)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return 0;
        try
        {
            AppendMenuW(menu, 0, CommandOpen, "Open shellbridge");
            if (quit)
            {
                AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null);
                AppendMenuW(menu, 0, CommandQuit, "Quit (this PC stops being reachable until you sign in again)");
            }
            SetMenuDefaultItem(menu, CommandOpen, 0);
            POINT pt;
            GetCursorPos(&pt);
            SetForegroundWindow(hwnd); // otherwise the menu does not close when you click elsewhere
            var command = TrackPopupMenu(menu, 0x100 | 0x2 /* TPM_RETURNCMD | TPM_RIGHTBUTTON */, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero); // WM_NULL, as the menu documentation asks
            return command;
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X, Y;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NOTIFYICONDATAW* data);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(IntPtr menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(POINT* point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
