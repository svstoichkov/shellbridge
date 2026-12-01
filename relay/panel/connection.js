import { $ } from './dom.js';

// The panel's WebSocket to the relay (/admin/ws), reconnecting after a lost connection. What arrives goes to the
// handlers main.js sets: messages, the live view's frames, and the end of the sign-in.
let socket = null;
let retry = 0;
const handlers = { onMessage: () => {}, onFrame: () => {}, onSignedOut: () => {} };

/** Sets what gets the relay's messages (JSON) and binary frames, and what shows the sign-in form, with a message, when the sign-in ends. */
export function initConnection(fns) {
  Object.assign(handlers, fns);
}

export function connect() {
  const ws = new WebSocket(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/admin/ws`);
  ws.binaryType = 'arraybuffer';
  socket = ws;
  $('conn').textContent = 'Connecting…';
  ws.onopen = () => {
    retry = 0;
    $('banner').hidden = true;
    $('conn').textContent = '';
  };
  ws.onmessage = (e) => {
    if (e.data instanceof ArrayBuffer) return handlers.onFrame(e.data);
    let msg;
    try {
      msg = JSON.parse(e.data);
    } catch {
      return;
    }
    handlers.onMessage(msg);
  };
  ws.onclose = async (e) => {
    if (socket !== ws) return;
    socket = null;
    if (e.code === 4401) return handlers.onSignedOut('You were signed out.');
    // A refused upgrade looks like any other failure: check whether the sign-in is still good.
    const r = await fetch('/admin/me', { cache: 'no-store' }).catch(() => null);
    if (r && r.status === 401) return handlers.onSignedOut('Your sign-in ended: it lasts 12 hours. Sign in again.');
    const wait = Math.min(1000 * 2 ** retry++, 15000);
    $('banner').textContent = 'Lost the connection to the relay. Reconnecting…';
    $('banner').hidden = false;
    setTimeout(() => !socket && !$('app').hidden && connect(), wait);
  };
}

/** Closes the connection for good (signing out), without reconnecting. */
export function disconnect() {
  if (socket) {
    socket.onclose = null;
    socket.close();
    socket = null;
  }
}

export function send(msg) {
  if (socket && socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(msg));
}
