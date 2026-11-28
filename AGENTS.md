# AGENTS.md: shellbridge

Remote PowerShell on another Windows PC while its user keeps `shellbridge.exe` open. `README.md` is the user-facing reference (deployment, security model, CLI, API); this file holds what you need to change the code.

## Layout

| Path | Contents |
|------|----------|
| `agent/` | `shellbridge.exe`: C# .NET 10 console app published with native AOT (win-x64). `Program.cs` (entry, relay connection, window UI), `PowerShellHost.cs` (the PowerShell process and its pipe protocol), `Native.cs` (job object, console mode, keep-awake), `app.manifest` (`highestAvailable`), `build.ps1` |
| `relay/` | `server.mjs`: Node 22 relay, only dependency `ws`; `Dockerfile` |
| `skills/shellbridge/` | Agent Skill: `SKILL.md` and the operator CLI `scripts/shellbridge.py` (Python 3, standard library only) |

## Rules

- This repository is public. Never commit a deployment's relay address, agent key, operator token, hostnames or IPs. Deployment values are passed at build time (`agent/build.ps1 -Relay … -AgentKey …`, which sets `ShellbridgeRelay`/`ShellbridgeAgentKey`, read at runtime from `AssemblyMetadata`) or at run time (env, `~/.shellbridge.json`). Examples use `relay.example.com`.
- Keep the agent dependency-free (BCL only) and AOT-clean: no reflection-based JSON serialization (use `Utf8JsonWriter` and `JsonDocument`), P/Invoke through `LibraryImport`. A publish must finish without trim or AOT warnings.
- `SKILL.md`, `README.md` and the code describe the same behaviour: change them together (time limits, CLI flags, API fields, PowerShell behaviour).
- The relay and agent version together: a protocol change needs both, and `Program.Version` and `relay/package.json` move in step.

## Protocol

Agent ↔ relay is JSON text frames over the WebSocket at `/agent`, upgraded only with header `X-Shellbridge-Key` equal to the relay's `AGENT_KEY`.

- Agent → relay: `hello {v, sid, secret, host, user, os, elevated, ps, agent}` first (within 10 s); `result {id, output, hadErrors, exitCode, durationMs, timedOut, truncated, note}`; `reset_done {id, note}`; `end_ack {id}`.
- Relay → agent: `welcome {sid}`; `error {code, message}` (`sid_taken`, `bad_hello`, `full`); `exec {id, cmd, timeout}`; `reset {id}`; `end {id}`.
- The agent picks its session id (six characters from an alphabet without 0/O/1/I) and a random secret at start, and keeps both across reconnects; the relay replaces a session only when the secret matches, and answers `sid_taken` otherwise, after which the agent picks a new id. The relay pings every 25 s and drops sockets that miss a pong.
- The relay allows one command at a time per session (409) and waits `timeout + 30` s for the result; the agent enforces the timeout itself.

## PowerShell host

- One `powershell.exe` (5.1) per session: `-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command <bootstrap>`, hidden console (`CreateNoWindow`), stdin closed, stdout/stderr captured as stray console output and appended to results under `[console output]`.
- The bootstrap is passed on the command line, so it must not contain double quotes. It connects back to a named pipe (`PipeOptions.CurrentUserOnly`, random name) and exchanges one JSON line per request (`{id, c: base64 UTF-8 script}`) and reply (`{id, e, x, o: base64 output}`); its first line is `{hello: <PSVersion>}`. Scripts are parsed first (parse errors are reported without the bootstrap's own frames), then dot-sourced with `*>&1`, so state persists; warning, verbose, debug and information records are flattened to text; output is `Out-String -Width 200`. The console is set to UTF-8 so native programs' non-ASCII output survives.
- Each PowerShell process is assigned to its own job object with kill-on-close. Timeout, `exit`, `reset` and agent exit dispose the job, killing PowerShell and every descendant, then a new one starts.

## Build and test

- Agent: `agent/build.ps1 -Relay ws://127.0.0.1:8090/agent -AgentKey test` (needs the C++ build tools; the script puts `vswhere.exe` on PATH for the AOT linker). `dotnet build` alone is enough to check that it compiles.
- Relay locally: `cd relay && npm install && PORT=8090 AGENT_KEY=test OPERATOR_TOKEN=test node server.mjs`.
- Run the agent without a UAC prompt: `__COMPAT_LAYER=RunAsInvoker ./agent/publish/shellbridge.exe`.
- Then `python skills/shellbridge/scripts/shellbridge.py --url http://127.0.0.1:8090 --token test list|exec|reset|end`. Worth covering after host changes: state across commands, non-terminating and terminating errors, parse errors, native exit codes, `Read-Host` failing, a stdin-reading program (`findstr x`) returning, non-ASCII through `cmd /c echo`, a timeout restarting the session, `exit`, output over the truncation limit, a second command while one runs (409), relay restart (agent reconnects with the same code), and `end` leaving no child processes behind.
