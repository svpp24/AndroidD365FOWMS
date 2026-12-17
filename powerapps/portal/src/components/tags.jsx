import { COUNT_STATE } from '../labels.js'

export function Pill({ s, map = COUNT_STATE }) {
  const [label, cls] = map[s] || [s, 'grey']
  return <span className={`st ${cls}`}>{label}</span>
}
export const Chip = ({ children }) => <span className="chip o">{children}</span>

/** Count rounds as chips (user, 3 Dec 2026): the first count is "Count" (blue), then "Recount (1)", "Recount (2)"... (violet). i = 0-based round. */
export const roundName = (i) => (i <= 0 ? 'Count' : `Recount (${i})`)
export const Round = ({ i }) => <span className={`st ${i <= 0 ? 'navy' : 'violet'}`}>{roundName(i)}</span>
/** A location as an outlined mono tag; blank shows "No location". */
export const LocTag = ({ loc }) => (loc ? <span className="st loc">{loc}</span> : <span className="st amber">No location</span>)
/** "n of max recounts": grey, amber at the last one, red at the limit. */
export function RecountsUsed({ used, max }) {
  if (!max) return null
  return <span className={`st ${used >= max ? 'red' : used >= max - 1 ? 'amber' : 'grey'}`}>{used} of {max} recounts</span>
}
/** Over / Short / Matches for a variance; null shows nothing. */
export function VarianceTag({ v }) {
  if (v === null || v === undefined) return null
  return v > 0 ? <span className="st green">Over</span> : v < 0 ? <span className="st red">Short</span> : <span className="st grey">Matches</span>
}
