import { useState } from 'react'
import { api } from '../api.js'
import { Chip, Confirm, LoadError, Loaded, LocTag, Pill, Round, roundName } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { REVIEW_BIN_STATE, typeLabel, money, downloadXlsx, sortRows, unitName, unitWords, when } from '../labels.js'
import ReviewItems from './ReviewItems.jsx'

/** POST /journal: this count's own accepted totals, one click (3 Dec 2026). Refusals show the server's message. */
export async function createJournal({ company, id, go, say }) {
  try {
    const r = await api.journal(company, id)
    say(r?.journals > 1 ? `${r.journals} journals created in D365FO${r?.lines != null ? `: ${r.lines.toLocaleString()} lines` : ''}.` : `Journal ${r?.journalId || ''} created in D365FO${r?.lines != null ? `: ${r.lines} lines` : ''}.`)
    go('journal', { id })
    return true
  } catch (e) {
    if (e.status === 401) return false
    if (e.errorCode === 'JOURNAL_NOT_WRITTEN') { say(e.message, true); go('journal', { id }); return false }
    if (e.errorCode === 'JOURNAL_WRITING') { say(e.message); go('journal', { id }); return true }
    say(e.message, true)
    return false
  }
}

const CAN_PICK = ['Counted', 'Empty', 'Accepted']

