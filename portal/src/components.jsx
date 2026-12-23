import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { api } from './api.js'
import { useLoad } from './hooks.js'
import { COUNT_STATE, typeLabel, when } from './labels.js'

export function Pill({ s, map = COUNT_STATE }) {
  const [label, cls] = map[s] || [s, 'grey']
  return <span className={`st ${cls}`}>{label}</span>
}
export const Chip = ({ children }) => <span className="chip o">{children}</span>

/** Count rounds as chips (user, 3 Dec 2026): the first count is "Count" (blue), then "Recount (1)", "Recount (2)"... (violet). i = 0-based round. */
export const roundName = (i) => (i <= 0 ? 'Count' : `Recount (${i})`)
export const Round = ({ i }) => <span className={`st ${i <= 0 ? 'navy' : 'violet'}`}>{roundName(i)}</span>
/** A location as an outlined mono tag; blank shows "No location". */
export const LocTag = ({ loc }) => (loc ? <span className="st loc">{loc}</span> : <span className="st amber">No location</span>)
/** "n of max recounts": grey, amber at the last one, red at the limit. */
export function RecountsUsed({ used, max }) {
  if (!max) return null
  return <span className={`st ${used >= max ? 'red' : used >= max - 1 ? 'amber' : 'grey'}`}>{used} of {max} recounts</span>
}
/** Over / Short / Matches for a variance; null shows nothing. */
export function VarianceTag({ v }) {
  if (v === null || v === undefined) return null
  return v > 0 ? <span className="st green">Over</span> : v < 0 ? <span className="st red">Short</span> : <span className="st grey">Matches</span>
}

/** The Inventory hub logo square: navy with a teal bottom stripe. */
export const Logo = () => <span className="logo" aria-hidden="true"><b>IH</b></span>

/**
 * A password box. React copies a controlled input's value into the page's HTML (the value attribute), where Inspect shows
 * it in plain text (user, 23 Dec 2026); this one keeps it out: the text is set on the box itself, never as an attribute.
 */
export function PasswordInput({ value, onChange, ...rest }) {
  const box = useRef(null)
  useEffect(() => { if (box.current && box.current.value !== value) box.current.value = value }, [value])
  return <input {...rest} ref={box} type="password" onChange={onChange} />
}

