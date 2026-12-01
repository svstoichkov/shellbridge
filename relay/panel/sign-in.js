import { $ } from './dom.js';
import { connect, disconnect } from './connection.js';

// Signing in: the relay keeps the sign-in in an HttpOnly cookie, so the page asks /admin/me whether it has one.

export async function start() {
  const r = await fetch('/admin/me', { cache: 'no-store' }).catch(() => null);
  if (r && r.ok) showApp();
  else showLogin();
}

export function showLogin(message) {
  disconnect();
  $('app').hidden = true;
  $('login').hidden = false;
  $('login-error').textContent = message || '';
  $('password').focus();
}

$('login-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  $('login-error').textContent = '';
  const r = await fetch('/admin/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ password: $('password').value }) }).catch(() => null);
  if (r && r.status === 204) {
    $('password').value = '';
    showApp();
    return;
  }
  const body = r ? await r.json().catch(() => ({})) : {};
  $('login-error').textContent = body.error || 'Could not reach the relay';
});

$('logout').addEventListener('click', async () => {
  await fetch('/admin/logout', { method: 'POST' }).catch(() => {});
  showLogin();
});

function showApp() {
  $('login').hidden = true;
  $('app').hidden = false;
  connect();
}