export default function Review({ company, route, go, say, run }) {
  const q = useLoad(() => api.count(company, route.id), [company, route.id], { refreshMs: 20000 })
  const [sel, setSel] = useState(new Set())
  const [busy, setBusy] = useState(false)
  const [ask, setAsk] = useState(null)
  // Every item counted, opening into its locations and bins (user, 15 Dec 2026); the second tab has the bins, the empty ones too.
  const [tab, setTab] = useState('items')
  // Sorting and Excel export of the bins (user, 3 Dec 2026).
  const [sort, setSort] = useState({ col: 'bin', dir: 1 })
  const act = async (fn, ok) => { setBusy(true); const r = await run(fn, ok); setBusy(false); q.reload(); return r }

  return (<>
    <div className="crumb"><a onClick={() => go('queue')}>To review</a> › {route.id}</div>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
    <Loaded q={q}>{({ count: c, bins, maxRecounts: max, ruleDecisions }) => {
      const st = c.state
      const w = unitWords(c)
      const name = (b) => unitName(c, b)
      const named = (id) => { const b = bins.find((x) => x.binId === id); return b ? name(b) : id }
      const live = bins.filter((b) => b.state !== 'Deleted')
      const picked = [...sel].filter((id) => live.some((b) => b.binId === id && CAN_PICK.includes(b.state)))
      const recount = async (ids) => {
        const r = await act(() => api.recount(company, c.countId, ids), (x) => `Recount asked for ${x?.bins?.length ?? ids?.length ?? 'all'} ${w.one}(s). Handhelds in ${c.store} notified.${x?.atLimit?.length ? ` Not asked, all ${max} recounts used: ${x.atLimit.map(named).join(', ')}.` : ''}`)
        if (r) setSel(new Set())
      }
      const journal = async () => { setBusy(true); await createJournal({ company, id: c.countId, go, say }); setBusy(false); q.reload() }
      const toAccept = live.some((b) => ['Counted', 'Empty'].includes(b.state))
      const latestOf = (b) => (b.versions?.length ? b.versions[b.versions.length - 1] : null)
      const stateText = (b) => (REVIEW_BIN_STATE[b.state] || [b.state])[0]
      const cols = {
        bin: name, version: (b) => latestOf(b)?.number ?? null,
        by: (b) => latestOf(b)?.countedBy || (b.state === 'Counting' && b.claimedBy) || null,
        lines: (b) => { const v = latestOf(b); return v && !v.empty ? v.lineCount : null },
        qty: (b) => { const v = latestOf(b); return v ? (v.empty ? 0 : v.quantity) : null },
        varLines: (b) => latestOf(b)?.varianceLines ?? null, value: (b) => latestOf(b)?.value ?? null,
        varValue: (b) => latestOf(b)?.varianceValue ?? null, status: (b) => stateText(b),
      }
      const sorted = sortRows(live, cols[sort.col] || cols.bin, sort.dir)
      const Th = ({ col, className = '', children }) => (
        <th className={`sortable ${className}`} onClick={() => setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 }))}
          aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
          {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
        </th>
      )
      const exportBins = () => downloadXlsx(`${c.countId} ${w.many}`, w.Many, [
        [...(c.noBins ? [] : ['Bin']), 'Location', 'Round', 'Accepted round', 'Counted by', 'Qty', 'Empty', 'Lines with variance', 'Value', 'Variance value', 'Status'],
        ...sorted.map((b) => { const v = latestOf(b); return [
          ...(c.noBins ? [name(b)] : [b.binId, (v?.location || b.location || '')]), v ? roundName(b.versions.length - 1) : '', b.acceptedVersion ? roundName(b.versions.findIndex((x) => x.number === b.acceptedVersion)) : '', cols.by(b) || '',
          v ? (v.empty ? 0 : v.quantity) : '', v?.empty ? 'Yes' : '', v ? v.varianceLines ?? '' : '', v?.value ?? '', v?.varianceValue ?? '', stateText(b),
        ] }),
      ])
      return (<>
        <div className="titlerow"><Chip>{c.store}</Chip><h1>Review {c.countId}</h1><Pill s={st} /></div>
        <p className="sub">{[c.description, typeLabel(c.type)].filter(Boolean).join(' · ')}</p>
        {q.error && <LoadError error={q.error} />}
        {st === 'WaitingForRecounts' && <div className="warn mb">Waiting for recounts: {(c.recountBins?.length ? c.recountBins : live.filter((b) => b.state === 'RecountRequested').map(name)).join(', ')}. The rest can be accepted meanwhile.</div>}
        {st === 'Counting' && <div className="warn mb">Still counting.</div>}
        <div className="card"><header><div className="seg" role="tablist">{[['items', 'Items'], ['bins', `${w.Many} (${live.length})`]].map(([k, l]) => <button key={k} role="tab" aria-selected={tab === k} className={tab === k ? 'on' : ''} onClick={() => setTab(k)}>{l}</button>)}</div><span className="grow" />
          <button className="btn v" disabled={busy || !picked.length} onClick={() => recount(picked)}>Recount selected ({picked.length})</button>
          <button className="btn v" disabled={busy || !live.some((b) => CAN_PICK.includes(b.state))} onClick={() => setAsk({ title: `Recount every ${w.one} in ${c.countId}?`, text: `Every ${w.one} goes back to the handhelds to be counted again.`, yes: `Recount all ${w.many}`, no: 'Not now', danger: false, run: () => recount(null) })}>Recount all {w.many}</button>
          <button className="btn p" disabled={busy || !toAccept} onClick={() => act(() => api.acceptAll(company, c.countId), (r) => `${r?.accepted ?? 0} ${w.one}(s) accepted.`)}>Accept all</button>
          <button className="btn o" disabled={busy || st !== 'Accepted'} onClick={journal}>Create journal</button>
          <button className="btn" disabled={!live.some((b) => latestOf(b))} onClick={() => go('locitems', { id: c.countId })}>Items by location</button>
          {tab === 'bins' && <button className="btn" disabled={!live.length} onClick={exportBins}>Export to Excel</button>}</header>
          {tab === 'items' && <ReviewItems company={company} c={c} bins={live} sel={sel} setSel={setSel} go={go} act={act} busy={busy}
            stamp={live.map((b) => `${b.binId}${b.versions?.length || 0}`).join()} />}
          {tab === 'bins' && <div className="scroll"><table className="nowrap-h"><thead><tr><th /><Th col="bin">{w.One}</Th><Th col="version">Round</Th><Th col="by">Counted by</Th><Th col="qty" className="num">Qty</Th><Th col="varLines" className="num">Lines with variance</Th><Th col="value" className="num">Value</Th><Th col="varValue" className="num">Variance value</Th><Th col="status">Status</Th><th /></tr></thead><tbody>
            {sorted.map((b) => {
              const v = b.versions?.length ? b.versions[b.versions.length - 1] : null
              const can = CAN_PICK.includes(b.state)
              return (
                <tr key={b.binId}>
                  <td><input type="checkbox" aria-label={`Select ${name(b)}`} disabled={!can} checked={can && sel.has(b.binId)} onChange={(e) => { const s = new Set(sel); if (e.target.checked) s.add(b.binId); else s.delete(b.binId); setSel(s) }} /></td>
                  <td><b>{name(b)}</b>{!c.noBins && <div className="mt4"><LocTag loc={(v?.location || b.location || '').trim()} /></div>}</td>
                  <td>{v ? <Round i={b.versions.length - 1} /> : '—'}{b.acceptedVersion ? <div className="note">{roundName(b.versions.findIndex((x) => x.number === b.acceptedVersion))} accepted{b.acceptedByRules ? ' by the count rules' : ''}</div> : null}</td>
                  <td>{v?.countedBy || (b.state === 'Counting' && b.claimedBy) || '—'}</td>
                  <td className="num">{v ? (v.empty ? 'Empty' : v.quantity) : '—'}</td>
                  <td className="num">{v && v.varianceLines ? <span className="diff">{v.varianceLines}</span> : v ? '0' : ''}</td>
                  <td className="num">{v ? money(v.value) : ''}</td>
                  <td className="num">{v && v.varianceValue ? <span className={v.varianceValue < 0 ? 'diff' : 'pos'}>{v.varianceValue > 0 ? '+' : ''}{money(v.varianceValue)}</span> : v && v.varianceValue === 0 ? '0.00' : ''}</td>
                  <td><Pill s={b.state} map={REVIEW_BIN_STATE} />{b.state === 'RecountRequested' && b.recountAskedBy && <div className="note">asked by {b.recountAskedBy}</div>}</td>
                  <td>{v && <button className="btn" onClick={() => go('bin', { id: c.countId, bin: b.binId })}>Open</button>}</td>
                </tr>
              )
            })}
            {bins.filter((b) => b.state === 'Deleted').map((b) => <tr key={b.binId} className="muted"><td /><td><s>{name(b)}</s></td><td colSpan="8">Deleted{b.deletedBy ? ` by ${b.deletedBy}` : ''}</td></tr>)}
            {!bins.length && <tr><td colSpan="10" className="empty">No {w.many}.</td></tr>}
          </tbody></table></div>}</div>
        {tab === 'bins' && !c.location && !c.noBins && <LocationsCard company={company} c={c} live={live} />}
        {ruleDecisions?.length > 0 && <RulesCard c={c} decisions={ruleDecisions} busy={busy}
          takeBack={(d) => act(() => api.takeBack(company, c.countId, d.key), `Taken back: ${d.itemId} at ${d.location || 'no location'} is for a person to decide.`)} />}
      </>)
    }}</Loaded>
  </>)
}

