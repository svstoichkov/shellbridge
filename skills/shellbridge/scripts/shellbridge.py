#!/usr/bin/env python3
"""shellbridge operator CLI: run PowerShell on a PC that has shellbridge.exe open.

  shellbridge.py list                         connected PCs
  shellbridge.py wait [-t SECONDS]            wait until a PC connects
  shellbridge.py exec [-s ID] [-t SEC] [CMD]  run CMD (or the script on stdin when CMD is omitted)
  shellbridge.py reset [-s ID]                restart that PC's PowerShell (clears variables)
  shellbridge.py end [-s ID]                  end the session; the agent disconnects for good

-s may be left out while exactly one PC is connected.

Configuration, first match wins:
  --url / --token
  env SHELLBRIDGE_URL / SHELLBRIDGE_TOKEN
  ~/.shellbridge.json   {"url": "https://relay.example.com", "token": "<operator token>"}
"""
import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

CONFIG_FILE = Path.home() / '.shellbridge.json'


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
        data = body.encode('utf-8') if body is not None else None
        req = urllib.request.Request(self.url + path, data=data, method=method)
        req.add_header('Authorization', 'Bearer ' + self.token)
        if data is not None:
            req.add_header('Content-Type', 'text/plain; charset=utf-8')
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
        if session:
            return urllib.parse.quote(session)
        sessions = self.sessions()
        if len(sessions) == 1:
            return urllib.parse.quote(sessions[0]['id'])
        if not sessions:
            sys.exit('no PC is connected')
        sys.exit('several PCs are connected; choose one with -s: '
                 + ', '.join(f"{s['id']} ({s['host']})" for s in sessions))


def describe(s):
    admin = 'admin' if s['elevated'] else 'not admin'
    busy = ', busy' if s['busy'] else ''
    return (f"{s['id']}  {s['host']}  {s['user']} ({admin}{busy})\n"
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
    r = relay.call('POST', f'/api/sessions/{sid}/exec?timeout={a.timeout}', script, timeout=a.timeout + 60)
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
    print(relay.call('POST', f'/api/sessions/{relay.pick(a.session)}/reset', '', timeout=90).get('note', ''))
    return 0


def cmd_end(relay, a):
    print(relay.call('POST', f'/api/sessions/{relay.pick(a.session)}/end', '', timeout=30).get('note', ''))
    return 0


def main():
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding='utf-8', errors='replace')
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--url', help='relay base URL (operator side), e.g. https://relay.example.com')
    p.add_argument('--token', help='operator token')
    sub = p.add_subparsers(dest='action', required=True)
    sub.add_parser('list').set_defaults(fn=cmd_list)
    w = sub.add_parser('wait')
    w.add_argument('-t', '--timeout', type=int, default=300)
    w.set_defaults(fn=cmd_wait)
    e = sub.add_parser('exec')
    e.add_argument('-s', '--session')
    e.add_argument('-t', '--timeout', type=int, default=120)
    e.add_argument('command', nargs=argparse.REMAINDER)
    e.set_defaults(fn=cmd_exec)
    for name, fn in (('reset', cmd_reset), ('end', cmd_end)):
        s = sub.add_parser(name)
        s.add_argument('-s', '--session')
        s.set_defaults(fn=fn)
    a = p.parse_args()
    sys.exit(a.fn(Relay(a.url, a.token), a))


if __name__ == '__main__':
    main()
