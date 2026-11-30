// shellbridge relay. The portable agent (shellbridge.exe) connects out to /agent over
// WebSocket while the person at the PC has a session started. The operator runs
// PowerShell on it and sees and controls its screen through /api, but only with the
// session code shown in that PC's window (header X-Shellbridge-Code); the agent checks
// the code again on every request. The relay finds a session by a hash of its code and never
// lists or logs codes. It is still trusted: it sees each code in the operator's requests and
// every command, output and screenshot (see README, Security model).
// With ADMIN_TOKEN set it also serves the admin panel (/admin): the connected PCs, each
// session's commands, outputs, screenshots and input as they happen (kept in memory only),
// and a live view of a PC's screen. The live view needs the session code like everything else
// that touches a PC: the relay keeps a code in memory once the agent has accepted it.
// It also serves the download page (/, /downloads.json) and the downloads themselves.
// Expose only those and /agent publicly; keep /api and /admin private (see README).
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import dgram from 'node:dgram';
import { WebSocketServer } from 'ws';

// The relay accepts only agents and MCP servers of exactly this version: no backwards compatibility.
const VERSION = JSON.parse(fs.readFileSync(new URL('./package.json', import.meta.url), 'utf8')).version;
const PORT = Number(process.env.PORT || 8080);
const AGENT_KEY = secret('AGENT_KEY');
const OPERATOR_TOKEN = secret('OPERATOR_TOKEN');
// The admin panel's password. Without it the panel is off, and the relay keeps no activity or codes.
const ADMIN_TOKEN = secret('ADMIN_TOKEN', { optional: true });
const EXE_PATH = process.env.EXE_PATH || '';
// Optional: a JSON file for the names given to PCs in the admin panel, the only thing the panel keeps on
// disk. Without it the names last until the relay restarts.
const NAMES_FILE = process.env.NAMES_FILE || '';
// The direct live view (prototype). STUN: the relay answers STUN binding requests on this UDP port (0: off), and the
// panel and the agent ask it at the host they reach the relay by, to learn their public addresses; ICE_SERVERS adds
// other stun: URLs. TURN (optional): coturn with use-auth-secret, for the turn:/turns: URLs in TURN_URLS; the relay
// gives both sides credentials for TURN_TTL_S, made with TURN_SECRET (coturn's static-auth-secret).
const STUN_PORT = Number(process.env.STUN_PORT ?? 3478);
const ICE_SERVERS = String(process.env.ICE_SERVERS || '')
  .split(',')
  .map((u) => u.trim())
  .filter((u) => /^stun:[A-Za-z0-9.-]+(:\d{1,5})?$/.test(u));
const TURN_URLS = String(process.env.TURN_URLS || '')
  .split(',')
  .map((u) => u.trim())
  .filter((u) => /^turns?:[A-Za-z0-9.-]+(:\d{1,5})?(\?transport=(udp|tcp))?$/.test(u));
const TURN_SECRET = secret('TURN_SECRET', { optional: true });
const TURN_TTL_S = 12 * 3600;
const STUN_PER_IP_S = 20; // binding requests a second answered from one address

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

// Admin panel
const ADMIN_SESSION_MS = 12 * 3600_000; // how long a sign-in lasts
const MAX_LOGIN_FAILURES = 10; // wrong admin passwords per minute, from all addresses
const KEEP_ENDED_MS = 2 * 3600_000; // how long an ended session stays in the panel
const FORGET_CODE_MS = 15 * 60_000; // a disconnected session's code is forgotten after this
const MAX_RECORDS = 40; // PCs in the panel, connected or not
const MAX_NAME = 64; // characters of a PC name given in the panel
const MAX_EVENTS = 500; // activity entries kept per session
const MAX_EVENT_TEXT = 256 * 1024; // characters kept of a command or its output
const MAX_SESSION_TEXT = 8 * 1024 * 1024; // characters of commands and output kept per session
const MAX_IMAGES = 20; // screenshots kept per session
const MAX_IMAGE_BYTES = 150 * 1024 * 1024; // screenshots kept across all sessions
const MAX_VIEWER_BUFFER = 2 * 1024 * 1024; // a viewer this far behind skips live view frames
const MAX_VIEWER_LAG_MS = 1500; // or one whose oldest unreceived frame is this much past its round trip
// The live view's H.264: width, frames a second and bitrate. Auto (the default) starts at `bitrate` and follows the
// connection up to `maxBitrate` (rateTick here, AutoRate in the agent), stepping the width down when it is low.
const VIDEO_PRESETS = {
  auto: { maxWidth: 1920, fps: 30, bitrate: 2_000_000, maxBitrate: 8_000_000, auto: true },
  low: { maxWidth: 960, fps: 10, bitrate: 600_000 },
  medium: { maxWidth: 1280, fps: 20, bitrate: 1_500_000 },
  high: { maxWidth: 1920, fps: 30, bitrate: 4_000_000 },
};
// The admin panel's Custom preset: any of these fields, kept within these limits.
const CUSTOM_LIMITS = { maxWidth: [320, 4096], fps: [1, 60], bitrate: [250_000, 20_000_000] };
// Auto, the viewers' side: the bitrate the agent is told they can take (stream_rate), from their frame receipts.
const AUTO_MIN_BITRATE = 250_000;
const RATE_TICK_MS = 1000;
const MAX_INFLIGHT = 2000; // frames per viewer waiting for its receipt; more and it is too far behind
// Not a schedule: the shortest gap between two requests for a whole picture, which are made only when a viewer
// needs one (it joined a running stream, fell behind, or its decoder failed).
const REFRESH_MS = 500;

/**
 * sid -> { ws, sid, secret, codeHash, info, ip, connectedAt, lastSeen, busyShells (Set of shell names), uiBusy,
 *          pending: Map<id, {resolve, reject, timer}>, rec }
 * sid is the agent's random routing id, never shown to anyone. codeHash is sha256("<sid>:<code>").
 * rec is the session's record in the admin panel (see records), which outlives reconnects.
 */
const sessions = new Map();
const codeFailures = [];
const socketsByIp = new Map(); // ip -> open agent sockets
const upgradesByIp = new Map(); // ip -> timestamps of recent agent connection attempts
let pending = 0;

