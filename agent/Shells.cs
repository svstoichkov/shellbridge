namespace Shellbridge;

/// <summary>
/// The PowerShell sessions ("shells") of one support session, by name. Each is its own
/// powershell.exe in its own job, with its own variables, current folder and command lock,
/// so commands in different shells run side by side. Shells are created on first use.
/// </summary>
sealed class Shells : IDisposable
{
    public const string Main = "main";
    public const int Max = 8;

    public sealed class Shell(string name, PowerShellHost host)
    {
        public string Name { get; } = name;
        public PowerShellHost Host { get; } = host;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public DateTime? LastCommandAt { get; set; }
        int running;

        public bool Busy => Volatile.Read(ref running) > 0;

        public void Begin()
        {
            Interlocked.Increment(ref running);
            LastCommandAt = DateTime.UtcNow;
        }

        public void Done() => Interlocked.Decrement(ref running);
    }

    readonly Dictionary<string, Shell> shells = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim createLock = new(1, 1);
    bool disposed;

    /// <summary>1–24 letters, digits, dashes or underscores.</summary>
    public static bool ValidName(string name) =>
        name.Length is >= 1 and <= 24 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public Shell? Find(string name)
    {
        lock (shells) return shells.TryGetValue(name, out var s) ? s : null;
    }

    public async Task<Shell> GetOrCreateAsync(string name)
    {
        if (Find(name) is { } existing) return existing;
        await createLock.WaitAsync();
        try
        {
            if (Find(name) is { } created) return created;
            lock (shells)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (shells.Count >= Max)
                    throw new InvalidOperationException($"there are already {Max} PowerShell sessions; close one with close-shell first");
            }
            var host = new PowerShellHost();
            try
            {
                await host.StartAsync();
            }
            catch
            {
                host.Dispose();
                throw;
            }
            var shell = new Shell(name, host);
            lock (shells)
            {
                if (disposed)
                {
                    host.Dispose();
                    throw new ObjectDisposedException(nameof(Shells));
                }
                shells[name] = shell;
            }
            return shell;
        }
        finally
        {
            createLock.Release();
        }
    }

    /// <summary>Kills the shell and everything it started; false if there is none by that name.</summary>
    public bool Close(string name)
    {
        Shell? s;
        lock (shells)
        {
            if (!shells.Remove(name, out s)) return false;
        }
        s.Host.Dispose();
        return true;
    }

    public List<Shell> List()
    {
        lock (shells) return shells.Values.OrderBy(s => s.StartedAt).ToList();
    }

    public void Dispose()
    {
        List<Shell> all;
        lock (shells)
        {
            disposed = true;
            all = shells.Values.ToList();
            shells.Clear();
        }
        foreach (var s in all) s.Host.Dispose();
    }
}
