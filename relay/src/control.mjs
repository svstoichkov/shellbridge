// Live control from the admin panel: the mouse and keyboard events of the panel that watches a session, checked and
// forwarded to its agent with the code it accepted, the agent's word on whether a text field has focus, for a phone's
// keyboard, and clipboard text both ways. Who has control, and when it ends, is part of the live view (live-view.mjs).
import crypto from 'node:crypto';
import { MAX_CLIPBOARD_TEXT } from './config.mjs';
import { log, send } from './util.mjs';
import { label } from './sessions.mjs';
import { findRecord, addEvent } from './records.mjs';
import { videoState, endControl } from './live-view.mjs';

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
    else if (e.k === 'clip' && typeof e.v === 'string' && e.v && e.v.length <= MAX_CLIPBOARD_TEXT) out.push({ k: 'clip', v: e.v, seq: n(e.seq, 0, 0xffffffff) ?? undefined }); // a paste
  }
  return out;
}

/**
 * Mouse and keyboard from a panel that watches the session: forwarded to the agent with the code it accepted,
 * like the live view. One panel controls at a time: taking control takes it from another. A phone's panel asks
 * for `textFocus`: the agent then reports whether a text field has focus (text_focus), to open its keyboard.
 */
export function control(a, msg) {
  const rec = findRecord(msg.key);
  if (!rec || a.watching !== rec.key || !rec.session || !rec.knownCode || rec.video.state === 'off') return; // on, or restarting with new settings
  const v = rec.video;
  if (msg.end === true) {
    if (v.controller === a) endControl(rec, true);
    return;
  }
  // `take`: the panel took control (with no events yet), so the relay and the PC know at once: before its first mouse or
  // key event the controller already gets the PC's clipboard and may send or download files.
  const events = cleanControl(msg.events);
  if (!events.length && msg.take !== true) return;
  if (v.controller !== a) {
    const taken = Boolean(v.controller);
    v.controller = a;
    log(taken ? 'control taken over' : 'control started', label(rec.session), a.ip);
    addEvent(rec, { kind: 'control', text: `Took control of the mouse and keyboard (admin panel, ${a.ip})` });
    videoState(rec);
  }
  if (events.some((e) => e.k === 'sas')) {
    log('ctrl+alt+del', label(rec.session), a.ip);
    addEvent(rec, { kind: 'control', text: 'Sent Ctrl+Alt+Del' });
  }
  // A paste: the panel's clipboard text, which the agent puts on the PC's clipboard before the keys after it. Its size
  // is logged, never the text.
  for (const e of events) if (e.k === 'clip') log('clipboard to the PC', label(rec.session), `${e.v.length} chars`, a.ip);
  send(rec.session.ws, { t: 'control', id: crypto.randomUUID(), code: rec.knownCode, events, textFocus: msg.textFocus === true });
}

/**
 * The agent's `clipboard`: something was copied on the PC while a panel controls it (its clipboard's sequence number,
 * its text if it is text, the names and sizes of files copied in Explorer, which the panel may download, files.mjs),
 * for that panel only. A text's size is logged, never the text.
 */
export function clipboardFromPc(rec, msg) {
  const a = rec?.video?.controller;
  if (!a || a.readyState !== a.OPEN || !rec.session || !Number.isInteger(msg.seq) || msg.seq < 0 || msg.seq > 0xffffffff) return;
  const text = typeof msg.text === 'string' && msg.text && msg.text.length <= MAX_CLIPBOARD_TEXT ? msg.text : undefined;
  if (text) log('clipboard from the PC', label(rec.session), `${text.length} chars`);
  const files = Array.isArray(msg.files)
    ? msg.files.slice(0, 200).filter((f) => f && typeof f.name === 'string' && Number.isSafeInteger(f.size) && f.size >= 0).map((f) => ({ name: f.name.slice(0, 260), size: f.size }))
    : undefined;
  const folders = Number.isSafeInteger(msg.folders) && msg.folders > 0 ? msg.folders : undefined;
  a.send(JSON.stringify({ t: 'clipboard', key: rec.key, seq: msg.seq, text, files, folders }));
}

/** The agent's `text_focus`: whether a text field has focus on the PC, for the phone that controls it. */
export function textFocus(rec, msg) {
  const v = rec?.video;
  const a = v?.controller;
  if (a && a.readyState === a.OPEN) a.send(JSON.stringify({ t: 'text_focus', key: rec.key, editable: msg.editable === true }));
}
