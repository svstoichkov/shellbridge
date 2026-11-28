#!/usr/bin/env python3
"""shellbridge operator CLI: run PowerShell on, and see and control, a PC that has shellbridge.exe open.

  shellbridge.py list                         connected PCs
  shellbridge.py wait [-t SECONDS]            wait until a PC connects
  shellbridge.py exec [-s ID] [-t SEC] [CMD]  run CMD (or the script on stdin when CMD is omitted)
  shellbridge.py reset [-s ID]                restart that PC's PowerShell (clears variables)
  shellbridge.py end [-s ID]                  end the session; the agent disconnects for good

  shellbridge.py screenshot [-o FILE] [--monitor N|all] [--region X Y W H] [--max-width PX]
  shellbridge.py click X Y [--right|--middle] [--double]
  shellbridge.py move X Y
  shellbridge.py drag X1 Y1 X2 Y2
  shellbridge.py scroll X Y AMOUNT [--horizontal]     AMOUNT in wheel notches, positive = up/right
  shellbridge.py type TEXT                            (or the text on stdin)
  shellbridge.py key COMBO                            e.g. enter, ctrl+s, alt+f4, win+r, ctrl+shift+esc

X/Y (and --region) are pixels in the most recent screenshot of that session; add --screen to
give physical screen coordinates instead. -s may be left out while exactly one PC is connected.

Configuration, first match wins:
  --url / --token
  env SHELLBRIDGE_URL / SHELLBRIDGE_TOKEN
  ~/.shellbridge.json   {"url": "https://relay.example.com", "token": "<operator token>"}
"""
import argparse
import base64
import json
import os
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path

CONFIG_FILE = Path.home() / '.shellbridge.json'
STATE_DIR = Path(tempfile.gettempdir()) / 'shellbridge'


class Relay:
    def __init__(self, url, token):
        file_cfg = {}
        if CONFIG_FILE.exists():
            try:
                file_cfg = json.loads(CONFIG_FILE.read_text(encoding='utf-8'))
            except ValueError as e:
                sys.exit(f'{CONFIG_FILE}: invalid JSON ({e})')
        self.url = (url or os.environ.get('SHELLBRIDGE_URL') or file_cfg.get('url') or '').rstrip('/')
        self.token = (token or os.environ.get('SHELLBRIDGE_TOKEN') or file_cfg.get('token') or '').strip()
        if not self.url or not self.token:
            sys.exit(f'not configured: set SHELLBRIDGE_URL and SHELLBRIDGE_TOKEN, or write {CONFIG_FILE} '
                     '({"url": "https://relay.example.com", "token": "..."})')

    def call(self, method, path, body=None, timeout=30):
        content_type = 'text/plain; charset=utf-8'
        if isinstance(body, (dict, list)):
            body, content_type = json.dumps(body), 'application/json'
        data = body.encode('utf-8') if body is not None else None
        req = urllib.request.Request(self.url + path, data=data, method=method)
        req.add_header('Authorization', 'Bearer ' + self.token)
        if data is not None:
            req.add_header('Content-Type', content_type)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return json.loads(r.read().decode('utf-8'))
        except urllib.error.HTTPError as e:
            try:
                msg = json.loads(e.read().decode('utf-8')).get('error')
            except Exception:
                msg = e.reason
            sys.exit(f'relay: {e.code} {msg}')
        except urllib.error.URLError as e:
            sys.exit(f'relay unreachable ({self.url}): {e.reason}')

    def sessions(self):
        return self.call('GET', '/api/sessions')

    def pick(self, session):
        """Returns the session id to use."""
        if session:
            return session
        sessions = self.sessions()
        if len(sessions) == 1:
            return sessions[0]['id']
        if not sessions:
            sys.exit('no PC is connected')
        sys.exit('several PCs are connected; choose one with -s: '
                 + ', '.join(f"{s['id']} ({s['host']})" for s in sessions))


def api(sid, action):
    return f'/api/sessions/{urllib.parse.quote(sid)}/{action}'


def state_file(sid):
    return STATE_DIR / (sid.upper().replace('-', '') + '.json')


def to_screen(sid, x, y, screen):
    """Maps a point from the last screenshot's pixels to physical screen pixels."""
    if screen:
        return x, y
    f = state_file(sid)
    if not f.exists():
        sys.exit('no screenshot of this session yet: take one first, or pass --screen to use screen coordinates')
    g = json.loads(f.read_text(encoding='utf-8'))
    return (g['x'] + round(x * g['width'] / g['imageWidth']),
            g['y'] + round(y * g['height'] / g['imageHeight']))


