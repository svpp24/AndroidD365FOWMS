import { useState } from 'react'
import { api } from '../data/api.js'
import { useLoad } from '../hooks.js'
import { when } from '../labels.js'
import { Pager } from './Pager.jsx'
import { Loaded } from './states.jsx'

export function LogTable({ rows, showCount, empty = 'Nothing yet.' }) {
  return (
    <div className="scroll"><table><thead><tr><th>When</th>{showCount && <th>Count</th>}<th>Who</th><th>Where</th><th>What</th></tr></thead><tbody>
      {rows.map((r, i) => <tr key={i}><td>{when(r.at)}</td>{showCount && <td>{r.countId}</td>}<td>{r.who}</td><td>{r.where}</td><td>{r.what}</td></tr>)}
      {!rows.length && <tr><td colSpan={showCount ? 5 : 4} className="empty">{empty}</td></tr>}
    </tbody></table></div>
  )
}

/**
 * A count's log a page at a time, newest first (performance test 6 Dec 2026: a big count's 20,000 lines came whole on
 * every refresh). bin: only the lines that name the bin. stamp: change it to load again after an action.
 */
export function CountLogCard({ company, id, bin, refreshMs, stamp = 0, title = 'Count log' }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const q = useLoad(() => api.countLogPage(company, id, { page, size, bin }), [company, id, bin, page, size, stamp], { refreshMs })
  return (<div className="card"><header><h2>{title}</h2></header>
    <Loaded q={q}>{(pg) => (<>
      {pg.pages > 1 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />}
      <LogTable rows={pg.rows} />
      {pg.pages > 1 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />}
    </>)}</Loaded></div>)
}
