using System.Collections.Concurrent;
using System.Text.Json;
using static Shellbridge.Errors;
using static Shellbridge.RequestFields;

namespace Shellbridge;

/// <summary>
/// Files between this PC and the admin panel that controls it, through the relay, a chunk at a time (base64, at most
/// <see cref="MaxChunk"/> bytes), each asked for once the other side has taken the last. Into the PC: file_put names
/// the file and its size, file_chunk carries its bytes, file_end finishes it; it goes onto the Desktop of whoever is
/// signed in, under a free name, written beside it as .partial until complete. Out of it: the files copied here while
/// the helper controls (<see cref="Offer"/>, which LiveViewRequests reports with the copy); file_get opens one by its
/// place in that list, file_next reads on. file_abort ends either. The window lists each file.
/// </summary>
sealed class FileRequests(RelayConnection relay)
{
    /// <summary>The largest file either way, in bytes.</summary>
    public const long MaxFile = 4L << 30;
    const int MaxChunk = 1 << 20;
    const int MaxName = 200;

    readonly ConcurrentDictionary<string, Transfer> transfers = new();
    readonly Lock offerGate = new();
    uint offeredSeq;
    IReadOnlyList<string> offered = [];

    sealed class Transfer(FileStream stream, string path, string name, long size, bool incoming)
    {
        public FileStream Stream { get; } = stream;
        public string Path { get; } = path; // into the PC: the .partial file
        public string Name { get; } = name; // into the PC: the free name it gets once complete
        public long Size { get; } = size;
        public bool Incoming { get; } = incoming;
        public long Done { get; set; }
    }

    /// <summary>The files copied on this PC (clipboard sequence number <paramref name="seq"/>), for file_get; null: none.</summary>
    public void Offer(uint seq, IReadOnlyList<string>? paths)
    {
        lock (offerGate)
        {
            offeredSeq = seq;
            offered = paths ?? [];
        }
    }

