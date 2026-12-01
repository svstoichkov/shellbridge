import { $ } from './dom.js';
import { state } from './state.js';
import { send } from './connection.js';
import { fitPicture } from './actual-size.js';

// The live view's picture: frames from the relay, their receipts, the H.264 decoder, the canvas and the stats line.
const canvas = $('canvas');
const ctx = canvas.getContext('2d');
let frames = 0;
let bytes = 0;
let carries = ''; // the stream's bitrate and capture, for the stats line

// Whether this browser can decode H.264 (WebCodecs). The live view needs it: the relay refuses a viewer without.
export const caps = { h264: false, checked: false };

export async function checkH264() {
  try {
    if ('VideoDecoder' in window) caps.h264 = (await VideoDecoder.isConfigSupported({ codec: 'avc1.42E01F', optimizeForLatency: true })).supported === true;
  } catch {
    // no WebCodecs: no live view
  }
  caps.checked = true;
}

export const NO_H264 = 'This browser cannot decode H.264 video, which the live view needs: use a current Chrome, Edge, Firefox or Safari.';

// Frames from the relay: [stream (u32 BE), sequence (u32 BE)] then the agent's message: [type 2, flags, width,
// height, bitrate in kbit/s (u16 LE each)] and H.264 in Annex B. Flag 1: a keyframe; flag 2: Desktop Duplication.
// Each frame builds on the ones before, so none may be skipped: after a gap, wait for a keyframe. Every frame is
// acknowledged at once (`got`), which is how the relay's Auto sees whether this connection keeps up.
const video = { decoder: null, codec: '', needKey: true, ts: 0 };

export function onFrame(buf) {
  if (!state.watching || buf.byteLength < 16) return;
  const dv = new DataView(buf);
  if (dv.getUint32(0) !== state.video.stream) return; // from an earlier stream
  send({ t: 'got', key: state.watching, seq: dv.getUint32(4) });
  bytes += buf.byteLength - 8;
  const flags = dv.getUint8(9);
  const kbps = dv.getUint16(14, true);
  carries = `${(kbps / 1000).toFixed(1)} Mbit/s${state.video.preset === 'auto' ? ' auto' : ''} · ${flags & 2 ? 'Desktop Duplication' : 'GDI'}`;
  if (dv.getUint8(8) === 2) pushVideo(buf, flags);
}

export function resetPicture() {
  closeDecoder();
  carries = '';
}

function requestRefresh() {
  if (state.watching) send({ t: 'refresh', key: state.watching });
}

function closeDecoder() {
  if (video.decoder && video.decoder.state !== 'closed') video.decoder.close();
  video.decoder = null;
  video.needKey = true;
}

function pushVideo(buf, flags) {
  const key = (flags & 1) === 1;
  if (video.needKey && !key) return;
  const data = new Uint8Array(buf, 16);
  if (key) {
    const codec = avcCodec(data);
    if (!codec) return;
    if (!video.decoder || codec !== video.codec) {
      closeDecoder();
      const decoder = new VideoDecoder({
        output: drawVideoFrame,
        error: () => {
          if (video.decoder !== decoder) return;
          closeDecoder();
          requestRefresh();
        },
      });
      decoder.configure({ codec, optimizeForLatency: true });
      video.decoder = decoder;
      video.codec = codec;
    }
    video.needKey = false;
  }
  if (!video.decoder) return;
  if (video.decoder.decodeQueueSize > 20) {
    // Far behind: drop what waits and start again from a keyframe.
    closeDecoder();
    requestRefresh();
    return;
  }
  video.ts += 33333;
  video.decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: video.ts, data }));
}

function drawVideoFrame(frame) {
  if (canvas.width !== frame.displayWidth || canvas.height !== frame.displayHeight) {
    canvas.width = frame.displayWidth;
    canvas.height = frame.displayHeight;
    $('stage').style.setProperty('--arh', String(frame.displayHeight / frame.displayWidth)); // its height on a phone
    fitPicture();
  }
  ctx.drawImage(frame, 0, 0);
  frame.close();
  frames++;
}

/** The WebCodecs codec string of an H.264 stream ("avc1.PPCCLL": profile, constraints, level), from its SPS. */
function avcCodec(data) {
  const hex = (b) => b.toString(16).padStart(2, '0').toUpperCase();
  for (let i = 0; i + 6 < data.length; i++) {
    if (data[i] === 0 && data[i + 1] === 0 && data[i + 2] === 1 && (data[i + 3] & 0x1f) === 7) return `avc1.${hex(data[i + 4])}${hex(data[i + 5])}${hex(data[i + 6])}`;
  }
  return null;
}

setInterval(() => {
  if (state.watching && state.video.state === 'on') {
    $('stats').textContent = `${frames} fps · ${canvas.width}×${canvas.height} · ${Math.round(bytes / 1024)} KB/s${carries ? ` · ${carries}` : ''}`;
  }
  frames = 0;
  bytes = 0;
}, 1000);
