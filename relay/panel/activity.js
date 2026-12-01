import { $, h } from './dom.js';

// The selected PC's activity: what the helper did (commands and output, screenshots, mouse and keyboard) and what
// happened to the session, newest at the bottom. Running commands and input are replaced by id when they finish.
let elements = new Map(); // event id -> its element, for the selected session

const time = (iso) => (iso ? new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }) : '');
const seconds = (ms) => (ms >= 10000 ? `${Math.round(ms / 1000)} s` : `${(ms / 1000).toFixed(1)} s`);

export function clearEvents() {
  elements = new Map();
  $('events').replaceChildren();
}

function nearBottom() {
  const el = $('events');
  return el.scrollHeight - el.scrollTop - el.clientHeight < 120;
}

export function renderEvents(events) {
  clearEvents();
  if (!events.length) $('events').append(h('p', { class: 'nothing', id: 'nothing', text: 'Nothing has happened on this PC yet. Commands, output, screenshots and clicks appear here as they happen.' }));
  for (const ev of events) upsertEvent(ev, true);
  $('events').scrollTop = $('events').scrollHeight;
}

export function upsertEvent(ev, bulk) {
  const stick = bulk || nearBottom();
  $('nothing')?.remove();
  const el = renderEvent(ev);
  const old = elements.get(ev.id);
  if (old) old.replaceWith(el);
  else $('events').append(el);
  elements.set(ev.id, el);
  if (stick && !bulk) $('events').scrollTop = $('events').scrollHeight;
}

function status(text, kind) {
  return h('span', { class: `status ${kind || ''}`, text });
}

function head(ev, title, detail, st) {
  return h('div', { class: 'eh' }, h('time', { datetime: ev.at, text: time(ev.at) }), h('span', { class: 'title', text: title }), detail ? h('span', { class: 'detail', text: detail }) : null, st || null);
}

function thumb(ev) {
  if (ev.image) return h('img', { class: 'thumb', src: `/admin/image/${ev.id}`, alt: 'Screenshot', loading: 'lazy', onclick: () => openImage(ev.id) });
  if (ev.imageWidth) return h('div', { class: 'gone', text: 'Screenshot no longer kept' });
  return null;
}

function coords(x, y) {
  return `(${x}, ${y})`;
}

function describeAction(a) {
  switch (a.action) {
    case 'click':
      return `${a.count === 2 ? 'Double-click' : a.button === 'right' ? 'Right-click' : a.button === 'middle' ? 'Middle-click' : 'Click'} at ${coords(a.x, a.y)}`;
    case 'move':
      return `Move to ${coords(a.x, a.y)}`;
    case 'drag': {
      const p = a.points || [];
      return `Drag ${p.length > 2 ? `through ${p.length} points ` : ''}from ${coords(...(p[0] || []))} to ${coords(...(p[p.length - 1] || []))}`;
    }
    case 'scroll': {
      const n = a.amount ?? -3;
      return `Scroll ${a.horizontal ? (n > 0 ? 'right' : 'left') : n > 0 ? 'up' : 'down'} ${Math.abs(n)} at ${coords(a.x, a.y)}`;
    }
    case 'type':
      return h('span', {}, 'Type ', h('code', { text: a.text || '' }));
    case 'key':
      return h('span', {}, 'Press ', h('code', { text: a.keys || '' }));
    case 'wait':
      return `Wait ${a.ms ?? 500} ms`;
    default:
      return a.action;
  }
}

