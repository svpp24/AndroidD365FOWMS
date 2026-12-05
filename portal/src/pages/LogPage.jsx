import { useState } from 'react'
import { api } from '../api.js'
import { Loaded, LogTable, Pager } from '../components.jsx'
import { useLoad } from '../hooks.js'

/**
 * Count log: every count's log of the company, newest first, one page at a time from the middleware
 * (user, 5 Dec 2026: "check the log screen loading time and paging is not there"). Size blank = Lines per page.
 */
export default function LogPage({ company, store }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const [busy, setBusy] = useState(false)
  const [at, setAt] = useState(() => new Date())
  const q = useLoad(() => api.log(company, { page, size, q: query, store: store || '' }), [company, store, page, size, query])
  const find = () => { setQuery(search.trim()); setPage(1) }
  // Refresh (user, 6 Dec 2026: "refresh in log screen does nothing"): back to the newest lines, with a sign it ran.
  // It also takes the search box as it is now, so a cleared box shows every line again.
  const refresh = async () => {
    setBusy(true)
    const now = search.trim()
    if (now !== query || page !== 1) { setQuery(now); setPage(1) }
    else await q.reload()
    setAt(new Date())
    setBusy(false)
  }
  return (<><h1>Count log</h1>
    <div className="card">
      <div className="pad pager-top">
        <input className="search" type="search" placeholder="Search count, user or what happened" value={search} aria-label="Search the count log"
          onChange={(e) => { setSearch(e.target.value); if (!e.target.value && query) { setQuery(''); setPage(1) } }} onKeyDown={(e) => { if (e.key === 'Enter') find() }} />
        <button className="btn" onClick={find}>Search</button>
        {query && <button className="btn" onClick={() => { setSearch(''); setQuery(''); setPage(1) }}>Clear</button>}
        <span className="grow" />
        <span className="note">Updated {at.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}</span>
        <button className="btn" disabled={busy || q.loading} onClick={refresh}>{busy || q.loading ? 'Refreshing…' : 'Refresh'}</button>
      </div>
      <Loaded q={q}>{(pg) => (<>
        <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
        <LogTable rows={pg.rows} showCount empty={query ? 'No log line matches the search.' : 'Nothing yet.'} />
        <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
      </>)}</Loaded>
    </div></>)
}