/** Line icons in the app's style (stroke, round caps). */
export const ICONS = {
  // Documents (14 Dec 2026): purchase order, transfer order, adjustment, BOM journal, new.
  cart: 'M3 3h2l2.4 12.4a2 2 0 002 1.6h8.2a2 2 0 002-1.6L21 7H6M10 21a1 1 0 100-2 1 1 0 000 2M18 21a1 1 0 100-2 1 1 0 000 2',
  truck: 'M1 4h14v12H1zM15 9h4l3 3v4h-7M6 19a2 2 0 100-4 2 2 0 000 4M18 19a2 2 0 100-4 2 2 0 000 4',
  plusminus: 'M12 3v8M8 7h8M8 17h8M4 21h16',
  layers: 'M12 2l10 5-10 5L2 7zM2 17l10 5 10-5M2 12l10 5 10-5',
  split: 'M12 3v7M12 10l-7 7M12 10l7 7M5 17v4M19 17v4M12 10v11',
  plus: 'M12 5v14M5 12h14',
  home: 'M3 11l9-7 9 7v9H3zM9 20v-6h6v6', link: 'M10 13a5 5 0 007 0l3-3a5 5 0 00-7-7l-1 1M14 11a5 5 0 00-7 0l-3 3a5 5 0 007 7l1-1', count: 'M9 4h6v3H9zM6 6h12v15H6zM9 11h6M9 15h6',
  review: 'M9 11l3 3 8-8M20 12v7a2 2 0 01-2 2H6a2 2 0 01-2-2V5a2 2 0 012-2h9',
  redo: 'M1 4v6h6M23 20v-6h-6M20.49 9A9 9 0 005.64 5.64L1 10m22 4l-4.64 4.36A9 9 0 013.51 15',
  users: 'M17 21v-2a4 4 0 00-4-4H5a4 4 0 00-4 4v2M9 11a4 4 0 100-8 4 4 0 000 8',
  log: 'M14 2H6a2 2 0 00-2 2v16a2 2 0 002 2h12a2 2 0 002-2V8zM14 2v6h6M16 13H8M16 17H8',
  gear: 'M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.38a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z',
  store: 'M3 9l1.5-5h15L21 9M3 9v11h18V9M3 9h18M9 20v-6h6v6', pulse: 'M22 12h-4l-3 9L9 3l-3 9H2',
  book: 'M4 19.5A2.5 2.5 0 016.5 17H20V3H6.5A2.5 2.5 0 004 5.5v14zM20 17v4H6.5', check: 'M20 6L9 17l-5-5',
  journal: 'M4 4h16v16H4zM8 9h8M8 13h8M8 17h5', plus: 'M12 5v14M5 12h14', out: 'M9 21H5a2 2 0 01-2-2V5a2 2 0 012-2h4M16 17l5-5-5-5M21 12H9',
  chev: 'M9 18l6-6-6-6',
  phone: 'M7 2h10a2 2 0 012 2v16a2 2 0 01-2 2H7a2 2 0 01-2-2V4a2 2 0 012-2zM11 18h2',
  qr: 'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h3v3h-3zM20 14v.01M14 20h.01M17 17h4v4',
  sync: 'M21 12a9 9 0 01-15 6.7L3 16M3 12a9 9 0 0115-6.7L21 8M21 3v5h-5M3 21v-5h5',
  // Menu groups (17 Dec 2026): other stock work, setup. Saved counts (18 Dec 2026).
  palette: 'M12 22a10 10 0 110-20c5.5 0 10 4 10 9a5 5 0 01-5 5h-2a2 2 0 00-1 3.7A1.5 1.5 0 0112 22zM7.5 11.5h.01M10.5 7.5h.01M15.5 8.5h.01',
  repeat: 'M17 2l4 4-4 4M3 11V9a3 3 0 013-3h15M7 22l-4-4 4-4M21 13v2a3 3 0 01-3 3H3',
  box: 'M21 8l-9-5-9 5v8l9 5 9-5zM3 8l9 5 9-5M12 13v8', wrench: 'M14.7 6.3a4 4 0 005 5L21 10a6 6 0 01-8 7l-6 5-3-3 5-6a6 6 0 017-8z',
  menu: 'M3 6h18M3 12h18M3 18h18', msg: 'M21 15a2 2 0 01-2 2H7l-4 4V5a2 2 0 012-2h14a2 2 0 012 2z',
  alert: 'M12 9v4M12 17h.01M10.3 3.9L1.8 18a2 2 0 001.7 3h17a2 2 0 001.7-3L13.7 3.9a2 2 0 00-3.4 0z',
  key: 'M21 2l-2 2m-7.61 7.61a5.5 5.5 0 11-7.78 7.78 5.5 5.5 0 017.78-7.78zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4',
  power: 'M18.36 6.64a9 9 0 11-12.73 0M12 2v10', print: 'M6 9V2h12v7M6 18H4a2 2 0 01-2-2v-5a2 2 0 012-2h16a2 2 0 012 2v5a2 2 0 01-2 2h-2M6 14h12v8H6z',
  x: 'M18 6L6 18M6 6l12 12', download: 'M21 15v4a2 2 0 01-2 2H5a2 2 0 01-2-2v-4M7 10l5 5 5-5M12 15V3',
  trash: 'M3 6h18M8 6V4h8v2M6 6l1 15h10l1-15M10 11v6M14 11v6',
  lock: 'M5 11h14v10H5zM8 11V7a4 4 0 018 0v4', copy: 'M9 9h11v11H9zM5 15H4V4h11v1',
  // One icon per menu entry (user, 1 Dec 2026: no two the same). Suggested counts (18 Dec 2026).
  spark: 'M12 3l1.9 5.1L19 10l-5.1 1.9L12 17l-1.9-5.1L5 10l5.1-1.9zM19 17l.8 2.2L22 20l-2.2.8L19 23l-.8-2.2L16 20l2.2-.8z',
  sliders: 'M4 21v-7M4 10V3M12 21v-9M12 8V3M20 21v-5M20 12V3M1 14h6M9 8h6M17 16h6',
  badge: 'M3 5h18v14H3zM7 16a3 3 0 016 0M10 12a2 2 0 100-4 2 2 0 000 4M15 9h3M15 13h3',
  server: 'M3 4h18v6H3zM3 14h18v6H3zM7 7h.01M7 17h.01',
  data: 'M12 3c4.4 0 8 1.3 8 3s-3.6 3-8 3-8-1.3-8-3 3.6-3 8-3zM4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3',
}
export function Icon({ name, size = 22, color }) {
  return <svg className="icon" style={color ? { color } : undefined} width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={ICONS[name] || ''} /></svg>
}

