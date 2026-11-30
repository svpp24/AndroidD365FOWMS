import { useState } from 'react'
import { api } from '../api.js'
import { Loaded } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { createJournal } from './Review.jsx'

const list = (x) => (Array.isArray(x) ? x.join(', ') : x || '')

export default function Overlap({ company, route, go, say, run }) {
  const q = useLoad(() => api.overlaps(company, route.id), [company, route.id])
  const [busy, setBusy] = useState(false)

  const decide = async (o, decision) => {
    setBusy(true)
    await run(() => api.decide(company, route.id, o.stockKey, o.otherCountId, decision))
    setBusy(false)
    q.reload()
  }
  const journal = async () => { setBusy(true); await createJournal({ company, id: route.id, go, say }); setBusy(false); q.reload() }

  return (<>
    <div className="crumb"><a onClick={() => go('review', { id: route.id })}>Review {route.id}</a> › Items in another open count</div>
    <Loaded q={q}>{(ov) => {
      const done = ov.filter((o) => o.decision).length
      return (<>
        {done < ov.length && <div className="err mb">Create journal is blocked: {ov.length} item(s) were also counted in another open count of the same store. Decide each one.</div>}
        {!ov.length && <div className="ok mb">No items of this count are in another open count.</div>}
        <h1>{route.id} · items in another open count</h1>
        <p className="sub">Bins are not D365FO dimensions: a journal sets the whole location, so the two counts must be combined or one chosen.</p>
        <div className="card scroll"><table><thead><tr><th>Item</th><th>This count</th><th>Other count</th><th>Decision</th></tr></thead><tbody>
          {ov.map((o) => {
            const name = `ov-${o.stockKey}-${o.otherCountId}`
            return (
              <tr key={`${o.stockKey}|${o.otherCountId}`}>
                <td><b>{o.itemId}</b></td>
                <td>{o.thisQuantity} <span className="note">bins {list(o.thisBins)}</span></td>
                <td>{o.otherQuantity} <span className="note">{o.otherCountId} · bins {list(o.otherBins)}</span>
                  <div><span className={`st ${o.otherAccepted ? 'green' : 'violet'}`}>{o.otherAccepted ? 'accepted' : 'still open'}</span>{o.sameBin && <span className="st amber" style={{ marginLeft: 6 }}>Same bin in both</span>}</div></td>
                <td className="radios">
                  <label><input type="radio" name={name} disabled={busy} checked={o.decision === 'Sum'} onChange={() => decide(o, 'Sum')} /> Add together = <b>{(Number(o.thisQuantity) || 0) + (Number(o.otherQuantity) || 0)}</b>{!o.otherAccepted && ' (waits for the other count)'}</label>
                  <label><input type="radio" name={name} disabled={busy} checked={o.decision === 'This'} onChange={() => decide(o, 'This')} /> Use this count = {o.thisQuantity}</label>
                  <label className={o.otherAccepted ? '' : 'muted'}><input type="radio" name={name} disabled={busy || !o.otherAccepted} checked={o.decision === 'Other'} onChange={() => decide(o, 'Other')} /> Use {o.otherCountId} = {o.otherQuantity}{!o.otherAccepted && ' (not until it is accepted)'}</label>
                </td>
              </tr>
            )
          })}
          {!ov.length && <tr><td colSpan="4" className="empty">Nothing to decide.</td></tr>}
        </tbody></table>
          <div className="pad acts"><span className="note grow">{done} of {ov.length} decided. Decisions are logged with your user ID; the other count's journal follows them.</span>
            <button className="btn" onClick={() => go('review', { id: route.id })}>Back</button>
            <button className="btn o" disabled={busy || done < ov.length} onClick={journal}>Create journal</button></div></div>
      </>)
    }}</Loaded>
  </>)
}
