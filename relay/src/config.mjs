// The relay's settings: its version, what the environment configures, and the limits it keeps to.
import fs from 'node:fs';
import crypto from 'node:crypto';

// The relay accepts only agents and MCP servers of exactly this version: no backwards compatibility.
export const VERSION = JSON.parse(fs.readFileSync(new URL('../package.json', import.meta.url), 'utf8')).version;
export const PORT = Number(process.env.PORT || 8080);
export const AGENT_KEY = secret('AGENT_KEY');
export const OPERATOR_TOKEN = secret('OPERATOR_TOKEN');
// The admin panel's password. Without it the panel is off, and the relay keeps no activity or codes.
export const ADMIN_TOKEN = secret('ADMIN_TOKEN', { optional: true });
export const EXE_PATH = process.env.EXE_PATH || '';
// Optional: a JSON file for the names given to PCs in the admin panel, the only thing the panel keeps on
// disk. Without it the names last until the relay restarts.
export const NAMES_FILE = process.env.NAMES_FILE || '';

export const MAX_SESSIONS = 20;
// The agent key is built into every downloadable exe, so anyone can open /agent: these keep
// one address from filling the relay or its memory.
export const MAX_SESSIONS_PER_IP = 3;
export const MAX_SOCKETS_PER_IP = 6; // agent sockets, with or without a session yet
export const MAX_UPGRADES_PER_IP = 30; // agent connection attempts per minute
export const MAX_PENDING = 50; // sockets that have not said hello yet, from all addresses
export const MAX_HELLO_BYTES = 16 * 1024;
export const MAX_MESSAGE_BYTES = 32 * 1024 * 1024; // the largest agent reply: a 4096 px wide screenshot or 1M characters of output
export const MAX_FIELD = 128; // characters kept of the PC name, user, OS and versions an agent reports
export const MAX_IMAGE_WIDTH = 4096;
export const DEFAULT_TIMEOUT = 120; // seconds a command may run
export const MAX_TIMEOUT = 3600;
export const MAX_COMMAND_BYTES = 8 * 1024 * 1024;
export const HELLO_TIMEOUT_MS = 10_000;
export const PING_MS = 25_000;
export const MAX_CODE_FAILURES = 10; // wrong or unknown codes per minute, across the API
export const SID_RE = /^[A-Za-z0-9]{4,32}$/;
export const SHELL_RE = /^[A-Za-z0-9_-]{1,24}$/;
export const MAIN_SHELL = 'main';
export const INPUT_ACTIONS = ['click', 'move', 'drag', 'scroll', 'type', 'key', 'wait'];
export const MAX_ACTIONS = 50; // per input request
export const MAX_POINTS = 500; // per drag path

// Admin panel
export const ADMIN_SESSION_MS = 12 * 3600_000; // how long a sign-in lasts
export const MAX_LOGIN_FAILURES = 10; // wrong admin passwords per minute, from all addresses
export const KEEP_ENDED_MS = 2 * 3600_000; // how long an ended session stays in the panel
export const FORGET_CODE_MS = 15 * 60_000; // a disconnected session's code is forgotten after this
export const MAX_RECORDS = 40; // PCs in the panel, connected or not
export const MAX_NAME = 64; // characters of a PC name given in the panel
export const MAX_EVENTS = 500; // activity entries kept per session
export const MAX_EVENT_TEXT = 256 * 1024; // characters kept of a command or its output
export const MAX_SESSION_TEXT = 8 * 1024 * 1024; // characters of commands and output kept per session
export const MAX_IMAGES = 20; // screenshots kept per session
export const MAX_IMAGE_BYTES = 150 * 1024 * 1024; // screenshots kept across all sessions
export const MAX_CLIPBOARD_TEXT = 1_000_000; // characters of clipboard text either way, while a panel controls a PC
export const MAX_PANEL_MESSAGE = 8 * 1024 * 1024; // a panel's message: a paste of MAX_CLIPBOARD_TEXT characters, as JSON
export const MAX_FILE_BYTES = 4 * 1024 * 1024 * 1024; // a file sent to or downloaded from a PC
export const FILE_CHUNK_BYTES = 1024 * 1024; // a file goes to and from the agent in chunks this large
export const MAX_VIEWER_BUFFER = 2 * 1024 * 1024; // a viewer this far behind skips live view frames
export const MAX_VIEWER_LAG_MS = 1500; // or one whose oldest unreceived frame is this much past its round trip
// The live view's H.264: width, frames a second and bitrate. Auto (the default) starts at `bitrate` and follows the
// connection up to `maxBitrate` (rateTick in live-view.mjs, AutoRate in the agent), stepping the width down when it is low.
export const VIDEO_PRESETS = {
  auto: { maxWidth: 1920, fps: 30, bitrate: 2_000_000, maxBitrate: 8_000_000, auto: true },
  low: { maxWidth: 960, fps: 10, bitrate: 600_000 },
  medium: { maxWidth: 1280, fps: 20, bitrate: 1_500_000 },
  high: { maxWidth: 1920, fps: 30, bitrate: 4_000_000 },
};
// The admin panel's Custom preset: any of these fields, kept within these limits.
export const CUSTOM_LIMITS = { maxWidth: [320, 4096], fps: [1, 60], bitrate: [250_000, 20_000_000] };
// Auto, the viewers' side: the bitrate the agent is told they can take (stream_rate), from their frame receipts.
export const AUTO_MIN_BITRATE = 250_000;
export const RATE_TICK_MS = 1000;
export const MAX_INFLIGHT = 2000; // frames per viewer waiting for its receipt; more and it is too far behind
// Not a schedule: the shortest gap between two requests for a whole picture, which are made only when a viewer
// needs one (it joined a running stream, fell behind, or its decoder failed).
export const REFRESH_MS = 500;

/** A secret from the environment, or from the file named in <name>_FILE; the relay does not start without a required one. */
function secret(name, { optional = false } = {}) {
  const file = process.env[`${name}_FILE`];
  const value = file ? fs.readFileSync(file, 'utf8').trim() : (process.env[name] || '').trim();
  if (!value && !optional) {
    console.error(`${name} or ${name}_FILE is required`);
    process.exit(1);
  }
  return value;
}

/** A key for signing, derived from ADMIN_TOKEN: the same after a restart, different for each use. */
export function adminKey(use) {
  return ADMIN_TOKEN ? crypto.createHash('sha256').update(`shellbridge ${use}\n${ADMIN_TOKEN}`).digest() : null;
}
