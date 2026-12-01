// The admin panel's live view: one H.264 stream per session for every panel watching it (its viewers), started and
// stopped on the agent with the code it accepted; its frames passed on to each viewer as fast as that viewer takes
// them (onFrame, got); Auto's bitrate from the viewers' side (rateTick); and which viewer has control (the control
// events themselves are in control.mjs).
import crypto from 'node:crypto';
import { VIDEO_PRESETS, CUSTOM_LIMITS, MAX_VIEWER_BUFFER, MAX_VIEWER_LAG_MS, AUTO_MIN_BITRATE, RATE_TICK_MS, MAX_INFLIGHT, REFRESH_MS } from './config.mjs';
import { log, send, normalizeCode } from './util.mjs';
import { request, Denied, label, findByCode, tooManyFailures, codeFailed } from './sessions.mjs';
import { findRecord, allRecords, addEvent, adminChanged } from './records.mjs';

let nextStream = 1;

/** Tells the panels watching a session where its live view stands, and which of them has control. */
export function videoState(rec) {
  const v = rec.video;
  const base = { t: 'video', key: rec.key, state: v.state, stream: v.stream, preset: v.preset, custom: v.custom, monitor: v.monitor, monitors: v.monitors, error: v.error, blocked: Boolean(v.blocked), rate: v.preset === 'auto' ? v.rate : null };
  for (const a of v.viewers) {
    if (a.readyState === a.OPEN) a.send(JSON.stringify({ ...base, control: v.controller === a ? 'mine' : v.controller ? 'other' : null }));
  }
  adminChanged(rec);
}

/** A panel's Custom settings, each field a whole number within CUSTOM_LIMITS; missing ones from `fallback`. */
function cleanCustom(c, fallback) {
  const out = { ...fallback };
  if (c && typeof c === 'object') {
    for (const [k, [lo, hi]] of Object.entries(CUSTOM_LIMITS)) if (Number.isFinite(c[k])) out[k] = Math.round(Math.min(Math.max(c[k], lo), hi));
  }
  return out;
}

/** Starts the agent's frame stream, or changes its settings, with the code the agent already accepted. */
export async function startStream(rec) {
  const s = rec.session;
  const v = rec.video;
  if (!s || !rec.knownCode) return;
  const wasOn = v.state !== 'off'; // on, or starting (a second watch while the first starts)
  const stream = (v.stream = nextStream++);
  v.state = 'starting';
  v.error = null;
  v.blocked = false;
  for (const a of v.viewers) a.needFull = true; // the agent starts a new stream with a whole picture
  const p = v.preset === 'custom' ? v.custom : VIDEO_PRESETS[v.preset];
  const settings = { maxWidth: p.maxWidth, fps: p.fps, bitrate: p.bitrate };
  if (p.auto) {
    Object.assign(settings, { auto: true, maxBitrate: p.maxBitrate });
    v.rate = p.bitrate;
    v.rateDownAt = 0;
  }
  videoState(rec);
  try {
    const r = await request(s, { t: 'stream_start', code: rec.knownCode, monitor: v.monitor, ...settings }, 15_000);
    if (v.stream !== stream) return; // stopped or changed meanwhile
    v.state = 'on';
    v.monitors = Array.isArray(r.monitors)
      ? r.monitors.slice(0, 16).map((m) => ({ x: Number(m.x) || 0, y: Number(m.y) || 0, width: Number(m.width) || 0, height: Number(m.height) || 0, primary: m.primary === true }))
      : [];
    if (!wasOn) {
      log('live view started', label(s), v.preset);
      addEvent(rec, { kind: 'video', text: 'Live view started' });
    }
  } catch (e) {
    if (v.stream !== stream) return;
    v.state = 'off';
    v.stream = 0;
    if (e instanceof Denied) rec.knownCode = null;
    v.error = e instanceof Denied ? 'The PC refused the session code' : e.message;
    log('live view failed', label(s), e.message);
  }
  videoState(rec);
}

