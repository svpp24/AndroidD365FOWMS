import { useState } from 'react'
import { api } from '../api.js'
import { Loaded, LogTable } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when, money, downloadXlsx } from '../labels.js'

const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId', 'wmsLocationId']
const keyOf = (l) => [l.itemId, ...DIMS.map((d) => l[d] || '')].join('|')
const dimsText = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' Â· ')

export default function BinVersions({ company, route, go, run, say }) {
  const [busy, setBusy] = useState(false)
  // Grid sorting (user, 3 Dec 2026): any column, click again to reverse; blanks always last.
  const [sort, setSort] = useState({ col: 'item', dir: 1 })
  // Only the lines where a version's count differs from on-hand (user, 3 Dec 2026).
  const [onlyVariance, setOnlyVariance] = useState(false)
  // The bin and the lines of every version of it.
  const q = useLoad(async () => {
    const d = await api.count(company, route.id)
    const bin = d.bins.find((b) => b.binId === route.bin)
    if (!bin) return { count: d.count, bin: null, lines: {} }
    const all = await Promise.all((bin.versions || []).map((v) => api.version(company, route.id, route.bin, v.number).then((ls) => [v.number, ls || []])))
    return { count: d.count, bin, lines: Object.fromEntries(all) }
  }, [company, route.id, route.bin])
  const log = useLoad(() => api.countLog(company, route.id), [company, route.id])

  return (<>
    <div className="crumb"><a onClick={() => go('review', { id: route.id })}>Review {route.id}</a> â€º {route.bin}</div>
    <Loaded q={q}>{({ count: c, bin: b, lines }) => {
      if (!b) return <div className="warn">Bin {route.bin} is not in {route.id}.</div>
      const versions = b.versions || []
      const latest = versions.length ? versions[versions.length - 1].number : 0
      // Every item/dimension row seen in any version, in first-seen order.
      const rows = new Map()
      versions.forEach((v) => (lines[v.number] || []).forEach((l) => { if (!rows.has(keyOf(l))) rows.set(keyOf(l), l) }))
      // On-hand: from the newest version that has a reading for the row.
      const onHand = (k) => {
        for (let i = versions.length - 1; i >= 0; i--) {
          const l = (lines[versions[i].number] || []).find((x) => keyOf(x) === k)
          if (l && l.onHand !== null && l.onHand !== undefined) return l.onHand
        }
        return null
      }
      // Unit cost: from any version's line for the row (the item's cost price, the same in each).
      const unitCost = (k) => {
        for (let i = versions.length - 1; i >= 0; i--) {
          const l = (lines[versions[i].number] || []).find((x) => keyOf(x) === k)
          if (l && l.unitCost !== null && l.unitCost !== undefined) return l.unitCost
        }
        return null
      }
      const closed = ['JournalWaiting', 'JournalCreated', 'Posted', 'Cancelled'].includes(c.state)
      const accept = async (n) => {
        setBusy(true)
        const r = await run(() => api.acceptBin(company, c.countId, b.binId, n), `v${n} accepted for ${b.binId}.`)
        setBusy(false)
        if (r) go('review', { id: c.countId })
      }
      const recount = async () => {
        setBusy(true)
        const r = await run(() => api.recount(company, c.countId, [b.binId]), `Another recount asked for ${b.binId}: v${latest + 1}.`)
        setBusy(false)
        if (r) go('review', { id: c.countId })
      }
      return (<>
        <h1>Bin {b.binId} Â· {c.countId}</h1>
        {!versions.length && <div className="warn">Nobody has counted this bin yet.</div>}
        {versions.length > 0 && (() => {
          // One grid (user, 3 Dec 2026): a row per item, D365FO on-hand beside every version's count.
          const qtyIn = (v, k) => (v.empty ? 0 : (lines[v.number] || []).find((x) => keyOf(x) === k)?.quantity ?? null)
          const signed = (n, f = (x) => x) => (n > 0 ? '+' : '') + f(n)
          const cls = (n) => (n < 0 ? 'diff' : n > 0 ? 'pos' : '')
          const keys = [...rows.keys()]
          const totalOnHand = keys.reduce((t, k) => t + (onHand(k) ?? 0), 0)
          const total = (v) => keys.reduce((t, k) => t + (qtyIn(v, k) ?? 0), 0)
          const last = versions[versions.length - 1]
          const prevV = versions.length > 1 ? versions[versions.length - 2] : null
          const data = [...rows.entries()].map(([k, row]) => {
            const oh = onHand(k)
            const cost = unitCost(k)
            const now = qtyIn(last, k)
            const prev = prevV ? qtyIn(prevV, k) : null
            const variance = now !== null && oh !== null ? now - oh : null
            const qty = Object.fromEntries(versions.map((v) => [v.number, qtyIn(v, k)]))
            return { k, row, oh, cost, now, prev, variance, qty,
              change: now === null && prev === null ? null : (now ?? 0) - (prev ?? 0),
              value: variance === null || cost === null ? null : variance * cost }
          })
          const varied = (d) => d.oh !== null && versions.some((v) => d.qty[v.number] !== null && d.qty[v.number] !== d.oh)
          const shown = onlyVariance ? data.filter(varied) : data
          const getter = {
            item: (d) => d.row.itemId + ' ' + dimsText(d.row), unit: (d) => d.row.unitId || null, onhand: (d) => d.oh,
            change: (d) => d.change, variance: (d) => d.variance, cost: (d) => d.cost, value: (d) => d.value,
          }
          const get = sort.col.startsWith('v:') ? (d) => d.qty[sort.col.slice(2)] : (getter[sort.col] || getter.item)
          shown.sort((a, b) => {
            const x = get(a); const y = get(b)
            if (x === null || x === undefined) return y === null || y === undefined ? 0 : 1
            if (y === null || y === undefined) return -1
            return (typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true })) * sort.dir
          })
          const Th = ({ col, className = '', children }) => (
            <th className={`sortable ${className}`} onClick={() => setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 }))}
              aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
              {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' â–²' : ' â–¼'}</span>}
            </th>
          )
          return (
            <div className="card"><header><h2>Lines</h2><span className="grow" />
              <button className="btn" onClick={() => downloadXlsx(`${c.countId} ${b.binId}`, b.binId, [
                ['Item', 'Dimensions', 'Unit', 'On-hand', ...versions.map((v) => `v${v.number}${v.countedBy ? ' ' + v.countedBy : ''}`),
                  ...(prevV ? [`Change v${prevV.number}-v${latest}`] : []), `Variance v${latest}`, 'Unit cost', 'Variance value'],
                ...shown.map((d) => [d.row.itemId, dimsText(d.row), d.row.unitId || '', d.oh ?? '', ...versions.map((v) => d.qty[v.number] ?? ''),
                  ...(prevV ? [d.change ?? ''] : []), d.variance ?? '', d.cost ?? '', d.value ?? '']),
              ])}>Export to Excel</button>
              <label className="cb"><input type="checkbox" checked={onlyVariance} onChange={(e) => setOnlyVariance(e.target.checked)} /><span>Only lines with variance ({data.filter(varied).length} of {data.length})</span></label>
            </header><div className="scroll"><table className="vgrid"><thead>
              <tr>
                <Th col="item">Item</Th><Th col="unit">Unit</Th><Th col="onhand" className="num">On-hand</Th>
                {versions.map((v) => (
                  <Th key={v.number} col={`v:${v.number}`} className={`num ${v.number === latest ? 'vcur' : ''}`}>
                    v{v.number}{b.acceptedVersion === v.number ? ' âœ“' : ''}
                    <div className="note">{[v.countedBy, when(v.submitted)].filter(Boolean).join(' Â· ')}</div>
                    <div className="note">{[v.number === latest ? 'latest' : '', b.acceptedVersion === v.number ? 'accepted' : '', v.isRecount ? 'recount' : '', v.empty ? 'marked empty' : ''].filter(Boolean).join(' Â· ')}</div>
                  </Th>
                ))}
                {versions.length > 1 && <Th col="change" className="num">Change v{versions[versions.length - 2].number}â†’v{latest}</Th>}
                <Th col="variance" className="num">Variance v{latest}</Th><Th col="cost" className="num">Unit cost</Th><Th col="value" className="num">Variance value</Th>
              </tr>
            </thead><tbody>
              {shown.map(({ k, row, oh, cost, now, prev, variance }) => {
                return (
                  <tr key={k}>
                    <td><span className="iid">{row.itemId}</span>{dimsText(row) && <div className="note">{dimsText(row)}</div>}</td>
                    <td>{row.unitId || 'â€”'}</td>
                    <td className="num">{oh === null ? <span className="note">not read yet</span> : oh}</td>
                    {versions.map((v) => {
                      const qn = qtyIn(v, k)
                      return <td key={v.number} className={`num ${v.number === latest ? 'vcur' : ''} ${qn !== null && oh !== null && qn !== oh ? 'diff' : ''}`}>{qn === null ? 'â€”' : qn}{qn !== null && oh !== null && qn !== oh && <div className="note">{signed(qn - oh)}</div>}</td>
                    })}
                    {versions.length > 1 && <td className={`num ${cls((now ?? 0) - (prev ?? 0))}`}>{now === null && prev === null ? 'â€”' : now === prev ? '0' : signed((now ?? 0) - (prev ?? 0))}</td>}
                    <td className={`num ${cls(variance ?? 0)}`}>{variance === null ? 'â€”' : variance === 0 ? '0' : signed(variance)}</td>
                    <td className="num">{cost === null ? 'â€”' : money(cost, true)}</td>
                    <td className={`num ${cls(variance ?? 0)}`}>{variance === null || cost === null ? 'â€”' : variance === 0 ? money(0) : signed(variance * cost, money)}</td>
                  </tr>
                )
              })}
              {rows.size > 0 && !shown.length && <tr><td colSpan={versions.length + 7} className="empty">No line differs from on-hand.</td></tr>}
              {!rows.size && <tr><td colSpan={versions.length + 7} className="empty">{versions.every((v) => v.empty) ? 'Every version marked the bin empty.' : 'No lines.'}</td></tr>}
            </tbody>{rows.size > 0 && <tfoot><tr>
              <th>Total</th><th />
              <th className="num">{totalOnHand}</th>
              {versions.map((v) => <th key={v.number} className={`num ${v.number === latest ? 'vcur' : ''}`}>{total(v)}{v.value !== null && v.value !== undefined && <div className="note">{money(v.value)}</div>}</th>)}
              {versions.length > 1 && <th className="num">{signed(total(last) - total(versions[versions.length - 2]))}</th>}
              <th className={`num ${cls(total(last) - totalOnHand)}`}>{signed(total(last) - totalOnHand)}</th><th />
              <th className={`num ${cls(last.varianceValue ?? 0)}`}>{last.varianceValue === null || last.varianceValue === undefined ? 'â€”' : signed(last.varianceValue, money)}</th>
            </tr></tfoot>}</table></div></div>
          )
        })()}
        {!closed && versions.length > 0 && (
          <div className="acts mt">
            {[...versions].reverse().map((v) => <button key={v.number} className={v.number === latest ? 'btn p' : 'btn'} disabled={busy || b.acceptedVersion === v.number} onClick={() => accept(v.number)}>Accept v{v.number}</button>)}
            <button className="btn v" disabled={busy || b.state === 'RecountRequested'} onClick={recount}>Recount again</button>
          </div>
        )}
        {b.state === 'RecountRequested' && <p className="note mt">Recount out: v{latest + 1}.</p>}
        <div className="card mt"><header><h2>History</h2></header>
          <Loaded q={log}>{(rowsLog) => <LogTable rows={rowsLog.filter((r) => new RegExp(`(^|[^A-Z0-9._-])${b.binId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}([^A-Z0-9._-]|$)`).test(r.what || ''))} />}</Loaded></div>
      </>)
    }}</Loaded>
  </>)
}
