import { useEffect, useState } from 'react'
import { Icon } from './Icon.jsx'

/** A dialog over the page. Escape or the backdrop closes it, unless `busy`. */
export function Modal({ title, onClose, children, actions, wide, busy, className = '' }) {
  useEffect(() => {
    const k = (e) => { if (e.key === 'Escape' && !busy) onClose() }
    document.addEventListener('keydown', k)
    return () => document.removeEventListener('keydown', k)
  }, [onClose, busy])
  return (
    <div className="modal-bg" onMouseDown={(e) => { if (e.target === e.currentTarget && !busy) onClose() }}>
      <div className={`modal ${wide ? 'wide' : ''} ${className}`} role="dialog" aria-modal="true" aria-label={typeof title === 'string' ? title : undefined}>
        <div className="mhead"><h2>{title}</h2><button className="btn sm icononly noprint" onClick={onClose} disabled={busy} aria-label="Close"><Icon name="x" size={18} /></button></div>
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
