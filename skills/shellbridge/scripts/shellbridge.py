#!/usr/bin/env python3
"""shellbridge operator CLI: run PowerShell on, and see and control, a PC that has a shellbridge session on.

The person at the PC presses Start session and gives you the session code shown in their
window. Nothing works without that code.

  shellbridge.py list                         PCs with a session on (no codes)
  shellbridge.py wait [-t SECONDS]            wait until a PC starts a session
  shellbridge.py connect CODE                 check the code with the PC
  shellbridge.py exec [-p SHELL] [-t SEC] [CMD]   run CMD (or the script on stdin when CMD is omitted)
  shellbridge.py shells                       the PC's PowerShell sessions: busy or idle, current folder
  shellbridge.py reset [-p SHELL]             restart a PowerShell session (clears its variables)
  shellbridge.py close-shell SHELL            close a PowerShell session and everything it started
  shellbridge.py end                          end the session on the PC (its window stays open)

  shellbridge.py screenshot [-o FILE] [--monitor N|all] [--region X Y W H] [--max-width PX]
  shellbridge.py click X Y [--right|--middle] [--double] [--shot]
  shellbridge.py move X Y [--shot]
  shellbridge.py drag X1 Y1 X2 Y2 [X3 Y3 ...] [--shot]      a path through all the points
  shellbridge.py scroll X Y AMOUNT [--horizontal] [--shot]  AMOUNT in wheel notches, positive = up/right
  shellbridge.py type TEXT [--shot]                         (or the text on stdin)
  shellbridge.py key COMBO [--shot]                         e.g. enter, ctrl+s, alt+f4, win+r, ctrl+shift+esc
  shellbridge.py do ACTION [ACTION ...] [--shot]            several actions in one request (or one per line on stdin)

ACTION for `do` is a quoted string like the commands above: "click 412 230", "click 412 230 double",
"click 412 230 right", "move X Y", "drag X1 Y1 X2 Y2 ...", "scroll X Y -3", "scroll X Y 2 horizontal",
"type some text", "key ctrl+s", "wait 500" (milliseconds).
--shot takes a screenshot right after the actions, of the same view as the last screenshot.

PowerShell sessions ("shells") are named and opened on first use: exec runs in `main` unless
-p NAME (or env SHELLBRIDGE_SHELL) picks another. Each has its own variables and folder, and
commands in different shells run at the same time; at most 8 per PC.

Every command after `connect` needs the session code: -c CODE, or env SHELLBRIDGE_CODE. Nothing
remembers a "current" PC, so two helpers (or two AI sessions) on two PCs never mix them up.
X/Y (and --region) are pixels in the most recent screenshot of that session; add --screen to
give physical screen coordinates instead. Screenshots and their geometry are kept in a private
per-user folder (%LOCALAPPDATA%\\shellbridge, or ~/.local/state/shellbridge) for a day, and
deleted at `end`.

Configuration, first match wins:
  --url / --token
  env SHELLBRIDGE_URL / SHELLBRIDGE_TOKEN
  ~/.shellbridge.json   {"url": "https://relay.example.com", "token": "<operator token>"}
"""
import argparse
import base64
import http.client
import json
import os
import re
import sys
import time
import urllib.parse
from datetime import datetime
from pathlib import Path

# The relay accepts only an operator CLI of exactly its own version.
VERSION = '1.5.1'
CONFIG_FILE = Path.home() / '.shellbridge.json'
# Screenshots of someone else's screen: kept per user, never in a shared temp folder, and not for long.
STATE_DIR = (Path(os.environ['LOCALAPPDATA']) if os.name == 'nt' and os.environ.get('LOCALAPPDATA')
             else Path(os.environ.get('XDG_STATE_HOME') or Path.home() / '.local' / 'state')) / 'shellbridge'
KEEP_SECONDS = 24 * 3600


class ShellbridgeError(Exception):
    pass


def normalize(code):
    return re.sub(r'[^A-Z0-9]', '', (code or '').upper())


def display(code):
    return f'{code[:3]}-{code[3:]}' if len(code) == 6 else code


