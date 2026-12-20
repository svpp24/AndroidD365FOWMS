import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Chip, Icon, Info, Loaded, Switch, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { SuggestionSetupCard } from './Suggested.jsx'
import { NEW_COUNT_TYPE, when } from '../labels.js'

const pad = (n) => String(n).padStart(2, '0')
const localHour = (utcHour) => { const d = new Date(); d.setUTCHours(utcHour, 0, 0, 0); return `${pad(d.getHours())}:${pad(d.getMinutes())}` }

/** Settings › Counting: D365FO's count journals (read-only), recounts and large counts. */
export function CountingSettings({ company, run, isAdmin }) {
  // Count journals (user, 2 Dec 2026): D365FO's Inventory hub parameters, shown here read-only - they are set in D365FO.
  const [fresh, setFresh] = useState(0)
  const q = useLoad(() => api.setup(company, fresh > 0), [company, fresh], { keep: true, cache: fresh ? '' : `setup|${company}` })
  const typeName = { Hazard: 'Hazard (and blind counts made before)', WallToWall: 'Wall to wall', Cycle: 'Cycle count' }
  return (<>
    <Loaded q={q}>{(s) => (<div className="card">
      <header><h2>Count journals<Info label="Count journals">Set in D365FO: <b>Inventory hub › Setup › General › Inventory hub parameters</b>. Who may post from the portal: <b>Can post journals</b> on the Users page.</Info></h2><span className="grow" /><span className="note">from D365FO · read {when(s.readAt)}</span>
        <button className="btn" onClick={() => setFresh(fresh + 1)}>Read again</button></header>
      <div className="scroll"><table><thead><tr><th>Count type</th><th>Journal name</th><th>Posting from the portal</th></tr></thead><tbody>
        {s.countJournals.map((r) => <tr key={r.countType}><td><b>{typeName[r.countType] || r.countType}</b></td>
          <td>{r.journalNameId ? <>{r.journalNameId}{r.journalName && <div className="note">{r.journalName}</div>}</> : <span className="warn">Not set - journals can't be made for this type</span>}</td>
          <td>{r.allowPosting ? <span className="st green">Allowed</span> : <><span className="st grey">Not allowed</span> <span className="note">posted in D365FO</span></>}</td></tr>)}
      </tbody></table></div>
    </div>)}</Loaded>
    <RecountLimit company={company} run={run} />
    {isAdmin && <CountRulesCard company={company} run={run} />}
    {isAdmin && <ReasonsCard company={company} run={run} />}
    {isAdmin && <SuggestionSetupCard company={company} run={run} />}
    <JournalSize company={company} run={run} /></>)
}

/** Max recounts per bin (user, 3 Dec 2026): 5 unless changed; a bin at the limit can't be sent back again. */
/** Large counts (user, 4 Dec 2026): a count's journal goes to D365FO in journals of at most this many lines, several written at once. */
function JournalSize({ company, run }) {
  const q = useLoad(() => api.countSettings(company), [company], { cache: `countset|${company}` })
  const [val, setVal] = useState({})
  const [busy, setBusy] = useState(false)
  return (<Loaded q={q}>{(s) => {
    const lines = val.lines ?? s.journalLines
    const par = val.par ?? s.journalParallel
    const diff = val.diff ?? !!s.journalDifferencesOnly
    const ok = Number.isInteger(lines) && lines >= s.journalLinesMin && lines <= s.journalLinesMax && Number.isInteger(par) && par >= 1 && par <= s.parallelMax
    const save = async () => { setBusy(true); const r = await run(() => api.saveCountSettings(company, { journalLines: lines, journalParallel: par, journalDifferencesOnly: diff }), `Journals of up to ${lines.toLocaleString()} lines, ${par} at once, ${diff ? 'only lines with a difference' : 'every counted line'}, for ${company}.`); setBusy(false); if (r) { setVal({}); q.reload() } }
    return (<div className="card"><header><h2>Large counts</h2></header>
      <div className="pad"><label className="field"><span>Lines per journal<Info label="Lines per journal">A count with more lines than this is split into several counting journals. {s.journalLinesMin.toLocaleString()} to {s.journalLinesMax.toLocaleString()} lines, default {s.defaultJournalLines.toLocaleString()}. A count keeps the size it started with.</Info></span>
        <input type="number" min={s.journalLinesMin} max={s.journalLinesMax} value={Number.isNaN(lines) ? '' : lines} onChange={(e) => setVal({ ...val, lines: parseInt(e.target.value, 10) })} style={{ width: 120, textAlign: 'right' }} aria-label="Lines per journal" /></label>
        <label className="field"><span>Journals written at once<Info label="Journals written at once">1 to {s.parallelMax}, default {s.defaultParallel}.</Info></span>
        <input type="number" min="1" max={s.parallelMax} value={Number.isNaN(par) ? '' : par} onChange={(e) => setVal({ ...val, par: parseInt(e.target.value, 10) })} style={{ width: 96, textAlign: 'right' }} aria-label="Journals written at once" /></label>
        <Switch on={diff} onChange={(v) => setVal({ ...val, diff: v })} label="Only send lines with a difference"
          info="Stock counted exactly as D365FO holds it gets no journal line, so large journals are written faster. A count keeps the setting it started with." />
        <div className="acts mt"><button className="btn p" disabled={busy || !ok || (lines === s.journalLines && par === s.journalParallel && diff === !!s.journalDifferencesOnly)} onClick={save}>Save</button></div></div>
    </div>)
  }}</Loaded>)
}

/**
 * Count rules (counting plan parts B and C, 18 Dec 2026): both off until switched on, the same for the whole company, portal
 * admins only. Before saving, what the limits would do to a count under review can be seen.
 */
function CountRulesCard({ company, run }) {
  const q = useLoad(() => api.countRules(company), [company])
  const [edit, setEdit] = useState(null)
  const [busy, setBusy] = useState(false)
  const [countId, setCountId] = useState('')
  const [preview, setPreview] = useState(null)
  return (<Loaded q={q}>{(saved) => {
    const r = edit ?? saved
    const set = (k, v) => { setEdit({ ...r, [k]: v }); setPreview(null) }
    const num = (k) => (e) => set(k, e.target.value === '' ? null : Number(e.target.value))
    const problem = r.acceptOn && !(r.acceptValue > 0 && r.acceptPct > 0) ? 'Give both the value and the % of on-hand.'
      : r.acceptPct > 100 ? 'The % of on-hand can be at most 100.'
      : r.recountOn && !(r.recountValue > 0) ? 'Give the value large differences start at.'
      : r.acceptOn && r.recountOn && r.recountValue <= r.acceptValue ? 'The recount value has to be above the value accepted.'
      : r.recountOn && r.recountPct < 0 ? "The recount % of on-hand can't be below zero."
      : r.acceptOn && r.recountOn && r.recountPct > 0 && r.recountPct <= r.acceptPct ? 'The recount % has to be above the % accepted.' : ''
    const save = async () => { setBusy(true); const ok = await run(() => api.saveCountRules(company, r), 'Count rules saved. Counts created from now on use them.'); setBusy(false); if (ok) { setEdit(null); q.reload() } }
    const look = async () => { setBusy(true); const p = await run(() => api.previewCountRules(company, countId.trim(), r)); setBusy(false); if (p) setPreview(p) }
    return (<div className="card"><header><h2>Count rules<Info label="Count rules">Values are in the company's currency. Every decision is in the count log and can be taken back until the journal is created. Changed limits apply to counts created from then on.</Info></h2><span className="note">{saved.acceptOn || saved.recountOn ? `On since ${when(saved.since)}${saved.changedBy ? ` by ${saved.changedBy}` : ''}` : 'Off'}</span></header>
      <div className="pad">
        <Switch on={!!r.acceptOn} onChange={(v) => set('acceptOn', v)} label="Accept small differences"
          info="An item is accepted when its difference is inside both limits. Never when on-hand is none, below zero or not read, or the item has no cost price. Judged once every bin of the location is counted." />
        {r.acceptOn && <div className="row2">
          <label className="field"><span>Up to this value</span><input type="number" min="0" step="0.01" value={r.acceptValue ?? ''} onChange={num('acceptValue')} style={{ width: 120, textAlign: 'right' }} /></label>
          <label className="field"><span>and this % of on-hand</span><input type="number" min="0" max="100" step="0.1" value={r.acceptPct ?? ''} onChange={num('acceptPct')} style={{ width: 96, textAlign: 'right' }} /></label></div>}
        <Switch on={!!r.recountOn} onChange={(v) => set('recountOn', v)} label="Send large differences back for a recount"
          info="Once per item and location, to another counter when the store has one. Only that item goes back, in every bin it was counted in; the bins' other items keep their counts. It counts towards the item's recount limit; after that a person decides." />
        {r.recountOn && <div className="row2">
          <label className="field"><span>From this value</span><input type="number" min="0" step="0.01" value={r.recountValue ?? ''} onChange={num('recountValue')} style={{ width: 120, textAlign: 'right' }} /></label>
          <label className="field"><span>or this % of on-hand (optional)</span><input type="number" min="0" step="1" value={r.recountPct ?? ''} onChange={num('recountPct')} style={{ width: 96, textAlign: 'right' }} /></label></div>}
        {problem && <p className="warn">{problem}</p>}
        {(r.acceptOn || r.recountOn) && <div className="row2 mt"><label className="field"><span>Try on a count under review</span>
          <input value={countId} onChange={(e) => { setCountId(e.target.value); setPreview(null) }} placeholder="S0104-C-0002" style={{ width: 160 }} /></label>
          <button className="btn" disabled={busy || !countId.trim() || !!problem} onClick={look}>Show what it would do</button></div>}
        {preview && <p className="info">{preview.items} items judged: {preview.accepted} accepted, {preview.recount} sent back for a recount, {preview.person} left for a person. Nothing was changed.</p>}
        <div className="acts mt"><button className="btn p" disabled={busy || !edit || !!problem} onClick={save}>Save</button>
          {edit && <button className="btn" disabled={busy} onClick={() => { setEdit(null); setPreview(null) }}>Undo changes</button>}</div>
      </div></div>)
  }}</Loaded>)
}

/** Reasons for differences (counting plan part C4, 20 Dec 2026): the list the review offers; with none, the review shows no Reason. */
const SOME_REASONS = ['Damaged', 'Theft or unknown loss', 'Receiving error', 'Sold not scanned', 'Wrong item counted']
function ReasonsCard({ company, run }) {
  const q = useLoad(() => api.countReasons(company), [company])
  const [edit, setEdit] = useState(null)
  const [busy, setBusy] = useState(false)
  return (<Loaded q={q}>{({ setup, causes }) => {
    const s = edit ?? setup
    const rows = s.reasons
    const set = (reasons) => setEdit({ ...s, reasons })
    const names = rows.map((r) => r.name.trim().toLowerCase())
    const problem = names.some((n) => !n) ? 'Give every reason a name.' : new Set(names).size < names.length ? 'A reason is in the list twice.' : ''
    const save = async () => { setBusy(true); const ok = await run(() => api.saveCountReasons(company, { ...s, required: s.required && rows.length > 0 }), 'Reasons saved.'); setBusy(false); if (ok) { setEdit(null); q.reload() } }
    return (<div className="card"><header><h2>Reasons for differences<Info label="Reasons for differences">The review asks for one of these on each item with a difference. Items the count rules accept get “Within tolerance”. The reason is in the count log, the Excel export and the results history.</Info></h2></header>
      <div className="pad">
        {rows.length > 0 && <table className="reasons"><thead><tr><th>Reason</th><th>Suggest for<Info label="Suggest for">When the review finds this likely cause, it offers the reason with one click.</Info></th><th /></tr></thead><tbody>
          {rows.map((r, i) => (<tr key={i}>
            <td><input value={r.name} maxLength={60} aria-label={`Reason ${i + 1}`} onChange={(e) => set(rows.map((x, n) => (n === i ? { ...x, name: e.target.value } : x)))} /></td>
            <td><select value={r.cause} aria-label={`Likely cause for ${r.name || `reason ${i + 1}`}`} onChange={(e) => set(rows.map((x, n) => (n === i ? { ...x, cause: e.target.value } : x)))}>
              <option value="">None</option>{causes.map((c) => <option key={c} value={c} disabled={c !== r.cause && rows.some((x) => x.cause === c)}>{c}</option>)}</select></td>
            <td><button className="btn icononly" title="Remove" aria-label={`Remove ${r.name || `reason ${i + 1}`}`} onClick={() => set(rows.filter((_, n) => n !== i))}><Icon name="trash" /></button></td>
          </tr>))}
        </tbody></table>}
        <div className="acts"><button className="btn" disabled={rows.length >= 50} onClick={() => set([...rows, { name: '', cause: '' }])}>Add a reason</button>
          {!rows.length && <button className="btn" onClick={() => set(SOME_REASONS.map((name) => ({ name, cause: '' })))}>Start with common reasons</button>}</div>
        {rows.length > 0 && <Switch on={!!s.required} onChange={(v) => setEdit({ ...s, required: v })} label="A reason is required"
          info="Accept all and Create journal wait until every item with a difference has one." />}
        {edit && problem && <p className="warn">{problem}</p>}
        <div className="acts mt"><button className="btn p" disabled={busy || !edit || !!problem} onClick={save}>Save</button>
          {edit && <button className="btn" disabled={busy} onClick={() => setEdit(null)}>Undo changes</button>}</div>
      </div></div>)
  }}</Loaded>)
}

function RecountLimit({ company, run }) {
  const q = useLoad(() => api.countSettings(company), [company], { cache: `countset|${company}` })
  const [val, setVal] = useState(null)
  const [busy, setBusy] = useState(false)
  return (<Loaded q={q}>{(s) => {
    const v = val ?? s.maxRecounts
    const ok = Number.isInteger(v) && v >= 1 && v <= s.limit
    const save = async () => { setBusy(true); const r = await run(() => api.saveCountSettings(company, { maxRecounts: v }), `Max recounts per bin is ${v} for ${company}.`); setBusy(false); if (r) { setVal(null); q.reload() } }
    return (<div className="card"><header><h2>Recounts</h2></header>
      <div className="pad"><label className="field"><span>Max recounts per bin<Info label="Max recounts per bin">1 to {s.limit}, default {s.defaultMaxRecounts}. A bin that has had this many recounts is accepted or left as it is.</Info></span>
        <input type="number" min="1" max={s.limit} value={Number.isNaN(v) ? '' : v} onChange={(e) => setVal(parseInt(e.target.value, 10))} style={{ width: 96, textAlign: 'right' }} aria-label="Max recounts per bin" /></label>
        <div className="acts mt"><button className="btn p" disabled={busy || !ok || v === s.maxRecounts} onClick={save}>Save</button></div></div>
    </div>)
  }}</Loaded>)
}

/** Lines per page (user, 4 Dec 2026): long line lists load one page at a time; each page can also pick its own. */
export function PageSize({ company, run }) {
  const q = useLoad(() => api.countSettings(company), [company], { cache: `countset|${company}` })
  const [val, setVal] = useState(null)
  const [busy, setBusy] = useState(false)
  return (<Loaded q={q}>{(s) => {
    const v = val ?? s.pageSize
    const ok = Number.isInteger(v) && v >= s.pageSizeMin && v <= s.pageSizeMax
    const save = async () => { setBusy(true); const r = await run(() => api.saveCountSettings(company, { pageSize: v }), `${v} lines per page for ${company}.`); setBusy(false); if (r) { setVal(null); q.reload() } }
    return (<div className="card"><header><h2>Pages</h2></header>
      <div className="pad"><label className="field"><span>Lines per page<Info label="Lines per page">How many lines the journal, bin, Items by location and Count log pages show at once. {s.pageSizeMin} to {s.pageSizeMax.toLocaleString()}, default {s.defaultPageSize}. Fewer lines load faster; anyone can show more on the page itself.</Info></span>
        <input type="number" min={s.pageSizeMin} max={s.pageSizeMax} value={Number.isNaN(v) ? '' : v} onChange={(e) => setVal(parseInt(e.target.value, 10))} style={{ width: 96, textAlign: 'right' }} aria-label="Lines per page" /></label>
        <div className="acts mt"><button className="btn p" disabled={busy || !ok || v === s.pageSize} onClick={save}>Save</button></div></div>
    </div>)
  }}</Loaded>)
}

export function StoresPage({ company }) {
  // The stores show as soon as they come; their portal users fill in after (user, 6 Dec 2026: "make stores ... faster").
  const q = useLoad(() => api.stores(company), [company], { cache: `stores|${company}` })
  const u = useLoad(() => api.users(company).catch(() => []), [company], { cache: `storeusers|${company}` })
  const users = u.data || []
  return (<><h1>Stores · {company}</h1>
    <Loaded q={q}>{(stores) => (
      <div className="card scroll"><table><thead><tr><th>Store</th><th>Name</th><th>Portal users</th></tr></thead><tbody>
        {stores.map((s) => {
          // The store's name from the middleware's copy of D365FO's store names (user, 9 Dec 2026).
          const name = <td>{s.name || <span className="note">not known</span>}</td>
          if (u.data === undefined) return <tr key={s.id}><td><Chip>{s.id}</Chip></td>{name}<td><span className="note">Loading…</span></td></tr>
          const who = users.filter((u) => u.active !== false && u.countSupervisor && !u.portalAdmin && (u.warehouses || []).some((w) => (typeof w === 'string' ? w : w.id) === s.id)).map((u) => u.userId)
          return <tr key={s.id}><td><Chip>{s.id}</Chip></td>{name}<td>{who.join(', ') || <span className="note">Admins only</span>}</td></tr>
        })}
        {!stores.length && <tr><td colSpan="3" className="empty">No stores yet.</td></tr>}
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
          {failed.map((f) => <tr key={f.countId}><td className="nowrap">{f.countId}</td><td>{f.error}</td><td><button className="btn" onClick={() => go('journal', { id: f.countId })}>Open</button></td></tr>)}
          {!failed.length && <tr><td colSpan="3" className="empty">None.</td></tr>}
        </tbody></table></div></div>
        <div className="card"><header><h2>Journals waiting to write</h2></header><div className="scroll"><table><thead><tr><th>Count</th><th>Store</th><th>Last error</th><th /></tr></thead><tbody>
          {waiting.map((c) => <tr key={c.countId}><td><span className="iid">{c.countId}</span><div className="note">{c.description}</div></td><td><Chip>{c.store}</Chip></td><td>{c.journalError || '—'}</td><td><button className="btn" onClick={() => go('journal', { id: c.countId })}>Open</button></td></tr>)}
          {!waiting.length && <tr><td colSpan="4" className="empty">None.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded></>)
}

/** Clean-up (moved from D365FO, 1 Dec 2026): how long each kind of record is kept. 0 keeps it. */
const CLEANUP_ROWS = [
  ['D365FO', [['postedPostingsDays', 'Posted postings'], ['failedPostingsDays', 'Failed and cancelled postings']]],
  ['Middleware', [['signInLogDays', 'Sign-in log'], ['feedbackDays', 'Feedback, with its pictures and logs'], ['finishedCountDays', 'Posted and cancelled counts'], ['hazardRequestDays', 'Hazard count requests, once handled and their webhook done'], ['countResultDays', 'Count results history (graphs compare this year with last)']]],
  ['Handhelds', [['finishedJournalDays', 'Finished counting journals'], ['orderHistoryDays', 'Order history'], ['oldWorkDays', 'Old unsent work']]],
]

export function CleanupPage({ company, run, embedded }) {
  const q = useLoad(() => api.cleanup(company), [company], { cache: `cleanup|${company}` })
  return (<>{!embedded && <h1>Clean-up · {company}</h1>}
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
      <Switch on={!!s.enabled} label="Clean up every night" info="Records older than their days are removed. 0 days keeps them." onChange={(v) => setS({ ...s, enabled: v })} />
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