function stopStream(rec) {
  const v = rec.video;
  if (v.state === 'off') return;
  if (v.controller) endControl(rec, false); // the agent ends control with the stream itself
  v.state = 'off';
  v.stream = 0;
  v.error = null;
  v.blocked = false;
  const s = rec.session;
  if (s && rec.knownCode) {
    request(s, { t: 'stream_stop', code: rec.knownCode }, 15_000).catch(() => {});
    log('live view stopped', label(s));
  }
  addEvent(rec, { kind: 'video', text: 'Live view stopped' });
  videoState(rec);
}

/** The agent's `stream_status`: the live view cannot capture the screen (locked, a UAC prompt), or can again. */
export function streamStatus(rec, msg) {
  const v = rec?.video;
  if (v && v.state !== 'off') {
    v.blocked = msg.state === 'blocked';
    v.error = v.blocked ? String(msg.error || 'The screen cannot be captured').replace(/[\u0000-\u001f\u007f-\u009f]/g, ' ').slice(0, 300) : null;
    videoState(rec);
  }
}

/**
 * A frame from an agent (H.264, see LiveStream in the agent): acknowledged (the agent sends the next one only then)
 * and passed to the viewers with the stream number and a sequence number, which each viewer acknowledges in turn
 * (`got`). Frames build on the ones before, so a viewer that joined, has MAX_VIEWER_BUFFER queued here, or has not
 * received a frame sent MAX_VIEWER_LAG_MS past its round trip (data in the network and the system's buffers) gets
 * nothing more until it has caught up and a keyframe (flag 1) comes, which the agent is asked for: a slow viewer sees
 * fewer frames, not an old picture.
 */
export function onFrame(s, data) {
  const rec = s.rec;
  const v = rec?.video;
  if (!v || v.state === 'off' || !v.stream) return; // from a stream that was stopped
  send(s.ws, { t: 'frame_ack' });
  if (data.length < 8) return;
  const whole = (data[1] & 1) === 1;
  const seq = (v.seq = (v.seq + 1) >>> 0);
  const header = Buffer.alloc(8);
  header.writeUInt32BE(v.stream, 0);
  header.writeUInt32BE(seq, 4);
  const frame = Buffer.concat([header, data]);
  const now = Date.now();
  let ready = false; // a viewer waits for a keyframe and could take one now
  for (const a of v.viewers) {
    if (a.readyState !== a.OPEN) continue;
    const oldest = a.inflight?.size ? a.inflight.values().next().value.at : null;
    if (a.needFull && !whole) {
      if (oldest === null && a.bufferedAmount < MAX_VIEWER_BUFFER) ready = true;
      continue;
    }
    const late = oldest !== null && now - oldest > (a.minDelay ?? 0) + MAX_VIEWER_LAG_MS;
    if (a.bufferedAmount >= MAX_VIEWER_BUFFER || late || (a.needFull && oldest !== null)) {
      // Behind: nothing more until it has received what is on its way (then a keyframe).
      if (!a.needFull) a.skipped = true; // for Auto: this viewer cannot keep up
      a.needFull = true;
      continue;
    }
    a.needFull = false;
    a.send(frame);
    a.inflight ??= new Map();
    a.inflight.set(seq, { at: now, bytes: frame.length });
    a.unacked = (a.unacked || 0) + frame.length;
    if (a.inflight.size > MAX_INFLIGHT) {
      a.inflight.clear(); // far behind: count it as unable to keep up
      a.unacked = 0;
      a.skipped = true;
    }
  }
  if (ready) refreshStream(rec); // not while it is still behind: the keyframe would be held back too
}

/** A viewer received frame `seq`: how long it took, against the shortest lately (its round trip), says how far behind it is. */
export function got(a, msg) {
  const rec = findRecord(msg.key);
  if (!rec || a.watching !== rec.key || !a.inflight) return;
  const f = a.inflight.get(msg.seq);
  if (!f) return;
  a.inflight.delete(msg.seq);
  a.unacked = Math.max(0, (a.unacked || 0) - f.bytes);
  const now = Date.now();
  const delay = now - f.at;
  a.acked = (a.acked || 0) + f.bytes; // what got through this tick
  a.delay = a.delay == null ? delay : a.delay * 0.8 + delay * 0.2;
  // The round trip: the shortest delay over the last 30 to 60 s (two windows), so a lasting queue still shows.
  const bucket = Math.floor(now / 30_000);
  if (a.minBucket !== bucket) {
    a.prevMin = a.curMin ?? delay;
    a.curMin = delay;
    a.minBucket = bucket;
  } else {
    a.curMin = Math.min(a.curMin, delay);
  }
  a.minDelay = Math.min(a.prevMin ?? delay, a.curMin);
}

