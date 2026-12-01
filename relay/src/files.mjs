// Files between the admin panel and the PC it controls: uploads onto the desktop of whoever is signed in there, and
// downloads of files copied there. On the panel's side they are plain HTTP, a POST with the file as its body and a GET
// the browser saves; on the agent's, chunks of base64 over its socket, each asked for once the other side has taken
// the last, so nothing piles up here and nothing is kept. Only the panel that controls the PC may, which it proves
// with its panel id (hello) beside its sign-in cookie.
import crypto from 'node:crypto';
import { once } from 'node:events';
import { MAX_FILE_BYTES, FILE_CHUNK_BYTES } from './config.mjs';
import { log, json, send } from './util.mjs';
import { label } from './sessions.mjs';
import { findRecord, addEvent } from './records.mjs';
import { panelById } from './panels.mjs';

const STEP_MS = 60_000; // the most one step may take the agent (a chunk written or read)
const transfers = new Map(); // id -> transfer, while the agent has it open

/** The record a panel controls, by its panel id and the record's key, or null. */
function controlled(pid, key) {
  const a = panelById(pid);
  const rec = findRecord(key);
  if (!a || !rec || rec.video?.controller !== a || !rec.session || !rec.knownCode) return null;
  return { a, rec };
}

/** One transfer with the agent: each step sends a message and waits for the agent's answer to it. */
function newTransfer(rec) {
  const t = { id: crypto.randomUUID(), session: rec.session, code: rec.knownCode, pending: null, over: false };
  transfers.set(t.id, t);
  t.ask = (msg) =>
    new Promise((resolve, reject) => {
      if (t.over || rec.session !== t.session) return reject(Object.assign(new Error('the PC disconnected'), { status: 502 }));
      const timer = setTimeout(() => settle(t, null, 'the PC did not answer in time'), STEP_MS);
      t.pending = { resolve, reject, timer };
      send(t.session.ws, { ...msg, id: t.id, code: t.code });
    });
  t.end = (abort) => {
    if (t.over) return;
    t.over = true;
    transfers.delete(t.id);
    if (t.pending) settle(t, null, 'stopped');
    if (abort) send(t.session.ws, { t: 'file_abort', id: t.id, code: t.code });
  };
  return t;
}

function settle(t, msg, error) {
  const p = t.pending;
  if (!p) return;
  t.pending = null;
  clearTimeout(p.timer);
  if (error) p.reject(Object.assign(new Error(error), { status: 502 }));
  else p.resolve(msg);
}

/** An agent's answer in a transfer (file_ready, file_ack, file_done, file_info, file_data, file_error). */
export function fileReply(s, msg) {
  const t = transfers.get(msg.id);
  if (!t || t.session !== s) return;
  if (msg.t === 'file_error') settle(t, null, typeof msg.error === 'string' ? msg.error.slice(0, 300) : 'the PC refused');
  else settle(t, msg);
}

const size = (n) => (n < 1024 * 1024 ? `${Math.ceil(n / 1024)} KB` : `${(n / 1024 / 1024).toFixed(1)} MB`);

/**
 * POST /admin/files/<panel id>/<key>?name=&size=, the file as the body: onto the PC's desktop. Answers {name}, the
 * name it got there (a free one).
 */
export async function upload(req, res, pid, key, url) {
  const c = controlled(pid, key);
  if (!c) return json(res, 403, { error: 'only the admin panel that controls this PC can send it files' });
  const name = String(url.searchParams.get('name') || '').slice(0, 255);
  const bytes = Number(url.searchParams.get('size'));
  if (!name || !Number.isSafeInteger(bytes) || bytes < 0 || Number(req.headers['content-length']) !== bytes) return json(res, 400, { error: 'a file name and its size, please' });
  if (bytes > MAX_FILE_BYTES) return json(res, 413, { error: `a file may have at most ${size(MAX_FILE_BYTES)}` });
  const t = newTransfer(c.rec);
  res.on('close', () => t.end(!t.done));
  try {
    await t.ask({ t: 'file_put', name, size: bytes });
    let buffered = [];
    let length = 0;
    let total = 0;
    const flush = async () => {
      const chunk = Buffer.concat(buffered, length);
      buffered = [];
      length = 0;
      await t.ask({ t: 'file_chunk', data: chunk.toString('base64') });
    };
    for await (const piece of req) {
      total += piece.length;
      if (total > bytes) throw Object.assign(new Error('the file came larger than announced'), { status: 400 });
      buffered.push(piece);
      length += piece.length;
      while (length >= FILE_CHUNK_BYTES) {
        const all = Buffer.concat(buffered, length);
        buffered = [all.subarray(FILE_CHUNK_BYTES)];
        length = all.length - FILE_CHUNK_BYTES;
        await t.ask({ t: 'file_chunk', data: all.subarray(0, FILE_CHUNK_BYTES).toString('base64') });
      }
    }
    if (length) await flush();
    if (total !== bytes) throw Object.assign(new Error('the file did not arrive whole'), { status: 400 });
    const done = await t.ask({ t: 'file_end' });
    t.done = true;
    t.end(false);
    const named = typeof done.name === 'string' ? done.name : name;
    log('file to the PC', label(c.rec.session), `${bytes} bytes`, c.a.ip);
    addEvent(c.rec, { kind: 'file', text: `Sent a file to the PC's desktop: ${named} (${size(bytes)})` });
    return json(res, 200, { name: named });
  } catch (e) {
    t.end(true);
    if (!res.headersSent) return json(res, e.status || 500, { error: e.message });
  }
}

/** A file name for Content-Disposition: plain ASCII as a fallback, the real one encoded. */
function disposition(name) {
  const ascii = name.replace(/[^\x20-\x7e]|["\\]/g, '_');
  return `attachment; filename="${ascii}"; filename*=UTF-8''${encodeURIComponent(name)}`;
}

/**
 * GET /admin/files/<panel id>/<key>/<seq>/<index>: the index-th file of the PC's copy seq (what the agent reported
 * with it), which the browser saves.
 */
export async function download(req, res, pid, key, seq, index) {
  const c = controlled(pid, key);
  if (!c) return json(res, 403, { error: 'only the admin panel that controls this PC can download its files' });
  const t = newTransfer(c.rec);
  let closed = false;
  res.on('close', () => {
    closed = true;
    t.end(!t.done);
  });
  try {
    const info = await t.ask({ t: 'file_get', seq, index });
    const bytes = Number(info.size);
    if (!Number.isSafeInteger(bytes) || bytes < 0 || typeof info.name !== 'string') throw new Error('the PC sent no file');
    res.writeHead(200, {
      'Content-Type': 'application/octet-stream',
      'Content-Length': bytes,
      'Content-Disposition': disposition(info.name),
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
    });
    let sent = 0;
    while (sent < bytes) {
      const m = await t.ask({ t: 'file_next' });
      const chunk = Buffer.from(String(m.data || ''), 'base64');
      if (!chunk.length || sent + chunk.length > bytes) throw new Error('the file changed while it was read');
      sent += chunk.length;
      if (!res.write(chunk)) await Promise.race([once(res, 'drain'), once(res, 'close')]);
      if (closed) return;
    }
    t.done = true;
    t.end(false);
    res.end();
    log('file from the PC', label(c.rec.session), `${bytes} bytes`, c.a.ip);
    addEvent(c.rec, { kind: 'file', text: `Downloaded a file copied on the PC: ${info.name} (${size(bytes)})` });
  } catch (e) {
    t.end(true);
    if (!res.headersSent) return json(res, e.status || 500, { error: e.message });
    res.destroy();
  }
}