def describe(s):
    admin = 'admin' if s['elevated'] else 'not admin'
    busy = ', busy' if s['busy'] else ''
    caps = s.get('caps') or ['exec']
    extra = '' if 'screen' in caps else ', commands only (agent before 1.1)'
    return (f"{s['id']}  {s['host']}  {s['user']} ({admin}{busy}{extra})\n"
            f"         {s['os']}, PowerShell {s['ps']}, agent {s['agent']}, from {s['ip']}, since {s['connectedAt']}")


def cmd_list(relay, _):
    sessions = relay.sessions()
    print('\n'.join(describe(s) for s in sessions) if sessions else 'no PC is connected')
    return 0


def cmd_wait(relay, a):
    deadline = time.monotonic() + a.timeout
    while True:
        sessions = relay.sessions()
        if sessions:
            print('\n'.join(describe(s) for s in sessions))
            return 0
        if time.monotonic() >= deadline:
            print(f'no PC connected within {a.timeout} s', file=sys.stderr)
            return 1
        time.sleep(2)


def cmd_exec(relay, a):
    script = ' '.join(a.command) if a.command else sys.stdin.read()
    if not script.strip():
        sys.exit('empty command')
    sid = relay.pick(a.session)
    r = relay.call('POST', api(sid, 'exec') + f'?timeout={a.timeout}', script, timeout=a.timeout + 60)
    if r.get('output'):
        print(r['output'])
    sys.stdout.flush()
    bits = []
    if r.get('timedOut'):
        bits.append('TIMED OUT')
    elif r.get('hadErrors'):
        bits.append('errors')
    if r.get('exitCode') is not None:
        bits.append(f"exit {r['exitCode']}")
    if r.get('truncated'):
        bits.append('output truncated')
    bits.append(f"{r.get('durationMs', 0) / 1000:.1f} s")
    print('[' + ' · '.join(bits) + ']', file=sys.stderr)
    if r.get('note'):
        print('[' + r['note'] + ']', file=sys.stderr)
    failed = r.get('hadErrors') or r.get('timedOut') or r.get('exitCode') not in (None, 0)
    return 1 if failed else 0


def cmd_reset(relay, a):
    print(relay.call('POST', api(relay.pick(a.session), 'reset'), '', timeout=90).get('note', ''))
    return 0


def cmd_end(relay, a):
    print(relay.call('POST', api(relay.pick(a.session), 'end'), '', timeout=30).get('note', ''))
    return 0


def cmd_screenshot(relay, a):
    sid = relay.pick(a.session)
    body = {'maxWidth': a.max_width}
    if a.region:
        x, y = to_screen(sid, a.region[0], a.region[1], a.screen)
        x2, y2 = to_screen(sid, a.region[0] + a.region[2], a.region[1] + a.region[3], a.screen)
        body.update(x=x, y=y, width=max(1, x2 - x), height=max(1, y2 - y))
    elif a.monitor is not None:
        body['monitor'] = -1 if a.monitor == 'all' else int(a.monitor)
    r = relay.call('POST', api(sid, 'screenshot'), body, timeout=90)
    png = base64.b64decode(r.pop('png'))
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    out = Path(a.output) if a.output else STATE_DIR / f"{sid.replace('-', '')}-{datetime.now():%Y%m%d-%H%M%S}.png"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(png)
    state_file(sid).write_text(json.dumps(r), encoding='utf-8')
    scale = r['imageWidth'] / r['width']
    print(out)
    print(f"image {r['imageWidth']}x{r['imageHeight']} = screen {r['width']}x{r['height']} at {r['x']},{r['y']}"
          f" (scale {scale:.3f}); click/move/drag/scroll coordinates now refer to this image")
    cur = r.get('cursor') or {}
    if cur:
        ix = round((cur['x'] - r['x']) * scale)
        iy = round((cur['y'] - r['y']) * scale)
        inside = 0 <= ix < r['imageWidth'] and 0 <= iy < r['imageHeight']
        print(f'mouse at {ix},{iy} in the image' if inside else f"mouse is outside this image (screen {cur['x']},{cur['y']})")
    mons = r.get('monitors') or []
    if len(mons) > 1:
        print('monitors: ' + '; '.join(
            f"{i}: {m['width']}x{m['height']} at {m['x']},{m['y']}{' (primary)' if m['primary'] else ''}"
            for i, m in enumerate(mons)))
    return 0


