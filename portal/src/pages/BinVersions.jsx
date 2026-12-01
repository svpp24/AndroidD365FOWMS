import { useState } from 'react'
import { api } from '../api.js'
import { Loaded, LogTable } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when, money } from '../labels.js'

const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId', 'wmsLocationId']
const keyOf = (l) => [l.itemId, ...DIMS.map((d) => l[d] || '')].join('|')
const dimsText = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' · ')

export default function BinVersions({ company, route, go, run, say }) {
  const [busy, setBusy] = useState(false)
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
    <div className="crumb"><a onClick={() => go('review', { id: route.id })}>Review {route.id}</a> › {route.bin}</div>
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
        <h1>Bin {b.binId} · {c.countId}</h1>
        {!versions.length && <div className="warn">Nobody has counted this bin yet.</div>}
        <div className="ver">
          {versions.map((v) => {
            const ls = lines[v.number] || []
            return (
              <div key={v.number} className={`vcard ${v.number === latest ? 'cur' : ''}`}>
                <h4>v{v.number} {v.number === latest ? <span className="st violet">Latest</span> : <span className="st grey">Earlier</span>}{b.acceptedVersion === v.number && <span className="st green">Accepted</span>}</h4>
                <div className="note">{[v.countedBy, v.deviceId, when(v.submitted), v.isRecount ? 'recount' : ''].filter(Boolean).join(' · ')}</div>
                {v.value !== null && v.value !== undefined && <div className="note">Value {money(v.value)}{v.varianceValue ? ` · variance ${v.varianceValue > 0 ? '+' : ''}${money(v.varianceValue)}` : ''}</div>}
                {v.empty ? <div className="note mt">Marked empty</div> : (
                  <table><tbody>{[...rows.entries()].map(([k, row]) => {
                    const l = ls.find((x) => keyOf(x) === k)
                    const diff = l && l.onHand !== null && l.onHand !== undefined && l.quantity !== l.onHand
                    return <tr key={k}><td><span className="iid">{row.itemId}</span>{dimsText(row) && <div className="note">{dimsText(row)}</div>}</td><td className={`num ${diff ? 'diff' : ''}`}>{l ? `${l.quantity}${l.unitId ? ` ${l.unitId}` : ''}` : '—'}</td></tr>
                  })}{!rows.size && <tr><td className="note">No lines.</td></tr>}</tbody></table>
                )}
              </div>
            )
          })}
          {rows.size > 0 && (
            <div className="vcard"><h4>D365FO on-hand</h4>
              <table><tbody>{[...rows.entries()].map(([k, row]) => {
                const oh = onHand(k)
                const cost = unitCost(k)
                return <tr key={k}><td><span className="iid">{row.itemId}</span>{dimsText(row) && <div className="note">{dimsText(row)}</div>}{cost !== null && <div className="note">unit cost {money(cost, true)}</div>}</td>
                  <td className="num">{oh === null ? <span className="note">not read yet</span> : oh}{oh !== null && cost !== null && <div className="note">{money(oh * cost)}</div>}</td></tr>
              })}</tbody></table></div>
          )}
        </div>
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
