import { Fragment, useState } from 'react'
import { api } from '../api.js'
import { Chip, Loaded, LocTag, Pill, Round, Tiles, VarianceTag } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { typeLabel, money, downloadXlsx, sortRows } from '../labels.js'

/**
 * Items by location (user, 3 Dec 2026): every item of the count per location, whatever bin it was in.
 * The latest round of every bin, added together per item and location; on-hand per item and location.
 */
const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId']
const dimsText = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' · ')
const sum = (a) => a.reduce((t, x) => t + x, 0)
const signed = (n, f = (x) => x) => (n > 0 ? '+' : n < 0 ? '−' : '') + f(Math.abs(n))
const cls = (n) => (n < 0 ? 'diff' : n > 0 ? 'pos' : '')

export default function LocationItems({ company, route, go }) {
  const q = useLoad(async () => {
    const d = await api.count(company, route.id)
    const live = d.bins.filter((b) => b.state !== 'Deleted' && b.versions?.length)
    const [lines, names, locs] = await Promise.all([
      Promise.all(live.map((b) => { const v = b.versions[b.versions.length - 1]; return v.empty ? [] : api.version(company, route.id, b.binId, v.number).then((ls) => ls || []) })),
      api.itemNames(company, route.id).catch(() => ({})),
      d.count.location ? Promise.resolve([d.count.location]) : api.locations(company, d.count.store).catch(() => []),
    ])
    return { count: d.count, bins: live, lines, names: names || {}, locs: locs || [] }
  }, [company, route.id])
  const [view, setView] = useState('grouped')
  const [filter, setFilter] = useState('all')
  const [find, setFind] = useState('')
  const [open, setOpen] = useState(null)
  const [sort, setSort] = useState({ col: 'loc', dir: 1 })

  return (<>
    <div className="crumb"><a onClick={() => go('queue')}>To review</a> › <a onClick={() => go('review', { id: route.id })}>{route.id}</a> › Items by location</div>
    <Loaded q={q}>{({ count: c, bins, lines, names, locs }) => {
      // Where each bin is: its latest round's location, else the bin's.
      const binLoc = (b) => (b.versions[b.versions.length - 1].location || b.location || '').trim()
      const rowsBy = new Map()
      bins.forEach((b, i) => {
        for (const l of lines[i]) {
          const loc = (l.wmsLocationId || binLoc(b) || '').trim()
          const k = [loc.toUpperCase(), l.itemId.toUpperCase(), ...DIMS.map((d) => (l[d] || '').toUpperCase())].join('|')
          const r = rowsBy.get(k) || { k, loc, row: l, qty: 0, onHand: null, cost: null, bins: {} }
          r.qty += Number(l.quantity) || 0
          r.bins[b.binId] = (r.bins[b.binId] || 0) + (Number(l.quantity) || 0)
          if (r.onHand === null && l.onHand !== null && l.onHand !== undefined) r.onHand = Number(l.onHand)
          if (r.cost === null && l.unitCost !== null && l.unitCost !== undefined) r.cost = Number(l.unitCost)
          rowsBy.set(k, r)
        }
      })
      const rows = [...rowsBy.values()].map((r) => {
        const vq = r.onHand === null ? null : r.qty - r.onHand
        return { ...r, vq, vv: vq === null || r.cost === null ? null : vq * r.cost, nBins: Object.keys(r.bins).length }
      }).sort((a, b) => a.row.itemId.localeCompare(b.row.itemId, undefined, { numeric: true }) || dimsText(a.row).localeCompare(dimsText(b.row)))
      // Locations: the store's, those counted in, and "no location" when some lines have none.
      const locMap = new Map()
      for (const l of locs) locMap.set(l.toUpperCase(), l)
      for (const r of rows) if (r.loc && !locMap.has(r.loc.toUpperCase())) locMap.set(r.loc.toUpperCase(), r.loc)
      for (const b of bins) { const l = binLoc(b); if (l && !locMap.has(l.toUpperCase())) locMap.set(l.toUpperCase(), l) }
      const allLocs = [...locMap.values()].sort((a, b) => a.localeCompare(b, undefined, { numeric: true }))
      if (rows.some((r) => !r.loc)) allLocs.push('')
      const binsAt = (l) => bins.filter((b) => binLoc(b).toUpperCase() === l.toUpperCase())
      const rowsAt = (l) => rows.filter((r) => r.loc.toUpperCase() === l.toUpperCase())
      const noBins = allLocs.filter((l) => l && !binsAt(l).length && !rowsAt(l).length)
      const opened = open ?? new Set(allLocs.slice(0, 1))
      const FILTERS = [['all', 'All', () => true], ['over', 'Over', (r) => r.vq > 0], ['short', 'Short', (r) => r.vq < 0], ['multi', 'In more than one bin', (r) => r.nBins > 1]]
      const pass = (r) => FILTERS.find((f) => f[0] === filter)[2](r)
        && (!find || `${r.row.itemId} ${names[r.row.itemId] || ''} ${dimsText(r.row)}`.toLowerCase().includes(find.toLowerCase()))
      const shown = rows.filter(pass)
      const tot = (rs, f) => sum(rs.map((r) => f(r) ?? 0))
      const BinTags = ({ r }) => <div className="bins">{Object.entries(r.bins).sort().map(([b, n]) => <span key={b} className="st loc">{b} · {n}</span>)}</div>
      const Item = ({ r }) => <><span className="iid">{r.row.itemId}</span>{names[r.row.itemId] && <div className="note">{names[r.row.itemId]}</div>}{dimsText(r.row) && <div className="note">{dimsText(r.row)}</div>}</>
      const Num = ({ n, money: m, sign }) => <td className={`num ${sign ? cls(n ?? 0) : ''}`}>{n === null || n === undefined ? '—' : sign ? (n === 0 ? (m ? money(0) : '0') : signed(n, m ? money : undefined)) : m ? money(n, true) : n}</td>
      const toggle = (l) => { const s = new Set(opened); if (s.has(l)) s.delete(l); else s.add(l); setOpen(s) }
      const exportAll = () => downloadXlsx(`${c.countId} items by location`, 'Items by location', [
        ['Location', 'Item', 'Name', 'Dimensions', 'Bins', 'On-hand', 'Counted', 'Variance', 'Unit cost', 'Variance value'],
        ...sortRows(shown, (r) => `${r.loc || '~'} ${r.row.itemId}`, 1).map((r) => [r.loc, r.row.itemId, names[r.row.itemId] || '', dimsText(r.row),
          Object.entries(r.bins).map(([b, n]) => `${b}: ${n}`).join(', '), r.onHand ?? '', r.qty, r.vq ?? '', r.cost ?? '', r.vv ?? '']),
      ])
      const flatCols = { loc: (r) => r.loc || null, item: (r) => r.row.itemId, onhand: (r) => r.onHand, qty: (r) => r.qty, vq: (r) => r.vq, vv: (r) => r.vv }
      const Th = ({ col, className = '', children }) => (
        <th className={`sortable ${className}`} onClick={() => setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 }))}
          aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
          {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
        </th>
      )
      return (<>
        <div className="titlerow"><Chip>{c.store}</Chip><h1>Items by location · {c.countId}</h1><Pill s={c.state} /></div>
        <div className="chips-row"><span className="st navy">{typeLabel(c.type)}</span>{c.location ? <LocTag loc={c.location} /> : <span className="st grey">All locations</span>}</div>
        <Tiles items={[
          ['Locations', allLocs.filter(Boolean).length],
          ['Locations with no bins counted', noBins.length, noBins.length ? 'amber' : ''],
          ['Items', new Set(rows.map((r) => r.row.itemId.toUpperCase())).size],
          [`Counted (on-hand ${tot(rows, (r) => r.onHand)})`, tot(rows, (r) => r.qty)],
          ['Variance value', signed(tot(rows, (r) => r.vv), money), tot(rows, (r) => r.vv) < 0 ? 'red' : ''],
        ]} />
        {(() => { const nl = bins.filter((b, i) => lines[i].some((l) => !(l.wmsLocationId || binLoc(b)))).map((b) => b.binId); return nl.length > 0 && <div className="warn mb">Some items have no location. Ask a recount of {nl.join(', ')} to place them.</div> })()}
        <div className="seg">{[['grouped', 'By location'], ['flat', 'One list']].map(([k, t]) => <button key={k} className={view === k ? 'on' : ''} onClick={() => setView(k)}>{t}</button>)}</div>
        <div className="card"><header><h2>Items</h2><span className="note">Latest round of every bin, added together per item and location.</span><span className="grow" />
          <input type="search" placeholder="Find an item" value={find} onChange={(e) => setFind(e.target.value)} aria-label="Find an item" />
          {view === 'grouped' && <button className="btn" onClick={() => setOpen(opened.size === allLocs.length ? new Set() : new Set(allLocs))}>{opened.size === allLocs.length ? 'Collapse all' : 'Expand all'}</button>}
          <button className="btn" disabled={!rows.length} onClick={exportAll}>Export to Excel</button>
        </header>
          <div className="ftags">{FILTERS.map(([k, t, f]) => <button key={k} className={filter === k ? 'on' : ''} onClick={() => setFilter(k)}>{t} ({rows.filter(f).length})</button>)}</div>
          <div className="scroll"><table className="locitems">
            {view === 'grouped' ? (<>
              <thead><tr><th>Location / item</th><th>Bins</th><th className="num">On-hand</th><th className="num">Counted</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Variance value</th><th>Status</th></tr></thead>
              <tbody>{allLocs.map((l) => {
                const all = rowsAt(l); const rs = all.filter(pass); const bs = binsAt(l); const on = opened.has(l)
                return (<Fragment key={l || '~'}>
                  <tr className={`grp ${on ? 'open' : ''}`} onClick={() => toggle(l)}>
                    <td><span className="grp" style={{ display: 'inline-flex', gap: 8, alignItems: 'center' }}><button className="twist" aria-label={on ? 'Collapse' : 'Expand'}>{on ? '▾' : '▸'}</button><LocTag loc={l} /><span className="note">{all.length} item(s)</span></span></td>
                    <td><div className="bins">{bs.length ? bs.map((b) => <Fragment key={b.binId}><span className="st loc">{b.binId}</span><Round i={b.versions.length - 1} /></Fragment>) : l ? <span className="st red">No bins counted</span> : null}</div></td>
                    <Num n={all.length ? tot(all, (r) => r.onHand) : null} /><td className="num"><b>{all.length ? tot(all, (r) => r.qty) : '—'}</b></td>
                    <Num n={all.length ? tot(all, (r) => r.vq) : null} sign /><td />
                    <Num n={all.length ? tot(all, (r) => r.vv) : null} sign money /><td />
                  </tr>
                  {on && rs.map((r) => (
                    <tr key={r.k} className="kid"><td><Item r={r} /></td><td><BinTags r={r} /></td><Num n={r.onHand} /><td className="num"><b>{r.qty}</b></td>
                      <Num n={r.vq} sign /><Num n={r.cost} money /><Num n={r.vv} sign money /><td><VarianceTag v={r.vq} /></td></tr>
                  ))}
                  {on && all.length > 0 && !rs.length && <tr className="kid"><td colSpan="8" className="empty">No item here matches.</td></tr>}
                </Fragment>)
              })}
              {!allLocs.length && <tr><td colSpan="8" className="empty">Nothing counted yet.</td></tr>}</tbody>
            </>) : (<>
              <thead><tr><Th col="loc">Location</Th><Th col="item">Item</Th><th>Bins</th><Th col="onhand" className="num">On-hand</Th><Th col="qty" className="num">Counted</Th><Th col="vq" className="num">Variance</Th><Th col="vv" className="num">Variance value</Th><th>Status</th></tr></thead>
              <tbody>{sortRows(shown, flatCols[sort.col] || flatCols.loc, sort.dir).map((r) => (
                <tr key={r.k}><td><LocTag loc={r.loc} /></td><td><Item r={r} /></td><td><BinTags r={r} /></td><Num n={r.onHand} /><td className="num"><b>{r.qty}</b></td>
                  <Num n={r.vq} sign /><Num n={r.vv} sign money /><td><VarianceTag v={r.vq} /></td></tr>
              ))}
              {filter === 'all' && !find && noBins.map((l) => <tr key={'nb' + l}><td><LocTag loc={l} /></td><td colSpan="7"><span className="st red">No bins counted</span></td></tr>)}
              {!shown.length && (filter !== 'all' || find) && <tr><td colSpan="8" className="empty">No item matches.</td></tr>}</tbody>
            </>)}
          </table></div>
          {noBins.length > 0 && <p className="note pad">{noBins.join(', ')}: nothing was counted there, so {noBins.length === 1 ? 'its' : 'their'} D365 on-hand is not changed by this count.</p>}
        </div>
      </>)
    }}</Loaded>
  </>)
}
