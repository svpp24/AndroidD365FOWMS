// Colour schemes (user, 18 Dec 2026; docs/colour-schemes-plan.md): each person picks their own, kept in this browser.
// A is today's look and the default. Only colours change; the values are in styles.css (html[data-scheme=...]).
export const SCHEMES = [
  // [id, name, header, header line, main button, its text]
  ['A', 'Today', '#00203E', '#00A5A4', '#EA6A12', '#FFFFFF'],
  ['L', 'Slate and amber', '#1F2A37', '#F1B434', '#F1B434', '#161616'],
  ['M1', 'Ink and bright orange', '#0B1B33', '#FF7A1A', '#FF7A1A', '#161616'],
  ['M5', 'Ink and lime', '#14181B', '#B7F34D', '#B7F34D', '#161616'],
  ['W1', 'Safety blue', '#00203E', '#0B5CAD', '#0B5CAD', '#FFFFFF'],
  ['W2', 'Microsoft blue', '#0F548C', '#479EF5', '#0F6CBD', '#FFFFFF'],
]
const KEY = 'inventoryHub.colours'

export function savedScheme() {
  let v = null
  try { v = localStorage.getItem(KEY) } catch { /* storage blocked: today's look */ }
  return SCHEMES.some(([id]) => id === v) ? v : 'A'
}

export function applyScheme(id) {
  if (id === 'A') document.documentElement.removeAttribute('data-scheme')
  else document.documentElement.setAttribute('data-scheme', id)
}

export function pickScheme(id) {
  applyScheme(id)
  try { if (id === 'A') localStorage.removeItem(KEY); else localStorage.setItem(KEY, id) } catch { /* only for this visit */ }
}
