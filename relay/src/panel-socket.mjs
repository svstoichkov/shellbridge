// The admin panel's WebSocket (/admin/ws): who may open it (a sign-in cookie, from a page of this site), the hello a
// panel gets, and what a panel sends: which record it shows, the live view, control, and names for PCs.
import { ADMIN_TOKEN, VERSION, VIDEO_PRESETS, CUSTOM_LIMITS } from './config.mjs';
import { log, clientIp, refuseUpgrade } from './util.mjs';
import { adminSignIn, sameOrigin } from './admin-auth.mjs';
import { acceptPanel } from './panels.mjs';
import { summaries, subscribe, renamePc } from './records.mjs';
import { watch, unwatch, got, refresh } from './live-view.mjs';
import { control } from './control.mjs';

/** An upgrade to /admin/ws: the admin panel, with its sign-in cookie, from a page of this site. */
export function upgradePanel(req, socket, head) {
  if (!ADMIN_TOKEN || !adminSignIn(req) || !req.headers.origin || !sameOrigin(req)) return refuseUpgrade(socket);
  acceptPanel(req, socket, head, onPanel);
}

function onPanel(a, req) {
  a.ip = clientIp(req);
  const signIn = adminSignIn(req);
  a.signInId = signIn.id;
  a.signInExpires = signIn.expires;
  a.subscribed = null;
  a.watching = null;
  a.send(JSON.stringify({ t: 'hello', version: VERSION, panel: a.pid, presets: VIDEO_PRESETS, customLimits: CUSTOM_LIMITS, sessions: summaries() }));
  a.on('message', (data, isBinary) => {
    if (isBinary) return;
    let msg;
    try {
      msg = JSON.parse(data.toString('utf8'));
    } catch {
      return;
    }
    if (msg.t === 'subscribe') {
      subscribe(a, msg.key);
    } else if (msg.t === 'watch') {
      watch(a, msg).catch((e) => log('live view error', e.message));
    } else if (msg.t === 'unwatch') {
      unwatch(a);
    } else if (msg.t === 'control') {
      control(a, msg);
    } else if (msg.t === 'rename') {
      renamePc(msg.key, msg.name);
    } else if (msg.t === 'got') {
      got(a, msg);
    } else if (msg.t === 'refresh') {
      // The panel lost track of the picture (a decoding error): a whole one, please.
      refresh(a, msg);
    }
  });
  a.on('close', () => unwatch(a));
  a.on('error', () => {});
}
