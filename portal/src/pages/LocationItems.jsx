import { Fragment, useEffect, useRef, useState } from 'react'
import { api } from '../api.js'
import { Chip, LoadError, Loaded, Loading, LocTag, Pager, Pill, Round, Tiles, VarianceTag, Info } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { typeLabel, money, downloadXlsx } from '../labels.js'

/**
 * Items by location (user, 3 Dec 2026): every item of the count per location, whatever bin it was in.
 * The accepted round of every bin (its latest until one is accepted), added together per item and location; on-hand per item and location.
 * Built and paged on the server (user, 4 Dec 2026: "add the pager to items by location"): the browser
 * loads the location totals and one page of items at a time.
 */
const signed = (n, f = (x) => x) => (n > 0 ? '+' : n < 0 ? '−' : '') + f(Math.abs(n))
const cls = (n) => (n < 0 ? 'diff' : n > 0 ? 'pos' : '')
const FILTERS = [['all', 'All'], ['over', 'Over'], ['short', 'Short'], ['multi', 'In more than one bin']]

const Num = ({ n, money: m, sign }) => <td className={`num ${sign ? cls(n ?? 0) : ''}`}>{n === null || n === undefined ? '—' : sign ? (n === 0 ? (m ? money(0) : '0') : signed(n, m ? money : undefined)) : m ? money(n, true) : n}</td>
const BinTags = ({ r }) => <div className="bins">{Object.entries(r.bins).map(([b, n]) => <span key={b} className="st loc">{b} · {n}</span>)}</div>
const Item = ({ r }) => <><span className="iid">{r.itemId}</span>{r.name && <div className="note">{r.name}</div>}{r.dims && <div className="note">{r.dims}</div>}</>

