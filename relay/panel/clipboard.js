import { $ } from './dom.js';
import { state } from './state.js';
import { control, dropHeldPaste, pasteToPc } from './control.js';

// The clipboard while this panel controls the PC, text only. A paste in the live view (Ctrl+V, Shift+Insert) puts this
// computer's clipboard text on the PC's first, then the key pastes it there. Text copied on the PC comes back
// (`clipboard`) and goes onto this computer's clipboard; a browser that refuses that without a recent click (Firefox,
// Safari) shows Copy from PC instead.
const MAX_TEXT = 1_000_000; // characters, as the relay and the PC allow
let fromPc = null; // copied on the PC, not taken yet
let noteTimer = 0;

function note(text) {
  $('clip-note').textContent = text;
  clearTimeout(noteTimer);
  if (text) noteTimer = setTimeout(() => ($('clip-note').textContent = ''), 4000);
}

const count = (text) => `${text.length.toLocaleString()} character${text.length === 1 ? '' : 's'}`;

// A paste on the phone's typing box is typed (phone-keyboard.js); everywhere else in the live view it is this.
$('stage').addEventListener('paste', (ev) => {
  if (!control.on || ev.target === $('kbd')) return;
  ev.preventDefault();
  const text = ev.clipboardData?.getData('text/plain') || '';
  if (text.length > MAX_TEXT) {
    dropHeldPaste();
    note(`Not pasted: ${count(text)}, more than the PC takes`);
    return;
  }
  pasteToPc(text);
  if (text) note(`Pasted on the PC (${count(text)})`);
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

/** The relay's `clipboard`: text copied on the PC while this panel controls it. */
export async function onClipboard(msg) {
  if (msg.key !== state.watching || !control.on || typeof msg.text !== 'string') return;
  fromPc = msg.text;
  if (await copyHere(fromPc)) {
    fromPc = null;
    note(`Copied from the PC (${count(msg.text)})`);
  }
  $('copy-pc').hidden = fromPc === null;
}

$('copy-pc').addEventListener('click', async () => {
  if (fromPc === null) return;
  const text = fromPc;
  if (await copyHere(text, true)) {
    fromPc = null;
    note(`Copied from the PC (${count(text)})`);
  } else {
    note('The browser did not allow copying');
  }
  $('copy-pc').hidden = fromPc === null;
  if (control.on) $('stage').focus({ preventScroll: true });
});

/** Control ended: nothing more comes from the PC, and what was not taken goes. */
export function endClipboard() {
  fromPc = null;
  $('copy-pc').hidden = true;
}
