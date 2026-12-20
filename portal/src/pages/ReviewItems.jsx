import { Fragment, useEffect, useState } from 'react'
import { api } from '../api.js'
import { LoadError, Loading, LocTag, Modal, Pager, Pill, Round, VarianceTag, Info } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { REVIEW_BIN_STATE, downloadXlsx, money, unitWords } from '../labels.js'

/**
 * The review's items (user, 15 Dec 2026: "it should display all the items counted, if expanded it should show drill down
 * of location, bins"): one line per item, all locations together; open it for its locations, and the bins in each.
 * A bin (or, in a count without bins, a location) can be ticked for a recount or opened here too.
 */
const FILTERS = [['all', 'All'], ['over', 'Over'], ['short', 'Short']]
const CAN_PICK = ['Counted', 'Empty', 'Accepted']
const blank = (n) => n === null || n === undefined
const signed = (n, f = (x) => x) => (n > 0 ? '+' : n < 0 ? '−' : '') + f(Math.abs(n))
const Var = ({ n, f }) => <td className={`num ${n < 0 ? 'diff' : n > 0 ? 'pos' : ''}`}>{blank(n) ? '—' : signed(n, f)}</td>
const OnHand = ({ n }) => <td className="num">{blank(n) ? <span className="note">not read yet</span> : n}</td>
const COLS = 9

/** The reason given for an item's difference (counting plan part C4): chosen from the company's list until the journal is created. */
function Reason({ r, why, cause, busy, choose }) {
  if (!r.vq) return null
  const given = why.items[r.key]?.reason || ''
  if (!given && why.within.includes(r.key)) return <span className="note">Within tolerance</span>
  if (!why.open) return given || <span className="note">—</span>
  const fits = !given && cause && why.reasons.find((x) => x.cause === cause.name)
  return (<>
    <select value={given} disabled={busy} aria-label={`Reason for ${r.itemId}`} onChange={(e) => choose(r, e.target.value)}>
      <option value="">Choose…</option>
      {given && !why.reasons.some((x) => x.name === given) && <option value={given}>{given}</option>}
      {why.reasons.map((x) => <option key={x.name} value={x.name}>{x.name}</option>)}
    </select>
    {fits && <button className="linkbtn" disabled={busy} onClick={() => choose(r, fits.name)}>Use “{fits.name}”</button>}
  </>)
}

/**
 * The likely cause of a difference (counting plan phase 2): what the middleware holds points to it, a person decides.
 * Shown to supervisors only; it never accepts or recounts anything.
 */
function CauseNote({ cause, go }) {
  if (!cause) return null
  if (cause.name === 'No cause found') return <div className="note">No cause found. Check by hand.{cause.ordersNote && ` ${cause.ordersNote}`}</div>
  const strength = cause.strength === 'Strong' ? 'strong match' : cause.strength === 'Possible' ? 'possible' : ''
  return (<div className="cause">
    <b>Likely: {cause.name}</b>{strength && <span className="note"> · {strength}</span>}
    <div className="note">{cause.evidence}</div>
    {cause.ordersNote && <div className="note">{cause.ordersNote}</div>}
    {cause.posting && (() => {
      const [page, label] = / is failed /.test(cause.evidence) ? ['failed', 'Open failed postings']
        : cause.name === 'Receipt not posted' ? ['purchase', 'Open purchase orders'] : ['transfer', 'Open transfer orders']
      return <button className="linkbtn" onClick={(e) => { e.stopPropagation(); go(page) }}>{label}</button>
    })()}
  </div>)
}

