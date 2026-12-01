// The admin panels' WebSocket connections (/admin/ws): accepting them, keeping them alive, sending to them and
// closing them. What a panel says is handled in panel-socket.mjs; the records and the live view reach the panels
// through here.
import crypto from 'node:crypto';
import { WebSocketServer } from 'ws';
import { MAX_PANEL_MESSAGE } from './config.mjs';

const wss = new WebSocketServer({ noServer: true, maxPayload: MAX_PANEL_MESSAGE });

/** A connected panel by its panel id, or undefined. */
export function panelById(pid) {
  for (const a of wss.clients) if (a.pid === pid && typeof pid === 'string') return a;
  return undefined;
}

/** Every connected panel's socket. */
export function panels() {
  return wss.clients;
}

/** Sends a message to every open panel, or to those `which` picks. */
export function toPanels(msg, which = null) {
  const text = JSON.stringify(msg);
  for (const a of wss.clients) if ((!which || which(a)) && a.readyState === a.OPEN) a.send(text);
}

/** Takes a panel's WebSocket upgrade, already checked, and hands its socket to `onOpen`. */
export function acceptPanel(req, socket, head, onOpen) {
  wss.handleUpgrade(req, socket, head, (a) => {
    a.pid = crypto.randomBytes(16).toString('base64url'); // its panel id, for its file transfers over HTTP (files.mjs)
    a.isAlive = true;
    a.on('pong', () => (a.isAlive = true));
    onOpen(a, req);
  });
}

/** Pings every panel, and drops those that missed the last ping or whose sign-in has expired. */
export function pingPanels() {
  for (const a of wss.clients) {
    if (!a.isAlive || a.signInExpires <= Date.now()) {
      a.terminate();
      continue;
    }
    a.isAlive = false;
    a.ping();
  }
}

/** Closes the panels `which` picks, or all of them. */
export function closePanels(code, reason, which = null) {
  for (const a of wss.clients) if (!which || which(a)) a.close(code, reason);
}