class Relay:
    """The operator API. Keeps one HTTPS connection open for as long as the object lives."""

    def __init__(self, url=None, token=None):
        file_cfg = {}
        if CONFIG_FILE.exists():
            try:
                file_cfg = json.loads(CONFIG_FILE.read_text(encoding='utf-8'))
            except ValueError as e:
                raise ShellbridgeError(f'{CONFIG_FILE}: invalid JSON ({e})')
        self.url = (url or os.environ.get('SHELLBRIDGE_URL') or file_cfg.get('url') or '').rstrip('/')
        self.token = (token or os.environ.get('SHELLBRIDGE_TOKEN') or file_cfg.get('token') or '').strip()
        if not self.url or not self.token:
            raise ShellbridgeError(f'not configured: set SHELLBRIDGE_URL and SHELLBRIDGE_TOKEN, or write {CONFIG_FILE} '
                                   '({"url": "https://relay.example.com", "token": "..."})')
        self._parts = urllib.parse.urlsplit(self.url)
        self._conn = None

    def _connection(self, timeout):
        if self._conn is None:
            cls = http.client.HTTPSConnection if self._parts.scheme == 'https' else http.client.HTTPConnection
            self._conn = cls(self._parts.hostname, self._parts.port, timeout=timeout)
        self._conn.timeout = timeout
        if self._conn.sock is not None:
            self._conn.sock.settimeout(timeout)
        return self._conn

    def call(self, method, path, body=None, timeout=30, code=None):
        headers = {'Authorization': 'Bearer ' + self.token, 'X-Shellbridge-Client': VERSION}
        if code:
            headers['X-Shellbridge-Code'] = code
        data = None
        if isinstance(body, (dict, list)):
            data, headers['Content-Type'] = json.dumps(body).encode('utf-8'), 'application/json'
        elif body is not None:
            data, headers['Content-Type'] = body.encode('utf-8'), 'text/plain; charset=utf-8'
        full = self._parts.path.rstrip('/') + path
        for attempt in (1, 2):  # a kept-open connection may have been closed by the server
            try:
                conn = self._connection(timeout)
                conn.request(method, full, body=data, headers=headers)
                resp = conn.getresponse()
                raw = resp.read()
                break
            except (http.client.RemoteDisconnected, ConnectionError, BrokenPipeError, http.client.CannotSendRequest) as e:
                self.close()
                if attempt == 2:
                    raise ShellbridgeError(f'relay unreachable ({self.url}): {e}')
            except OSError as e:
                self.close()
                raise ShellbridgeError(f'relay unreachable ({self.url}): {e}')
        try:
            payload = json.loads(raw.decode('utf-8')) if raw else {}
        except ValueError:
            payload = {'error': raw[:200].decode('utf-8', 'replace')}
        if resp.status >= 400:
            raise ShellbridgeError(f"relay: {resp.status} {payload.get('error') or resp.reason}")
        return payload

    def close(self):
        if self._conn is not None:
            self._conn.close()
            self._conn = None

    def session(self, action, code, body=None, timeout=30, query=None):
        q = '?' + urllib.parse.urlencode(query) if query else ''
        return self.call('POST', f'/api/session/{action}{q}', body if body is not None else '', timeout, code)


# ---------------------------------------------------------------- state

def current_code(given=None):
    """The code from -c, else env SHELLBRIDGE_CODE. There is deliberately no remembered "current" code."""
    code = normalize(given or os.environ.get('SHELLBRIDGE_CODE', ''))
    if not code:
        raise ShellbridgeError('no session code: pass -c CODE with the code shown in the shellbridge window '
                               '(or set SHELLBRIDGE_CODE); ask the person at the PC for it if you do not have it')
    return code


def state_dir():
    """The private state folder: created owner-only, and refused if someone else owns it."""
    STATE_DIR.mkdir(mode=0o700, parents=True, exist_ok=True)
    if os.name != 'nt':
        st = STATE_DIR.lstat()
        if STATE_DIR.is_symlink() or st.st_uid != os.getuid():
            raise ShellbridgeError(f'{STATE_DIR} is not a folder owned by you: remove it and try again')
        if st.st_mode & 0o077:
            STATE_DIR.chmod(0o700)
    return STATE_DIR


