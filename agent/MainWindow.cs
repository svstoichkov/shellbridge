using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static Shellbridge.Win32;

namespace Shellbridge;

enum UiState { Idle, Busy, Ok, Warn, Error, Ended }

/// <summary>Thread-safe front for the window: every call is queued to the UI thread.</summary>
static class Ui
{
    static int nextRow;

    public static void Status(UiState state, string text) => MainWindow.Post(() => MainWindow.SetStatus(state, text));

    public static void Starting() => MainWindow.Post(MainWindow.SetStarting);

    public static void Session(string code, bool fixedCode) => MainWindow.Post(() => MainWindow.SetSession(code, fixedCode));

    /// <summary>Start with Windows is on or off now: the box shows it and can be clicked again.</summary>
    public static void AlwaysOn(bool on) => MainWindow.Post(() => MainWindow.SetAlwaysOn(on));

    /// <summary>Whether the window lives in the notification area: closing hides it there.</summary>
    public static void TrayMode(bool on) => MainWindow.Post(() => MainWindow.SetTrayMode(on));

    public static void Idle(UiState state, string status, string message) => MainWindow.Post(() => MainWindow.SetIdle(state, status, message));

    public static void DisableStart() => MainWindow.Post(MainWindow.DisableStart);

    public static void EnableStart() => MainWindow.Post(MainWindow.EnableStart);

    /// <summary>Back to the window's first state: no session, Start session.</summary>
    public static void Ready() => MainWindow.Post(() => MainWindow.SetIdle(UiState.Idle, "Not started", MainWindow.IdleText));

    /// <summary>Adds an activity row and returns its handle for <see cref="Result"/>.</summary>
    public static int Activity(string text, string result = "")
    {
        var row = Interlocked.Increment(ref nextRow) - 1;
        var time = DateTime.Now.ToString("HH:mm:ss");
        MainWindow.Post(() => MainWindow.AddRow(time, OneLine(text), result));
        return row;
    }

    public static void Result(int row, string result) => MainWindow.Post(() => MainWindow.SetResult(row, result));

    /// <summary>Shows an error whatever the mode, and logs the detail.</summary>
    public static void Fail(string status, string detail)
    {
        MainWindow.Post(() => MainWindow.SetError(status));
        Activity(detail, "error");
    }

    static string OneLine(string s)
    {
        var lines = s.Trim().Split('\n');
        var first = lines[0].TrimEnd('\r');
        if (first.Length > 160) first = first[..159] + "…";
        return lines.Length > 1 ? $"{first}   (+{lines.Length - 1} lines)" : first;
    }
}

/// <summary>
/// The agent's window, plain Win32 so it stays inside the native AOT exe: a header with
/// the status, session code and PC, the activity list, and an End session button.
/// </summary>
static unsafe class MainWindow
{
    const string ClassName = "ShellbridgeWindow";
    const uint WmAppDrain = 0x8001;
    const int IdList = 101, IdButton = 102, IdAlwaysOn = 103;

    // Window messages and styles
    const uint WM_DESTROY = 0x0002, WM_SIZE = 0x0005, WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_ERASEBKGND = 0x0014,
        WM_GETMINMAXINFO = 0x0024, WM_SETFONT = 0x0030, WM_COMMAND = 0x0111, WM_DPICHANGED = 0x02E0;
    const uint WS_OVERLAPPEDWINDOW = 0x00CF0000, WS_CLIPCHILDREN = 0x02000000, WS_CHILD = 0x40000000,
        WS_VISIBLE = 0x10000000, WS_TABSTOP = 0x00010000;
    const uint LVS_REPORT = 0x0001, LVS_SINGLESEL = 0x0004, LVS_NOSORTHEADER = 0x8000;
    const uint LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036, LVM_INSERTCOLUMNW = 0x1061, LVM_INSERTITEMW = 0x104D,
        LVM_SETITEMTEXTW = 0x1074, LVM_ENSUREVISIBLE = 0x1013, LVM_SETCOLUMNWIDTH = 0x101E;
    const uint LVS_EX_FULLROWSELECT = 0x20, LVS_EX_DOUBLEBUFFER = 0x10000;
    const uint DT_LEFT = 0, DT_RIGHT = 2, DT_SINGLELINE = 0x20, DT_WORDBREAK = 0x10, DT_NOPREFIX = 0x800,
        DT_END_ELLIPSIS = 0x8000, DT_VCENTER = 4;

