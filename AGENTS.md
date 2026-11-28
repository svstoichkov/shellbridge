# AGENTS.md: shellbridge

Remote PowerShell, screenshots and mouse/keyboard input on another Windows PC while its user keeps `shellbridge.exe` open. `README.md` is the user-facing reference (deployment, security model, CLI, API); this file holds what you need to change the code.

## Layout

| Path | Contents |
|------|----------|
| `agent/` | `shellbridge.exe`: C# .NET 10 Windows app (`WinExe`) published with native AOT (win-x64). `Program.cs` (entry, relay connection, request handling), `MainWindow.cs` (the Win32 window and the thread-safe `Ui` front), `PowerShellHost.cs` (the PowerShell process and its pipe protocol), `ScreenCapture.cs` (GDI capture, PNG encoder, secure-desktop check), `InputSim.cs` (SendInput mouse and keyboard), `Win32.cs` (user32/gdi32/comctl32 interop), `Native.cs` (job object, keep-awake), `app.manifest` (`highestAvailable`, PerMonitorV2 DPI, Common Controls 6), `shellbridge.ico`, `build.ps1` |
| `relay/` | `server.mjs`: Node 22 relay, only dependency `ws`; `Dockerfile` |
| `skills/shellbridge/` | Agent Skill: `SKILL.md` and the operator CLI `scripts/shellbridge.py` (Python 3, standard library only) |

## Rules

- This repository is public. Never commit a deployment's relay address, agent key, operator token, hostnames or IPs. Deployment values are passed at build time (`agent/build.ps1 -Relay … -AgentKey …`, which sets `ShellbridgeRelay`/`ShellbridgeAgentKey`, read at runtime from `AssemblyMetadata`) or at run time (env, `~/.shellbridge.json`). Examples use `relay.example.com`.
- Keep the agent dependency-free (BCL only) and AOT-clean: no reflection-based JSON serialization (use `Utf8JsonWriter` and `JsonDocument`), P/Invoke through `LibraryImport` (no `char` parameters: pass `ushort`), callbacks as `[UnmanagedCallersOnly]` function pointers, no WinForms or WPF. A publish must finish without trim or AOT warnings.
- The window is plain Win32. Only the UI thread touches it: other threads go through `Ui` (`MainWindow.Post` queues an action and posts `WM_APP+1`). It paints its header itself (double-buffered GDI, sizes scaled from 96-DPI values by `S()`, header height measured from the explanation text) and hosts a themed ListView and a button.
- `SKILL.md`, `README.md` and the code describe the same behaviour: change them together (time limits, CLI flags, API fields, PowerShell behaviour).
- The relay and agent version together: a protocol change needs both, and `Program.Version` and `relay/package.json` move in step.

## Protocol

Agent ↔ relay is JSON text frames over the WebSocket at `/agent`, upgraded only with header `X-Shellbridge-Key` equal to the relay's `AGENT_KEY`.

- Agent → relay: `hello {v, sid, secret, host, user, os, elevated, ps, agent, caps}` first (within 10 s; `caps` is `["exec","screen","input"]`, missing on 1.0 agents, which the relay treats as `["exec"]`); `result {id, output, hadErrors, exitCode, durationMs, timedOut, truncated, note}`; `reset_done {id, note}`; `shot {id, ok, error?, png (base64), x, y, width, height, imageWidth, imageHeight, cursor {x, y}, monitors [{x, y, width, height, primary}]}`; `input_done {id, ok, error?}`; `end_ack {id}`.
- Relay → agent: `welcome {sid}`; `error {code, message}` (`sid_taken`, `bad_hello`, `full`); `exec {id, cmd, timeout}`; `reset {id}`; `screenshot {id, monitor?, x?, y?, width?, height?, maxWidth?}`; `input {id, action, x?, y?, x2?, y2?, button?, count?, amount?, horizontal?, text?, keys?}`; `end {id}`.
- Screen coordinates on the wire are physical virtual-desktop pixels. The CLI converts from screenshot pixels using the geometry of the last `shot`, saved per session in `%TEMP%/shellbridge/<sid>.json`.
- The agent picks its session id (six characters from an alphabet without 0/O/1/I) and a random secret at start, and keeps both across reconnects; the relay replaces a session only when the secret matches, and answers `sid_taken` otherwise, after which the agent picks a new id. The relay pings every 25 s and drops sockets that miss a pong.
- The relay allows one command at a time per session (409) and waits `timeout + 30` s for the result; the agent enforces the timeout itself. Screenshots and input have their own one-at-a-time lock (`uiBusy` in the relay, `screenLock` in the agent), independent of commands, and a 60 s limit.

