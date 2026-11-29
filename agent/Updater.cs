using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shellbridge;

/// <summary>
/// Automatic updates. When the relay offers a newer shellbridge.exe than this one (its /downloads.json
/// lists it as the version the relay accepts) with a valid signature by the update key built into this
/// exe, the agent downloads it, checks the signature and the version inside the file, puts it in place
/// of this exe and starts it. Only forward: a file older than or equal to this version is never installed.
/// Without a built-in update key there are no automatic updates, so a relay alone can never make a PC run
/// code it did not already trust.
/// </summary>
static class Updater
{
    const int MaxDownloadBytes = 64 * 1024 * 1024;
    const string Manual =
        "This is shellbridge {0}, and the server only accepts the newest version. Download the current shellbridge.exe from your helper and run that instead.";

    const string Waiting =
        "This is shellbridge {0}, and the server now needs a newer version. shellbridge installs it by itself as soon as the server offers it, so you can leave this window open. Or download the current shellbridge.exe from your helper.";

    static readonly object Gate = new();
    static readonly SemaphoreSlim wake = new(0, 1);
    static Uri relay = null!;
    static byte[]? publicKey;
    static string[] commandLine = [];
    static int busy; // 1 while the start-up check runs
    static int installing; // 1 while an update is downloaded and put in place
    static bool waiting; // a refused agent is waiting for the server to offer the new version

    sealed record Offer(string Version, Uri Url, byte[] Signature);

    public static void Configure(Uri relayUri, string updateKey, string[] args)
    {
        relay = relayUri;
        commandLine = args;
        try
        {
            publicKey = string.IsNullOrWhiteSpace(updateKey) ? null : Convert.FromBase64String(updateKey);
        }
        catch (FormatException)
        {
            publicKey = null;
        }
    }

    static bool Enabled => publicKey is not null;

    static Version Own => Version.Parse(Program.Version);

    /// <summary>The relay's HTTP side: https for a wss relay, http for ws, same host and port.</summary>
    static Uri HttpBase => new UriBuilder(relay) { Scheme = relay.Scheme == "wss" ? "https" : "http", Path = "/", Query = "" }.Uri;

    /// <summary>
    /// At start-up, before any session: installs a newer version if the relay offers one. Quiet when there
    /// is none or the relay cannot be reached; a session asked for meanwhile starts again in the new version.
    /// </summary>
    public static async Task CheckAtStartAsync(bool startRequested)
    {
        if (!Enabled || Interlocked.Exchange(ref busy, 1) == 1) return;
        try
        {
            Offer? offer;
            try
            {
                (_, offer) = await FindAsync(TimeSpan.FromSeconds(6));
            }
            catch (Exception e) when (e is not ShellbridgeUpdateException)
            {
                return; // offline, or the relay is down: the session will say so
            }
            if (offer is null) return;
            await InstallAsync(offer, startRequested || Session.IsActive);
        }
        catch (Exception e)
        {
            Ui.Activity("Could not update automatically: " + Describe(e), "failed");
            if (!Session.IsActive) Ui.Ready();
            Ui.EnableStart();
        }
        finally
        {
            Volatile.Write(ref busy, 0);
        }
    }

    /// <summary>
    /// The relay refused this version. The session ends; the agent then installs the version the relay offers,
    /// waiting for it if need be, and starts a new session. Without an update key it asks for the current exe.
    /// </summary>
    public static async Task OnOutdatedAsync(string serverMessage)
    {
        if (!Enabled)
        {
            Session.End(string.Format(Manual, Program.Version), "The server refused this version: " + serverMessage, UiState.Error, "Update needed");
            return;
        }
        Session.End(Updating(null, true), "The server needs a newer shellbridge", UiState.Busy, "Updating…");
        lock (Gate)
        {
            if (waiting)
            {
                Wake(); // already waiting (Start session was pressed): look again now
                return;
            }
            waiting = true;
        }
        try
        {
            await UpdateWhenOfferedAsync();
        }
        finally
        {
            lock (Gate) waiting = false;
        }
    }