/** KPI tiles (Carbon): a flat grid of white tiles, the label on top and a light number below.
 *  items: [label, number, colour, onClick]. Colour (amber, red, violet) tints the number. */
export function Tiles({ items, children }) {
  return (
    <div className="tiles">
      {children}
      {items.map(([l, n, c, onClick]) => {
        const body = <span className="tbody"><span>{l}</span><b>{n}</b></span>
        return typeof onClick === 'function'
          ? <button key={l} className={`tile ${c || ''}`} onClick={onClick}>{body}</button>
          : <div key={l} className={`tile ${c || ''}`}>{body}</div>
      })}
    </div>
  )
}

export function Loading() { return <div className="empty">Loading…</div> }

/** Shows a load error with the server's message, and a Try again button. */
export function LoadError({ error, retry }) {
  if (!error) return null
  return <div className="err mb">{error.message}{retry && <> <button className="btn" onClick={retry}>Try again</button></>}</div>
}

/** Standard wrapper for a page's loaded data: loading, error, or the content. */
export function Loaded({ q, children }) {
  if (q.error && q.data === undefined) return <LoadError error={q.error} retry={q.reload} />
  if (q.data === undefined) return <Loading />
  return children(q.data)
}

/**
 * Bins on the counts grid (user, 4 Dec 2026: "D8 · Ring in a pill"): a small ring split by bin state, done of all
 * in one pill, and a badge only for bins being counted now or sent back for a recount.
 */
const RING = [['done', 'var(--green)'], ['empty', 'var(--accent)'], ['recount', '#8a3ffc'], ['counting', '#0f62fe']]
export function BinRing({ c }) {
  const b = c.binCounts || {}
  const total = b.total || 0
  const n = { done: (b.counted || 0) + (b.accepted || 0), empty: b.empty || 0, recount: b.recount || 0, counting: b.counting || 0 }
  const done = n.done + n.empty
  const r = 5.5, len = 2 * Math.PI * r
  let at = 0
  const arcs = total ? RING.filter(([k]) => n[k]).map(([k, col]) => {
    const l = (len * n[k]) / total
    const el = <circle key={k} r={r} cx="7" cy="7" fill="none" stroke={col} strokeWidth="3" strokeDasharray={`${l} ${len - l}`} strokeDashoffset={-at} />
    at += l
    return el
  }) : []
  const say = [`${done} of ${total} ${c.noBins ? 'locations' : 'bins'} counted`, n.counting && `${n.counting} being counted now`, n.recount && `${n.recount} sent back for a recount`, b.deleted && `${b.deleted} deleted`].filter(Boolean).join(', ')
  return (<span className="binring" title={say} aria-label={say}>
    <span className="pill"><svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true"><circle r={r} cx="7" cy="7" fill="none" stroke="var(--line)" strokeWidth="3" />{arcs}</svg><b>{done}/{total}</b></span>
    {n.counting > 0 && <span className="bdg counting">{n.counting}</span>}
    {n.recount > 0 && <span className="bdg recount">{n.recount}</span>}
  </span>)
}

