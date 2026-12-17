/**
 * Bins on the counts grid (user, 4 Dec 2026: "D8 · Ring in a pill"): a small ring split by bin state, done of all
 * in one pill, and a badge only for bins being counted now or sent back for a recount.
 */
const RING = [['done', 'var(--green)'], ['empty', 'var(--accent)'], ['recount', '#8a3ffc'], ['counting', '#0f62fe']]
export function BinRing({ c }) {
  const b = c.binCounts || {}
  const total = b.total || 0
  const n = { done: (b.counted || 0) + (b.accepted || 0), empty: b.empty || 0, recount: b.recount || 0, counting: b.counting || 0 }
  const done = n.done + n.empty
  const r = 5.5, len = 2 * Math.PI * r
  let at = 0
  const arcs = total ? RING.filter(([k]) => n[k]).map(([k, col]) => {
    const l = (len * n[k]) / total
    const el = <circle key={k} r={r} cx="7" cy="7" fill="none" stroke={col} strokeWidth="3" strokeDasharray={`${l} ${len - l}`} strokeDashoffset={-at} />
    at += l
    return el
  }) : []
  const say = [`${done} of ${total} ${c.noBins ? 'locations' : 'bins'} counted`, n.counting && `${n.counting} being counted now`, n.recount && `${n.recount} sent back for a recount`, b.deleted && `${b.deleted} deleted`].filter(Boolean).join(', ')
  return (<span className="binring" title={say} aria-label={say}>
    <span className="pill"><svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true"><circle r={r} cx="7" cy="7" fill="none" stroke="var(--line)" strokeWidth="3" />{arcs}</svg><b>{done}/{total}</b></span>
    {n.counting > 0 && <span className="bdg counting">{n.counting}</span>}
    {n.recount > 0 && <span className="bdg recount">{n.recount}</span>}
  </span>)
}