def send_input(relay, sid, body, label):
    relay.call('POST', api(sid, 'input'), body, timeout=90)
    print(label)
    return 0


def cmd_click(relay, a):
    sid = relay.pick(a.session)
    x, y = to_screen(sid, a.x, a.y, a.screen)
    button = 'right' if a.right else 'middle' if a.middle else 'left'
    count = 2 if a.double else 1
    return send_input(relay, sid, {'action': 'click', 'x': x, 'y': y, 'button': button, 'count': count},
                      f"{'double-' if a.double else ''}{button}-clicked at screen {x},{y}")


def cmd_move(relay, a):
    sid = relay.pick(a.session)
    x, y = to_screen(sid, a.x, a.y, a.screen)
    return send_input(relay, sid, {'action': 'move', 'x': x, 'y': y}, f'moved to screen {x},{y}')


def cmd_drag(relay, a):
    sid = relay.pick(a.session)
    x1, y1 = to_screen(sid, a.x1, a.y1, a.screen)
    x2, y2 = to_screen(sid, a.x2, a.y2, a.screen)
    return send_input(relay, sid, {'action': 'drag', 'x': x1, 'y': y1, 'x2': x2, 'y2': y2},
                      f'dragged from screen {x1},{y1} to {x2},{y2}')


def cmd_scroll(relay, a):
    sid = relay.pick(a.session)
    x, y = to_screen(sid, a.x, a.y, a.screen)
    body = {'action': 'scroll', 'x': x, 'y': y, 'amount': a.amount, 'horizontal': a.horizontal}
    return send_input(relay, sid, body, f'scrolled {a.amount} at screen {x},{y}')


def cmd_type(relay, a):
    text = ' '.join(a.text) if a.text else sys.stdin.read()
    if not text:
        sys.exit('nothing to type')
    return send_input(relay, relay.pick(a.session), {'action': 'type', 'text': text}, f'typed {len(text)} characters')


def cmd_key(relay, a):
    return send_input(relay, relay.pick(a.session), {'action': 'key', 'keys': a.keys}, f'pressed {a.keys}')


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

    def add(name, fn, session=True, screen=False):
        sp = sub.add_parser(name)
        if session:
            sp.add_argument('-s', '--session')
        if screen:
            sp.add_argument('--screen', action='store_true', help='coordinates are physical screen pixels')
        sp.set_defaults(fn=fn)
        return sp

    add('list', cmd_list, session=False)
    w = add('wait', cmd_wait, session=False)
    w.add_argument('-t', '--timeout', type=int, default=300)
    e = add('exec', cmd_exec)
    e.add_argument('-t', '--timeout', type=int, default=120)
    e.add_argument('command', nargs=argparse.REMAINDER)
    add('reset', cmd_reset)
    add('end', cmd_end)

    sc = add('screenshot', cmd_screenshot, screen=True)
    sc.add_argument('-o', '--output')
    sc.add_argument('--monitor', help="monitor index (0 = primary) or 'all'")
    sc.add_argument('--region', type=int, nargs=4, metavar=('X', 'Y', 'W', 'H'),
                    help='zoom into a region of the last screenshot')
    sc.add_argument('--max-width', type=int, default=1280, help='scale the image down to this width (default 1280)')
    c = add('click', cmd_click, screen=True)
    c.add_argument('x', type=int)
    c.add_argument('y', type=int)
    c.add_argument('--right', action='store_true')
    c.add_argument('--middle', action='store_true')
    c.add_argument('--double', action='store_true')
    m = add('move', cmd_move, screen=True)
    m.add_argument('x', type=int)
    m.add_argument('y', type=int)
    d = add('drag', cmd_drag, screen=True)
    for n in ('x1', 'y1', 'x2', 'y2'):
        d.add_argument(n, type=int)
    s = add('scroll', cmd_scroll, screen=True)
    s.add_argument('x', type=int)
    s.add_argument('y', type=int)
    s.add_argument('amount', type=int)
    s.add_argument('--horizontal', action='store_true')
    t = add('type', cmd_type)
    t.add_argument('text', nargs=argparse.REMAINDER)
    k = add('key', cmd_key)
    k.add_argument('keys')

    a = p.parse_args()
    sys.exit(a.fn(Relay(a.url, a.token), a))


if __name__ == '__main__':
    main()
