import { useEffect, useRef, useState } from 'react'
import { COUNT_STATE, binProgress, typeLabel, when } from './labels.js'

export function Pill({ s, map = COUNT_STATE }) {
  const [label, cls] = map[s] || [s, 'grey']
  return <span className={`st ${cls}`}>{label}</span>
}
export const Chip = ({ children }) => <span className="chip o">{children}</span>

export function Mark() {
  return <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="#fff" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round"><path d="M9 4h6v3H9zM6 6h12v15H6zM9 14l2 2 4-4" /></svg>
}

/** Line icons in the app's style (stroke, round caps). */
export const ICONS = {
  home: 'M3 11l9-7 9 7v9H3zM9 20v-6h6v6', count: 'M9 4h6v3H9zM6 6h12v15H6zM9 11h6M9 15h6',
  review: 'M9 11l3 3 8-8M20 12v7a2 2 0 01-2 2H6a2 2 0 01-2-2V5a2 2 0 012-2h9',
  redo: 'M1 4v6h6M23 20v-6h-6M20.49 9A9 9 0 005.64 5.64L1 10m22 4l-4.64 4.36A9 9 0 013.51 15',
  users: 'M17 21v-2a4 4 0 00-4-4H5a4 4 0 00-4 4v2M9 11a4 4 0 100-8 4 4 0 000 8',
  log: 'M14 2H6a2 2 0 00-2 2v16a2 2 0 002 2h12a2 2 0 002-2V8zM14 2v6h6M16 13H8M16 17H8',
  gear: 'M12 15a3 3 0 100-6 3 3 0 000 6zM12 1v3M12 20v3M4.2 4.2l2.1 2.1M17.7 17.7l2.1 2.1M1 12h3M20 12h3M4.2 19.8l2.1-2.1M17.7 6.3l2.1-2.1',
  store: 'M3 9l1.5-5h15L21 9M3 9v11h18V9M3 9h18M9 20v-6h6v6', pulse: 'M22 12h-4l-3 9L9 3l-3 9H2',
  book: 'M4 19.5A2.5 2.5 0 016.5 17H20V3H6.5A2.5 2.5 0 004 5.5v14zM20 17v4H6.5', check: 'M20 6L9 17l-5-5',
  journal: 'M4 4h16v16H4zM8 9h8M8 13h8M8 17h5', plus: 'M12 5v14M5 12h14', out: 'M9 21H5a2 2 0 01-2-2V5a2 2 0 012-2h4M16 17l5-5-5-5M21 12H9',
  chev: 'M9 18l6-6-6-6',
}
export function Icon({ name, size = 22 }) {
  return <svg className="icon" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={ICONS[name] || ''} /></svg>
}

/** KPI tiles (G1): a coloured icon badge, a big Barlow number, the label. Colour by class: teal, amber, violet, green, red, navy. */
const TILE_ICON = { amber: 'review', violet: 'redo', green: 'book', red: 'pulse', navy: 'journal', '': 'count' }
export function Tiles({ items }) {
  return (
    <div className="tiles">
      {items.map(([l, n, c, onClick, icon]) => {
        const body = <><span className="tic"><Icon name={icon || TILE_ICON[c || ''] || 'count'} /></span><span className="tbody"><b className="code">{n}</b><span>{l}</span></span></>
        return onClick
          ? <button key={l} className={`tile ${c || 'teal'}`} onClick={onClick}>{body}</button>
          : <div key={l} className={`tile ${c || 'teal'}`}>{body}</div>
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

export function CountTable({ counts, go }) {
  if (!counts.length) return <div className="empty">No counts.</div>
  return (
    <div className="scroll"><table><thead><tr><th>Count</th><th>Store</th><th>Type</th><th>Bins</th><th>Due</th><th>Status</th></tr></thead><tbody>
      {counts.map((c) => {
        const p = binProgress(c)
        return (
          <tr key={c.countId} className="click" onClick={() => go('count', { id: c.countId })}>
            <td><b className="code cid">{c.countId}</b><div className="note">{c.description}</div></td>
            <td><Chip>{c.store}</Chip></td><td>{typeLabel(c.type)}</td><td className="progcell"><div className="prog"><i style={{ width: `${p.live ? (p.done / p.live) * 100 : 0}%` }} /></div><span className="note">{p.done} of {p.live}</span></td>
            <td>{when(c.due) || '—'}</td><td><Pill s={c.state} />{c.hold && <> <span className="st grey">On hold</span></>}</td>
          </tr>
        )
      })}
    </tbody></table></div>
  )
}

export function LogTable({ rows, showCount }) {
  return (
    <div className="scroll"><table><thead><tr><th>When</th>{showCount && <th>Count</th>}<th>Who</th><th>Where</th><th>What</th></tr></thead><tbody>
      {rows.map((r, i) => <tr key={i}><td>{when(r.at)}</td>{showCount && <td>{r.countId}</td>}<td>{r.who}</td><td>{r.where}</td><td>{r.what}</td></tr>)}
      {!rows.length && <tr><td colSpan={showCount ? 5 : 4} className="empty">Nothing yet.</td></tr>}
    </tbody></table></div>
  )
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
      <button className="lebtn" onClick={() => setOpen(!open)} aria-expanded={open}>{company} ▾</button>
      {open && (
        <div className="lemenu">
          <div className="lehead">Legal entity</div>
          {list.map((c) => {
            const a = user.companies[c]
            const all = a.stores?.includes('*')
            return (
              <button key={c} className={c === company ? 'on' : ''} onClick={() => { setOpen(false); if (c !== company) onPick(c) }}>
                <span className="chip" style={{ background: c === company ? 'var(--navy)' : '#5B6878', color: '#fff' }}>{c}</span>
                <span><b>{c}</b><small>{c === user.defaultCompany ? 'Default · ' : ''}{a.admin ? 'Admin · ' : ''}{all ? 'all stores' : `${a.stores?.length || 0} store(s)`}</small></span>
              </button>
            )
          })}
          <div className="note pad">Only companies where {user.userId} has Portal access.</div>
        </div>
      )}
    </div>
  )
}
