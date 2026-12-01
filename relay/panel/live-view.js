import { $, h } from './dom.js';
import { state } from './state.js';
import { send } from './connection.js';
import { CUSTOM_FIELDS, renderCustom, saveCustom } from './quality.js';
import { storedCodes, storeCode } from './stored-codes.js';
import { NO_H264, caps, resetPicture } from './decoder.js';
import { control, setControl } from './control.js';
import { renderKeyboard } from './phone-keyboard.js';

// The live view this page asked for (state.watching, state.video): watching and unwatching, the relay's `video`
// messages, the session code form, and the bar above the picture.

export function sendWatch(code) {
  const v = state.video;
  send({ t: 'watch', key: state.watching, preset: v.preset, custom: v.preset === 'custom' ? v.custom : undefined, monitor: v.monitor, h264: caps.h264, code: code || undefined });
}

for (const [id, key] of CUSTOM_FIELDS) {
  $(id).addEventListener('change', () => {
    state.video.custom = { ...state.video.custom, [key]: Number($(id).value) };
    saveCustom(state.video.custom);
    if (state.watching && state.video.preset === 'custom') sendWatch();
  });
}

function startWatching(code) {
  const key = state.selected;
  if (!key) return;
  if (state.watching && state.watching !== key) stopWatching();
  state.watching = key;
  // autoControl: control is taken once this live view is on (see onVideo).
  state.video = { ...state.video, state: 'starting', error: null, blocked: false, needCode: false, autoControl: true, tried: code ? { code, stored: false } : null };
  $('video').hidden = false;
  $('preset').value = state.video.preset;
  resetPicture();
  renderVideo();
  renderWatchButton();
  sendWatch(code);
}

export function stopWatching() {
  setControl(false, true);
  if (state.watching) send({ t: 'unwatch' });
  state.watching = null;
  state.video = { ...state.video, state: 'off', stream: 0, error: null, blocked: false, needCode: false };
  resetPicture();
  $('video').hidden = true;
  if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  renderWatchButton();
}

export function onVideo(msg) {
  const v = state.video;
  const pc = state.sessions.get(state.watching)?.pcKey;
  const tried = v.tried;
  v.tried = null;
  if (msg.state === 'need_code') {
    const stored = storedCodes()[pc];
    if (!tried && typeof stored === 'string') {
      v.tried = { code: stored, stored: true }; // the relay does not know it (yet): this browser does
      sendWatch(stored);
      return;
    }
    if (tried?.stored) {
      storeCode(pc, null);
      msg = { ...msg, error: 'The code this browser remembered for this PC no longer works: type the one in its window.' };
    }
  } else if (tried && msg.state !== 'off' && !tried.stored) {
    storeCode(pc, tried.code); // accepted
  }
  v.state = msg.state;
  v.error = msg.error || null;
  v.blocked = Boolean(msg.blocked);
  v.needCode = msg.state === 'need_code';
  if (msg.stream !== undefined && msg.stream !== v.stream) {
    v.stream = msg.stream;
    resetPicture(); // a new stream starts with a whole picture
  }
  if (msg.preset) v.preset = msg.preset;
  if (msg.custom && msg.preset === 'custom') v.custom = msg.custom; // as the relay kept it (within its limits)
  v.rate = msg.rate ?? null; // Auto: what the relay estimates the viewers can take
  if (msg.monitor !== undefined) v.monitor = msg.monitor;
  if (msg.monitors) v.monitors = msg.monitors;
  v.control = msg.control || null;
  // Control stays while the stream restarts with new settings (state starting); it ends with the live view, or another panel takes it.
  if (control.on && (msg.state === 'off' || msg.state === 'need_code' || v.control === 'other')) setControl(false, false);
  // Starting the live view takes control as soon as it is on, unless another panel has it; once per Live view, so control
  // released by hand stays released when the stream restarts with new settings.
  if (v.autoControl && v.state === 'on') {
    v.autoControl = false;
    if (!control.on && v.control !== 'other') setControl(true);
  }
  renderVideo();
}

export function renderVideo() {
  const v = state.video;
  let text = '';
  if (v.needCode) text = '';
  else if (v.state === 'starting') text = 'Starting the live view…';
  else if (v.state === 'off') text = v.error || 'The live view is off.';
  else if (v.blocked) text = v.error;
  $('overlay').hidden = !text && !v.needCode;
  $('overlay-text').textContent = text;
  $('overlay-text').hidden = !text;
  $('code-form').hidden = !v.needCode;
  $('code-error').textContent = v.needCode ? v.error || '' : '';
  if (v.needCode) setTimeout(() => $('code').focus(), 0);
  $('preset').value = v.preset;
  renderCustom(v);
  const mons = v.monitors || [];
  $('monitor').hidden = mons.length < 2;
  if (mons.length >= 2) {
    $('monitor').replaceChildren(
      ...mons.map((m, i) => h('option', { value: String(i), text: `Screen ${i + 1}${m.primary ? ' (main)' : ''} · ${m.width}×${m.height}` })),
      h('option', { value: '-1', text: 'All screens' })
    );
    $('monitor').value = String(v.monitor);
  }
  if (v.state !== 'on' && v.state !== 'starting') $('stats').textContent = '';
  $('control').disabled = v.state !== 'on' && !control.on;
  const pc = state.sessions.get(state.watching || state.selected);
  $('sas').hidden = !(pc && pc.service);
  $('sas').disabled = v.state !== 'on';
  renderKeyboard();
  $('control-hint').hidden = !control.on && v.control !== 'other';
  $('control-hint').classList.toggle('other', !control.on && v.control === 'other');
  if (!control.on && v.control === 'other') $('control-hint').textContent = 'Another admin panel has control of this PC. Take control to take it over.';
}

/** The selected PC's Live view button, in its header: Stop live view while this page watches it. */
export function renderWatchButton() {
  const s = state.sessions.get(state.selected);
  if (!s) return;
  const watching = state.watching === s.key;
  $('watch').textContent = watching ? 'Stop live view' : 'Live view';
  $('watch').classList.toggle('primary', !watching);
  const noVideo = caps.checked && !caps.h264;
  $('watch').disabled = (s.state !== 'connected' || noVideo) && !watching;
  $('watch').title = noVideo ? NO_H264 : s.state === 'connected' ? '' : 'The PC is not connected';
}

$('watch').addEventListener('click', () => (state.watching === state.selected ? stopWatching() : startWatching()));
$('stop').addEventListener('click', stopWatching);
$('preset').addEventListener('change', () => {
  state.video.preset = $('preset').value;
  renderCustom(state.video);
  if (state.watching) sendWatch();
});
$('monitor').addEventListener('change', () => {
  state.video.monitor = Number($('monitor').value);
  if (state.watching) sendWatch();
});
$('fullscreen').addEventListener('click', () => {
  if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  else $('stage').requestFullscreen().catch(() => {});
});
// The code as the PC's window shows it: capitals, a dash after the third character, as you type or paste.
$('code').addEventListener('input', () => {
  const el = $('code');
  const raw = el.value.toUpperCase().replace(/[^A-Z0-9]/g, '').slice(0, 6);
  const formatted = raw.length > 3 ? `${raw.slice(0, 3)}-${raw.slice(3)}` : raw;
  if (formatted !== el.value) {
    el.value = formatted;
    el.setSelectionRange(formatted.length, formatted.length);
  }
});
$('code-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const code = $('code').value.trim();
  if (!code) return;
  $('code').value = '';
  startWatching(code);
});