export default function LocationItems({ company, route, go }) {
  const head = useLoad(async () => {
    const d = await api.count(company, route.id)
    const locs = d.count.location ? [d.count.location] : await api.locations(company, d.count.store).catch(() => [])
    return { count: d.count, locs: locs || [], pageSize: d.pageSize || 100 }
  }, [company, route.id])
  const [view, setView] = useState('grouped')
  const [filter, setFilter] = useState('all')
  const [find, setFind] = useState('')
  const [q, setQ] = useState('')
  const [open, setOpen] = useState(null)
  const [sort, setSort] = useState({ col: 'loc', dir: 1 })
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  // Find as you type, asked of the server once typing stops.
  useEffect(() => { const t = setTimeout(() => { setQ(find.trim()); setPage(1) }, 400); return () => clearTimeout(t) }, [find])
  const flat = view === 'flat'
  // The location totals cover every row whatever the page: kept from page 1, and the next pages are asked without
  // them (user, 6 Dec 2026: "make items by location page 2 faster too" - 2,500 locations were 90 KB of every page).
  const sumsKept = useRef(null)
  const kept = sumsKept.current?.key === `${company}|${route.id}` ? sumsKept.current.locations : null
  const list = useLoad(() => api.locationItems(company, route.id, flat ? { page, size, filter, q, sort: sort.col, dir: sort.dir, lean: page > 1 && kept ? 1 : '' } : { page: 1, size: 25, filter, q }),
    [company, route.id, flat, page, size, filter, q, sort.col, sort.dir])
  const [exporting, setExporting] = useState(false)

  return (<>
    <div className="crumb"><a onClick={() => go('queue')}>To review</a> › <a onClick={() => go('review', { id: route.id })}>{route.id}</a> › Items by location</div>
    <Loaded q={head}>{({ count: c, locs, pageSize }) => {
      const pg = list.data
      // Locations: those counted in (the server's totals) and the store's others, where no bin was counted.
      if (pg?.locations) sumsKept.current = { key: `${company}|${route.id}`, locations: pg.locations }
      const sums = pg?.locations || kept || []
      const known = new Set(sums.map((s) => s.loc.toUpperCase()))
      const noBins = pg ? locs.filter((l) => l && !known.has(l.toUpperCase())).sort((a, b) => a.localeCompare(b, undefined, { numeric: true })) : []
      const allLocs = [...sums.filter((s) => s.loc).map((s) => s.loc), ...noBins].sort((a, b) => a.localeCompare(b, undefined, { numeric: true }))
      if (sums.some((s) => !s.loc)) allLocs.push('')
      const sumOf = (l) => sums.find((s) => s.loc.toUpperCase() === l.toUpperCase())
      const opened = open ?? new Set(allLocs.slice(0, 1))
      const toggle = (l) => { const s = new Set(opened); if (s.has(l)) s.delete(l); else s.add(l); setOpen(s) }
      const t = pg?.totals
      const exportAll = async () => {
        setExporting(true)
        try {
          const all = await api.locationItems(company, route.id, { all: 1, filter, q, sort: 'loc', dir: 1 })
          downloadXlsx(`${c.countId} items by location`, 'Items by location', [
            ['Location', 'Item', 'Name', 'Dimensions', ...(c.noBins ? [] : ['Bins']), 'On-hand', 'Counted', 'Variance', 'Unit cost', 'Variance value'],
            ...all.rows.map((r) => [r.loc, r.itemId, r.name, r.dims, ...(c.noBins ? [] : [Object.entries(r.bins).map(([b, n]) => `${b}: ${n}`).join(', ')]), r.onHand ?? '', r.qty, r.vq ?? '', r.cost ?? '', r.vv ?? '']),
          ])
        } finally { setExporting(false) }
      }
      const Th = ({ col, className = '', children }) => (
        <th className={`sortable ${className}`} onClick={() => { setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 })); setPage(1) }}
          aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
          {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
        </th>
      )
      return (<>
        <div className="titlerow"><Chip>{c.store}</Chip><h1>Items by location · {c.countId}</h1><Pill s={c.state} /></div>
        <div className="chips-row"><span className="st navy">{typeLabel(c.type)}</span>{c.location ? <LocTag loc={c.location} /> : <span className="st grey">All locations</span>}</div>
        {t && <Tiles items={[
          ['Locations', allLocs.filter(Boolean).length],
          [c.noBins ? 'Locations not counted' : 'Locations with no bins counted', noBins.length, noBins.length ? 'amber' : ''],
          ['Items', t.items],
          [`Counted (on-hand ${t.onHand})`, t.counted],
          ['Variance value', signed(t.varianceValue, money), t.varianceValue < 0 ? 'red' : ''],
        ]} />}
        {pg?.noLocationBins?.length > 0 && <div className="warn mb">Some items have no location. Ask a recount of {pg.noLocationBins.join(', ')} to place them.</div>}
        <div className="seg">{[['grouped', 'By location'], ['flat', 'One list']].map(([k, tx]) => <button key={k} className={view === k ? 'on' : ''} onClick={() => { setView(k); setPage(1) }}>{tx}</button>)}</div>
        <div className="card"><header><h2>Items<Info label="Items">{c.noBins ? "Each location's accepted round, or its latest." : 'Accepted round of every bin (or its latest), added together per item and location.'}</Info></h2><span className="grow" />
          <input type="search" placeholder="Find an item" value={find} onChange={(e) => setFind(e.target.value)} aria-label="Find an item" />
          {!flat && <button className="btn" onClick={() => setOpen(opened.size === allLocs.length ? new Set() : new Set(allLocs))}>{opened.size === allLocs.length ? 'Collapse all' : 'Expand all'}</button>}
          <button className="btn" disabled={!pg?.filterCounts?.all || exporting} onClick={exportAll}>{exporting ? 'Exporting…' : 'Export to Excel'}</button>
        </header>
          <div className="ftags">{FILTERS.filter(([k]) => !c.noBins || k !== 'multi').map(([k, tx]) => <button key={k} className={filter === k ? 'on' : ''} onClick={() => { setFilter(k); setPage(1) }}>{tx}{pg ? ` (${pg.filterCounts[k]})` : ''}</button>)}</div>
          {list.error ? <LoadError error={list.error} retry={list.reload} /> : !pg ? <Loading /> : (<>
            {flat && <div className="pager-top"><Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="items" onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} /></div>}
            <div className="scroll"><table className="locitems">
              {!flat ? (<>
                <thead><tr><th>Location / item</th><th>{c.noBins ? 'Round' : 'Bins'}</th><th className="num">On-hand</th><th className="num">Counted</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Variance value</th><th>Status</th></tr></thead>
                <tbody>{allLocs.map((l) => {
                  const s = sumOf(l); const on = opened.has(l)
                  return (<Fragment key={l || '~'}>
                    <tr className={`grp ${on ? 'open' : ''}`} onClick={() => toggle(l)}>
                      <td><span className="grp" style={{ display: 'inline-flex', gap: 8, alignItems: 'center' }}><button className="twist" aria-label={on ? 'Collapse' : 'Expand'}>{on ? '▾' : '▸'}</button><LocTag loc={l} /><span className="note">{s?.items ?? 0} item(s)</span></span></td>
                      <td><div className="bins">{s?.bins.length ? s.bins.map((b) => <Fragment key={b.binId}>{!c.noBins && <span className="st loc">{b.binId}</span>}<Round i={b.round} /></Fragment>) : l ? <span className="st red">{c.noBins ? 'Not counted' : 'No bins counted'}</span> : null}</div></td>
                      <Num n={s?.items ? s.onHand : null} /><td className="num"><b>{s?.items ? s.counted : '—'}</b></td>
                      <Num n={s?.items ? s.variance : null} sign /><td />
                      <Num n={s?.items ? s.varianceValue : null} sign money /><td />
                    </tr>
                    {on && s?.items > 0 && <LocationRows noBins={c.noBins} company={company} id={route.id} loc={l} filter={filter} q={q} pageSize={pageSize} />}
                  </Fragment>)
                })}
                {!allLocs.length && <tr><td colSpan="8" className="empty">Nothing counted yet.</td></tr>}</tbody>
              </>) : (<>
                <thead><tr><Th col="loc">Location</Th><Th col="item">Item</Th>{!c.noBins && <th>Bins</th>}<Th col="onhand" className="num">On-hand</Th><Th col="qty" className="num">Counted</Th><Th col="vq" className="num">Variance</Th><Th col="vv" className="num">Variance value</Th><th>Status</th></tr></thead>
                <tbody>{pg.rows.map((r) => (
                  <tr key={r.key}><td><LocTag loc={r.loc} /></td><td><Item r={r} /></td>{!c.noBins && <td><BinTags r={r} /></td>}<Num n={r.onHand} /><td className="num"><b>{r.qty}</b></td>
                    <Num n={r.vq} sign /><Num n={r.vv} sign money /><td><VarianceTag v={r.vq} /></td></tr>
                ))}
                {filter === 'all' && !q && pg.page === pg.pages && noBins.map((l) => <tr key={'nb' + l}><td><LocTag loc={l} /></td><td colSpan="7"><span className="st red">{c.noBins ? 'Not counted' : 'No bins counted'}</span></td></tr>)}
                {!pg.rows.length && (filter !== 'all' || q) && <tr><td colSpan="8" className="empty">No item matches.</td></tr>}</tbody>
              </>)}
            </table></div>
            {flat && pg.total > 0 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="items" onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />}
          </>)}
          {noBins.length > 0 && <p className="note pad">{noBins.join(', ')}: nothing was counted there, so {noBins.length === 1 ? 'its' : 'their'} D365 on-hand is not changed by this count.</p>}
        </div>
      </>)
    }}</Loaded>
  </>)
}

