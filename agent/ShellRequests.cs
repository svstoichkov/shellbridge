using System.Text.Json;
using static Shellbridge.RequestFields;

namespace Shellbridge;

/// <summary>
/// The helper's PowerShell requests: exec (in the shell it names, main when it names none, opened on first use),
/// reset, shells and close_shell. Commands and resets run on threads of their own, and reply when they finish.
/// </summary>
sealed class ShellRequests(RelayConnection relay, Shells shells, SessionState state)
{
    public void Exec(string id, JsonElement m)
    {
        var cmd = m.GetProperty("cmd").GetString() ?? "";
        var timeout = Int(m, "timeout") ?? 120;
        var shell = ShellName(m);
        _ = Task.Run(() => ExecAsync(id, shell, cmd, timeout));
    }

    public void Reset(string id, JsonElement m)
    {
        var shell = ShellName(m);
        _ = Task.Run(() => ResetAsync(id, shell));
    }

    public Task ListAsync(string id) => relay.TrySend(w =>
    {
        w.WriteString("t", "shell_list");
        w.WriteString("id", id);
        w.WriteStartArray("shells");
        foreach (var s in shells.List())
        {
            w.WriteStartObject();
            w.WriteString("name", s.Name);
            w.WriteBoolean("busy", s.Busy);
            w.WriteString("cwd", s.Host.Cwd);
            w.WriteString("startedAt", s.StartedAt.ToString("O"));
            if (s.LastCommandAt is { } last) w.WriteString("lastCommandAt", last.ToString("O"));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    });

    public async Task CloseAsync(string id, JsonElement m)
    {
        var shell = ShellName(m);
        var closed = shells.Close(shell);
        if (closed) Ui.Activity($"Closed PowerShell session [{shell}]", "done");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "shell_closed");
            w.WriteString("id", id);
            w.WriteBoolean("closed", closed);
        });
    }

    static string ShellName(JsonElement m) =>
        m.TryGetProperty("shell", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } name ? name : Shells.Main;

    static string Prefix(string shell) => shell.Equals(Shells.Main, StringComparison.OrdinalIgnoreCase) ? "" : $"[{shell}] ";

    Task Failed(string id, string error) => relay.TrySend(w =>
    {
        w.WriteString("t", "failed");
        w.WriteString("id", id);
        w.WriteString("error", error);
    });

    async Task ExecAsync(string id, string shellName, string cmd, int timeout)
    {
        if (!Shells.ValidName(shellName))
        {
            await Failed(id, $"'{shellName}' is not a valid shell name (1–24 letters, digits, dashes or underscores)");
            return;
        }
        Shells.Shell shell;
        try
        {
            var isNew = shells.Find(shellName) is null;
            shell = await shells.GetOrCreateAsync(shellName);
            if (isNew) Ui.Activity($"Opened PowerShell session [{shell.Name}]", "done");
        }
        catch (Exception e)
        {
            if (!state.Ended) await Failed(id, $"could not open PowerShell session '{shellName}': {e.Message}");
            return;
        }

        var row = Ui.Activity(Prefix(shell.Name) + "> " + cmd, "running…");
        shell.Begin();
        ExecResult r;
        try
        {
            r = await shell.Host.ExecAsync(cmd, timeout);
        }
        finally
        {
            shell.Done();
            state.Touch();
        }
        if (state.Ended) return;
        var secs = $"{r.DurationMs / 1000.0:0.0} s";
        Ui.Result(row, r.TimedOut ? $"time limit, {secs}" : r.Note is not null ? $"restarted, {secs}" : r.HadErrors ? $"errors, {secs}" : $"done, {secs}");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "result");
            w.WriteString("id", id);
            w.WriteString("shell", shell.Name);
            if (r.Cwd is not null) w.WriteString("cwd", r.Cwd);
            w.WriteString("output", r.Output);
            w.WriteBoolean("hadErrors", r.HadErrors);
            if (r.ExitCode is int x) w.WriteNumber("exitCode", x);
            else w.WriteNull("exitCode");
            w.WriteNumber("durationMs", r.DurationMs);
            w.WriteBoolean("timedOut", r.TimedOut);
            w.WriteBoolean("truncated", r.Truncated);
            if (r.Note is not null) w.WriteString("note", r.Note);
        });
    }

    async Task ResetAsync(string id, string shellName)
    {
        if (shells.Find(shellName) is not { } shell)
        {
            await Failed(id, $"there is no PowerShell session named '{shellName}'");
            return;
        }
        await shell.Host.ResetAsync();
        Ui.Activity($"{Prefix(shell.Name)}Restarted PowerShell", "done");
        await relay.TrySend(w =>
        {
            w.WriteString("t", "reset_done");
            w.WriteString("id", id);
            w.WriteString("note", $"PowerShell session '{shell.Name}' restarted (version {shell.Host.Version}).");
        });
    }
}
