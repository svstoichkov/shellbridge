// An agent session's record in the admin panel: which record a hello continues or starts (the same agent session
// reconnecting, the PC's next session, or a new PC), and what becomes of it when the session's socket closes.
// With the admin panel off, sessions have no record.
import { ADMIN_TOKEN } from './config.mjs';
import { sameSecret, sha256, codeHash } from './util.mjs';
import { recordFor, newRecord, addRecord, allRecords, addEvent, adminChanged, dropViewers, foldRecord } from './records.mjs';
import { videoState, startStream, endControl } from './live-view.mjs';

/**
 * The admin panel's record for a session that said hello (`existing`: the session it replaces, when its agent
 * reconnected before the relay noticed it had gone): this PC's, the same one when this agent session reconnects.
 * Sets `s.rec`, and returns whether it continues this agent session's record (`resumed`) or the PC's (`knownPc`).
 */
export function attachRecord(s, existing, secretValue, pc, now) {
  let rec = ADMIN_TOKEN ? recordFor(existing, s.sid, secretValue, pc) : null;
  const resumed = Boolean(rec) && rec.sid === s.sid;
  const knownPc = Boolean(rec) && !resumed && !existing;
  if (ADMIN_TOKEN) {
    if (!rec) {
      rec = newRecord(pc, s.sid, secretValue, s.info, s.ip, now);
      addRecord(rec);
    } else if (knownPc) {
      nextSession(rec, s.sid, secretValue, s.codeHash, now);
    }
    s.connectedAt = rec.connectedAt;
    Object.assign(rec, { info: s.info, ip: s.ip, session: s, state: 'connected', endedAt: null, lastSeen: now });
    s.rec = rec;
  }
  return { resumed, knownPc };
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
      dropViewers(rec);
    }
  }
  Object.assign(rec, { sid, secretHash: sha256(secretValue), connectedAt });
}

/** The session is welcome: its record says so, and a live view that was on when it dropped starts again. */
export function recordConnected(s, reconnected, knownPc) {
  const rec = s.rec;
  if (!rec) return;
  addEvent(rec, { kind: 'agent', text: reconnected ? 'Reconnected' : knownPc ? `New session, connected from ${s.ip}` : `Connected from ${s.ip}` });
  adminChanged(rec);
  // Someone was watching when it dropped: carry on.
  if (rec.video.viewers.size && rec.knownCode) startStream(rec);
}

/** The agent's socket closed: 'ended' when it closed normally (End session, the helper's end, idle), else 'disconnected'. */
export function recordGone(rec, how) {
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
    dropViewers(rec);
  } else {
    v.error = wasOn ? 'The PC disconnected; the live view starts again if it comes back' : null;
    videoState(rec);
  }
  addEvent(rec, { kind: 'agent', text: how === 'ended' ? 'Session ended' : 'Disconnected' });
  adminChanged(rec);
  const live = [...allRecords()].find((r) => r !== rec && r.pc === rec.pc && r.session);
  if (live) foldRecord(rec, live);
}
