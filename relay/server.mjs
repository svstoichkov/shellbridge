// shellbridge relay. The portable agent (shellbridge.exe) connects out to /agent over
// WebSocket while the person at the PC has a session started. The operator runs
// PowerShell on it and sees and controls its screen through /api, but only with the
// session code shown in that PC's window (header X-Shellbridge-Code); the agent checks
// the code again on every request. The relay keeps no codes, only a hash of each to find
// the session, and never lists or logs them. It is still trusted: it sees each code in the
// operator's requests and every command, output and screenshot (see README, Security model).
// It also serves the download page (/, /downloads.json) and the downloads themselves.
// Expose only those and /agent publicly; keep /api private (see README).
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { WebSocketServer } from 'ws';

// The relay accepts only agents and operator CLIs of exactly this version: no backwards compatibility.
const VERSION = JSON.parse(fs.readFileSync(new URL('./package.json', import.meta.url), 'utf8')).version;
const PORT = Number(process.env.PORT || 8080);
const AGENT_KEY = secret('AGENT_KEY');
const OPERATOR_TOKEN = secret('OPERATOR_TOKEN');
const EXE_PATH = process.env.EXE_PATH || '';

const MAX_SESSIONS = 20;
// The agent key is built into every downloadable exe, so anyone can open /agent: these keep
// one address from filling the relay or its memory.
const MAX_SESSIONS_PER_IP = 3;
const MAX_SOCKETS_PER_IP = 6; // agent sockets, with or without a session yet
const MAX_UPGRADES_PER_IP = 30; // agent connection attempts per minute
const MAX_PENDING = 50; // sockets that have not said hello yet, from all addresses
const MAX_HELLO_BYTES = 16 * 1024;
const MAX_MESSAGE_BYTES = 32 * 1024 * 1024; // the largest agent reply: a 4096 px wide screenshot or 1M characters of output
const MAX_FIELD = 128; // characters kept of the PC name, user, OS and versions an agent reports
const MAX_IMAGE_WIDTH = 4096;
const DEFAULT_TIMEOUT = 120; // seconds a command may run
const MAX_TIMEOUT = 3600;
const MAX_COMMAND_BYTES = 8 * 1024 * 1024;
const HELLO_TIMEOUT_MS = 10_000;
const PING_MS = 25_000;
const MAX_CODE_FAILURES = 10; // wrong or unknown codes per minute, across the API
const SID_RE = /^[A-Za-z0-9]{4,32}$/;
const SHELL_RE = /^[A-Za-z0-9_-]{1,24}$/;
const MAIN_SHELL = 'main';
const INPUT_ACTIONS = ['click', 'move', 'drag', 'scroll', 'type', 'key', 'wait'];
const MAX_ACTIONS = 50; // per input request
const MAX_POINTS = 500; // per drag path

/**
 * sid -> { ws, sid, secret, codeHash, info, ip, connectedAt, lastSeen, busyShells (Set of shell names), uiBusy,
 *          pending: Map<id, {resolve, reject, timer}> }
 * sid is the agent's random routing id, never shown to anyone. codeHash is sha256("<sid>:<code>").
 */
const sessions = new Map();
const codeFailures = [];
const socketsByIp = new Map(); // ip -> open agent sockets
const upgradesByIp = new Map(); // ip -> timestamps of recent agent connection attempts
let pending = 0;

function secret(name) {
  const file = process.env[`${name}_FILE`];
  const value = file ? fs.readFileSync(file, 'utf8').trim() : (process.env[name] || '').trim();
  if (!value) {
    console.error(`${name} or ${name}_FILE is required`);
    process.exit(1);
  }
  return value;
}

function log(...args) {
  console.log(new Date().toISOString(), ...args);
}

function sameSecret(a, b) {
  const x = crypto.createHash('sha256').update(String(a)).digest();
  const y = crypto.createHash('sha256').update(String(b)).digest();
  return crypto.timingSafeEqual(x, y);
}

function isPrivateAddress(addr) {
  return /^(127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|::1$|f[cd][0-9a-f]{2}:|fe80:)/i.test(addr);
}

/**
 * The client's address. X-Forwarded-For counts only when the request came from a private
 * address (the reverse proxy in front of the relay), and then its last entry, the one that
 * proxy added: anything before it was sent by the client and could be made up.
 */
