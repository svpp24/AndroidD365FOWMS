import { useState } from 'react'
import { api } from '../api.js'
import { Loaded, LocTag, LogTable, Pager, Pill, RecountsUsed, Round, VarianceTag, roundName } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { REVIEW_BIN_STATE, when, money, downloadXlsx } from '../labels.js'

// One row per item in the bin (user, 3 Dec 2026): the location is shown once for the bin, so it is not part of the row key.
const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId']
const keyOf = (l) => [l.itemId, ...DIMS.map((d) => l[d] || '')].join('|').toUpperCase()
const stockKey = (l) => keyOf(l) + '|' + (l.wmsLocationId || '').toUpperCase()
const dimsText = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' · ')
const sum = (a) => a.reduce((t, x) => t + x, 0)

export default function BinVersions({ company, route, go, run }) {
  const [busy, setBusy] = useState(false)
  // Grid sorting (user, 3 Dec 2026): any column, click again to reverse; blanks always last.
  const [sort, setSort] = useState({ col: 'item', dir: 1 })
  const [onlyVariance, setOnlyVariance] = useState(false)
  // Lines per page (user, 4 Dec 2026): one bin's rounds are loaded whole; the grid shows a page at a time.
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const q = useLoad(async () => {
    const d = await api.count(company, route.id)
    const bin = d.bins.find((b) => b.binId === route.bin)
    if (!bin) return { count: d.count, bin: null, lines: {}, max: d.maxRecounts, names: {}, pageSize: d.pageSize || 100 }
    const [all, names] = await Promise.all([
      Promise.all((bin.versions || []).map((v) => api.version(company, route.id, route.bin, v.number).then((ls) => [v.number, ls || []]))),
      api.itemNames(company, route.id).catch(() => ({})),
    ])
    return { count: d.count, bin, lines: Object.fromEntries(all), max: d.maxRecounts, names: names || {}, pageSize: d.pageSize || 100 }
  }, [company, route.id, route.bin])
  const log = useLoad(() => api.countLog(company, route.id), [company, route.id])

  return (<>
    <div className="crumb"><a onClick={() => go('review', { id: route.id })}>Review {route.id}</a> › {route.bin}</div>
    <Loaded q={q}>{({ count: c, bin: b, lines, max, names, pageSize }) => {
      if (!b) return <div className="warn">Bin {route.bin} is not in {route.id}.</div>
      const versions = b.versions || []
      const last = versions.length - 1
      const lastV = versions[last]
      const used = Math.max(0, versions.length - 1)
      const atLimit = !!max && used >= max
      const location = (lastV?.location || b.location || '').trim()
      const closed = ['JournalWaiting', 'JournalCreated', 'Posted', 'Cancelled'].includes(c.state)
      const nameOf = (n) => roundName(versions.findIndex((v) => v.number === n))
      const accept = async (n) => {
        setBusy(true)
        const r = await run(() => api.acceptBin(company, c.countId, b.binId, n), `${nameOf(n)} accepted for ${b.binId}.`)
        setBusy(false)
        if (r) go('review', { id: c.countId })
      }
      const recount = async () => {
        setBusy(true)
        const r = await run(() => api.recount(company, c.countId, [b.binId]), `${roundName(versions.length)} asked for ${b.binId}.`)
        setBusy(false)
        if (r) go('review', { id: c.countId })
      }
      // Rows: every item seen in any round; each round's scans of it are added up.
      const rows = new Map()
      versions.forEach((v) => (lines[v.number] || []).forEach((l) => { if (!rows.has(keyOf(l))) rows.set(keyOf(l), l) }))
      const scans = (v, k) => (v.empty ? [] : (lines[v.number] || []).filter((x) => keyOf(x) === k).map((x) => Number(x.quantity) || 0))
      const qtyIn = (v, k) => { const s = scans(v, k); return v.empty ? 0 : s.length ? sum(s) : null }
      // On-hand per stock key from the newest round that read it, added over the item's locations.
      const reading = (k, f) => {
        const by = new Map()
        for (let i = versions.length - 1; i >= 0; i--)
          for (const l of lines[versions[i].number] || [])
            if (keyOf(l) === k && l[f] !== null && l[f] !== undefined && !by.has(stockKey(l))) by.set(stockKey(l), Number(l[f]))
        return by.size ? [...by.values()] : null
      }
      const data = [...rows.entries()].map(([k, row]) => {
        const ohs = reading(k, 'onHand'); const oh = ohs ? sum(ohs) : null
        const costs = reading(k, 'unitCost'); const cost = costs ? costs[0] : null
        const per = versions.map((v) => qtyIn(v, k))
        const now = lastV ? per[last] : null
        // An item missing from the latest round is not in the journal for this bin, so it has no variance.
        const variance = oh === null || now === null ? null : now - oh
        return { k, row, oh, cost, per, now, variance, value: variance === null || cost === null ? null : variance * cost }
      })
      const varied = (d) => d.variance !== null && d.variance !== 0
      const shown = onlyVariance ? data.filter(varied) : data
      const getter = {
        item: (d) => d.row.itemId + ' ' + dimsText(d.row), unit: (d) => d.row.unitId || null, onhand: (d) => d.oh,
        variance: (d) => d.variance, cost: (d) => d.cost, value: (d) => d.value,
      }
      const get = sort.col.startsWith('r:') ? (d) => d.per[Number(sort.col.slice(2))] : (getter[sort.col] || getter.item)
      shown.sort((a, z) => {
        const x = get(a); const y = get(z)
        if (x === null || x === undefined) return y === null || y === undefined ? 0 : 1
        if (y === null || y === undefined) return -1
        return (typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true })) * sort.dir
      })
      const signed = (n, f = (x) => x) => (n > 0 ? '+' : n < 0 ? '−' : '') + f(Math.abs(n))
      const cls = (n) => (n < 0 ? 'diff' : n > 0 ? 'pos' : '')
      const Th = ({ col, className = '', children }) => (
        <th className={`sortable ${className}`} onClick={() => { setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 })); setPage(1) }}
          aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
          {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
        </th>
      )
      const per = size || pageSize
      const pages = Math.max(1, Math.ceil(shown.length / per))
      const at = Math.min(page, pages)
      const onPage = shown.slice((at - 1) * per, at * per)
      const pager = shown.length > Math.min(per, 50) && <Pager page={at} pages={pages} total={shown.length} size={per} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
      const totOh = sum(data.map((d) => d.oh ?? 0))
      const totVar = sum(data.map((d) => d.variance ?? 0))
      const totVal = sum(data.map((d) => d.value ?? 0))
      const exportLines = () => downloadXlsx(`${c.countId} ${b.binId}`, b.binId, [
        ['Item', 'Name', 'Dimensions', 'Location', 'Unit', 'On-hand', ...versions.map((v, i) => `${roundName(i)}${v.countedBy ? ' ' + v.countedBy : ''}`), 'Variance', 'Unit cost', 'Variance value'],
        ...shown.map((d) => [d.row.itemId, names[d.row.itemId] || '', dimsText(d.row), location, d.row.unitId || '', d.oh ?? '', ...d.per.map((x) => x ?? ''), d.variance ?? '', d.cost ?? '', d.value ?? '']),
      ])
      return (<>
        <h1>Bin {b.binId} · {c.countId}</h1>
        <div className="chips-row">
          <LocTag loc={location} />
          {lastV && <Round i={last} />}
          <Pill s={b.state} map={REVIEW_BIN_STATE} />
          {b.acceptedVersion ? <span className="st green">{nameOf(b.acceptedVersion)} accepted</span> : null}
          {versions.length > 0 && <RecountsUsed used={used} max={max} />}
        </div>
        {!versions.length && <div className="warn">Nobody has counted this bin yet.</div>}
        {versions.length > 0 && (
          <div className="card"><header><h2>Lines</h2><span className="note">{data.length} item(s)</span><span className="grow" />
            <label className="cb"><input type="checkbox" checked={onlyVariance} onChange={(e) => { setOnlyVariance(e.target.checked); setPage(1) }} /><span>Only lines with variance ({data.filter(varied).length} of {data.length})</span></label>
            <button className="btn" onClick={exportLines}>Export to Excel</button>
          </header>{pager && <div className="pager-top">{pager}</div>}<div className="scroll"><table className="vgrid"><thead>
            <tr>
              <Th col="item">Item</Th><Th col="unit">Unit</Th><Th col="onhand" className="num">On-hand</Th>
              {versions.map((v, i) => (
                <Th key={v.number} col={`r:${i}`} className={`num ${i === last ? 'vcur' : ''}`}>
                  <Round i={i} />{i === last && <span className="st teal">Latest</span>}{b.acceptedVersion === v.number && <span className="st green">Accepted</span>}{v.empty && <span className="st grey">Marked empty</span>}
                  <div className="note">{[v.countedBy, when(v.submitted)].filter(Boolean).join(' · ')}</div>
                </Th>
              ))}
              <Th col="variance" className="num">Variance</Th><Th col="cost" className="num">Unit cost</Th><Th col="value" className="num">Variance value</Th><th>Status</th>
            </tr>
          </thead><tbody>
            {onPage.map((d) => (
              <tr key={d.k}>
                <td><span className="iid">{d.row.itemId}</span>{names[d.row.itemId] && <div className="note">{names[d.row.itemId]}</div>}{dimsText(d.row) && <div className="note">{dimsText(d.row)}</div>}</td>
                <td>{d.row.unitId || '—'}</td>
                <td className="num">{d.oh === null ? <span className="note">not read yet</span> : d.oh}</td>
                {versions.map((v, i) => {
                  const s = scans(v, d.k)
                  const n = d.per[i]
                  return <td key={v.number} className={`num ${i === last ? 'vcur' : ''}`}>{n === null ? '—' : i === last ? <b>{n}</b> : n}{s.length > 1 && <div className="scans">{s.join(' + ')}</div>}</td>
                })}
                <td className={`num ${cls(d.variance ?? 0)}`}>{d.variance === null ? '—' : d.variance === 0 ? '0' : signed(d.variance)}</td>
                <td className="num">{d.cost === null ? '—' : money(d.cost, true)}</td>
                <td className={`num ${cls(d.value ?? 0)}`}>{d.value === null ? '—' : d.value === 0 ? money(0) : signed(d.value, money)}</td>
                <td>{d.now === null && lastV ? <span className="st grey">Not in {roundName(last)}</span> : <VarianceTag v={d.variance} />}</td>
              </tr>
            ))}
            {rows.size > 0 && !shown.length && <tr><td colSpan={versions.length + 7} className="empty">No line differs from on-hand.</td></tr>}
            {!rows.size && <tr><td colSpan={versions.length + 7} className="empty">{versions.every((v) => v.empty) ? 'Every round marked the bin empty.' : 'No lines.'}</td></tr>}
          </tbody>{rows.size > 0 && <tfoot><tr>
            <th>Total</th><th />
            <th className="num">{totOh}</th>
            {versions.map((v, i) => <th key={v.number} className={`num ${i === last ? 'vcur' : ''}`}>{sum(data.map((d) => d.per[i] ?? 0))}</th>)}
            <th className={`num ${cls(totVar)}`}>{signed(totVar)}</th><th />
            <th className={`num ${cls(totVal)}`}>{signed(totVal, money)}</th><th />
          </tr></tfoot>}</table></div>{pager}</div>
        )}
        {!closed && versions.length > 0 && (
          <div className="acts mt">
            {[...versions].map((v, i) => [v, i]).reverse().map(([v, i]) => <button key={v.number} className={i === last ? 'btn p' : 'btn'} disabled={busy || b.acceptedVersion === v.number} onClick={() => accept(v.number)}>Accept {roundName(i)}</button>)}
            <button className="btn v" disabled={busy || b.state === 'RecountRequested' || atLimit} onClick={recount}>Ask {roundName(versions.length)}</button>
            {atLimit && <span className="note">This bin has had all {max} recounts allowed (Count setup).</span>}
          </div>
        )}
        {b.state === 'RecountRequested' && <p className="note mt">{roundName(versions.length)} is out on the handhelds.</p>}
        <div className="card mt"><header><h2>History</h2></header>
          <Loaded q={log}>{(rowsLog) => <LogTable rows={rowsLog.filter((r) => new RegExp(`(^|[^A-Z0-9._-])${b.binId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}([^A-Z0-9._-]|$)`).test(r.what || ''))} />}</Loaded></div>
      </>)
    }}</Loaded>
  </>)
}
