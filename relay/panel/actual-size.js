import { $, phoneLayout } from './dom.js';

// Actual size (1:1): one pixel of the PC's screen on one pixel of this screen, so text is as sharp as on the PC.
// Fitted to the view, the picture is scaled, and any scale other than 1 (this screen's own scaling included) blurs
// thin lines. The view scrolls when the picture is bigger than it. Not on the phone layout, where the view is as wide
// as the screen. This browser remembers the choice.
const STORED = 'shellbridge.actualSize';
const stage = $('stage');
const canvas = $('canvas');
const button = $('actual');
let on = false;
try {
  on = localStorage.getItem(STORED) === '1';
} catch {
  // no storage: off
}

/** Sizes the picture: 1:1 with this screen's pixels while actual size is on, otherwise as panel.css fits it. */
export function fitPicture() {
  const actual = on && !phoneLayout.matches;
  stage.classList.toggle('actual', actual);
  button.classList.toggle('primary', on);
  button.setAttribute('aria-pressed', String(on));
  if (!actual) return;
  stage.style.setProperty('--picw', `${canvas.width / devicePixelRatio}px`);
  stage.style.setProperty('--pich', `${canvas.height / devicePixelRatio}px`);
}

button.addEventListener('click', () => {
  on = !on;
  try {
    localStorage.setItem(STORED, on ? '1' : '0');
  } catch {
    // not remembered
  }
  fitPicture();
});
// Zooming the page, or moving the window to a screen with other scaling, changes devicePixelRatio and resizes it.
addEventListener('resize', fitPicture);
phoneLayout.addEventListener('change', fitPicture);
fitPicture();
