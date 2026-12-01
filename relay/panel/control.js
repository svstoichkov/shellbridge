import { $ } from './dom.js';
import { state } from './state.js';
import { send } from './connection.js';

// Live control: the mouse and keyboard on the live view go to the watched PC, in batches every 16 ms.

// event.code -> [set 1 scan code, extended]. Scan codes, not characters, so the PC's own keyboard layout applies.
const SCAN = {
  Escape: [0x01], Digit1: [0x02], Digit2: [0x03], Digit3: [0x04], Digit4: [0x05], Digit5: [0x06], Digit6: [0x07], Digit7: [0x08],
  Digit8: [0x09], Digit9: [0x0a], Digit0: [0x0b], Minus: [0x0c], Equal: [0x0d], Backspace: [0x0e], Tab: [0x0f],
  KeyQ: [0x10], KeyW: [0x11], KeyE: [0x12], KeyR: [0x13], KeyT: [0x14], KeyY: [0x15], KeyU: [0x16], KeyI: [0x17], KeyO: [0x18],
  KeyP: [0x19], BracketLeft: [0x1a], BracketRight: [0x1b], Enter: [0x1c], ControlLeft: [0x1d], KeyA: [0x1e], KeyS: [0x1f],
  KeyD: [0x20], KeyF: [0x21], KeyG: [0x22], KeyH: [0x23], KeyJ: [0x24], KeyK: [0x25], KeyL: [0x26], Semicolon: [0x27],
  Quote: [0x28], Backquote: [0x29], ShiftLeft: [0x2a], Backslash: [0x2b], KeyZ: [0x2c], KeyX: [0x2d], KeyC: [0x2e],
  KeyV: [0x2f], KeyB: [0x30], KeyN: [0x31], KeyM: [0x32], Comma: [0x33], Period: [0x34], Slash: [0x35], ShiftRight: [0x36],
  NumpadMultiply: [0x37], AltLeft: [0x38], Space: [0x39], CapsLock: [0x3a], F1: [0x3b], F2: [0x3c], F3: [0x3d], F4: [0x3e],
  F5: [0x3f], F6: [0x40], F7: [0x41], F8: [0x42], F9: [0x43], F10: [0x44], NumLock: [0x45, 1], ScrollLock: [0x46],
  Numpad7: [0x47], Numpad8: [0x48], Numpad9: [0x49], NumpadSubtract: [0x4a], Numpad4: [0x4b], Numpad5: [0x4c],
  Numpad6: [0x4d], NumpadAdd: [0x4e], Numpad1: [0x4f], Numpad2: [0x50], Numpad3: [0x51], Numpad0: [0x52],
  NumpadDecimal: [0x53], IntlBackslash: [0x56], F11: [0x57], F12: [0x58],
  NumpadEnter: [0x1c, 1], ControlRight: [0x1d, 1], NumpadDivide: [0x35, 1], PrintScreen: [0x37, 1], AltRight: [0x38, 1],
  Home: [0x47, 1], ArrowUp: [0x48, 1], PageUp: [0x49, 1], ArrowLeft: [0x4b, 1], ArrowRight: [0x4d, 1], End: [0x4f, 1],
  ArrowDown: [0x50, 1], PageDown: [0x51, 1], Insert: [0x52, 1], Delete: [0x53, 1], MetaLeft: [0x5b, 1], MetaRight: [0x5c, 1],
  ContextMenu: [0x5d, 1],
};

export const control = { on: false, queue: [], move: null, keys: new Map(), buttons: new Set() };

// A touch screen's panel asks the PC with every batch to say whether a text field has focus (see phone-keyboard.js).
export const touch = matchMedia('(pointer: coarse)').matches;

const canvas = $('canvas');

// Set by main.js, since the modules they reach build on this one: what happens as control ends (the phone's keyboard
// lets go), and once it has changed (the live view's bar).
const hooks = { onEnd: () => {}, onChange: () => {} };

export function initControl(fns) {
  Object.assign(hooks, fns);
}

/** Turns control on or off; off releases every key and button still held, and tells the relay (unless it ended there). */
export function setControl(on, tell = true) {
  if (on === control.on) return;
  if (!on) {
    releaseHeld();
    flushControl();
    if (tell && state.watching) send({ t: 'control', key: state.watching, end: true });
    hooks.onEnd();
  }
  control.on = on;
  control.queue = [];
  control.move = null;
  if (on && state.watching) send({ t: 'control', key: state.watching, take: true, events: [], textFocus: touch });
  $('stage').classList.toggle('controlling', on);
  $('control').textContent = on ? 'Release control' : 'Take control';
  $('control').classList.toggle('primary', on);
  if (on) $('stage').focus();
  lockKeys();
  hooks.onChange();
}

function point(ev) {
  const r = canvas.getBoundingClientRect();
  return { x: Math.min(Math.max((ev.clientX - r.left) / r.width, 0), 1), y: Math.min(Math.max((ev.clientY - r.top) / r.height, 0), 1) };
}

