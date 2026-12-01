import { $, phoneLayout } from './dom.js';

// The live view's zoom. 100%, the default, shows the picture pixel for pixel (one pixel of the PC's screen on one pixel
// of this screen), as sharp as the video allows; the other steps zoom out or in from there, and the view scrolls when
// the picture is bigger than it. Fit scales it to the view instead, and any scale but 1 (this screen's own scaling
// included) blurs thin lines. The phone layout always fits: its view is as wide as the screen. This browser remembers
// the choice.
const STORED = 'shellbridge.zoom';
const STEPS = [50, 67, 75, 90, 100, 125, 150, 200];
const stage = $('stage');
const canvas = $('canvas');
const select = $('zoom');
select.append(new Option('Fit', 'fit'), ...STEPS.map((p) => new Option(p === 100 ? '100% (1:1)' : `${p}%`, String(p))));

let zoom = '100';
try {
  const stored = localStorage.getItem(STORED);
  if ([...select.options].some((o) => o.value === stored)) zoom = stored;
} catch {
  // no storage: 100%
}
select.value = zoom;

/** Sizes the picture for the zoom: a fixed scale of its pixels to this screen's, or fitted by panel.css. */
export function fitPicture() {
  const scale = zoom === 'fit' || phoneLayout.matches ? 0 : Number(zoom) / 100;
  stage.classList.toggle('zoomed', scale > 0);
  stage.classList.toggle('crisp', scale > 0 && Number.isInteger(scale));
  if (!scale) return;
  stage.style.setProperty('--picw', `${(canvas.width * scale) / devicePixelRatio}px`);
  stage.style.setProperty('--pich', `${(canvas.height * scale) / devicePixelRatio}px`);
}

select.addEventListener('change', () => {
  zoom = select.value;
  try {
    localStorage.setItem(STORED, zoom);
  } catch {
    // not remembered
  }
  fitPicture();
});
// Zooming the page, or moving the window to a screen with other scaling, changes devicePixelRatio and resizes it.
addEventListener('resize', fitPicture);
phoneLayout.addEventListener('change', fitPicture);
fitPicture();
