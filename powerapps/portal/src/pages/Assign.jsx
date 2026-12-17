import { useState } from 'react'
import { api } from '../data/api.js'
import { Loaded, LocTag } from '../components/index.js'
import { useLoad } from '../hooks.js'

/** "T01 · Aisha Khan", or the ID alone when there is no name of its own. */
export const counterName = (u) => (u.name && u.name.toUpperCase() !== u.userId.toUpperCase() ? `${u.userId} · ${u.name}` : u.userId)

/**
 * Who counts which bin (user, 15 Dec 2026: "a new step to assign bins to counters"): tick bins, choose a counter, assign.
 * The New count step and the count page use it. units: [{ id, name, location, assignedTo }]; onAssign(ids, userId), '' = anyone.
 */
export function AssignTable({ company, store, units, words, showLocation, busy, onAssign }) {
  const counters = useLoad(() => api.counters(company, store), [company, store])
  const [sel, setSel] = useState(new Set())
  const [who, setWho] = useState('')
  const [loc, setLoc] = useState('')
  const locs = [...new Set(units.map((u) => u.location).filter(Boolean))]
  const shown = units.filter((u) => !showLocation || !loc || u.location === loc)
  const picked = shown.filter((u) => sel.has(u.id)).map((u) => u.id)
  const all = shown.length > 0 && picked.length === shown.length
  const assign = async (user) => { if (await onAssign(picked, user) !== false) setSel(new Set()) }
  return (<Loaded q={counters}>{(list) => {
    const nameOf = (id) => { const u = list.find((x) => x.userId.toUpperCase() === id.toUpperCase()); return u ? counterName(u) : id }
    return (<>
      {!list.length && <div className="warn mb">Nobody can count in {store} yet. A counter needs this store, the count module and device sign-in (Users).</div>}
      <div className="acts mb">
        {showLocation && locs.length > 1 && <select aria-label="Show location" value={loc} onChange={(e) => setLoc(e.target.value)}><option value="">All locations</option>{locs.map((l) => <option key={l} value={l}>{l}</option>)}</select>}
        <select aria-label="Counter" value={who} onChange={(e) => setWho(e.target.value)} disabled={!list.length}><option value="">Choose a counter</option>{list.map((u) => <option key={u.userId} value={u.userId}>{counterName(u)}</option>)}</select>
        <button className="btn p" disabled={busy || !who || !picked.length} onClick={() => assign(who)}>Assign selected ({picked.length})</button>
        <button className="btn" disabled={busy || !units.some((u) => picked.includes(u.id) && u.assignedTo)} onClick={() => assign('')}>Back to anyone</button>
      </div>
      <div className="scroll assignlist"><table><thead><tr>
        <th><input type="checkbox" aria-label={`Select all ${words.many}`} checked={all} disabled={!shown.length} onChange={() => setSel(all ? new Set() : new Set(shown.map((u) => u.id)))} /></th>
        <th>{words.One}</th>{showLocation && <th>Location</th>}<th>Counter</th></tr></thead><tbody>
        {shown.map((u) => (
          <tr key={u.id}>
            <td><input type="checkbox" aria-label={`Select ${u.name}`} checked={sel.has(u.id)} onChange={(e) => { const s = new Set(sel); if (e.target.checked) s.add(u.id); else s.delete(u.id); setSel(s) }} /></td>
            <td><b className="iid">{u.name}</b></td>{showLocation && <td>{u.location ? <LocTag loc={u.location} /> : '—'}</td>}
            <td>{u.assignedTo ? <b>{nameOf(u.assignedTo)}</b> : <span className="note">Anyone</span>}</td>
          </tr>
        ))}
      </tbody></table></div>
    </>)
  }}</Loaded>)
}
