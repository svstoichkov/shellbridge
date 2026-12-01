// Signing in to the admin panel: the password (ADMIN_TOKEN), with at most MAX_LOGIN_FAILURES wrong ones a minute, gives
// a signed cookie that the panel's routes and WebSocket require; the relay keeps no sign-ins of its own.
import crypto from 'node:crypto';
import { ADMIN_TOKEN, ADMIN_SESSION_MS, MAX_LOGIN_FAILURES, adminKey } from './config.mjs';
import { log, json, readBody, sameSecret, sha256, clientIp } from './util.mjs';
import { closePanels } from './panels.mjs';

const ADMIN_COOKIE = 'shellbridge_admin';
const COOKIE_KEY = adminKey('admin cookie');
const loginFailures = [];

/**
 * A sign-in cookie: its expiry and a random part, signed (HMAC-SHA256 with a key derived from ADMIN_TOKEN). The relay
 * keeps nothing, so a sign-in lasts through a restart; changing ADMIN_TOKEN ends them all.
 */
function adminCookie(expires) {
  const body = `${expires.toString(36)}.${crypto.randomBytes(16).toString('base64url')}`;
  return `${body}.${crypto.createHmac('sha256', COOKIE_KEY).update(body).digest('base64url')}`;
}

/** The request's sign-in, when its cookie's signature holds and it has not expired: {id (to find its panels), expires}. */
export function adminSignIn(req) {
  const m = new RegExp(`(?:^|;\\s*)${ADMIN_COOKIE}=([0-9a-z]{1,12})\\.([A-Za-z0-9_-]{22})\\.([A-Za-z0-9_-]{43})(?:;|$)`).exec(req.headers.cookie || '');
  if (!m || !COOKIE_KEY) return null;
  // Compared as text: base64url's last character has bits that decoding ignores, so only the exact cookie counts.
  const mac = Buffer.from(crypto.createHmac('sha256', COOKIE_KEY).update(`${m[1]}.${m[2]}`).digest('base64url'));
  const given = Buffer.from(m[3]);
  if (given.length !== mac.length || !crypto.timingSafeEqual(given, mac)) return null;
  const expires = parseInt(m[1], 36);
  if (!(expires > Date.now() && expires <= Date.now() + ADMIN_SESSION_MS)) return null;
  return { id: sha256(m[2]), expires };
}

/** The request came from a page of this site: its Origin, when sent, names the host it was sent to. */
export function sameOrigin(req) {
  const origin = req.headers.origin;
  if (!origin) return true;
  try {
    return new URL(origin).host === req.headers.host;
  } catch {
    return false;
  }
}

function tooManyLogins() {
  const cutoff = Date.now() - 60_000;
  while (loginFailures.length && loginFailures[0] < cutoff) loginFailures.shift();
  return loginFailures.length >= MAX_LOGIN_FAILURES;
}

/** POST /admin/login {password}: the sign-in cookie for the right password. */
export async function login(req, res) {
  if (!sameOrigin(req)) return json(res, 403, { error: 'cross-site request' });
  if (tooManyLogins()) return json(res, 429, { error: 'Too many wrong passwords; wait a minute' });
  let password = '';
  try {
    password = String(JSON.parse(await readBody(req, 4096)).password || '');
  } catch {
    return json(res, 400, { error: 'the body must be JSON with a password' });
  }
  if (!password || !sameSecret(password, ADMIN_TOKEN)) {
    loginFailures.push(Date.now());
    log('wrong admin password', clientIp(req));
    return json(res, 403, { error: 'Wrong password' });
  }
  const token = adminCookie(Date.now() + ADMIN_SESSION_MS);
  log('admin signed in', clientIp(req));
  res.writeHead(204, {
    'Set-Cookie': `${ADMIN_COOKIE}=${token}; Path=/admin; Max-Age=${ADMIN_SESSION_MS / 1000}; HttpOnly; Secure; SameSite=Strict`,
    'Cache-Control': 'no-store',
  });
  return res.end();
}

/** POST /admin/logout: signs this browser out. */
export function logout(req, res) {
  if (!sameOrigin(req)) return json(res, 403, { error: 'cross-site request' });
  // The cookie goes from this browser and its panels close; nothing is kept that would end a copy of it sooner.
  const signIn = adminSignIn(req);
  if (signIn) closePanels(4401, 'signed out', (a) => a.signInId === signIn.id);
  res.writeHead(204, { 'Set-Cookie': `${ADMIN_COOKIE}=; Path=/admin; Max-Age=0; HttpOnly; Secure; SameSite=Strict`, 'Cache-Control': 'no-store' });
  return res.end();
}