/**
 * What the count rules decided (counting plan parts B and C): each can be taken back until the journal is created; a taken-back
 * item is left to a person from then on. Every decision is also in the count log.
 */
function RulesCard({ c, decisions, busy, takeBack }) {
  const open = !c.journalId && !['JournalWaiting', 'JournalCreated', 'Posted', 'Cancelled'].includes(c.state)
  return (<div className="card"><header><h2>Decided by the count rules</h2><span className="note">{decisions.length} item(s)</span></header>
    <div className="scroll"><table><thead><tr><th>Item</th><th>Location</th><th>Decision</th><th className="num">Difference</th><th className="num">Value</th><th>Limits used</th><th /></tr></thead>
      <tbody>{decisions.map((d) => (<tr key={d.key} className={d.takenBackBy ? 'muted' : ''}>
        <td><b className="iid">{d.itemId}</b></td><td><LocTag loc={d.location} /></td>
        <td>{d.kind === 'Accepted' ? 'Accepted' : 'Sent back for a recount'}<div className="note">{when(d.at)}</div>
          {d.takenBackBy && <div className="note">Taken back by {d.takenBackBy} {when(d.takenBackAt)}</div>}</td>
        <td className="num">{d.difference > 0 ? '+' : ''}{d.difference}</td><td className="num">{money(d.value)}</td>
        <td><span className="note">{d.limits}</span></td>
        <td>{!d.takenBackBy && open && <button className="btn" disabled={busy} onClick={() => takeBack(d)}>Take back</button>}</td>
      </tr>))}</tbody></table></div>
    {!open && <p className="note pad">The journal is created: these can no longer be taken back.</p>}
  </div>)
}

