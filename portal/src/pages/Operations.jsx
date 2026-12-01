import { useEffect, useRef, useState } from 'react'
import { api, feedbackPictureUrl } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, PageHead, Pill, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { FEEDBACK_STATUS, FEEDBACK_TYPE, ago, bytes, compareVersions, duration, when } from '../labels.js'

// ---------------- Feedback (any portal user) ----------------

export function FeedbackPage({ company, run, store }) {
  const q = useLoad(() => api.feedback(company), [company], { refreshMs: 60000 })
  const [filter, setFilter] = useState('open')
  const [type, setType] = useState('')
  const [sel, setSel] = useState(null)
  const panel = useRef(null)
  const pick = (id) => { setSel(id); setTimeout(() => panel.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }), 30) }
  return (<>
    <PageHead caption={`${company} · operations`} title="Feedback" />
    <Loaded q={q}>{(everything) => {
      const all = everything.filter((f) => !store || f.warehouse === store)
      const n = (k) => all.filter((f) => (k === 'open' ? ['New', 'InProgress'].includes(f.status) : f.status === k)).length
      const list = all
        .filter((f) => (filter === 'all' ? true : filter === 'open' ? ['New', 'InProgress'].includes(f.status) : f.status === filter))
        .filter((f) => !type || f.type === type)
      const cur = all.find((f) => f.feedbackId === sel)
      return (
        <div className="split wide-left">
          <div className="card">
            <header>
              <h2>Inbox</h2>
              <Filters value={filter} onChange={setFilter} items={[['open', 'Open', n('open')], ['New', 'New', n('New')], ['InProgress', 'In progress', n('InProgress')], ['Done', 'Done', n('Done')], ['WontDo', "Won't do", n('WontDo')], ['all', 'All', all.length]]} />
              <select value={type} onChange={(e) => setType(e.target.value)} aria-label="Type" className="hdrend"><option value="">Every type</option>{Object.entries(FEEDBACK_TYPE).map(([k, l]) => <option key={k} value={k}>{l}</option>)}</select>
            </header>
            <div className="scroll"><table><thead><tr><th>Feedback</th><th>From</th><th>State</th></tr></thead><tbody>
              {list.map((f) => (
                <tr key={f.feedbackId} className={`click ${f.feedbackId === sel ? 'sel' : ''}`} onClick={() => pick(f.feedbackId)}>
                  <td><b>{f.message || '(no text)'}</b><div className="note">{FEEDBACK_TYPE[f.type] || f.type}{f.screen ? ` · ${f.screen}` : ''}{f.hasPicture ? ' · with picture' : ''}</div></td>
                  <td>{f.user || '—'}{f.warehouse && <> <Chip>{f.warehouse}</Chip></>}<div className="note">{when(f.submitted)}</div></td>
                  <td><Pill s={f.status} map={FEEDBACK_STATUS} /></td>
                </tr>
              ))}
              {!list.length && <tr><td colSpan="3" className="empty">{all.length ? 'Nothing in this list.' : 'No feedback yet.'}</td></tr>}
            </tbody></table></div>
          </div>
          <div ref={panel}>
            {cur ? <FeedbackDetail key={cur.feedbackId} company={company} run={run} f={cur} reload={q.reload} onClose={() => setSel(null)} />
              : <div className="card pad"><p className="note">Pick a feedback.</p></div>}
          </div>
        </div>
      )
    }}</Loaded>
  </>)
}