def clean_state(code=None):
    """Deletes screenshots and geometry older than a day, or all of one session's (at `end`)."""
    if not STATE_DIR.exists():
        return
    cutoff = time.time() - KEEP_SECONDS
    for f in STATE_DIR.iterdir():
        if f.suffix not in ('.png', '.json') or not f.is_file():
            continue
        try:
            if (code and f.name.startswith(code)) or f.stat().st_mtime < cutoff:
                f.unlink()
        except OSError:
            pass


def state_file(code):
    return STATE_DIR / f'{code}.json'


def load_state(code):
    f = state_file(code)
    return json.loads(f.read_text(encoding='utf-8')) if f.exists() else None


def to_screen(code, x, y, screen=False):
    """Maps a point from the last screenshot's pixels to physical screen pixels."""
    if screen:
        return int(x), int(y)
    g = load_state(code)
    if not g:
        raise ShellbridgeError('no screenshot in this session yet: take one first, or use screen coordinates')
    return (g['x'] + round(float(x) * g['width'] / g['imageWidth']),
            g['y'] + round(float(y) * g['height'] / g['imageHeight']))


# ---------------------------------------------------------------- operations (shared with the MCP server)

def describe(s):
    admin = 'admin' if s['elevated'] else 'not admin'
    busy = ', busy' if s.get('busy') else ''
    return (f"{s['host']}  {s['user']} ({admin}{busy})\n"
            f"    {s['os']}, PowerShell {s['ps']}, agent {s['agent']}, from {s['ip']}, since {s['connectedAt']}")


def list_text(relay):
    sessions = relay.call('GET', '/api/sessions')
    if not sessions:
        return 'no PC has a session on'
    return '\n'.join(describe(s) for s in sessions) + '\n(connecting to one takes the session code shown in its window)'


def connect(relay, code):
    code = normalize(code)
    if not code:
        raise ShellbridgeError('give the session code shown in the shellbridge window, e.g. ABC-DEF')
    info = relay.session('connect', code, timeout=30)
    return f'connected to {display(code)}: {describe(info)}'


def run_exec(relay, code, script, shell='main', timeout=120):
    """Returns (output, status line, failed)."""
    r = relay.session('exec', code, script, timeout=timeout + 75, query={'timeout': timeout, 'shell': shell})
    bits = [f"shell {r.get('shell') or shell}"]
    if r.get('cwd'):
        bits.append(r['cwd'])
    if r.get('timedOut'):
        bits.append('TIMED OUT')
    elif r.get('hadErrors'):
        bits.append('errors')
    if r.get('exitCode') is not None:
        bits.append(f"exit {r['exitCode']}")
    if r.get('truncated'):
        bits.append('output truncated')
    bits.append(f"{r.get('durationMs', 0) / 1000:.1f} s")
    status = '[' + ' · '.join(bits) + ']'
    if r.get('note'):
        status += '\n[' + r['note'] + ']'
    failed = bool(r.get('hadErrors') or r.get('timedOut') or r.get('exitCode') not in (None, 0))
    return r.get('output', ''), status, failed


def shot_request(code, region=None, screen=False, monitor=None, max_width=1280):
    """The screenshot body: a region (in last-screenshot pixels unless screen), a monitor, or the primary monitor."""
    body = {'maxWidth': int(max_width)}
    if region:
        x, y = to_screen(code, region[0], region[1], screen)
        x2, y2 = to_screen(code, region[0] + region[2], region[1] + region[3], screen)
        body.update(x=x, y=y, width=max(1, x2 - x), height=max(1, y2 - y))
    elif monitor is not None:
        body['monitor'] = -1 if str(monitor) == 'all' else int(monitor)
    return body


