// shellbridge relay. The portable agent (shellbridge.exe) started on a PC connects
// out to /agent over WebSocket and keeps the connection while its window is open;
// the operator lists those PCs, runs PowerShell on them and sees and controls their
// screen through /api.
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
const SID_RE = /^[A-Z0-9]{4,12}$/;

/** sid -> { ws, info, secret, ip, connectedAt, lastSeen, busy, uiBusy, pending: Map<id, {resolve, reject, timer}> } */
const sessions = new Map();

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

function normalizeSid(sid) {
  return String(sid || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
}

function displaySid(sid) {
  return sid.length === 6 ? `${sid.slice(0, 3)}-${sid.slice(3)}` : sid;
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
  session.busy = false;
  session.uiBusy = false;
}

/** Sends a request to the agent and resolves with its reply (matched by id). */
function request(session, msg, timeoutMs) {
  const id = crypto.randomUUID();
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      session.pending.delete(id);
      reject(new Error('the agent did not answer in time'));
    }, timeoutMs);
    session.pending.set(id, { resolve, reject, timer });
    send(session.ws, { ...msg, id });
  });
}

function publicInfo(sid, s) {
  return {
    id: displaySid(sid),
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
    busy: s.busy,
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
      const wanted = normalizeSid(msg.sid);
      if (!SID_RE.test(wanted) || typeof msg.secret !== 'string' || msg.secret.length < 16) {
        send(ws, { t: 'error', code: 'bad_hello', message: 'invalid session id or secret' });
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
      sessions.set(sid, {
        ws,
        secret: msg.secret,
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
        busy: false,
        uiBusy: false,
        pending: new Map(),
      });
      send(ws, { t: 'welcome', sid });
      log(`agent ${existing ? 'reconnected' : 'connected'}`, displaySid(sid), msg.host, msg.user, `admin=${Boolean(msg.elevated)}`, ip);
      return;
    }

    const s = sid && sessions.get(sid);
    if (!s || s.ws !== ws) return;
    s.lastSeen = new Date().toISOString();
    const replies = ['result', 'reset_done', 'end_ack', 'shot', 'input_done'];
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
      log('agent disconnected', displaySid(sid), s.info.host);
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
  const text = JSON.stringify(body);
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(text);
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
  const h = req.headers.authorization || '';
  const m = /^Bearer\s+(.+)$/i.exec(h);
  return Boolean(m) && sameSecret(m[1].trim(), OPERATOR_TOKEN);
}

function serveExe(req, res) {
  if (!EXE_PATH) return json(res, 404, { error: 'not found' });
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

  if (url.pathname === '/api/sessions' && req.method === 'GET') {
    return json(res, 200, [...sessions].map(([sid, s]) => publicInfo(sid, s)));
  }

  const m = /^\/api\/sessions\/([^/]+)\/(exec|reset|end|screenshot|input)$/.exec(url.pathname);
  if (!m || req.method !== 'POST') return json(res, 404, { error: 'not found' });
  const sid = normalizeSid(decodeURIComponent(m[1]));
  const s = sessions.get(sid);
  if (!s) return json(res, 404, { error: `no session ${m[1]}` });
  const action = m[2];

  if (action === 'exec') {
    let cmd;
    try {
      cmd = await readBody(req, MAX_COMMAND_BYTES);
    } catch (e) {
      return json(res, 413, { error: e.message });
    }
    if (!cmd.trim()) return json(res, 400, { error: 'empty command' });
    const t = Number(url.searchParams.get('timeout') || DEFAULT_TIMEOUT);
    const timeout = Number.isFinite(t) ? Math.min(Math.max(Math.round(t), 1), MAX_TIMEOUT) : DEFAULT_TIMEOUT;
    if (s.busy) return json(res, 409, { error: 'a command is already running in this session' });
    s.busy = true;
    const started = Date.now();
    log('exec', displaySid(sid), s.info.host, `timeout=${timeout}s`, JSON.stringify(cmd.length > 300 ? cmd.slice(0, 300) + '…' : cmd));
    try {
      // The agent enforces the timeout itself; the margin covers restarting PowerShell.
      const r = await request(s, { t: 'exec', cmd, timeout }, (timeout + 30) * 1000);
      log('result', displaySid(sid), `errors=${Boolean(r.hadErrors)}`, `exit=${r.exitCode ?? '-'}`, `timedOut=${Boolean(r.timedOut)}`, `${Date.now() - started}ms`);
      return json(res, 200, {
        output: String(r.output ?? ''),
        hadErrors: Boolean(r.hadErrors),
        exitCode: r.exitCode ?? null,
        durationMs: r.durationMs ?? Date.now() - started,
        timedOut: Boolean(r.timedOut),
        truncated: Boolean(r.truncated),
        note: r.note || null,
      });
    } catch (e) {
      log('exec failed', displaySid(sid), e.message);
      return json(res, 502, { error: e.message });
    } finally {
      if (sessions.get(sid) === s) s.busy = false;
    }
  }

  if (action === 'screenshot' || action === 'input') return handleScreen(req, res, sid, s, action);

  if (action === 'reset') {
    if (s.busy) return json(res, 409, { error: 'a command is running; it is stopped by its timeout' });
    s.busy = true;
    try {
      const r = await request(s, { t: 'reset' }, 60_000);
      log('reset', displaySid(sid), s.info.host);
      return json(res, 200, { note: r.note || 'PowerShell restarted' });
    } catch (e) {
      return json(res, 502, { error: e.message });
    } finally {
      if (sessions.get(sid) === s) s.busy = false;
    }
  }

  // end: the agent stops PowerShell, disconnects and does not reconnect.
  try {
    await request(s, { t: 'end' }, 15_000);
  } catch {
    // It may close before acknowledging.
  }
  log('end', displaySid(sid), s.info.host);
  return json(res, 200, { note: 'session ended' });
}

const INPUT_ACTIONS = ['click', 'move', 'drag', 'scroll', 'type', 'key'];

/** Screenshots and mouse/keyboard input: one at a time per session, alongside a running command. */
async function handleScreen(req, res, sid, s, action) {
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
      const r = await request(s, { t: 'screenshot', monitor: num('monitor'), x: num('x'), y: num('y'), width: num('width'), height: num('height'), maxWidth: num('maxWidth') }, 60_000);
      if (!r.ok) {
        log('screenshot failed', displaySid(sid), r.error);
        return json(res, 422, { error: r.error || 'screenshot failed' });
      }
      log('screenshot', displaySid(sid), s.info.host, `${r.width}x${r.height} at ${r.x},${r.y} -> ${r.imageWidth}x${r.imageHeight}`);
      const { t, id, ok, ...shot } = r;
      return json(res, 200, shot);
    }
    if (!INPUT_ACTIONS.includes(body.action)) return json(res, 400, { error: `action must be one of ${INPUT_ACTIONS.join(', ')}` });
    const msg = { t: 'input', action: body.action };
    for (const k of ['x', 'y', 'x2', 'y2', 'count', 'amount']) if (num(k) !== undefined) msg[k] = num(k);
    for (const k of ['button', 'text', 'keys']) if (typeof body[k] === 'string') msg[k] = body[k];
    if (typeof body.horizontal === 'boolean') msg.horizontal = body.horizontal;
    const shown = { ...msg, t: undefined };
    if (typeof shown.text === 'string' && shown.text.length > 100) shown.text = shown.text.slice(0, 100) + '…';
    log('input', displaySid(sid), s.info.host, JSON.stringify(shown));
    const r = await request(s, msg, 60_000);
    if (!r.ok) return json(res, 422, { error: r.error || 'input failed' });
    return json(res, 200, { ok: true });
  } catch (e) {
    log(`${action} failed`, displaySid(sid), e.message);
    return json(res, 502, { error: e.message });
  } finally {
    if (sessions.get(sid) === s) s.uiBusy = false;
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
