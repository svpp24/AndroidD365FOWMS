import { useState } from 'react'
import { api, templateUrl } from '../api.js'
import { Chip, Confirm, CountLogCard, LoadError, Loaded, Modal, Pill, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { BIN_RE, BIN_STATE, CLOSED, HAS_JOURNAL, REVIEWABLE, fileToCsv, typeLabel, when } from '../labels.js'
import { addResultText } from './NewCount.jsx'
import { createJournal } from './Review.jsx'

const REFRESH = 20000

export default function CountPage({ company, route, go, say, run }) {
  const q = useLoad(() => api.count(company, route.id), [company, route.id], { refreshMs: REFRESH })
  const [logStamp, setLogStamp] = useState(0)
  const log = { reload: () => setLogStamp((n) => n + 1) }
  // A cycle count's items (only these are counted).
  const items = useLoad(() => (q.data?.count?.type === 'Cycle' ? api.countItems(company, route.id) : Promise.resolve([])), [company, route.id, q.data?.count?.type])
  const [adding, setAdding] = useState('')
  const [busy, setBusy] = useState(false)
  const [releasing, setReleasing] = useState(null)
  const [ask, setAsk] = useState(null)

  const act = async (fn, ok) => { setBusy(true); const r = await run(fn, ok); setBusy(false); q.reload(); log.reload(); return r }

  return (<>
    <div className="crumb"><a onClick={() => go('counts')}>Counts</a> › {route.id}</div>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
    {releasing && <ReleaseBin company={company} countId={route.id} bin={releasing} onClose={() => setReleasing(null)}
      onDone={(keep) => act(() => api.releaseBin(company, route.id, releasing.binId, keep),
        (r) => r.kept ? `${releasing.binId} released: ${r.kept} line${r.kept === 1 ? '' : 's'} kept as its count.` : `${releasing.binId} released.`)} />}
    <Loaded q={q}>{({ count: c, bins }) => {
      const st = c.state
      const live = bins.filter((b) => b.state !== 'Deleted')
      const n = (...s) => live.filter((b) => s.includes(b.state)).length
      const closed = HAS_JOURNAL.includes(st) || CLOSED.includes(st)
      const addId = adding.trim().toUpperCase()

      const del = (b) => {
        const fresh = b.state === 'NotStarted' && !b.versions?.length
        setAsk({
          title: fresh ? `Delete bin ${b.binId}?` : `Mark bin ${b.binId} as deleted?`,
          text: fresh ? 'Nobody has counted it yet, so it is removed from the count.' : 'It stays on the count, marked deleted, and is left out of the journal.',
          yes: fresh ? 'Delete bin' : 'Mark deleted', no: 'Keep bin',
          run: () => act(() => api.deleteBin(company, c.countId, b.binId), (r) => r.removed ? `${b.binId} deleted.` : `${b.binId} marked deleted.`),
        })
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
        {(c.externalRef || c.requested?.length > 0) && (
          <div className="card mb"><header><h2>Asked for{c.externalRef ? ` · reference ${c.externalRef}` : ''}</h2></header>
            {c.requested?.length > 0 ? <div className="scroll"><table><thead><tr><th>Item</th><th>Variant</th><th>Batch</th></tr></thead><tbody>
              {c.requested.map((r, i) => <tr key={i}><td className="code"><span className="iid">{r.itemId}</span></td><td>{[r.configId, r.inventSizeId, r.inventColorId, r.inventStyleId].filter(Boolean).join(' / ') || 'Any'}</td><td>{r.inventBatchId || 'Any'}</td></tr>)}
            </tbody></table></div> : <p className="note pad">Any item in the bins.</p>}
          </div>
        )}
        {c.type === 'Cycle' && <CycleItems c={c} items={items} />}
        {st === 'Draft' && <div className="warn mb acts"><span className="grow">Draft: not on the handhelds yet.</span><button className="btn o" disabled={busy || !live.length} onClick={() => act(() => api.release(company, c.countId), 'Released. Handhelds notified.')}>Release to store</button></div>}
        {st === 'JournalWaiting' && c.journalStopped && <div className="err mb acts"><span className="grow"><b>Journal not written: D365FO refused it {c.journalTries} times, so it is no longer tried automatically.</b>{c.journalError ? ` D365FO said: ${c.journalError}` : ''} Fix the problem in D365FO, then press Write again.</span>
          <button className="btn" disabled={busy} onClick={() => act(() => api.journal(company, c.countId), 'Journal written to D365FO.')}>Write again</button></div>}
        {st === 'JournalWaiting' && !c.journalStopped && <div className="warn mb">Journal waiting to be written to D365FO.{c.journalError ? ` D365FO said: ${c.journalError}` : ''}</div>}
        <Tiles items={[['Bins', live.length], ['Counted', n('Counted', 'Accepted'), 'green'], ['Empty', n('Empty')], ['Counting now', n('Counting')], ['Not started', n('NotStarted')], ['Recount out', n('RecountRequested'), 'violet'], ['Deleted', bins.length - live.length]]} />
        <div className="card"><header><h2>Bins</h2><span className="grow" />
          {!closed && <>
            <input placeholder="Add bin, e.g. F13" value={adding} onChange={(e) => setAdding(e.target.value.toUpperCase())} onKeyDown={(e) => { if (e.key === 'Enter' && addId) addBin() }} style={{ width: 150 }} aria-label="New bin" />
            <button className="btn" disabled={busy || !addId || bins.some((b) => b.binId === addId)} onClick={addBin}>Add bin</button>
            <label className="btn">Upload file<input type="file" accept=".csv,.xlsx" hidden onChange={(e) => { const file = e.target.files[0]; e.target.value = ''; if (file) upload(file) }} /></label>
            <a className="btn" href={templateUrl} download>Template</a>
          </>}
          <button className="btn p" disabled={!REVIEWABLE.includes(st)} onClick={() => go('review', { id: c.countId })}>Review</button>
          {st === 'Accepted' && <button className="btn o" disabled={busy} onClick={async () => { setBusy(true); await createJournal({ company, id: c.countId, go, say }); setBusy(false); q.reload(); log.reload() }}>Create journal</button>}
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
                {b.claimedBy && !closed && <small>Locked{b.progressLines ? ` · ${b.progressLines} line${b.progressLines === 1 ? '' : 's'} so far` : ''} · <a onClick={() => !busy && setReleasing(b)}>Release</a></small>}
                {!closed && <button className="x" title="Delete bin" aria-label={`Delete ${b.binId}`} disabled={busy} onClick={() => del(b)}>×</button>}
              </div>
            )
          })}{!bins.length && <span className="note">No bins yet.</span>}</div>
            {st === 'Counting' && <p className="warn mt">Review opens when every bin is counted or empty.</p>}
            {!closed && <div className="acts mt"><span className="grow" /><button className="btn d" disabled={busy} onClick={() => setAsk({ title: `Cancel count ${c.countId}?`, text: 'The handhelds stop counting it and no journal is made.', yes: 'Cancel count', no: 'Keep count', run: () => act(() => api.cancel(company, c.countId), `${c.countId} cancelled.`) })}>Cancel count</button></div>}
          </div></div>
      </>)
    }}</Loaded>
    <CountLogCard company={company} id={route.id} refreshMs={REFRESH} stamp={logStamp} />
  </>)
}

