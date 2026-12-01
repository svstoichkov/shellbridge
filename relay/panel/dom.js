// Small DOM helpers for the panel's modules.

export const $ = (id) => document.getElementById(id);

// The phone layout of panel.css: one column, the live view as wide as the screen.
export const phoneLayout = matchMedia('(max-width: 820px), (pointer: coarse) and (max-height: 500px)');

// Builds an element; strings become text nodes, so nothing a PC sends is ever parsed as HTML.
export function h(tag, props, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k === 'text') el.textContent = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) el.append(c instanceof Node ? c : String(c));
  return el;
}
