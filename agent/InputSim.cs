using static Shellbridge.Win32;

namespace Shellbridge;

/// <summary>
/// Mouse and keyboard input through SendInput, in physical virtual-desktop pixels (the same
/// coordinates as screenshots). Input goes to whatever window is in front.
/// </summary>
static unsafe class InputSim
{
    const uint InputMouse = 0, InputKeyboard = 1;
    const uint MouseMove = 0x0001, MouseAbsolute = 0x8000, MouseVirtualDesk = 0x4000, MouseWheel = 0x0800, MouseHWheel = 0x1000;
    const uint KeyExtended = 0x0001, KeyUp = 0x0002, KeyUnicode = 0x0004, KeyScanCode = 0x0008;

    const string BlockedMessage =
        "Windows blocked the input. The window in front is probably running as administrator while shellbridge is not: ask the person to run shellbridge.exe as administrator.";

    public static void Click(int x, int y, string button, int count)
    {
        CheckPoint(x, y);
        var (down, up) = Buttons(button);
        var inputs = new List<INPUT> { MoveTo(x, y) };
        for (var i = 0; i < Math.Clamp(count, 1, 3); i++)
        {
            inputs.Add(Mouse(down));
            inputs.Add(Mouse(up));
        }
        Send(inputs);
    }

    public static void Move(int x, int y)
    {
        CheckPoint(x, y);
        Send([MoveTo(x, y)]);
    }

    /// <summary>Holds the button down from the first point to the last, gliding through each one in between.</summary>
    public static void DragPath(IReadOnlyList<(int X, int Y)> points, string button)
    {
        foreach (var (x, y) in points) CheckPoint(x, y);
        var (down, up) = Buttons(button);
        Send([MoveTo(points[0].X, points[0].Y), Mouse(down)]);
        Thread.Sleep(60);
        for (var i = 1; i < points.Count; i++)
        {
            var (x1, y1) = points[i - 1];
            var (x2, y2) = points[i];
            // About one move per 12 px, so apps see a continuous stroke; at least 4 per segment.
            var steps = Math.Clamp((int)(Math.Sqrt((x2 - x1) * (double)(x2 - x1) + (y2 - y1) * (double)(y2 - y1)) / 12), 4, 60);
            for (var s = 1; s <= steps; s++)
            {
                Send([MoveTo(x1 + (x2 - x1) * s / steps, y1 + (y2 - y1) * s / steps)]);
                Thread.Sleep(6);
            }
        }
        Thread.Sleep(60);
        Send([Mouse(up)]);
    }

    public static void Scroll(int x, int y, int amount, bool horizontal)
    {
        CheckPoint(x, y);
        var wheel = Mouse(horizontal ? MouseHWheel : MouseWheel);
        wheel.mi.mouseData = unchecked((uint)(amount * 120));
        Send([MoveTo(x, y), wheel]);
    }

