// The download page (/), /downloads.json, which agents read for updates, and the downloads themselves: each file's
// version from its version resource, its SHA-256 and the update signature next to it.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { VERSION, EXE_PATH } from './config.mjs';
import { log, json } from './util.mjs';

// What the download page at / lists; each file is also served at /<file name>.
// Another platform (an Android APK, say) is one more entry here.
const DOWNLOADS = [
  { platform: 'Windows', detail: 'Windows 10 and 11, 64-bit', path: EXE_PATH },
].filter((d) => d.path);
const DOWNLOAD_BY_URL = new Map(DOWNLOADS.map((d) => ['/' + path.basename(d.path), d]));
const fileInfoCache = new Map();

/** The download served at this path, if any. */
export function downloadAt(pathname) {
  return DOWNLOAD_BY_URL.get(pathname);
}

/** The paths the downloads are served at. */
export function downloadUrls() {
  return [...DOWNLOAD_BY_URL.keys()];
}

export function serveDownload(req, res, d) {
  fs.stat(d.path, (err, st) => {
    if (err || !st.isFile()) return json(res, 404, { error: 'not found' });
    const type = d.path.toLowerCase().endsWith('.apk') ? 'application/vnd.android.package-archive' : 'application/vnd.microsoft.portable-executable';
    res.writeHead(200, {
      'Content-Type': type,
      'Content-Length': st.size,
      'Content-Disposition': `attachment; filename="${path.basename(d.path)}"`,
      'Cache-Control': 'no-cache',
      'Last-Modified': st.mtime.toUTCString(),
    });
    if (req.method === 'HEAD') return res.end();
    fs.createReadStream(d.path).pipe(res);
  });
}

/**
 * A Windows exe's version from its version resource: ProductVersion without the "+commit" suffix. The last
 * match, because resources follow code and data, where the name may also occur as a string.
 */
function peVersion(buf) {
  const read = (key) => {
    const k = Buffer.from(key + '\0', 'utf16le');
    const i = buf.lastIndexOf(k);
    if (i < 0) return null;
    let j = i + k.length;
    while (j + 1 < buf.length && buf.readUInt16LE(j) === 0) j += 2; // padding before the value
    let out = '';
    for (; j + 1 < buf.length && out.length < 64; j += 2) {
      const c = buf.readUInt16LE(j);
      if (!c) break;
      out += String.fromCharCode(c);
    }
    return out || null;
  };
  const product = read('ProductVersion');
  if (product) return product.split('+')[0];
  const file = read('FileVersion');
  return file ? file.replace(/(\.0)+$/, '') : null;
}

/**
 * The update signature next to a download (<file>.sig: base64 ECDSA P-256 SHA-256 signature of the file,
 * written by agent/sign.ps1), or null. Agents built with an update key install a new version only with it.
 */
function readSignature(file) {
  try {
    const sig = fs.readFileSync(`${file}.sig`, 'utf8').trim();
    return /^[A-Za-z0-9+/]{40,200}={0,2}$/.test(sig) ? sig : null;
  } catch {
    return null;
  }
}

function mtimeOf(file) {
  try {
    return fs.statSync(file).mtimeMs;
  } catch {
    return 0;
  }
}

/** Name, size, version, SHA-256 and update signature of a download, recomputed only when the file or its signature changes. */
function downloadInfo(d) {
  let st;
  try {
    st = fs.statSync(d.path);
  } catch {
    return null;
  }
  if (!st.isFile()) return null;
  const sigMtime = mtimeOf(`${d.path}.sig`);
  const cached = fileInfoCache.get(d.path);
  if (cached && cached.mtimeMs === st.mtimeMs && cached.sigMtime === sigMtime) return cached.info;
  const buf = fs.readFileSync(d.path);
  const version = d.path.toLowerCase().endsWith('.exe') ? peVersion(buf) : null;
  const info = {
    platform: d.platform,
    detail: d.detail,
    file: path.basename(d.path),
    url: '/' + path.basename(d.path),
    version,
    current: version === VERSION,
    size: st.size,
    modified: st.mtime.toISOString(),
    sha256: crypto.createHash('sha256').update(buf).digest('hex'),
    signature: readSignature(d.path),
  };
  if (version && version !== VERSION) log(`warning: ${info.file} is version ${version}, the relay ${VERSION}; it will be refused until it is rebuilt`);
  fileInfoCache.set(d.path, { mtimeMs: st.mtimeMs, sigMtime, info });
  return info;
}

export function downloads() {
  return DOWNLOADS.map(downloadInfo).filter(Boolean);
}

function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
}