function clientIp(req) {
  const peer = (req.socket.remoteAddress || '').replace(/^::ffff:/, '');
  const fwd = req.headers['x-forwarded-for'];
  if (typeof fwd === 'string' && isPrivateAddress(peer)) {
    const last = fwd.split(',').map((s) => s.trim()).filter(Boolean).pop();
    if (last) return last.replace(/^::ffff:/, '');
  }
  return peer;
}

/** A field an agent reports, as shown and logged: one line, control characters removed, at most MAX_FIELD characters. */
function field(value) {
  return String(value ?? '').replace(/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/g, ' ').trim().slice(0, MAX_FIELD);
}

/** What the log says about a command: its size and the start of its hash, never its text (it may hold secrets). */
function fingerprint(text) {
  return `${text.length} chars, sha256 ${crypto.createHash('sha256').update(text).digest('hex').slice(0, 12)}`;
}

/** A batch of input actions as logged: what was done where, without the text typed. */
function describeActions(actions) {
  return actions
    .map((a) => {
      if (a.action === 'type') return `type(${(a.text || '').length} chars)`;
      if (a.action === 'key') return `key(${field(a.keys).slice(0, 40)})`;
      if (a.action === 'drag') return `drag(${a.points.length} points)`;
      if (a.action === 'wait') return `wait(${a.ms ?? ''})`;
      return `${a.action}(${a.x ?? ''},${a.y ?? ''})`;
    })
    .join(' ')
    .slice(0, 600);
}

function clampWidth(n) {
  return n === undefined ? undefined : Math.min(Math.max(n, 64), MAX_IMAGE_WIDTH);
}

function normalizeCode(code) {
  return String(code || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
}

function codeHash(sid, code) {
  return crypto.createHash('sha256').update(`${sid}:${code}`).digest('hex');
}

/** How a session appears in logs: the PC name and the first characters of its routing id, never the code. */
function label(s) {
  return `${s.info.host || '?'}#${s.sid.slice(0, 4)}`;
}

function findByCode(code) {
  for (const s of sessions.values()) {
    if (sameSecret(codeHash(s.sid, code), s.codeHash)) return s;
  }
  return null;
}

function tooManyFailures() {
  const cutoff = Date.now() - 60_000;
  while (codeFailures.length && codeFailures[0] < cutoff) codeFailures.shift();
  return codeFailures.length >= MAX_CODE_FAILURES;
}

function send(ws, msg) {
  if (ws.readyState === ws.OPEN) ws.send(JSON.stringify(msg));
}

function failPending(session, message) {
  for (const p of session.pending.values()) {
    clearTimeout(p.timer);
    p.reject(new Error(message));
  }
  session.pending.clear();
  session.busyShells.clear();
  session.uiBusy = false;
}

class Denied extends Error {}
class Failed extends Error {}

/** Sends a request to the agent and resolves with its reply (matched by id); rejects with Denied if the agent refuses the code. */
function request(session, msg, timeoutMs) {
  const id = crypto.randomUUID();
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      session.pending.delete(id);
      reject(new Error('the agent did not answer in time'));
    }, timeoutMs);
    session.pending.set(id, {
      resolve: (reply) => {
        if (reply.t === 'denied') reject(new Denied(reply.error || 'the agent refused the session code'));
        else if (reply.t === 'failed') reject(new Failed(reply.error || 'the agent could not do that'));
        else resolve(reply);
      },
      reject,
      timer,
    });
    send(session.ws, { ...msg, id });
  });
}

function publicInfo(s) {
  return {
    host: s.info.host,
    user: s.info.user,
    os: s.info.os,
    elevated: s.info.elevated,
    ps: s.info.ps,
    agent: s.info.agent,
    ip: s.ip,
    connectedAt: s.connectedAt,
    lastSeen: s.lastSeen,
    busy: s.busyShells.size > 0,
    busyShells: [...s.busyShells],
  };
}

// ---------------------------------------------------------------- agents

const wss = new WebSocketServer({ noServer: true, maxPayload: MAX_MESSAGE_BYTES });

