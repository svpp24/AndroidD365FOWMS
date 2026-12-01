import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Chip, Loaded, Switch, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { NEW_COUNT_TYPE, when } from '../labels.js'

const pad = (n) => String(n).padStart(2, '0')
const localHour = (utcHour) => { const d = new Date(); d.setUTCHours(utcHour, 0, 0, 0); return `${pad(d.getHours())}:${pad(d.getMinutes())}` }

export function Setup({ company, run }) {
  const q = useLoad(() => api.setup(company), [company])
  return (<><h1>Count setup · {company}</h1>
    <Loaded q={q}>{(s) => <SetupForm company={company} initial={s} run={run} reload={q.reload} />}</Loaded></>)
}

function SetupForm({ company, initial, run, reload }) {
  const [s, setS] = useState(initial)
  const [busy, setBusy] = useState(false)
  useEffect(() => setS(initial), [initial])
  const hour = Number.isInteger(s.autoPostHourUtc) ? s.autoPostHourUtc : 23
  const save = async () => { setBusy(true); await run(() => api.saveSetup(company, { autoPost: s.autoPost || {}, autoPostHourUtc: hour }), `Saved for ${company}.`); setBusy(false); reload() }
  return (<>
    <div className="card scroll"><table><thead><tr><th>Count type</th><th>Auto-post at night</th></tr></thead><tbody>
      {Object.entries(NEW_COUNT_TYPE).map(([k, l]) => <tr key={k}><td>{k === 'Hazard' ? 'Hazard (and blind counts made before)' : l}</td><td><input type="checkbox" aria-label={`Auto-post ${l}`} checked={!!s.autoPost?.[k]} onChange={(e) => setS({ ...s, autoPost: { ...(s.autoPost || {}), [k]: e.target.checked } })} /></td></tr>)}
    </tbody></table></div>
    <div className="card pad form">
      <label>Auto-post time (UTC)<select value={hour} onChange={(e) => setS({ ...s, autoPostHourUtc: +e.target.value })}>{Array.from({ length: 24 }, (_, h) => <option key={h} value={h}>{pad(h)}:00 UTC ({localHour(h)} your time)</option>)}</select></label>
    </div>
    <button className="btn p" disabled={busy} onClick={save}>Save</button>
  </>)
}

export function StoresPage({ company }) {
  const q = useLoad(async () => {
    const [stores, users] = await Promise.all([api.stores(company), api.users(company).catch(() => [])])
    return { stores, users }
  }, [company])
  return (<><h1>Stores · {company}</h1>
    <Loaded q={q}>{({ stores, users }) => (
      <div className="card scroll"><table><thead><tr><th>Store</th><th>Portal users</th></tr></thead><tbody>
        {stores.map((s) => {
          const who = users.filter((u) => u.active !== false && u.portalAccess && !u.portalAdmin && (u.warehouses || []).some((w) => (typeof w === 'string' ? w : w.id) === s.id)).map((u) => u.userId)
          return <tr key={s.id}><td><Chip>{s.id}</Chip></td><td>{who.join(', ') || <span className="note">Admins only</span>}</td></tr>
        })}
        {!stores.length && <tr><td colSpan="2" className="empty">No stores yet.</td></tr>}
      </tbody></table></div>
    )}</Loaded></>)
}

