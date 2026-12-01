import { $ } from './dom.js';
import { state } from './state.js';
import { control, dropHeldPaste, pasteToPc } from './control.js';

// The clipboard while this panel controls the PC, text only, and the last copy wins. A paste in the live view (Ctrl+V,
// Shift+Insert) puts this computer's clipboard text on the PC's first, then the key pastes it there; but only text
// copied here after the PC's last copy: something this window has not seen yet, at a paste or from the PC, while it
// lost focus since the PC last copied (only then can something have been copied elsewhere). Otherwise the key pastes
// what the PC copied, a file for instance. The PC also keeps its own if it copied again after the last copy this
// panel heard of (`seq`, sent with the text). Every copy on the PC comes back (`clipboard`, with its text if it is
// text); text goes onto this computer's clipboard, or, when the browser refuses (the page not focused, Firefox and
// Safari without a recent click), behind Copy from PC.
const MAX_TEXT = 1_000_000; // characters, as the relay and the PC allow
const clip = {
  pcSeq: null, // the PC's last copy this panel heard of (its clipboard sequence number)
  pcAt: -Infinity, // and when
  awayAt: 0, // when this window last lost focus, or something was copied in this page
  seen: null, // this computer's clipboard text as last seen here
  fromPc: null, // text copied on the PC that the browser did not take yet
};
let noteTimer = 0;

function note(text) {
  $('clip-note').textContent = text;
  clearTimeout(noteTimer);
  if (text) noteTimer = setTimeout(() => ($('clip-note').textContent = ''), 4000);
}

const count = (text) => `${text.length.toLocaleString()} character${text.length === 1 ? '' : 's'}`;

addEventListener('blur', () => (clip.awayAt = performance.now()));
document.addEventListener('copy', () => (clip.awayAt = performance.now()));
document.addEventListener('cut', () => (clip.awayAt = performance.now()));

// A paste on the phone's typing box is typed (phone-keyboard.js); everywhere else in the live view it is this.
$('stage').addEventListener('paste', (ev) => {
  if (!control.on || ev.target === $('kbd')) return;
  ev.preventDefault();
  const text = ev.clipboardData?.getData('text/plain') || '';
  const newer = text !== '' && text !== clip.seen && clip.awayAt > clip.pcAt;
  if (text) clip.seen = text;
  if (!newer) {
    pasteToPc(null);
    if (text) note('Pasted what was copied on the PC last');
    return;
  }
  if (text.length > MAX_TEXT) {
    dropHeldPaste();
    note(`Not pasted: ${count(text)}, more than the PC takes`);
    return;
  }
  pasteToPc(text, clip.pcSeq);
  note(`Pasted on the PC (${count(text)})`);
});

/**
 * Puts text on this computer's clipboard with the clipboard API; on a click (`clicked`) also with the older copy
 * command, which works only then and takes focus from the live view for a moment.
 */
async function copyHere(text, clicked = false) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    if (!clicked) return false;
    const box = document.createElement('textarea');
    box.value = text;
    box.style.position = 'fixed';
    box.style.opacity = '0';
    document.body.append(box);
    box.select();
    const ok = document.execCommand('copy');
    box.remove();
    if (control.on) $('stage').focus({ preventScroll: true });
    return ok;
  }
}

/** The relay's `clipboard`: something was copied on the PC while this panel controls it, with its text if it is text. */
export async function onClipboard(msg) {
  if (msg.key !== state.watching || !control.on) return;
  if (Number.isInteger(msg.seq)) clip.pcSeq = msg.seq;
  clip.pcAt = performance.now();
  clip.fromPc = typeof msg.text === 'string' ? msg.text : null;
  if (clip.fromPc === null) note('The PC copied something that is not text (files, a picture): Ctrl+V pastes that there');
  else if (await copyHere(clip.fromPc)) {
    clip.seen = msg.text;
    clip.fromPc = null;
    note(`Copied from the PC (${count(msg.text)})`);
  }
  $('copy-pc').hidden = clip.fromPc === null;
}

$('copy-pc').addEventListener('click', async () => {
  if (clip.fromPc === null) return;
  const text = clip.fromPc;
  if (await copyHere(text, true)) {
    clip.seen = text;
    clip.fromPc = null;
    note(`Copied from the PC (${count(text)})`);
  } else {
    note('The browser did not allow copying');
  }
  $('copy-pc').hidden = clip.fromPc === null;
  if (control.on) $('stage').focus({ preventScroll: true });
});

/** Control ended: nothing more comes from the PC, what was not taken goes, and the next control starts afresh. */
export function endClipboard() {
  Object.assign(clip, { pcSeq: null, pcAt: -Infinity, awayAt: 0, seen: null, fromPc: null });
  $('copy-pc').hidden = true;
}