/**
 * A bin a worker holds (user, 1 Dec 2026): nobody else can count it until it is released here. The
 * lines that worker has counted so far are shown; keep them as the bin's count, or delete them so the
 * bin can be counted again. The worker's handheld is told either way.
 */
function ReleaseBin({ company, countId, bin, onClose, onDone }) {
  const has = bin.progressLines > 0
  const lines = useLoad(() => (has ? api.version(company, countId, bin.binId, 0) : Promise.resolve([])), [company, countId, bin.binId])
  const [busy, setBusy] = useState(false)
  const done = async (keep) => { setBusy(true); try { await onDone(keep) } finally { setBusy(false); onClose() } }
  return (
    <Modal title={`Release bin ${bin.binId}`} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      {has
        ? <><button className="btn d" onClick={() => done(false)} disabled={busy}>Delete lines and release</button>
          <button className="btn o" onClick={() => done(true)} disabled={busy}>{busy ? 'Working…' : 'Keep lines'}</button></>
        : <button className="btn o" onClick={() => done(false)} disabled={busy}>{busy ? 'Working…' : 'Release'}</button>}
    </>}>
      <p className="mtext">{bin.claimedBy} is counting this bin{bin.claimedAt ? ` since ${when(bin.claimedAt)}` : ''}. {has
        ? `${bin.progressLines} line${bin.progressLines === 1 ? '' : 's'} counted so far${bin.progressAt ? `, last sent ${when(bin.progressAt)}` : ''}.`
        : 'No lines counted yet.'}</p>
      {has && <Loaded q={lines}>{(rows) => (
        <table className="tbl"><thead><tr><th>Item</th><th>Batch</th><th className="num">Counted</th></tr></thead>
          <tbody>{rows.map((l) => <tr key={l.lineId}><td className="code"><span className="iid">{l.itemId}</span>{[l.configId, l.inventSizeId, l.inventColorId, l.inventStyleId].filter(Boolean).length ? ` · ${[l.configId, l.inventSizeId, l.inventColorId, l.inventStyleId].filter(Boolean).join(' / ')}` : ''}</td><td>{l.inventBatchId || l.inventSerialId}</td><td className="num">{l.quantity}</td></tr>)}</tbody></table>
      )}</Loaded>}
      <p className="note">Keep lines: they become the bin's count. Delete: the bin goes back to be counted again. Either way {bin.claimedBy}'s handheld stops counting it.</p>
    </Modal>
  )
}

/** A cycle count's items: only these are counted; one nobody finds goes to the journal as 0. */
function CycleItems({ c, items }) {
  const [open, setOpen] = useState(false)
  const [filter, setFilter] = useState('')
  const list = (items.data || []).filter((i) => !filter || `${i.itemId} ${i.name} ${i.category}`.toLowerCase().includes(filter.toLowerCase()))
  return (<div className="card mb"><header><h2>Items to count · {(c.itemCount || 0).toLocaleString()}</h2><span className="grow" />
    <button className="btn" onClick={() => setOpen(!open)}>{open ? 'Hide items' : 'Show items'}</button></header>
    <p className="note pad">Only these items are counted; handhelds refuse any other. An item nobody finds goes to the journal as 0.
      {c.categories?.length > 0 && <> Categories: <b>{c.categories.join('; ')}</b>.</>}</p>
    {open && <Loaded q={items}>{() => (<>
      <div className="pad"><label className="field"><span>Filter</span><input value={filter} placeholder="Item number, name or category" onChange={(e) => setFilter(e.target.value)} /></label></div>
      <div className="scroll"><table><thead><tr><th>Item</th><th>Name</th><th>Category</th></tr></thead><tbody>
        {list.slice(0, 500).map((i) => <tr key={i.itemId}><td className="code"><span className="iid">{i.itemId}</span></td><td>{i.name || '—'}</td><td className="note">{i.category || '—'}</td></tr>)}
        {list.length > 500 && <tr><td colSpan="3" className="empty">{(list.length - 500).toLocaleString()} more - filter to find one.</td></tr>}
        {!list.length && <tr><td colSpan="3" className="empty">No item matches.</td></tr>}
      </tbody></table></div></>)}</Loaded>}
  </div>)
}