wss.on('connection', (ws, req) => {
  const ip = clientIp(req);
  let sid = null;
  let greeted = false;
  pending++;
  socketsByIp.set(ip, (socketsByIp.get(ip) || 0) + 1);
  const leavePending = () => {
    if (!greeted) {
      greeted = true;
      pending--;
    }
  };
  ws.isAlive = true;
  ws.on('pong', () => {
    ws.isAlive = true;
    const s = sid && sessions.get(sid);
    if (s && s.ws === ws) s.lastSeen = new Date().toISOString();
  });

  const helloTimer = setTimeout(() => ws.terminate(), HELLO_TIMEOUT_MS);

  ws.on('message', (data, isBinary) => {
    if (isBinary) return;
    if (sid === null && data.length > MAX_HELLO_BYTES) {
      ws.terminate();
      return;
    }
    let msg;
    try {
      msg = JSON.parse(data.toString('utf8'));
    } catch {
      return;
    }

    if (msg.t === 'hello' && sid === null) {
      clearTimeout(helloTimer);
      leavePending();
      if (msg.agent !== VERSION) {
        send(ws, { t: 'error', code: 'outdated', message: `this is shellbridge ${field(msg.agent) || 'unknown'}; the relay accepts only ${VERSION}: download the current shellbridge.exe` });
        ws.close(4004, 'outdated');
        log('refused agent version', field(msg.agent) || 'unknown', ip);
        return;
      }
      const wanted = String(msg.sid || '');
      const hash = typeof msg.codeHash === 'string' && /^[0-9a-f]{64}$/.test(msg.codeHash) ? msg.codeHash : null;
      if (!SID_RE.test(wanted) || typeof msg.secret !== 'string' || msg.secret.length < 16 || msg.secret.length > 256 || !hash) {
        send(ws, { t: 'error', code: 'bad_hello', message: 'invalid session id, code hash or secret' });
        ws.close(4000, 'bad hello');
        return;
      }
      const existing = sessions.get(wanted);
      if (existing && !sameSecret(existing.secret, msg.secret)) {
        send(ws, { t: 'error', code: 'sid_taken', message: 'session id in use' });
        ws.close(4001, 'sid taken');
        return;
      }
      if (!existing && sessions.size >= MAX_SESSIONS) {
        send(ws, { t: 'error', code: 'full', message: 'too many sessions' });
        ws.close(4002, 'full');
        return;
      }
      if (!existing && [...sessions.values()].filter((x) => x.ip === ip).length >= MAX_SESSIONS_PER_IP) {
        send(ws, { t: 'error', code: 'full', message: `too many sessions from this address (at most ${MAX_SESSIONS_PER_IP})` });
        ws.close(4002, 'full');
        log('refused a session: too many from', ip);
        return;
      }
      if (existing) {
        // The same agent reconnecting: the old socket is dead or about to be.
        failPending(existing, 'the agent reconnected');
        existing.ws.close(4003, 'replaced');
      }
      sid = wanted;
      const now = new Date().toISOString();
      const s = {
        ws,
        sid,
        secret: msg.secret,
        codeHash: hash,
        ip,
        info: {
          host: field(msg.host),
          user: field(msg.user),
          os: field(msg.os),
          elevated: msg.elevated === true,
          ps: field(msg.ps),
          agent: field(msg.agent),
        },
        connectedAt: existing ? existing.connectedAt : now,
        lastSeen: now,
        busyShells: new Set(),
        uiBusy: false,
        pending: new Map(),
      };
      sessions.set(sid, s);
      send(ws, { t: 'welcome', sid });
      log(`agent ${existing ? 'reconnected' : 'connected'}`, label(s), s.info.user, `admin=${s.info.elevated}`, `agent=${s.info.agent}`, ip);
      return;
    }

    const s = sid && sessions.get(sid);
    if (!s || s.ws !== ws) return;
    s.lastSeen = new Date().toISOString();
    const replies = ['result', 'reset_done', 'end_ack', 'shot', 'input_done', 'verified', 'denied', 'failed', 'shell_list', 'shell_closed'];
    if (replies.includes(msg.t) && s.pending.has(msg.id)) {
      const p = s.pending.get(msg.id);
      s.pending.delete(msg.id);
      clearTimeout(p.timer);
      p.resolve(msg);
    }
  });

  ws.on('close', () => {
    clearTimeout(helloTimer);
    leavePending();
    const left = (socketsByIp.get(ip) || 1) - 1;
    if (left > 0) socketsByIp.set(ip, left);
    else socketsByIp.delete(ip);
    const s = sid && sessions.get(sid);
    if (s && s.ws === ws) {
      failPending(s, 'the agent disconnected');
      sessions.delete(sid);
      log('agent disconnected', label(s));
    }
  });
  ws.on('error', () => {});
});

