/** Line icons in the app's style (stroke, round caps). Only the ones these pages use; the rest are in portal/src/components.jsx. */
export const ICONS = {
  plus: 'M12 5v14M5 12h14',
  home: 'M3 11l9-7 9 7v9H3zM9 20v-6h6v6',
  count: 'M9 4h6v3H9zM6 6h12v15H6zM9 11h6M9 15h6',
  review: 'M9 11l3 3 8-8M20 12v7a2 2 0 01-2 2H6a2 2 0 01-2-2V5a2 2 0 012-2h9',
  log: 'M14 2H6a2 2 0 00-2 2v16a2 2 0 002 2h12a2 2 0 002-2V8zM14 2v6h6M16 13H8M16 17H8',
  badge: 'M3 5h18v14H3zM7 16a3 3 0 016 0M10 12a2 2 0 100-4 2 2 0 000 4M15 9h3M15 13h3',
  menu: 'M3 6h18M3 12h18M3 18h18',
  x: 'M18 6L6 18M6 6l12 12',
  alert: 'M12 9v4M12 17h.01M10.3 3.9L1.8 18a2 2 0 001.7 3h17a2 2 0 001.7-3L13.7 3.9a2 2 0 00-3.4 0z',
}
export function Icon({ name, size = 22 }) {
  return <svg className="icon" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={ICONS[name] || ''} /></svg>
}
