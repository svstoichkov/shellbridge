import { $ } from './dom.js';
import { state } from './state.js';
import { control, push, touch } from './control.js';

// A phone types into a hidden box (#kbd), and what changes in it goes to the PC as text, Backspace and Enter: phone
// keyboards give characters, words and suggestions rather than keys. While a phone controls, the PC reports whether
// a text field has focus (text_focus). The keyboard then opens by itself where the browser allows that, Android
// shortly after a tap on the view; an iPhone opens one only from a tap on the page, hence the Keyboard button.
// The box keeps a few spaces before what is typed, so Backspace always has something to delete.
const kbd = $('kbd');
const KBD_FILL = '        ';
const kb = { last: KBD_FILL, composing: false, editable: false };

function resetKeyboardBox() {
  kbd.value = KBD_FILL;
  kbd.setSelectionRange(KBD_FILL.length, KBD_FILL.length);
  kb.last = KBD_FILL;
}

function openKeyboard() {
  kbd.blur(); // focusing it anew is what brings the keyboard up
  resetKeyboardBox();
  kbd.focus({ preventScroll: true });
}

/** Control ended: no text field on the PC counts any more, and the keyboard closes. */
export function endKeyboard() {
  kb.editable = false;
  if (document.activeElement === kbd) kbd.blur();
}

export function renderKeyboard() {
  $('keyboard').hidden = !(touch && control.on);
  $('keyboard').classList.toggle('primary', kb.editable);
}

export function onTextFocus(msg) {
  if (!touch || !control.on || msg.key !== state.watching) return;
  kb.editable = msg.editable === true;
  if (kb.editable && document.activeElement !== kbd) openKeyboard();
  else if (!kb.editable && document.activeElement === kbd) kbd.blur(); // the field lost focus: so does the keyboard
  renderKeyboard();
}

function tapKey(scan) {
  push({ k: 'key', s: scan, e: false, up: false });
  push({ k: 'key', s: scan, e: false, up: true });
}

kbd.addEventListener('input', () => {
  if (!control.on) return resetKeyboardBox();
  const now = kbd.value;
  const last = kb.last;
  let same = 0;
  while (same < now.length && same < last.length && now[same] === last[same]) same++;
  if (same > 0 && /[\ud800-\udbff]/.test(last[same - 1])) same--; // not between the two halves of an emoji
  // Deleted characters as Backspace, then the new text: a suggestion or correction replaces the end of a word.
  for (let n = [...last.slice(same)].length; n > 0; n--) tapKey(0x0e);
  now.slice(same).split('\n').forEach((part, i) => {
    if (i) tapKey(0x1c); // Enter
    if (part) push({ k: 'text', v: part });
  });
  kb.last = now;
  // Kept while a word is being composed (Android); otherwise refilled once the spaces are deleted or it grows.
  if (!kb.composing && (!now.startsWith(KBD_FILL) || now.includes('\n') || now.length > 200)) resetKeyboardBox();
});
kbd.addEventListener('compositionstart', () => (kb.composing = true));
kbd.addEventListener('compositionend', () => (kb.composing = false));
kbd.addEventListener('blur', resetKeyboardBox);
// Keys that type go through the box; the others (arrows, Escape, shortcuts from a keyboard attached to a tablet)
// go on to the stage, which sends them as keys.
function typesText(ev) {
  if (ev.ctrlKey || ev.altKey || ev.metaKey) return false;
  return ev.key.length === 1 || ev.isComposing || ev.keyCode === 229 || ['Backspace', 'Enter', 'Shift', 'CapsLock', 'Unidentified', 'Process', 'Dead'].includes(ev.key);
}
kbd.addEventListener('keydown', (ev) => typesText(ev) && ev.stopPropagation());
kbd.addEventListener('keyup', (ev) => typesText(ev) && ev.stopPropagation());

// While the box has focus (the keyboard is open), a phone shows the live view at the top of the page with what was
// above it hidden (body.typing), sized to fit above the keyboard: left alone, the keyboard opens over it. Android's
// Back hides the keyboard without taking focus from the box, so once the view grows back the box lets go too. When
// it does, the page goes back to where it was scrolled before the keyboard opened, with the live view where it was.
const phone = matchMedia('(max-width: 820px), (pointer: coarse) and (max-height: 500px)');
const vv = window.visualViewport;
const typing = { tallest: 0, open: false, scroll: 0 };

/** The visible height in screen terms: a keyboard changes it, zooming in or out does not. */
function viewHeight() {
  return vv ? vv.height * vv.scale : innerHeight;
}

function fitTyping() {
  const stage = $('stage');
  stage.style.maxHeight = '';
  if (!document.body.classList.contains('typing') || !phone.matches) return;
  const view = vv ? vv.height : innerHeight;
  const top = stage.getBoundingClientRect().top + scrollY;
  stage.style.maxHeight = `${Math.max(80, Math.floor(view - top - 6))}px`;
  const r = stage.getBoundingClientRect();
  const viewTop = vv ? vv.offsetTop : 0;
  if (r.top < viewTop || r.bottom > viewTop + view + 1) window.scrollTo(0, 0);
}

kbd.addEventListener('focus', () => {
  typing.tallest = viewHeight();
  typing.open = false;
  if (!phone.matches) return;
  if (!document.body.classList.contains('typing')) typing.scroll = scrollY;
  document.body.classList.add('typing');
  fitTyping();
  window.scrollTo(0, 0);
});
kbd.addEventListener('blur', () => {
  if (!document.body.classList.contains('typing')) return;
  document.body.classList.remove('typing');
  fitTyping();
  window.scrollTo(0, typing.scroll);
});
(vv || window).addEventListener('resize', () => {
  if (document.activeElement !== kbd) return;
  const h = viewHeight();
  typing.tallest = Math.max(typing.tallest, h);
  if (h < typing.tallest - 120) typing.open = true;
  else if (typing.open) return kbd.blur(); // the keyboard went away
  fitTyping();
});

$('keyboard').addEventListener('click', openKeyboard);