export default function ReviewItems({ company, c, bins, sel, setSel, go, stamp, act, busy }) {
  const w = unitWords(c)
  const [find, setFind] = useState('')
  const [q, setQ] = useState('')
  const [filter, setFilter] = useState('all')
  const [sort, setSort] = useState({ col: 'item', dir: 1 })
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const [open, setOpen] = useState(new Set())
  const [exporting, setExporting] = useState(false)
  const [asked, setAsked] = useState(null)
  useEffect(() => { const t = setTimeout(() => { setQ(find.trim()); setPage(1) }, 400); return () => clearTimeout(t) }, [find])
  const list = useLoad(() => api.reviewItems(company, c.countId, { page, size, filter, q, sort: sort.col, dir: sort.dir }),
    [company, c.countId, page, size, filter, q, sort.col, sort.dir, stamp], { keep: true })
  // Causes come after the items, so they never hold the review up (phase 2).
  const causes = useLoad(() => api.reviewCauses(company, c.countId).catch(() => null), [company, c.countId, stamp], { keep: true }).data
  // With no reasons in Settings › Counting there is no Reason column.
  const whyQ = useLoad(() => api.reviewReasons(company, c.countId).catch(() => null), [company, c.countId, c.state, stamp], { keep: true })
  const why = whyQ.data?.reasons?.length ? whyQ.data : null
  const cols = COLS + (why ? 1 : 0)
  const choose = async (r, reason) => { if (await act(() => api.setReason(company, c.countId, r.key, reason), reason ? `${r.itemId}: ${reason}.` : `Reason removed from ${r.itemId}.`)) whyQ.reload() }
  const pg = list.data
  const toggle = (k) => setOpen((s0) => { const s = new Set(s0); if (s.has(k)) s.delete(k); else s.add(k); return s })
  const allOpen = pg?.rows.length > 0 && pg.rows.every((r) => open.has(r.key))
  const exportAll = async () => {
    setExporting(true)
    try {
      const all = await api.reviewItems(company, c.countId, { all: 1, filter, q, sort: sort.col, dir: sort.dir })
      downloadXlsx(`${c.countId} items`, 'Items', [
        ['Item', 'Name', 'Variant', 'Locations', ...(c.noBins ? [] : ['Bins']), 'On-hand', 'Counted', 'Variance', 'Unit cost', 'Variance value', ...(why ? ['Reason'] : [])],
        ...all.rows.map((r) => [r.itemId, r.name, r.variant, r.places, ...(c.noBins ? [] : [r.bins]), r.onHand ?? '', r.qty, r.vq ?? '', r.cost ?? '', r.vv ?? '', ...(why ? [r.vq ? why.items[r.key]?.reason || (why.within.includes(r.key) ? 'Within tolerance' : '') : ''] : [])]),
      ])
    } finally { setExporting(false) }
  }
  const Th = ({ col, className = '', children }) => (
    <th className={`sortable ${className}`} onClick={() => { setSort((s0) => ({ col, dir: s0.col === col ? -s0.dir : 1 })); setPage(1) }}
      aria-sort={sort.col === col ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
      {children}{sort.col === col && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
    </th>
  )
  if (list.error) return <LoadError error={list.error} retry={list.reload} />
  if (!pg) return <Loading />
  const n = (x, one, many) => `${x} ${x === 1 ? one : many}`
  return (<>
    <div className="ftags">
      <input type="search" placeholder="Find an item" value={find} onChange={(e) => setFind(e.target.value)} aria-label="Find an item" />
      {FILTERS.map(([k, t]) => <button key={k} className={filter === k ? 'on' : ''} onClick={() => { setFilter(k); setPage(1) }}>{t} ({pg.filterCounts[k]})</button>)}
      <span className="grow" />
      <button disabled={!pg.rows.length} onClick={() => setOpen(allOpen ? new Set() : new Set(pg.rows.map((r) => r.key)))}>{allOpen ? 'Collapse all' : 'Expand all'}</button>
      <button disabled={!pg.total || exporting} onClick={exportAll}>{exporting ? 'Exporting…' : 'Export to Excel'}</button>
    </div>
    <div className="scroll"><table className="reviewitems"><thead><tr><Th col="item">Item</Th><th>{c.noBins ? 'Locations' : 'Locations, bins'}</th><Th col="onhand" className="num">On-hand</Th><Th col="qty" className="num">Counted<Info label="Counted">The accepted round of every {w.one}, or its latest until one is accepted. {w.Many} marked empty are on the {w.Many} tab.</Info></Th><Th col="vq" className="num">Variance</Th><Th col="cost" className="num">Unit cost</Th><Th col="vv" className="num">Variance value</Th><th>Status</th>{why && <th>Reason{why.required && <Info label="Reason">Every item with a difference needs one before Accept all and Create journal.</Info>}</th>}<th /></tr></thead><tbody>
      {pg.rows.map((r) => {
        const on = open.has(r.key)
        return (<Fragment key={r.key}>
          <tr className={`item ${on ? 'open' : ''}`} onClick={() => toggle(r.key)}>
            <td><div className="lead"><button className="twist" aria-expanded={on} aria-label={`${on ? 'Close' : 'Open'} ${r.itemId}`}>{on ? '▾' : '▸'}</button><div><span className="iid">{r.itemId}</span>{r.name && <div className="note">{r.name}</div>}{r.variant && <div className="note">{r.variant}</div>}</div></div></td>
            <td>{n(r.places, 'location', 'locations')}{!c.noBins && <>, {n(r.bins, 'bin', 'bins')}</>}</td>
            <OnHand n={r.onHand} /><td className="num"><b>{r.qty}</b></td><Var n={r.vq} /><td className="num">{blank(r.cost) ? '—' : money(r.cost, true)}</td><Var n={r.vv} f={money} /><td><VarianceTag v={r.vq} />{r.atReview && r.vq < 0 && <div className="note">Sales may be pending: on-hand was read at review, not at the count</div>}<CauseNote cause={causes?.items?.[r.key]} go={go} /></td>
            {why && <td className="why" onClick={(e) => e.stopPropagation()}><Reason r={r} why={why} cause={causes?.items?.[r.key]} busy={busy || !act} choose={choose} /></td>}
            <td onClick={(e) => e.stopPropagation()}>{(() => {
              const out = bins.filter((b) => b.state === 'RecountRequested' && (b.recountItems || []).includes(r.itemId.toUpperCase()))
              return out.length ? <span className="st violet">↻ Recount sent · {out.length === 1 ? (c.noBins ? out[0].location || out[0].binId : out[0].binId) : `${out.length} ${out.length === 1 ? w.one : w.many}`}</span>
                : act && <button className="btn sm v" disabled={busy} onClick={() => setAsked(r)}>↻ Recount…</button>
            })()}</td>
          </tr>
          {on && <Places company={company} c={c} item={r.key} bins={bins} sel={sel} setSel={setSel} go={go} stamp={stamp} causes={causes} cols={cols} />}
        </Fragment>)
      })}
      {!pg.rows.length && <tr><td colSpan={cols} className="empty">{q || filter !== 'all' ? 'No item matches.' : 'No items counted yet.'}</td></tr>}
    </tbody></table></div>
    {pg.total > 0 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={size || pg.size} label="items" onPage={setPage} onSize={(s) => { setSize(s); setPage(1) }} />}
    {asked && <RecountItem company={company} c={c} row={asked} bins={bins} busy={busy} onClose={() => setAsked(null)}
      send={async (ids, where) => {
        const r = await act(() => api.recountItem(company, c.countId, asked.itemId, ids), (x) => `Recount sent: ${asked.itemId} in ${where} · ${x?.bins?.length ?? ids.length} ${(x?.bins?.length ?? ids.length) === 1 ? w.one : w.many}. Handhelds in ${c.store} are told.`)
        if (r) setAsked(null)
      }} />}
  </>)
}

/**
 * Recount one item (user, 19 Dec 2026, mock item-recount-simple.html): everywhere it was counted, in one location, or in one
 * bin. Only that item goes back to the handheld's Recount screen; the rest of each bin stays as counted. Blind: the counter
 * sees no earlier count or on-hand.
 */
function RecountItem({ company, c, row, bins, busy, onClose, send }) {
  const w = unitWords(c)
  const q = useLoad(() => api.reviewItems(company, c.countId, { item: row.key }), [company, c.countId, row.key])
  const [pick, setPick] = useState(1)
  const [one, setOne] = useState('')
  const can = new Set(bins.filter((b) => CAN_PICK.includes(b.state) || (b.state === 'RecountRequested' && b.recountItems?.length)).map((b) => b.binId))
  const places = (q.data || []).reduce((m, p) => {
    const ids = Object.keys(p.bins).filter((id) => can.has(id))
    const loc = p.loc || c.store
    if (ids.length) m.set(loc, [...new Set([...(m.get(loc) || []), ...ids])])
    return m
  }, new Map())
  const name = (id) => (c.noBins ? bins.find((b) => b.binId === id)?.location || id : id)
  const all = [...new Set([...places.values()].flat())]
  const choices = [{ t: 'Everywhere', s: all.length === 1 ? `The 1 ${w.one} with this item` : `All ${all.length} ${w.many} with this item`, ids: all, where: 'every ' + w.one },
    ...(c.noBins ? [] : [...places].map(([loc, ids]) => ({ t: `In location ${loc}`, s: ids.length === 1 ? `1 ${w.one}` : `${ids.length} ${w.many}`, ids, where: loc })))]
  if (all.length > 1) choices.push({ t: `In one ${w.one}`, s: `Choose the ${w.one}`, ids: null, where: null })
  const cur = choices[Math.min(pick, choices.length - 1)] || choices[0]
  const ids = cur?.ids ?? (one ? [one] : [])
  const where = cur?.where ?? name(one)
  return (<Modal title="Recount one item" onClose={onClose} busy={busy}
    actions={<><button className="btn" disabled={busy} onClick={onClose}>Cancel</button><button className="btn v" disabled={busy || !ids.length} onClick={() => send(ids, where)}>Send recount</button></>}>
    <p><span className="iid">{row.itemId}</span>{row.name && <span className="note"> · {row.name}</span>}</p>
    {q.error ? <LoadError error={q.error} retry={q.reload} /> : !q.data ? <Loading /> : !all.length ? <p className="warn">This item is not in a {w.one} that can be recounted now.</p> : (<>
      <h3>Where should it be counted again?<Info label="Recount one item">Everything else in these {w.many} stays as counted. The {w.many} appear on the handheld's Recount screen in {c.store}.</Info></h3>
      <div className="choices">{choices.map((ch, i) => (
        <label key={ch.t} className={`choice ${ch === cur ? 'on' : ''}`}>
          <input type="radio" name="where" checked={ch === cur} onChange={() => setPick(i)} />
          <div><b>{ch.t}</b><div className="note">{ch.s}</div>
            {ch.ids ? <div className="tags">{ch.ids.map((id) => <span key={id} className="iid sm">{name(id)}</span>)}</div>
              : ch === cur && <select value={one} onChange={(e) => setOne(e.target.value)} aria-label={`Choose the ${w.one}`}><option value="">Choose…</option>{all.map((id) => <option key={id} value={id}>{name(id)}</option>)}</select>}
          </div>
        </label>))}</div>
    </>)}
  </Modal>)
}

/** An open item: each location it was counted in, with the bins there under it. */
function Places({ company, c, item, bins, sel, setSel, go, stamp, causes, cols }) {
  const q = useLoad(() => api.reviewItems(company, c.countId, { item }), [company, c.countId, item, stamp], { keep: true })
  if (q.error) return <tr className="place"><td colSpan={cols}><LoadError error={q.error} retry={q.reload} /></td></tr>
  if (!q.data) return <tr className="place"><td colSpan={cols}><Loading /></td></tr>
  const byId = new Map(bins.map((b) => [b.binId, b]))
  const tick = (b, label) => <input type="checkbox" aria-label={`Select ${label}`} title="Select for a recount" disabled={!CAN_PICK.includes(b.state)} checked={CAN_PICK.includes(b.state) && sel.has(b.binId)}
    onChange={(e) => { const s = new Set(sel); if (e.target.checked) s.add(b.binId); else s.delete(b.binId); setSel(s) }} />
  const counted = (b) => { const v = b.versions?.[b.versions.length - 1]; return <span className="by">{v && <Round i={b.versions.length - 1} />}<span className="note">{v?.countedBy}</span></span> }
  const openIt = (b) => <button className="btn sm" onClick={() => go('bin', { id: c.countId, bin: b.binId })}>Open</button>
  return q.data.map((p) => {
    // Without bins the location itself is what was counted: its round and state are on its own line.
    const whole = c.noBins ? byId.get(Object.keys(p.bins)[0]) : null
    return (<Fragment key={`${p.loc}|${p.batch}|${p.serial}`}>
      <tr className="place">
        <td><div className="lead">{whole && tick(whole, p.loc || c.store)}<LocTag loc={p.loc || (c.noBins ? c.store : '')} />{[p.batch && `Batch ${p.batch}`, p.serial && `Serial ${p.serial}`].filter(Boolean).map((t) => <span key={t} className="note">{t}</span>)}</div></td>
        <td>{whole && counted(whole)}</td><OnHand n={p.onHand} /><td className="num"><b>{p.qty}</b></td><Var n={p.vq} /><td /><Var n={p.vv} f={money} />
        <td>{whole ? <Pill s={whole.state} map={REVIEW_BIN_STATE} /> : <VarianceTag v={p.vq} />}<CauseNote cause={causes?.places?.[`${p.loc}|${item}|${p.batch}|${p.serial}`.toUpperCase()]} go={go} /></td>{cols > COLS && <td />}<td>{whole && openIt(whole)}</td>
      </tr>
      {!c.noBins && Object.entries(p.bins).map(([id, qty]) => {
        const b = byId.get(id)
        return (<tr key={id} className={`inbin ${b?.state === 'RecountRequested' ? 'out' : ''}`}><td><div className="lead">{b && tick(b, id)}<span className="iid">{id}</span></div></td><td>{b && counted(b)}</td><td /><td className="num">{qty}</td><td /><td /><td />
          <td>{b && <Pill s={b.state} map={REVIEW_BIN_STATE} />}</td>{cols > COLS && <td />}<td>{b && openIt(b)}</td></tr>)
      })}
    </Fragment>)
  })
}