export function CountTable({ counts, go }) {
  if (!counts.length) return <div className="empty">No counts.</div>
  return (
    <div className="scroll"><table><thead><tr><th>Count</th><th>Store</th><th>Type</th><th>Progress</th><th>Due</th><th>Status</th></tr></thead><tbody>
      {counts.map((c) => {
        return (
          <tr key={c.countId} className="click" onClick={() => go('count', { id: c.countId })}>
            <td><b className="code cid">{c.countId}</b><div className="note">{c.description}</div></td>
            <td><Chip>{c.store}</Chip></td><td>{typeLabel(c.type)}</td><td><BinRing c={c} /></td>
            <td>{when(c.due) || '—'}</td><td><Pill s={c.state} />{c.hold && <> <span className="st grey">On hold</span></>}</td>
          </tr>
        )
      })}
    </tbody></table></div>
  )
}

export function LogTable({ rows, showCount, empty = 'Nothing yet.' }) {
  return (
    <div className="scroll"><table><thead><tr><th>When</th>{showCount && <th>Count</th>}<th>Who</th><th>Where</th><th>What</th></tr></thead><tbody>
      {rows.map((r, i) => <tr key={i}><td>{when(r.at)}</td>{showCount && <td>{r.countId}</td>}<td>{r.who}</td><td>{r.where}</td><td>{r.what}</td></tr>)}
      {!rows.length && <tr><td colSpan={showCount ? 5 : 4} className="empty">{empty}</td></tr>}
    </tbody></table></div>
  )
}

/**
 * A count's log a page at a time, newest first (performance test 6 Dec 2026: a big count's 20,000 lines came whole on
 * every refresh). bin: only the lines that name the bin. stamp: change it to load again after an action.
 */
export function CountLogCard({ company, id, bin, refreshMs, stamp = 0, title = 'Count log' }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const q = useLoad(() => api.countLogPage(company, id, { page, size, bin }), [company, id, bin, page, size, stamp], { refreshMs })
  return (<div className="card"><header><h2>{title}</h2></header>
    <Loaded q={q}>{(pg) => (<>
      {pg.pages > 1 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />}
      <LogTable rows={pg.rows} />
      {pg.pages > 1 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />}
    </>)}</Loaded></div>)
}

export function CompanyPicker({ user, company, onPick }) {
  const [open, setOpen] = useState(false)
  const ref = useRef(null)
  useEffect(() => {
    if (!open) return undefined
    const close = (e) => { if (ref.current && !ref.current.contains(e.target)) setOpen(false) }
    document.addEventListener('mousedown', close)
    return () => document.removeEventListener('mousedown', close)
  }, [open])
  const list = Object.keys(user.companies || {})
  return (
    <div className="le" ref={ref}>
      <button className="lebtn" onClick={() => setOpen(!open)} aria-expanded={open}><span className="lelbl">Company</span><b>{company}</b> ▾</button>
      {open && (
        <div className="lemenu">
          <div className="lehead">Legal entity</div>
          {list.map((c) => {
            const a = user.companies[c]
            const all = a.stores?.includes('*')
            return (
              <button key={c} className={c === company ? 'on' : ''} onClick={() => { setOpen(false); if (c !== company) onPick(c) }}>
                <span className={`lechip ${c === company ? 'on' : ''}`}>{c}</span>
                <span><b>{c}</b><small>{c === user.defaultCompany ? 'Default · ' : ''}{a.admin ? 'Admin · ' : ''}{all ? 'all stores' : `${a.stores?.length || 0} store(s)`}</small></span>
              </button>
            )
          })}
        </div>
      )}
    </div>
  )
}

/** A dialog over the page. Escape or the backdrop closes it, unless `busy`. */
export function Modal({ title, info, onClose, children, actions, wide, busy, className = '' }) {
  useEffect(() => {
    const k = (e) => { if (e.key === 'Escape' && !busy) onClose() }
    document.addEventListener('keydown', k)
    return () => document.removeEventListener('keydown', k)
  }, [onClose, busy])
  return (
    <div className="modal-bg" onMouseDown={(e) => { if (e.target === e.currentTarget && !busy) onClose() }}>
      <div className={`modal ${wide ? 'wide' : ''} ${className}`} role="dialog" aria-modal="true" aria-label={typeof title === 'string' ? title : undefined}>
        <div className="mhead"><h2>{title}{info && <Info label={typeof title === 'string' ? title : undefined}>{info}</Info>}</h2><button className="btn sm icononly noprint" onClick={onClose} disabled={busy} aria-label="Close"><Icon name="x" size={18} /></button></div>
        <div className="mbody">{children}</div>
        {actions && <div className="mfoot noprint">{actions}</div>}
      </div>
    </div>
  )
}

