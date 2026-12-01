import { $, h } from './dom.js';
import { state } from './state.js';
import { send } from './connection.js';
import { clearEvents } from './activity.js';
import { renderWatchButton, stopWatching } from './live-view.js';

// The PCs: the list on the left, the selected one's header, and the names the admin gives them.

const shortTime = (iso) => (iso ? new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '');

function sorted() {
  const order = { connected: 0, disconnected: 1, ended: 2 };
  return [...state.sessions.values()].sort((a, b) => order[a.state] - order[b.state] || (b.endedAt || b.connectedAt).localeCompare(a.endedAt || a.connectedAt));
}

function badges(s) {
  const list = [];
  if (s.video.controlled) list.push(h('span', { class: 'badge control', text: 'Controlled' }));
  else if (s.video.state !== 'off') list.push(h('span', { class: 'badge live', text: 'Live' }));
  if (s.helper && s.state === 'connected') list.push(h('span', { class: 'badge helper', text: 'Helper connected' }));
  if (s.busyShells.length || s.screenBusy) list.push(h('span', { class: 'badge busy', text: s.busyShells.length ? `Running (${s.busyShells.join(', ')})` : 'Screen action' }));
  if (s.elevated) list.push(h('span', { class: 'badge admin', text: 'Administrator' }));
  return list;
}

function stateLine(s) {
  if (s.state === 'connected') return `Connected ${shortTime(s.connectedAt)}`;
  if (s.state === 'disconnected') return `Disconnected ${shortTime(s.endedAt)}`;
  return `Session ended ${shortTime(s.endedAt)}`;
}

export function renderList() {
  const list = sorted();
  $('list-empty').hidden = list.length > 0;
  $('list').replaceChildren(
    ...list.map((s) =>
      h('li', {},
        h('button', { type: 'button', 'aria-current': s.key === state.selected ? 'true' : 'false', onclick: () => select(s.key) },
          h('span', { class: 'row1' }, h('span', { class: `dot ${s.state}` }), h('span', { class: 'host', text: s.name || s.host || '?' })),
          h('span', { class: 'sub', text: `${s.name ? `${s.host} · ` : ''}${s.user} · ${stateLine(s)} · ${s.ip}` }),
          badges(s).length ? h('span', { class: 'badges' }, badges(s)) : null)))
  );
}

export function select(key) {
  if (state.watching && state.watching !== key) stopWatching();
  if (key !== state.selected) closeRename();
  state.selected = key;
  state.selectedPc = (key && state.sessions.get(key)?.pcKey) || null;
  clearEvents();
  renderList();
  $('placeholder').hidden = Boolean(key);
  $('session').hidden = !key;
  if (!key) return;
  renderHead();
  send({ t: 'subscribe', key });
}

export function renderHead() {
  const s = state.sessions.get(state.selected);
  if (!s) return;
  $('s-dot').className = `dot ${s.state}`;
  $('s-host').textContent = s.name || s.host || '?';
  $('s-meta').textContent = [s.name ? s.host : null, s.user, s.os, s.ps && `PowerShell ${s.ps}`, `shellbridge ${s.agent}`, s.ip].filter(Boolean).join(' · ');
  const parts = [stateLine(s)];
  if (s.state === 'connected') parts.push(`last heard from ${shortTime(s.lastSeen)}`);
  if (s.state === 'disconnected') parts.push('the window was closed or the connection was lost');
  if (s.operatorAt) parts.push(`helper's last request ${shortTime(s.operatorAt)}`);
  $('s-state').textContent = parts.join(' · ');
  $('s-badges').replaceChildren(...badges(s));
  renderWatchButton();
}

/** A name of the admin's own for the selected PC; empty gives it back its computer name. */
function openRename() {
  const s = state.sessions.get(state.selected);
  if (!s) return;
  $('rename-input').value = s.name || s.host || '';
  $('rename-input').placeholder = s.host ? `${s.host} (the computer name)` : '';
  $('s-title').hidden = true;
  $('rename-form').hidden = false;
  $('rename-input').select();
}

function closeRename() {
  $('rename-form').hidden = true;
  $('s-title').hidden = false;
}

$('rename').addEventListener('click', openRename);
$('rename-cancel').addEventListener('click', closeRename);
$('rename-input').addEventListener('keydown', (e) => e.key === 'Escape' && closeRename());
$('rename-form').addEventListener('submit', (e) => {
  e.preventDefault();
  send({ t: 'rename', key: state.selected, name: $('rename-input').value });
  closeRename();
});