## Screen and input

- The process is per-monitor DPI aware (manifest), so `GetSystemMetrics`, GDI capture, `SetCursorPos`-style coordinates and `SendInput` absolute positions all use the same physical pixels.
- Capture: `BitBlt` (or `StretchBlt` with HALFTONE when scaled down to `maxWidth`) from the screen DC with `CAPTUREBLT` into a 32-bit top-down DIB, cursor drawn with `DrawIconEx` at its hotspot, encoded by `Png` (RGB, per-row Sub/Up filter, `ZLibStream`). Default region: the primary monitor; monitor `-1` is the whole virtual desktop.
- Before capture or input, `Desktop.EnsureInteractive` checks that the input desktop is `Default`; on the secure desktop (UAC, lock and sign-in screens) it fails with a message to ask the person at the PC.
- Input: `SendInput` with absolute virtual-desktop moves, button down/up pairs (double-click is two pairs in one batch), wheel notches of 120, Unicode keyboard events for text (Enter for `\n`, Tab for `\t`, sent in batches of 64), and virtual keys with scan codes and the extended flag for combinations. A short count from `SendInput` means UIPI blocked it (an elevated window and a non-elevated agent).

## PowerShell host

- One `powershell.exe` (5.1) per session: `-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command <bootstrap>`, hidden console (`CreateNoWindow`), stdin closed, stdout/stderr captured as stray console output and appended to results under `[console output]`.
- The bootstrap is passed on the command line, so it must not contain double quotes. It connects back to a named pipe (`PipeOptions.CurrentUserOnly`, random name) and exchanges one JSON line per request (`{id, c: base64 UTF-8 script}`) and reply (`{id, e, x, o: base64 output}`); its first line is `{hello: <PSVersion>}`. Scripts are parsed first (parse errors are reported without the bootstrap's own frames), then dot-sourced with `*>&1`, so state persists; warning, verbose, debug and information records are flattened to text; output is `Out-String -Width 200`. The console is set to UTF-8 so native programs' non-ASCII output survives.
- Each PowerShell process is assigned to its own job object with kill-on-close. Timeout, `exit`, `reset` and agent exit dispose the job, killing PowerShell and every descendant, then a new one starts.

## Build and test

- Agent: `agent/build.ps1 -Relay ws://127.0.0.1:8090/agent -AgentKey test` (needs the C++ build tools; the script puts `vswhere.exe` on PATH for the AOT linker). `dotnet build` alone is enough to check that it compiles.
- Relay locally: `cd relay && npm install && PORT=8090 AGENT_KEY=test OPERATOR_TOKEN=test node server.mjs`.
- Run the agent without a UAC prompt: `__COMPAT_LAYER=RunAsInvoker ./agent/publish/shellbridge.exe`.
- Then `python skills/shellbridge/scripts/shellbridge.py --url http://127.0.0.1:8090 --token test list|exec|reset|end|screenshot|click|…`.
- Test input against a throwaway window rather than real apps: a small WinForms form started from `exec` with a text box, an area that logs double-click, right-click and wheel events, a drag area and a button that writes the log to a file. Drive it from screenshots, then read the file. Check the agent's own window in its normal, error and ended states with `screenshot --screen --region` around it (a second agent can capture the first after `end`). Worth covering after host changes: state across commands, non-terminating and terminating errors, parse errors, native exit codes, `Read-Host` failing, a stdin-reading program (`findstr x`) returning, non-ASCII through `cmd /c echo`, a timeout restarting the session, `exit`, output over the truncation limit, a second command while one runs (409), relay restart (agent reconnects with the same code), and `end` leaving no child processes behind.
