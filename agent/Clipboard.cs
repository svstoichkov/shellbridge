using System.Runtime.InteropServices;
using System.Text.Json;

namespace Shellbridge;

/// <summary>
/// The PC's clipboard, text only, for live control. The last copy wins: a paste in the admin panel puts the panel's
/// text here before the keys that paste it (<see cref="Set"/>), unless something was copied here since the panel last
/// heard (<see cref="ChangedSince"/>), and while the helper controls, every copy here goes to their panel
/// (<see cref="Watch"/>), with its text if it is text. The window owns what Set puts there, so that runs on the UI thread, which never moves to
/// another desktop as the capture and input threads of the service's helper do; the clipboard belongs to the window
/// station, which the sign-in, lock and UAC screens share; but what a program copies through OLE and hands over only
/// when asked (Explorer's files, Office's text) only processes of the signed-in person see, not the service's helper,
/// which runs as SYSTEM: it then asks a copy of itself started as that person (<see cref="ReadAsSignedIn"/>,
/// <see cref="PrintForHelper"/>). Copies are noticed by the clipboard's sequence number,
/// looked at a few times a second while someone controls: no window message, which UIPI could hold back from the
/// service's helper.
/// </summary>
static partial class Clipboard
{
    /// <summary>The most text that goes either way, in characters.</summary>
    public const int MaxText = 1_000_000;
    const uint CF_UNICODETEXT = 13;
    const uint CF_HDROP = 15;
    const uint GMEM_MOVEABLE = 0x0002;

    static readonly Lock gate = new();
    static CancellationTokenSource? watching;
    static volatile uint ownChange; // the sequence number after our own Set: that change is not sent back
    static volatile uint watchedFrom; // the sequence number when watching began: the panel has heard of nothing after it yet

    /// <summary>Puts text on the clipboard, on the UI thread; waits for it at most 2 s. False if the clipboard stayed busy.</summary>
    public static bool Set(string text)
    {
        var ok = false;
        var done = new ManualResetEventSlim(); // not disposed: after a timeout the UI thread may still set it
        MainWindow.Post(() =>
        {
            ok = SetNow(MainWindow.Handle, text);
            done.Set();
        });
        return done.Wait(2000) && ok;
    }

    /// <summary>
    /// From now on, every copy on this PC goes to <paramref name="copied"/> (on a pool thread): the clipboard's sequence
    /// number, its text (or null), and the files and folders copied in Explorer (or null); null stops it. What is on
    /// the clipboard already stays here.
    /// </summary>
    public static void Watch(Action<uint, string?, IReadOnlyList<string>?>? copied)
    {
        lock (gate)
        {
            watching?.Cancel();
            watching = null;
            if (copied is null) return;
            watchedFrom = GetClipboardSequenceNumber();
            watching = new CancellationTokenSource();
            _ = PollAsync(copied, watchedFrom, watching.Token);
        }
    }

    /// <summary>
    /// Whether something was copied on this PC after <paramref name="known"/>, the last copy the panel heard of (null:
    /// none since watching began). The helper's own paste does not count.
    /// </summary>
    public static bool ChangedSince(uint? known)
    {
        var now = GetClipboardSequenceNumber();
        return now != (known ?? watchedFrom) && now != ownChange;
    }

    static async Task PollAsync(Action<uint, string?, IReadOnlyList<string>?> copied, uint seen, CancellationToken token)
    {
        while (true)
        {
            try
            {
                await Task.Delay(300, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var now = GetClipboardSequenceNumber();
            if (now == seen) continue;
            seen = now;
            if (now == ownChange) continue; // the helper's own paste
            var text = Read();
            if (string.IsNullOrEmpty(text)) text = null;
            IReadOnlyList<string>? files = text is null ? ReadFiles() : null;
            // As SYSTEM even the count of such formats is 0 (only OLE's placeholder shows): ask whenever nothing was found.
            if (text is null && files is null && UserSession.Helper) (text, files) = await ReadAsSignedIn(token);
            if (!token.IsCancellationRequested) copied(now, text, files);
        }
    }

    static unsafe bool SetNow(IntPtr owner, string text)
    {
        if (!Open(owner)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            var memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)(text.Length + 1) * 2);
            if (memory == IntPtr.Zero) return false;
            var p = (char*)GlobalLock(memory);
            if (p == null)
            {
                GlobalFree(memory);
                return false;
            }
            text.AsSpan().CopyTo(new Span<char>(p, text.Length));
            p[text.Length] = '\0';
            GlobalUnlock(memory);
            if (SetClipboardData(CF_UNICODETEXT, memory) != IntPtr.Zero) return true; // the clipboard owns the memory now
            GlobalFree(memory);
            return false;
        }
        finally
        {
            CloseClipboard();
            ownChange = GetClipboardSequenceNumber();
        }
    }