    // Windows 11 light palette (COLORREF is 0x00BBGGRR)
    const uint White = 0xFFFFFF, HeaderBg = 0xF3F3F3, Divider = 0xE5E5E5, TextPrimary = 0x1A1A1A,
        TextSecondary = 0x5F5F5F, TextTertiary = 0x8A8A8A, Green = 0x0F7B0F, Amber = 0x005D9D, Red = 0x1C2BC4,
        Accent = 0xB85F00, Gray = 0x8A8A8A;

    public const string IdleText =
        "Press Start session when your helper asks for it. You will get a session code to give them; they cannot connect without it, and nothing happens until you start.";
    const string ConnectingText = "Connecting to the server… Your session code will appear here.";
    const string AlwaysOnText =
        "This PC is always reachable: shellbridge runs as a Windows service from the moment the PC starts and keeps this session on, with this code, so your helper can connect at any time, also before anyone signs in. With it they can see this screen (the sign-in screen, the lock screen and administrator prompts too), use the mouse and keyboard, press Ctrl+Alt+Del and run commands. Everything they do is listed below. Closing this window keeps shellbridge running in the notification area; untick Start with Windows to turn this off.";
    const string ConfirmAlwaysOn =
        "Make this PC always reachable?\n\nshellbridge will be installed as a Windows service that starts with the PC, before anyone signs in, and keeps a session on with a code that stays the same. Your helper can then connect with that code at any time, without asking you first: see the screen, including the sign-in screen, the lock screen and administrator prompts, use the mouse and keyboard, press Ctrl+Alt+Del, and run commands as you (or, when nobody is signed in, as the system).\n\nUntick Start with Windows to turn it off: the service is removed and the code stops working.";
    const string ActiveText =
        "Give your helper this session code. With it they can see this screen, use the mouse and keyboard, and run commands while the session is on. Everything they do is listed below. Press End session to stop; it also ends by itself after an hour without activity.";

    /// <summary>Set by Program: what the Start session and End session button does. Run off the UI thread.</summary>
    public static Action? StartRequested, EndRequested;

    /// <summary>Set by Program: turns Start with Windows on (true) or off. Run off the UI thread.</summary>
    public static Action<bool>? AlwaysOnRequested;

    static readonly ConcurrentQueue<Action> Queue = new();
    static IntPtr hwnd, list, button, alwaysOn, instance, trayIcon;
    static bool trayMode, trayNotified;
    static IntPtr fontTitle, fontCode, fontBody, fontBodyBold, fontSmall, fontLabel;
    static uint dpi = 96;
    static SystemInfo info = null!;
    static UiState state = UiState.Idle;
    static string status = "Not started", code = "", explanation = IdleText;
    static int rows;
    static bool active;

    /// <summary>The window, which owns the text the helper pastes onto the clipboard (<see cref="Clipboard"/>).</summary>
    public static IntPtr Handle => hwnd;

