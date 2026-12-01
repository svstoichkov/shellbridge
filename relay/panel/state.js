import { loadCustom } from './quality.js';

// What more than one module reads: the PCs the relay reported, the one selected, and the live view this page asked
// for. Each module keeps the rest of its state to itself.
export const state = {
  panelId: null, // this page's id with the relay (hello), for file transfers over HTTP
  sessions: new Map(),
  selected: null,
  selectedPc: null, // its pcKey, to find the same PC after a relay restart (its entries get new keys)
  // the live view this page asked for
  watching: null, // session key
  video: { state: 'off', stream: 0, preset: 'auto', monitor: 0, monitors: [], error: null, blocked: false, needCode: false, custom: loadCustom() },
};
