# shellbridge

Remote support for Windows PCs, built for AI agents: PowerShell, screenshots, mouse and keyboard.

The person at the PC runs `shellbridge.exe`. While its window is open, you (or your AI agent) can run PowerShell commands on that PC, see its screen and use its mouse and keyboard, from anywhere. When they close the window, access ends. Nothing is installed, no ports are opened on their side, and every command, screenshot, click and keystroke is listed in their window as it happens.

```
 their PC                                your server                      you / your agent
┌────────────────────┐   outbound wss   ┌─────────────────────┐  HTTPS   ┌─────────────────────┐
│ shellbridge.exe    │ ───────────────► │ shellbridge relay   │ ◄─────── │ shellbridge.py CLI  │
│  └ PowerShell 5.1  │   /agent         │  (Node, Docker)     │  /api    │  (or the AI skill)  │
└────────────────────┘                  └─────────────────────┘  token   └─────────────────────┘
```

- **Agent** (`agent/`): one native Windows exe (about 5 MB, .NET 10 native AOT, no runtime needed). Its window shows the session code, the connection status and an activity list of everything the helper does, with an End session button. It connects out to your relay over a WebSocket, so NAT, firewalls and changing IPs on their side don't matter. It keeps one PowerShell session alive, so variables and the current folder carry over between commands, and takes screenshots (PNG, mouse pointer included) and sends mouse and keyboard input itself. Closing the window kills PowerShell and everything it started.
- **Relay** (`relay/`): a small Node service. Agents connect to `/agent`; you send commands to `/api`, protected by an operator token. It also serves the agent exe for download.
- **CLI and AI skill** (`skills/shellbridge/`): `scripts/shellbridge.py` lists connected PCs and runs commands; `SKILL.md` teaches AI agents (Claude Code and others that read Agent Skills) how to use it safely.

## Security model

shellbridge hands out a remote shell on someone's PC, so it is designed so that only you can send commands, and only while they let you:

- **Commands come only from the operator API**, which needs the operator token. Keep `/api` off the internet entirely (LAN or VPN only) and expose just `/agent` and the download publicly. A leaked or reverse-engineered agent exe gives nobody the ability to run commands.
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
    build: https://github.com/svstoichkov/shellbridge.git#v1.1.0:relay
    restart: unless-stopped
    read_only: true
    user: "1000:1000"
    environment:
      AGENT_KEY: <random string, also built into the exe>
      OPERATOR_TOKEN_FILE: /data/operator_token
      EXE_PATH: /data/shellbridge.exe        # served at /shellbridge.exe
    volumes:
      - ./shellbridge-data:/data:ro           # operator_token (mode 0600, owner 1000) and shellbridge.exe
    expose:
      - 8080
