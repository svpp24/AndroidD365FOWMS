import { useState } from 'react'
import { Modal } from '../components.jsx'
import { SCHEMES, pickScheme, savedScheme } from '../scheme.js'

/** Colours (18 Dec 2026): pick a colour scheme for this browser. Changes at once; Close keeps it. */
export function ColoursDialog({ onClose }) {
  const [on, setOn] = useState(savedScheme())
  const pick = (id) => { setOn(id); pickScheme(id) }
  return (
    <Modal title="Colours" onClose={onClose} actions={<button className="btn p" onClick={onClose}>Done</button>}>
      <p className="mtext">Pick the colours you like. Only this browser changes; the handheld app has its own choice in Settings.</p>
      <div className="schemes" role="radiogroup" aria-label="Colour scheme">
        {SCHEMES.map(([id, name, about, hdr, line, btn, , link]) => (
          <button key={id} role="radio" aria-checked={on === id} className={`scheme ${on === id ? 'on' : ''}`} onClick={() => pick(id)}>
            <span className="swatch" aria-hidden="true">{[hdr, line, btn, link].map((c, i) => <i key={i} style={{ background: c }} />)}</span>
            <span className="sname"><b>{name}{id === 'A' && ' (default)'}</b><small>{about}</small></span>
          </button>
        ))}
      </div>
    </Modal>
  )
}
