// The admin panel over HTTP (/admin): its page and the scripts and stylesheets it loads (relay/panel/, read once at
// start-up), signing in and out, and the screenshots kept in its records. Its WebSocket is in panel-socket.mjs.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { ADMIN_TOKEN, VERSION } from './config.mjs';
import { json } from './util.mjs';
import { adminSignIn, sameOrigin, login, logout } from './admin-auth.mjs';
import { upload, download } from './files.mjs';
import { findImage } from './records.mjs';

const PANEL_DIR = fileURLToPath(new URL('../panel/', import.meta.url));
const FILE_TYPES = { '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8' };
const PANEL = ADMIN_TOKEN ? loadPanel() : null;

/**
 * The panel's files, flat in relay/panel/: index.html, the page, and the files it loads (served at /admin/app/<file>).
 * The page must have exactly one script tag, written `<script `, which gets each response's nonce; the modules it
 * imports run with that nonce too. Without a page like that the relay does not start.
 */
function loadPanel() {
  const fail = (message) => {
    console.error(message);
    process.exit(1);
  };
  const index = path.join(PANEL_DIR, 'index.html');
  let page;
  try {
    page = fs.readFileSync(index, 'utf8');
  } catch (e) {
    fail(`the admin panel's page cannot be read (${e.message}); with ADMIN_TOKEN set the relay needs it`);
  }
  const tags = (page.match(/<script\b/gi) || []).length;
  const written = page.split('<script ').length - 1;
  if (tags !== 1 || written !== 1) {
    fail(`${index} must contain exactly one script tag, written "<script " (it gets each response's nonce); it has ${tags}, ${written} written that way`);
  }
  const files = new Map();
  for (const entry of fs.readdirSync(PANEL_DIR, { withFileTypes: true })) {
    if (entry.isFile() && entry.name !== 'index.html') files.set(entry.name, fs.readFileSync(path.join(PANEL_DIR, entry.name)));
  }
  return { page, files };
}

/** The panel's page; its script runs only with this response's nonce, and the modules it imports with it. */
function servePage(req, res) {
  const nonce = crypto.randomBytes(16).toString('base64');
  res.writeHead(200, {
    'Content-Type': 'text/html; charset=utf-8',
    'Cache-Control': 'no-store',
    'Content-Security-Policy': `default-src 'none'; script-src 'nonce-${nonce}'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`,
    'X-Content-Type-Options': 'nosniff',
    'Referrer-Policy': 'no-referrer',
  });
  return res.end(req.method === 'HEAD' ? undefined : PANEL.page.replace('<script ', `<script nonce="${nonce}" `));
}

/** One of the page's scripts or stylesheets; like the page, it needs no sign-in. */
function serveFile(req, res, name) {
  const body = /^[a-z0-9-]+\.(js|css)$/.test(name) ? PANEL.files.get(name) : undefined;
  if (body === undefined) return json(res, 404, { error: 'not found' });
  res.writeHead(200, {
    'Content-Type': FILE_TYPES[path.extname(name)],
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'Referrer-Policy': 'no-referrer',
  });
  return res.end(req.method === 'HEAD' ? undefined : body);
}

export async function handleAdmin(req, res, url) {
  if (!ADMIN_TOKEN) return json(res, 404, { error: 'not found' });
  const path_ = url.pathname.replace(/\/+$/, '') || '/';
  const read = req.method === 'GET' || req.method === 'HEAD';

  if (path_ === '/admin' && read) return servePage(req, res);
  if (path_.startsWith('/admin/app/') && read) return serveFile(req, res, path_.slice('/admin/app/'.length));
  if (path_ === '/admin/login' && req.method === 'POST') return await login(req, res);
  if (path_ === '/admin/logout' && req.method === 'POST') return logout(req, res);

  if (!adminSignIn(req)) return json(res, 401, { error: 'sign in first' });

  if (path_ === '/admin/me' && read) return json(res, 200, { version: VERSION });

  // Files to and from the PC a panel controls (files.mjs): its panel id, the record's key, and for a download the copy and the file's place in it.
  const put = /^\/admin\/files\/([\w-]{1,64})\/([\w-]{1,64})$/.exec(path_);
  if (put && req.method === 'POST') {
    if (!req.headers.origin || !sameOrigin(req)) return json(res, 403, { error: 'not from this site' });
    return await upload(req, res, put[1], put[2], url);
  }
  const get = /^\/admin\/files\/([\w-]{1,64})\/([\w-]{1,64})\/(\d{1,10})\/(\d{1,4})$/.exec(path_);
  if (get && req.method === 'GET') return await download(req, res, get[1], get[2], Number(get[3]), Number(get[4]));
  const img = /^\/admin\/image\/(\d{1,12})$/.exec(path_);
  if (img && read) {
    const png = findImage(Number(img[1]));
    if (!png) return json(res, 404, { error: 'that screenshot is no longer kept' });
    res.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': png.length, 'Cache-Control': 'private, max-age=86400', 'X-Content-Type-Options': 'nosniff' });
    return res.end(req.method === 'HEAD' ? undefined : png);
  }
  return json(res, 404, { error: 'not found' });
}