def save_shot(code, shot, request, output=None, keep_file=True):
    """Remembers the screenshot's geometry (for coordinates) and request (for --shot) and, with keep_file,
    writes the PNG; returns (path or None, png, summary)."""
    png = base64.b64decode(shot['png'])
    meta = {k: v for k, v in shot.items() if k != 'png'}
    if not meta.get('width') or not meta.get('imageWidth') or not meta.get('height') or not meta.get('imageHeight'):
        raise ShellbridgeError('the PC sent a screenshot without its size')
    state_dir()
    clean_state()
    out = None
    if keep_file or output:
        out = Path(output) if output else STATE_DIR / f'{code}-{datetime.now():%Y%m%d-%H%M%S-%f}.png'
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(png)
    state_file(code).write_text(json.dumps({**meta, 'request': request}), encoding='utf-8')
    scale = meta['imageWidth'] / meta['width']
    lines = [f"image {meta['imageWidth']}x{meta['imageHeight']} = screen {meta['width']}x{meta['height']} at {meta['x']},{meta['y']}"
             f" (scale {scale:.3f}); coordinates now refer to this image"]
    cur = meta.get('cursor') or {}
    if cur:
        ix = round((cur['x'] - meta['x']) * scale)
        iy = round((cur['y'] - meta['y']) * scale)
        inside = 0 <= ix < meta['imageWidth'] and 0 <= iy < meta['imageHeight']
        lines.append(f'mouse at {ix},{iy} in the image' if inside else f"mouse is outside this image (screen {cur['x']},{cur['y']})")
    mons = meta.get('monitors') or []
    if len(mons) > 1:
        lines.append('monitors: ' + '; '.join(
            f"{i}: {m['width']}x{m['height']} at {m['x']},{m['y']}{' (primary)' if m['primary'] else ''}"
            for i, m in enumerate(mons)))
    return out, png, '\n'.join(lines)


def screenshot(relay, code, region=None, screen=False, monitor=None, max_width=1280, output=None, keep_file=True):
    request = shot_request(code, region, screen, monitor, max_width)
    shot = relay.session('screenshot', code, request, timeout=90)
    return save_shot(code, shot, request, output, keep_file)


def parse_action(code, spec, screen=False):
    """One action string ("click 10 20 double", "drag 1 2 3 4 5 6", "type hello", ...) as a relay action."""
    spec = spec.strip()
    if not spec:
        raise ShellbridgeError('empty action')
    verb, _, rest = spec.partition(' ')
    verb = verb.lower()
    if verb == 'type':
        return {'action': 'type', 'text': rest}, f'typed {len(rest)} characters'
    if verb == 'key':
        if not rest.strip():
            raise ShellbridgeError('key needs a key or combination, e.g. key ctrl+s')
        return {'action': 'key', 'keys': rest.strip()}, f'pressed {rest.strip()}'
    words = rest.split()
    flags = {w.lower() for w in words if not re.fullmatch(r'-?\d+(\.\d+)?', w)}
    nums = [float(w) for w in words if re.fullmatch(r'-?\d+(\.\d+)?', w)]

    def point(i):
        return list(to_screen(code, nums[i], nums[i + 1], screen))

    if verb == 'wait':
        return {'action': 'wait', 'ms': int(nums[0]) if nums else 500}, f'waited {int(nums[0]) if nums else 500} ms'
    if verb in ('click', 'move') and len(nums) >= 2:
        x, y = point(0)
        if verb == 'move':
            return {'action': 'move', 'x': x, 'y': y}, f'moved to screen {x},{y}'
        button = 'right' if 'right' in flags else 'middle' if 'middle' in flags else 'left'
        count = 2 if 'double' in flags else 1
        return ({'action': 'click', 'x': x, 'y': y, 'button': button, 'count': count},
                f"{'double-' if count == 2 else ''}{button}-clicked at screen {x},{y}")
    if verb == 'drag' and len(nums) >= 4 and len(nums) % 2 == 0:
        pts = [point(i) for i in range(0, len(nums), 2)]
        return ({'action': 'drag', 'points': pts},
                f'dragged through {len(pts)} points from screen {pts[0][0]},{pts[0][1]} to {pts[-1][0]},{pts[-1][1]}')
    if verb == 'scroll' and len(nums) >= 3:
        x, y = point(0)
        return ({'action': 'scroll', 'x': x, 'y': y, 'amount': int(nums[2]), 'horizontal': 'horizontal' in flags},
                f'scrolled {int(nums[2])} at screen {x},{y}')
    raise ShellbridgeError(f"can't read the action {spec!r}: use click X Y [double|right], move X Y, drag X1 Y1 X2 Y2 [...], "
                           'scroll X Y AMOUNT [horizontal], type TEXT, key COMBO or wait MS')


