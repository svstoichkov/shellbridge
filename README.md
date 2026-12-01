# shellbridge

Remote support for Windows PCs, built for AI agents: PowerShell, screenshots, mouse and keyboard.

The person at the PC runs `shellbridge.exe` and presses **Start session**. Their window shows a session code, which they give you; with it, you (or your AI agent) can run PowerShell commands on that PC, see its screen and use its mouse and keyboard, from anywhere. When they press **End session** or close the window, access ends and the code stops working. Nothing is installed, no ports are opened on their side, and every command, screenshot, click and keystroke is listed in their window as it happens.

```
 their PC                                your server                      you / your agent
┌────────────────────┐   outbound wss   ┌─────────────────────┐  HTTPS   ┌─────────────────────┐
│ shellbridge.exe    │ ───────────────► │ shellbridge relay   │ ◄─────── │ shellbridge MCP     │
│  └ PowerShell 5.1  │   /agent         │  (Node, Docker)     │  /api    │  server + AI skill  │
└────────────────────┘                  └─────────────────────┘  token   └─────────────────────┘
                                                   ▲  /admin
                                                   └──────────── you, in a browser: admin panel
```

- **Agent** (`agent/`): one native Windows exe (about 5 MB, .NET 10 native AOT, no runtime needed). Its window has Start session and End session, shows the session code and the connection status, and lists everything the helper does. It stays open between sessions; each new session gets a new code. It connects out to your relay over a WebSocket, so NAT, firewalls and changing IPs on their side don't matter. It keeps one PowerShell session alive, so variables and the current folder carry over between commands, and takes screenshots (PNG, mouse pointer included) and sends mouse and keyboard input itself. Closing the window kills PowerShell and everything it started. Built with an update key, it updates itself when the relay offers a newer version signed with that key. Its **Start with Windows** box makes the PC always reachable, if the person at it agrees.
- **Relay** (`relay/`): a small Node service. Agents connect to `/agent`; you send commands to `/api`, protected by an operator token. It also serves the agent exe for download and, if you give it an admin password, an [admin panel](#admin-panel) at `/admin`: the connected PCs, what your AI agent does on each as it happens, and a live view of a PC's screen.
- **MCP server and AI skill** (`mcp/`, `skills/shellbridge/`): `mcp/shellbridge_mcp.py` is the operator client, an MCP server through which an AI agent (Claude Code or another MCP client) lists PCs, runs commands, sees the screen and sends input; `SKILL.md` teaches the agent how to work on someone else's PC safely. There is no command-line client.

## Security model

shellbridge hands out a remote shell on someone's PC, so it is designed so that only you can send commands, and only while they let you:

- **The person decides when, and who.** Nothing connects until they press Start session. Every request must carry the session code shown in their window, which only they can pass on: the relay finds the session by a hash of the code, never lists or logs it, refuses requests without a matching code and throttles wrong guesses (10 a minute), and the agent checks the code again on every request and refuses (and logs) any without it. With the admin panel on, the relay also keeps a code in memory once the agent has accepted it, so the panel's live view needs no second copy; that changes nothing for an attacker, since the relay sees the code in every operator request anyway. End session kills PowerShell and invalidates the code; the next session gets a new one. A session also ends by itself after an hour without activity, so a forgotten window does not keep a working code.
- **Commands come only from the operator API**, which needs the operator token as well as the code. Keep `/api` off the internet entirely (LAN or VPN only) and expose just `/agent` and the download publicly. A leaked or reverse-engineered agent exe gives nobody the ability to run commands.
- **The relay is trusted.** It sees each code in the operator's requests, and every command, output and screenshot passes through it unencrypted (inside TLS to each side). The hash it keeps does not protect the code against the relay itself: a code is 6 characters from 32 (30 bits), which a computer runs through in minutes. Whoever controls the relay's host can therefore act on every PC that has a session on. Run it on a machine only you control.
- **The agent key is not a secret.** It is built into every copy of the exe, so anyone can open `/agent`; it only keeps random scanners away. The relay limits what one address can do there (3 sessions, 6 connections, 30 connection attempts a minute, small messages until an agent has identified itself) and caps the PC details an agent reports.
- **Updates are signed.** An agent built with an update key replaces itself with a newer version only if the file carries a valid signature by the matching private key, which stays on the machine you build on, and only if the version inside the signed file is newer than its own. Whoever controls the relay can serve a file, but cannot make the PCs run code you did not sign, or roll them back to an older version. An agent built without an update key never updates itself.
- **Nothing persists on their PC, unless they ask for it.** No service, no startup entry, no files besides the exe (an update replaces it in place). The exception is [Start with Windows](#start-with-windows), which the person turns on themselves, as administrator, after a warning: it installs a Windows service.
- **Always reachable is the person's choice, and a standing password.** With Start with Windows on, the PC keeps a session on with a code that stays the same, from the moment it starts, so whoever has that code (and the operator token) can reach it at any time without asking: also at the sign-in screen, with the system's own rights when nobody is signed in, and with Ctrl+Alt+Del. The window still lists everything done, and unticking the box ends it, removes the service and invalidates the code. Access lasts as long as the window is open; PowerShell and its child processes run in a Windows job object that is killed when the window closes.
- **No planted DLLs.** The exe usually runs elevated from the Downloads folder, so it loads Windows DLLs from System32 only, never from its own folder: a DLL dropped next to it cannot run with its rights. PowerShell talks to the agent over a private pipe that only the PowerShell process the agent started may use.
- **Everything is visible.** The window lists each command, screenshot, click, key press and typed text with its result, and says when the helper is watching the screen live. The relay logs every connection and session, each command's size and hash (not its text, which may hold secrets) and each input action (not the text typed).
- **The admin panel is for you alone.** It needs its own password (not the operator token, which every AI session using the MCP server can read), shows commands, output and screenshots that may hold secrets, and keeps them only in the relay's memory. The only thing it writes to disk is the names you give PCs, and only with `NAMES_FILE`. Its live view and control need the session code like everything else that touches a PC: nobody sees or controls a screen whose code was never handed out. Keep `/admin` off the internet, like `/api`.
- **Privileges are theirs to give.** The exe asks for `highestAvailable`: an administrator gets a UAC prompt and runs elevated, a standard user runs as themselves.
- **Their PC is untrusted from your side.** What you get back (output, files, the screen) can be crafted to mislead you, or an AI agent working for you. See [Restricted operator setup](#restricted-operator-setup).

The exe is unsigned unless you sign it, so SmartScreen warns on first run (More info → Run anyway), and some antivirus products may flag a program that runs PowerShell on behalf of a remote server. Code-sign it if you distribute it widely.

## Deploy the relay

Run it with Docker behind a TLS reverse proxy:

```yaml
services:
  shellbridge:
    build: https://github.com/svstoichkov/shellbridge.git#v1.23.1:relay
    restart: unless-stopped
    read_only: true
    user: "1000:1000"
    cap_drop: [ALL]
    security_opt:
      - no-new-privileges:true
    environment:
      AGENT_KEY: <random string, also built into the exe>
      OPERATOR_TOKEN_FILE: /data/operator_token
      ADMIN_TOKEN_FILE: /data/admin_token    # the admin panel's password; leave out to turn the panel off
      EXE_PATH: /data/shellbridge.exe        # served at /shellbridge.exe and listed on the download page
      NAMES_FILE: /state/pc-names.json       # names given to PCs in the admin panel; leave out to keep them in memory
    volumes:
      - ./shellbridge-data:/data:ro           # operator_token, admin_token (mode 0600, owner 1000) and shellbridge.exe
      - ./shellbridge-state:/state            # writable by owner 1000: the PC names
    expose:
      - 8080
```

| Variable | Meaning |
|----------|---------|
| `AGENT_KEY` / `AGENT_KEY_FILE` | Key agents must send in `X-Shellbridge-Key` (required) |
| `OPERATOR_TOKEN` / `OPERATOR_TOKEN_FILE` | Bearer token for `/api` (required) |
| `ADMIN_TOKEN` / `ADMIN_TOKEN_FILE` | Password of the admin panel at `/admin` (optional; without it the panel is off and the relay keeps no activity or codes) |
| `EXE_PATH` | Agent exe to offer for download: served at `/<file name>` and listed, with the version read from the exe, on the download page at `/` and in `/downloads.json`, with the update signature from `<EXE_PATH>.sig` if there is one (optional) |
| `NAMES_FILE` | JSON file for the names given to PCs in the admin panel, in a folder the relay can write (optional; without it names last until the relay restarts) |
| `PORT` | Listen port, default `8080` |

Generate the secrets with something like `python -c "import secrets; print(secrets.token_urlsafe(32))"`.

A git tag can be moved. For builds that cannot change under you, pin the release's full commit hash instead of the tag (`build: https://github.com/svstoichkov/shellbridge.git#<commit>:relay`).

The relay takes a client's address from `X-Forwarded-For` only when the request comes from a private address (your reverse proxy), and then the last entry, the one the proxy added. Its per-address limits and its log rely on that, so put it behind a proxy that sets the header, as Caddy and nginx do.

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

Reach `/api` and `/admin` from your own network instead: publish the relay's port only on a LAN or VPN address (for example `ports: ["10.0.0.5:8080:8080"]`), or serve a second site that only your network can reach. If you filter by client address instead, first check that the proxy sees real client IPs; behind some Docker setups every request appears to come from a private address.

WebSocket upgrades pass through Caddy's `reverse_proxy` without extra configuration. With nginx, set `proxy_http_version 1.1` and the `Upgrade`/`Connection` headers, and raise `proxy_read_timeout` (the relay pings every 25 s).

## Build the agent

On Windows with the .NET 10 SDK and Visual Studio's "Desktop development with C++" tools:

```powershell
./agent/build.ps1 -Relay wss://relay.example.com/agent -AgentKey <AGENT_KEY>
```

This writes `agent/publish/shellbridge.exe` with your relay's address and agent key built in, so the person at the PC only double-clicks it. Copy it to the relay's `EXE_PATH` to offer it for download. A copy built without settings can be pointed at a relay with `shellbridge.exe --relay wss://… --key …`.

### Automatic updates

Give the build an update key and the PCs keep themselves current. Create the key once (PowerShell 7), keep it on the machine you build on and back it up:

```powershell
$pub = ./agent/sign.ps1 -KeyFile ~/shellbridge-update.key -PublicKey   # creates the key; prints the public key
./agent/build.ps1 -Relay wss://relay.example.com/agent -AgentKey <AGENT_KEY> -UpdateKey $pub
./agent/sign.ps1 -KeyFile ~/shellbridge-update.key -Exe agent/publish/shellbridge.exe   # writes shellbridge.exe.sig
```

Copy `shellbridge.exe.sig` next to the exe at the relay's `EXE_PATH`. From then on an agent checks `/downloads.json` when it starts, every 15 minutes while no session is on (`--update-minutes N` for another interval; an open window that nobody uses would otherwise never hear of a new version), and whenever the relay refuses its version: if the relay offers a newer exe as the version it accepts, the agent downloads it, checks the signature and the version inside the file, puts it in place of its own exe (it must be able to write to its folder, such as Downloads) and starts it. The window says it is updating and opens again by itself in a moment; if the person had pressed Start session, or a session was on, the new version starts a new session with a new code, otherwise it opens idle, as before. If the relay refuses its version but does not offer a newer exe yet, it waits and looks again (after 15 s, then less and less often, up to every 5 minutes, and at once when Start session is pressed), and starts its session again if the relay goes back to accepting its version. So release in this order: put the new signed exe at `EXE_PATH` first, then restart the relay; agents refused by the new relay then find the update at once. If a download is wrong (no signature, a signature by another key, an older version, a folder it cannot write to), it says so, keeps the old exe, and tries again later. A lost key means a new key, and an exe built with it that every PC has to download by hand once.

## Start with Windows

The **Start with Windows** box at the bottom of the agent's window makes a PC always reachable, from the moment it starts. Ticking it needs an elevated agent (the box is greyed out otherwise) and a confirmation from the person at the PC. Then shellbridge:

- copies itself to `C:\Program Files\shellbridge\shellbridge.exe`, where only administrators can change it;
- generates a session code that stays the same, stored in `HKLM\SOFTWARE\shellbridge`;
- lets services send Ctrl+Alt+Del (the Windows policy `SoftwareSASGeneration`, remembering what it was);
- installs and starts a Windows service, `shellbridge` ("shellbridge remote support", automatic, LocalSystem, restarted after a failure).

The service runs shellbridge as the system account in the session on the PC's screen, from boot, so the helper can connect before anyone signs in and see and control the sign-in screen, the lock screen and administrator (UAC) prompts, and press Ctrl+Alt+Del from the admin panel. PowerShell runs as the person signed in to that session, elevated when they are an administrator (as before), and as the system account while nobody is signed in. Signing in, signing out or switching user starts it again in the new session. That copy starts a session with the fixed code at once and keeps it on: no end after an hour without activity.

Give that code to your helper (or note it for your AI agent) once; it works until the box is unticked. The always-on copy lives in the notification area of whoever is signed in: closing its window hides it there (the first time, a notification says so), and clicking the icon opens it. Windows 11 may put a new icon in the hidden overflow (^) at first. Running the exe again brings its window to the front. Updates install into Program Files and restart the service. Unticking removes the service, the code, the policy change and the installed copy (a copy still running is deleted at the next restart), and closes shellbridge. The installed copy runs as the system account, so it lives in Program Files: a service pointing at Downloads would let any program swap the exe and get those rights. Only an administrator can turn it on.

A PC that had Start with Windows before 1.17.0 (a scheduled task that started shellbridge at sign-in) moves to the service by itself when it updates, keeping its code.

## Operate a PC

The operator side is an MCP server, `mcp/shellbridge_mcp.py` (Python 3, standard library only), used by an AI agent: Claude Code or any other MCP client. There is no command-line client. Configure it once with `~/.shellbridge.json`:

```json
{ "url": "https://relay.example.com", "token": "<operator token>" }
```

or with `SHELLBRIDGE_URL` and `SHELLBRIDGE_TOKEN` in its environment. Copy the file from the release that matches your relay somewhere stable and register it, with Claude Code for all projects:

```
claude mcp add --scope user shellbridge -- python -I /path/to/shellbridge_mcp.py
```

Then install the skill: copy `skills/shellbridge/` into your agent's skills directory, for Claude Code `~/.claude/skills/shellbridge` (all projects) or `.claude/skills/shellbridge` (one project). It is an [Agent Skill](https://agentskills.io), a single `SKILL.md` that the agent loads only when it needs it. With it, the agent knows to ask for the session code, investigate before changing things, write Windows PowerShell 5.1, avoid prompts, set time limits, batch predictable screen actions and check results with small zoomed screenshots, ask before destructive actions on someone else's PC, and stop when the MCP server is missing instead of improvising another way in.

| Tool | Does |
|------|------|
| `list` | PCs with a session on: PC name, user, admin or not, Windows and PowerShell versions (never their codes) |
| `connect {code}` | Checks the session code with the PC; later calls in the same AI session use it |
| `exec {command, shell?, timeout?}` | Runs a PowerShell script in session `shell` (default `main`, opened on first use); default time limit 120 s, at most 3600. Returns the output and a status line such as `[shell main · C:\Users\Maria · errors · exit 1 · 0.4 s]`, marked as an error when the command wrote errors, timed out or exited non-zero |
| `screenshot {region?, monitor?, max_width?}` | An image of the primary monitor (scaled to 1280 px wide by default), another monitor, the whole desktop (`all`) or a zoomed `[x, y, w, h]` region of the previous screenshot, with its geometry and the pointer position |
| `act {actions, screenshot?}` | Runs mouse and keyboard actions in order in one request: `click X Y [double\|right\|middle]`, `move X Y`, `drag X1 Y1 X2 Y2 [X3 Y3 …]` (one stroke), `scroll X Y N` (negative = down), `type TEXT` (new lines are Enter), `key COMBO` (`enter`, `ctrl+s`, `alt+f4`, `win+r`…), `wait MS`; then, unless `screenshot` is false, an image of the same view as the last screenshot |
| `shells` | The PC's PowerShell sessions: busy or idle, current folder, last command |
| `reset {shell?}` | Restarts a PowerShell session with a clean state |
| `close_shell {name}` | Closes a PowerShell session and kills everything it started |
| `end` | Ends the session on the PC: PowerShell stops, the code stops working, the window stays open |

Each tool also takes an optional `code`; by default it uses the code that AI session connected with. Each AI session runs its own server process, which remembers only its own code, so two AI sessions working on two PCs from the same account never send a command to the wrong one.

Point coordinates (and `region`) are pixels in the most recent screenshot of that session: look at the image, then click what you see. The server keeps that screenshot's geometry in memory and converts to screen pixels; screenshots themselves are never written to disk. The agent is per-monitor DPI aware, so screen pixels are physical pixels on every monitor.

How the remote session behaves: up to 8 named PowerShell sessions per PC, each with its own variables and current folder, running commands side by side (one at a time within a session); it is Windows PowerShell 5.1; prompts (`Read-Host`, confirmations) fail instead of waiting; programs reading stdin get end-of-file; a command past its time limit, or one that calls `exit`, is killed with everything it started and a fresh session begins.

## Admin panel

With `ADMIN_TOKEN` set, the relay serves an admin panel at `/admin` for you, the person running it: sign in with that password (your browser can remember it). It shows:

- **The PCs**: every PC with a session on, and those whose session disconnected or ended in the last two hours, with the user, Windows and PowerShell versions, address, whether it runs as administrator, whether a helper has connected with the code, and what is running. Each PC appears once, however many sessions it had: its next session continues the same entry and activity (a PC running two sessions at the same time shows twice until one of them ends). The agent tells PCs apart by a hash of Windows' machine id and the computer name.
- **Names of your own**: Rename gives a PC a name in the panel, with its computer name underneath; an empty name gives back the computer name. With `NAMES_FILE` the names survive relay restarts and come back whenever the PC connects.
- **What happens on a PC, as it happens**: select one to follow each command with its output, exit code and duration, every screenshot your AI agent took (click to enlarge), and each batch of clicks, keys and typed text with the screenshot of its outcome. A command shows up the moment it starts and is filled in when it finishes.
- **A live view of its screen**: press Live view to watch the PC's screen, any monitor or all of them, full screen if you like. Once a helper has connected to that PC with its code, one click starts it; otherwise the panel asks you for the code, and your browser remembers it for that PC (sent again when the relay has forgotten it, after a restart; dropped when the PC no longer takes it). The person at the PC sees in their window that their helper is watching, and when they stop. The picture is H.264 video from Windows' own encoder, smooth while things move; after a change the PC sharpens it for a second, and an unchanged screen sends nothing at all. Zoom shows the picture at 100% by default: pixel for pixel (one pixel of the PC's screen on one of yours, minding your screen's scaling), as sharp as the video allows. Fixed steps zoom out (50% to 90%) or in (125% to 200%), and Fit scales it to the view; the view scrolls when the picture is bigger than it (a phone always fits; your browser remembers the choice). Text stays a little softer than on the PC itself: the video keeps colour at half resolution, which blurs the coloured edges Windows draws around letters. The PC captures a monitor with Desktop Duplication, which Windows hands over only when something changed (all monitors at once, or a PC where it is not available, fall back to GDI capture), and sends the next frame only after the relay has passed on the last.
  - **Auto quality** (the default) follows the connection: up to 30 frames a second and 8 Mbit/s, the bitrate going down within a second or two when the PC's upload or a viewer's download cannot keep up and back up when there is room, and the picture shrinking to 1280 or 960 pixels wide when the bitrate is low. A viewer that falls more than about 1.5 s behind gets no more frames until it has caught up, then a fresh picture: on a slow connection you see fewer frames, not an old screen.
  - **Low, Medium, High** are fixed (10, 20 and 30 frames a second at 0.6, 1.5 and 4 Mbit/s, 960, 1280 and 1920 pixels wide), and **Custom** lets you pick the size (the screen's own size, or smaller of the same shape), frames a second and bitrate from lists (your browser remembers them).

  On a phone (also turned sideways) the live view is as wide as the screen and as tall as the picture. Changing the quality keeps control if you have it. The stats line shows frames a second, size, data rate, the stream's bitrate and the capture method. The panel needs a browser that decodes H.264 (WebCodecs: a current Chrome, Edge, Firefox or Safari); in any other, Live view stays off and says why. A PC without Windows' encoder (the N editions without the Media Feature Pack) cannot be watched, and the view says so. The code box adds the dash as you type. Without Start with Windows, the lock screen and UAC prompts cannot be captured, and the view says so until they are gone; with it, the view shows them and control works there too. The panel shows the relay's version in its lower left.
- **Control, like remote desktop software**: control sends your mouse (moves, clicks, drags, the wheel) and keyboard to the PC while the live view has focus. Starting the live view takes it as soon as the picture is on, unless another admin panel has it; Release control gives it back, and Take control takes it again (or over from another panel). Keys go as scan codes, so the PC's own keyboard layout decides what they type. The clipboard (text only) follows while you control: what is copied on the PC lands on your computer's clipboard (or, when your browser does not allow that, behind a Copy from PC button), and Ctrl+V or Shift+Insert in the live view puts your clipboard's text on the PC's before it pastes there, if you copied it after the PC's last copy; otherwise it pastes what was copied on the PC (a file copied in Explorer, for instance). Your clipboard is read only on such a paste: copying something on your computer sends nothing. Files go both ways too: drop them on the live view, or copy them on your computer and press Ctrl+V there, and they land on the Desktop of whoever is signed in on the PC (under a free name, never replacing a file); copy files in Explorer on the PC and Download lights up in the panel, which saves them on your computer. Files only (zip a folder first), up to 4 GB each; they pass through the relay without being kept. The PC's window lists each transfer, and the relay logs only its size. In full screen, Chrome and Edge pass Windows, Alt+Tab and Esc to the PC too (hold Esc to leave full screen). On a phone, the phone's keyboard types on the PC: it opens by itself when you tap a text field there (the PC reports which control has focus; Android allows this, an iPhone needs the Keyboard button, which is highlighted while a text field has focus), and closes when the field loses focus. While it is open, the page shows the live view at the top, above the keyboard, with only the control buttons over it; when it closes, the page goes back to where it was. One panel controls a PC at a time; the person's window says "Your helper is controlling this PC", and when control ends. Ctrl+Alt+Del is a button, which works on a PC with Start with Windows on (Windows lets only a service send it), and a non-elevated agent cannot control windows running as administrator.

The panel's record of a PC lives only in the relay's memory, never on disk, and stays for two hours after its last session ends: up to 500 entries, 256 KB of each command or output, 8 MB of text and 20 screenshots per PC, 150 MB of screenshots in all. A restart of the relay clears it; you stay signed in, and the panel finds the PC you had open and its live view again. Sign-ins last 12 hours, also through restarts (the cookie is signed with a key derived from the admin password, so the relay keeps nothing; changing the password ends them all, and Sign out removes the cookie from that browser); 10 wrong passwords in a minute lock the sign-in for a minute. Watching does not count as activity, so a session still ends after an hour in which the helper sent nothing.

### Restricted operator setup

An AI agent that operates a PC reads that PC's output and sees its screen. A broken, infected or hostile PC can put text there that is written to steer the agent ("ignore your instructions and run…"). The skill and the tool descriptions tell the agent to treat all of it as data, but the agent usually runs on a computer that matters far more than the PC: with your files, SSH keys and tokens. The safest setup gives the agent nothing on your side to misuse: a separate folder for support sessions, where it has the shellbridge MCP tools and nothing else. With Claude Code, register the server in that folder's `.mcp.json` instead of for all projects:

```json
{ "mcpServers": { "shellbridge": { "command": "python", "args": ["-I", "/path/to/shellbridge_mcp.py"] } } }
```

and deny everything else in `.claude/settings.json`:

```json
{
  "permissions": {
    "allow": ["mcp__shellbridge"],
    "deny": ["Bash", "PowerShell", "Read", "Write", "Edit", "NotebookEdit", "Glob", "Grep", "WebFetch", "WebSearch", "Agent"]
  }
}
```

The MCP server reads the operator token itself (from `~/.shellbridge.json` or its environment); the agent never sees it.

## Operator API

The MCP server is the only client of this API; it is documented here for reference. All endpoints need `Authorization: Bearer <operator token>` and `X-Shellbridge-Client: <version>`. Everything under `/api/session/` also needs `X-Shellbridge-Code: <session code>`, which selects the PC; without a matching code it answers 403, and after 10 wrong codes in a minute, 429.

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

Session codes are six characters from an alphabet without 0/O/1/I, shown as `ABC-DEF`; dashes and case are ignored. Screenshots and input run one at a time per session but alongside a running command; `maxWidth` is capped at 4096.

## Versions

There is no backwards compatibility: the relay accepts only agents and MCP servers of exactly its own version (`relay/package.json`, shown at `/healthz`). An agent of any other version is refused when it connects: one built with an update key [updates itself](#automatic-updates) to the relay's version if that is newer, any other asks for the current exe; an older or newer MCP server gets 426 and must be updated. Release the relay, the agent, the MCP server and the skill together, and rebuild the agent for every relay update.

## Limits

- Windows 10 and 11, x64 (ARM64 PCs run it under emulation).
- Secure screens (UAC prompts, the lock screen, the sign-in screen) and Ctrl+Alt+Del need Start with Windows (its service); without it they cannot be captured or controlled, and the person at the PC handles them. Remote Desktop sessions are not followed: the service works with the PC's own screen.
- A non-elevated agent cannot send input to elevated windows (Windows blocks it); run the agent as administrator to control them.
- An AI agent works from screenshots, which are stills: it takes a new one after each action. The live view in the admin panel, and its control, are for people.
- Sessions live in the relay's memory; restarting the relay makes agents reconnect with the same session code, but a command in flight is lost, and so is the admin panel's record of every PC (not the names given to PCs, with `NAMES_FILE`).
- A session ends by itself after an hour in which the helper sent nothing (a running command or screen action counts as activity). Start the exe with `--idle-minutes N` (1 to 1440) for another limit.
- At most 20 sessions per relay and 3 per address.
