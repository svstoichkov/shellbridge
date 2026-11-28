# shellbridge

Remote support for Windows PCs, built for AI agents: PowerShell, screenshots, mouse and keyboard.

The person at the PC runs `shellbridge.exe` and presses **Start session**. Their window shows a session code, which they give you; with it, you (or your AI agent) can run PowerShell commands on that PC, see its screen and use its mouse and keyboard, from anywhere. When they press **End session** or close the window, access ends and the code stops working. Nothing is installed, no ports are opened on their side, and every command, screenshot, click and keystroke is listed in their window as it happens.

```
 their PC                                your server                      you / your agent
┌────────────────────┐   outbound wss   ┌─────────────────────┐  HTTPS   ┌─────────────────────┐
│ shellbridge.exe    │ ───────────────► │ shellbridge relay   │ ◄─────── │ shellbridge.py CLI  │
│  └ PowerShell 5.1  │   /agent         │  (Node, Docker)     │  /api    │  (or the AI skill)  │
└────────────────────┘                  └─────────────────────┘  token   └─────────────────────┘
```

- **Agent** (`agent/`): one native Windows exe (about 5 MB, .NET 10 native AOT, no runtime needed). Its window has Start session and End session, shows the session code and the connection status, and lists everything the helper does. It stays open between sessions; each new session gets a new code. It connects out to your relay over a WebSocket, so NAT, firewalls and changing IPs on their side don't matter. It keeps one PowerShell session alive, so variables and the current folder carry over between commands, and takes screenshots (PNG, mouse pointer included) and sends mouse and keyboard input itself. Closing the window kills PowerShell and everything it started.
- **Relay** (`relay/`): a small Node service. Agents connect to `/agent`; you send commands to `/api`, protected by an operator token. It also serves the agent exe for download.
- **CLI and AI skill** (`skills/shellbridge/`): `scripts/shellbridge.py` lists connected PCs and runs commands; `SKILL.md` teaches AI agents (Claude Code and others that read Agent Skills) how to use it safely.

## Security model

shellbridge hands out a remote shell on someone's PC, so it is designed so that only you can send commands, and only while they let you:

- **The person decides when, and who.** Nothing connects until they press Start session. Every request must carry the session code shown in their window, which only they can pass on: the relay never stores it (agents send a salted SHA-256 of it), never lists it, refuses requests without a matching code and throttles wrong guesses, and the agent checks the code again on every request and refuses (and logs) any without it. End session kills PowerShell and invalidates the code; the next session gets a new one.
- **Commands come only from the operator API**, which needs the operator token as well as the code. Keep `/api` off the internet entirely (LAN or VPN only) and expose just `/agent` and the download publicly. A leaked or reverse-engineered agent exe gives nobody the ability to run commands.
- **The agent key is not a secret.** It is built into every copy of the exe and only keeps random scanners from connecting to `/agent`.
- **Nothing persists on their PC.** No service, no startup entry, no files besides the exe. Access lasts as long as the window is open; PowerShell and its child processes run in a Windows job object that is killed when the window closes.
- **Everything is visible.** The window lists each command, screenshot, click, key press and typed text with its result, and the relay logs every connection, command and input.
- **Privileges are theirs to give.** The exe asks for `highestAvailable`: an administrator gets a UAC prompt and runs elevated, a standard user runs as themselves.

The exe is unsigned unless you sign it, so SmartScreen warns on first run (More info → Run anyway), and some antivirus products may flag a program that runs PowerShell on behalf of a remote server. Code-sign it if you distribute it widely.

## Deploy the relay

Run it with Docker behind a TLS reverse proxy:

```yaml
services:
  shellbridge:
    build: https://github.com/svstoichkov/shellbridge.git#v1.4.0:relay
    restart: unless-stopped
    read_only: true
    user: "1000:1000"
    environment:
      AGENT_KEY: <random string, also built into the exe>
      OPERATOR_TOKEN_FILE: /data/operator_token
      EXE_PATH: /data/shellbridge.exe        # served at /shellbridge.exe and listed on the download page
    volumes:
      - ./shellbridge-data:/data:ro           # operator_token (mode 0600, owner 1000) and shellbridge.exe
    expose:
      - 8080
```

| Variable | Meaning |
|----------|---------|
| `AGENT_KEY` / `AGENT_KEY_FILE` | Key agents must send in `X-Shellbridge-Key` (required) |
| `OPERATOR_TOKEN` / `OPERATOR_TOKEN_FILE` | Bearer token for `/api` (required) |
| `EXE_PATH` | Agent exe to offer for download: served at `/<file name>` and listed, with the version read from the exe, on the download page at `/` and in `/downloads.json` (optional) |
| `PORT` | Listen port, default `8080` |