/**
 * Auto, once a second per stream: the bitrate the viewers can take. Per viewer, its lag is how much its receipts
 * trail its round trip. One that skipped a frame (too much queued), has a frame unacknowledged for 2 s, or lags by
 * more than 400 ms cuts it to 70%, or straight to 85% of what that viewer received in the last second when that is
 * lower (its line is full, so that is about what it can take); a lag over 150 ms cuts it by 10%, not below that 85%.
 * A viewer whose lag is already falling (its queue draining) holds it instead, and so does a cut to what a viewer
 * received, for as long as what it has not received yet takes at that rate (at most 10 s): receipts of frames queued
 * before the cut still arrive late, and would cut it again and again. Skipping a frame cuts at any time. When every viewer keeps up (under 60 ms) for 4 s
 * it rises by 15%. The agent takes the lower of this and its own upload estimate.
 */
function rateTick(rec) {
  const v = rec.video;
  if (v.state !== 'on' || v.preset !== 'auto' || !v.viewers.size || !rec.session || !rec.knownCode) return;
  const now = Date.now();
  let cut = Infinity;
  let hold = now < (v.holdUntil || 0);
  let drain = 0; // after a cut to what a viewer received: how long its queue needs
  let anySkipped = false;
  let maxLag = 0;
  for (const a of v.viewers) {
    const through = ((a.acked || 0) * 8 * 1000) / RATE_TICK_MS;
    a.acked = 0;
    const lag = a.delay != null && a.minDelay != null ? Math.max(0, a.delay - a.minDelay) : 0;
    const oldest = a.inflight?.size ? a.inflight.values().next().value.at : null;
    const stuck = oldest !== null && now - oldest > 2000;
    const skipped = a.skipped;
    a.skipped = false;
    const improving = a.lastLag != null && lag < a.lastLag * 0.9;
    a.lastLag = lag;
    maxLag = Math.max(maxLag, lag);
    anySkipped ||= skipped;
    if (skipped || ((stuck || lag > 400) && !improving)) {
      cut = Math.min(cut, v.rate * 0.7, through > 0 ? through * 0.85 : Infinity);
      if (through > 0 && through * 0.85 < v.rate * 0.7) drain = Math.max(drain, Math.min(((a.unacked || 0) * 8 * 1000) / through, 10_000));
    }
    else if (lag > 150 && !improving) cut = Math.min(cut, v.rate, Math.max(v.rate * 0.9, through * 0.85));
    else if (lag > 150 || stuck) hold = true;
  }
  let rate = v.rate;
  if (cut !== Infinity && (!hold || anySkipped)) {
    rate = cut;
    v.rateDownAt = now;
    if (drain) v.holdUntil = now + drain;
  } else if (hold || cut !== Infinity) {
    v.rateDownAt = now; // catching up: wait
  } else if (maxLag < 60 && now - v.rateDownAt > 4000) {
    rate *= 1.15;
  }
  rate = Math.round(Math.min(Math.max(rate, AUTO_MIN_BITRATE), VIDEO_PRESETS.auto.maxBitrate));
  if (Math.abs(rate - v.rate) < v.rate * 0.05) return;
  v.rate = rate;
  send(rec.session.ws, { t: 'stream_rate', id: crypto.randomUUID(), code: rec.knownCode, bitrate: rate });
  videoState(rec);
}

/** Every RATE_TICK_MS: rateTick for each live view. */
export function rateTicks() {
  for (const rec of allRecords()) rateTick(rec);
}