function secret(name, { optional = false } = {}) {
  const file = process.env[`${name}_FILE`];
  const value = file ? fs.readFileSync(file, 'utf8').trim() : (process.env[name] || '').trim();
  if (!value && !optional) {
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
        if (reply.t === 'denied') {
          reject(new Denied(reply.error || 'the agent refused the session code'));
          return;
        }
        rememberCode(session.rec, msg.code); // the agent took it, failed or not
        if (reply.t === 'failed') reject(new Failed(reply.error || 'the agent could not do that'));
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

// ---------------------------------------------------------------- admin panel: records and activity

/**
 * key -> record of one PC for the admin panel: { key, pc, sid, secretHash, info, ip, connectedAt,
 * lastSeen, state ('connected' | 'disconnected' | 'ended'), endedAt, session (the live session or null),
 * knownCode, operatorAt, events, video }. pc is the agent's PC id (a hash of Windows' machine id and the
 * computer name), never sent to the panel or logged. A PC's next session continues its record, unless
 * that record has a live session already: two at once get one record each, and the one whose session goes
 * first joins the other (foldRecord). sid, secretHash and connectedAt are the latest session's. A record stays for KEEP_ENDED_MS after its last session ends.
 * Nothing here is written to disk.
 *
 * knownCode is the session code once the agent has accepted it (from the operator, or typed into the
 * panel), so the live view needs no second copy of it; it is never sent to the panel or logged, and is
 * dropped when the session ends, FORGET_CODE_MS after the PC disconnected, or when the PC's next
 * session has another code (a fixed Start with Windows code carries over: its hash is checked).
 */
const records = new Map();
const pcNames = new Map(loadNames()); // PC id -> the name given in the panel
const loginFailures = [];
let nextEventId = 1;
let nextStream = 1;

function sha256(text) {
  return crypto.createHash('sha256').update(String(text)).digest('hex');
}

/** A key for signing, derived from ADMIN_TOKEN: the same after a restart, different for each use. */
function adminKey(use) {
  return ADMIN_TOKEN ? crypto.createHash('sha256').update(`shellbridge ${use}\n${ADMIN_TOKEN}`).digest() : null;
}
const COOKIE_KEY = adminKey('admin cookie');
const PC_KEY_KEY = adminKey('pc key');

/**
 * The panel's name for a PC that stays the same through relay restarts (records get new keys), so it can find the
 * PC again and keep its session code in the browser; derived from the PC id, which it does not reveal.
 */
function pcKey(pc) {
  return pc && PC_KEY_KEY ? crypto.createHmac('sha256', PC_KEY_KEY).update(pc).digest('base64url').slice(0, 22) : null;
}

function newRecord(pc, sid, secretValue, info, ip, connectedAt) {
  return {
    key: crypto.randomBytes(9).toString('base64url'),
    pc,
    sid,
    secretHash: sha256(secretValue),
    info,
    ip,
    connectedAt,
    lastSeen: connectedAt,
    state: 'connected',
    endedAt: null,
    session: null,
    knownCode: null,
    operatorAt: null,
    events: [],
    video: { state: 'off', viewers: new Set(), stream: 0, preset: 'auto', monitor: 0, monitors: [], error: null, controller: null, refreshAt: 0, custom: { ...VIDEO_PRESETS.medium }, seq: 0, rate: 0, rateDownAt: 0, routeKey: null, controlDirect: null },
  };
}

/**
 * The record an agent's hello continues: its live session's, a disconnected one of the same agent
 * session (same id and secret), or else the latest record of the same PC without a live session.
 */
function recordFor(existing, sid, secretValue, pc) {
  if (existing) return existing.rec;
  let latest = null;
  for (const rec of records.values()) {
    if (rec.sid === sid && rec.state === 'disconnected' && sameSecret(rec.secretHash, sha256(secretValue))) return rec;
    if (rec.pc === pc && !rec.session && (!latest || Date.parse(rec.endedAt) > Date.parse(latest.endedAt))) latest = rec;
  }
  return latest;
}

/** A new session on a PC already listed: its record now follows that session. */
function nextSession(rec, sid, secretValue, hash, connectedAt) {
  if (rec.knownCode && !sameSecret(codeHash(sid, rec.knownCode), hash)) {
    // Another code: the panel needs it again before it can watch.
    rec.knownCode = null;
    const v = rec.video;
    if (v.viewers.size) {
      v.error = 'A new session started on this PC: start the live view again with its code';
      videoState(rec);
      for (const a of v.viewers) a.watching = null;
      v.viewers.clear();
    }
  }
  Object.assign(rec, { sid, secretHash: sha256(secretValue), connectedAt });
}

function cleanName(value) {
  return String(value ?? '').replace(/[\u0000-\u001f\u007f-\u009f]/g, ' ').replace(/\s+/g, ' ').trim().slice(0, MAX_NAME);
}

function loadNames() {
  if (!NAMES_FILE) return [];
  try {
    const data = JSON.parse(fs.readFileSync(NAMES_FILE, 'utf8'));
    return Object.entries(data)
      .map(([pc, name]) => [pc, cleanName(name)])
      .filter(([pc, name]) => /^[0-9a-f]{32}$/.test(pc) && name);
  } catch (e) {
    if (e.code !== 'ENOENT') log('could not read the PC names:', e.message);
    return [];
  }
}

function saveNames() {
  if (!NAMES_FILE) return;
  const tmp = `${NAMES_FILE}.tmp`;
  try {
    fs.writeFileSync(tmp, `${JSON.stringify(Object.fromEntries(pcNames), null, 2)}\n`, { mode: 0o600 });
    fs.renameSync(tmp, NAMES_FILE);
  } catch (e) {
    log('could not save the PC names:', e.message);
  }
}

/** Gives a PC a name of its own in the panel, or back its computer name (empty, or the same). */
function renamePc(key, value) {
  const rec = records.get(String(key || ''));
  if (!rec) return;
  const name = cleanName(value);
  if (name && name !== rec.info.host) pcNames.set(rec.pc, name);
  else pcNames.delete(rec.pc);
  saveNames();
  log('PC renamed', rec.info.host || '?');
  for (const r of records.values()) if (r.pc === rec.pc) adminChanged(r);
}

function rememberCode(rec, code) {
  if (!ADMIN_TOKEN || !rec || !code || rec.knownCode === code) return;
  rec.knownCode = code;
  adminChanged(rec);
}

function summary(rec) {
  const s = rec.session;
  const v = rec.video;
  return {
    key: rec.key,
    pcKey: pcKey(rec.pc),
    name: pcNames.get(rec.pc) || null,
    host: rec.info.host,
    user: rec.info.user,
    os: rec.info.os,
    elevated: rec.info.elevated,
    service: rec.info.service === true,
    ps: rec.info.ps,
    agent: rec.info.agent,
    ip: rec.ip,
    connectedAt: rec.connectedAt,
    lastSeen: s ? s.lastSeen : rec.lastSeen,
    state: rec.state,
    endedAt: rec.endedAt,
    helper: Boolean(rec.knownCode),
    operatorAt: rec.operatorAt,
    busyShells: s ? [...s.busyShells] : [],
    screenBusy: Boolean(s && s.uiBusy),
    video: { state: v.state, viewers: v.viewers.size, preset: v.preset, monitor: v.monitor, monitors: v.monitors, error: v.error, blocked: Boolean(v.blocked), controlled: Boolean(v.controller) },
  };
}

/** A command or output as kept: at most MAX_EVENT_TEXT characters, the start and the end. */
function clip(text) {
  text = String(text ?? '');
  if (text.length <= MAX_EVENT_TEXT) return text;
  const half = MAX_EVENT_TEXT / 2;
  return `${text.slice(0, half)}\n\n… ${text.length - MAX_EVENT_TEXT} characters not kept …\n\n${text.slice(-half)}`;
}

function publicEvent(ev) {
  const { png, ...rest } = ev;
  return { ...rest, image: Boolean(png) };
}

/** Adds an entry to a session's activity and sends it to the panels showing that session. */
function addEvent(rec, ev) {
  if (!ADMIN_TOKEN || !rec) return ev;
  ev.id = nextEventId++;
  ev.at = new Date().toISOString();
  rec.events.push(ev);
  if (rec.events.length > MAX_EVENTS) rec.events.splice(0, rec.events.length - MAX_EVENTS);
  trimText(rec);
  if (ev.png) trimImages();
  emitEvent(rec, ev);
  return ev;
}

/** Sends a changed entry (a command that finished, say) again; the panel replaces it by id. */
function updateEvent(rec, ev) {
  if (!ADMIN_TOKEN || !rec || !ev.id) return;
  trimText(rec);
  if (ev.png) trimImages();
  emitEvent(rec, ev);
}

/** Keeps a session's commands and output under MAX_SESSION_TEXT characters, dropping the oldest output first. */
function trimText(rec) {
  let total = 0;
  for (const e of rec.events) total += (e.cmd?.length || 0) + (e.output?.length || 0);
  for (const e of rec.events) {
    if (total <= MAX_SESSION_TEXT) break;
    if (e.output) {
      total -= e.output.length;
      e.output = '';
      e.outputDropped = true;
    }
  }
}

/** Keeps at most MAX_IMAGES screenshots per session and MAX_IMAGE_BYTES in all, dropping the oldest. */
function trimImages() {
  const all = [];
  for (const rec of records.values()) {
    let n = 0;
    for (let i = rec.events.length - 1; i >= 0; i--) {
      const e = rec.events[i];
      if (!e.png) continue;
      if (++n > MAX_IMAGES) delete e.png;
      else all.push(e);
    }
  }
  all.sort((a, b) => b.id - a.id);
  let bytes = 0;
  for (const e of all) {
    bytes += e.png.length;
    if (bytes > MAX_IMAGE_BYTES) delete e.png;
  }
}

function findImage(id) {
  for (const rec of records.values()) {
    const e = rec.events.find((x) => x.id === id);
    if (e) return e.png || null;
  }
  return null;
}

/** A session's record changed (state, busy shells, live view...): every panel gets the new summary. */
function adminChanged(rec) {
  if (!ADMIN_TOKEN || !rec || !records.has(rec.key)) return;
  const msg = JSON.stringify({ t: 'session', session: summary(rec) });
  for (const a of adminWss.clients) if (a.readyState === a.OPEN) a.send(msg);
}

function emitEvent(rec, ev) {
  const msg = JSON.stringify({ t: 'event', key: rec.key, event: publicEvent(ev) });
  for (const a of adminWss.clients) if (a.subscribed === rec.key && a.readyState === a.OPEN) a.send(msg);
}

/** Drops a record from the panel; `to` is the record that took over its activity, which panels showing it switch to. */
function removeRecord(rec, to = null) {
  for (const a of rec.video.viewers) a.watching = null;
  rec.video.viewers.clear();
  records.delete(rec.key);
  const msg = JSON.stringify({ t: 'gone', key: rec.key, to });
  for (const a of adminWss.clients) {
    if (a.subscribed === rec.key) a.subscribed = to;
    if (a.readyState === a.OPEN) a.send(msg);
  }
}

/** A PC's second session at once had a record of its own: once its session is gone, its activity joins the PC's other record. */
function foldRecord(from, into) {
  into.events = [...from.events, ...into.events].sort((a, b) => a.id - b.id);
  if (into.events.length > MAX_EVENTS) into.events.splice(0, into.events.length - MAX_EVENTS);
  trimText(into);
  removeRecord(from, into.key);
  const msg = JSON.stringify({ t: 'events', key: into.key, events: into.events.map(publicEvent) });
  for (const a of adminWss.clients) if (a.subscribed === into.key && a.readyState === a.OPEN) a.send(msg);
}

/** The agent's socket closed: 'ended' when it closed normally (End session, the helper's end, idle), else 'disconnected'. */
function recordGone(rec, how) {
  rec.session = null;
  rec.state = how;
  rec.endedAt = new Date().toISOString();
  rec.lastSeen = rec.endedAt;
  const v = rec.video;
  const wasOn = v.state !== 'off';
  if (v.controller) endControl(rec, false);
  v.state = 'off';
  v.stream = 0;
  v.blocked = false;
  if (how === 'ended') {
    rec.knownCode = null;
    v.error = wasOn ? 'The session ended' : null;
    videoState(rec);
    for (const a of v.viewers) a.watching = null;
    v.viewers.clear();
  } else {
    v.error = wasOn ? 'The PC disconnected; the live view starts again if it comes back' : null;
    videoState(rec);
  }
  addEvent(rec, { kind: 'agent', text: how === 'ended' ? 'Session ended' : 'Disconnected' });
  adminChanged(rec);
  const live = [...records.values()].find((r) => r !== rec && r.pc === rec.pc && r.session);
  if (live) foldRecord(rec, live);
}

// ---------------------------------------------------------------- admin panel: live view

/** Tells the panels watching a session where its live view stands, and which of them has control. */
function videoState(rec) {
  const v = rec.video;
  const base = { t: 'video', key: rec.key, state: v.state, stream: v.stream, preset: v.preset, custom: v.custom, monitor: v.monitor, monitors: v.monitors, error: v.error, blocked: Boolean(v.blocked), rate: v.preset === 'auto' ? v.rate : null };
  for (const a of v.viewers) {
    if (a.readyState === a.OPEN) a.send(JSON.stringify({ ...base, control: v.controller === a ? 'mine' : v.controller ? 'other' : null }));
  }
  adminChanged(rec);
}

/** A panel's Custom settings, each field a whole number within CUSTOM_LIMITS; missing ones from `fallback`. */
function cleanCustom(c, fallback) {
  const out = { ...fallback };
  if (c && typeof c === 'object') {
    for (const [k, [lo, hi]] of Object.entries(CUSTOM_LIMITS)) if (Number.isFinite(c[k])) out[k] = Math.round(Math.min(Math.max(c[k], lo), hi));
  }
  return out;
}

/** Starts the agent's frame stream, or changes its settings, with the code the agent already accepted. */
async function startStream(rec) {
  const s = rec.session;
  const v = rec.video;
  if (!s || !rec.knownCode) return;
  const wasOn = v.state !== 'off'; // on, or starting (a second watch while the first starts)
  const stream = (v.stream = nextStream++);
  v.state = 'starting';
  v.error = null;
  v.blocked = false;
  for (const a of v.viewers) a.needFull = true; // the agent starts a new stream with a whole picture
  const p = v.preset === 'custom' ? v.custom : VIDEO_PRESETS[v.preset];
  const settings = { maxWidth: p.maxWidth, fps: p.fps, bitrate: p.bitrate };
  if (p.auto) {
    Object.assign(settings, { auto: true, maxBitrate: p.maxBitrate });
    v.rate = p.bitrate;
    v.rateDownAt = 0;
  }
  videoState(rec);
  try {
    const r = await request(s, { t: 'stream_start', code: rec.knownCode, monitor: v.monitor, ...settings }, 15_000);
    if (v.stream !== stream) return; // stopped or changed meanwhile
    v.state = 'on';
    routeChanged(rec);
    v.monitors = Array.isArray(r.monitors)
      ? r.monitors.slice(0, 16).map((m) => ({ x: Number(m.x) || 0, y: Number(m.y) || 0, width: Number(m.width) || 0, height: Number(m.height) || 0, primary: m.primary === true }))
      : [];
    if (!wasOn) {
      log('live view started', label(s), v.preset);
      addEvent(rec, { kind: 'video', text: 'Live view started' });
    }
  } catch (e) {
    if (v.stream !== stream) return;
    v.state = 'off';
    v.stream = 0;
    if (e instanceof Denied) rec.knownCode = null;
    v.error = e instanceof Denied ? 'The PC refused the session code' : e.message;
    log('live view failed', label(s), e.message);
  }
  videoState(rec);
}

function stopStream(rec) {
  const v = rec.video;
  if (v.state === 'off') return;
  if (v.controller) endControl(rec, false); // the agent ends control with the stream itself
  // The agent closes its peer connections with the stream.
  v.routeKey = v.controlDirect = null;
  for (const a of v.viewers) a.directOpen = false;
  v.state = 'off';
  v.stream = 0;
  v.error = null;
  v.blocked = false;
  const s = rec.session;
  if (s && rec.knownCode) {
    request(s, { t: 'stream_stop', code: rec.knownCode }, 15_000).catch(() => {});
    log('live view stopped', label(s));
  }
  addEvent(rec, { kind: 'video', text: 'Live view stopped' });
  videoState(rec);
}

/**
 * A frame from an agent (H.264, see LiveStream in the agent): acknowledged (the agent sends the next one only then)
 * and passed to the viewers with the stream number and a sequence number, which each viewer acknowledges in turn
 * (`got`). Frames build on the ones before, so a viewer that joined, has MAX_VIEWER_BUFFER queued here, or has not
 * received a frame sent MAX_VIEWER_LAG_MS past its round trip (data in the network and the system's buffers) gets
 * nothing more until it has caught up and a keyframe (flag 1) comes, which the agent is asked for: a slow viewer sees
 * fewer frames, not an old picture.
 */
function onFrame(s, data) {
  const rec = s.rec;
  const v = rec?.video;
  if (!v || v.state === 'off' || !v.stream) return; // from a stream that was stopped
  send(s.ws, { t: 'frame_ack' });
  if (data.length < 8) return;
  const whole = (data[1] & 1) === 1;
  const seq = (v.seq = (v.seq + 1) >>> 0);
  const header = Buffer.alloc(8);
  header.writeUInt32BE(v.stream, 0);
  header.writeUInt32BE(seq, 4);
  const frame = Buffer.concat([header, data]);
  const now = Date.now();
  let ready = false; // a viewer waits for a keyframe and could take one now
  for (const a of v.viewers) {
    if (a.readyState !== a.OPEN || a.directOpen) continue; // a direct viewer gets them from the agent
    const oldest = a.inflight?.size ? a.inflight.values().next().value.at : null;
    if (a.needFull && !whole) {
      if (oldest === null && a.bufferedAmount < MAX_VIEWER_BUFFER) ready = true;
      continue;
    }
    const late = oldest !== null && now - oldest > (a.minDelay ?? 0) + MAX_VIEWER_LAG_MS;
    if (a.bufferedAmount >= MAX_VIEWER_BUFFER || late || (a.needFull && oldest !== null)) {
      // Behind: nothing more until it has received what is on its way (then a keyframe).
      if (!a.needFull) a.skipped = true; // for Auto: this viewer cannot keep up
      a.needFull = true;
      continue;
    }
    a.needFull = false;
    a.send(frame);
    a.inflight ??= new Map();
    a.inflight.set(seq, { at: now, bytes: frame.length });
    a.unacked = (a.unacked || 0) + frame.length;
    if (a.inflight.size > MAX_INFLIGHT) {
      a.inflight.clear(); // far behind: count it as unable to keep up
      a.unacked = 0;
      a.skipped = true;
    }
  }
  if (ready) refreshStream(rec); // not while it is still behind: the keyframe would be held back too
}

/** A viewer received frame `seq`: how long it took, against the shortest lately (its round trip), says how far behind it is. */
function got(a, msg) {
  const rec = records.get(String(msg.key || ''));
  if (!rec || a.watching !== rec.key || !a.inflight) return;
  const f = a.inflight.get(msg.seq);
  if (!f) return;
  a.inflight.delete(msg.seq);
  a.unacked = Math.max(0, (a.unacked || 0) - f.bytes);
  const now = Date.now();
  const delay = now - f.at;
  a.acked = (a.acked || 0) + f.bytes; // what got through this tick
  a.delay = a.delay == null ? delay : a.delay * 0.8 + delay * 0.2;
  // The round trip: the shortest delay over the last 30 to 60 s (two windows), so a lasting queue still shows.
  const bucket = Math.floor(now / 30_000);
  if (a.minBucket !== bucket) {
    a.prevMin = a.curMin ?? delay;
    a.curMin = delay;
    a.minBucket = bucket;
  } else {
    a.curMin = Math.min(a.curMin, delay);
  }
  a.minDelay = Math.min(a.prevMin ?? delay, a.curMin);
}

/**
 * Auto, once a second per stream: the bitrate the viewers can take. Per viewer, its lag is how much its receipts
 * trail its round trip. One that skipped a frame (too much queued), has a frame unacknowledged for 2 s, or lags by
 * more than 400 ms cuts it to 70%, or straight to 85% of what that viewer received in the last second when that is
 * lower (its line is full, so that is about what it can take); a lag over 150 ms cuts it by 10%, not below that 85%.
 * A viewer whose lag is already falling (its queue draining) holds it instead, and so does a cut to what a viewer
 * received, for as long as what it has not received yet takes at that rate (at most 10 s): receipts of frames queued
 * before the cut still arrive late, and would cut it again and again. Skipping a frame cuts at any time. When every viewer keeps up (under 60 ms) for 4 s
 * it rises by 15%. The agent takes the lower of this and its own upload estimate.
 */
function rateTick(rec) {
  const v = rec.video;
  if (v.state !== 'on' || v.preset !== 'auto' || !v.viewers.size || !rec.session || !rec.knownCode) return;
  // Only the viewers whose frames pass here: the agent measures the direct ones itself.
  const relayed = [...v.viewers].filter((a) => !a.directOpen);
  if (!relayed.length) return;
  const now = Date.now();
  let cut = Infinity;
  let hold = now < (v.holdUntil || 0);
  let drain = 0; // after a cut to what a viewer received: how long its queue needs
  let anySkipped = false;
  let maxLag = 0;
  for (const a of relayed) {
    const through = ((a.acked || 0) * 8 * 1000) / RATE_TICK_MS;
    a.acked = 0;
    const lag = a.delay != null && a.minDelay != null ? Math.max(0, a.delay - a.minDelay) : 0;
    const oldest = a.inflight?.size ? a.inflight.values().next().value.at : null;
    const stuck = oldest !== null && now - oldest > 2000;
    const skipped = a.skipped;
    a.skipped = false;
    const improving = a.lastLag != null && lag < a.lastLag * 0.9;
    a.lastLag = lag;
    maxLag = Math.max(maxLag, lag);
    anySkipped ||= skipped;
    if (skipped || ((stuck || lag > 400) && !improving)) {
      cut = Math.min(cut, v.rate * 0.7, through > 0 ? through * 0.85 : Infinity);
      if (through > 0 && through * 0.85 < v.rate * 0.7) drain = Math.max(drain, Math.min(((a.unacked || 0) * 8 * 1000) / through, 10_000));
    }
    else if (lag > 150 && !improving) cut = Math.min(cut, v.rate, Math.max(v.rate * 0.9, through * 0.85));
    else if (lag > 150 || stuck) hold = true;
  }
  let rate = v.rate;
  if (cut !== Infinity && (!hold || anySkipped)) {
    rate = cut;
    v.rateDownAt = now;
    if (drain) v.holdUntil = now + drain;
  } else if (hold || cut !== Infinity) {
    v.rateDownAt = now; // catching up: wait
  } else if (maxLag < 60 && now - v.rateDownAt > 4000) {
    rate *= 1.15;
  }
  rate = Math.round(Math.min(Math.max(rate, AUTO_MIN_BITRATE), VIDEO_PRESETS.auto.maxBitrate));
  if (Math.abs(rate - v.rate) < v.rate * 0.05) return;
  v.rate = rate;
  send(rec.session.ws, { t: 'stream_rate', id: crypto.randomUUID(), code: rec.knownCode, bitrate: rate });
  videoState(rec);
}

setInterval(() => {
  for (const rec of records.values()) rateTick(rec);
}, RATE_TICK_MS).unref();

/** Asks the agent for a keyframe next, at most every REFRESH_MS. */
function refreshStream(rec) {
  const v = rec.video;
  const now = Date.now();
  if (!rec.session || !rec.knownCode || v.state !== 'on' || now - v.refreshAt < REFRESH_MS) return;
  v.refreshAt = now;
  send(rec.session.ws, { t: 'stream_refresh', id: crypto.randomUUID(), code: rec.knownCode });
}

/** A panel asks to watch a session: with the code typed into it, or the one the agent already accepted. */
async function watch(a, msg) {
  const key = String(msg.key || '');
  const rec = records.get(key);
  const reply = (fields) => a.readyState === a.OPEN && a.send(JSON.stringify({ t: 'video', key, state: 'off', ...fields }));
  if (!rec || rec.state !== 'connected' || !rec.session) return reply({ error: 'This PC is not connected' });
  // Every viewer must decode H.264, so one browser without it cannot change the stream for the others.
  if (msg.h264 !== true) return reply({ error: 'This browser cannot decode H.264 video, which the live view needs: use a current Chrome, Edge, Firefox or Safari.' });
  if (msg.code) {
    if (tooManyFailures()) return reply({ state: 'need_code', error: 'Too many wrong session codes; wait a minute' });
    const code = normalizeCode(msg.code);
    const s = findByCode(code);
    if (!s || s.rec !== rec) {
      codeFailures.push(Date.now());
      log('wrong session code', 'live view', a.ip);
      return reply({ state: 'need_code', error: 'That is not this PC’s session code' });
    }
    try {
      await request(s, { t: 'verify', code }, 15_000); // remembers the code
      addEvent(rec, { kind: 'operator', ip: a.ip, via: 'admin panel' });
    } catch (e) {
      return reply({ state: 'need_code', error: e instanceof Denied ? 'The PC refused that code' : e.message });
    }
  }
  if (!rec.knownCode) return reply({ state: 'need_code' });
  const again = a.watching === rec.key && rec.video.viewers.has(a); // new settings from a viewer: its direct channel stays
  if (a.watching && a.watching !== rec.key) unwatch(a);
  a.watching = rec.key;
  a.needFull = true;
  a.inflight = new Map();
  a.unacked = 0;
  a.delay = a.minDelay = null;
  const v = rec.video;
  v.viewers.add(a);
  if (!again) a.directOpen = false;
  routeChanged(rec);
  const preset = msg.preset === 'custom' || Object.hasOwn(VIDEO_PRESETS, msg.preset) ? msg.preset : v.preset;
  const custom = preset === 'custom' ? cleanCustom(msg.custom, v.custom) : v.custom;
  const customChanged = preset === 'custom' && JSON.stringify(custom) !== JSON.stringify(v.custom);
  const monitor = Number.isInteger(msg.monitor) && msg.monitor >= -1 && msg.monitor < 16 ? msg.monitor : v.monitor;
  if (v.state === 'off' || preset !== v.preset || customChanged || monitor !== v.monitor) {
    v.preset = preset;
    v.custom = custom;
    v.monitor = monitor;
    await startStream(rec);
    return;
  }
  videoState(rec);
  v.refreshAt = 0;
  refreshStream(rec);
}

function unwatch(a) {
  const rec = a.watching && records.get(a.watching);
  a.watching = null;
  if (!rec) return;
  if (rec.video.controller === a) endControl(rec, true);
  if (rec.session && rec.knownCode) send(rec.session.ws, { t: 'rtc', id: crypto.randomUUID(), code: rec.knownCode, viewer: a.vid, close: true });
  a.directOpen = false;
  rec.video.viewers.delete(a);
  if (rec.video.viewers.size === 0) stopStream(rec);
  else {
    routeChanged(rec);
    adminChanged(rec);
  }
}

// ---------------------------------------------------------------- admin panel: direct live view (prototype)

const MAX_SDP = 20_000;
const MAX_CANDIDATE = 1000;

/** A candidate as the other side takes it: {candidate, mid}, or null. */
function cleanCandidate(c) {
  if (!c || typeof c.candidate !== 'string' || !c.candidate || c.candidate.length > MAX_CANDIDATE) return null;
  return { candidate: c.candidate, mid: String(c.mid ?? '').slice(0, 32) };
}

/** What ICE needs, for the panel (hello) and the agent (with an offer): this relay's STUN port, other STUN, TURN. */
function iceConfig() {
  const ice = { stunPort: STUN_PORT || null, stun: ICE_SERVERS };
  if (TURN_URLS.length && TURN_SECRET) {
    // coturn's use-auth-secret: the username is the expiry, the password its HMAC with the shared secret.
    const username = `${Math.floor(Date.now() / 1000) + TURN_TTL_S}:shellbridge`;
    ice.turn = { urls: TURN_URLS, username, credential: crypto.createHmac('sha1', TURN_SECRET).update(username).digest('base64') };
  }
  return ice;
}

/**
 * The direct live view: a panel watching a PC offers it a WebRTC connection (a data channel). The relay passes the
 * offer to the agent with the code it accepted, the panel's viewer id and what ICE needs; the agent's answer and both
 * sides' candidates go back the same way, by viewer id. The agent keeps one connection per panel. A panel says when
 * its channel opens or closes (`direct`); the agent sends frames over the open channels, and here only while a viewer
 * without one remains (stream_route). The controlling panel's mouse and keyboard go over its channel too once the
 * agent knows it (control_direct); control is still taken and released here, and Ctrl+Alt+Del always comes here.
 */
function rtcFromPanel(a, msg) {
  const rec = records.get(String(msg.key || ''));
  if (!rec || a.watching !== rec.key || !rec.session || !rec.knownCode || rec.video.state === 'off') return;
  const out = { t: 'rtc', id: crypto.randomUUID(), code: rec.knownCode, viewer: a.vid };
  if (msg.close === true) {
    out.close = true; // the panel gave up on this attempt
    setDirect(rec, a, false);
  } else if (msg.desc && msg.desc.type === 'offer' && typeof msg.desc.sdp === 'string' && msg.desc.sdp.length <= MAX_SDP) {
    setDirect(rec, a, false); // the agent replaces this panel's connection
    out.desc = { type: 'offer', sdp: msg.desc.sdp };
    out.ice = iceConfig();
  } else if (cleanCandidate(msg.candidate)) {
    out.candidate = cleanCandidate(msg.candidate);
  } else {
    return;
  }
  send(rec.session.ws, out);
}

/** From the agent: its answer, or one of its candidates, for the panel (viewer) that made the offer. */
function rtcFromAgent(s, msg) {
  const rec = s.rec;
  const a = rec && [...rec.video.viewers].find((x) => x.vid === msg.viewer);
  if (!a || a.readyState !== a.OPEN) return;
  const out = { t: 'rtc', key: rec.key };
  if (msg.desc && msg.desc.type === 'answer' && typeof msg.desc.sdp === 'string' && msg.desc.sdp.length <= MAX_SDP) out.desc = { type: 'answer', sdp: msg.desc.sdp };
  else if (cleanCandidate(msg.candidate)) out.candidate = cleanCandidate(msg.candidate);
  else return;
  a.send(JSON.stringify(out));
}

/** The panel's data channel opened (on) or closed. */
function directFromPanel(a, msg) {
  const rec = records.get(String(msg.key || ''));
  if (!rec || a.watching !== rec.key || !rec.session || !rec.knownCode) return;
  setDirect(rec, a, msg.on === true);
}

function setDirect(rec, a, on) {
  if (Boolean(a.directOpen) === on) return;
  a.directOpen = on;
  // Frames for it pass here again from a keyframe; while direct, nothing here waits for its receipts.
  a.needFull = !on;
  a.inflight = new Map();
  a.unacked = 0;
  routeChanged(rec);
  controlRoute(rec);
}

/** Tells the agent where frames go: over the open channels (by viewer), and here while a viewer without one remains. */
function routeChanged(rec) {
  const v = rec.video;
  if (v.state === 'off' || !rec.session || !rec.knownCode) return;
  const direct = [...v.viewers].filter((a) => a.directOpen).map((a) => a.vid).sort();
  const relay = [...v.viewers].some((a) => !a.directOpen);
  const key = JSON.stringify([direct, relay]);
  if (v.routeKey === key) return;
  v.routeKey = key;
  send(rec.session.ws, { t: 'stream_route', id: crypto.randomUUID(), code: rec.knownCode, direct, relay });
  log('live view route', label(rec.session), `direct=${direct.length}`, `relay=${relay}`);
}

/** The controlling panel's mouse and keyboard go over its channel while it has one open. */
function controlRoute(rec) {
  const v = rec.video;
  const want = v.controller && v.controller.directOpen ? v.controller.vid : null;
  if (v.controlDirect === want || !rec.session || !rec.knownCode) return;
  v.controlDirect = want;
  send(rec.session.ws, { t: 'control_direct', id: crypto.randomUUID(), code: rec.knownCode, viewer: want });
}

// ---------------------------------------------------------------- STUN (direct live view, prototype)

/**
 * Answers STUN binding requests (RFC 8489) with the address and port they came from (XOR-MAPPED-ADDRESS), which is
 * how the panel and the agent learn their public addresses for ICE. Nothing else: no authentication, no relaying;
 * at most STUN_PER_IP_S requests a second from one address. IPv4 only.
 */
function startStun() {
  if (!STUN_PORT) return;
  const counts = new Map();
  setInterval(() => counts.clear(), 1000).unref();
  const sock = dgram.createSocket('udp4');
  sock.on('error', (e) => log('stun:', e.message));
  sock.on('message', (req, from) => {
    if (req.length < 20 || req.readUInt16BE(0) !== 0x0001 || req.readUInt32BE(4) !== 0x2112a442 || req.readUInt16BE(2) + 20 !== req.length) return;
    const n = (counts.get(from.address) || 0) + 1;
    counts.set(from.address, n);
    if (n > STUN_PER_IP_S || counts.size > 10_000) return;
    const res = Buffer.alloc(32);
    res.writeUInt16BE(0x0101, 0); // binding success
    res.writeUInt16BE(12, 2);
    req.copy(res, 4, 4, 20); // magic cookie and transaction id
    res.writeUInt16BE(0x0020, 20); // XOR-MAPPED-ADDRESS
    res.writeUInt16BE(8, 22);
    res.writeUInt16BE(0x0001, 24); // IPv4
    res.writeUInt16BE(from.port ^ 0x2112, 26);
    const ip = from.address.split('.').map(Number);
    res.writeUInt32BE((((ip[0] << 24) | (ip[1] << 16) | (ip[2] << 8) | ip[3]) ^ 0x2112a442) >>> 0, 28);
    sock.send(res, from.port, from.address);
  });
  sock.bind(STUN_PORT);
}

// ---------------------------------------------------------------- admin panel: live control

const MAX_CONTROL_EVENTS = 200; // per message from a panel
const MAX_CONTROL_TEXT = 1000; // characters per text event (a phone's keyboard)

/** Validates a panel's batch of control events: only known kinds and fields, numbers in range. */
function cleanControl(list) {
  if (!Array.isArray(list)) return [];
  const out = [];
  for (const e of list.slice(0, MAX_CONTROL_EVENTS)) {
    if (!e || typeof e !== 'object') continue;
    const n = (v, lo, hi) => (Number.isFinite(v) ? Math.min(Math.max(v, lo), hi) : null);
    if (e.k === 'move' && n(e.x, 0, 1) !== null && n(e.y, 0, 1) !== null) out.push({ k: 'move', x: n(e.x, 0, 1), y: n(e.y, 0, 1) });
    else if ((e.k === 'down' || e.k === 'up') && [0, 1, 2].includes(e.b)) out.push({ k: e.k, b: e.b });
    else if (e.k === 'wheel' && Number.isInteger(e.d)) out.push({ k: 'wheel', d: n(e.d, -2400, 2400), h: e.h === true });
    else if (e.k === 'key' && Number.isInteger(e.s) && e.s > 0 && e.s < 0x80) out.push({ k: 'key', s: e.s, e: e.e === true, up: e.up === true });
    else if (e.k === 'text' && typeof e.v === 'string' && e.v) out.push({ k: 'text', v: e.v.slice(0, MAX_CONTROL_TEXT) }); // typed on a phone
    else if (e.k === 'sas') out.push({ k: 'sas' }); // Ctrl+Alt+Del, sent by the service of a Start with Windows PC
  }
  return out;
}

/**
 * Mouse and keyboard from a panel that watches the session: forwarded to the agent with the code it accepted,
 * like the live view. One panel controls at a time: taking control takes it from another. A phone's panel asks
 * for `textFocus`: the agent then reports whether a text field has focus (text_focus), to open its keyboard.
 */
function control(a, msg) {
  const rec = records.get(String(msg.key || ''));
  if (!rec || a.watching !== rec.key || !rec.session || !rec.knownCode || rec.video.state === 'off') return; // on, or restarting with new settings
  const v = rec.video;
  // The panel's control session and batch number: the agent runs batches in order (they may also come direct).
  const order = Number.isInteger(msg.epoch) && Number.isInteger(msg.seq) && msg.seq >= 0 ? { epoch: msg.epoch, seq: msg.seq } : {};
  if (msg.end === true) {
    if (v.controller === a) endControl(rec, true, order);
    return;
  }
  const events = cleanControl(msg.events);
  if (!events.length) return;
  if (v.controller !== a) {
    const taken = Boolean(v.controller);
    v.controller = a;
    log(taken ? 'control taken over' : 'control started', label(rec.session), a.ip);
    addEvent(rec, { kind: 'control', text: `Took control of the mouse and keyboard (admin panel, ${a.ip})` });
    videoState(rec);
  }
  controlRoute(rec); // after this batch: the rest over its channel, if it has one
  if (events.some((e) => e.k === 'sas')) {
    log('ctrl+alt+del', label(rec.session), a.ip);
    addEvent(rec, { kind: 'control', text: 'Sent Ctrl+Alt+Del' });
  }
  send(rec.session.ws, { t: 'control', id: crypto.randomUUID(), code: rec.knownCode, events, textFocus: msg.textFocus === true, ...order });
}

/** Control ends: the agent is told (when it still streams) and every panel watching learns it. */
function endControl(rec, tellAgent, order = {}) {
  const v = rec.video;
  if (!v.controller) return;
  v.controller = null;
  if (tellAgent && rec.session && rec.knownCode) send(rec.session.ws, { t: 'control', id: crypto.randomUUID(), code: rec.knownCode, end: true, ...order });
  controlRoute(rec);
  if (rec.session) log('control ended', label(rec.session));
  addEvent(rec, { kind: 'control', text: 'Released control of the mouse and keyboard' });
  videoState(rec);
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
    if (isBinary) {
      // Live view frames, only from a session that said hello.
      const s = sid && sessions.get(sid);
      if (s && s.ws === ws) onFrame(s, data);
      return;
    }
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
      const pc = typeof msg.pc === 'string' && /^[0-9a-f]{32}$/.test(msg.pc) ? msg.pc : null;
      if (!SID_RE.test(wanted) || typeof msg.secret !== 'string' || msg.secret.length < 16 || msg.secret.length > 256 || !hash || !pc) {
        send(ws, { t: 'error', code: 'bad_hello', message: 'invalid session id, code hash, secret or PC id' });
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
          service: msg.service === true, // Start with Windows: the service's helper (secure screens, Ctrl+Alt+Del)
          ps: field(msg.ps),
          agent: field(msg.agent),
        },
        connectedAt: existing ? existing.connectedAt : now,
        lastSeen: now,
        busyShells: new Set(),
        uiBusy: false,
        pending: new Map(),
        rec: null,
      };
      // The admin panel's record: this PC's, the same one when this agent session reconnects.
      let rec = ADMIN_TOKEN ? recordFor(existing, sid, msg.secret, pc) : null;
      const resumed = Boolean(rec) && rec.sid === sid;
      const knownPc = Boolean(rec) && !resumed && !existing;
      if (ADMIN_TOKEN) {
        if (!rec) {
          rec = newRecord(pc, sid, msg.secret, s.info, ip, now);
          records.set(rec.key, rec);
          pruneRecords();
        } else if (knownPc) {
          nextSession(rec, sid, msg.secret, hash, now);
        }
        s.connectedAt = rec.connectedAt;
        Object.assign(rec, { info: s.info, ip, session: s, state: 'connected', endedAt: null, lastSeen: now });
        s.rec = rec;
      }
      sessions.set(sid, s);
      send(ws, { t: 'welcome', sid });
      log(`agent ${existing || resumed ? 'reconnected' : 'connected'}`, label(s), s.info.user, `admin=${s.info.elevated}`, `agent=${s.info.agent}`, ip);
      if (rec) {
        addEvent(rec, { kind: 'agent', text: existing || resumed ? 'Reconnected' : knownPc ? `New session, connected from ${ip}` : `Connected from ${ip}` });
        adminChanged(rec);
        // A new connection has no peer connections yet.
        rec.video.routeKey = rec.video.controlDirect = null;
        for (const a of rec.video.viewers) a.directOpen = false;
        // Someone was watching when it dropped: carry on.
        if (rec.video.viewers.size && rec.knownCode) startStream(rec);
      }
      return;
    }

    const s = sid && sessions.get(sid);
    if (!s || s.ws !== ws) return;
    s.lastSeen = new Date().toISOString();
    if (msg.t === 'stream_status') {
      // The live view cannot capture the screen (locked, a UAC prompt), or can again.
      const v = s.rec?.video;
      if (v && v.state !== 'off') {
        v.blocked = msg.state === 'blocked';
        v.error = v.blocked ? String(msg.error || 'The screen cannot be captured').replace(/[\u0000-\u001f\u007f-\u009f]/g, ' ').slice(0, 300) : null;
        videoState(s.rec);
      }
      return;
    }
    if (msg.t === 'rtc') {
      rtcFromAgent(s, msg);
      return;
    }
    if (msg.t === 'text_focus') {
      // Whether a text field has focus on the PC, for the phone that controls it.
      const v = s.rec?.video;
      const a = v?.controller;
      if (a && a.readyState === a.OPEN) a.send(JSON.stringify({ t: 'text_focus', key: s.rec.key, editable: msg.editable === true }));
      return;
    }
    const replies = ['result', 'reset_done', 'end_ack', 'shot', 'input_done', 'verified', 'denied', 'failed', 'shell_list', 'shell_closed', 'stream_started', 'stream_stopped'];
    if (replies.includes(msg.t) && s.pending.has(msg.id)) {
      const p = s.pending.get(msg.id);
      s.pending.delete(msg.id);
      clearTimeout(p.timer);
      p.resolve(msg);
    }
  });

  ws.on('close', (closeCode) => {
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
      // The agent closes normally when its session ends (it may drop the socket without a close frame after
      // the helper's end); anything else may come back.
      if (s.rec) recordGone(s.rec, closeCode === 1000 || s.ending ? 'ended' : 'disconnected');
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
  for (const a of adminWss.clients) {
    if (!a.isAlive || a.signInExpires <= Date.now()) {
      a.terminate();
      continue;
    }
    a.isAlive = false;
    a.ping();
  }
  pruneRecords();
}, PING_MS).unref();