    public static void Type(string text)
    {
        Desktop.EnsureInteractive();
        var inputs = new List<INPUT>();
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n') { AddKey(inputs, 0x0D); continue; }
            if (ch == '\t') { AddKey(inputs, 0x09); continue; }
            inputs.Add(Key(0, ch, KeyUnicode));
            inputs.Add(Key(0, ch, KeyUnicode | KeyUp));
        }
        // Small batches, so slow apps do not drop characters.
        for (var i = 0; i < inputs.Count; i += 64)
        {
            Send(inputs.GetRange(i, Math.Min(64, inputs.Count - i)));
            Thread.Sleep(8);
        }
    }

    /// <summary>Presses a combination such as "ctrl+s", "alt+f4", "win+r", "enter" or "ctrl+shift+esc".</summary>
    public static string Keys(string combo)
    {
        Desktop.EnsureInteractive();
        var parts = combo.ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("no key given");
        var vks = new List<ushort>();
        foreach (var p in parts)
        {
            if (Names.TryGetValue(p, out var vk)) { vks.Add(vk); continue; }
            if (p.Length == 1)
            {
                var scan = VkKeyScanW(p[0]);
                if (scan == -1) throw new ArgumentException($"no key for '{p}' on this keyboard layout");
                if ((scan & 0x100) != 0 && !vks.Contains(0x10)) vks.Insert(0, 0x10);
                vks.Add((ushort)(scan & 0xFF));
                continue;
            }
            throw new ArgumentException($"unknown key '{p}'. Use names like ctrl, alt, shift, win, enter, esc, tab, space, backspace, delete, home, end, pageup, pagedown, up, down, left, right, f1–f24, or a single character.");
        }
        var inputs = new List<INPUT>();
        foreach (var vk in vks) inputs.Add(KeyVk(vk, false));
        for (var i = vks.Count - 1; i >= 0; i--) inputs.Add(KeyVk(vks[i], true));
        Send(inputs);
        return string.Join("+", parts.Select(p => p.Length == 1 ? p.ToUpperInvariant() : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    // ---------------------------------------------------------------- live control (the admin panel)

    /// <summary>A move to a point, clamped to the desktop.</summary>
    public static INPUT LiveMove(int x, int y)
    {
        var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
        return MoveTo(Math.Clamp(x, vx, vx + vw - 1), Math.Clamp(y, vy, vy + vh - 1));
    }

    /// <summary>A button going down or up; buttons are numbered as in browsers: 0 left, 1 middle, 2 right.</summary>
    public static INPUT LiveButton(int button, bool up) => Mouse(button switch
    {
        1 => up ? 0x0040u : 0x0020u,
        2 => up ? 0x0010u : 0x0008u,
        _ => up ? 0x0004u : 0x0002u,
    });

    /// <summary>Wheel movement in Windows units (120 per notch; positive is away from the user, or right).</summary>
    public static INPUT LiveWheel(int delta, bool horizontal)
    {
        var wheel = Mouse(horizontal ? MouseHWheel : MouseWheel);
        wheel.mi.mouseData = unchecked((uint)delta);
        return wheel;
    }

    /// <summary>A key by its scan code, so the PC's own keyboard layout decides what it types.</summary>
    public static INPUT LiveKey(int scan, bool extended, bool up) =>
        Key(0, (ushort)scan, KeyScanCode | (extended ? KeyExtended : 0) | (up ? KeyUp : 0));

    /// <summary>
    /// Text typed on a phone's keyboard, a character at a time, 15 ms apart: an app that falls behind (Notepad
    /// autocorrecting a word) reads every character-as-itself still waiting as the last one sent, and can take keys
    /// before them. Letters, digits and spaces that need no Shift go as the keys that type them in the window in
    /// front's keyboard layout; everything else as the character itself (KEYEVENTF_UNICODE): capitals (an added
    /// Shift can be read too late), other alphabets, symbols (some are dead keys), emoji. False when Windows blocked some.
    /// </summary>
    public static bool SendLiveText(string text)
    {
        var front = GetForegroundWindow();
        var layout = GetKeyboardLayout(front == IntPtr.Zero ? 0 : GetWindowThreadProcessId(front, out _));
        var capsLock = (GetKeyState(0x14) & 1) != 0;
        var sent = true;
        var one = new List<INPUT>(4);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch < ' ') continue; // Enter and Backspace come as keys
            one.Clear();
            var key = char.IsLetterOrDigit(ch) || ch == ' ' ? VkKeyScanExW(ch, layout) : (short)-1;
            var shift = ((key & 0x100) != 0) ^ (capsLock && char.IsLetter(ch));
            if (key != -1 && (key & 0xFE00) == 0 && !shift)
            {
                var vk = (ushort)(key & 0xFF);
                var scan = (ushort)MapVirtualKeyExW(vk, 0, layout);
                one.Add(Key(vk, scan, 0));
                one.Add(Key(vk, scan, KeyUp));
            }
            else
            {
                one.Add(Key(0, ch, KeyUnicode));
                one.Add(Key(0, ch, KeyUnicode | KeyUp));
                if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) // an emoji's two halves together
                {
                    one.Add(Key(0, text[++i], KeyUnicode));
                    one.Add(Key(0, text[i], KeyUnicode | KeyUp));
                }
            }
            sent &= SendLive(one);
            Thread.Sleep(15);
        }
        return sent;
    }

    /// <summary>Sends live control input; false when Windows blocked some of it (an elevated window, a secure desktop).</summary>
    public static bool SendLive(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return true;
        var array = inputs.ToArray();
        fixed (INPUT* p = array)
        {
            return SendInput((uint)array.Length, p, sizeof(INPUT)) == array.Length;
        }
    }

    // ---------------------------------------------------------------- helpers

    static void CheckPoint(int x, int y)
    {
        Desktop.EnsureInteractive();
        var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
        if (x < vx || y < vy || x >= vx + vw || y >= vy + vh)
            throw new ArgumentException($"{x},{y} is off the screen (the desktop spans {vx},{vy} to {vx + vw - 1},{vy + vh - 1}).");
    }

    static INPUT MoveTo(int x, int y)
    {
        var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
        var input = Mouse(MouseMove | MouseAbsolute | MouseVirtualDesk);
        input.mi.dx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        input.mi.dy = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        return input;
    }

    static INPUT Mouse(uint flags) => new() { type = InputMouse, mi = new MOUSEINPUT { dwFlags = flags } };

    static INPUT Key(ushort vk, ushort scan, uint flags) =>
        new() { type = InputKeyboard, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } };

    static INPUT KeyVk(ushort vk, bool up)
    {
        var flags = (Extended.Contains(vk) ? KeyExtended : 0) | (up ? KeyUp : 0);
        return Key(vk, (ushort)MapVirtualKeyW(vk, 0), flags);
    }

    static void AddKey(List<INPUT> inputs, ushort vk)
    {
        inputs.Add(KeyVk(vk, false));
        inputs.Add(KeyVk(vk, true));
    }

    static (uint Down, uint Up) Buttons(string button) => button switch
    {
        "right" => (0x0008, 0x0010),
        "middle" => (0x0020, 0x0040),
        _ => (0x0002, 0x0004),
    };

    static void Send(IList<INPUT> inputs)
    {
        var array = inputs as INPUT[] ?? inputs.ToArray();
        fixed (INPUT* p = array)
        {
            var sent = SendInput((uint)array.Length, p, sizeof(INPUT));
            if (sent != array.Length) throw new InvalidOperationException(BlockedMessage);
        }
    }

    static readonly HashSet<ushort> Extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5];

    static readonly Dictionary<string, ushort> Names = BuildNames();

    static Dictionary<string, ushort> BuildNames()
    {
        var d = new Dictionary<string, ushort>
        {
            ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
            ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20,
            ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
            ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["capslock"] = 0x14, ["numlock"] = 0x90, ["menu"] = 0x5D, ["apps"] = 0x5D,
            ["plus"] = 0xBB, ["minus"] = 0xBD,
        };
        for (var i = 1; i <= 24; i++) d[$"f{i}"] = (ushort)(0x6F + i);
        return d;
    }
}
