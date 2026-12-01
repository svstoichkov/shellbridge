import { $ } from './dom.js';
import { state } from './state.js';
import { control } from './control.js';

// Files onto the desktop of whoever is signed in on the PC this panel controls: dropped on the live view, or pasted
// there (clipboard.js). Each goes as the body of a POST, one at a time, which the relay passes on to the agent; the
// bar says how far along it is. Folders do not go: only files.
const queue = [];
let busy = false;
let noteTimer = 0;

/** A line in the bar about the clipboard and files; it goes after a few seconds unless `stay`. */
export function note(text, stay = false) {
  $('clip-note').textContent = text;
  clearTimeout(noteTimer);
  if (text && !stay) noteTimer = setTimeout(() => ($('clip-note').textContent = ''), 5000);
}

const size = (n) => (n < 1024 * 1024 ? `${Math.max(1, Math.round(n / 1024))} KB` : `${(n / 1024 / 1024).toFixed(1)} MB`);

/** Sends files to the PC's desktop, after any still on their way. */
export function sendFiles(files) {
  queue.push(...files);
  if (!busy) sendNext();
}

async function sendNext() {
  busy = true;
  while (queue.length) await send(queue.shift());
  busy = false;
}

function send(file) {
  return new Promise((resolve) => {
    if (!control.on || !state.watching || !state.panelId) {
      note(`Not sent: ${file.name} (take control first)`);
      return resolve();
    }
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `/admin/files/${encodeURIComponent(state.panelId)}/${encodeURIComponent(state.watching)}?name=${encodeURIComponent(file.name)}&size=${file.size}`);
    note(`Sending ${file.name} (${size(file.size)}) to the PC's desktop…`, true);
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable && e.total) note(`Sending ${file.name} to the PC's desktop… ${Math.floor((100 * e.loaded) / e.total)}%`, true);
    };
    xhr.onload = () => {
      let answer = {};
      try {
        answer = JSON.parse(xhr.responseText);
      } catch {
        // no details
      }
      if (xhr.status === 200) note(`Sent to the PC's desktop: ${answer.name || file.name}`);
      else note(`Not sent: ${file.name}: ${answer.error || `error ${xhr.status}`}`);
      resolve();
    };
    xhr.onerror = () => {
      note(`Not sent: ${file.name}: the connection failed`);
      resolve();
    };
    xhr.send(file);
  });
}

const stage = $('stage');
const hasFiles = (ev) => [...(ev.dataTransfer?.types || [])].includes('Files');

stage.addEventListener('dragover', (ev) => {
  if (!hasFiles(ev)) return;
  ev.preventDefault();
  ev.dataTransfer.dropEffect = control.on ? 'copy' : 'none';
  stage.classList.toggle('dropping', control.on);
});
stage.addEventListener('dragleave', (ev) => {
  if (!stage.contains(ev.relatedTarget)) stage.classList.remove('dropping');
});
stage.addEventListener('drop', (ev) => {
  stage.classList.remove('dropping');
  if (!hasFiles(ev)) return;
  ev.preventDefault();
  if (!control.on) return note('Take control to send files to the PC');
  const files = [];
  let folders = 0;
  for (const item of ev.dataTransfer.items) {
    if (item.kind !== 'file') continue;
    if (item.webkitGetAsEntry?.()?.isDirectory) {
      folders++;
      continue;
    }
    const file = item.getAsFile();
    if (file) files.push(file);
  }
  if (folders && !files.length) return note('Folders cannot be sent, only files: zip them first');
  sendFiles(files);
});
// A file dropped anywhere else on the page would replace the panel with it.
for (const type of ['dragover', 'drop']) addEventListener(type, (ev) => hasFiles(ev) && ev.preventDefault());
