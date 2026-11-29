using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shellbridge;

sealed record ExecResult(
    string Output, bool HadErrors, int? ExitCode, long DurationMs, bool TimedOut, bool Truncated, string? Note, string? Cwd = null);

/// <summary>
/// One long-lived Windows PowerShell 5.1 process, so variables, functions and the
/// current folder carry over between commands. Commands and results travel over a
/// private named pipe; PowerShell's own stdin is closed, so a program that waits for
/// input gets end-of-file instead of hanging (and cannot read the next command).
/// </summary>
sealed class PowerShellHost : IDisposable
{
    const int MaxOutputChars = 1_000_000;
    const int MaxStrayChars = 100_000;

    static readonly string PowerShellExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    static readonly UTF8Encoding Utf8 = new(false);

    // Runs inside powershell.exe. It must not contain double quotes: it is passed as a
    // command-line argument. Each request is one JSON line {id, c: base64 UTF-8 script};
    // each reply one JSON line {id, e: had errors, x: $LASTEXITCODE, d: current folder, o: base64 output}.
    // The script is dot-sourced, so what it defines stays for the next command.
    const string Bootstrap = """
        $ErrorActionPreference = 'Continue'
        $ProgressPreference = 'SilentlyContinue'
        $__rh_enc = New-Object System.Text.UTF8Encoding $false
        # UTF-8 on the hidden console, so programs such as cmd write non-ASCII text that survives.
        try { [Console]::OutputEncoding = $__rh_enc; $OutputEncoding = $__rh_enc } catch { }
        $__rh_pipe = New-Object System.IO.Pipes.NamedPipeClientStream '.', '{PIPE}', ([System.IO.Pipes.PipeDirection]::InOut)
        $__rh_pipe.Connect(20000)
        $__rh_reader = New-Object System.IO.StreamReader $__rh_pipe, $__rh_enc
        $__rh_writer = New-Object System.IO.StreamWriter $__rh_pipe, $__rh_enc
        $__rh_writer.AutoFlush = $true
        $__rh_writer.WriteLine((@{ hello = $PSVersionTable.PSVersion.ToString(); d = [string]$PWD.Path } | ConvertTo-Json -Compress))
        while ($null -ne ($__rh_line = $__rh_reader.ReadLine())) {
            $__rh_req = ConvertFrom-Json $__rh_line
            $__rh_items = New-Object System.Collections.Generic.List[object]
            $__rh_err = $false
            $global:LASTEXITCODE = $null
            $__rh_sb = $null
            try {
                $__rh_sb = [scriptblock]::Create($__rh_enc.GetString([Convert]::FromBase64String($__rh_req.c)))
            } catch {
                $__rh_err = $true
                $__rh_items.Add($(if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }))
            }
            if ($__rh_sb) { try {
                . $__rh_sb *>&1 | ForEach-Object {
                    if ($_ -is [System.Management.Automation.ErrorRecord]) { $__rh_err = $true; $__rh_items.Add($_) }
                    elseif ($_ -is [System.Management.Automation.WarningRecord]) { $__rh_items.Add('WARNING: ' + $_.Message) }
                    elseif ($_ -is [System.Management.Automation.VerboseRecord]) { $__rh_items.Add('VERBOSE: ' + $_.Message) }
                    elseif ($_ -is [System.Management.Automation.DebugRecord]) { $__rh_items.Add('DEBUG: ' + $_.Message) }
                    elseif ($_ -is [System.Management.Automation.InformationRecord]) { $__rh_items.Add([string]$_.MessageData) }
                    else { $__rh_items.Add($_) }
                }
            } catch {
                $__rh_err = $true
                $__rh_items.Add($_)
            } }
            $__rh_text = [string]($__rh_items | Out-String -Width 200)
            $__rh_writer.WriteLine((@{ id = $__rh_req.id; e = $__rh_err; x = $global:LASTEXITCODE; d = [string]$PWD.Path; o = [Convert]::ToBase64String($__rh_enc.GetBytes($__rh_text)) } | ConvertTo-Json -Compress))
        }
        """;

