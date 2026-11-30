import { useState } from 'react'
import { CountTable, Icon, Loaded, Tiles } from '../components.jsx'

export function Overview({ counts, go, company, access }) {
  const stores = access.stores?.includes('*') ? 'all stores' : `your stores: ${(access.stores || []).join(', ') || 'none'}`
  return (<>
    <div className="pagehead"><div className="ph"><div className="titleline"><h1>Overview</h1><span className="date">{new Date().toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long' })}</span></div><p className="sub">{company} · {stores}</p></div>
      <div className="acts phacts"><button className="btn o" onClick={() => go('new')}>New count<Icon name="plus" size={16} /></button></div></div>
    <Loaded q={counts}>{(list) => {
      const n = (...s) => list.filter((c) => s.includes(c.state)).length
      return (<>
        <Tiles items={[
          ['Counting now', n('Counting'), 'teal', () => go('queue', { tab: 'Counting' }), 'count'],
          ['To review', n('ToReview'), 'amber', () => go('queue', { tab: 'ToReview' }), 'review'],
          ['Waiting for recounts', n('WaitingForRecounts'), 'violet', () => go('queue', { tab: 'WaitingForRecounts' }), 'redo'],
          ['Ready for journal', n('Accepted'), 'navy', () => go('queue', { tab: 'Accepted' }), 'check'],
          ['Journals created', n('JournalCreated', 'JournalWaiting'), 'navy', undefined, 'journal'],
          ['Posted', n('Posted'), 'green', undefined, 'book'],
        ]} />
        <div className="card"><header><h2>Open counts</h2></header>
          <CountTable counts={list.filter((c) => !['Posted', 'Cancelled'].includes(c.state))} go={go} /></div>
      </>)
    }}</Loaded>
  </>)
}

export function CountsPage({ counts, go }) {
  const [store, setStore] = useState('all')
  const [closed, setClosed] = useState(true)
  return (<><h1>Counts</h1><p className="sub">Every count in your stores.</p>
    <Loaded q={counts}>{(list) => {
      const shown = list.filter((c) => (store === 'all' || c.store === store) && (closed || !['Posted', 'Cancelled'].includes(c.state)))
      return (
        <div className="card"><header><h2>All counts</h2>
          <select value={store} onChange={(e) => setStore(e.target.value)} aria-label="Store"><option value="all">All stores</option>{[...new Set(list.map((c) => c.store))].sort().map((s) => <option key={s}>{s}</option>)}</select>
          <label className="note"><input type="checkbox" checked={closed} onChange={(e) => setClosed(e.target.checked)} /> Show posted and cancelled</label>
          <span className="grow" /><button className="btn o" onClick={() => go('new')}>New count<Icon name="plus" size={16} /></button></header>
          <CountTable counts={shown} go={go} /></div>
      )
    }}</Loaded></>)
}