function FeedbackDetail({ company, run, f, reload, onClose }) {
  const [response, setResponse] = useState(f.response || '')
  const [status, setStatus] = useState(f.status === 'New' ? 'InProgress' : f.status)
  const [busy, setBusy] = useState(false)
  const [picErr, setPicErr] = useState(false)
  const send = async (st, ok) => {
    setBusy(true)
    if (await run(() => api.answerFeedback(company, f.feedbackId, st, response.trim()), ok)) reload()
    setBusy(false)
  }
  const pic = feedbackPictureUrl(company, f.feedbackId)
  return (
    <div className="card">
      <header><h2>{FEEDBACK_TYPE[f.type] || f.type || 'Feedback'}</h2><Pill s={f.status} map={FEEDBACK_STATUS} /><button className="btn sm icononly hdrend" onClick={onClose} aria-label="Close"><Icon name="x" size={18} /></button></header>
      <div className="pad">
        <p className="quote">{f.message || '(no text)'}</p>
        <div className="note">{[f.user, f.warehouse, f.device, f.appVersion && `app ${f.appVersion}`, f.screen && `screen: ${f.screen}`, when(f.submitted)].filter(Boolean).join(' · ')}</div>
        {f.hasPicture && (picErr
          ? <div className="warn mt">The picture could not be loaded.</div>
          : <a href={pic} target="_blank" rel="noreferrer" className="fbpic"><img src={pic} alt="Picture sent with the feedback" onError={() => setPicErr(true)} /></a>)}
        <label className="field mt">Answer (shown in the app)<textarea rows="4" value={response} onChange={(e) => setResponse(e.target.value)} /></label>
        <label className="field">State<select value={status} onChange={(e) => setStatus(e.target.value)}>{Object.entries(FEEDBACK_STATUS).map(([k, [l]]) => <option key={k} value={k}>{l}</option>)}</select></label>
        <div className="acts mt">
          <button className="btn p" disabled={busy} onClick={() => send(status, 'Answer saved.')}>{busy ? 'Saving…' : 'Send answer'}</button>
          {f.status !== 'Done' && <button className="btn" disabled={busy} onClick={() => send('Done', 'Feedback closed.')}>Close as done</button>}
        </div>
      </div>
    </div>
  )
}

// ---------------- Failed postings ----------------