    static void Wake()
    {
        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>
    /// Looks until the relay offers the version it accepts, then installs it (and exits); or until the relay
    /// accepts this version again, then starts the session again. A relay may well restart before its new exe
    /// is in place, and an always-on PC has nobody to press a button, so this never gives up: it looks again
    /// after 15 s, then less and less often, up to every 5 minutes, and at once when Start session is pressed.
    /// </summary>
    static async Task UpdateWhenOfferedAsync()
    {
        var delay = TimeSpan.FromSeconds(15);
        string? reported = null;
        while (true)
        {
            string problem;
            try
            {
                var (relayVersion, offer) = await FindAsync(TimeSpan.FromSeconds(15));
                if (offer is not null)
                {
                    await InstallAsync(offer, true); // returns only when the new version did not start
                    return;
                }
                if (relayVersion == Program.Version)
                {
                    Ui.Activity("The server accepts this version again", "");
                    Session.Start();
                    return;
                }
                problem = "the server does not offer the new version yet";
            }
            catch (Exception e)
            {
                problem = Describe(e);
            }
            if (problem != reported)
            {
                Ui.Activity("Waiting for the new version: " + problem, "waiting");
                reported = problem;
            }
            Ui.Idle(UiState.Warn, "Waiting for an update", string.Format(Waiting, Program.Version));
            Ui.EnableStart();
            await wake.WaitAsync(delay);
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 300));
            // Start session was pressed and the server took it: nothing left to wait for. (Refused, it ends
            // the session and wakes this loop instead.)
            if (Session.IsActive) return;
        }
    }

    /// <summary>
    /// While no session is on, nothing connects to the relay, so nothing would tell the agent about a new version:
    /// it looks every <paramref name="interval"/> and installs a newer one, without starting a session.
    /// </summary>
    public static async Task WatchWhileIdleAsync(TimeSpan interval)
    {
        if (!Enabled) return;
        string? reported = null;
        while (true)
        {
            await Task.Delay(interval);
            lock (Gate)
            {
                if (waiting) continue; // a refused agent is already looking
            }
            if (Session.IsActive || Volatile.Read(ref installing) == 1 || Volatile.Read(ref busy) == 1) continue;
            try
            {
                var (_, offer) = await FindAsync(TimeSpan.FromSeconds(15));
                if (offer is null || Session.IsActive) continue;
                await InstallAsync(offer, false); // returns only when the new version did not start
                return;
            }
            catch (Exception e) when (e is ShellbridgeUpdateException)
            {
                if (e.Message != reported) Ui.Activity("Could not update automatically: " + e.Message, "failed");
                reported = e.Message;
                if (!Session.IsActive) Ui.Ready();
                Ui.EnableStart();
            }
            catch (Exception)
            {
                // offline, or the relay is down: look again next time
            }
        }
    }

    /// <summary>After an update: says so, and removes the previous exe once its process has exited.</summary>
    public static void Started(string? updatedFrom)
    {
        if (updatedFrom is not null) Ui.Activity($"Updated from shellbridge {updatedFrom} to {Program.Version}", "done");
        var path = Environment.ProcessPath;
        if (path is null) return;
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var left = 0;
                foreach (var file in Leftovers(path))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception)
                    {
                        left++; // the old process is still exiting
                    }
                }
                if (left == 0) return;
                await Task.Delay(500);
            }
        });
    }

    static IEnumerable<string> Leftovers(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is null) return [];
        var name = Path.GetFileName(path);
        try
        {
            return Directory.GetFiles(dir, name + ".old*").Append(path + ".new").Where(File.Exists).ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    static string Updating(string? version, bool newSession) =>
        $"shellbridge is updating itself{(version is null ? "" : $" to version {version}")}. This window closes and opens again by itself in a moment"
        + (newSession ? ", with a new session and a new session code for your helper." : ".");

    static HttpClient Client(TimeSpan timeout)
    {
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AllowAutoRedirect = false }) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"shellbridge/{Program.Version}");
        return http;
    }

    /// <summary>
    /// The relay's own version (the one it accepts), and the newer version it offers, if any: the exe it lists
    /// as the one it accepts.
    /// </summary>
    static async Task<(string? RelayVersion, Offer? Offer)> FindAsync(TimeSpan timeout)
    {
        using var http = Client(timeout);
        http.MaxResponseContentBufferSize = 1024 * 1024;
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(new Uri(HttpBase, "/downloads.json")));
        var relayVersion = Text(doc.RootElement, "version");
        if (!doc.RootElement.TryGetProperty("downloads", out var list) || list.ValueKind != JsonValueKind.Array) return (relayVersion, null);
        foreach (var d in list.EnumerateArray())
        {
            if (!Text(d, "file").EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            var version = Text(d, "version");
            if (!(d.TryGetProperty("current", out var current) && current.ValueKind == JsonValueKind.True)) return (relayVersion, null); // the relay would refuse it too
            if (!Version.TryParse(version, out var v) || v <= Own) return (relayVersion, null);
            var url = Text(d, "url");
            if (!url.StartsWith('/') || url.StartsWith("//")) throw new ShellbridgeUpdateException("the server lists the download at another address");
            var signature = Text(d, "signature");
            if (signature.Length == 0) throw new ShellbridgeUpdateException($"shellbridge {version} on the server is not signed");
            byte[] sig;
            try
            {
                sig = Convert.FromBase64String(signature);
            }
            catch (FormatException)
            {
                throw new ShellbridgeUpdateException("the server sent a malformed signature");
            }
            return (relayVersion, new Offer(version, new Uri(HttpBase, url), sig));
        }
        return (relayVersion, null);
    }

    /// <summary>
    /// Downloads, checks and installs the offered version, then starts it and exits; throws if anything is wrong.
    /// Returns only when the new version is in place but did not start (the window then says to run it again).
    /// </summary>
    static async Task InstallAsync(Offer offer, bool newSession)
    {
        if (Interlocked.Exchange(ref installing, 1) == 1) throw new ShellbridgeUpdateException("an update is already being installed");
        try
        {
            await InstallOnceAsync(offer, newSession);
        }
        finally
        {
            Volatile.Write(ref installing, 0);
        }
    }

    static async Task InstallOnceAsync(Offer offer, bool newSession)
    {
        if (Session.IsActive) Session.End(Updating(offer.Version, newSession), $"Updating to shellbridge {offer.Version}", UiState.Busy, "Updating…");
        else Ui.Idle(UiState.Busy, "Updating…", Updating(offer.Version, newSession));
        Ui.DisableStart();
        Ui.Activity($"Downloading shellbridge {offer.Version}", "");

        byte[] exe;
        using (var http = Client(TimeSpan.FromMinutes(5)))
        {
            http.MaxResponseContentBufferSize = MaxDownloadBytes;
            exe = await http.GetByteArrayAsync(offer.Url);
        }
        using (var ecdsa = ECDsa.Create())
        {
            ecdsa.ImportSubjectPublicKeyInfo(publicKey!, out _);
            if (!ecdsa.VerifyData(exe, offer.Signature, HashAlgorithmName.SHA256))
                throw new ShellbridgeUpdateException("the download's signature does not match this shellbridge's update key");
        }
        // The signature covers the file, so the version inside it is the one that counts.
        var inside = PeVersion(exe);
        if (inside != offer.Version) throw new ShellbridgeUpdateException($"the download is version {inside ?? "unknown"}, not {offer.Version}");

        var path = Environment.ProcessPath ?? throw new ShellbridgeUpdateException("cannot tell where this exe is");
        Replace(path, exe);
        Ui.Activity($"Installed shellbridge {offer.Version}; restarting", "done");
        try
        {
            Restart(path, newSession);
        }
        catch (Exception e)
        {
            Ui.Activity("The new version did not start: " + Describe(e), "failed");
            Ui.Idle(UiState.Error, "Updated",
                $"shellbridge was updated to version {offer.Version} but could not start again ({Describe(e)}). Close this window and run shellbridge.exe again.");
            return;
        }
        await Task.Delay(300); // lets the window show the last row
        Environment.Exit(0); // the job objects take PowerShell down with this process
    }

    /// <summary>Puts the new exe in place of the running one: a running exe can be renamed, not overwritten.</summary>
    static void Replace(string path, byte[] exe)
    {
        var fresh = path + ".new";
        var old = path + ".old";
        try
        {
            if (File.Exists(fresh)) File.Delete(fresh);
            File.WriteAllBytes(fresh, exe);
            if (File.Exists(old))
            {
                try
                {
                    File.Delete(old);
                }
                catch (Exception)
                {
                    old = $"{path}.old-{Environment.ProcessId}"; // a previous one is still running
                }
            }
            File.Move(path, old);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            try
            {
                File.Delete(fresh);
            }
            catch (Exception)
            {
            }
            throw new ShellbridgeUpdateException($"cannot replace the exe in {Path.GetDirectoryName(path)}: {e.Message}");
        }
        try
        {
            File.Move(fresh, path);
        }
        catch (Exception e)
        {
            File.Move(old, path);
            throw new ShellbridgeUpdateException("cannot put the new exe in place: " + e.Message);
        }
    }

    /// <summary>
    /// Starts the new exe with the same settings, plus --start for a new session (or --idle: no session, even
    /// for an always-on agent whose session was ended on purpose) and --updated.
    /// </summary>
    static void Restart(string path, bool newSession)
    {
        if (UserSession.Helper)
        {
            // The service's helper: the service starts again from the new exe, and starts the new helper.
            if (!ServiceHost.SignalRestart()) throw new InvalidOperationException("the shellbridge service did not answer");
            return;
        }
        var psi = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        for (var i = 0; i < commandLine.Length; i++)
        {
            if (commandLine[i] is "--start" or "--idle") continue;
            if (commandLine[i] == "--updated")
            {
                i++;
                continue;
            }
            psi.ArgumentList.Add(commandLine[i]);
        }
        psi.ArgumentList.Add(newSession ? "--start" : "--idle");
        psi.ArgumentList.Add("--updated");
        psi.ArgumentList.Add(Program.Version);
        try
        {
            Process.Start(psi)?.Dispose(); // an elevated agent starts the new one elevated, without a prompt
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 740)
        {
            psi.UseShellExecute = true; // needs elevation this process does not have: UAC asks
            Process.Start(psi)?.Dispose();
        }
    }

    /// <summary>
    /// An exe's version from its version resource: ProductVersion without the "+commit" suffix (as the relay
    /// reads it). The last match, because resources follow code and data, where the name may occur as a string.
    /// </summary>
    static string? PeVersion(byte[] buf)
    {
        var key = Encoding.Unicode.GetBytes(string.Concat("Product", "Version", "\0"));
        var i = buf.AsSpan().LastIndexOf(key);
        if (i < 0) return null;
        var j = i + key.Length;
        while (j + 1 < buf.Length && BitConverter.ToUInt16(buf, j) == 0) j += 2; // padding before the value
        var sb = new StringBuilder();
        for (; j + 1 < buf.Length && sb.Length < 64; j += 2)
        {
            var c = BitConverter.ToUInt16(buf, j);
            if (c == 0) break;
            sb.Append((char)c);
        }
        return sb.Length == 0 ? null : sb.ToString().Split('+')[0];
    }

    static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string Describe(Exception e)
    {
        while (e.InnerException is not null) e = e.InnerException;
        return e.Message;
    }
}

/// <summary>An update that was found but must not or cannot be installed.</summary>
sealed class ShellbridgeUpdateException(string message) : Exception(message);
