import { typeLabel, when } from '../labels.js'
import { BinRing } from './BinRing.jsx'
import { Chip, Pill } from './tags.jsx'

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