```

| Variable | Meaning |
|----------|---------|
| `AGENT_KEY` / `AGENT_KEY_FILE` | Key agents must send in `X-Shellbridge-Key` (required) |
| `OPERATOR_TOKEN` / `OPERATOR_TOKEN_FILE` | Bearer token for `/api` (required) |
| `EXE_PATH` | Agent exe to serve for download, at `/<file name>` (optional) |
| `PORT` | Listen port, default `8080` |

Generate both secrets with something like `python -c "import secrets; print(secrets.token_urlsafe(32))"`.

The public site should carry only the agent socket and the download. Example with Caddy:

```
relay.example.com {
	@agent path /agent /shellbridge.exe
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
python skills/shellbridge/scripts/shellbridge.py exec 'Get-Service Spooler'
python skills/shellbridge/scripts/shellbridge.py exec -t 600 < fix-printer.ps1
python skills/shellbridge/scripts/shellbridge.py end
```

| Command | Does |
|---------|------|
| `list` | Connected PCs: session code, PC name, user, admin or not, Windows and PowerShell versions |
| `wait [-t SECONDS]` | Waits until a PC connects |
| `exec [-s ID] [-t SECONDS] [COMMAND]` | Runs COMMAND, or a script from stdin. Default time limit 120 s, at most 3600 |
| `reset [-s ID]` | Starts a fresh PowerShell session |
| `end [-s ID]` | Ends the session; the agent disconnects and does not reconnect |
| `screenshot [-o FILE] [--monitor N\|all] [--region X Y W H] [--max-width PX]` | Saves a PNG of the primary monitor (scaled to 1280 px wide by default), another monitor, the whole desktop or a zoomed region, and prints its path and geometry |
| `click X Y [--double] [--right\|--middle]` | Clicks at a point |
| `move X Y`, `drag X1 Y1 X2 Y2` | Moves the pointer; drags with the left button |
| `scroll X Y AMOUNT [--horizontal]` | Turns the wheel AMOUNT notches at a point (negative = down) |
| `type TEXT` | Types text into the focused control (or text from stdin); new lines are sent as Enter |
| `key COMBO` | Presses a key or combination: `enter`, `esc`, `ctrl+s`, `alt+f4`, `win+r`, `ctrl+shift+esc`, `f5`… |

`-s` can be left out while one PC is connected. Command output goes to stdout and a status line such as `[errors · exit 1 · 0.4 s]` to stderr; the exit status is 1 when the command wrote errors, timed out or exited non-zero.

Point coordinates (and `--region`) are pixels in the most recent screenshot of that session: look at the image, then click what you see. The CLI keeps each screenshot's geometry in the temp folder and converts to screen pixels; `--screen` takes screen pixels directly. The agent is per-monitor DPI aware, so screen pixels are physical pixels on every monitor.

How the remote session behaves: it is Windows PowerShell 5.1; prompts (`Read-Host`, confirmations) fail instead of waiting; programs reading stdin get end-of-file; a command past its time limit, or one that calls `exit`, is killed with everything it started and a fresh session begins.

## Use it from an AI agent

`skills/shellbridge/` is an [Agent Skill](https://agentskills.io): a `SKILL.md` with instructions plus the CLI. Copy or link the folder into your agent's skills directory, for Claude Code `~/.claude/skills/shellbridge` (all projects) or `.claude/skills/shellbridge` (one project). The agent then knows to list sessions, investigate before changing things, write Windows PowerShell 5.1, avoid prompts, set time limits, work the screen in look-act-look steps with coordinates from its latest screenshot, and ask before destructive actions on someone else's PC.

## Operator API

All endpoints need `Authorization: Bearer <operator token>`.

| Request | Response |
|---------|----------|
| `GET /api/sessions` | `[{id, host, user, os, elevated, ps, agent, ip, connectedAt, lastSeen, busy}]` |
| `POST /api/sessions/{id}/exec?timeout=120`, body: script as `text/plain` | `{output, hadErrors, exitCode, durationMs, timedOut, truncated, note}`; 409 while another command runs |
| `POST /api/sessions/{id}/reset` | `{note}` |
| `POST /api/sessions/{id}/end` | `{note}` |
| `POST /api/sessions/{id}/screenshot`, JSON body `{monitor?, x?, y?, width?, height?, maxWidth?}` (screen pixels; `monitor` -1 = whole desktop) | `{png (base64), x, y, width, height, imageWidth, imageHeight, cursor: {x, y}, monitors: [{x, y, width, height, primary}]}` |
| `POST /api/sessions/{id}/input`, JSON body `{action: click\|move\|drag\|scroll\|type\|key, x?, y?, x2?, y2?, button?, count?, amount?, horizontal?, text?, keys?}` (screen pixels) | `{ok: true}`; 422 with `{error}` when Windows refuses it |

Session ids are six characters, shown as `ABC-DEF`; dashes and case are ignored. Screenshots and input run one at a time per session but alongside a running command. Sessions also list the agent's `caps` (`exec`, `screen`, `input`); agents before 1.1 can only run commands.

## Limits

- Windows 10 and 11, x64 (ARM64 PCs run it under emulation).
- Secure screens (UAC prompts, the lock screen, the sign-in screen) cannot be captured or controlled; the person at the PC handles them.
- A non-elevated agent cannot send input to elevated windows (Windows blocks it); run the agent as administrator to control them.
- Screenshots are stills, not a video stream: take a new one after each action.
- Sessions live in the relay's memory; restarting the relay makes agents reconnect with the same session code, but a command in flight is lost.
