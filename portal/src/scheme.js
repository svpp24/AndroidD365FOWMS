// Colour schemes (user, 18 Dec 2026; docs/colour-schemes-plan.md): each person picks their own, kept in this browser.
// A is today's look and the default. Only colours change; the values are in styles.css (html[data-scheme=...]).
export const SCHEMES = [
  // [id, name, what it is like, header, header line, main button, its text, links] (names: user, 18 Dec 2026)
  ['A', 'Harbour', 'Navy, teal and orange: the colours both apps use now', '#00203E', '#00A5A4', '#EA6A12', '#FFFFFF', '#1E3A8A'],
  ['L', 'Amber', 'Black text on amber, like warehouse signs', '#1F2A37', '#F1B434', '#F1B434', '#161616', '#1F4E79'],
  ['LN', 'Amber navy', 'Your navy with amber', '#00203E', '#FFC233', '#FFC233', '#161616', '#1E3A8A'],
  ['M1', 'Ember', 'Deep navy and bright orange, easier to read', '#0B1B33', '#FF7A1A', '#FF7A1A', '#161616', '#1D4ED8'],
  ['M1T', 'Ember teal', 'Deep navy, your teal line and bright orange', '#0B1B33', '#14B8A6', '#FF7A1A', '#161616', '#0F5E73'],
  ['M5', 'Citrus', 'Near-black and lime, bold and modern', '#14181B', '#B7F34D', '#B7F34D', '#161616', '#14181B'],
  ['M5N', 'Citrus navy', 'Your navy with lime', '#00203E', '#B7F34D', '#B7F34D', '#161616', '#1E3A8A'],
  ['W1', 'Ocean', 'Navy and blue, warning colours kept for problems', '#00203E', '#0B5CAD', '#0B5CAD', '#FFFFFF', '#0B5CAD'],
  ['W2', 'Sky', 'Light blues, calm and familiar', '#0F548C', '#479EF5', '#0F6CBD', '#FFFFFF', '#115EA3'],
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
