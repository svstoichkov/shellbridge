import { $ } from './dom.js';
import { state } from './state.js';
import { control, dropHeldPaste, pasteToPc } from './control.js';
import { note, sendFiles } from './files.js';

// The clipboard while this panel controls the PC: text, and files, and the last copy wins. A paste in the live view
// (Ctrl+V, Shift+Insert) puts this computer's clipboard text on the PC's first, then the key pastes it there, or sends
// the files copied here to the PC's desktop (files.js) instead of the key; but only what was copied here after the
// PC's last copy: something this window has not seen yet, at a paste or from the PC, while it lost focus since the PC
// last copied (only then can something have been copied elsewhere). Otherwise the key pastes what the PC copied, a
// file for instance. The PC also keeps its own text if it copied again after the last copy this panel heard of
// (`seq`, sent with the text); for files, which are not the PC's clipboard, a copy key pressed here counts as the
// PC's copy at once. Every copy on the PC comes back (`clipboard`, with its text if it is text, or the files copied
// in Explorer): text goes onto this computer's clipboard, or, when the browser refuses (the page not focused, Firefox
// and Safari without a recent click), behind Copy from PC; files light up Download.
const MAX_TEXT = 1_000_000; // characters, as the relay and the PC allow
const clip = {
  pcSeq: null, // the PC's last copy this panel heard of (its clipboard sequence number)
  pcAt: -Infinity, // and when
  copyKeyAt: -Infinity, // when Ctrl+C, Ctrl+X or Ctrl+Insert last went to the PC
  awayAt: 0, // when this window last lost focus, or something was copied in this page
  seen: null, // this computer's clipboard text as last seen here
  seenFiles: null, // and its files
  fromPc: null, // text copied on the PC that the browser did not take yet
  pcFiles: null, // files copied on the PC: {seq, files: [{name, size}]}
};

const count = (text) => `${text.length.toLocaleString()} character${text.length === 1 ? '' : 's'}`;

addEventListener('blur', () => (clip.awayAt = performance.now()));
$('stage').addEventListener('keydown', (ev) => {
  if (control.on && ev.ctrlKey && !ev.altKey && !ev.metaKey && ['KeyC', 'KeyX', 'Insert'].includes(ev.code)) clip.copyKeyAt = performance.now();
});
document.addEventListener('copy', () => (clip.awayAt = performance.now()));
document.addEventListener('cut', () => (clip.awayAt = performance.now()));

// A paste on the phone's typing box is typed (phone-keyboard.js); everywhere else in the live view it is this.
$('stage').addEventListener('paste', (ev) => {
  if (!control.on || ev.target === $('kbd')) return;
  ev.preventDefault();
  const files = [...(ev.clipboardData?.files || [])];
  if (files.length) {
    const sig = files.map((f) => `${f.name}\n${f.size}\n${f.lastModified}`).join('\n');
    const newer = sig !== clip.seenFiles && clip.awayAt > Math.max(clip.pcAt, clip.copyKeyAt);
    clip.seenFiles = sig;
    if (!newer) {
      pasteToPc(null);
      note('Pasted what was copied on the PC last');
      return;
    }
    dropHeldPaste(); // the files go to the PC's desktop instead
    sendFiles(files);
    return;
  }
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
  clip.pcFiles = Array.isArray(msg.files) && msg.files.length ? { seq: msg.seq, files: msg.files } : null;
  renderDownload();
  if (clip.pcFiles) note(`Copied on the PC: ${describeFiles(clip.pcFiles.files)}. Download puts them on this computer`);
  else if (msg.folders) note('Copied on the PC: folders, which cannot be downloaded (only files): zip them there first');
  else if (clip.fromPc === null) note('The PC copied something that is not text (a picture?): Ctrl+V pastes that there');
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

const describeFiles = (files) => (files.length === 1 ? files[0].name : `${files.length} files`);

/** The Download button: lit while the PC's last copy is files, which it downloads (each the browser saves). */
function renderDownload() {
  const d = clip.pcFiles;
  $('download-pc').hidden = !d;
  if (!d) return;
  $('download-pc').textContent = `Download ${describeFiles(d.files)}`;
  $('download-pc').title = d.files.map((f) => f.name).join('\n');
  $('download-pc').classList.add('primary');
}

$('download-pc').addEventListener('click', () => {
  const d = clip.pcFiles;
  if (!d || !state.watching || !state.panelId) return;
  d.files.forEach((f, i) => {
    // One after the other: a browser may hold back several downloads started at once.
    setTimeout(() => {
      const a = document.createElement('a');
      a.href = `/admin/files/${encodeURIComponent(state.panelId)}/${encodeURIComponent(state.watching)}/${d.seq}/${i}`;
      a.download = f.name;
      document.body.append(a);
      a.click();
      a.remove();
    }, i * 500);
  });
  $('download-pc').classList.remove('primary');
  note(`Downloading ${describeFiles(d.files)} from the PC`);
  if (control.on) $('stage').focus({ preventScroll: true });
});

/** Control ended: nothing more comes from the PC, and what was not taken goes, and the next control starts afresh. */
export function endClipboard() {
  Object.assign(clip, { pcSeq: null, pcAt: -Infinity, copyKeyAt: -Infinity, awayAt: 0, seen: null, seenFiles: null, fromPc: null, pcFiles: null });
  $('copy-pc').hidden = true;
  $('download-pc').hidden = true;
}
