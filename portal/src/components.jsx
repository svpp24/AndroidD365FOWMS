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

export function Tiles({ items }) {
  return (
    <div className="tiles">
      {items.map(([l, n, c, onClick]) => onClick
        ? <button key={l} className={`tile ${c || ''}`} onClick={onClick}><b>{n}</b><span>{l}</span></button>
        : <div key={l} className={`tile ${c || ''}`}><b>{n}</b><span>{l}</span></div>)}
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
            <td><b>{c.countId}</b><div className="note">{c.description}</div></td>
            <td><Chip>{c.store}</Chip></td><td>{typeLabel(c.type)}</td><td>{p.done} / {p.live}</td>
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
