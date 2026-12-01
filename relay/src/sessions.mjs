// The agents' sessions: each PC with a session on, found by the hash of its session code, and the requests the
// relay sends to its agent, matched with their replies. The agents' socket, which starts and ends sessions, is
// agents.mjs.
import crypto from 'node:crypto';
import { MAX_CODE_FAILURES } from './config.mjs';
import { codeHash, sameSecret, send } from './util.mjs';
import { rememberCode } from './records.mjs';

/**
 * sid -> { ws, sid, secret, codeHash, info, ip, connectedAt, lastSeen, busyShells (Set of shell names), uiBusy,
 *          pending: Map<id, {resolve, reject, timer}>, rec }
 * sid is the agent's random routing id, never shown to anyone. codeHash is sha256("<sid>:<code>").
 * rec is the session's record in the admin panel (see records.mjs), which outlives reconnects.
 */
const sessions = new Map();
const codeFailures = [];
// What an agent sends in answer to a request (matched by id).
const REPLIES = ['result', 'reset_done', 'end_ack', 'shot', 'input_done', 'verified', 'denied', 'failed', 'shell_list', 'shell_closed', 'stream_started', 'stream_stopped'];

export function getSession(sid) {
  return sessions.get(sid);
}

export function addSession(s) {
  sessions.set(s.sid, s);
}

export function deleteSession(sid) {
  sessions.delete(sid);
}

/** Whether `s` is still the session under its id: not gone, nor replaced by its agent reconnecting. */
export function isCurrent(s) {
  return sessions.get(s.sid) === s;
}

export function sessionCount() {
  return sessions.size;
}

/** How many sessions come from this address. */
export function sessionsFrom(ip) {
  return [...sessions.values()].filter((x) => x.ip === ip).length;
}

/** Every session as the operator API lists it. */
export function listSessions() {
  return [...sessions.values()].map(publicInfo);
}

/** How a session appears in logs: the PC name and the first characters of its routing id, never the code. */
export function label(s) {
  return `${s.info.host || '?'}#${s.sid.slice(0, 4)}`;
}

export function findByCode(code) {
  for (const s of sessions.values()) {
    if (sameSecret(codeHash(s.sid, code), s.codeHash)) return s;
  }
  return null;
}

export function tooManyFailures() {
  const cutoff = Date.now() - 60_000;
  while (codeFailures.length && codeFailures[0] < cutoff) codeFailures.shift();
  return codeFailures.length >= MAX_CODE_FAILURES;
}

/** A wrong or unknown session code, from the API or the admin panel: counts towards tooManyFailures. */
export function codeFailed() {
  codeFailures.push(Date.now());
}

export function failPending(session, message) {
  for (const p of session.pending.values()) {
    clearTimeout(p.timer);
    p.reject(new Error(message));
  }
  session.pending.clear();
  session.busyShells.clear();
  session.uiBusy = false;
}

export class Denied extends Error {}
export class Failed extends Error {}

/** Sends a request to the agent and resolves with its reply (matched by id); rejects with Denied if the agent refuses the code. */
export function request(session, msg, timeoutMs) {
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

/** A message from the agent that answers one of its pending requests settles that request. */
export function onReply(s, msg) {
  if (REPLIES.includes(msg.t) && s.pending.has(msg.id)) {
    const p = s.pending.get(msg.id);
    s.pending.delete(msg.id);
    clearTimeout(p.timer);
    p.resolve(msg);
  }
}

export function publicInfo(s) {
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
