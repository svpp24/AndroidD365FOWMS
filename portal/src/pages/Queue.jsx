import { useState } from 'react'
import { Chip, LoadError, Loaded, Pill } from '../components.jsx'
import { REVIEWABLE, binProgress, typeLabel, when } from '../labels.js'

const TABS = [['ToReview', 'Ready'], ['WaitingForRecounts', 'Recounts out'], ['Counting', 'Counting'], ['Accepted', 'Ready for journal'], ['all', 'All open']]
const OPEN = (c) => !['Posted', 'Cancelled'].includes(c.state)

// The company's counts come from App, which refreshes them every 20 seconds while the page is visible.
export default function Queue({ counts, go, route }) {
  const [tab, setTab] = useState(TABS.some(([k]) => k === route.tab) ? route.tab : 'ToReview')
  const [store, setStore] = useState('all')
  const inTab = (c, k) => (k === 'all' ? OPEN(c) : c.state === k)
  return (<>
    <h1>To review</h1><p className="sub">Counts run in parallel; each one is reviewed on its own. Refreshes every 20 seconds.</p>
    {counts.error && counts.data !== undefined && <LoadError error={counts.error} />}
    <Loaded q={counts}>{(all) => {
      const list = all.filter((c) => inTab(c, tab) && (store === 'all' || c.store === store))
      return (<>
        <div className="acts mb">
          <select value={store} onChange={(e) => setStore(e.target.value)} aria-label="Store"><option value="all">All stores</option>{[...new Set(all.map((c) => c.store))].sort().map((s) => <option key={s}>{s}</option>)}</select>
          <div className="seg">{TABS.map(([k, l]) => <button key={k} className={tab === k ? 'on' : ''} onClick={() => setTab(k)}>{l} ({all.filter((c) => inTab(c, k) && (store === 'all' || c.store === store)).length})</button>)}</div>
        </div>
        <div className="card scroll"><table><thead><tr><th>Count</th><th>Store</th><th>Type</th><th>Bins</th><th className="num">Lines with variance</th><th>Recounts</th><th>Due</th><th>State</th><th /></tr></thead><tbody>
          {list.map((c) => {
            const p = binProgress(c)
            return (
              <tr key={c.countId}>
                <td><b>{c.countId}</b><div className="note">{c.description}</div></td><td><Chip>{c.store}</Chip></td><td>{typeLabel(c.type)}</td>
                <td>{p.done} of {p.live}{p.deleted ? ` · ${p.deleted} deleted` : ''}</td>
                <td className="num">{c.varianceLines ? <span className="diff">{c.varianceLines}</span> : '0'}</td>
                <td>{c.recountBins?.length ? c.recountBins.join(', ') : '—'}</td><td>{when(c.due) || '—'}</td><td><Pill s={c.state} /></td>
                <td>{REVIEWABLE.includes(c.state) ? <button className="btn p" onClick={() => go('review', { id: c.countId })}>Review</button> : <button className="btn" onClick={() => go('count', { id: c.countId })}>Open</button>}</td>
              </tr>
            )
          })}
          {!list.length && <tr><td colSpan="9" className="empty">Nothing here.</td></tr>}
        </tbody></table></div>
      </>)
    }}</Loaded>
  </>)
}
