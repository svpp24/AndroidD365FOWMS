import { useState } from 'react'
import { api } from '../api.js'
import { LoadError, Loaded, LogTable, Pill } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when } from '../labels.js'

const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId', 'wmsLocationId']
const dimsOf = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' · ')
const keyOf = (l) => [l.itemId, ...DIMS.map((d) => l[d] || '')].join('|')

export default function Journal({ company, route, go, run }) {
  const q = useLoad(() => api.count(company, route.id), [company, route.id], { refreshMs: 20000 })
  const log = useLoad(() => api.countLog(company, route.id), [company, route.id])
  const lines = useLoad(() => api.journalLines(company, route.id), [company, route.id])
  const [busy, setBusy] = useState(false)
  const act = async (fn, ok) => { setBusy(true); await run(fn, ok); setBusy(false); q.reload(); log.reload() }

  return (<>
    <div className="crumb"><a onClick={() => go('count', { id: route.id })}>{route.id}</a> › Journal</div>
    <Loaded q={q}>{({ count: c }) => {
      const posted = c.state === 'Posted' || !!c.posted
      const written = !!c.journalId
      return (<>
        {q.error && <LoadError error={q.error} />}
        {c.state === 'JournalCreated' && <div className="ok mb">Journal {c.journalId} created in D365FO.</div>}
        {c.state === 'JournalWaiting' && <div className="warn mb">The journal is not in D365FO yet; it is sent again automatically.{c.journalError ? ` D365FO said: ${c.journalError}` : ''}</div>}
        {c.state !== 'JournalWaiting' && c.journalError && <div className="err mb">D365FO said: {c.journalError}</div>}
        <div className="titlerow"><h1>{c.countId}{c.journalId ? ` · ${c.journalId}` : ''}</h1><Pill s={c.state} />{c.hold && <span className="st grey">On hold</span>}</div>
        <p className="sub">{posted ? `Posted ${when(c.posted)}` : c.hold ? 'On hold: auto-post skips it until released' : 'Posts at the next auto-post, if auto-post is on for this count type'}</p>
        <div className="card"><header><h2>Variance</h2><span className="grow" />
          {!posted && written && <>
            <button className="btn" disabled={busy} onClick={() => act(() => api.hold(company, c.countId, !c.hold), c.hold ? 'Released for posting.' : 'On hold.')}>{c.hold ? 'Release' : 'Hold'}</button>
            <button className="btn p" disabled={busy} onClick={() => { if (confirm(`Post journal ${c.journalId} in D365FO now?`)) act(() => api.post(company, c.countId), `${c.journalId} posted.`) }}>Post now</button>
          </>}</header>
          <Loaded q={lines}>{(ls) => {
            const variance = ls.filter((l) => l.onHand !== null && l.onHand !== undefined && Number(l.counted) !== Number(l.onHand))
            const notRead = ls.filter((l) => l.onHand === null || l.onHand === undefined).length
            const bins = (x) => (Array.isArray(x) ? x.join(', ') : x || '')
            return (<>
              <div className="scroll"><table><thead><tr><th>Item</th><th className="num">Counted</th><th className="num">On-hand</th><th className="num">Variance</th></tr></thead><tbody>
                {variance.map((l) => { const d = l.counted - l.onHand; return <tr key={keyOf(l)}><td>{l.itemId}{dimsOf(l) && <div className="note">{dimsOf(l)}</div>}{bins(l.bins) && <div className="note">bins {bins(l.bins)}</div>}</td><td className="num">{l.counted}</td><td className="num">{l.onHand}</td><td className={`num ${d < 0 ? 'diff' : 'pos'}`}>{d > 0 ? '+' : ''}{d}</td></tr> })}
                {!variance.length && <tr><td colSpan="4" className="empty">No variance.</td></tr>}
              </tbody></table></div>
              <p className="note pad">Showing {variance.length} line(s) with variance of {ls.length}{notRead ? `; ${notRead} line(s) have no on-hand read yet` : ''}. D365FO may still spread a line over batches.</p>
            </>)
          }}</Loaded></div>
      </>)
    }}</Loaded>
    <div className="card"><header><h2>Count log</h2></header><Loaded q={log}>{(rows) => <LogTable rows={rows} />}</Loaded></div>
  </>)
}