    /// <summary>The clipboard's text, or null (none, or the clipboard stayed busy). Reading needs no owner: any thread.</summary>
    static unsafe string? Read()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT) || !Open(IntPtr.Zero)) return null;
        try
        {
            var memory = GetClipboardData(CF_UNICODETEXT);
            if (memory == IntPtr.Zero) return null;
            var p = (char*)GlobalLock(memory);
            if (p == null) return null;
            try
            {
                var text = new ReadOnlySpan<char>(p, (int)Math.Min((ulong)GlobalSize(memory) / 2, int.MaxValue));
                var end = text.IndexOf('\0');
                return new string(end >= 0 ? text[..end] : text);
            }
            finally
            {
                GlobalUnlock(memory);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// The paths of the files and folders on the clipboard (copied in Explorer: CF_HDROP, a DROPFILES header and then
    /// the paths, each ending in a zero, the list in another), or null.
    /// </summary>
    static unsafe List<string>? ReadFiles()
    {
        if (!IsClipboardFormatAvailable(CF_HDROP) || !Open(IntPtr.Zero)) return null;
        try
        {
            var memory = GetClipboardData(CF_HDROP);
            if (memory == IntPtr.Zero) return null;
            var p = (byte*)GlobalLock(memory);
            if (p == null) return null;
            try
            {
                var size = (long)GlobalSize(memory);
                var offset = *(uint*)p; // DROPFILES.pFiles
                var wide = *(int*)(p + 16) != 0; // DROPFILES.fWide
                if (!wide || offset < 20 || offset >= size) return null;
                var all = new ReadOnlySpan<char>(p + offset, (int)Math.Min((size - offset) / 2, int.MaxValue));
                var paths = new List<string>();
                while (all.Length > 0 && all[0] != '\0')
                {
                    var end = all.IndexOf('\0');
                    if (end < 0) break;
                    paths.Add(new string(all[..end]));
                    all = all[(end + 1)..];
                }
                return paths;
            }
            finally
            {
                GlobalUnlock(memory);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// The service's helper: the clipboard's text and files as the signed-in person sees them, read by this exe started
    /// as them with --read-clipboard (<see cref="PrintForHelper"/>), at most 5 s; (null, null) if that fails.
    /// </summary>
    static async Task<(string?, IReadOnlyList<string>?)> ReadAsSignedIn(CancellationToken cancel)
    {
        var token = UserSession.SignedInToken();
        if (token == IntPtr.Zero || Environment.ProcessPath is not { } exe) return (null, null);
        var environment = UserProcess.Environment(token);
        try
        {
            var started = UserProcess.Create(token, exe, ["--read-clipboard"], null, environment, redirect: true);
            try
            {
                started.Stderr?.Dispose();
                using var output = new FileStream(started.Stdout!, FileAccess.Read);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(5000);
                using var json = new MemoryStream();
                // A reader that hangs (the program that copied does not answer it) would keep the clipboard open for
                // everyone: it is ended, which also ends this read of its output.
                var process = started.Process;
                using (timeout.Token.Register(() => TerminateProcess(process, 1)))
                {
                    await output.CopyToAsync(json, CancellationToken.None);
                }
                if (timeout.IsCancellationRequested) return (null, null);
                using var doc = JsonDocument.Parse(json.ToArray());
                var root = doc.RootElement;
                var text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                List<string>? files = root.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Array
                    ? [.. f.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)]
                    : null;
                return (string.IsNullOrEmpty(text) ? null : text, files is { Count: > 0 } ? files : null);
            }
            finally
            {
                UserSession.CloseHandle(started.Process);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            return (null, null);
        }
        finally
        {
            UserProcess.FreeEnvironment(environment);
            UserSession.CloseHandle(token);
        }
    }

    /// <summary>--read-clipboard: writes the clipboard's text and files as JSON to stdout, for the service's helper.</summary>
    public static int PrintForHelper()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            var text = Read();
            if (!string.IsNullOrEmpty(text) && text.Length <= MaxText) w.WriteString("text", text);
            if (ReadFiles() is { } files)
            {
                w.WriteStartArray("files");
                foreach (var path in files) w.WriteStringValue(path);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(buffer.WrittenSpan);
        return 0;
    }

    /// <summary>Opens the clipboard, which another program may hold open for a moment: tries for about 200 ms.</summary>
    static bool Open(IntPtr owner)
    {
        for (var i = 0; i < 10; i++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetClipboardData(uint format, IntPtr memory);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();


    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial void* GlobalLock(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalFree(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(IntPtr memory);
}