/** Queues an event after the last pointer position, so clicks land where the pointer is. */
export function push(e) {
  if (control.move) {
    control.queue.push(control.move);
    control.move = null;
  }
  control.queue.push(e);
}

function releaseHeld() {
  for (const [, k] of control.keys) push({ k: 'key', s: k[0], e: k[1] === 1, up: true });
  for (const b of control.buttons) push({ k: 'up', b });
  control.keys.clear();
  control.buttons.clear();
}

/** Sends what is queued, at most every 16 ms; moves in between are merged into the last one. */
function flushControl() {
  if (control.move) {
    control.queue.push(control.move);
    control.move = null;
  }
  if (!control.queue.length || !state.watching) return;
  send({ t: 'control', key: state.watching, events: control.queue.splice(0, 200), textFocus: touch });
}
setInterval(() => control.on && flushControl(), 16);

canvas.addEventListener('pointermove', (ev) => {
  if (control.on) control.move = { k: 'move', ...point(ev) };
});
canvas.addEventListener('pointerdown', (ev) => {
  if (!control.on || ev.button > 2) return;
  ev.preventDefault();
  if (document.activeElement !== $('kbd')) $('stage').focus(); // a phone's keyboard stays open
  try {
    canvas.setPointerCapture(ev.pointerId); // a drag that leaves the view still ends on the PC
  } catch {
    // a pointer the browser no longer tracks
  }
  control.move = { k: 'move', ...point(ev) };
  control.buttons.add(ev.button);
  push({ k: 'down', b: ev.button });
});
canvas.addEventListener('pointerup', (ev) => {
  if (!control.on || ev.button > 2) return;
  ev.preventDefault();
  control.move = { k: 'move', ...point(ev) };
  control.buttons.delete(ev.button);
  push({ k: 'up', b: ev.button });
});
canvas.addEventListener('contextmenu', (ev) => control.on && ev.preventDefault());
canvas.addEventListener('wheel', (ev) => {
  if (!control.on) return;
  ev.preventDefault();
  const unit = ev.deltaMode === 1 ? 40 : ev.deltaMode === 2 ? 800 : 1.2; // lines, pages, pixels -> 120 per notch
  if (ev.deltaY) push({ k: 'wheel', d: Math.round(-ev.deltaY * unit), h: false });
  if (ev.deltaX) push({ k: 'wheel', d: Math.round(ev.deltaX * unit), h: true });
}, { passive: false });

// Ctrl+V and Shift+Insert paste. Their key is held back and the browser left to fire its paste event, which brings this
// computer's clipboard (clipboard.js): its text goes onto the PC's clipboard first, then the key pastes it there.
let heldPaste = null;
const isPaste = (ev) => !ev.altKey && !ev.metaKey && ((ev.ctrlKey && ev.code === 'KeyV') || (ev.shiftKey && ev.code === 'Insert'));

function sendHeldPaste() {
  if (heldPaste) push(heldPaste);
  heldPaste = null;
}

/**
 * The browser's paste, while controlling: its text (if any) onto the PC's clipboard, unless the PC copied again after
 * its last copy this panel heard of (`seq`), then the paste key held back for it.
 */
export function pasteToPc(text, seq) {
  if (text) push({ k: 'clip', v: text, seq: seq ?? undefined });
  sendHeldPaste();
}

/** A paste too long to send: the PC does not paste what its own clipboard holds instead. */
export function dropHeldPaste() {
  heldPaste = null;
}

function onKey(ev, up) {
  if (!control.on) return;
  const k = SCAN[ev.code];
  if (!k) return;
  if (up) control.keys.delete(ev.code);
  else control.keys.set(ev.code, k);
  const key = { k: 'key', s: k[0], e: k[1] === 1, up };
  if (!up && isPaste(ev)) {
    heldPaste = key;
    setTimeout(sendHeldPaste, 0); // the paste event comes first, in this same task; without one the key goes as it is
    return;
  }
  ev.preventDefault();
  push(key);
}
$('stage').addEventListener('keydown', (ev) => onKey(ev, false));
$('stage').addEventListener('keyup', (ev) => onKey(ev, true));
// Keys held when focus leaves (Alt+Tab here, a click elsewhere) would stay down on the PC.
$('stage').addEventListener('blur', () => control.on && releaseHeld());
window.addEventListener('blur', () => control.on && releaseHeld());

/** In full screen, Chrome and Edge can pass Windows, Alt+Tab and Esc to the page too. */
function lockKeys() {
  const kb = navigator.keyboard;
  if (!kb || !kb.lock) return;
  if (control.on && document.fullscreenElement) kb.lock().catch(() => {});
  else kb.unlock();
}
document.addEventListener('fullscreenchange', () => {
  lockKeys();
  if (control.on && document.fullscreenElement) $('stage').focus();
});

$('control').addEventListener('click', () => setControl(!control.on));
// Ctrl+Alt+Del cannot be typed through (Windows keeps it), so it is a button: the PC's service sends it.
$('sas').addEventListener('click', () => {
  if (state.watching) send({ t: 'control', key: state.watching, events: [{ k: 'sas' }] });
});
