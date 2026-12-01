// shellbridge relay. The portable agent (shellbridge.exe) connects out to /agent over
// WebSocket while the person at the PC has a session started. The operator runs
// PowerShell on it and sees and controls its screen through /api, but only with the
// session code shown in that PC's window (header X-Shellbridge-Code); the agent checks
// the code again on every request. The relay finds a session by a hash of its code and never
// lists or logs codes. It is still trusted: it sees each code in the operator's requests and
// every command, output and screenshot (see README, Security model).
// With ADMIN_TOKEN set it also serves the admin panel (/admin): the connected PCs, each
// session's commands, outputs, screenshots and input as they happen (kept in memory only),
// and a live view of a PC's screen. The live view needs the session code like everything else
// that touches a PC: the relay keeps a code in memory once the agent has accepted it.
// It also serves the download page (/, /downloads.json) and the downloads themselves.
// Expose only those and /agent publicly; keep /api and /admin private (see README).
//
// This file starts the relay: the HTTP server, its routes and WebSocket upgrades, the timers and the shutdown. The
// parts are in src/: config.mjs (settings and limits), util.mjs (shared helpers), agents.mjs (the agents' socket),
// sessions.mjs (their sessions and requests), api.mjs (the operator API), downloads.mjs (the download page and
// files), and the admin panel: admin-http.mjs (its page and HTTP routes), admin-auth.mjs (signing in), panels.mjs
// and panel-socket.mjs (its WebSocket), records.mjs (what it shows of each PC), session-records.mjs (sessions joining
// and leaving records), live-view.mjs (the live view) and control.mjs (live control).
import http from 'node:http';
import { VERSION, PORT, ADMIN_TOKEN, PING_MS, RATE_TICK_MS } from './src/config.mjs';
import { log, json, refuseUpgrade } from './src/util.mjs';
import { upgradeAgent, pingAgents, closeAgents } from './src/agents.mjs';
import { handleApi } from './src/api.mjs';
import { servePage, downloads, downloadAt, downloadUrls, serveDownload } from './src/downloads.mjs';
import { handleAdmin } from './src/admin-http.mjs';
import { upgradePanel } from './src/panel-socket.mjs';
import { pingPanels, closePanels } from './src/panels.mjs';
import { pruneRecords } from './src/records.mjs';
import { rateTicks } from './src/live-view.mjs';

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://relay');
  try {
    const read = req.method === 'GET' || req.method === 'HEAD';
    if (url.pathname === '/healthz') return json(res, 200, { ok: true, version: VERSION });
    if (url.pathname === '/' && read) return servePage(req, res);
    if (url.pathname === '/downloads.json' && read) return json(res, 200, { version: VERSION, downloads: downloads() });
    const download = downloadAt(url.pathname);
    if (download && read) return serveDownload(req, res, download);
    if (url.pathname.startsWith('/api/')) return await handleApi(req, res, url);
    if (url.pathname === '/admin' || url.pathname.startsWith('/admin/')) return await handleAdmin(req, res, url);
    return json(res, 404, { error: 'not found' });
  } catch (e) {
    log('error', req.method, url.pathname, e.message);
    if (!res.headersSent) json(res, 500, { error: 'internal error' });
  }
});

server.on('upgrade', (req, socket, head) => {
  const url = new URL(req.url, 'http://relay');
  if (url.pathname === '/admin/ws') upgradePanel(req, socket, head);
  else if (url.pathname === '/agent') upgradeAgent(req, socket, head);
  else refuseUpgrade(socket);
});

// Agents and panels that missed a ping are dropped, and records whose time is up go.
setInterval(() => {
  pingAgents();
  pingPanels();
  pruneRecords();
}, PING_MS).unref();

// Auto, the viewers' side: the bitrate each live view's viewers can take.
setInterval(rateTicks, RATE_TICK_MS).unref();

server.listen(PORT, () => {
  log(`shellbridge relay ${VERSION} listening on :${PORT}, downloads: ${downloadUrls().join(', ') || 'none'}, admin panel: ${ADMIN_TOKEN ? 'on' : 'off'}`);
  downloads(); // logs a warning now if a download does not match this version
});

for (const sig of ['SIGTERM', 'SIGINT']) {
  process.on(sig, () => {
    closeAgents(1001, 'relay restarting');
    closePanels(1001, 'relay restarting');
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 3000).unref();
  });
}