    readonly SemaphoreSlim gate = new(1, 1);
    readonly StringBuilder stray = new();
    Process? proc;
    Job? job;
    NamedPipeServerStream? pipe;
    StreamReader? reader;
    StreamWriter? writer;
    long nextId;
    volatile bool disposed;

    public string Version { get; private set; } = "";

    /// <summary>The current folder after the last command (or at start).</summary>
    public string Cwd { get; private set; } = "";

    public async Task StartAsync()
    {
        // A disposed host belongs to an ended session and must not come back.
        ObjectDisposedException.ThrowIf(disposed, this);
        var name = "shellbridge-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string[] args = ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Bootstrap.Replace("{PIPE}", name).ReplaceLineEndings("\n")];

        // The service's helper runs as SYSTEM: PowerShell runs as the person signed in to its session instead.
        var token = UserSession.Helper ? UserSession.PowerShellToken(out _) : IntPtr.Zero;
        Process p;
        try
        {
            if (token != IntPtr.Zero) p = StartAsUser(token, name, args);
            else p = StartHere(name, args);
        }
        finally
        {
            if (token != IntPtr.Zero) UserSession.CloseHandle(token);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connect = pipe!.WaitForConnectionAsync(cts.Token);
        if (await Task.WhenAny(connect, p.WaitForExitAsync()) != connect)
            throw new InvalidOperationException("powershell.exe exited while starting. " + TakeStray());
        await connect;
        // The pipe admits any process of this user, also a non-elevated one when the agent is
        // elevated, and its name can be listed: talk only to the PowerShell we started.
        if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)p.Id)
            throw new InvalidOperationException("another program connected to PowerShell's private pipe, so PowerShell was stopped.");

        reader = new StreamReader(pipe, Utf8, false, 65536, leaveOpen: true);
        writer = new StreamWriter(pipe, Utf8, 65536, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var hello = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
            ?? throw new InvalidOperationException("PowerShell closed the pipe while starting. " + TakeStray());
        using (var doc = JsonDocument.Parse(hello))
        {
            Version = doc.RootElement.GetProperty("hello").GetString() ?? "";
            Cwd = doc.RootElement.TryGetProperty("d", out var d) ? d.GetString() ?? "" : "";
        }
        TakeStray();
    }