/**
 * "All locations" counts (user, 3 Dec 2026): where each bin was counted, and the store's
 * locations nothing was counted in - those keep their D365FO on-hand. Sortable, like the bins.
 */
function LocationsCard({ company, c, live }) {
  const store = useLoad(() => api.locations(company, c.store).catch(() => []), [company, c.store])
  const [sort, setSort] = useState({ col: 'loc', dir: 1 })
  // The accepted round, as in the journal; the latest until one is accepted.
  const latest = (b) => (b.versions || []).find((v) => v.number === b.acceptedVersion) || (b.versions?.length ? b.versions[b.versions.length - 1] : null)
  const where = (b) => (latest(b)?.location || b.location || '').trim()
  const byLoc = new Map()
  for (const l of store.data || []) byLoc.set(l.toUpperCase(), { loc: l, bins: [] })
  for (const b of live) {
    const l = where(b)
    if (!l || !latest(b)) continue
    const k = l.toUpperCase()
    if (!byLoc.has(k)) byLoc.set(k, { loc: l, bins: [] })
    byLoc.get(k).bins.push(b)
  }
  const rows = [...byLoc.values()].map((r) => ({
    ...r,
    count: r.bins.length,
    names: r.bins.map((b) => b.binId).sort((x, y) => x.localeCompare(y, undefined, { numeric: true })).join(', '),
    lines: r.bins.reduce((n, b) => n + (latest(b).empty ? 0 : latest(b).lineCount), 0),
    qty: r.bins.reduce((n, b) => n + (latest(b).empty ? 0 : latest(b).quantity), 0),
  }))
  if (!rows.length) return null
  const cols = { loc: (r) => r.loc, count: (r) => r.count, names: (r) => r.names || null, lines: (r) => r.lines, qty: (r) => r.qty, status: (r) => (r.count ? 'Counted' : 'No bins counted') }
  const sorted = sortRows(rows, cols[sort.col] || cols.loc, sort.dir)
  const none = rows.filter((r) => !r.count)
  const Th = ({ col, className = '', children }) => (
    <th className={`sortable ${className}`} onClick={() => setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 }))}
      aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
      {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
    </th>
  )
  const exportLocs = () => downloadXlsx(`${c.countId} locations`, 'Locations', [
    ['Location', 'Bins counted', 'Bins', 'Lines', 'Qty', 'Status'],
    ...sorted.map((r) => [r.loc, r.count, r.names, r.lines, r.qty, cols.status(r)]),
  ])
  return (
    <div className="card"><header><h2>Locations</h2><span className="grow" />
      <button className="btn" onClick={exportLocs}>Export to Excel</button></header>
      <div className="scroll"><table><thead><tr><Th col="loc">Location</Th><Th col="count" className="num">Bins counted</Th><Th col="names">Bins</Th><Th col="lines" className="num">Lines</Th><Th col="qty" className="num">Qty</Th><Th col="status">Status</Th></tr></thead><tbody>
        {sorted.map((r) => (
          <tr key={r.loc} className={r.count ? '' : 'nobins'}>
            <td className="iid">{r.loc}</td>
            <td className="num">{r.count}</td>
            <td className="iid">{r.names || '—'}</td>
            <td className="num">{r.lines}</td>
            <td className="num">{r.qty}</td>
            <td>{r.count ? <span className="ltag lok">Counted</span> : <span className="ltag lwarn">No bins counted</span>}</td>
          </tr>
        ))}
      </tbody></table></div>
      {none.length > 0 && <p className="note pad">{none.map((r) => r.loc).join(', ')}: nothing was counted there, so {none.length === 1 ? 'its' : 'their'} D365 on-hand is not changed by this count.</p>}
    </div>
  )
}