    /// <param name="startHidden">Started with Windows: only the notification area icon shows.</param>
    public static void Create(SystemInfo systemInfo, bool trayMode = false, bool startHidden = false)
    {
        info = systemInfo;
        instance = GetModuleHandleW(IntPtr.Zero);

        var icc = new INITCOMMONCONTROLSEX { dwSize = (uint)sizeof(INITCOMMONCONTROLSEX), dwICC = 0x1 | 0x4000 };
        InitCommonControlsEx(&icc);

        // The app icon is resource 32512 (ApplicationIcon); fall back to the stock one.
        var icon = LoadImageW(instance, 32512, 1, 0, 0, 0x40 | 0x8000);
        if (icon == IntPtr.Zero) icon = LoadImageW(IntPtr.Zero, 32512, 1, 0, 0, 0x40 | 0x8000);
        var iconSmall = LoadImageW(instance, 32512, 1, 16, 16, 0x8000);
        trayIcon = LoadImageW(instance, 32512, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0); // SM_CXSMICON, SM_CYSMICON
        if (trayIcon == IntPtr.Zero) trayIcon = iconSmall != IntPtr.Zero ? iconSmall : icon;
        fixed (char* cls = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = 0x0001 | 0x0002, // CS_VREDRAW | CS_HREDRAW
                lpfnWndProc = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WndProc,
                hInstance = instance,
                hIcon = icon,
                hIconSm = iconSmall != IntPtr.Zero ? iconSmall : icon,
                hCursor = LoadCursorW(IntPtr.Zero, 32512),
                lpszClassName = (IntPtr)cls,
            };
            RegisterClassExW(&wc);
        }

        hwnd = CreateWindowExW(0, ClassName, "Remote support", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            unchecked((int)0x80000000), unchecked((int)0x80000000), 600, 600, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (UserSession.Helper)
        {
            // The helper runs as SYSTEM, so Windows drops messages from the person's programs to this window (UIPI);
            // let through only Explorer's notification area messages and the request to show it.
            foreach (var m in new[] { Tray.CallbackMessage, Tray.TaskbarCreated, Shellbridge.AlwaysOn.ShowMessage })
                if (m != 0) ChangeWindowMessageFilterEx(hwnd, m, 1 /* MSGFLT_ALLOW */, IntPtr.Zero);
        }
        dpi = Math.Max(96, GetDpiForWindow(hwnd));
        CreateFonts();

        list = CreateWindowExW(0, "SysListView32", "", WS_CHILD | WS_VISIBLE | WS_TABSTOP | LVS_REPORT | LVS_SINGLESEL | LVS_NOSORTHEADER,
            0, 0, 10, 10, hwnd, IdList, instance, IntPtr.Zero);
        SetWindowTheme(list, "Explorer", null);
        SendMessageW(list, LVM_SETEXTENDEDLISTVIEWSTYLE, IntPtr.Zero, (IntPtr)(LVS_EX_FULLROWSELECT | LVS_EX_DOUBLEBUFFER));
        AddColumn(0, "Time", 76);
        AddColumn(1, "Activity", 300);
        AddColumn(2, "Result", 150);

        button = CreateWindowExW(0, "BUTTON", "Start session", WS_CHILD | WS_VISIBLE | WS_TABSTOP | 0x1 /* BS_DEFPUSHBUTTON */,
            0, 0, 10, 10, hwnd, IdButton, instance, IntPtr.Zero);
        // A plain BS_CHECKBOX: its tick changes only once Start with Windows really changed.
        alwaysOn = CreateWindowExW(0, "BUTTON", Environment.IsPrivilegedProcess ? "Start with Windows" : "Start with Windows (needs administrator)",
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | 0x2 /* BS_CHECKBOX */, 0, 0, 10, 10, hwnd, IdAlwaysOn, instance, IntPtr.Zero);
        SetAlwaysOn(Shellbridge.AlwaysOn.Code is not null);
        ApplyFonts();
        PlaceWindow();
        SetTrayMode(trayMode);
        if (startHidden && trayMode) return; // in the notification area until someone opens it
        ShowWindow(hwnd, 1);
        SetForegroundWindow(hwnd);
        SetFocus(button);
    }