    /// <summary>PowerShell as this process's user, the usual case.</summary>
    Process StartHere(string name, string[] args)
    {
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var psi = new ProcessStartInfo(PowerShellExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe did not start");
        proc = p;
        job = new Job();
        job.Add(p);
        p.StandardInput.Close();
        p.OutputDataReceived += (_, e) => AddStray(e.Data);
        p.ErrorDataReceived += (_, e) => AddStray(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    /// <summary>
    /// PowerShell as the owner of <paramref name="token"/> (the helper's signed-in person), in their environment and
    /// profile folder, with a pipe only SYSTEM and they may open, in the job before it runs.
    /// </summary>
    Process StartAsUser(IntPtr token, string name, string[] args)
    {
        using (var identity = new System.Security.Principal.WindowsIdentity(token))
            pipe = UserProcess.PipeFor(name, identity.User?.Value ?? throw new InvalidOperationException("cannot tell who is signed in"));
        job = new Job();
        var env = UserProcess.Environment(token);
        UserProcess.Started started;
        try
        {
            started = UserProcess.Create(token, PowerShellExe, args, UserProcess.ProfileFolder(token), env, redirect: true, job);
        }
        finally
        {
            UserProcess.FreeEnvironment(env);
        }
        try
        {
            var p = Process.GetProcessById(started.Id);
            _ = p.Handle; // opened while ours still holds the process, so the id cannot be reused meanwhile
            proc = p;
            ReadStray(started.Stdout!);
            ReadStray(started.Stderr!);
            return p;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("powershell.exe exited while starting.");
        }
        finally
        {
            UserSession.CloseHandle(started.Process);
        }
    }

    void ReadStray(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var reader = new StreamReader(new FileStream(handle, FileAccess.Read, 4096, false), Utf8);
        Task.Factory.StartNew(() =>
        {
            try
            {
                string? line;
                while ((line = reader.ReadLine()) is not null) AddStray(line);
            }
            catch (Exception)
            {
                // closed with PowerShell
            }
            finally
            {
                reader.Dispose();
            }
        }, TaskCreationOptions.LongRunning);
    }

    public async Task<ExecResult> ExecAsync(string code, int timeoutSeconds)
    {
        await gate.WaitAsync();
        var sw = Stopwatch.StartNew();
        string? note = null;
        try
        {
            if (proc is null || proc.HasExited)
            {
                Stop();
                await StartAsync();
                note = "PowerShell was not running, so a new session was started: variables and the current folder were reset.";
            }
            TakeStray();

            var id = ++nextId;
            await writer!.WriteLineAsync(
                $"{{\"id\":{id},\"c\":\"{Convert.ToBase64String(Utf8.GetBytes(code))}\"}}");

            var read = reader!.ReadLineAsync();
            var exited = proc!.WaitForExitAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds));
            var first = await Task.WhenAny(read, exited, timeout);

            if (first == read && await read is string line)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var output = Utf8.GetString(Convert.FromBase64String(root.GetProperty("o").GetString() ?? ""));
                var hadErrors = root.GetProperty("e").ValueKind == JsonValueKind.True;
                int? exitCode = root.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var xi) ? xi : null;
                if (root.TryGetProperty("d", out var d) && d.ValueKind == JsonValueKind.String) Cwd = d.GetString() ?? Cwd;
                var (text, truncated) = Truncate(Join(output.TrimEnd(), TakeStray()));
                return new ExecResult(text, hadErrors, exitCode, sw.ElapsedMilliseconds, false, truncated, note, Cwd);
            }
            Observe(read);

            if (first == timeout)
            {
                var partial = TakeStray();
                Stop();
                await StartAsync();
                return new ExecResult(partial, true, null, sw.ElapsedMilliseconds, true, false,
                    $"Timed out after {timeoutSeconds} s. PowerShell and everything it started were stopped, and a new session was started: variables and the current folder were reset.", Cwd);
            }

            // PowerShell exited: the command called exit, or it crashed.
            await exited.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            int? exitedWith = proc is { HasExited: true } ? proc.ExitCode : null;
            await Task.Delay(200);
            var tail = TakeStray();
            Stop();
            await StartAsync();
            return new ExecResult(tail, exitedWith is not 0, exitedWith, sw.ElapsedMilliseconds, false, false,
                $"PowerShell exited (code {exitedWith?.ToString() ?? "unknown"}), so a new session was started: variables and the current folder were reset.", Cwd);
        }
        catch (Exception e)
        {
            if (disposed)
                return new ExecResult("", true, null, sw.ElapsedMilliseconds, false, false,
                    "This PowerShell session was closed while the command was running.", Cwd);
            try
            {
                Stop();
                await StartAsync();
            }
            catch
            {
                // Reported by the next command.
            }
            return new ExecResult("", true, null, sw.ElapsedMilliseconds, false, false,
                $"Agent error: {e.Message} PowerShell was restarted.");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ResetAsync()
    {
        await gate.WaitAsync();
        try
        {
            Stop();
            await StartAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
    }

    void Stop()
    {
        try { writer?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        try { pipe?.Dispose(); } catch { }
        job?.Dispose(); // kills PowerShell and every process it started
        try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
        proc?.Dispose();
        proc = null;
        job = null;
        pipe = null;
        reader = null;
        writer = null;
    }

    void AddStray(string? line)
    {
        if (line is null) return;
        lock (stray)
        {
            if (stray.Length < MaxStrayChars) stray.AppendLine(line);
        }
    }

    string TakeStray()
    {
        lock (stray)
        {
            var s = stray.ToString().TrimEnd();
            stray.Clear();
            return s;
        }
    }

    static string Join(string output, string consoleText) =>
        consoleText.Length == 0 ? output : $"{output}\n[console output]\n{consoleText}".TrimStart('\n');

    static (string, bool) Truncate(string s)
    {
        if (s.Length <= MaxOutputChars) return (s, false);
        const int head = 800_000, tail = 150_000;
        return ($"{s[..head]}\n\n[... {s.Length - head - tail} characters cut ...]\n\n{s[^tail..]}", true);
    }

    static void Observe(Task t) => t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
}
