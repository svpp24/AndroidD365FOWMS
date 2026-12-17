import { useEffect, useRef, useState } from 'react'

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
