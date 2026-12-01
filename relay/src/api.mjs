// The operator API (/api), the MCP server's way to a PC: the operator token and the MCP server's version on every
// request, and the session code (X-Shellbridge-Code) to pick a PC and act on it: commands in named shells, screenshots
// and input, shells, and the session's end. See README, Operator API.
import crypto from 'node:crypto';
import {
  VERSION,
  OPERATOR_TOKEN,
  ADMIN_TOKEN,
  MAX_IMAGE_WIDTH,
  DEFAULT_TIMEOUT,
  MAX_TIMEOUT,
  MAX_COMMAND_BYTES,
  SHELL_RE,
  MAIN_SHELL,
  INPUT_ACTIONS,
  MAX_ACTIONS,
  MAX_POINTS,
} from './config.mjs';
import { log, json, readBody, sameSecret, clientIp, field, normalizeCode } from './util.mjs';
import { findByCode, tooManyFailures, codeFailed, request, Denied, Failed, label, publicInfo, listSessions, isCurrent } from './sessions.mjs';
import { addEvent, updateEvent, adminChanged, clip } from './records.mjs';

function authorized(req) {
  const m = /^Bearer\s+(.+)$/i.exec(req.headers.authorization || '');
  return Boolean(m) && sameSecret(m[1].trim(), OPERATOR_TOKEN);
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

export async function handleApi(req, res, url) {
  if (!authorized(req)) return json(res, 401, { error: 'unauthorized' });
  const client = req.headers['x-shellbridge-client'];
  if (client !== VERSION) {
    return json(res, 426, { error: `this shellbridge MCP server is version ${client || 'unknown'}; the relay accepts only ${VERSION}: install the matching MCP server and skill` });
  }

  // Connected PCs, without anything that would let you act on one: that takes the code.
  if (url.pathname === '/api/sessions' && req.method === 'GET') {
    return json(res, 200, listSessions());
  }

  const m = /^\/api\/session\/(connect|exec|reset|end|screenshot|input|shells|close-shell)$/.exec(url.pathname);
  if (!m || req.method !== 'POST') return json(res, 404, { error: 'not found' });
  const action = m[1];

  if (tooManyFailures()) return json(res, 429, { error: 'too many wrong session codes; wait a minute' });
  const code = normalizeCode(req.headers['x-shellbridge-code']);
  if (!code) return json(res, 403, { error: 'a session code is required (header X-Shellbridge-Code): ask the person at the PC for the code in their shellbridge window' });
  const s = findByCode(code);
  if (!s) {
    codeFailed();
    log('wrong session code', action, clientIp(req));
    return json(res, 403, { error: 'no PC has that session code: check it with the person at the PC (it changes every time they start a session)' });
  }
  const shell = url.searchParams.get('shell') || MAIN_SHELL;
  if (!SHELL_RE.test(shell)) return json(res, 400, { error: 'a shell name is 1-24 letters, digits, dashes or underscores' });
  const shellKey = shell.toLowerCase();
  const rec = s.rec;
  if (rec) rec.operatorAt = new Date().toISOString();

  try {
    switch (action) {
      case 'connect': {
        await request(s, { t: 'verify', code }, 15_000);
        log('operator connected', label(s));
        addEvent(rec, { kind: 'operator', ip: clientIp(req), via: 'operator API' });
        return json(res, 200, publicInfo(s));
      }
      case 'exec':
        return await handleExec(req, res, url, s, code, shell, shellKey);
      case 'reset': {
        if (s.busyShells.has(shellKey)) return json(res, 409, { error: `a command is running in shell '${shell}'; it is stopped by its timeout, or close the shell` });
        s.busyShells.add(shellKey);
        adminChanged(rec);
        try {
          const r = await request(s, { t: 'reset', code, shell }, 60_000);
          log('reset', label(s), `shell=${shell}`);
          addEvent(rec, { kind: 'reset', shell, note: r.note || 'PowerShell restarted' });
          return json(res, 200, { note: r.note || 'PowerShell restarted' });
        } finally {
          if (isCurrent(s)) s.busyShells.delete(shellKey);
          adminChanged(rec);
        }
      }
      case 'shells': {
        const r = await request(s, { t: 'shells', code }, 15_000);
        const list = Array.isArray(r.shells) ? r.shells : [];
        addEvent(rec, { kind: 'shells', shells: list.map((x) => field(x?.name)).slice(0, 16) });
        return json(res, 200, { shells: list });
      }
      case 'close-shell': {
        const r = await request(s, { t: 'close_shell', code, shell }, 15_000);
        log('close shell', label(s), `shell=${shell}`, `closed=${Boolean(r.closed)}`);
        addEvent(rec, { kind: 'close_shell', shell, closed: Boolean(r.closed) });
        if (!r.closed) return json(res, 404, { error: `there is no PowerShell session named '${shell}'` });
        return json(res, 200, { note: `PowerShell session '${shell}' closed, with everything it started` });
      }
      case 'end': {
        addEvent(rec, { kind: 'end' });
        s.ending = true;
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
      addEvent(rec, { kind: 'denied', action });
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
  // The admin panel shows the command as it starts and its output when it finishes (in memory only).
  const ev = addEvent(s.rec, { kind: 'exec', shell, timeout, cmd: clip(cmd), state: 'running' });
  adminChanged(s.rec);
  try {
    // The agent enforces the timeout itself; the margin covers restarting PowerShell (or opening a new shell).
    const r = await request(s, { t: 'exec', code, cmd, timeout, shell }, (timeout + 45) * 1000);
    log('result', label(s), `errors=${Boolean(r.hadErrors)}`, `exit=${r.exitCode ?? '-'}`, `timedOut=${Boolean(r.timedOut)}`, `${Date.now() - started}ms`);
    const result = {
      shell: r.shell || shell,
      cwd: r.cwd ?? null,
      output: String(r.output ?? ''),
      hadErrors: Boolean(r.hadErrors),
      exitCode: r.exitCode ?? null,
      durationMs: r.durationMs ?? Date.now() - started,
      timedOut: Boolean(r.timedOut),
      truncated: Boolean(r.truncated),
      note: r.note || null,
    };
    Object.assign(ev, result, { state: 'done', output: clip(result.output) });
    updateEvent(s.rec, ev);
    return json(res, 200, result);
  } catch (e) {
    Object.assign(ev, { state: 'failed', error: e instanceof Denied ? 'refused by the PC: wrong session code' : e.message });
    updateEvent(s.rec, ev);
    throw e;
  } finally {
    if (isCurrent(s)) s.busyShells.delete(shellKey);
    adminChanged(s.rec);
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
  adminChanged(s.rec);
  try {
    if (action === 'screenshot') {
      const r = await request(s, { t: 'screenshot', code, monitor: num('monitor'), x: num('x'), y: num('y'), width: num('width'), height: num('height'), maxWidth: clampWidth(num('maxWidth')) }, 60_000);
      if (!r.ok) {
        log('screenshot failed', label(s), r.error);
        addEvent(s.rec, { kind: 'screenshot', error: field(r.error || 'screenshot failed') });
        return json(res, 422, { error: r.error || 'screenshot failed' });
      }
      log('screenshot', label(s), `${r.width}x${r.height} at ${r.x},${r.y} -> ${r.imageWidth}x${r.imageHeight}`);
      addEvent(s.rec, { kind: 'screenshot', ...shotInfo(r), png: shotPng(r) });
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
    // The panel shows the actions with the text typed: it keeps them in memory only, never in the log.
    const ev = addEvent(s.rec, { kind: 'input', actions, state: 'running' });
    let r;
    try {
      r = await request(s, msg, 120_000);
    } catch (e) {
      Object.assign(ev, { state: 'failed', error: e instanceof Denied ? 'refused by the PC: wrong session code' : e.message });
      updateEvent(s.rec, ev);
      throw e;
    }
    const { t, id, ...result } = r;
    if (r.shot) log('screenshot', label(s), `${r.shot.width}x${r.shot.height} at ${r.shot.x},${r.shot.y} -> ${r.shot.imageWidth}x${r.shot.imageHeight}`);
    Object.assign(ev, { state: 'done', ok: Boolean(r.ok), done: Number(r.done) || 0, error: r.error ? field(r.error) : undefined, shotError: r.shotError ? field(r.shotError) : undefined });
    if (r.shot) Object.assign(ev, shotInfo(r.shot), { png: shotPng(r.shot) });
    updateEvent(s.rec, ev);
    // 200 even when an action failed: the reply says how many ran and carries the screenshot of the outcome.
    return json(res, 200, result);
  } finally {
    if (isCurrent(s)) s.uiBusy = false;
    adminChanged(s.rec);
  }
}

/** The geometry of a screenshot, for the admin panel. */
function shotInfo(r) {
  const n = (v) => (Number.isFinite(v) ? Math.round(v) : 0);
  return { x: n(r.x), y: n(r.y), width: n(r.width), height: n(r.height), imageWidth: n(r.imageWidth), imageHeight: n(r.imageHeight) };
}

/** A screenshot's PNG, kept for the admin panel; nothing when the panel is off. */
function shotPng(r) {
  if (!ADMIN_TOKEN || typeof r.png !== 'string') return undefined;
  const png = Buffer.from(r.png, 'base64');
  return png.length >= 8 && png.readUInt32BE(0) === 0x89504e47 ? png : undefined;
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