setInterval(() => {
  for (const ws of wss.clients) {
    if (!ws.isAlive) {
      ws.terminate();
      continue;
    }
    ws.isAlive = false;
    ws.ping();
  }
  const cutoff = Date.now() - 60_000;
  for (const [ip, times] of upgradesByIp) {
    while (times.length && times[0] < cutoff) times.shift();
    if (!times.length) upgradesByIp.delete(ip);
  }
}, PING_MS).unref();

/** Whether this address may open another agent socket now; counts the attempt. */
function admitAgent(ip) {
  const cutoff = Date.now() - 60_000;
  const times = upgradesByIp.get(ip) || [];
  while (times.length && times[0] < cutoff) times.shift();
  times.push(Date.now());
  upgradesByIp.set(ip, times);
  if (times.length > MAX_UPGRADES_PER_IP) return 'too many connection attempts';
  if ((socketsByIp.get(ip) || 0) >= MAX_SOCKETS_PER_IP) return 'too many connections from this address';
  if (pending >= MAX_PENDING) return 'too many connections waiting';
  return null;
}

// ---------------------------------------------------------------- HTTP

function json(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(JSON.stringify(body));
}

function readBody(req, limit) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    req.on('data', (c) => {
      size += c.length;
      if (size > limit) {
        reject(new Error('body too large'));
        req.destroy();
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    req.on('error', reject);
  });
}

function authorized(req) {
  const m = /^Bearer\s+(.+)$/i.exec(req.headers.authorization || '');
  return Boolean(m) && sameSecret(m[1].trim(), OPERATOR_TOKEN);
}

function serveDownload(req, res, d) {
  fs.stat(d.path, (err, st) => {
    if (err || !st.isFile()) return json(res, 404, { error: 'not found' });
    const type = d.path.toLowerCase().endsWith('.apk') ? 'application/vnd.android.package-archive' : 'application/vnd.microsoft.portable-executable';
    res.writeHead(200, {
      'Content-Type': type,
      'Content-Length': st.size,
      'Content-Disposition': `attachment; filename="${path.basename(d.path)}"`,
      'Cache-Control': 'no-cache',
      'Last-Modified': st.mtime.toUTCString(),
    });
    if (req.method === 'HEAD') return res.end();
    fs.createReadStream(d.path).pipe(res);
  });
}

// ---------------------------------------------------------------- download page

// What the download page at / lists; each file is also served at /<file name>.
// Another platform (an Android APK, say) is one more entry here.
const DOWNLOADS = [
  { platform: 'Windows', detail: 'Windows 10 and 11, 64-bit', path: EXE_PATH },
].filter((d) => d.path);
const DOWNLOAD_BY_URL = new Map(DOWNLOADS.map((d) => ['/' + path.basename(d.path), d]));
const fileInfoCache = new Map();

/** A Windows exe's version from its version resource: ProductVersion without the "+commit" suffix. */
function peVersion(buf) {
  const read = (key) => {
    const k = Buffer.from(key + '\0', 'utf16le');
    const i = buf.indexOf(k);
    if (i < 0) return null;
    let j = i + k.length;
    while (j + 1 < buf.length && buf.readUInt16LE(j) === 0) j += 2; // padding before the value
    let out = '';
    for (; j + 1 < buf.length && out.length < 64; j += 2) {
      const c = buf.readUInt16LE(j);
      if (!c) break;
      out += String.fromCharCode(c);
    }
    return out || null;
  };
  const product = read('ProductVersion');
  if (product) return product.split('+')[0];
  const file = read('FileVersion');
  return file ? file.replace(/(\.0)+$/, '') : null;
}