/** Forgets the code of a session gone for FORGET_CODE_MS; drops records ended KEEP_ENDED_MS ago, and the oldest beyond MAX_RECORDS. */
function pruneRecords() {
  const now = Date.now();
  for (const rec of records.values()) {
    if (rec.state === 'connected') continue;
    const gone = now - Date.parse(rec.endedAt);
    if (gone > KEEP_ENDED_MS) removeRecord(rec);
    else if (gone > FORGET_CODE_MS && (rec.knownCode || rec.video.viewers.size)) {
      rec.knownCode = null;
      for (const a of rec.video.viewers) a.watching = null;
      rec.video.viewers.clear();
      adminChanged(rec);
    }
  }
  const ended = [...records.values()].filter((r) => r.state !== 'connected').sort((a, b) => Date.parse(a.endedAt) - Date.parse(b.endedAt));
  while (records.size > MAX_RECORDS && ended.length) removeRecord(ended.shift());
}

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

/**
 * A Windows exe's version from its version resource: ProductVersion without the "+commit" suffix. The last
 * match, because resources follow code and data, where the name may also occur as a string.
 */
function peVersion(buf) {
  const read = (key) => {
    const k = Buffer.from(key + '\0', 'utf16le');
    const i = buf.lastIndexOf(k);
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

/**
 * The update signature next to a download (<file>.sig: base64 ECDSA P-256 SHA-256 signature of the file,
 * written by agent/sign.ps1), or null. Agents built with an update key install a new version only with it.
 */
function readSignature(file) {
  try {
    const sig = fs.readFileSync(`${file}.sig`, 'utf8').trim();
    return /^[A-Za-z0-9+/]{40,200}={0,2}$/.test(sig) ? sig : null;
  } catch {
    return null;
  }
}

function mtimeOf(file) {
  try {
    return fs.statSync(file).mtimeMs;
  } catch {
    return 0;
  }
}

/** Name, size, version, SHA-256 and update signature of a download, recomputed only when the file or its signature changes. */
function downloadInfo(d) {
  let st;
  try {
    st = fs.statSync(d.path);
  } catch {
    return null;
  }
  if (!st.isFile()) return null;
  const sigMtime = mtimeOf(`${d.path}.sig`);
  const cached = fileInfoCache.get(d.path);
  if (cached && cached.mtimeMs === st.mtimeMs && cached.sigMtime === sigMtime) return cached.info;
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
    signature: readSignature(d.path),
  };
  if (version && version !== VERSION) log(`warning: ${info.file} is version ${version}, the relay ${VERSION}; it will be refused until it is rebuilt`);
  fileInfoCache.set(d.path, { mtimeMs: st.mtimeMs, sigMtime, info });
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
          if (sessions.get(s.sid) === s) s.busyShells.delete(shellKey);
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
    if (sessions.get(s.sid) === s) s.busyShells.delete(shellKey);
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
    if (sessions.get(s.sid) === s) s.uiBusy = false;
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

// ---------------------------------------------------------------- admin panel: HTTP and WebSocket

const ADMIN_HTML = ADMIN_TOKEN ? fs.readFileSync(new URL('./admin.html', import.meta.url), 'utf8') : '';
const ADMIN_COOKIE = 'shellbridge_admin';

/**
 * A sign-in cookie: its expiry and a random part, signed (HMAC-SHA256 with a key derived from ADMIN_TOKEN). The relay
 * keeps nothing, so a sign-in lasts through a restart; changing ADMIN_TOKEN ends them all.
 */
function adminCookie(expires) {
  const body = `${expires.toString(36)}.${crypto.randomBytes(16).toString('base64url')}`;
  return `${body}.${crypto.createHmac('sha256', COOKIE_KEY).update(body).digest('base64url')}`;
}

/** The request's sign-in, when its cookie's signature holds and it has not expired: {id (to find its panels), expires}. */
function adminSignIn(req) {
  const m = new RegExp(`(?:^|;\\s*)${ADMIN_COOKIE}=([0-9a-z]{1,12})\\.([A-Za-z0-9_-]{22})\\.([A-Za-z0-9_-]{43})(?:;|$)`).exec(req.headers.cookie || '');
  if (!m || !COOKIE_KEY) return null;
  // Compared as text: base64url's last character has bits that decoding ignores, so only the exact cookie counts.
  const mac = Buffer.from(crypto.createHmac('sha256', COOKIE_KEY).update(`${m[1]}.${m[2]}`).digest('base64url'));
  const given = Buffer.from(m[3]);
  if (given.length !== mac.length || !crypto.timingSafeEqual(given, mac)) return null;
  const expires = parseInt(m[1], 36);
  if (!(expires > Date.now() && expires <= Date.now() + ADMIN_SESSION_MS)) return null;
  return { id: sha256(m[2]), expires };
}

/** The request came from a page of this site: its Origin, when sent, names the host it was sent to. */
function sameOrigin(req) {
  const origin = req.headers.origin;
  if (!origin) return true;
  try {
    return new URL(origin).host === req.headers.host;
  } catch {
    return false;
  }
}

function tooManyLogins() {
  const cutoff = Date.now() - 60_000;
  while (loginFailures.length && loginFailures[0] < cutoff) loginFailures.shift();
  return loginFailures.length >= MAX_LOGIN_FAILURES;
}

async function handleAdmin(req, res, url) {
  if (!ADMIN_TOKEN) return json(res, 404, { error: 'not found' });
  const path_ = url.pathname.replace(/\/+$/, '') || '/';
  const read = req.method === 'GET' || req.method === 'HEAD';

  if (path_ === '/admin' && read) {
    // One page; its script runs only with this response's nonce.
    const nonce = crypto.randomBytes(16).toString('base64');
    res.writeHead(200, {
      'Content-Type': 'text/html; charset=utf-8',
      'Cache-Control': 'no-store',
      'Content-Security-Policy': `default-src 'none'; script-src 'nonce-${nonce}'; style-src 'unsafe-inline'; img-src 'self' blob: data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`,
      'X-Content-Type-Options': 'nosniff',
      'Referrer-Policy': 'no-referrer',
    });
    return res.end(req.method === 'HEAD' ? undefined : ADMIN_HTML.replace('<script>', `<script nonce="${nonce}">`));
  }

  if (path_ === '/admin/login' && req.method === 'POST') {
    if (!sameOrigin(req)) return json(res, 403, { error: 'cross-site request' });
    if (tooManyLogins()) return json(res, 429, { error: 'Too many wrong passwords; wait a minute' });
    let password = '';
    try {
      password = String(JSON.parse(await readBody(req, 4096)).password || '');
    } catch {
      return json(res, 400, { error: 'the body must be JSON with a password' });
    }
    if (!password || !sameSecret(password, ADMIN_TOKEN)) {
      loginFailures.push(Date.now());
      log('wrong admin password', clientIp(req));
      return json(res, 403, { error: 'Wrong password' });
    }
    const token = adminCookie(Date.now() + ADMIN_SESSION_MS);
    log('admin signed in', clientIp(req));
    res.writeHead(204, {
      'Set-Cookie': `${ADMIN_COOKIE}=${token}; Path=/admin; Max-Age=${ADMIN_SESSION_MS / 1000}; HttpOnly; Secure; SameSite=Strict`,
      'Cache-Control': 'no-store',
    });
    return res.end();
  }

  if (path_ === '/admin/logout' && req.method === 'POST') {
    if (!sameOrigin(req)) return json(res, 403, { error: 'cross-site request' });
    // The cookie goes from this browser and its panels close; nothing is kept that would end a copy of it sooner.
    const signIn = adminSignIn(req);
    if (signIn) for (const a of adminWss.clients) if (a.signInId === signIn.id) a.close(4401, 'signed out');
    res.writeHead(204, { 'Set-Cookie': `${ADMIN_COOKIE}=; Path=/admin; Max-Age=0; HttpOnly; Secure; SameSite=Strict`, 'Cache-Control': 'no-store' });
    return res.end();
  }

  if (!adminSignIn(req)) return json(res, 401, { error: 'sign in first' });

  if (path_ === '/admin/me' && read) return json(res, 200, { version: VERSION });

  const img = /^\/admin\/image\/(\d{1,12})$/.exec(path_);
  if (img && read) {
    const png = findImage(Number(img[1]));
    if (!png) return json(res, 404, { error: 'that screenshot is no longer kept' });
    res.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': png.length, 'Cache-Control': 'private, max-age=86400', 'X-Content-Type-Options': 'nosniff' });
    return res.end(req.method === 'HEAD' ? undefined : png);
  }
  return json(res, 404, { error: 'not found' });
}

const adminWss = new WebSocketServer({ noServer: true, maxPayload: 64 * 1024 });

adminWss.on('connection', (a, req) => {
  a.ip = clientIp(req);
  const signIn = adminSignIn(req);
  a.signInId = signIn.id;
  a.signInExpires = signIn.expires;
  a.subscribed = null;
  a.watching = null;
  a.vid = crypto.randomBytes(6).toString('base64url'); // its name to the agent, for the direct live view
  a.isAlive = true;
  a.on('pong', () => (a.isAlive = true));
  a.send(JSON.stringify({ t: 'hello', version: VERSION, presets: VIDEO_PRESETS, customLimits: CUSTOM_LIMITS, ice: iceConfig(), sessions: [...records.values()].map(summary) }));
  a.on('message', (data, isBinary) => {
    if (isBinary) return;
    let msg;
    try {
      msg = JSON.parse(data.toString('utf8'));
    } catch {
      return;
    }
    if (msg.t === 'subscribe') {
      const rec = records.get(String(msg.key || ''));
      a.subscribed = rec ? rec.key : null;
      if (rec) a.send(JSON.stringify({ t: 'events', key: rec.key, events: rec.events.map(publicEvent) }));
    } else if (msg.t === 'watch') {
      watch(a, msg).catch((e) => log('live view error', e.message));
    } else if (msg.t === 'unwatch') {
      unwatch(a);
    } else if (msg.t === 'control') {
      control(a, msg);
    } else if (msg.t === 'rename') {
      renamePc(msg.key, msg.name);
    } else if (msg.t === 'got') {
      got(a, msg);
    } else if (msg.t === 'rtc') {
      rtcFromPanel(a, msg);
    } else if (msg.t === 'direct') {
      directFromPanel(a, msg);
    } else if (msg.t === 'refresh') {
      // The panel lost track of the picture (a decoding error): a whole one, please.
      const rec = records.get(String(msg.key || ''));
      if (rec && a.watching === rec.key) {
        a.needFull = true;
        refreshStream(rec);
      }
    }
  });
  a.on('close', () => unwatch(a));
  a.on('error', () => {});
});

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
    if (url.pathname === '/admin' || url.pathname.startsWith('/admin/')) return await handleAdmin(req, res, url);
    return json(res, 404, { error: 'not found' });
  } catch (e) {
    log('error', req.method, url.pathname, e.message);
    if (!res.headersSent) json(res, 500, { error: 'internal error' });
  }
});