export function FailedPostingsPage({ company, run, store }) {
  const q = useLoad(() => api.failedPostings(company), [company], { refreshMs: 60000 })
  const [ask, setAsk] = useState(null)
  const [busy, setBusy] = useState('')
  const retry = async (p) => { setBusy(p.id); if (await run(() => api.retryPosting(company, p.id), `${p.reference || p.id} sent to D365FO again.`)) q.reload(); setBusy('') }
  const cancel = (p) => setAsk({
    title: `Cancel the posting of ${p.reference || p.id}?`,
    text: 'The work is not posted and must be done again.',
    warn: p.error ? `D365FO said: ${p.error}` : null,
    yes: 'Cancel posting', no: 'Keep it',
    run: async () => { if (await run(() => api.cancelPosting(company, p.id), `${p.reference || p.id} cancelled.`)) q.reload() },
  })
  return (<>
    <PageHead caption={`${company} · operations`} title="Failed postings"><button className="btn" onClick={q.reload}><Icon name="sync" size={18} /> Refresh</button></PageHead>
    <Loaded q={q}>{(everything) => ((list) => (
      <div className="card">
        <header><h2>Failed in D365FO's post queue</h2><span className="note">{list.length} posting{list.length === 1 ? '' : 's'}</span></header>
        <div className="scroll"><table><thead><tr><th>What</th><th>Store</th><th>From</th><th>When</th><th>D365FO said</th><th /></tr></thead><tbody>
          {list.map((p) => (
            <tr key={p.id}>
              <td><b>{p.kind}</b><div className="code num20">{p.reference}</div></td>
              <td>{p.warehouse ? <Chip>{p.warehouse}</Chip> : '—'}</td>
              <td>{p.user || '—'}{p.device && <div className="note">{p.device}</div>}</td>
              <td>{when(p.queued)}</td>
              <td className="errtext">{p.error || '—'}</td>
              <td><div className="acts nowrapacts">
                <button className="btn sm" disabled={busy === p.id} onClick={() => retry(p)}>{busy === p.id ? 'Sending…' : 'Retry'}</button>
                <button className="btn sm d" disabled={busy === p.id} onClick={() => cancel(p)}>Cancel</button>
              </div></td>
            </tr>
          ))}
          {!list.length && <tr><td colSpan="6" className="empty">No failed postings.</td></tr>}
        </tbody></table></div>
      </div>
    ))(everything.filter((p) => !store || p.warehouse === store))}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

// ---------------- Device health ----------------

export function DeviceHealthPage({ company, go, store }) {
  const q = useLoad(() => api.deviceHealth(company), [company], { refreshMs: 60000 })
  return (<>
    <PageHead caption={`${company} · devices`} title="Device health" />
    <Loaded q={q}>{(everything) => {
      const list = everything.filter((d) => !store || d.warehouse === store)
      const age = (iso) => (iso ? (Date.now() - new Date(iso).getTime()) / 1000 : Infinity)
      const newest = list.reduce((m, d) => (d.appVersion && compareVersions(d.appVersion, m) > 0 ? d.appVersion : m), '')
      const old = (d) => newest && d.appVersion && compareVersions(d.appVersion, newest) < 0
      const lastHour = list.filter((d) => age(d.lastCheckIn) < 3600).length
      const waiting = list.filter((d) => d.queuePending > 0).length
      const silent = list.filter((d) => age(d.lastCheckIn) > 2 * 86400).length
      const rows = [...list].sort((a, b) => (b.queueFailed || 0) - (a.queueFailed || 0) || age(b.lastCheckIn) - age(a.lastCheckIn))
      return (<>
        <Tiles items={[
          ['Checked in last hour', lastHour, 'green', null, 'check'],
          ['With work waiting to send', waiting, waiting ? 'amber' : 'teal', null, 'sync'],
          ['Silent for 2+ days', silent, silent ? 'red' : 'teal', null, 'alert'],
          ['On an older app version', list.filter(old).length, 'navy', null, 'phone'],
        ]} />
        <div className="card"><div className="scroll"><table><thead><tr><th>Device</th><th>Store</th><th>Last check-in</th><th>Waiting to send</th><th>Last item sync</th><th>App</th></tr></thead><tbody>
          {rows.map((d) => {
            const a = age(d.lastCheckIn)
            const cls = a < 3600 ? 'green' : a < 2 * 86400 ? 'amber' : 'red'
            return (
              <tr key={d.deviceId} className="click" onClick={() => go('device', { id: d.deviceId })}>
                <td><b>{d.name || d.deviceId}</b>{d.name && <div className="note wrapall">{d.deviceId}</div>}</td>
                <td>{d.warehouse ? <Chip>{d.warehouse}</Chip> : '—'}</td>
                <td><span className={`st ${cls}`}>{d.lastCheckIn ? ago(d.lastCheckIn) : 'never'}</span></td>
                <td>{d.queuePending || 0}{d.queuePending > 0 && d.oldestQueuedSeconds ? <span className="note"> (oldest {duration(d.oldestQueuedSeconds)})</span> : null}
                  {d.queueFailed > 0 && <div><span className="st red">{d.queueFailed} failed</span></div>}</td>
                <td>{d.lastSync ? when(d.lastSync) : 'never'}</td>
                <td>{d.appVersion || '—'}{old(d) && <div><span className="st amber">old</span></div>}</td>
              </tr>
            )
          })}
          {!rows.length && <tr><td colSpan="6" className="empty">No devices have checked in yet.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded>
  </>)
}

// ---------------- Item sync (shell; the cache is Phase 4a) ----------------

export function ItemSyncPage({ company, run }) {
  const q = useLoad(() => api.itemSync(company).catch((e) => (e.status === 404 ? null : Promise.reject(e))), [company])
  const [busy, setBusy] = useState('')
  const refresh = async (scope) => { setBusy(scope); await run(() => api.refreshItemSync(company, scope), 'Checked with D365FO.'); setBusy(''); q.reload() }
  return (<>
    <PageHead caption={`${company} · devices`} title="Item sync" />
    <Loaded q={q}>{(snaps) => {
      if (!snaps) return <div className="card pad"><p className="mtext"><b>Not available yet.</b></p></div>
      const copied = snaps.reduce((n, x) => n + x.filesCopied, 0)
      const files = snaps.reduce((n, x) => n + x.files, 0)
      return (<>
        <Tiles items={[
          ['Item scopes kept', snaps.length, 'teal', null, 'store'],
          ['Snapshot files copied', `${copied} of ${files}`, copied === files ? 'green' : 'amber', null, 'sync'],
        ]} />
        <div className="card"><header><h2>Snapshots the handhelds download</h2></header><div className="scroll"><table><thead><tr><th>Scope</th><th>Built in D365FO</th><th>Last checked</th><th>Files copied</th><th className="num">Items</th><th></th></tr></thead><tbody>
          {snaps.map((x) => <tr key={x.scope}>
            <td><b>{x.scope || 'All items'}</b>{x.scope && <div className="note">store assortment</div>}</td>
            <td>{x.error ? <span className="warn">{x.error}</span> : when(x.builtAtUtc) || '—'}</td>
            <td>{when(x.checked) || '—'}</td>
            <td>{x.filesCopied} of {x.files} · {bytes(x.bytes)}</td>
            <td className="num">{x.rows || '—'}</td>
            <td><button className="btn sm" disabled={!!busy} onClick={() => refresh(x.scope)}>{busy === x.scope ? 'Checking…' : 'Check D365FO now'}</button></td>
          </tr>)}
          {!snaps.length && <tr><td colSpan="6" className="empty">No snapshot asked for yet. One is kept when the first handheld syncs its items.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded>
  </>)
}