export function StatusPage({ company, go }) {
  const q = useLoad(() => api.status(company), [company], { refreshMs: 60000 })
  return (<><h1>System status · {company}</h1>
    <Loaded q={q}>{(s) => {
      const waiting = s.journalsWaiting || []
      const failed = s.journalsFailed || []
      return (<>
        <Tiles items={[
          ['Counts open', s.countsOpen ?? 0],
          ['Journals waiting to write', waiting.length, waiting.length ? 'amber' : ''],
          ['Failed to write', failed.length, failed.length ? 'red' : 'green'],
          ['Posted in the last 7 days', s.postedLast7Days ?? 0, 'green'],
        ]} />
        <div className="card"><header><h2>Failed to write to D365FO</h2></header><div className="scroll"><table><thead><tr><th>Count</th><th>D365FO said</th><th /></tr></thead><tbody>
          {failed.map((f) => <tr key={f.countId}><td>{f.countId}</td><td>{f.error}</td><td><button className="btn" onClick={() => go('journal', { id: f.countId })}>Open</button></td></tr>)}
          {!failed.length && <tr><td colSpan="3" className="empty">None.</td></tr>}
        </tbody></table></div></div>
        <div className="card"><header><h2>Journals waiting to write</h2></header><div className="scroll"><table><thead><tr><th>Count</th><th>Store</th><th>Last error</th><th /></tr></thead><tbody>
          {waiting.map((c) => <tr key={c.countId}><td>{c.countId}<div className="note">{c.description}</div></td><td><Chip>{c.store}</Chip></td><td>{c.journalError || '—'}</td><td><button className="btn" onClick={() => go('journal', { id: c.countId })}>Open</button></td></tr>)}
          {!waiting.length && <tr><td colSpan="4" className="empty">None.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded></>)
}

/** Clean-up (moved from D365FO, 1 Dec 2026): how long each kind of record is kept. 0 keeps it. */
const CLEANUP_ROWS = [
  ['D365FO', [['postedPostingsDays', 'Posted postings'], ['failedPostingsDays', 'Failed and cancelled postings']]],
  ['Middleware', [['signInLogDays', 'Sign-in log'], ['feedbackDays', 'Feedback, with its pictures and logs'], ['finishedCountDays', 'Posted and cancelled counts']]],
  ['Handhelds', [['finishedJournalDays', 'Finished counting journals'], ['orderHistoryDays', 'Order history'], ['oldWorkDays', 'Old unsent work']]],
]

export function CleanupPage({ company, run }) {
  const q = useLoad(() => api.cleanup(company), [company])
  return (<><h1>Clean-up · {company}</h1>
    <Loaded q={q}>{(s) => <CleanupForm company={company} initial={s} run={run} reload={q.reload} />}</Loaded></>)
}

function CleanupForm({ company, initial, run, reload }) {
  const [s, setS] = useState(initial)
  const [busy, setBusy] = useState(false)
  useEffect(() => setS(initial), [initial])
  const num = (k) => (Number.isInteger(s[k]) ? s[k] : 0)
  const save = async () => { setBusy(true); await run(() => api.saveCleanup(company, s), `Saved for ${company}.`); setBusy(false); reload() }
  const runNow = async () => {
    setBusy(true)
    const r = await run(() => api.runCleanup(company), (x) => x.result)
    setBusy(false)
    if (r) reload()
  }
  return (<>
    <div className="card pad">
      <Switch on={!!s.enabled} label="Clean up every night" note="Records older than their days are removed. 0 days keeps them." onChange={(v) => setS({ ...s, enabled: v })} />
      <p className="note mt">{s.lastRunUtc ? `Last run ${when(s.lastRunUtc)}: ${s.lastRunResult}` : 'Not run yet.'}</p>
    </div>
    {CLEANUP_ROWS.map(([title, rows]) => (
      <div key={title} className="card"><header><h2>{title}</h2></header>
        <div className="scroll"><table><thead><tr><th>Keep</th><th className="num">Days</th></tr></thead><tbody>
          {rows.map(([k, l]) => <tr key={k}><td>{l}</td><td className="num">
            <input type="number" min="0" max="3650" value={num(k)} onChange={(e) => setS({ ...s, [k]: Math.max(0, Math.min(3650, parseInt(e.target.value || '0', 10))) })} aria-label={`${l} days`} style={{ width: 96, textAlign: 'right' }} />
          </td></tr>)}
          {title === 'Handhelds' && <tr><td colSpan="2"><Switch on={!!s.deviceCleanup} label="Handhelds clean up their own data" onChange={(v) => setS({ ...s, deviceCleanup: v })} /></td></tr>}
        </tbody></table></div></div>
    ))}
    <div className="acts"><button className="btn p" disabled={busy} onClick={save}>Save</button><button className="btn" disabled={busy} onClick={runNow}>{busy ? 'Working…' : 'Run now'}</button></div>
  </>)
}
