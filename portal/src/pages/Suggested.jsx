import { useState } from 'react'
import { api } from '../api.js'
import { Icon, Info, Loaded, LocTag, PageHead } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { money, when } from '../labels.js'

/**
 * Suggested counts (counting plan phase 5, 18 Dec 2026): each night, per store switched on, a short list of items to count
 * and why. Remove what should not be counted; Start count makes a cycle count by location that is never released by itself.
 * The worker sees the items and where to look, never the reason or the expected quantity.
 */
const REASONS = ['Below zero in D365FO', 'Keeps coming out different', 'High value, not counted lately', 'Not counted for a long time', 'Random check']

export function SuggestedPage({ company, store, go, run, access }) {
  const q = useLoad(() => api.suggestions(company), [company])
  const [busy, setBusy] = useState(false)
  return (<>
    <PageHead caption={`${company} · count`} title="Suggested" info={<><p>The list is made each night from the results history and D365FO's stock of the store. A list not used today is replaced tomorrow.</p><p>Reasons and on-hand are for supervisors: the counter sees only the items and where to look.</p></>} />
    <Loaded q={q}>{(s) => {
      const stores = [...new Set([...s.stores, ...s.items.map((i) => i.store)])].filter((x) => !store || x === store).sort()
      if (stores.length === 0) return (<div className="card"><div className="pad">
        <p>{s.stores.length === 0 ? 'Suggested counts are not switched on for any of your stores.' : `Suggested counts are not switched on for ${store}.`}</p>
        <p className="note">A portal admin switches them on per store in Settings › Counting.</p></div></div>)
      return stores.map((st) => {
        const items = s.items.filter((i) => i.store === st).sort((a, b) => REASONS.indexOf(a.reason) - REASONS.indexOf(b.reason) || b.value - a.value)
        const run0 = s.runs.find((r) => r.store === st)
        const open = items.filter((i) => !i.removed && !i.countId)
        const started = [...new Set(items.filter((i) => i.countId).map((i) => i.countId))]
        const remove = async (i, removed) => { setBusy(true); await run(() => api.removeSuggestion(company, st, i.itemId, removed)); setBusy(false); q.reload() }
        const start = async () => {
          setBusy(true)
          const r = await run(() => api.startSuggested(company, st), (x) => `${x?.countId ?? 'The count'} made with ${open.length} item(s). Release it when it is ready.`)
          setBusy(false)
          if (r?.countId) go('count', { id: r.countId }); else q.reload()
        }
        return (<div key={st} className="card">
          <header><h2>{st}</h2><span className="note">{items[0] ? `List of ${items[0].day}` : 'No list yet'}</span><span className="grow" />
            <button className="btn o" disabled={busy || open.length === 0} onClick={start}>Start count<Icon name="plus" size={16} /></button></header>
          {run0 && !run0.ok && <p className="warn pad">{when(run0.at)}: {run0.message}</p>}
          {started.length > 0 && <p className="note pad">Started: {started.map((id) => <a key={id} onClick={() => go('count', { id })}>{id} </a>)}</p>}
          {items.length === 0 ? <p className="note pad">{run0 ? run0.message : 'The first list is made tonight.'}</p>
            : <div className="scroll"><table><thead><tr><th>Item</th><th>Why</th><th>Where</th><th className="num">D365FO on-hand</th><th className="num">Value</th><th>Last counted</th><th /></tr></thead>
              <tbody>{items.map((i) => (<tr key={i.itemId} className={i.removed ? 'muted' : ''}>
                <td><b className="iid">{i.itemId}</b></td><td>{i.reason}</td>
                <td>{i.locations.length ? <div className="tags">{i.locations.map((l) => <LocTag key={l} loc={l} />)}</div> : <span className="note">no location</span>}</td>
                <td className="num">{i.onHand}</td><td className="num">{money(i.value)}</td><td>{i.lastCounted || <span className="note">never</span>}</td>
                <td>{i.countId ? <span className="note">in {i.countId}</span>
                  : i.removed ? <button className="btn" disabled={busy} onClick={() => remove(i, false)}>Put back</button>
                    : <button className="btn icononly" disabled={busy} title="Remove" aria-label={`Remove ${i.itemId}`} onClick={() => remove(i, true)}><Icon name="trash" size={16} /></button>}</td>
              </tr>))}</tbody></table></div>}
        </div>)
      })
    }}</Loaded>
  </>)
}

/** Settings › Counting (portal admins): items per day, and the stores suggested counts are on for. */
export function SuggestionSetupCard({ company, run }) {
  const q = useLoad(() => Promise.all([api.suggestionSetup(company), api.stores(company)]), [company])
  const [edit, setEdit] = useState(null)
  const [busy, setBusy] = useState(false)
  return (<Loaded q={q}>{([saved, stores]) => {
    const s = edit ?? saved
    const ok = Number.isInteger(s.itemsPerDay) && s.itemsPerDay >= 1 && s.itemsPerDay <= 200
    const toggle = (id) => setEdit({ ...s, stores: s.stores.includes(id) ? s.stores.filter((x) => x !== id) : [...s.stores, id] })
    const save = async () => { setBusy(true); const r = await run(() => api.saveSuggestionSetup(company, s), 'Suggested counts saved. Lists are made tonight.'); setBusy(false); if (r) { setEdit(null); q.reload() } }
    return (<div className="card"><header><h2>Suggested counts<Info label="Suggested counts">Each night, for each store switched on: one read of its stock from D365FO, then below zero first, items that keep coming out different, high value not counted lately, not counted for 90 days, and about 1 in 5 by chance. Nothing counted in the last 7 days or in an open count.</Info></h2><span className="note">{saved.stores.length ? `On for ${saved.stores.length} store(s)` : 'Off'}</span></header>
      <div className="pad">
        <label className="field"><span>Items per store per day</span>
          <input type="number" min="1" max="200" value={Number.isNaN(s.itemsPerDay) ? '' : s.itemsPerDay} onChange={(e) => setEdit({ ...s, itemsPerDay: parseInt(e.target.value, 10) })} style={{ width: 96, textAlign: 'right' }} /></label>
        <div className="checks">{stores.map((st) => <label key={st.id}><input type="checkbox" checked={s.stores.includes(st.id)} onChange={() => toggle(st.id)} /> {st.id}{st.name && <span className="note"> · {st.name}</span>}</label>)}</div>
        <div className="acts mt"><button className="btn p" disabled={busy || !edit || !ok} onClick={save}>Save</button></div>
      </div></div>)
  }}</Loaded>)
}