/** Name, size, version and SHA-256 of a download, recomputed only when the file changes. */
function downloadInfo(d) {
  let st;
  try {
    st = fs.statSync(d.path);
  } catch {
    return null;
  }
  if (!st.isFile()) return null;
  const cached = fileInfoCache.get(d.path);
  if (cached && cached.mtimeMs === st.mtimeMs) return cached.info;
  const buf = fs.readFileSync(d.path);
  const version = d.path.toLowerCase().endsWith('.exe') ? peVersion(buf) : null;
  const info = {
    platform: d.platform,
    detail: d.detail,
    file: path.basename(d.path),
    url: '/' + path.basename(d.path),
    version,
    current: version === VERSION,
    size: st.size,
    modified: st.mtime.toISOString(),
    sha256: crypto.createHash('sha256').update(buf).digest('hex'),
  };
  if (version && version !== VERSION) log(`warning: ${info.file} is version ${version}, the relay ${VERSION}; it will be refused until it is rebuilt`);
  fileInfoCache.set(d.path, { mtimeMs: st.mtimeMs, info });
  return info;
}

function downloads() {
  return DOWNLOADS.map(downloadInfo).filter(Boolean);
}

function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
}

function formatSize(bytes) {
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

// The app icon: a blue rounded square with a white >_ prompt.
const LOGO_SVG =
  '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1">' +
  '<stop offset="0" stop-color="#3B82F6"/><stop offset="1" stop-color="#1D4ED8"/></linearGradient></defs>' +
  '<rect x="2.5" y="2.5" width="59" height="59" rx="14" fill="url(#g)"/>' +
  '<path d="M17.3 19.2 30.7 32 17.3 44.8M35.8 44.2h11.6" fill="none" stroke="#fff" stroke-width="5.4" stroke-linecap="round" stroke-linejoin="round"/></svg>';

function renderPage() {
  const items = downloads();
  const cards = items.length
    ? items
        .map((d) => {
          const stale = d.version && !d.current
            ? `<p class="stale">This file is version ${escapeHtml(d.version)}, but the server needs ${escapeHtml(VERSION)}. Ask your helper to update it.</p>`
            : '';
          return `<section class="card">
      <div class="info">
        <h2>${escapeHtml(d.platform)}</h2>
        <p class="meta"><span>Version <strong>${escapeHtml(d.version || 'unknown')}</strong></span> · <span>${escapeHtml(formatSize(d.size))}</span> · <span>${escapeHtml(d.detail)}</span></p>
        ${stale}
      </div>
      <a class="button" href="${escapeHtml(d.url)}" download>Download</a>
    </section>`;
        })
        .join('\n    ')
    : '<section class="card"><p class="meta">Nothing to download yet.</p></section>';
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>shellbridge download</title>
<link rel="icon" href="data:image/svg+xml,${encodeURIComponent(LOGO_SVG)}">
<style>
  :root { color-scheme: light dark; --bg: #f4f5f7; --card: #ffffff; --text: #1a1a1a; --muted: #5f6368; --line: #e2e4e8; --accent: #2563eb; --accent-hover: #1d4ed8; --warn: #9d5d00; }
  @media (prefers-color-scheme: dark) { :root { --bg: #111317; --card: #1b1e24; --text: #ececec; --muted: #9aa0a6; --line: #2c3038; --accent: #3b82f6; --accent-hover: #60a5fa; --warn: #f0b45a; } }
  * { box-sizing: border-box; }
  body { margin: 0; background: var(--bg); color: var(--text); font: 16px/1.5 "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, sans-serif; }
  main { max-width: 560px; margin: 0 auto; padding: 64px 16px 48px; }
  header { display: flex; align-items: center; gap: 14px; margin-bottom: 28px; }
  header svg { width: 52px; height: 52px; flex: none; }
  h1 { margin: 0; font-size: 26px; font-weight: 600; letter-spacing: -0.01em; }
  header p { margin: 0; color: var(--muted); }
  .card { display: flex; align-items: center; gap: 16px; flex-wrap: wrap; background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 20px; margin-bottom: 12px; }
  .info { flex: 1 1 260px; min-width: 0; }
  h2 { margin: 0; font-size: 18px; font-weight: 600; }
  .meta { margin: 2px 0 0; color: var(--muted); font-size: 14px; font-variant-numeric: tabular-nums; }
  .meta strong { color: var(--text); font-weight: 600; }
  .meta span { white-space: nowrap; }
  .stale { margin: 8px 0 0; color: var(--warn); font-size: 14px; }
  .button { background: var(--accent); color: #fff; text-decoration: none; font-weight: 600; padding: 10px 20px; border-radius: 8px; white-space: nowrap; }
  .button:hover { background: var(--accent-hover); }
  .button:focus-visible { outline: 3px solid var(--accent); outline-offset: 3px; }
  .hint { margin: 16px 2px 0; color: var(--muted); font-size: 14px; }
  footer { margin-top: 48px; color: var(--muted); font-size: 13px; }
  footer a { color: inherit; }
</style>
</head>
<body>
<main>
  <header>
    ${LOGO_SVG}
    <div><h1>shellbridge</h1><p>Remote support</p></div>
  </header>
  ${cards}
  <p class="hint">Run it, press <strong>Start session</strong> and give the session code to your helper.</p>
  <footer>shellbridge ${escapeHtml(VERSION)} · <a href="https://github.com/svstoichkov/shellbridge">source code</a></footer>
</main>
</body>
</html>
`;
}

const PAGE_HEADERS = {
  'Content-Type': 'text/html; charset=utf-8',
  'Cache-Control': 'no-cache',
  'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
};


async function handleApi(req, res, url) {
  if (!authorized(req)) return json(res, 401, { error: 'unauthorized' });
  const client = req.headers['x-shellbridge-client'];
  if (client !== VERSION) {
    return json(res, 426, { error: `this shellbridge MCP server is version ${client || 'unknown'}; the relay accepts only ${VERSION}: install the matching MCP server and skill` });
  }

  // Connected PCs, without anything that would let you act on one: that takes the code.
  if (url.pathname === '/api/sessions' && req.method === 'GET') {
    return json(res, 200, [...sessions.values()].map(publicInfo));
  }

  const m = /^\/api\/session\/(connect|exec|reset|end|screenshot|input|shells|close-shell)$/.exec(url.pathname);
  if (!m || req.method !== 'POST') return json(res, 404, { error: 'not found' });
  const action = m[1];

  if (tooManyFailures()) return json(res, 429, { error: 'too many wrong session codes; wait a minute' });
  const code = normalizeCode(req.headers['x-shellbridge-code']);
  if (!code) return json(res, 403, { error: 'a session code is required (header X-Shellbridge-Code): ask the person at the PC for the code in their shellbridge window' });
  const s = findByCode(code);
  if (!s) {
    codeFailures.push(Date.now());
    log('wrong session code', action, clientIp(req));
    return json(res, 403, { error: 'no PC has that session code: check it with the person at the PC (it changes every time they start a session)' });
  }
  const shell = url.searchParams.get('shell') || MAIN_SHELL;
  if (!SHELL_RE.test(shell)) return json(res, 400, { error: 'a shell name is 1-24 letters, digits, dashes or underscores' });
  const shellKey = shell.toLowerCase();

  try {
    switch (action) {
      case 'connect': {
        await request(s, { t: 'verify', code }, 15_000);
        log('operator connected', label(s));
        return json(res, 200, publicInfo(s));
      }
      case 'exec':
        return await handleExec(req, res, url, s, code, shell, shellKey);
      case 'reset': {
        if (s.busyShells.has(shellKey)) return json(res, 409, { error: `a command is running in shell '${shell}'; it is stopped by its timeout, or close the shell` });
        s.busyShells.add(shellKey);
        try {
          const r = await request(s, { t: 'reset', code, shell }, 60_000);
          log('reset', label(s), `shell=${shell}`);
          return json(res, 200, { note: r.note || 'PowerShell restarted' });
        } finally {
          if (sessions.get(s.sid) === s) s.busyShells.delete(shellKey);
        }
      }
      case 'shells': {
        const r = await request(s, { t: 'shells', code }, 15_000);
        return json(res, 200, { shells: Array.isArray(r.shells) ? r.shells : [] });
      }
      case 'close-shell': {
        const r = await request(s, { t: 'close_shell', code, shell }, 15_000);
        log('close shell', label(s), `shell=${shell}`, `closed=${Boolean(r.closed)}`);
        if (!r.closed) return json(res, 404, { error: `there is no PowerShell session named '${shell}'` });
        return json(res, 200, { note: `PowerShell session '${shell}' closed, with everything it started` });
      }
      case 'end': {
        try {
          await request(s, { t: 'end', code }, 15_000);
        } catch (e) {
          if (e instanceof Denied) throw e;
          // It may close before acknowledging.
        }
        log('end', label(s));
        return json(res, 200, { note: 'session ended' });
      }
      default:
        return await handleScreen(req, res, s, code, action);
    }
  } catch (e) {
    if (e instanceof Denied) {
      log('agent refused the code', action, label(s));
      return json(res, 403, { error: e.message });
    }
    if (e instanceof Failed) return json(res, 422, { error: e.message });
    log(`${action} failed`, label(s), e.message);
    return json(res, 502, { error: e.message });
  }
}

async function handleExec(req, res, url, s, code, shell, shellKey) {
  let cmd;
  try {
    cmd = await readBody(req, MAX_COMMAND_BYTES);
  } catch (e) {
    return json(res, 413, { error: e.message });
  }
  if (!cmd.trim()) return json(res, 400, { error: 'empty command' });
  const t = Number(url.searchParams.get('timeout') || DEFAULT_TIMEOUT);
  const timeout = Number.isFinite(t) ? Math.min(Math.max(Math.round(t), 1), MAX_TIMEOUT) : DEFAULT_TIMEOUT;
  if (s.busyShells.has(shellKey)) return json(res, 409, { error: `a command is already running in shell '${shell}'; use another shell (--shell) or wait` });
  s.busyShells.add(shellKey);
  const started = Date.now();
  log('exec', label(s), `shell=${shell}`, `timeout=${timeout}s`, fingerprint(cmd));
  try {
    // The agent enforces the timeout itself; the margin covers restarting PowerShell (or opening a new shell).
    const r = await request(s, { t: 'exec', code, cmd, timeout, shell }, (timeout + 45) * 1000);
    log('result', label(s), `errors=${Boolean(r.hadErrors)}`, `exit=${r.exitCode ?? '-'}`, `timedOut=${Boolean(r.timedOut)}`, `${Date.now() - started}ms`);
    return json(res, 200, {
      shell: r.shell || shell,
      cwd: r.cwd ?? null,
      output: String(r.output ?? ''),
      hadErrors: Boolean(r.hadErrors),
      exitCode: r.exitCode ?? null,
      durationMs: r.durationMs ?? Date.now() - started,
      timedOut: Boolean(r.timedOut),
      truncated: Boolean(r.truncated),
      note: r.note || null,
    });
  } finally {
    if (sessions.get(s.sid) === s) s.busyShells.delete(shellKey);
  }
}

/** Screenshots and mouse/keyboard input: one at a time per session, alongside a running command. */
async function handleScreen(req, res, s, code, action) {
  let body;
  try {
    const text = await readBody(req, 1024 * 1024);
    body = text.trim() ? JSON.parse(text) : {};
  } catch (e) {
    return json(res, 400, { error: `the body must be JSON (${e.message})` });
  }
  const num = (k) => (Number.isFinite(body[k]) ? Math.round(body[k]) : undefined);
  if (s.uiBusy) return json(res, 409, { error: 'another screen action is in progress in this session' });
  s.uiBusy = true;
  try {
    if (action === 'screenshot') {
      const r = await request(s, { t: 'screenshot', code, monitor: num('monitor'), x: num('x'), y: num('y'), width: num('width'), height: num('height'), maxWidth: clampWidth(num('maxWidth')) }, 60_000);
      if (!r.ok) {
        log('screenshot failed', label(s), r.error);
        return json(res, 422, { error: r.error || 'screenshot failed' });
      }
      log('screenshot', label(s), `${r.width}x${r.height} at ${r.x},${r.y} -> ${r.imageWidth}x${r.imageHeight}`);
      const { t, id, ok, ...shot } = r;
      return json(res, 200, shot);
    }
    // A batch of actions, run in order, then optionally a screenshot of the result.
    let actions;
    try {
      actions = cleanActions(body.actions);
    } catch (e) {
      return json(res, 400, { error: e.message });
    }
    const msg = { t: 'input', code, actions };
    if (body.screenshot && typeof body.screenshot === 'object') {
      const shotNum = (k) => (Number.isFinite(body.screenshot[k]) ? Math.round(body.screenshot[k]) : undefined);
      msg.screenshot = { monitor: shotNum('monitor'), x: shotNum('x'), y: shotNum('y'), width: shotNum('width'), height: shotNum('height'), maxWidth: clampWidth(shotNum('maxWidth')), settleMs: shotNum('settleMs') };
    }
    log('input', label(s), describeActions(actions), msg.screenshot ? '+ screenshot' : '');
    const r = await request(s, msg, 120_000);
    const { t, id, ...result } = r;
    if (r.shot) log('screenshot', label(s), `${r.shot.width}x${r.shot.height} at ${r.shot.x},${r.shot.y} -> ${r.shot.imageWidth}x${r.shot.imageHeight}`);
    // 200 even when an action failed: the reply says how many ran and carries the screenshot of the outcome.
    return json(res, 200, result);
  } finally {
    if (sessions.get(s.sid) === s) s.uiBusy = false;
  }
}

/** Validates and copies a batch of input actions (only known fields, numbers rounded). */
function cleanActions(list) {
  if (!Array.isArray(list) || list.length === 0) throw new Error('actions must be a non-empty array');
  if (list.length > MAX_ACTIONS) throw new Error(`at most ${MAX_ACTIONS} actions per request`);
  return list.map((a, i) => {
    if (!a || typeof a !== 'object' || !INPUT_ACTIONS.includes(a.action)) throw new Error(`action ${i + 1}: action must be one of ${INPUT_ACTIONS.join(', ')}`);
    const out = { action: a.action };
    for (const k of ['x', 'y', 'count', 'amount', 'ms']) if (Number.isFinite(a[k])) out[k] = Math.round(a[k]);
    for (const k of ['button', 'text', 'keys']) if (typeof a[k] === 'string') out[k] = a[k];
    if (typeof a.horizontal === 'boolean') out.horizontal = a.horizontal;
    if (a.action === 'drag') {
      if (!Array.isArray(a.points) || a.points.length < 2 || a.points.length > MAX_POINTS) throw new Error(`action ${i + 1}: drag needs 2-${MAX_POINTS} points`);
      out.points = a.points.map((p) => {
        if (!Array.isArray(p) || p.length !== 2 || !p.every(Number.isFinite)) throw new Error(`action ${i + 1}: each point is [x, y]`);
        return [Math.round(p[0]), Math.round(p[1])];
      });
    }
    return out;
  });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://relay');
  try {
    const read = req.method === 'GET' || req.method === 'HEAD';
    if (url.pathname === '/healthz') return json(res, 200, { ok: true, version: VERSION });
    if (url.pathname === '/' && read) {
      res.writeHead(200, PAGE_HEADERS);
      return res.end(req.method === 'HEAD' ? undefined : renderPage());
    }
    if (url.pathname === '/downloads.json' && read) return json(res, 200, { version: VERSION, downloads: downloads() });
    if (DOWNLOAD_BY_URL.has(url.pathname) && read) return serveDownload(req, res, DOWNLOAD_BY_URL.get(url.pathname));
    if (url.pathname.startsWith('/api/')) return await handleApi(req, res, url);
    return json(res, 404, { error: 'not found' });
  } catch (e) {
    log('error', req.method, url.pathname, e.message);
    if (!res.headersSent) json(res, 500, { error: 'internal error' });
  }
});

server.on('upgrade', (req, socket, head) => {
  const url = new URL(req.url, 'http://relay');
  const key = req.headers['x-shellbridge-key'];
  if (url.pathname !== '/agent' || typeof key !== 'string' || !sameSecret(key, AGENT_KEY)) {
    socket.write('HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n');
    socket.destroy();
    return;
  }
  const refused = admitAgent(clientIp(req));
  if (refused) {
    socket.write(`HTTP/1.1 429 Too Many Requests\r\nConnection: close\r\nRetry-After: 60\r\n\r\n${refused}\n`);
    socket.destroy();
    return;
  }
  wss.handleUpgrade(req, socket, head, (ws) => wss.emit('connection', ws, req));
});

server.listen(PORT, () => {
  log(`shellbridge relay ${VERSION} listening on :${PORT}, downloads: ${[...DOWNLOAD_BY_URL.keys()].join(', ') || 'none'}`);
  downloads(); // logs a warning now if a download does not match this version
});

for (const sig of ['SIGTERM', 'SIGINT']) {
  process.on(sig, () => {
    for (const ws of wss.clients) ws.close(1001, 'relay restarting');
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 3000).unref();
  });
}
