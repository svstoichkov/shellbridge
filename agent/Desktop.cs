using System.Runtime.InteropServices;
using static Shellbridge.Win32;

namespace Shellbridge;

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
