import { useState } from 'react'
import { api } from '../api.js'
import { Confirm, LoadError, Loaded, LogTable, Pill } from '../components.jsx'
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
  const [ask, setAsk] = useState(null)
  // Every journal line by default; the flag narrows to lines with a variance (user, 1 Dec 2026).
  const [onlyVariance, setOnlyVariance] = useState(false)
  const act = async (fn, ok) => { setBusy(true); await run(fn, ok); setBusy(false); q.reload(); log.reload() }

  return (<>
    <div className="crumb"><a onClick={() => go('count', { id: route.id })}>{route.id}</a> › Journal</div>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
    <Loaded q={q}>{({ count: c, posting }) => {
      const posted = c.state === 'Posted' || !!c.posted
      const written = !!c.journalId
      // Posting (user, 2 Dec 2026): Post now shows for users who can post, and is enabled when D365FO's
      // Inventory hub parameters allow posting this count type; otherwise the journal is posted in D365FO.
      const canPost = !!posting?.canPost
      const allowed = posting?.allowed === true
      return (<>
        {q.error && <LoadError error={q.error} />}
        {c.state === 'JournalCreated' && <div className="ok mb">Journal {c.journalId} created in D365FO.</div>}
        {c.state === 'JournalWaiting' && <div className="warn mb">Not in D365FO yet.{c.journalError ? ` D365FO said: ${c.journalError}` : ''}</div>}
        {c.state !== 'JournalWaiting' && c.journalError && <div className="err mb">D365FO said: {c.journalError}</div>}
        <div className="titlerow"><h1>{c.countId}{c.journalId ? ` · ${c.journalId}` : ''}</h1><Pill s={c.state} />{c.hold && <span className="st grey">On hold</span>}</div>
        <p className="sub">{posted ? `Posted ${when(c.posted)}` : c.hold ? 'On hold' : 'Not posted'}</p>
        <div className="card"><header><h2>Journal lines</h2>
          <label className="cb"><input type="checkbox" checked={onlyVariance} onChange={(e) => setOnlyVariance(e.target.checked)} /><span>Only lines with variance</span></label>
          <span className="grow" />
          {!posted && written && <>
            <button className="btn" disabled={busy} onClick={() => act(() => api.hold(company, c.countId, !c.hold), c.hold ? 'Released for posting.' : 'On hold.')}>{c.hold ? 'Release' : 'Hold'}</button>
            {canPost && <button className="btn p" disabled={busy || !allowed || c.hold} onClick={() => setAsk({ title: `Post journal ${c.journalId}?`, text: 'D365FO posts it now and the on-hand changes by the variance. This cannot be undone.', yes: 'Post now', no: 'Not now', danger: false, run: () => act(() => api.post(company, c.countId), `${c.journalId} posted.`) })}>Post now</button>}
          </>}</header>
          {!posted && written && canPost && posting?.allowed === false && <div className="warn mb">Posting {posting.typeText} journals from the portal is off in D365FO (Inventory hub parameters). Post {c.journalId} in D365FO.</div>}
          {!posted && written && canPost && (posting?.allowed === null || posting?.allowed === undefined) && <div className="warn mb">D365FO's Inventory hub parameters could not be read, so posting is not offered. Reload to try again.</div>}
          {!posted && written && !canPost && <div className="info mb">A user who can post journals, or D365FO, posts {c.journalId}.</div>}
          <Loaded q={lines}>{(ls) => {
            const known = (l) => l.onHand !== null && l.onHand !== undefined
            const variance = ls.filter((l) => known(l) && Number(l.counted) !== Number(l.onHand))
            const shown = (onlyVariance ? variance : ls.filter((l) => !l.notFound)).slice().sort((a, b) => keyOf(a).localeCompare(keyOf(b)))
            const notRead = ls.filter((l) => !l.notFound && (l.onHand === null || l.onHand === undefined)).length
            // A cycle count's chosen items nobody found: in the journal as 0 (D365FO spreads it over the item's stock).
            const notFound = ls.filter((l) => l.notFound)
            // An item counted by batch also gets a 0 on the item alone: its other stock here. Only the rest were not found at all.
            const countedItems = new Set(ls.filter((l) => !l.notFound).map((l) => l.itemId.toUpperCase()))
            const missing = notFound.filter((l) => !countedItems.has(l.itemId.toUpperCase()))
            const otherStock = notFound.filter((l) => countedItems.has(l.itemId.toUpperCase()))
            const ids = (list) => <p className="code">{list.slice(0, 200).map((l, i) => <span key={keyOf(l)}>{i ? ', ' : ''}<span className="iid">{l.itemId}</span></span>)}{list.length > 200 ? ` … and ${list.length - 200} more` : ''}</p>
            const bins = (x) => (Array.isArray(x) ? x.join(', ') : x || '')
            return (<>
              <div className="scroll"><table><thead><tr><th>Item</th><th className="num">Counted</th><th className="num">On-hand</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Counted value</th><th className="num">On-hand value</th><th className="num">Variance value</th></tr></thead><tbody>
                {shown.map((l) => {
                  const d = known(l) ? l.counted - l.onHand : null
                  const cost = l.unitCost
                  const has = cost !== null && cost !== undefined
                  return <tr key={keyOf(l)}><td><span className="iid">{l.itemId}</span>{dimsOf(l) && <div className="note">{dimsOf(l)}</div>}{bins(l.bins) && <div className="note">bins {bins(l.bins)}</div>}</td>
                    <td className="num">{l.counted}</td><td className="num">{known(l) ? l.onHand : <span className="note">not read</span>}</td><td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{d === null ? '' : `${d > 0 ? '+' : ''}${d}`}</td>
                    <td className="num">{has ? money(cost, true) : <span className="note">not known</span>}</td>
                    <td className="num">{has ? money(l.counted * cost) : ''}</td><td className="num">{has && known(l) ? money(l.onHand * cost) : ''}</td>
                    <td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{has && d !== null ? `${d > 0 ? '+' : ''}${money(d * cost)}` : ''}</td></tr>
                })}
                {!shown.length && <tr><td colSpan="8" className="empty">{onlyVariance ? 'No variance.' : 'No lines.'}</td></tr>}
                {shown.length > 0 && (() => {
                  const priced = ls.filter((l) => l.unitCost !== null && l.unitCost !== undefined)
                  const counted = priced.reduce((t, l) => t + l.counted * l.unitCost, 0)
                  const onHand = priced.filter((l) => l.onHand !== null && l.onHand !== undefined).reduce((t, l) => t + l.onHand * l.unitCost, 0)
                  const diff = variance.filter((l) => l.unitCost !== null && l.unitCost !== undefined).reduce((t, l) => t + (l.counted - l.onHand) * l.unitCost, 0)
                  return <tr className="total"><td colSpan="5"><b>Whole count</b><div className="note">every line, with or without variance</div></td><td className="num"><b>{money(counted)}</b></td><td className="num"><b>{money(onHand)}</b></td><td className={`num ${diff < 0 ? 'diff' : 'pos'}`}><b>{diff > 0 ? '+' : ''}{money(diff)}</b></td></tr>
                })()}
              </tbody></table></div>
              <p className="note pad">{ls.length - notFound.length} line(s) · {variance.length} with variance{notRead ? ` · ${notRead} without on-hand` : ''}</p>
              {missing.length > 0 && <div className="pad"><h3>Not found: counted as 0 · {missing.length}</h3>
                <p className="note">Items of this cycle count nobody found. Each goes to the journal as 0, so D365FO's on-hand of it here becomes 0.</p>
                {ids(missing)}</div>}
              {otherStock.length > 0 && <div className="pad"><h3>Other stock counted as 0 · {otherStock.length}</h3>
                <p className="note">Items counted by batch above. Their stock here in any batch not counted goes to the journal as 0; the batches counted keep their count.</p>
                {ids(otherStock)}</div>}
            </>)
          }}</Loaded></div>
      </>)
    }}</Loaded>
    <div className="card"><header><h2>Count log</h2></header><Loaded q={log}>{(rows) => <LogTable rows={rows} />}</Loaded></div>
  </>)
}