    /// <summary>The files of a copy as the panel sees them: name and size, folders only counted.</summary>
    public static (List<(string Name, long Size)> Files, int Folders) ListCopy(IReadOnlyList<string> paths)
    {
        var files = new List<(string, long)>();
        var folders = 0;
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path)) folders++;
                else if (new FileInfo(path) is { Exists: true } f) files.Add((f.Name, f.Length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // not offered
            }
        }
        return (files, folders);
    }

    public async Task HandleAsync(string type, string id, JsonElement m)
    {
        try
        {
            switch (type)
            {
                case "file_put":
                    await PutAsync(id, m);
                    break;
                case "file_chunk":
                    await ChunkAsync(id, m);
                    break;
                case "file_end":
                    await EndAsync(id);
                    break;
                case "file_get":
                    await GetAsync(id, m);
                    break;
                case "file_next":
                    await NextAsync(id);
                    break;
                case "file_abort":
                    Abort(id);
                    break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException
                                     or ArgumentException or KeyNotFoundException)
        {
            Abort(id);
            await relay.TrySend(w =>
            {
                w.WriteString("t", "file_error");
                w.WriteString("id", id);
                w.WriteString("error", e is KeyNotFoundException ? "that transfer is over" : Describe(e));
            });
        }
    }

    /// <summary>The connection or the session ended: every transfer stops, and what was not complete goes.</summary>
    public void AbortAll()
    {
        foreach (var id in transfers.Keys) Abort(id);
    }

    async Task PutAsync(string id, JsonElement m)
    {
        var name = CleanName(m.TryGetProperty("name", out var n) ? n.GetString() : null)
            ?? throw new InvalidOperationException("that is not a file name Windows can use");
        var size = m.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : -1;
        if (size is < 0 or > MaxFile) throw new InvalidOperationException("the file is too large");
        var desktop = (UserSession.Helper ? UserSession.DesktopFolder() : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))
            is { Length: > 0 } d ? d : throw new InvalidOperationException("nobody is signed in on the PC, so it has no desktop to put the file on");
        var final = FreeName(desktop, name);
        var partial = final + ".partial";
        var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        transfers[id] = new Transfer(stream, partial, final, size, incoming: true);
        Ui.Activity($"Your helper is sending a file to your desktop: {System.IO.Path.GetFileName(final)} ({Size(size)})", "");
        await Reply("file_ready", id);
    }

    async Task ChunkAsync(string id, JsonElement m)
    {
        var t = Get(id, incoming: true);
        var bytes = Convert.FromBase64String(m.GetProperty("data").GetString() ?? "");
        if (t.Done + bytes.Length > t.Size) throw new InvalidOperationException("the file came larger than announced");
        await t.Stream.WriteAsync(bytes);
        t.Done += bytes.Length;
        await Reply("file_ack", id);
    }

    async Task EndAsync(string id)
    {
        var t = Get(id, incoming: true);
        if (t.Done != t.Size) throw new InvalidOperationException("the file did not arrive whole");
        await t.Stream.DisposeAsync();
        transfers.TryRemove(id, out _);
        var final = File.Exists(t.Name) ? FreeName(System.IO.Path.GetDirectoryName(t.Name)!, System.IO.Path.GetFileName(t.Name)) : t.Name;
        File.Move(t.Path, final);
        var name = System.IO.Path.GetFileName(final);
        Ui.Activity($"Your helper put a file on your desktop: {name} ({Size(t.Size)})", "");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "file_done");
            w.WriteString("id", id);
            w.WriteString("name", name);
        });
    }

    async Task GetAsync(string id, JsonElement m)
    {
        var seq = m.TryGetProperty("seq", out var s) && s.TryGetUInt32(out var u) ? u : (uint?)null;
        var index = Int(m, "index") ?? -1;
        string path;
        lock (offerGate)
        {
            if (seq != offeredSeq || index < 0 || index >= offered.Count)
                throw new InvalidOperationException("something else was copied on the PC since: copy the file there again");
            path = offered[index];
        }
        var info = new FileInfo(path);
        if (!info.Exists) throw new InvalidOperationException("that file is no longer there");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        var size = stream.Length;
        transfers[id] = new Transfer(stream, path, info.Name, size, incoming: false);
        Ui.Activity($"Your helper is downloading a file copied here: {info.Name} ({Size(size)})", "");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "file_info");
            w.WriteString("id", id);
            w.WriteString("name", info.Name);
            w.WriteNumber("size", size);
        });
    }

    async Task NextAsync(string id)
    {
        var t = Get(id, incoming: false);
        var buffer = new byte[(int)Math.Min(MaxChunk, t.Size - t.Done)];
        var read = await t.Stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read < buffer.Length) throw new IOException("the file got shorter while it was read");
        t.Done += read;
        if (t.Done == t.Size && transfers.TryRemove(id, out _)) await t.Stream.DisposeAsync(); // the relay asks no further
        await relay.TrySend(w =>
        {
            w.WriteString("t", "file_data");
            w.WriteString("id", id);
            w.WriteBase64String("data", buffer);
        });
    }

    void Abort(string id)
    {
        if (!transfers.TryRemove(id, out var t)) return;
        t.Stream.Dispose();
        if (!t.Incoming) return;
        try
        {
            File.Delete(t.Path); // the .partial file
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // left behind, with its .partial name
        }
        Ui.Activity($"A file from your helper did not arrive whole: {System.IO.Path.GetFileName(t.Name)}", "stopped");
    }

    Transfer Get(string id, bool incoming) =>
        transfers.TryGetValue(id, out var t) && t.Incoming == incoming ? t : throw new KeyNotFoundException();

    Task Reply(string type, string id) => relay.TrySend(w =>
    {
        w.WriteString("t", type);
        w.WriteString("id", id);
    });

    /// <summary>A file name Windows takes, from the panel's: no folders, no characters it refuses, no device names.</summary>
    static string? CleanName(string? name)
    {
        if (name is null) return null;
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        name = new string([.. name.Where(c => c >= ' ' && !invalid.Contains(c))]).Trim().TrimEnd('.', ' ');
        if (name.Length == 0) return null;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : "";
        if (extension.Length > 20) (stem, extension) = (name, "");
        if (stem.Length + extension.Length > MaxName) stem = stem[..(MaxName - extension.Length)];
        string[] devices = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (devices.Contains(stem.TrimEnd().ToUpperInvariant())) stem = "_" + stem;
        return stem + extension;
    }

    /// <summary>The name, or "name (2)", "name (3)"… if a file or folder (or its .partial) has it already.</summary>
    static string FreeName(string folder, string name)
    {
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : "";
        for (var i = 1; ; i++)
        {
            var path = System.IO.Path.Combine(folder, i == 1 ? name : $"{stem} ({i}){extension}");
            if (!File.Exists(path) && !Directory.Exists(path) && !File.Exists(path + ".partial")) return path;
        }
    }

    static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