/**
 * Asks before a destructive action. `ask` = {title, text, warn, yes, no, danger, run}: `run` is awaited
 * while the dialog shows "Working…"; the dialog closes afterwards whatever the answer.
 */
export function Confirm({ ask, onClose }) {
  const [busy, setBusy] = useState(false)
  if (!ask) return null
  const yes = async () => { setBusy(true); try { await ask.run() } finally { setBusy(false); onClose() } }
  return (
    <Modal title={ask.title} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>{ask.no || 'Cancel'}</button>
      <button className={`btn ${ask.danger === false ? 'p' : 'd solid'}`} onClick={yes} disabled={busy}>{busy ? 'Working…' : ask.yes || 'Yes'}</button>
    </>}>
      {ask.text && <p className="mtext">{ask.text}</p>}
      {ask.warn && <div className="warn">{ask.warn}</div>}
    </Modal>
  )
}

/**
 * A small circled "i" after a heading or label (user, 18 Dec 2026: "necessary explanations has to come as a message on
 * an info icon"). Click, tap, Enter or Space opens the text; hover shows it on a desktop; Escape, a click outside or
 * another info closes it. The text is drawn over the page (fixed), so a card or table never clips it.
 */
let closeOtherInfo = null
const canHover = () => typeof window !== 'undefined' && window.matchMedia && window.matchMedia('(hover: hover)').matches
export function Info({ children, label }) {
  const [open, setOpen] = useState(false) // false | 'hover' | 'pin'
  const btn = useRef(null)
  const pop = useRef(null)
  const id = useId()
  const close = useRef(() => setOpen(false)).current

  const place = () => {
    const b = btn.current, p = pop.current
    if (!b || !p) return
    const r = b.getBoundingClientRect(), vw = document.documentElement.clientWidth, vh = window.innerHeight
    const w = p.offsetWidth, h = p.offsetHeight
    const left = Math.max(8, Math.min(r.left + r.width / 2 - w / 2, vw - w - 8))
    const below = r.bottom + 6
    const top = below + h > vh - 8 && r.top - 6 - h >= 8 ? r.top - 6 - h : below
    p.style.left = `${left}px`
    p.style.top = `${top}px`
  }
  useLayoutEffect(() => { if (open) place() }, [open])
  useEffect(() => {
    if (!open) return undefined
    if (closeOtherInfo && closeOtherInfo !== close) closeOtherInfo()
    closeOtherInfo = close
    const outside = (e) => { if (!btn.current?.contains(e.target) && !pop.current?.contains(e.target)) setOpen(false) }
    const key = (e) => { if (e.key === 'Escape') { e.stopPropagation(); setOpen(false); btn.current?.focus() } }
    window.addEventListener('mousedown', outside, true)
    window.addEventListener('touchstart', outside, true)
    window.addEventListener('keydown', key, true) // before a dialog's own Escape
    window.addEventListener('scroll', place, true)
    window.addEventListener('resize', place)
    return () => {
      if (closeOtherInfo === close) closeOtherInfo = null
      window.removeEventListener('mousedown', outside, true)
      window.removeEventListener('touchstart', outside, true)
      window.removeEventListener('keydown', key, true)
      window.removeEventListener('scroll', place, true)
      window.removeEventListener('resize', place)
    }
  }, [open])

  const toggle = (e) => { e.preventDefault(); e.stopPropagation(); setOpen((o) => (o === 'pin' ? false : 'pin')) }
  return (<>
    <button type="button" ref={btn} className="info-i" aria-label={label ? `More about ${label}` : 'More information'}
      aria-expanded={!!open} aria-controls={open ? id : undefined} onClick={toggle}
      onMouseEnter={() => { if (canHover()) setOpen((o) => o || 'hover') }}
      onMouseLeave={() => setOpen((o) => (o === 'hover' ? false : o))}>i</button>
    {open && createPortal(<div ref={pop} id={id} role="tooltip" className="info-pop" onClick={(e) => e.stopPropagation()} onMouseDown={(e) => e.stopPropagation()}>{children}</div>, document.body)}
  </>)
}

