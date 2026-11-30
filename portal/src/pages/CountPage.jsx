import { useState } from 'react'
import { api, templateUrl } from '../api.js'
import { Chip, LoadError, Loaded, LogTable, Pill, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { BIN_RE, BIN_STATE, CLOSED, HAS_JOURNAL, REVIEWABLE, fileToCsv, typeLabel, when } from '../labels.js'
import { addResultText } from './NewCount.jsx'

const REFRESH = 20000

export default function CountPage({ company, route, go, say, run }) {
  const q = useLoad(() => api.count(company, route.id), [company, route.id], { refreshMs: REFRESH })
  const log = useLoad(() => api.countLog(company, route.id), [company, route.id], { refreshMs: REFRESH })
  const [adding, setAdding] = useState('')
  const [busy, setBusy] = useState(false)

  const act = async (fn, ok) => { setBusy(true); const r = await run(fn, ok); setBusy(false); q.reload(); log.reload(); return r }

  return (<>
    <div className="crumb"><a onClick={() => go('counts')}>Counts</a> › {route.id}</div>
    <Loaded q={q}>{({ count: c, bins }) => {
      const st = c.state
      const live = bins.filter((b) => b.state !== 'Deleted')
      const n = (...s) => live.filter((b) => s.includes(b.state)).length
      const closed = HAS_JOURNAL.includes(st) || CLOSED.includes(st)
      const addId = adding.trim().toUpperCase()

      const del = (b) => {
        if (b.state === 'NotStarted' && !b.versions?.length) {
          if (confirm(`Delete bin ${b.binId}? Nobody has counted it yet.`)) act(() => api.deleteBin(company, c.countId, b.binId), (r) => r.removed ? `${b.binId} deleted. Removed from the handhelds.` : `${b.binId} marked deleted.`)
        } else if (confirm(`Mark bin ${b.binId} as deleted? Its counts stay in the history but leave the review and the journal.`)) {
          act(() => api.deleteBin(company, c.countId, b.binId), (r) => r.removed ? `${b.binId} deleted.` : `${b.binId} marked deleted.`)
        }
      }
      const upload = async (file) => {
        let csv
        try { csv = await fileToCsv(file) } catch { say(`${file.name} could not be read. Use the template as CSV or Excel (.xlsx).`, true); return }
        const r = await act(() => api.uploadBins(company, c.countId, csv))
        if (r) say(`${file.name}: ${addResultText(r)}`, !!r.errors?.length)
      }
      const addBin = async () => {
        if (!BIN_RE.test(addId)) return say(`"${adding.trim()}" is not a valid bin (letters, digits, - _ . up to 20).`, true)
        const r = await act(() => api.addBins(company, c.countId, [{ binId: addId, location: '', description: '' }]))
        if (r) { say(addResultText(r), !!r.errors?.length); if (r.added) setAdding('') }
      }

      return (<>
        <div className="titlerow"><Chip>{c.store}</Chip><h1><span className="code cid">{c.countId}</span> · {typeLabel(c.type)}</h1><Pill s={st} />{c.hold && <span className="st grey">On hold</span>}</div>
        <p className="sub">{[c.description, c.due && `due ${when(c.due)}`, c.location || 'All locations', c.createdBy && `created by ${c.createdBy} ${when(c.created)}`].filter(Boolean).join(' · ')}</p>
        {q.error && <LoadError error={q.error} />}
        {st === 'Draft' && <div className="warn mb acts"><span className="grow">Draft: the handhelds can't see it yet.</span><button className="btn o" disabled={busy || !live.length} onClick={() => act(() => api.release(company, c.countId), 'Released. Handhelds notified.')}>Release to store</button></div>}
        {st === 'JournalWaiting' && <div className="warn mb">The journal is waiting to be written to D365FO; it is sent again automatically.{c.journalError ? ` D365FO said: ${c.journalError}` : ''}</div>}
        <Tiles items={[['Bins', live.length], ['Counted', n('Counted', 'Accepted'), 'green'], ['Empty', n('Empty')], ['Counting now', n('Counting')], ['Not started', n('NotStarted')], ['Recount out', n('RecountRequested'), 'violet'], ['Deleted', bins.length - live.length]]} />
        <div className="card"><header><h2>Bins</h2><span className="grow" />
          {!closed && <>
            <input placeholder="Add bin, e.g. F13" value={adding} onChange={(e) => setAdding(e.target.value.toUpperCase())} onKeyDown={(e) => { if (e.key === 'Enter' && addId) addBin() }} style={{ width: 150 }} aria-label="New bin" />
            <button className="btn" disabled={busy || !addId || bins.some((b) => b.binId === addId)} onClick={addBin}>Add bin</button>
            <label className="btn">Upload file<input type="file" accept=".csv,.xlsx" hidden onChange={(e) => { const file = e.target.files[0]; e.target.value = ''; if (file) upload(file) }} /></label>
            <a className="btn" href={templateUrl} download>Template</a>
          </>}
          <button className="btn p" disabled={!REVIEWABLE.includes(st)} onClick={() => go('review', { id: c.countId })}>Review</button>
          {st === 'Accepted' && <button className="btn o" onClick={() => go('review', { id: c.countId })}>Create journal</button>}
          {HAS_JOURNAL.includes(st) && <button className="btn" onClick={() => go('journal', { id: c.countId })}>Journal</button>}
        </header>
          <div className="pad"><div className="bins">{bins.map((b) => {
            const [label, cls] = BIN_STATE[b.state] || [b.state, '']
            const v = b.versions?.length ? b.versions[b.versions.length - 1] : null
            if (b.state === 'Deleted') {
              return <div key={b.binId} className="bin deleted"><s>{b.binId}</s><small>Deleted{b.deletedBy ? ` by ${b.deletedBy}` : ''}{!closed && <> · <a onClick={() => !busy && act(() => api.restoreBin(company, c.countId, b.binId), `${b.binId} restored.`)}>Restore</a></>}</small></div>
            }
            return (
              <div key={b.binId} className={`bin b-${b.state}`} title={v ? `v${v.number} · ${v.countedBy} · ${when(v.submitted)}` : b.description || ''}>
                {b.binId}<small><span className={`st ${cls}`}>{label}</span>{b.claimedBy && b.state === 'Counting' ? ` ${b.claimedBy}` : v ? ` ${v.countedBy}` : ''}{b.versions?.length > 1 ? ` · v${b.versions.length}` : ''}</small>
                {b.location && <small>{b.location}</small>}
                {!closed && <button className="x" title="Delete bin" aria-label={`Delete ${b.binId}`} disabled={busy} onClick={() => del(b)}>×</button>}
              </div>
            )
          })}{!bins.length && <span className="note">No bins yet. Add one above.</span>}</div>
            {st === 'Counting' && <p className="warn mt">Review opens when every bin is counted or marked empty. Deleted bins don't count.</p>}
            <p className="note mt">× on a bin nobody has started deletes it. On a counted bin it puts a deleted marker on it: its counts stay in the history but leave the review and the journal. This page refreshes every 20 seconds.</p>
            {!closed && <div className="acts mt"><span className="grow" /><button className="btn d" disabled={busy} onClick={() => { if (confirm(`Cancel count ${c.countId}? The handhelds stop counting it and no journal is made.`)) act(() => api.cancel(company, c.countId), `${c.countId} cancelled.`) }}>Cancel count</button></div>}
          </div></div>
      </>)
    }}</Loaded>
    <div className="card"><header><h2>Count log</h2></header>
      <Loaded q={log}>{(rows) => <LogTable rows={rows} />}</Loaded></div>
  </>)
}