    public static int Run()
    {
        MSG msg;
        while (GetMessageW(&msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (IsDialogMessageW(hwnd, &msg)) continue; // Tab and Enter on the button
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        return 0;
    }

    public static void Post(Action action)
    {
        Queue.Enqueue(action);
        PostMessageW(hwnd, WmAppDrain, IntPtr.Zero, IntPtr.Zero);
    }

    // ---------------------------------------------------------------- state (UI thread)

    /// <summary>Connection status while a session is on; ignored once it has ended.</summary>
    public static void SetStatus(UiState s, string text)
    {
        if (!active) return;
        state = s;
        status = text;
        SetWindowTextW(hwnd, code.Length > 0 ? $"Remote support — {code}" : $"Remote support — {text.TrimEnd('…')}");
        Invalidate();
    }

    public static void SetError(string text)
    {
        state = UiState.Error;
        status = text;
        Invalidate();
    }

    public static void SetStarting()
    {
        active = true;
        code = "";
        state = UiState.Busy;
        status = "Starting…";
        explanation = ConnectingText;
        SetWindowTextW(button, "End session");
        SetWindowTextW(hwnd, "Remote support — starting");
        Layout();
        Invalidate();
    }

    public static void SetSession(string sessionCode, bool fixedCode)
    {
        if (!active) return;
        code = sessionCode;
        explanation = fixedCode ? AlwaysOnText : ActiveText;
        Layout();
        SetStatus(UiState.Ok, "Waiting for your helper");
    }

    public static void SetIdle(UiState s, string statusText, string message)
    {
        active = false;
        code = "";
        state = s;
        status = statusText;
        explanation = message;
        SetWindowTextW(button, "Start session");
        SetWindowTextW(hwnd, "Remote support");
        Layout();
        Invalidate();
    }

    public static void DisableStart() => EnableWindow(button, false);

    public static void EnableStart() => EnableWindow(button, true);

    public static void SetTrayMode(bool on)
    {
        trayMode = on;
        if (on) Tray.Add(hwnd, trayIcon, "shellbridge: this PC is always reachable for remote support");
        else Tray.Remove(hwnd);
    }

    /// <summary>Shows the window from the notification area (or from minimised) and brings it to the front.</summary>
    static void Restore()
    {
        ShowWindow(hwnd, 9); // SW_RESTORE
        SetForegroundWindow(hwnd);
        SetFocus(button);
    }

    public static void SetAlwaysOn(bool on)
    {
        SendMessageW(alwaysOn, 0x00F1 /* BM_SETCHECK */, on ? 1 : 0, IntPtr.Zero);
        EnableWindow(alwaysOn, Environment.IsPrivilegedProcess);
    }

    /// <summary>The box was clicked: ticking asks the person first, since it makes the PC reachable without them.</summary>
    static void OnAlwaysOnClicked()
    {
        var on = Shellbridge.AlwaysOn.Code is null;
        if (on && MessageBoxW(hwnd, ConfirmAlwaysOn, "Start with Windows", 0x4 | 0x30 | 0x100 /* MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 */) != 6 /* IDYES */)
            return;
        EnableWindow(alwaysOn, false);
        var act = AlwaysOnRequested;
        if (act is not null) Task.Run(() => act(on));
    }

    public static void AddRow(string time, string text, string result)
    {
        var index = rows++;
        fixed (char* t = time)
        {
            var item = new LVITEMW { mask = 1, iItem = index, pszText = (IntPtr)t };
            SendMessageW(list, LVM_INSERTITEMW, IntPtr.Zero, (IntPtr)(&item));
        }
        SetCell(index, 1, text);
        SetCell(index, 2, result);
        SendMessageW(list, LVM_ENSUREVISIBLE, index, IntPtr.Zero);
    }

    public static void SetResult(int row, string result)
    {
        if (row >= 0 && row < rows) SetCell(row, 2, result);
    }

    // ---------------------------------------------------------------- window procedure

    [UnmanagedCallersOnly]
    static IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == Shellbridge.AlwaysOn.ShowMessage && msg != 0)
            {
                if (trayMode) Restore(); // another copy was started: the always-on one shows itself instead
                return IntPtr.Zero;
            }
            if (msg == Tray.TaskbarCreated && msg != 0 && trayMode)
            {
                Tray.Add(h, trayIcon, "shellbridge: this PC is always reachable for remote support"); // Explorer restarted
                return IntPtr.Zero;
            }
            switch (msg)
            {
                case Tray.CallbackMessage:
                    var mouse = (uint)((long)lParam & 0xFFFF);
                    if (mouse is 0x0202 or 0x0203) // WM_LBUTTONUP, WM_LBUTTONDBLCLK
                    {
                        Restore();
                    }
                    else if (mouse == 0x0205) // WM_RBUTTONUP
                    {
                        var command = Tray.ShowMenu(h, quit: !UserSession.Helper); // the service would start the helper again
                        if (command == Tray.CommandOpen) Restore();
                        else if (command == Tray.CommandQuit) DestroyWindow(h);
                    }
                    return IntPtr.Zero;
                case WmAppDrain:
                    while (Queue.TryDequeue(out var action)) action();
                    return IntPtr.Zero;
                case WM_PAINT:
                    Paint(h);
                    return IntPtr.Zero;
                case WM_ERASEBKGND:
                    return 1;
                case WM_SIZE:
                    Layout();
                    Invalidate();
                    return IntPtr.Zero;
                case WM_GETMINMAXINFO:
                    var mmi = (MINMAXINFO*)lParam;
                    mmi->MinTrackSize = new POINT { X = S(460), Y = S(480) };
                    return IntPtr.Zero;
                case WM_DPICHANGED:
                    dpi = (uint)((long)wParam >> 16) & 0xFFFF;
                    var r = (RECT*)lParam;
                    CreateFonts();
                    ApplyFonts();
                    SetWindowPos(h, IntPtr.Zero, r->Left, r->Top, r->Width, r->Height, 0x0004 | 0x0010);
                    Layout();
                    Invalidate();
                    return IntPtr.Zero;
                case WM_COMMAND:
                    if (((long)wParam & 0xFFFF) == IdButton)
                    {
                        // Starting connects and ending stops PowerShell: neither runs on the UI thread.
                        var act = active ? EndRequested : StartRequested;
                        if (act is not null) Task.Run(act);
                    }
                    else if (((long)wParam & 0xFFFF) == IdAlwaysOn)
                    {
                        OnAlwaysOnClicked();
                    }
                    return IntPtr.Zero;
                case 0x0138: // WM_CTLCOLORSTATIC: the check box on the white footer
                    SetBkMode(wParam, 1);
                    return GetStockObject(0); // WHITE_BRUSH
                case WM_CLOSE:
                    if (trayMode && Tray.Added)
                    {
                        // Always on: closing hides the window; the icon's menu quits.
                        ShowWindow(h, 0); // SW_HIDE
                        if (!trayNotified)
                        {
                            trayNotified = true;
                            Tray.Notify(h, "shellbridge is still running",
                                "This PC stays reachable for your helper. Click the shellbridge icon here to open it; untick Start with Windows to turn this off.");
                        }
                        return IntPtr.Zero;
                    }
                    DestroyWindow(h);
                    return IntPtr.Zero;
                case WM_DESTROY:
                    Tray.Remove(h);
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch
        {
            // Never let an exception cross into user32.
        }
        return DefWindowProcW(h, msg, wParam, lParam);
    }

    // ---------------------------------------------------------------- layout and painting

    static int S(int dip) => (int)Math.Round(dip * dpi / 96.0);

    static int HeaderHeight = 176;

    static RECT ListRect(RECT client) =>
        new(S(24), HeaderHeight + S(44), client.Right - S(24), client.Bottom - S(64));

    /// <summary>The header grows with the explanation text, so it never gets cut off.</summary>
    static int MeasureHeader(RECT client)
    {
        var hdc = GetDC(hwnd);
        var old = SelectObject(hdc, fontBody);
        var r = new RECT(0, 0, Math.Max(S(120), client.Right - S(56)), 0);
        DrawTextW(hdc, explanation, explanation.Length, &r, DT_LEFT | DT_WORDBREAK | DT_NOPREFIX | 0x400 /* DT_CALCRECT */);
        SelectObject(hdc, old);
        ReleaseDC(hwnd, hdc);
        return S(116) + r.Height + S(18);
    }

    static void Layout()
    {
        RECT rc;
        GetClientRect(hwnd, &rc);
        HeaderHeight = MeasureHeader(rc);
        var lr = ListRect(rc);
        // The list sits inside a 1 px frame painted by the parent.
        SetWindowPos(list, IntPtr.Zero, lr.Left + 1, lr.Top + 1, Math.Max(10, lr.Width - 2), Math.Max(10, lr.Height - 2), 0x0004);
        var bw = S(128);
        var bh = S(34);
        SetWindowPos(button, IntPtr.Zero, rc.Right - S(24) - bw, rc.Bottom - S(16) - bh, bw, bh, 0x0004);
        SetWindowPos(alwaysOn, IntPtr.Zero, S(24), rc.Bottom - S(16) - bh, Math.Max(S(60), rc.Right - S(24) - bw - S(130) - S(24)), bh, 0x0004);
        var time = S(76);
        var result = S(150);
        var activity = Math.Max(S(120), lr.Width - 2 - time - result - GetSystemMetrics(2) /* SM_CXVSCROLL */ - S(4));
        SendMessageW(list, LVM_SETCOLUMNWIDTH, 0, time);
        SendMessageW(list, LVM_SETCOLUMNWIDTH, 1, activity);
        SendMessageW(list, LVM_SETCOLUMNWIDTH, 2, result);
    }

    static void Paint(IntPtr h)
    {
        PAINTSTRUCT ps;
        var hdc = BeginPaint(h, &ps);
        RECT rc;
        GetClientRect(h, &rc);
        var mem = CreateCompatibleDC(hdc);
        var bmp = CreateCompatibleBitmap(hdc, Math.Max(1, rc.Width), Math.Max(1, rc.Height));
        var oldBmp = SelectObject(mem, bmp);
        SetBkMode(mem, 1); // TRANSPARENT

        Fill(mem, rc, White);
        var header = new RECT(0, 0, rc.Right, HeaderHeight);
        Fill(mem, header, HeaderBg);
        Fill(mem, new RECT(0, header.Bottom, rc.Right, header.Bottom + 1), Divider);

        var left = S(28);
        var right = rc.Right - S(28);

        Text(mem, "Remote support", fontTitle, TextPrimary, new RECT(left, S(20), right - S(170), S(52)), DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

        // Status light and text
        var color = state switch
        {
            UiState.Ok => Green,
            UiState.Warn => Amber,
            UiState.Error => Red,
            UiState.Ended or UiState.Idle => Gray,
            _ => Accent,
        };
        var d = S(10);
        var cy = S(66);
        Dot(mem, left, cy - d / 2, d, color);
        Text(mem, status, fontBodyBold, color, new RECT(left + d + S(8), cy - S(12), right - S(170), cy + S(12)), DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

        // Session code, top right
        if (code.Length > 0)
        {
            Text(mem, "SESSION CODE", fontLabel, TextSecondary, new RECT(right - S(200), S(22), right, S(40)), DT_RIGHT | DT_SINGLELINE);
            Text(mem, code, fontCode, TextPrimary, new RECT(right - S(220), S(38), right, S(76)), DT_RIGHT | DT_SINGLELINE);
        }

        var who = $"{info.Host}  ·  {info.User}  ·  {(info.Elevated ? "administrator" : "not administrator")}";
        Text(mem, who, fontSmall, TextSecondary, new RECT(left, S(88), right, S(108)), DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        Text(mem, explanation, fontBody, TextPrimary, new RECT(left, S(116), right, header.Bottom - S(10)), DT_LEFT | DT_WORDBREAK);

        Text(mem, "Activity", fontBodyBold, TextPrimary, new RECT(S(24), header.Bottom + S(14), right, header.Bottom + S(38)), DT_LEFT | DT_SINGLELINE);

        var lr = ListRect(rc);
        Fill(mem, lr, Divider); // frame; the list covers the inside

        // The version sits between the Start with Windows box and the button.
        Text(mem, $"shellbridge {Program.Version}", fontSmall, TextTertiary,
            new RECT(rc.Right - S(24) - S(128) - S(130), rc.Bottom - S(50), rc.Right - S(24) - S(128) - S(14), rc.Bottom - S(16)), DT_RIGHT | DT_SINGLELINE | DT_VCENTER);

        BitBlt(hdc, 0, 0, rc.Width, rc.Height, mem, 0, 0, 0x00CC0020);
        SelectObject(mem, oldBmp);
        DeleteObject(bmp);
        DeleteDC(mem);
        EndPaint(h, &ps);
    }

    static void Fill(IntPtr hdc, RECT r, uint color)
    {
        var brush = CreateSolidBrush(color);
        FillRect(hdc, &r, brush);
        DeleteObject(brush);
    }

    static void Dot(IntPtr hdc, int x, int y, int size, uint color)
    {
        var brush = CreateSolidBrush(color);
        var oldBrush = SelectObject(hdc, brush);
        var oldPen = SelectObject(hdc, GetStockObject(8)); // NULL_PEN
        Ellipse(hdc, x, y, x + size + 1, y + size + 1);
        SelectObject(hdc, oldPen);
        SelectObject(hdc, oldBrush);
        DeleteObject(brush);
    }

    static void Text(IntPtr hdc, string text, IntPtr font, uint color, RECT r, uint format)
    {
        var old = SelectObject(hdc, font);
        SetTextColor(hdc, color);
        DrawTextW(hdc, text, text.Length, &r, format | DT_NOPREFIX);
        SelectObject(hdc, old);
    }

    static void Invalidate() => InvalidateRect(hwnd, null, false);

    // ---------------------------------------------------------------- setup helpers

    static void CreateFonts()
    {
        foreach (var f in new[] { fontTitle, fontCode, fontBody, fontBodyBold, fontSmall, fontLabel })
            if (f != IntPtr.Zero) DeleteObject(f);
        fontTitle = Font(15, 600);
        fontCode = Font(21, 600);
        fontBody = Font(10, 400);
        fontBodyBold = Font(10, 600);
        fontSmall = Font(9, 400);
        fontLabel = Font(7.5, 600);
    }

    static IntPtr Font(double points, int weight) =>
        CreateFontW(-(int)Math.Round(points * dpi / 72.0), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

    static void ApplyFonts()
    {
        SendMessageW(list, WM_SETFONT, fontBody, 1);
        SendMessageW(button, WM_SETFONT, fontBody, 1);
        SendMessageW(alwaysOn, WM_SETFONT, fontBody, 1);
    }

    static void PlaceWindow()
    {
        const uint style = WS_OVERLAPPEDWINDOW;
        var r = new RECT(0, 0, S(600), S(620));
        AdjustWindowRectExForDpi(&r, style, false, 0, dpi);
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfoW(MonitorFromWindow(hwnd, 2), &mi);
        var w = Math.Min(r.Width, mi.rcWork.Width);
        var h = Math.Min(r.Height, mi.rcWork.Height);
        SetWindowPos(hwnd, IntPtr.Zero, mi.rcWork.Left + (mi.rcWork.Width - w) / 2, mi.rcWork.Top + (mi.rcWork.Height - h) / 2, w, h, 0x0004);
        Layout();
    }

    static void AddColumn(int index, string title, int width)
    {
        fixed (char* t = title)
        {
            var col = new LVCOLUMNW { mask = 0x1 | 0x2 | 0x4 | 0x8, cx = S(width), pszText = (IntPtr)t, iSubItem = index };
            SendMessageW(list, LVM_INSERTCOLUMNW, index, (IntPtr)(&col));
        }
    }

    static void SetCell(int row, int column, string text)
    {
        fixed (char* t = text)
        {
            var item = new LVITEMW { mask = 1, iItem = row, iSubItem = column, pszText = (IntPtr)t };
            SendMessageW(list, LVM_SETITEMTEXTW, row, (IntPtr)(&item));
        }
    }
}