def act(relay, code, specs, shot=False, screen=False, output=None, keep_file=True):
    """Runs actions in one request; with shot, also returns a screenshot of the same view as the last one.
    Returns (lines, shot tuple or None, ok)."""
    parsed = [parse_action(code, s, screen) for s in specs]
    body = {'actions': [p[0] for p in parsed]}
    request = None
    if shot:
        last = load_state(code) or {}
        request = last.get('request') or {'maxWidth': 1280}
        body['screenshot'] = request
    r = relay.session('input', code, body, timeout=150)
    done = r.get('done', 0)
    lines = [p[1] for p in parsed[:done]]
    if r.get('error'):
        lines.append(f"stopped: {r['error']}")
    shot_out = None
    if r.get('shot'):
        shot_out = save_shot(code, r['shot'], request, output, keep_file)
    elif r.get('shotError'):
        lines.append(f"no screenshot: {r['shotError']}")
    return lines, shot_out, bool(r.get('ok'))


def shells_text(relay, code):
    shells = relay.session('shells', code).get('shells', [])
    if not shells:
        return 'no PowerShell sessions open (the next exec opens main)'
    out = []
    for s in shells:
        state = 'busy' if s.get('busy') else 'idle'
        last = f", last command {s['lastCommandAt']}" if s.get('lastCommandAt') else ''
        cwd = f"  {s['cwd']}" if s.get('cwd') else ''
        out.append(f"{s['name']:<12} {state}{cwd}{last}")
    return '\n'.join(out)


def end(relay, code):
    note = relay.session('end', code, timeout=30).get('note', '')
    clean_state(code)
    return note


# ---------------------------------------------------------------- command line

def shell_name(given):
    return given or os.environ.get('SHELLBRIDGE_SHELL') or 'main'


def print_shot(shot_out):
    path, _, summary = shot_out
    print(path)
    print(summary)


