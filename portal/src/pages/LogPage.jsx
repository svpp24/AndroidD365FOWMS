import { useState } from 'react'
import { api } from '../api.js'
import { Loaded, LogTable } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when } from '../labels.js'

/**
 * Count log: every count's log of the company, newest first, one page at a time from the middleware
 * (user, 5 Dec 2026: "check the log screen loading time and paging is not there"). The middleware reads a page from
 * its company log index (performance test 6 Dec 2026: 2 million lines), so pages go Newer / Older, not by number.
 */
export default function LogPage({ company, store }) {
  // starts[i] = where page i+1 starts ('' = the newest line).
  const [starts, setStarts] = useState([''])
  const [size, setSize] = useState(null)
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const [busy, setBusy] = useState(false)
  const [at, setAt] = useState(() => new Date())
  const after = starts[starts.length - 1]
  const q = useLoad(() => api.log(company, { after, size, q: query, store: store || '' }), [company, store, after, size, query])
  const first = () => setStarts([''])
  const find = () => { setQuery(search.trim()); first() }
  // Refresh (user, 6 Dec 2026: "refresh in log screen does nothing"): back to the newest lines, with a sign it ran.
  // It also takes the search box as it is now, so a cleared box shows every line again.
  const refresh = async () => {
    setBusy(true)
    const now = search.trim()
    if (now !== query || starts.length > 1) { setQuery(now); first() }
    else await q.reload()
    setAt(new Date())
    setBusy(false)
  }
  const pager = (pg) => (<div className="pager">
    <span className="note">{pg.rows.length ? `Page ${starts.length.toLocaleString()}` : ''}{pg.searchedTo ? ` · searched back to ${when(pg.searchedTo)}` : ''}</span>
    <span className="grow" />
    <label className="pgsize"><span>Show</span><select value={pg.size} onChange={(e) => { setSize(parseInt(e.target.value, 10)); first() }} aria-label="Lines per page">
      {[...new Set([50, 100, 250, 500, pg.size])].sort((a, b) => a - b).map((n) => <option key={n} value={n}>{n}</option>)}</select></label>
    <button className="btn" disabled={starts.length <= 1} onClick={first}>Newest</button>
    <button className="btn" disabled={starts.length <= 1} onClick={() => setStarts((s) => s.slice(0, -1))}>Newer</button>
    <button className="btn" disabled={!pg.next} onClick={() => setStarts((s) => [...s, pg.next])}>{pg.searchedTo ? 'Search older' : 'Older'}</button>
  </div>)
  return (<><h1>Count log</h1>
    <div className="card">
      <div className="pad pager-top">
        <input className="search" type="search" placeholder="Search count, user or what happened" value={search} aria-label="Search the count log"
          onChange={(e) => { setSearch(e.target.value); if (!e.target.value && query) { setQuery(''); first() } }} onKeyDown={(e) => { if (e.key === 'Enter') find() }} />
        <button className="btn" onClick={find}>Search</button>
        {query && <button className="btn" onClick={() => { setSearch(''); setQuery(''); first() }}>Clear</button>}
        <span className="grow" />
        <span className="note">Updated {at.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}</span>
        <button className="btn" disabled={busy || q.loading} onClick={refresh}>{busy || q.loading ? 'Refreshing…' : 'Refresh'}</button>
      </div>
      <Loaded q={q}>{(pg) => (<>
        {pager(pg)}
        <LogTable rows={pg.rows} showCount empty={query ? (pg.next ? 'Nothing found yet. Search older to look further back.' : 'No log line matches the search.') : 'Nothing yet.'} />
        {pager(pg)}
      </>)}</Loaded>
    </div></>)
}