function formatSize(bytes) {
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

// The app icon: a blue rounded square with a white >_ prompt.
const LOGO_SVG =
  '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1">' +
  '<stop offset="0" stop-color="#3B82F6"/><stop offset="1" stop-color="#1D4ED8"/></linearGradient></defs>' +
  '<rect x="2.5" y="2.5" width="59" height="59" rx="14" fill="url(#g)"/>' +
  '<path d="M17.3 19.2 30.7 32 17.3 44.8M35.8 44.2h11.6" fill="none" stroke="#fff" stroke-width="5.4" stroke-linecap="round" stroke-linejoin="round"/></svg>';

function renderPage() {
  const items = downloads();
  const cards = items.length
    ? items
        .map((d) => {
          const stale = d.version && !d.current
            ? `<p class="stale">This file is version ${escapeHtml(d.version)}, but the server needs ${escapeHtml(VERSION)}. Ask your helper to update it.</p>`
            : '';
          return `<section class="card">
      <div class="info">
        <h2>${escapeHtml(d.platform)}</h2>
        <p class="meta"><span>Version <strong>${escapeHtml(d.version || 'unknown')}</strong></span> · <span>${escapeHtml(formatSize(d.size))}</span> · <span>${escapeHtml(d.detail)}</span></p>
        ${stale}
      </div>
      <a class="button" href="${escapeHtml(d.url)}" download>Download</a>
    </section>`;
        })
        .join('\n    ')
    : '<section class="card"><p class="meta">Nothing to download yet.</p></section>';
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>shellbridge download</title>
<link rel="icon" href="data:image/svg+xml,${encodeURIComponent(LOGO_SVG)}">
<style>
  :root { color-scheme: light dark; --bg: #f4f5f7; --card: #ffffff; --text: #1a1a1a; --muted: #5f6368; --line: #e2e4e8; --accent: #2563eb; --accent-hover: #1d4ed8; --warn: #9d5d00; }
  @media (prefers-color-scheme: dark) { :root { --bg: #111317; --card: #1b1e24; --text: #ececec; --muted: #9aa0a6; --line: #2c3038; --accent: #3b82f6; --accent-hover: #60a5fa; --warn: #f0b45a; } }
  * { box-sizing: border-box; }
  body { margin: 0; background: var(--bg); color: var(--text); font: 16px/1.5 "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, sans-serif; }
  main { max-width: 560px; margin: 0 auto; padding: 64px 16px 48px; }
  header { display: flex; align-items: center; gap: 14px; margin-bottom: 28px; }
  header svg { width: 52px; height: 52px; flex: none; }
  h1 { margin: 0; font-size: 26px; font-weight: 600; letter-spacing: -0.01em; }
  header p { margin: 0; color: var(--muted); }
  .card { display: flex; align-items: center; gap: 16px; flex-wrap: wrap; background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 20px; margin-bottom: 12px; }
  .info { flex: 1 1 260px; min-width: 0; }
  h2 { margin: 0; font-size: 18px; font-weight: 600; }
  .meta { margin: 2px 0 0; color: var(--muted); font-size: 14px; font-variant-numeric: tabular-nums; }
  .meta strong { color: var(--text); font-weight: 600; }
  .meta span { white-space: nowrap; }
  .stale { margin: 8px 0 0; color: var(--warn); font-size: 14px; }
  .button { background: var(--accent); color: #fff; text-decoration: none; font-weight: 600; padding: 10px 20px; border-radius: 8px; white-space: nowrap; }
  .button:hover { background: var(--accent-hover); }
  .button:focus-visible { outline: 3px solid var(--accent); outline-offset: 3px; }
  .hint { margin: 16px 2px 0; color: var(--muted); font-size: 14px; }
  footer { margin-top: 48px; color: var(--muted); font-size: 13px; }
  footer a { color: inherit; }
</style>
</head>
<body>
<main>
  <header>
    ${LOGO_SVG}
    <div><h1>shellbridge</h1><p>Remote support</p></div>
  </header>
  ${cards}
  <p class="hint">Run it, press <strong>Start session</strong> and give the session code to your helper.</p>
  <footer>shellbridge ${escapeHtml(VERSION)} · <a href="https://github.com/svstoichkov/shellbridge">source code</a></footer>
</main>
</body>
</html>
`;
}

const PAGE_HEADERS = {
  'Content-Type': 'text/html; charset=utf-8',
  'Cache-Control': 'no-cache',
  'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
};

/** The download page at /. */
export function servePage(req, res) {
  res.writeHead(200, PAGE_HEADERS);
  return res.end(req.method === 'HEAD' ? undefined : renderPage());
}