def main():
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding='utf-8', errors='replace')
    if sys.stdin is not None:
        # Scripts and text arrive as UTF-8 (a BOM is dropped), not in the Windows code page.
        sys.stdin.reconfigure(encoding='utf-8-sig', errors='replace')
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--url', help='relay base URL (operator side), e.g. https://relay.example.com')
    p.add_argument('--token', help='operator token')
    sub = p.add_subparsers(dest='action', required=True)

    def add(name, session=True, screen=False, shot=False):
        sp = sub.add_parser(name)
        if session:
            sp.add_argument('-c', '--code', help='session code from the shellbridge window (or env SHELLBRIDGE_CODE)')
        if screen:
            sp.add_argument('--screen', action='store_true', help='coordinates are physical screen pixels')
        if shot:
            sp.add_argument('--shot', action='store_true', help='take a screenshot right after (same view as the last one)')
        return sp

    add('list', session=False)
    add('wait', session=False).add_argument('-t', '--timeout', type=int, default=300)
    add('connect', session=False).add_argument('code_arg', metavar='CODE')
    e = add('exec')
    e.add_argument('-p', '--shell', help='PowerShell session to run in (default: main; opened on first use)')
    e.add_argument('-t', '--timeout', type=int, default=120)
    e.add_argument('command', nargs=argparse.REMAINDER)
    add('shells')
    add('reset').add_argument('-p', '--shell', help='PowerShell session to restart (default: main)')
    add('close-shell').add_argument('name', metavar='SHELL')
    add('end')
    sc = add('screenshot', screen=True)
    sc.add_argument('-o', '--output')
    sc.add_argument('--monitor', help="monitor index (0 = primary) or 'all'")
    sc.add_argument('--region', type=float, nargs=4, metavar=('X', 'Y', 'W', 'H'), help='zoom into a region of the last screenshot')
    sc.add_argument('--max-width', type=int, default=1280, help='scale the image down to this width (default 1280)')
    c = add('click', screen=True, shot=True)
    c.add_argument('x', type=float)
    c.add_argument('y', type=float)
    c.add_argument('--right', action='store_true')
    c.add_argument('--middle', action='store_true')
    c.add_argument('--double', action='store_true')
    m = add('move', screen=True, shot=True)
    m.add_argument('x', type=float)
    m.add_argument('y', type=float)
    add('drag', screen=True, shot=True).add_argument('points', type=float, nargs='+', metavar='X Y')
    s = add('scroll', screen=True, shot=True)
    s.add_argument('x', type=float)
    s.add_argument('y', type=float)
    s.add_argument('amount', type=int)
    s.add_argument('--horizontal', action='store_true')
    add('type', shot=True).add_argument('text', nargs=argparse.REMAINDER)
    add('key', shot=True).add_argument('keys')
    add('do', screen=True, shot=True).add_argument('actions', nargs='*', metavar='ACTION')
    a = p.parse_args()

    try:
        relay = Relay(a.url, a.token)
        action = a.action
        if action == 'list':
            print(list_text(relay))
            return 0
        if action == 'wait':
            deadline = time.monotonic() + a.timeout
            while not relay.call('GET', '/api/sessions'):
                if time.monotonic() >= deadline:
                    print(f'no PC started a session within {a.timeout} s', file=sys.stderr)
                    return 1
                time.sleep(2)
            print(list_text(relay).replace('(connecting', '(now ask for the session code; connecting'))
            return 0
        if action == 'connect':
            print(connect(relay, a.code_arg))
            return 0
        code = current_code(a.code)
        if action == 'exec':
            script = ' '.join(a.command) if a.command else sys.stdin.read()
            if not script.strip():
                raise ShellbridgeError('empty command')
            output, status, failed = run_exec(relay, code, script, shell_name(a.shell), a.timeout)
            if output:
                print(output)
            sys.stdout.flush()
            print(status, file=sys.stderr)
            return 1 if failed else 0
        if action == 'shells':
            print(shells_text(relay, code))
            return 0
        if action == 'reset':
            print(relay.session('reset', code, timeout=90, query={'shell': shell_name(a.shell)}).get('note', ''))
            return 0
        if action == 'close-shell':
            print(relay.session('close-shell', code, timeout=30, query={'shell': a.name}).get('note', ''))
            return 0
        if action == 'end':
            print(end(relay, code))
            return 0
        if action == 'screenshot':
            print_shot(screenshot(relay, code, a.region, a.screen, a.monitor, a.max_width, a.output))
            return 0

        # Input: one action, or several with `do`.
        num = lambda v: str(int(v)) if float(v).is_integer() else str(v)
        if action == 'click':
            specs = [f"click {num(a.x)} {num(a.y)}{' right' if a.right else ' middle' if a.middle else ''}{' double' if a.double else ''}"]
        elif action == 'move':
            specs = [f'move {num(a.x)} {num(a.y)}']
        elif action == 'drag':
            if len(a.points) < 4 or len(a.points) % 2:
                raise ShellbridgeError('drag needs at least two points: X1 Y1 X2 Y2 [X3 Y3 ...]')
            specs = ['drag ' + ' '.join(num(v) for v in a.points)]
        elif action == 'scroll':
            specs = [f"scroll {num(a.x)} {num(a.y)} {a.amount}{' horizontal' if a.horizontal else ''}"]
        elif action == 'type':
            text = ' '.join(a.text) if a.text else sys.stdin.read()
            if not text:
                raise ShellbridgeError('nothing to type')
            specs = ['type ' + text]
        elif action == 'key':
            specs = ['key ' + a.keys]
        else:  # do
            specs = a.actions or [line for line in sys.stdin.read().splitlines() if line.strip()]
            if not specs:
                raise ShellbridgeError('no actions given')
        lines, shot_out, ok = act(relay, code, specs, shot=a.shot, screen=getattr(a, 'screen', False))
        print('\n'.join(lines))
        if shot_out:
            print_shot(shot_out)
        return 0 if ok else 1
    except ShellbridgeError as e:
        print(e, file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())