/** One open location's items, a page at a time; its own pager when they don't fit one page. */
function LocationRows({ noBins, company, id, loc, filter, q, pageSize }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  useEffect(() => setPage(1), [filter, q])
  const rows = useLoad(() => api.locationItems(company, id, { loc: loc || '~', page, size: size || pageSize, filter, q, sort: 'item', lean: 1 }), [company, id, loc, page, size, filter, q])
  if (rows.error) return <tr className="kid"><td colSpan="8"><LoadError error={rows.error} retry={rows.reload} /></td></tr>
  if (!rows.data) return <tr className="kid"><td colSpan="8"><Loading /></td></tr>
  const pg = rows.data
  return (<>
    {pg.rows.map((r) => (
      <tr key={r.key} className="kid"><td><Item r={r} /></td><td>{!noBins && <BinTags r={r} />}</td><Num n={r.onHand} /><td className="num"><b>{r.qty}</b></td>
        <Num n={r.vq} sign /><Num n={r.cost} money /><Num n={r.vv} sign money /><td><VarianceTag v={r.vq} /></td></tr>
    ))}
    {!pg.rows.length && <tr className="kid"><td colSpan="8" className="empty">No item here matches.</td></tr>}
    {pg.pages > 1 && <tr className="kid"><td colSpan="8"><Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="items" onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} /></td></tr>}
  </>)
}
