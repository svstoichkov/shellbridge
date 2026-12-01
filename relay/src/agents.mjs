// The agents' WebSocket (/agent): who may connect (the agent key, then limits per address), the hello that starts
// a session or takes one over when its agent reconnects, the agent's messages, and what its socket closing ends.
// The sessions themselves and the requests sent to them are in sessions.mjs.
import { WebSocketServer } from 'ws';
import {
  VERSION,
  AGENT_KEY,
  MAX_SESSIONS,
  MAX_SESSIONS_PER_IP,
  MAX_SOCKETS_PER_IP,
  MAX_UPGRADES_PER_IP,
  MAX_PENDING,
  MAX_HELLO_BYTES,
  MAX_MESSAGE_BYTES,
  HELLO_TIMEOUT_MS,
  SID_RE,
} from './config.mjs';
import { log, field, send, sameSecret, clientIp, refuseUpgrade } from './util.mjs';
import { getSession, addSession, deleteSession, sessionCount, sessionsFrom, failPending, label, onReply } from './sessions.mjs';
import { attachRecord, recordConnected, recordGone } from './session-records.mjs';
import { onFrame, streamStatus } from './live-view.mjs';
import { textFocus, clipboardFromPc } from './control.mjs';
import { fileReply } from './files.mjs';

const wss = new WebSocketServer({ noServer: true, maxPayload: MAX_MESSAGE_BYTES });
const socketsByIp = new Map(); // ip -> open agent sockets
const upgradesByIp = new Map(); // ip -> timestamps of recent agent connection attempts
let pending = 0;

/** An upgrade to /agent: it needs the agent key, then room for another socket from its address (429 otherwise). */
export function upgradeAgent(req, socket, head) {
  const key = req.headers['x-shellbridge-key'];
  if (typeof key !== 'string' || !sameSecret(key, AGENT_KEY)) return refuseUpgrade(socket);
  const refused = admitAgent(clientIp(req));
  if (refused) {
    socket.write(`HTTP/1.1 429 Too Many Requests\r\nConnection: close\r\nRetry-After: 60\r\n\r\n${refused}\n`);
    socket.destroy();
    return;
  }
  wss.handleUpgrade(req, socket, head, (ws) => wss.emit('connection', ws, req));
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
    const s = sid && getSession(sid);
    if (s && s.ws === ws) s.lastSeen = new Date().toISOString();
  });

  const helloTimer = setTimeout(() => ws.terminate(), HELLO_TIMEOUT_MS);

  ws.on('message', (data, isBinary) => {
    if (isBinary) {
      // Live view frames, only from a session that said hello.
      const s = sid && getSession(sid);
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
      const existing = getSession(wanted);
      if (existing && !sameSecret(existing.secret, msg.secret)) {
        send(ws, { t: 'error', code: 'sid_taken', message: 'session id in use' });
        ws.close(4001, 'sid taken');
        return;
      }
      if (!existing && sessionCount() >= MAX_SESSIONS) {
        send(ws, { t: 'error', code: 'full', message: 'too many sessions' });
        ws.close(4002, 'full');
        return;
      }
      if (!existing && sessionsFrom(ip) >= MAX_SESSIONS_PER_IP) {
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
      const { resumed, knownPc } = attachRecord(s, existing, msg.secret, pc, now);
      addSession(s);
      send(ws, { t: 'welcome', sid });
      log(`agent ${existing || resumed ? 'reconnected' : 'connected'}`, label(s), s.info.user, `admin=${s.info.elevated}`, `agent=${s.info.agent}`, ip);
      recordConnected(s, Boolean(existing || resumed), knownPc);
      return;
    }

    const s = sid && getSession(sid);
    if (!s || s.ws !== ws) return;
    s.lastSeen = new Date().toISOString();
    if (msg.t === 'stream_status') {
      // The live view cannot capture the screen (locked, a UAC prompt), or can again.
      streamStatus(s.rec, msg);
      return;
    }
    if (msg.t === 'text_focus') {
      // Whether a text field has focus on the PC, for the phone that controls it.
      textFocus(s.rec, msg);
      return;
    }
    if (typeof msg.t === 'string' && msg.t.startsWith('file_')) {
      // A step of a file transfer to or from the panel that controls the PC.
      fileReply(s, msg);
      return;
    }
    if (msg.t === 'clipboard') {
      // Text copied on the PC while a panel controls it.
      clipboardFromPc(s.rec, msg);
      return;
    }
    onReply(s, msg);
  });

  ws.on('close', (closeCode) => {
    clearTimeout(helloTimer);
    leavePending();
    const left = (socketsByIp.get(ip) || 1) - 1;
    if (left > 0) socketsByIp.set(ip, left);
    else socketsByIp.delete(ip);
    const s = sid && getSession(sid);
    if (s && s.ws === ws) {
      failPending(s, 'the agent disconnected');
      deleteSession(sid);
      log('agent disconnected', label(s));
      // The agent closes normally when its session ends (it may drop the socket without a close frame after
      // the helper's end); anything else may come back.
      if (s.rec) recordGone(s.rec, closeCode === 1000 || s.ending ? 'ended' : 'disconnected');
    }
  });
  ws.on('error', () => {});
});

/** Pings every agent and drops those that missed the last ping; forgets connection attempts older than a minute. */
export function pingAgents() {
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
}

export function closeAgents(code, reason) {
  for (const ws of wss.clients) ws.close(code, reason);
}
