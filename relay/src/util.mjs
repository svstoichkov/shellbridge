// Helpers the whole relay shares: the log, comparing secrets, hashes and session codes, the client's address,
// the fields an agent reports, and sending JSON over HTTP and WebSocket.
import crypto from 'node:crypto';
import { MAX_FIELD } from './config.mjs';

export function log(...args) {
  console.log(new Date().toISOString(), ...args);
}

export function sameSecret(a, b) {
  const x = crypto.createHash('sha256').update(String(a)).digest();
  const y = crypto.createHash('sha256').update(String(b)).digest();
  return crypto.timingSafeEqual(x, y);
}

export function sha256(text) {
  return crypto.createHash('sha256').update(String(text)).digest('hex');
}

function isPrivateAddress(addr) {
  return /^(127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|::1$|f[cd][0-9a-f]{2}:|fe80:)/i.test(addr);
}

/**
 * The client's address. X-Forwarded-For counts only when the request came from a private
 * address (the reverse proxy in front of the relay), and then its last entry, the one that
 * proxy added: anything before it was sent by the client and could be made up.
 */
export function clientIp(req) {
  const peer = (req.socket.remoteAddress || '').replace(/^::ffff:/, '');
  const fwd = req.headers['x-forwarded-for'];
  if (typeof fwd === 'string' && isPrivateAddress(peer)) {
    const last = fwd.split(',').map((s) => s.trim()).filter(Boolean).pop();
    if (last) return last.replace(/^::ffff:/, '');
  }
  return peer;
}

/** A field an agent reports, as shown and logged: one line, control characters removed, at most MAX_FIELD characters. */
export function field(value) {
  return String(value ?? '').replace(/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/g, ' ').trim().slice(0, MAX_FIELD);
}

export function normalizeCode(code) {
  return String(code || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
}

export function codeHash(sid, code) {
  return crypto.createHash('sha256').update(`${sid}:${code}`).digest('hex');
}

/** Sends a message over a WebSocket (an agent's or a panel's) while it is open. */
export function send(ws, msg) {
  if (ws.readyState === ws.OPEN) ws.send(JSON.stringify(msg));
}

export function json(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(JSON.stringify(body));
}

export function readBody(req, limit) {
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

/** Refuses a WebSocket upgrade: 401, and the connection closes. */
export function refuseUpgrade(socket) {
  socket.write('HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n');
  socket.destroy();
}
