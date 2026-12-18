import { useEffect, useRef, useState } from 'react'
import { Icon } from './components.jsx'
import { SCHEMES, savedScheme } from './scheme.js'

/** Initials from the name, as the handheld does: first and last word; one word, its first two letters; else the user ID. */
export function initials(name, userId) {
  const w = (name || '').trim().split(/\s+/).filter(Boolean)
  if (w.length > 1) return (w[0][0] + w[w.length - 1][0]).toUpperCase()
  if (w.length === 1) return w[0].slice(0, 2).toUpperCase()
  return (userId || '?').slice(0, 2).toUpperCase()
}

/**
 * The header's user menu (user, 19 Dec 2026; mock docs/mocks/portal-avatar-menu.html): a round avatar with the initials.
 * It opens a dropdown with who is signed in, Sign-in security, Colours and Sign out. Esc or a click outside closes it.
 */
export function UserMenu({ user, access, onSecurity, onColours, onSignOut }) {
  const [open, setOpen] = useState(false)
  const ref = useRef(null)
  useEffect(() => {
    if (!open) return undefined
    const key = (e) => { if (e.key === 'Escape') setOpen(false) }
    const out = (e) => { if (ref.current && !ref.current.contains(e.target)) setOpen(false) }
    document.addEventListener('keydown', key)
    document.addEventListener('mousedown', out)
    return () => { document.removeEventListener('keydown', key); document.removeEventListener('mousedown', out) }
  }, [open])
  const ini = initials(user.name, user.userId)
  const scheme = SCHEMES.find(([id]) => id === savedScheme())?.[1]
  const pick = (fn) => () => { setOpen(false); fn() }
  return (
    <div className="user" ref={ref}>
      <button className="avatar-btn" aria-haspopup="menu" aria-expanded={open} title={`${user.name || user.userId} · ${user.userId}`} onClick={() => setOpen((o) => !o)}>
        <span className="avatar">{ini}</span>
      </button>
      {open && (
        <div className="usermenu" role="menu">
          <div className="um-who"><span className="avatar lg">{ini}</span><div><b>{user.name ? `${user.name} · ${user.userId}` : user.userId}</b><small>{access}</small></div></div>
          {onSecurity && <button role="menuitem" onClick={pick(onSecurity)}><Icon name="lock" size={18} /><span>Sign-in security</span></button>}
          <button role="menuitem" onClick={pick(onColours)}><Icon name="palette" size={18} /><span>Colours</span>{scheme && <span className="st">{scheme}</span>}</button>
          <hr />
          <button role="menuitem" className="danger" onClick={pick(onSignOut)}><Icon name="out" size={18} /><span>Sign out</span></button>
        </div>
      )}
    </div>
  )
}