server.on('upgrade', (req, socket, head) => {
  const url = new URL(req.url, 'http://relay');
  if (url.pathname === '/admin/ws') {
    // The admin panel: its sign-in cookie, from a page of this site.
    if (!ADMIN_TOKEN || !adminSignIn(req) || !req.headers.origin || !sameOrigin(req)) {
      socket.write('HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n');
      socket.destroy();
      return;
    }
    adminWss.handleUpgrade(req, socket, head, (a) => adminWss.emit('connection', a, req));
    return;
  }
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

startStun();
server.listen(PORT, () => {
  log(`shellbridge relay ${VERSION} listening on :${PORT}, downloads: ${[...DOWNLOAD_BY_URL.keys()].join(', ') || 'none'}, admin panel: ${ADMIN_TOKEN ? 'on' : 'off'}, stun: ${STUN_PORT || 'off'}, turn: ${TURN_URLS.length && TURN_SECRET ? TURN_URLS.join(' ') : 'off'}`);
  downloads(); // logs a warning now if a download does not match this version
});

for (const sig of ['SIGTERM', 'SIGINT']) {
  process.on(sig, () => {
    for (const ws of wss.clients) ws.close(1001, 'relay restarting');
    for (const a of adminWss.clients) a.close(1001, 'relay restarting');
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 3000).unref();
  });
}
