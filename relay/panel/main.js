import { $ } from './dom.js';
import { state } from './state.js';
import { initConnection, send } from './connection.js';
import { showLogin, start } from './sign-in.js';
import { renderHead, renderList, select } from './pcs.js';
import { renderEvents, upsertEvent } from './activity.js';
import { checkH264, onFrame } from './decoder.js';
import { initControl } from './control.js';
import { endKeyboard, onTextFocus } from './phone-keyboard.js';
import { onVideo, renderVideo, sendWatch } from './live-view.js';
import { endClipboard, onClipboard } from './clipboard.js';

// The admin panel's entry: wires the modules together and hands each of the relay's messages to the one it concerns.

function onMessage(msg) {
  switch (msg.t) {
    case 'hello':
      $('version').textContent = `shellbridge ${msg.version}`;
      state.panelId = msg.panel;
      state.sessions = new Map(msg.sessions.map((s) => [s.key, s]));
      if (state.selected && !state.sessions.has(state.selected) && state.selectedPc) {
        // The relay restarted: the same PC under its new key, and its live view again if it was on.
        const list = [...state.sessions.values()].filter((s) => s.pcKey === state.selectedPc);
        const same = list.find((s) => s.state === 'connected') || list[0];
        if (same) {
          if (state.watching === state.selected) state.watching = same.key;
          state.selected = same.key;
        }
      }
      renderList();
      if (state.selected && state.sessions.has(state.selected)) {
        send({ t: 'subscribe', key: state.selected });
        renderHead();
        if (state.watching === state.selected) {
          state.video.tried = null;
          sendWatch();
        }
      } else if (state.selected) {
        select(null);
      }
      break;
    case 'session':
      state.sessions.set(msg.session.key, msg.session);
      renderList();
      if (msg.session.key === state.selected) renderHead();
      break;
    case 'gone':
      state.sessions.delete(msg.key);
      renderList();
      // A PC's extra entry joined its other one (msg.to): show that.
      if (msg.key === state.selected) select(msg.to && state.sessions.has(msg.to) ? msg.to : null);
      break;
    case 'events':
      if (msg.key === state.selected) renderEvents(msg.events);
      break;
    case 'event':
      if (msg.key === state.selected) upsertEvent(msg.event);
      break;
    case 'text_focus':
      onTextFocus(msg);
      break;
    case 'clipboard':
      onClipboard(msg);
      break;
    case 'video':
      if (msg.key === state.watching) onVideo(msg);
      break;
  }
}

initConnection({ onMessage, onFrame, onSignedOut: showLogin });
initControl({
  onEnd: () => {
    endKeyboard();
    endClipboard();
  },
  onChange: renderVideo,
});

// Live view is offered once it is known whether this browser can decode its video.
checkH264().then(() => {
  renderVideo();
  renderHead();
});

start();
