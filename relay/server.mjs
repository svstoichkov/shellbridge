// shellbridge relay. The portable agent (shellbridge.exe) connects out to /agent over
// WebSocket while the person at the PC has a session started. The operator runs
// PowerShell on it and sees and controls its screen through /api, but only with the
// session code shown in that PC's window (header X-Shellbridge-Code); the agent checks
// the code again on every request. The relay never stores or lists codes: agents send
// a salted hash of theirs.
// Expose only /agent and the download publicly; keep /api private (see README).
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { WebSocketServer } from 'ws';

const PORT = Number(process.env.PORT || 8080);
const AGENT_KEY = secret('AGENT_KEY');
const OPERATOR_TOKEN = secret('OPERATOR_TOKEN');
const EXE_PATH = process.env.EXE_PATH || '';
// The agent download is served under its own file name, e.g. /shellbridge.exe.
const DOWNLOAD_PATH = EXE_PATH ? '/' + path.basename(EXE_PATH) : null;

const MAX_SESSIONS = 20;
const DEFAULT_TIMEOUT = 120; // seconds a command may run
const MAX_TIMEOUT = 3600;
const MAX_COMMAND_BYTES = 8 * 1024 * 1024;
const HELLO_TIMEOUT_MS = 10_000;
const PING_MS = 25_000;
const MAX_CODE_FAILURES = 10; // wrong or unknown codes per minute, across the API
const SID_RE = /^[A-Za-z0-9]{4,32}$/;
const CODE_RE = /^[A-Z0-9]{4,12}$/;
const SHELL_RE = /^[A-Za-z0-9_-]{1,24}$/;
const MAIN_SHELL = 'main';
const INPUT_ACTIONS = ['click', 'move', 'drag', 'scroll', 'type', 'key'];

/**
 * sid -> { ws, sid, secret, codeHash, legacyCode, info, ip, connectedAt, lastSeen, busyShells (Set of shell names), uiBusy,
 *          pending: Map<id, {resolve, reject, timer}> }
 * sid is the agent's random routing id, never shown to anyone. codeHash is sha256("<sid>:<code>");
 * agents before 1.2 send none, and their sid is the code shown in their window (legacyCode).
 */
const sessions = new Map();
const codeFailures = [];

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

function clientIp(req) {
  const fwd = req.headers['x-forwarded-for'];
  return (typeof fwd === 'string' && fwd.split(',')[0].trim()) || req.socket.remoteAddress || '';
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
    if (s.codeHash ? sameSecret(codeHash(s.sid, code), s.codeHash) : sameSecret(code, s.legacyCode)) return s;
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
    caps: s.info.caps,
    ip: s.ip,
    connectedAt: s.connectedAt,
    lastSeen: s.lastSeen,
    busy: s.busyShells.size > 0,
    busyShells: [...s.busyShells],
  };
}

// ---------------------------------------------------------------- agents

const wss = new WebSocketServer({ noServer: true, maxPayload: 64 * 1024 * 1024 });