/** Asks the agent for a keyframe next, at most every REFRESH_MS. */
function refreshStream(rec) {
  const v = rec.video;
  const now = Date.now();
  if (!rec.session || !rec.knownCode || v.state !== 'on' || now - v.refreshAt < REFRESH_MS) return;
  v.refreshAt = now;
  send(rec.session.ws, { t: 'stream_refresh', id: crypto.randomUUID(), code: rec.knownCode });
}

/** A viewer's `refresh`: it lost track of the picture (a decoding error), so a whole one, please. */
export function refresh(a, msg) {
  const rec = findRecord(msg.key);
  if (rec && a.watching === rec.key) {
    a.needFull = true;
    refreshStream(rec);
  }
}

/** A panel asks to watch a session: with the code typed into it, or the one the agent already accepted. */
export async function watch(a, msg) {
  const key = String(msg.key || '');
  const rec = findRecord(key);
  const reply = (fields) => a.readyState === a.OPEN && a.send(JSON.stringify({ t: 'video', key, state: 'off', ...fields }));
  if (!rec || rec.state !== 'connected' || !rec.session) return reply({ error: 'This PC is not connected' });
  // Every viewer must decode H.264, so one browser without it cannot change the stream for the others.
  if (msg.h264 !== true) return reply({ error: 'This browser cannot decode H.264 video, which the live view needs: use a current Chrome, Edge, Firefox or Safari.' });
  if (msg.code) {
    if (tooManyFailures()) return reply({ state: 'need_code', error: 'Too many wrong session codes; wait a minute' });
    const code = normalizeCode(msg.code);
    const s = findByCode(code);
    if (!s || s.rec !== rec) {
      codeFailed();
      log('wrong session code', 'live view', a.ip);
      return reply({ state: 'need_code', error: 'That is not this PC’s session code' });
    }
    try {
      await request(s, { t: 'verify', code }, 15_000); // remembers the code
      addEvent(rec, { kind: 'operator', ip: a.ip, via: 'admin panel' });
    } catch (e) {
      return reply({ state: 'need_code', error: e instanceof Denied ? 'The PC refused that code' : e.message });
    }
  }
  if (!rec.knownCode) return reply({ state: 'need_code' });
  if (a.watching && a.watching !== rec.key) unwatch(a);
  a.watching = rec.key;
  a.needFull = true;
  a.inflight = new Map();
  a.unacked = 0;
  a.delay = a.minDelay = null;
  const v = rec.video;
  v.viewers.add(a);
  const preset = msg.preset === 'custom' || Object.hasOwn(VIDEO_PRESETS, msg.preset) ? msg.preset : v.preset;
  const custom = preset === 'custom' ? cleanCustom(msg.custom, v.custom) : v.custom;
  const customChanged = preset === 'custom' && JSON.stringify(custom) !== JSON.stringify(v.custom);
  const monitor = Number.isInteger(msg.monitor) && msg.monitor >= -1 && msg.monitor < 16 ? msg.monitor : v.monitor;
  if (v.state === 'off' || preset !== v.preset || customChanged || monitor !== v.monitor) {
    v.preset = preset;
    v.custom = custom;
    v.monitor = monitor;
    await startStream(rec);
    return;
  }
  videoState(rec);
  v.refreshAt = 0;
  refreshStream(rec);
}

export function unwatch(a) {
  const rec = a.watching && findRecord(a.watching);
  a.watching = null;
  if (!rec) return;
  if (rec.video.controller === a) endControl(rec, true);
  rec.video.viewers.delete(a);
  if (rec.video.viewers.size === 0) stopStream(rec);
  else adminChanged(rec);
}

/** Control ends: the agent is told (when it still streams) and every panel watching learns it. */
export function endControl(rec, tellAgent) {
  const v = rec.video;
  if (!v.controller) return;
  v.controller = null;
  if (tellAgent && rec.session && rec.knownCode) send(rec.session.ws, { t: 'control', id: crypto.randomUUID(), code: rec.knownCode, end: true });
  if (rec.session) log('control ended', label(rec.session));
  addEvent(rec, { kind: 'control', text: 'Released control of the mouse and keyboard' });
  videoState(rec);
}
