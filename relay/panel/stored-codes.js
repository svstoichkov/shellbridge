// Session codes typed into the panel are kept in this browser by PC (`pcKey`, the same after a relay restart, which
// forgets the codes the relay knew), and sent again when the relay asks for the code. One the PC refuses is dropped.
const CODES = 'shellbridge.codes';

export function storedCodes() {
  try {
    const c = JSON.parse(localStorage.getItem(CODES) || '{}');
    return c && typeof c === 'object' ? c : {};
  } catch {
    return {};
  }
}

export function storeCode(pc, code) {
  if (!pc) return;
  const c = storedCodes();
  if (code) c[pc] = code;
  else delete c[pc];
  try {
    localStorage.setItem(CODES, JSON.stringify(c));
  } catch {
    // not remembered
  }
}
