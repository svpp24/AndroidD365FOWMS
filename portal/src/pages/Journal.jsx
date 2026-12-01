import { useState } from 'react'
import { api } from '../api.js'
import { LoadError, Loaded, LogTable, Pill } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when, money } from '../labels.js'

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
        {c.state === 'JournalWaiting' && <div className="warn mb">Not in D365FO yet.{c.journalError ? ` D365FO said: ${c.journalError}` : ''}</div>}
        {c.state !== 'JournalWaiting' && c.journalError && <div className="err mb">D365FO said: {c.journalError}</div>}
        <div className="titlerow"><h1>{c.countId}{c.journalId ? ` · ${c.journalId}` : ''}</h1><Pill s={c.state} />{c.hold && <span className="st grey">On hold</span>}</div>
        <p className="sub">{posted ? `Posted ${when(c.posted)}` : c.hold ? 'On hold' : 'Not posted'}</p>
        <div className="card"><header><h2>Variance</h2><span className="grow" />
          {!posted && written && <>
            <button className="btn" disabled={busy} onClick={() => act(() => api.hold(company, c.countId, !c.hold), c.hold ? 'Released for posting.' : 'On hold.')}>{c.hold ? 'Release' : 'Hold'}</button>
            <button className="btn p" disabled={busy} onClick={() => { if (confirm(`Post journal ${c.journalId} in D365FO now?`)) act(() => api.post(company, c.countId), `${c.journalId} posted.`) }}>Post now</button>
          </>}</header>
          <Loaded q={lines}>{(ls) => {
            const variance = ls.filter((l) => l.onHand !== null && l.onHand !== undefined && Number(l.counted) !== Number(l.onHand))
            const notRead = ls.filter((l) => !l.notFound && (l.onHand === null || l.onHand === undefined)).length
            // A cycle count's chosen items nobody found: in the journal as 0 (D365FO spreads it over the item's stock).
            const notFound = ls.filter((l) => l.notFound)
            const bins = (x) => (Array.isArray(x) ? x.join(', ') : x || '')
            return (<>
              <div className="scroll"><table><thead><tr><th>Item</th><th className="num">Counted</th><th className="num">On-hand</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Counted value</th><th className="num">On-hand value</th><th className="num">Variance value</th></tr></thead><tbody>
                {variance.map((l) => {
                  const d = l.counted - l.onHand
                  const cost = l.unitCost
                  const has = cost !== null && cost !== undefined
                  return <tr key={keyOf(l)}><td>{l.itemId}{dimsOf(l) && <div className="note">{dimsOf(l)}</div>}{bins(l.bins) && <div className="note">bins {bins(l.bins)}</div>}</td>
                    <td className="num">{l.counted}</td><td className="num">{l.onHand}</td><td className={`num ${d < 0 ? 'diff' : 'pos'}`}>{d > 0 ? '+' : ''}{d}</td>
                    <td className="num">{has ? money(cost, true) : <span className="note">not known</span>}</td>
                    <td className="num">{has ? money(l.counted * cost) : ''}</td><td className="num">{has ? money(l.onHand * cost) : ''}</td>
                    <td className={`num ${d < 0 ? 'diff' : 'pos'}`}>{has ? `${d > 0 ? '+' : ''}${money(d * cost)}` : ''}</td></tr>
                })}
                {!variance.length && <tr><td colSpan="8" className="empty">No variance.</td></tr>}
                {variance.length > 0 && (() => {
                  const priced = ls.filter((l) => l.unitCost !== null && l.unitCost !== undefined)
                  const counted = priced.reduce((t, l) => t + l.counted * l.unitCost, 0)
                  const onHand = priced.filter((l) => l.onHand !== null && l.onHand !== undefined).reduce((t, l) => t + l.onHand * l.unitCost, 0)
                  const diff = variance.filter((l) => l.unitCost !== null && l.unitCost !== undefined).reduce((t, l) => t + (l.counted - l.onHand) * l.unitCost, 0)
                  return <tr className="total"><td colSpan="5"><b>Whole count</b><div className="note">every line, with or without variance</div></td><td className="num"><b>{money(counted)}</b></td><td className="num"><b>{money(onHand)}</b></td><td className={`num ${diff < 0 ? 'diff' : 'pos'}`}><b>{diff > 0 ? '+' : ''}{money(diff)}</b></td></tr>
                })()}
              </tbody></table></div>
              <p className="note pad">Showing {variance.length} line(s) with variance of {ls.length - notFound.length}{notRead ? ` · ${notRead} without on-hand` : ''}</p>
              {notFound.length > 0 && <div className="pad"><h3>Not found: counted as 0 · {notFound.length}</h3>
                <p className="note">Items of this cycle count nobody found. Each goes to the journal as 0, so D365FO's on-hand of it here becomes 0 (batches counted on their own keep their count).</p>
                <p className="code">{notFound.slice(0, 200).map((l) => l.itemId).join(', ')}{notFound.length > 200 ? ` … and ${notFound.length - 200} more` : ''}</p></div>}
            </>)
          }}</Loaded></div>
      </>)
    }}</Loaded>
    <div className="card"><header><h2>Count log</h2></header><Loaded q={log}>{(rows) => <LogTable rows={rows} />}</Loaded></div>
  </>)
}
