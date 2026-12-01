import { $, h } from './dom.js';

// The Custom preset: the fields of a preset as the relay's VIDEO_PRESETS has them, each picked from a list. Sizes
// come from the screen being watched: its own size, then smaller ones of the same shape (the agent scales the
// picture down to `maxWidth`, never up). This browser remembers the choice.
const FULL_WIDTH = 4096; // the agent's largest width: whatever the screen's own size is
const SIZE_WIDTHS = [3840, 2560, 1920, 1600, 1440, 1280, 1024, 960, 800, 640];
const FPS_STEPS = [5, 10, 15, 20, 24, 30, 60];
const BITRATE_STEPS = [250_000, 500_000, 750_000, 1_000_000, 1_500_000, 2_000_000, 3_000_000, 4_000_000, 5_000_000, 6_000_000, 8_000_000, 10_000_000, 12_000_000, 15_000_000, 20_000_000];
export const CUSTOM_FIELDS = [['c-size', 'maxWidth'], ['c-fps', 'fps'], ['c-bitrate', 'bitrate']];
const STORED = 'shellbridge.custom';

const nearest = (steps, n) => steps.reduce((best, s) => (Math.abs(s - n) < Math.abs(best - n) ? s : best), steps[0]);
/** A width as one of the steps: the full size, or the largest step not over it. */
const widthStep = (n) => (n >= FULL_WIDTH ? FULL_WIDTH : (SIZE_WIDTHS.find((w) => w <= n) ?? SIZE_WIDTHS.at(-1)));
const bitrateText = (b) => (b < 1_000_000 ? `${b / 1000} kbit/s` : `${b / 1_000_000} Mbit/s`);

/** The Custom preset's values as this browser remembers them, else the defaults (the live view's state starts from them). */
export function loadCustom() {
  let c = null;
  try {
    c = JSON.parse(localStorage.getItem(STORED) || 'null');
  } catch {
    // no storage: the defaults
  }
  if (!c || typeof c !== 'object') c = {};
  return { maxWidth: widthStep(Number(c.maxWidth) || 1280), fps: nearest(FPS_STEPS, Number(c.fps) || 20), bitrate: nearest(BITRATE_STEPS, Number(c.bitrate) || 1_500_000) };
}

/** Remembers the Custom preset's values in this browser. */
export function saveCustom(custom) {
  try {
    localStorage.setItem(STORED, JSON.stringify(custom));
  } catch {
    // not remembered
  }
}

/** The size of what is watched (the chosen screen, or all of them together), or null until the PC has said. */
function sourceSize(v) {
  const mons = v.monitors || [];
  if (v.monitor >= 0) {
    const m = mons[v.monitor];
    return m && m.width > 0 && m.height > 0 ? { w: m.width, h: m.height } : null;
  }
  if (!mons.length) return null;
  const left = Math.min(...mons.map((m) => m.x));
  const top = Math.min(...mons.map((m) => m.y));
  return { w: Math.max(...mons.map((m) => m.x + m.width)) - left, h: Math.max(...mons.map((m) => m.y + m.height)) - top };
}

/** Fills a select with options (rebuilt only when they change, so an open list stays open) and selects `value`. */
function fillSelect(id, options, value) {
  const el = $(id);
  const sig = options.map((o) => `${o.value}=${o.text}`).join('|');
  if (el.dataset.sig !== sig) {
    el.replaceChildren(...options.map((o) => h('option', { value: String(o.value), text: o.text })));
    el.dataset.sig = sig;
  }
  el.value = String(value);
}

/** The Custom lists, shown while the live view `v` has the Custom preset, with its values selected. */
export function renderCustom(v) {
  const c = v.custom;
  $('custom').hidden = v.preset !== 'custom';
  const src = sourceSize(v);
  const sizes = [{ value: FULL_WIDTH, text: src ? `${src.w}×${src.h} (full size)` : 'Full size' }];
  for (const w of SIZE_WIDTHS) if (!src || w < src.w) sizes.push({ value: w, text: src ? `${w}×${Math.round((src.h * w) / src.w)}` : `${w} px wide` });
  const step = widthStep(c.maxWidth);
  fillSelect('c-size', sizes, src && step >= src.w ? FULL_WIDTH : step);
  fillSelect('c-fps', FPS_STEPS.map((f) => ({ value: f, text: `${f} fps` })), nearest(FPS_STEPS, c.fps));
  fillSelect('c-bitrate', BITRATE_STEPS.map((b) => ({ value: b, text: bitrateText(b) })), nearest(BITRATE_STEPS, c.bitrate));
}