Generate both secrets with something like `python -c "import secrets; print(secrets.token_urlsafe(32))"`.

The public site should carry only the agent socket and the download page with its files. Example with Caddy:

```
relay.example.com {
	@agent path / /downloads.json /agent /shellbridge.exe
	handle @agent {
		reverse_proxy shellbridge:8080
	}
	handle {
		respond 404
	}
}
```

Reach `/api` from your own network instead: publish the relay's port only on a LAN or VPN address (for example `ports: ["10.0.0.5:8080:8080"]`), or serve a second site that only your network can reach. If you filter by client address instead, first check that the proxy sees real client IPs; behind some Docker setups every request appears to come from a private address.

WebSocket upgrades pass through Caddy's `reverse_proxy` without extra configuration. With nginx, set `proxy_http_version 1.1` and the `Upgrade`/`Connection` headers, and raise `proxy_read_timeout` (the relay pings every 25 s).

## Build the agent

On Windows with the .NET 10 SDK and Visual Studio's "Desktop development with C++" tools:

```powershell
./agent/build.ps1 -Relay wss://relay.example.com/agent -AgentKey <AGENT_KEY>
```

This writes `agent/publish/shellbridge.exe` with your relay's address and agent key built in, so the person at the PC only double-clicks it. Copy it to the relay's `EXE_PATH` to offer it for download. A copy built without settings can be pointed at a relay with `shellbridge.exe --relay wss://… --key …`.

## Operate a PC

Configure the CLI once with `~/.shellbridge.json`:

```json
{ "url": "https://relay.example.com", "token": "<operator token>" }
```

or with `SHELLBRIDGE_URL` and `SHELLBRIDGE_TOKEN`. Then:

```
python skills/shellbridge/scripts/shellbridge.py list
python skills/shellbridge/scripts/shellbridge.py connect K7P-2XW     # the code from their window
python skills/shellbridge/scripts/shellbridge.py exec 'Get-Service Spooler'
python skills/shellbridge/scripts/shellbridge.py exec -t 600 < fix-printer.ps1
python skills/shellbridge/scripts/shellbridge.py end
```

| Command | Does |
|---------|------|
| `list` | PCs with a session on: PC name, user, admin or not, Windows and PowerShell versions (never their codes) |
| `wait [-t SECONDS]` | Waits until a PC starts a session |
| `connect CODE` | Checks the session code with the PC and remembers it for the following commands |
| `exec [-p SHELL] [-t SECONDS] [COMMAND]` | Runs COMMAND, or a script from stdin, in PowerShell session SHELL (default `main`, opened on first use). Default time limit 120 s, at most 3600 |
| `shells` | The PC's PowerShell sessions: busy or idle, current folder, last command |
| `reset [-p SHELL]` | Restarts a PowerShell session with a clean state |
| `close-shell SHELL` | Closes a PowerShell session and kills everything it started |
| `end` | Ends the session on the PC: PowerShell stops, the code stops working, the window stays open |
| `screenshot [-o FILE] [--monitor N\|all] [--region X Y W H] [--max-width PX]` | Saves a PNG of the primary monitor (scaled to 1280 px wide by default), another monitor, the whole desktop or a zoomed region, and prints its path and geometry |
| `click X Y [--double] [--right\|--middle]` | Clicks at a point |
| `move X Y`, `drag X1 Y1 X2 Y2 [X3 Y3 …]` | Moves the pointer; drags with the left button through all the points in one stroke |
| `scroll X Y AMOUNT [--horizontal]` | Turns the wheel AMOUNT notches at a point (negative = down) |
| `type TEXT` | Types text into the focused control (or text from stdin); new lines are sent as Enter |
| `key COMBO` | Presses a key or combination: `enter`, `esc`, `ctrl+s`, `alt+f4`, `win+r`, `ctrl+shift+esc`, `f5`… |
| `do ACTION [ACTION …]` | Runs several actions in one request: `"click 412 230"`, `"click X Y double"`, `"drag X1 Y1 X2 Y2 …"`, `"scroll X Y -3"`, `"type text"`, `"key ctrl+s"`, `"wait 500"` (or one per line on stdin) |

Every input command (and `do`) takes `--shot`: a screenshot right after the actions, in the same request, of the same view as the last screenshot.

Session commands use the code from the last `connect`; `-c CODE` (or env `SHELLBRIDGE_CODE`) overrides it. Command output goes to stdout and a status line such as `[shell main · C:\Users\Maria · errors · exit 1 · 0.4 s]` to stderr; the exit status is 1 when the command wrote errors, timed out or exited non-zero.