wss.on('connection', (ws, req) => {
  const ip = clientIp(req);
  let sid = null;
  ws.isAlive = true;
  ws.on('pong', () => {
    ws.isAlive = true;
    const s = sid && sessions.get(sid);
    if (s && s.ws === ws) s.lastSeen = new Date().toISOString();
  });

  const helloTimer = setTimeout(() => ws.terminate(), HELLO_TIMEOUT_MS);

  ws.on('message', (data, isBinary) => {
    if (isBinary) return;
    let msg;
    try {
      msg = JSON.parse(data.toString('utf8'));
    } catch {
      return;
    }

    if (msg.t === 'hello' && sid === null) {
      clearTimeout(helloTimer);
      const wanted = String(msg.sid || '');
      const hash = typeof msg.codeHash === 'string' && /^[0-9a-f]{64}$/.test(msg.codeHash) ? msg.codeHash : null;
      const legacyCode = hash ? null : normalizeCode(wanted);
      if (!SID_RE.test(wanted) || typeof msg.secret !== 'string' || msg.secret.length < 16 || (!hash && !CODE_RE.test(legacyCode))) {
        send(ws, { t: 'error', code: 'bad_hello', message: 'invalid session id, code or secret' });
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
        legacyCode,
        ip,
        info: {
          host: String(msg.host || ''),
          user: String(msg.user || ''),
          os: String(msg.os || ''),
          elevated: Boolean(msg.elevated),
          ps: String(msg.ps || ''),
          agent: String(msg.agent || ''),
          // Agents before 1.1 send no caps and can only run commands.
          caps: Array.isArray(msg.caps) ? msg.caps.map(String) : ['exec'],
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
}, PING_MS).unref();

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

function serveExe(req, res) {
  fs.stat(EXE_PATH, (err, st) => {
    if (err || !st.isFile()) return json(res, 404, { error: 'not found' });
    res.writeHead(200, {
      'Content-Type': 'application/vnd.microsoft.portable-executable',
      'Content-Length': st.size,
      'Content-Disposition': `attachment; filename="${path.basename(EXE_PATH)}"`,
      'Cache-Control': 'no-cache',
      'Last-Modified': st.mtime.toUTCString(),
    });
    if (req.method === 'HEAD') return res.end();
    fs.createReadStream(EXE_PATH).pipe(res);
  });
}

async function handleApi(req, res, url) {
  if (!authorized(req)) return json(res, 401, { error: 'unauthorized' });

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
  const hasCodeCheck = s.info.caps.includes('code');
  const hasShells = s.info.caps.includes('shells');
  const shell = url.searchParams.get('shell') || MAIN_SHELL;
  if (!SHELL_RE.test(shell)) return json(res, 400, { error: 'a shell name is 1-24 letters, digits, dashes or underscores' });
  const shellKey = shell.toLowerCase();
  if (!hasShells && (shellKey !== MAIN_SHELL || action === 'close-shell')) {
    return json(res, 400, { error: `this agent (version ${s.info.agent || 'unknown'}) has a single PowerShell session; more need shellbridge 1.3 or later` });
  }

  try {
    switch (action) {
      case 'connect': {
        if (hasCodeCheck) await request(s, { t: 'verify', code }, 15_000);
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
        if (!hasShells) return json(res, 200, { shells: [{ name: MAIN_SHELL, busy: s.busyShells.has(MAIN_SHELL) }] });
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
  log('exec', label(s), `shell=${shell}`, `timeout=${timeout}s`, JSON.stringify(cmd.length > 300 ? cmd.slice(0, 300) + '…' : cmd));
  try {
    // The agent enforces the timeout itself; the margin covers restarting PowerShell (or opening a new shell).
    const r = await request(s, { t: 'exec', code, cmd, timeout, ...(shellKey === MAIN_SHELL ? {} : { shell }) }, (timeout + 45) * 1000);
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
  const cap = action === 'screenshot' ? 'screen' : 'input';
  if (!s.info.caps.includes(cap)) {
    const what = action === 'screenshot' ? 'take screenshots' : 'control the mouse and keyboard';
    return json(res, 400, { error: `this agent (version ${s.info.agent || 'unknown'}) cannot ${what}; it needs shellbridge 1.1 or later` });
  }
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
      const r = await request(s, { t: 'screenshot', code, monitor: num('monitor'), x: num('x'), y: num('y'), width: num('width'), height: num('height'), maxWidth: num('maxWidth') }, 60_000);
      if (!r.ok) {
        log('screenshot failed', label(s), r.error);
        return json(res, 422, { error: r.error || 'screenshot failed' });
      }
      log('screenshot', label(s), `${r.width}x${r.height} at ${r.x},${r.y} -> ${r.imageWidth}x${r.imageHeight}`);
      const { t, id, ok, ...shot } = r;
      return json(res, 200, shot);
    }
    if (!INPUT_ACTIONS.includes(body.action)) return json(res, 400, { error: `action must be one of ${INPUT_ACTIONS.join(', ')}` });
    const msg = { t: 'input', code, action: body.action };
    for (const k of ['x', 'y', 'x2', 'y2', 'count', 'amount']) if (num(k) !== undefined) msg[k] = num(k);
    for (const k of ['button', 'text', 'keys']) if (typeof body[k] === 'string') msg[k] = body[k];
    if (typeof body.horizontal === 'boolean') msg.horizontal = body.horizontal;
    const shown = { ...msg, t: undefined, code: undefined };
    if (typeof shown.text === 'string' && shown.text.length > 100) shown.text = shown.text.slice(0, 100) + '…';
    log('input', label(s), JSON.stringify(shown));
    const r = await request(s, msg, 60_000);
    if (!r.ok) return json(res, 422, { error: r.error || 'input failed' });
    return json(res, 200, { ok: true });
  } finally {
    if (sessions.get(s.sid) === s) s.uiBusy = false;
  }
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://relay');
  try {
    if (url.pathname === '/healthz') return json(res, 200, { ok: true, sessions: sessions.size });
    if (DOWNLOAD_PATH && url.pathname === DOWNLOAD_PATH && (req.method === 'GET' || req.method === 'HEAD')) return serveExe(req, res);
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
  wss.handleUpgrade(req, socket, head, (ws) => wss.emit('connection', ws, req));
});

server.listen(PORT, () => log(`shellbridge relay listening on :${PORT}${DOWNLOAD_PATH ? `, serving ${DOWNLOAD_PATH}` : ''}`));

for (const sig of ['SIGTERM', 'SIGINT']) {
  process.on(sig, () => {
    for (const ws of wss.clients) ws.close(1001, 'relay restarting');
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 3000).unref();
  });
}