/** An on/off switch like the app's. `note` is shown under the label (a state); `info` goes behind an Info icon. */
export function Switch({ on, onChange, label, note, info, disabled }) {
  return (
    <label className={`tog ${disabled ? 'dis' : ''}`}>
      <input type="checkbox" checked={!!on} disabled={disabled} onChange={(e) => onChange(e.target.checked)} />
      <span className={`sw ${on ? 'on' : ''}`} aria-hidden="true" />
      <span className="toglbl"><span>{label}{info && <Info label={typeof label === 'string' ? label : undefined}>{info}</Info>}</span>{note && <span className="note">{note}</span>}</span>
    </label>
  )
}

/** Filter chips: [[key, label, count]]. */
export function Filters({ items, value, onChange }) {
  return (
    <div className="filters" role="group">
      {items.map(([k, l, n]) => <button key={k} className={`f ${value === k ? 'on' : ''}`} aria-pressed={value === k} onClick={() => onChange(k)}>{l}{n !== undefined && <b className="code">{n}</b>}</button>)}
    </div>
  )
}

/** Page title with a small caption above it and actions on the right. */
export function PageHead({ caption, title, info, children }) {
  return <div className="pagehead"><div className="ph"><div className="caption">{caption}</div><h1>{title}{info && <Info label={typeof title === 'string' ? title : undefined}>{info}</Info>}</h1></div>{children && <div className="acts phacts">{children}</div>}</div>
}

/**
 * Pages of a long list (user, 4 Dec 2026: lines per page): "1–100 of 301", a Show picker and First / Previous / Next / Last.
 * The page and size are the server's, so only one page is ever loaded.
 */
/**
 * One page of a list the browser already has (6 Dec 2026: drawing thousands of devices or codes at once was slow).
 * Call at the top of the page; `paged(list)` gives the page's rows and a Pager (none for 50 rows or fewer).
 * `reset` (the filters) goes back to page 1 when it changes.
 */
export function usePages(label, reset = '') {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  const was = useRef(reset)
  const changed = was.current !== reset
  if (changed) { was.current = reset; if (page !== 1) setPage(1) }
  return (list) => {
    const pages = Math.max(1, Math.ceil(list.length / size))
    const at = Math.min(changed ? 1 : page, pages)
    return {
      rows: list.slice((at - 1) * size, at * size),
      pager: list.length > 50 ? <Pager page={at} pages={pages} total={list.length} size={size} label={label} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} /> : null,
    }
  }
}

export function Pager({ page, pages, total, size, onPage, onSize, sizes = [50, 100, 250, 500], label = 'lines' }) {
  const from = total ? (page - 1) * size + 1 : 0
  const to = Math.min(total, page * size)
  const choices = [...new Set([...sizes, size])].sort((a, b) => a - b)
  return (<div className="pager">
    <span className="note">{from.toLocaleString()}–{to.toLocaleString()} of {total.toLocaleString()} {label}</span>
    <span className="grow" />
    <label className="pgsize"><span>Show</span><select value={size} onChange={(e) => onSize(parseInt(e.target.value, 10))} aria-label="Lines per page">
      {choices.map((n) => <option key={n} value={n}>{n}</option>)}</select></label>
    <button className="btn" disabled={page <= 1} onClick={() => onPage(1)}>First</button>
    <button className="btn" disabled={page <= 1} onClick={() => onPage(page - 1)}>Previous</button>
    <span className="pgno">Page {page.toLocaleString()} of {pages.toLocaleString()}</span>
    <button className="btn" disabled={page >= pages} onClick={() => onPage(page + 1)}>Next</button>
    <button className="btn" disabled={page >= pages} onClick={() => onPage(pages)}>Last</button>
  </div>)
}