Point coordinates (and `--region`) are pixels in the most recent screenshot of that session: look at the image, then click what you see. The CLI keeps each screenshot's geometry in the temp folder and converts to screen pixels; `--screen` takes screen pixels directly. The agent is per-monitor DPI aware, so screen pixels are physical pixels on every monitor.

How the remote session behaves: up to 8 named PowerShell sessions per PC, each with its own variables and current folder, running commands side by side (one at a time within a session); it is Windows PowerShell 5.1; prompts (`Read-Host`, confirmations) fail instead of waiting; programs reading stdin get end-of-file; a command past its time limit, or one that calls `exit`, is killed with everything it started and a fresh session begins.

## Use it from an AI agent

`skills/shellbridge/` is an [Agent Skill](https://agentskills.io): a `SKILL.md` with instructions plus the CLI. Copy the folder into your agent's skills directory, for Claude Code `~/.claude/skills/shellbridge` (all projects) or `.claude/skills/shellbridge` (one project), from the release that matches your relay. The agent then knows to ask for the session code, investigate before changing things, write Windows PowerShell 5.1, avoid prompts, set time limits, batch predictable screen actions and check results with small zoomed screenshots, and ask before destructive actions on someone else's PC.

For visual work, also register the bundled MCP server, which returns screenshots inline: acting and looking then take one tool call instead of a command plus a file read, and one connection to the relay stays open. With Claude Code:

```
claude mcp add --scope user shellbridge -- python ~/.claude/skills/shellbridge/scripts/mcp_server.py
```

Its tools (`shellbridge_list`, `_connect`, `_exec`, `_screenshot`, `_act`, `_shells`, `_close_shell`, `_reset`, `_end`) mirror the CLI and use the same configuration.

## Operator API

All endpoints need `Authorization: Bearer <operator token>` and `X-Shellbridge-Client: <version>`. Everything under `/api/session/` also needs `X-Shellbridge-Code: <session code>`, which selects the PC; without a matching code it answers 403, and after 10 wrong codes in a minute, 429.

| Request | Response |
|---------|----------|
| `GET /api/sessions` | PCs with a session on, without codes: `[{host, user, os, elevated, ps, agent, ip, connectedAt, lastSeen, busy, busyShells}]` |
| `POST /api/session/connect` | Has the agent confirm the code; the session's info as above |
| `POST /api/session/exec?timeout=120&shell=main`, body: script as `text/plain` | `{shell, cwd, output, hadErrors, exitCode, durationMs, timedOut, truncated, note}`; 409 while another command runs in that shell; 422 when the shell cannot be opened |
| `POST /api/session/shells` | `{shells: [{name, busy, cwd, startedAt, lastCommandAt}]}` |
| `POST /api/session/reset?shell=main` | `{note}` |
| `POST /api/session/close-shell?shell=NAME` | `{note}`; 404 if there is no such shell |
| `POST /api/session/end` | `{note}`; the agent ends the session and its window returns to Start session |
| `POST /api/session/screenshot`, JSON body `{monitor?, x?, y?, width?, height?, maxWidth?}` (screen pixels; `monitor` -1 = whole desktop) | `{png (base64), x, y, width, height, imageWidth, imageHeight, cursor: {x, y}, monitors: [{x, y, width, height, primary}]}` |
| `POST /api/session/input`, JSON body `{actions: [{action: click\|move\|drag\|scroll\|type\|key\|wait, x?, y?, points? ([[x, y], …] for drag), button?, count?, amount?, horizontal?, text?, keys?, ms?}, …], screenshot?: {monitor?, x?, y?, width?, height?, maxWidth?, settleMs?}}` (screen pixels; up to 50 actions, 500 points per drag) | `{ok, done, error?, shot?, shotError?}`: the actions run in order and stop at the first failure (`done` counts the ones that ran); with `screenshot`, a screenshot of the result follows in the same reply |

Session codes are six characters from an alphabet without 0/O/1/I, shown as `ABC-DEF`; dashes and case are ignored. Screenshots and input run one at a time per session but alongside a running command.

## Versions

There is no backwards compatibility: the relay accepts only agents and operator CLIs of exactly its own version (`relay/package.json`, shown at `/healthz`). An agent of any other version is refused when it connects, and its window asks for the current exe; an older or newer CLI gets 426 and must be updated. Release the relay, the agent and the skill together, and rebuild the agent for every relay update.

## Limits

- Windows 10 and 11, x64 (ARM64 PCs run it under emulation).
- Secure screens (UAC prompts, the lock screen, the sign-in screen) cannot be captured or controlled; the person at the PC handles them.
- A non-elevated agent cannot send input to elevated windows (Windows blocks it); run the agent as administrator to control them.
- Screenshots are stills, not a video stream: take a new one after each action.
- Sessions live in the relay's memory; restarting the relay makes agents reconnect with the same session code, but a command in flight is lost.