function renderEvent(ev) {
  switch (ev.kind) {
    case 'exec': {
      let st;
      if (ev.state === 'running') st = status('running…', 'run');
      else if (ev.state === 'failed') st = status('failed', 'bad');
      else if (ev.timedOut) st = status(`time limit · ${seconds(ev.durationMs)}`, 'bad');
      else if (ev.hadErrors || (ev.exitCode !== null && ev.exitCode !== 0)) st = status(`${ev.exitCode !== null && ev.exitCode !== 0 ? `exit ${ev.exitCode}` : 'errors'} · ${seconds(ev.durationMs)}`, 'warn');
      else st = status(`done · ${seconds(ev.durationMs)}`, 'ok');
      const where = [ev.shell && ev.shell.toLowerCase() !== 'main' ? `shell ${ev.shell}` : null, ev.cwd].filter(Boolean).join(' · ');
      return h('article', { class: 'ev' },
        head(ev, 'PowerShell', where, st),
        h('pre', { class: 'cmd', text: ev.cmd }),
        ev.state === 'done' ? (ev.output ? h('pre', { class: ev.hadErrors ? 'err' : '', text: ev.output }) : h('div', { class: 'gone', text: ev.outputDropped ? 'Output no longer kept' : 'No output' })) : null,
        ev.state === 'failed' ? h('div', { class: 'note', text: ev.error }) : null,
        ev.note ? h('div', { class: 'note', text: ev.note }) : null,
        ev.truncated ? h('div', { class: 'note', text: 'The PC cut this output short (over 1,000,000 characters).' }) : null);
    }
    case 'screenshot':
      if (ev.error) return h('article', { class: 'ev' }, head(ev, 'Screenshot', null, status('failed', 'bad')), h('div', { class: 'note', text: ev.error }));
      return h('article', { class: 'ev' },
        head(ev, 'Screenshot', `${ev.width}×${ev.height} at ${coords(ev.x, ev.y)}${ev.imageWidth !== ev.width ? `, sent at ${ev.imageWidth}×${ev.imageHeight}` : ''}`),
        thumb(ev));
    case 'input': {
      let st;
      if (ev.state === 'running') st = status('running…', 'run');
      else if (ev.state === 'failed') st = status('failed', 'bad');
      else if (!ev.ok) st = status(`stopped at action ${ev.done + 1}`, 'warn');
      else st = status('done', 'ok');
      return h('article', { class: 'ev' },
        head(ev, 'Mouse and keyboard', `${ev.actions.length} action${ev.actions.length === 1 ? '' : 's'}`, st),
        h('ol', { class: 'actionlist' }, ev.actions.map((a) => h('li', {}, describeAction(a)))),
        ev.error ? h('div', { class: 'note', text: ev.error }) : null,
        ev.shotError ? h('div', { class: 'note', text: `Screenshot: ${ev.shotError}` }) : null,
        thumb(ev));
    }
    case 'operator':
      return h('article', { class: 'ev minor' }, head(ev, 'Helper connected with the session code', `${ev.via || ''} · ${ev.ip || ''}`));
    case 'denied':
      return h('article', { class: 'ev' }, head(ev, 'Refused', `the PC rejected the session code (${ev.action})`, status('refused', 'bad')));
    case 'reset':
      return h('article', { class: 'ev minor' }, head(ev, 'PowerShell restarted', ev.note));
    case 'shells':
      return h('article', { class: 'ev minor' }, head(ev, 'Listed PowerShell sessions', (ev.shells || []).join(', ')));
    case 'close_shell':
      return h('article', { class: 'ev minor' }, head(ev, ev.closed ? `Closed PowerShell session ${ev.shell}` : `No PowerShell session ${ev.shell} to close`));
    case 'end':
      return h('article', { class: 'ev minor' }, head(ev, 'The helper ended the session'));
    case 'video':
    case 'control':
    case 'file':
    case 'agent':
      return h('article', { class: 'ev minor' }, head(ev, ev.text));
    default:
      return h('article', { class: 'ev minor' }, head(ev, ev.kind));
  }
}

function openImage(id) {
  const box = $('lightbox');
  box.querySelector('img').src = `/admin/image/${id}`;
  box.hidden = false;
}
$('lightbox').addEventListener('click', () => ($('lightbox').hidden = true));
document.addEventListener('keydown', (e) => e.key === 'Escape' && ($('lightbox').hidden = true));
