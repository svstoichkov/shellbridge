// The admin panel's records: one per PC, with its sessions' activity (commands, output, screenshots, input) kept in
// memory only, and the names given to PCs (with NAMES_FILE, the only thing the panel keeps on disk). The panels
// hear of every change: a record's summary (`session`), its entries (`event`, `events`) and its removal (`gone`).
// Which record a session belongs to is decided in session-records.mjs; the live view is in live-view.mjs.
import fs from 'node:fs';
import crypto from 'node:crypto';
import {
  ADMIN_TOKEN,
  NAMES_FILE,
  KEEP_ENDED_MS,
  FORGET_CODE_MS,
  MAX_RECORDS,
  MAX_NAME,
  MAX_EVENTS,
  MAX_EVENT_TEXT,
  MAX_SESSION_TEXT,
  MAX_IMAGES,
  MAX_IMAGE_BYTES,
  VIDEO_PRESETS,
  adminKey,
} from './config.mjs';
import { log, sameSecret, sha256 } from './util.mjs';
import { panels, toPanels } from './panels.mjs';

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
let nextEventId = 1;

const PC_KEY_KEY = adminKey('pc key');

/** The record a panel names by its key, or undefined. */
export function findRecord(key) {
  return records.get(String(key || ''));
}

export function allRecords() {
  return records.values();
}

/** Every record's summary, for a panel that just connected. */
export function summaries() {
  return [...records.values()].map(summary);
}

/**
 * The panel's name for a PC that stays the same through relay restarts (records get new keys), so it can find the
 * PC again and keep its session code in the browser; derived from the PC id, which it does not reveal.
 */
function pcKey(pc) {
  return pc && PC_KEY_KEY ? crypto.createHmac('sha256', PC_KEY_KEY).update(pc).digest('base64url').slice(0, 22) : null;
}

export function newRecord(pc, sid, secretValue, info, ip, connectedAt) {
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
    video: { state: 'off', viewers: new Set(), stream: 0, preset: 'auto', monitor: 0, monitors: [], error: null, controller: null, refreshAt: 0, custom: { ...VIDEO_PRESETS.medium }, seq: 0, rate: 0, rateDownAt: 0 },
  };
}

/** Lists a new record, making room for it. */
export function addRecord(rec) {
  records.set(rec.key, rec);
  pruneRecords();
}

/**
 * The record an agent's hello continues: its live session's, a disconnected one of the same agent
 * session (same id and secret), or else the latest record of the same PC without a live session.
 */
export function recordFor(existing, sid, secretValue, pc) {
  if (existing) return existing.rec;
  let latest = null;
  for (const rec of records.values()) {
    if (rec.sid === sid && rec.state === 'disconnected' && sameSecret(rec.secretHash, sha256(secretValue))) return rec;
    if (rec.pc === pc && !rec.session && (!latest || Date.parse(rec.endedAt) > Date.parse(latest.endedAt))) latest = rec;
  }
  return latest;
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
export function renamePc(key, value) {
  const rec = records.get(String(key || ''));
  if (!rec) return;
  const name = cleanName(value);
  if (name && name !== rec.info.host) pcNames.set(rec.pc, name);
  else pcNames.delete(rec.pc);
  saveNames();
  log('PC renamed', rec.info.host || '?');
  for (const r of records.values()) if (r.pc === rec.pc) adminChanged(r);
}

export function rememberCode(rec, code) {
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
export function clip(text) {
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
export function addEvent(rec, ev) {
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
export function updateEvent(rec, ev) {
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

export function findImage(id) {
  for (const rec of records.values()) {
    const e = rec.events.find((x) => x.id === id);
    if (e) return e.png || null;
  }
  return null;
}

/** A session's record changed (state, busy shells, live view...): every panel gets the new summary. */
export function adminChanged(rec) {
  if (!ADMIN_TOKEN || !rec || !records.has(rec.key)) return;
  toPanels({ t: 'session', session: summary(rec) });
}

function emitEvent(rec, ev) {
  toPanels({ t: 'event', key: rec.key, event: publicEvent(ev) }, (a) => a.subscribed === rec.key);
}

/** A panel shows a record's activity: it gets the entries so far, then each new one as it comes. */
export function subscribe(a, key) {
  const rec = records.get(String(key || ''));
  a.subscribed = rec ? rec.key : null;
  if (rec) a.send(JSON.stringify({ t: 'events', key: rec.key, events: rec.events.map(publicEvent) }));
}

/** The panels watching a record's live view stop watching it. */
export function dropViewers(rec) {
  for (const a of rec.video.viewers) a.watching = null;
  rec.video.viewers.clear();
}

/** Drops a record from the panel; `to` is the record that took over its activity, which panels showing it switch to. */
function removeRecord(rec, to = null) {
  dropViewers(rec);
  records.delete(rec.key);
  const msg = JSON.stringify({ t: 'gone', key: rec.key, to });
  for (const a of panels()) {
    if (a.subscribed === rec.key) a.subscribed = to;
    if (a.readyState === a.OPEN) a.send(msg);
  }
}

/** A PC's second session at once had a record of its own: once its session is gone, its activity joins the PC's other record. */
export function foldRecord(from, into) {
  into.events = [...from.events, ...into.events].sort((a, b) => a.id - b.id);
  if (into.events.length > MAX_EVENTS) into.events.splice(0, into.events.length - MAX_EVENTS);
  trimText(into);
  removeRecord(from, into.key);
  toPanels({ t: 'events', key: into.key, events: into.events.map(publicEvent) }, (a) => a.subscribed === into.key);
}

/** Forgets the code of a session gone for FORGET_CODE_MS; drops records ended KEEP_ENDED_MS ago, and the oldest beyond MAX_RECORDS. */
export function pruneRecords() {
  const now = Date.now();
  for (const rec of records.values()) {
    if (rec.state === 'connected') continue;
    const gone = now - Date.parse(rec.endedAt);
    if (gone > KEEP_ENDED_MS) removeRecord(rec);
    else if (gone > FORGET_CODE_MS && (rec.knownCode || rec.video.viewers.size)) {
      rec.knownCode = null;
      dropViewers(rec);
      adminChanged(rec);
    }
  }
  const ended = [...records.values()].filter((r) => r.state !== 'connected').sort((a, b) => Date.parse(a.endedAt) - Date.parse(b.endedAt));
  while (records.size > MAX_RECORDS && ended.length) removeRecord(ended.shift());
}
