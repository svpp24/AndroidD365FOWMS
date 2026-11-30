import { useEffect, useRef, useState } from 'react'
import { api, feedbackPictureUrl } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, PageHead, Pill, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { FEEDBACK_STATUS, FEEDBACK_TYPE, ago, bytes, compareVersions, duration, when } from '../labels.js'

// ---------------- Feedback (any portal user) ----------------

export function FeedbackPage({ company, run }) {
  const q = useLoad(() => api.feedback(company), [company], { refreshMs: 60000 })
  const [filter, setFilter] = useState('open')
  const [type, setType] = useState('')
  const [sel, setSel] = useState(null)
  const panel = useRef(null)
  const pick = (id) => { setSel(id); setTimeout(() => panel.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }), 30) }
  return (<>
    <PageHead caption={`${company} · operations`} title="Feedback" />
    <Loaded q={q}>{(all) => {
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
              : <div className="card pad"><p className="note">Pick a feedback to read it and answer. The answer is shown in the app.</p></div>}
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

export function FailedPostingsPage({ company, run }) {
  const q = useLoad(() => api.failedPostings(company), [company], { refreshMs: 60000 })
  const [ask, setAsk] = useState(null)
  const [busy, setBusy] = useState('')
  const retry = async (p) => { setBusy(p.id); if (await run(() => api.retryPosting(company, p.id), `${p.reference || p.id} sent to D365FO again.`)) q.reload(); setBusy('') }
  const cancel = (p) => setAsk({
    title: `Cancel the posting of ${p.reference || p.id}?`,
    text: 'D365FO stops trying to post it. The work on the handheld is not posted; it has to be done again in D365FO or on the handheld.',
    warn: p.error ? `D365FO said: ${p.error}` : null,
    yes: 'Cancel posting', no: 'Keep it',
    run: async () => { if (await run(() => api.cancelPosting(company, p.id), `${p.reference || p.id} cancelled.`)) q.reload() },
  })
  return (<>
    <PageHead caption={`${company} · operations`} title="Failed postings"><button className="btn" onClick={q.reload}><Icon name="sync" size={18} /> Refresh</button></PageHead>
    <Loaded q={q}>{(list) => (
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
    )}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

// ---------------- Device health ----------------

export function DeviceHealthPage({ company, go }) {
  const q = useLoad(() => api.deviceHealth(company), [company], { refreshMs: 60000 })
  return (<>
    <PageHead caption={`${company} · devices`} title="Device health" />
    <Loaded q={q}>{(list) => {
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

export function ItemSyncPage({ company }) {
  const q = useLoad(() => api.itemSync(company).catch((e) => (e.status === 404 ? null : Promise.reject(e))), [company])
  return (<>
    <PageHead caption={`${company} · devices`} title="Item sync" />
    <Loaded q={q}>{(s) => {
      if (!s) return <div className="card pad"><p className="mtext"><b>Not available yet.</b></p><p className="note">The middleware's item sync cache is not switched on on this server. Handhelds sync items as before.</p></div>
      const snaps = s.snapshots || []
      return (<>
        <Tiles items={[
          ['Store scopes cached', snaps.length, 'teal', null, 'store'],
          ['Changes last asked', s.changesLastUtc ? ago(s.changesLastUtc) : 'never', 'navy', null, 'sync'],
          ['Devices up to date', s.devicesUpToDate ?? 0, 'green', null, 'check'],
          ['Devices more than a day behind', s.devicesBehind ?? 0, s.devicesBehind ? 'amber' : 'teal', null, 'alert'],
        ]} />
        <div className="card"><header><h2>Snapshots the devices download</h2></header><div className="scroll"><table><thead><tr><th>Scope</th><th>Built in D365FO</th><th>Taken by middleware</th><th>Files</th><th>Items · barcodes</th><th>Served today</th></tr></thead><tbody>
          {snaps.map((x, i) => <tr key={i}><td><b>{x.scope}</b><div className="note">{x.company}</div></td><td>{when(x.builtUtc) || '—'}</td><td>{when(x.takenUtc) || '—'}</td><td>{x.parts ?? '—'} parts · {bytes(x.bytes)}</td><td>{x.items ?? '—'} · {x.barcodes ?? '—'}</td><td>{x.servedToday ?? 0}</td></tr>)}
          {!snaps.length && <tr><td colSpan="6" className="empty">No snapshots taken yet.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded>
  </>)
}

// ---------------- Import from D365FO ----------------

export function ImportPage({ company, run }) {
  const [ask, setAsk] = useState(null)
  const [result, setResult] = useState(null)
  const [busy, setBusy] = useState(false)
  useEffect(() => { setResult(null) }, [company])
  const start = () => setAsk({
    title: 'Import from D365FO?',
    text: 'Reads Hub users, their stores and module access, menus, module switches, devices, setup codes, feedback, the sign-in log and device work from D365FO into the middleware. Rows already here are updated by their key, never duplicated. It can take a few minutes.',
    warn: 'Changes made in the portal since the last import are overwritten by what D365FO holds for the same rows.',
    yes: 'Import', danger: false,
    run: async () => { setBusy(true); const r = await run(() => api.importFromD365(company), 'Import finished.'); setBusy(false); if (r) setResult({ at: new Date().toISOString(), tables: r.tables || [] }) },
  })
  const tables = result?.tables || []
  return (<>
    <PageHead caption={`${company} · admin`} title="Import from D365FO">
      <button className="btn o" onClick={start} disabled={busy}><Icon name="download" size={18} /> {busy ? 'Importing…' : 'Import now'}</button>
    </PageHead>
    <p className="sub">The middleware is the master for Hub users, devices, menus and feedback. This takes them over once from D365FO; run it again to bring D365FO's rows in again.</p>
    {busy && <div className="warn mb">Importing. Keep this page open.</div>}
    {result && (
      <div className="card">
        <header><h2>Result</h2><span className="note">{when(result.at)}</span></header>
        <div className="scroll"><table><thead><tr><th>Table</th><th className="num">Read from D365FO</th><th className="num">Stored</th><th /></tr></thead><tbody>
          {tables.map((t) => <tr key={t.table}><td><b>{t.table}</b></td><td className="num code num20">{t.read ?? 0}</td><td className="num code num20">{t.stored ?? 0}</td><td>{(t.stored ?? 0) < (t.read ?? 0) ? <span className="st amber">{(t.read ?? 0) - (t.stored ?? 0)} not stored</span> : <span className="st green">All stored</span>}</td></tr>)}
          {!tables.length && <tr><td colSpan="4" className="empty">No tables reported.</td></tr>}
        </tbody></table></div>
      </div>
    )}
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}
