import { useEffect, useMemo, useRef, useState } from 'react'
import { api, feedbackPictureUrl } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, PageHead, Pager, Pill, Tiles, usePages } from '../components.jsx'
import { prefetch, useLoad } from '../hooks.js'
import { FEEDBACK_STATUS, FEEDBACK_TYPE, ago, bytes, compareVersions, duration, when } from '../labels.js'

// ---------------- Feedback (any portal user) ----------------

export function FeedbackPage({ company, run, store }) {
  const [filter, setFilter] = useState('open')
  const [type, setType] = useState('')
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  // One page from the server (6 Dec 2026: every feedback at once timed out at 2 million).
  const q = useLoad(() => api.feedback(company, { status: filter, type, store, page, size }), [company, filter, type, store, page, size], { refreshMs: 60000 })
  const [sel, setSel] = useState(null)
  const panel = useRef(null)
  const pick = (f) => { setSel(f); setTimeout(() => panel.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }), 30) }
  const pickFilter = (k) => { setFilter(k); setPage(1) }
  return (<>
    <PageHead caption={`${company} · operations`} title="Feedback" />
    <Loaded q={q}>{(pg) => {
      const list = pg.rows
      const n = (k) => pg.counts?.[k] ?? 0
      const cur = (sel && list.find((f) => f.feedbackId === sel.feedbackId)) || sel
      return (
        <div className="split wide-left">
          <div className="card">
            <header>
              <h2>Inbox</h2>
              <Filters value={filter} onChange={pickFilter} items={[['open', 'Open', n('open')], ['New', 'New', n('New')], ['InProgress', 'In progress', n('InProgress')], ['Done', 'Done', n('Done')], ['WontDo', "Won't do", n('WontDo')], ['all', 'All', n('all')]]} />
              <select value={type} onChange={(e) => { setType(e.target.value); setPage(1) }} aria-label="Type" className="hdrend"><option value="">Every type</option>{Object.entries(FEEDBACK_TYPE).map(([k, l]) => <option key={k} value={k}>{l}</option>)}</select>
            </header>
            <div className="scroll"><table><thead><tr><th>Feedback</th><th>From</th><th>State</th></tr></thead><tbody>
              {list.map((f) => (
                <tr key={f.feedbackId} className={`click ${f.feedbackId === cur?.feedbackId ? 'sel' : ''}`} onClick={() => pick(f)}>
                  <td><b>{f.message || '(no text)'}</b><div className="note">{FEEDBACK_TYPE[f.type] || f.type}{f.screen ? ` · ${f.screen}` : ''}{f.hasPicture ? ' · with picture' : ''}</div></td>
                  <td>{f.user || '—'}{f.warehouse && <> <Chip>{f.warehouse}</Chip></>}<div className="note">{when(f.submitted)}</div></td>
                  <td><Pill s={f.status} map={FEEDBACK_STATUS} /></td>
                </tr>
              ))}
              {!list.length && <tr><td colSpan="3" className="empty">{n('all') ? 'Nothing in this list.' : 'No feedback yet.'}</td></tr>}
            </tbody></table></div>
            {pg.total > 50 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="feedback" onPage={setPage} onSize={(v) => { setSize(v); setPage(1) }} />}
          </div>
          <div ref={panel}>
            {cur ? <FeedbackDetail key={`${cur.feedbackId}|${cur.status}`} company={company} run={run} f={cur} reload={q.reload} onClose={() => setSel(null)} />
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
  const paged = usePages('postings', store)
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
    <Loaded q={q}>{(everything) => ((list, { rows: pageRows, pager }) => (
      <div className="card">
        <header><h2>Failed in D365FO's post queue</h2><span className="note">{list.length} posting{list.length === 1 ? '' : 's'}</span></header>
        <div className="scroll"><table><thead><tr><th>What</th><th>Store</th><th>From</th><th>When</th><th>D365FO said</th><th /></tr></thead><tbody>
          {pageRows.map((p) => (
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
        {pager}
      </div>
    ))(...((l) => [l, paged(l)])(everything.filter((p) => !store || p.warehouse === store)))}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

// ---------------- Device health ----------------

export function DeviceHealthPage({ company, go, store }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  // One page from the server, worst first, with the tiles worked out there (6 Dec 2026: 5,000 devices drew slowly).
  const q = useLoad(() => api.deviceHealth(company, { page, size, store }), [company, page, size, store], { refreshMs: 60000 })
  useEffect(() => setPage(1), [store])
  return (<>
    <PageHead caption={`${company} · devices`} title="Device health" />
    <Loaded q={q}>{(pg) => {
      const t = pg.tiles
      return (<>
        <Tiles items={[
          ['Checked in last hour', t.lastHour, 'green', null, 'check'],
          ['With work waiting to send', t.waiting, t.waiting ? 'amber' : 'teal', null, 'sync'],
          ['Silent for 2+ days', t.silent, t.silent ? 'red' : 'teal', null, 'alert'],
          ['On an older app version', t.old, 'navy', null, 'phone'],
        ]} />
        <div className="card"><div className="scroll"><table><thead><tr><th>Device</th><th>Store</th><th>Last check-in</th><th>Waiting to send</th><th>Last data sync</th><th>App</th></tr></thead><tbody>
          {pg.rows.map((d) => {
            const a = d.lastCheckIn ? (Date.now() - new Date(d.lastCheckIn).getTime()) / 1000 : Infinity
            const cls = a < 3600 ? 'green' : a < 2 * 86400 ? 'amber' : 'red'
            return (
              <tr key={d.deviceId} className="click" onClick={() => go('device', { id: d.deviceId })}>
                <td><b>{d.name || d.deviceId}</b>{d.name && <div className="note wrapall">{d.deviceId}</div>}</td>
                <td>{d.warehouse ? <Chip>{d.warehouse}</Chip> : '—'}</td>
                <td><span className={`st ${cls}`}>{d.lastCheckIn ? ago(d.lastCheckIn) : 'never'}</span></td>
                <td>{d.queuePending || 0}{d.queuePending > 0 && d.oldestQueuedSeconds ? <span className="note"> (oldest {duration(d.oldestQueuedSeconds)})</span> : null}
                  {d.queueFailed > 0 && <div><span className="st red">{d.queueFailed} failed</span></div>}</td>
                <td>{d.lastSync ? when(d.lastSync) : 'never'}</td>
                <td>{d.appVersion || '—'}{d.old && <div><span className="st amber">old</span></div>}</td>
              </tr>
            )
          })}
          {!pg.rows.length && <tr><td colSpan="6" className="empty">No devices have checked in yet.</td></tr>}
        </tbody></table></div>
        {pg.total > 50 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="devices" onPage={setPage} onSize={(v) => { setSize(v); setPage(1) }} />}</div>
      </>)
    }}</Loaded>
  </>)
}

// ---------------- Data sync (the middleware builds the snapshots, 1 Dec 2026) ----------------

// What each kind of data in the sync is called on the page (the middleware's area names).
const DATA_KINDS = { ITEMS: 'Items', VARIANTS: 'Variants', BARCODES: 'Barcodes', UNITS: 'Units and conversions', CATEGORIES: 'Categories' }
const kindName = (area) => DATA_KINDS[area] || area.charAt(0) + area.slice(1).toLowerCase()

export const readItemSync = (company) => api.itemSync(company).catch((e) => (e.status === 404 ? null : Promise.reject(e)))
export const readHandheldData = (company) => api.handheldData(company).catch((e) => (e.status === 404 ? [] : Promise.reject(e)))
export const readCopies = (company) => api.copies(company).catch((e) => (e.status === 404 ? [] : Promise.reject(e)))

export function ItemSyncPage({ company, run, go }) {
  // Shown at once from the last visit, then read again; the lists card's read starts with the page's (6 Dec 2026).
  // Started while the page draws (an effect would run after the card's own).
  useMemo(() => prefetch(`copies|${company}`, () => readCopies(company)), [company])
  const q = useLoad(() => readItemSync(company), [company], { cache: `itemsync|${company}` })
  const stores = useLoad(() => api.warehouses(company).catch(() => []), [company], { cache: `warehouses|${company}` })
  const [store, setStore] = useState('')
  const [ask, setAsk] = useState(null)
  // Only a fresh answer starts following a read (the last visit's copy shows while it is read again).
  const busy = !q.loading && !!(q.data?.running || q.data?.queued?.length)
  // Sync now (user, 2 Dec 2026): the page drives the read itself, a step about every 20 s, and shows
  // its progress live; without it, the timer picks the read up within 5 minutes.
  const [live, setLive] = useState(null)
  const [, tick] = useState(0)
  const following = useRef(false)
  useEffect(() => {
    if (!busy || following.current) return undefined
    following.current = true
    let stop = false
    ;(async () => {
      while (!stop) {
        let s = null
        try { s = await api.runItemSync(company) } catch { await new Promise((r) => setTimeout(r, 5000)) }
        if (stop) break
        if (s) { setLive(s); if (!s.running && !(s.queued || []).length) break }
        if (s && !s.ranHere) await new Promise((r) => setTimeout(r, 4000))
      }
      following.current = false
      if (!stop) { setLive(null); q.reload() }
    })()
    return () => { stop = true; following.current = false }
  }, [busy, company])
  // The elapsed clock moves every second while a read runs.
  useEffect(() => { if (!busy) return undefined; const t = setInterval(() => tick((n) => n + 1), 1000); return () => clearInterval(t) }, [busy])
  const name = (id) => (stores.data || []).find((s) => s.id.toUpperCase() === id.toUpperCase())?.name || ''
  const target = store ? `store ${store}${name(store) ? ' · ' + name(store) : ''}` : 'all stores'
  const read = (kind) => setAsk({
    title: kind === 'full' ? `Full read for ${target}?` : `Incremental read for ${target}?`,
    text: kind === 'full'
      ? (store ? 'Every item of this store is read from D365FO again and its snapshot is rebuilt.' : 'Every item, barcode, variant and unit is read from D365FO again, one page at a time. For a large catalogue this takes a while; handhelds keep the current snapshot until it is done.')
      : 'Only what changed in D365FO since the last read is read, then the snapshots are rebuilt. Usually a few minutes.',
    yes: kind === 'full' ? 'Start full read' : 'Start incremental read', danger: false,
    run: () => run(() => api.readItems(company, kind, store), 'Read asked for - it starts within 5 minutes.').then(() => q.reload()),
  })
  const syncNow = (kind) => setAsk({
    title: `Sync now: ${kind} read for ${target}?`,
    text: (q.data?.running ? 'The read running now is stopped and this one starts in its place. ' : '')
      + 'It starts at once and this page shows its progress. Keep the page open to drive it; if you leave, the timer carries on within 5 minutes.',
    yes: 'Sync now', danger: false,
    run: () => run(() => api.readItems(company, kind, store, true), 'Sync started.').then(() => q.reload()),
  })
  const switchMethod = (rowVersions) => setAsk({
    title: rowVersions ? 'Find item changes by row version?' : 'Find item changes by modified date?',
    text: rowVersions
      ? 'D365FO is asked every 5 minutes which items changed, and only those are read. Handhelds then get their item changes from the middleware. The first time, a full read runs to start from.'
      : 'It works at once. The middleware reads changes at the times set in Settings, by modified date, and handhelds get their item changes from D365FO again.',
    yes: rowVersions ? 'Use row versions' : 'Use modified dates', danger: false,
    run: () => run(() => api.setItemSyncMethod(company, rowVersions), rowVersions ? 'Item changes are found by row version now.' : 'Item changes are found by modified date now.').then(() => q.reload()),
  })
  const clear = () => setAsk({
    title: 'Clear all sync data?',
    text: 'Everything the middleware holds for ' + company + ' is deleted: items, barcodes, units, snapshots, store lists and cached pages. '
      + (q.data?.running ? 'The read running now is stopped. ' : '')
      + 'Nothing changes in D365FO. Handhelds keep what they have; new data reaches them after the next sync - press Full sync now afterwards.',
    yes: 'Clear sync data', danger: true,
    run: () => run(() => api.clearItemSync(company), 'Sync data cleared.').then(() => { setLive(null); q.reload() }),
  })
  return (<>
    <PageHead caption={`${company} · devices`} title="Data sync" />
    <Loaded q={q}>{(s0) => {
      const s = live ? { ...s0, ...live } : s0
      if (!s) return <div className="card pad"><p className="mtext"><b>Not available yet.</b></p></div>
      const c = s.copy
      const lines = c?.lines || []
      const total = lines.reduce((n, l) => n + l.rows, 0)
      // Snapshot columns: every kind of data any snapshot holds, in the middleware's order.
      const kinds = [...new Set([...lines.map((l) => l.area), ...s.snapshots.flatMap((x) => (x.lines || []).map((l) => l.area))])]
      const rowsOf = (x, area) => (x.lines || []).find((l) => l.area === area)?.rows
      return (<>
        <Tiles items={[
          ['Lines in the middleware', c ? total.toLocaleString() : '—', 'teal', c ? `${lines.length} kind(s) of data` : 'not read yet', 'sync'],
          ['Data as of', c ? when(c.builtAtUtc + 'Z') : '—', 'teal', c?.lastIncremental ? `incremental ${ago(c.lastIncremental)}` : null, 'clock'],
          ['Last full read', c?.lastFull ? ago(c.lastFull) : '—', 'teal', s.schedule.saved ? `full ${s.schedule.fullHours ? 'every ' + durationWords(s.schedule.fullHours * 60) : 'off'}, changes ${s.schedule.syncMinutes ? 'every ' + durationWords(s.schedule.syncMinutes) : 'off'}`
            : `every ${s.schedule.fullReadDays} days, nightly reads at ${String(s.schedule.readHourUtc).padStart(2, '0')}:00 UTC`, 'refresh'],
          ['Snapshots', s.snapshots.length, 'teal', `${s.stores.length} store(s) by assortment`, 'store'],
        ]} />
        <div className="card pad">
          <h2>Read from D365FO</h2>
          <div className="row wrap gap">
            <button className="btn p" onClick={() => syncNow('incremental')}>Sync now</button>
            <button className="btn" onClick={() => syncNow('full')}>Full sync now</button>
            <button className="btn" disabled={busy} onClick={() => read('incremental')}>Queue incremental read</button>
            <button className="btn" disabled={busy} onClick={() => read('full')}>Queue full read</button>
            <button className="btn d" onClick={clear}>Clear sync data</button>
          </div>
          {s.running && <SyncProgress r={s.running} />}
          {s.queued.map((x) => <p key={x.kind + x.store} className="note">Waiting: {x.kind} read for {x.store || 'all stores'} ({x.by})</p>)}
        </div>
        {s.method && <MethodCard m={s.method} hasCopy={!!c} onSwitch={switchMethod} />}
        <div className="info mb">How often the middleware and the handhelds sync is set in Settings: <button className="link" onClick={() => go('settings', { tab: 'middleware' })}>Middleware sync</button> · <button className="link" onClick={() => go('settings', { tab: 'handheld' })}>Handheld data</button>.</div>
        <CopiesCard company={company} run={run} items={{ c, total, schedule: s.schedule, nextUtc: s.nextUtc, masters: s.masters, running: busy, syncNow, reload: q.reload }} />
        <div className="card"><header><h2>What the middleware holds</h2></header><div className="scroll"><table><thead><tr><th>Data</th><th className="num">Lines</th><th className="num">Files</th><th className="num">Size</th></tr></thead><tbody>
          {lines.map((l) => <tr key={l.area}>
            <td><b>{kindName(l.area)}</b></td><td className="num">{l.rows.toLocaleString()}</td><td className="num">{l.files}</td><td className="num">{bytes(l.bytes)}</td>
          </tr>)}
          {lines.length > 0 && <tr><td><b>Total</b></td><td className="num"><b>{total.toLocaleString()}</b></td><td className="num">{lines.reduce((n, l) => n + l.files, 0)}</td><td className="num">{bytes(c.bytes)}</td></tr>}
          {!lines.length && <tr><td colSpan="4" className="empty">Nothing read yet. The first read starts when the first handheld syncs, or with Full read.</td></tr>}
        </tbody></table></div></div>
        <div className="card"><header><h2>Snapshots the handhelds download</h2></header><div className="scroll"><table><thead><tr><th>For</th>{kinds.map((k) => <th key={k} className="num">{kindName(k)}</th>)}<th>Files</th><th>Data as of</th></tr></thead><tbody>
          {s.snapshots.map((x) => <tr key={x.group || 'all'}>
            <td><b>{x.group ? 'Store assortment' : 'All items'}</b><div className="note">{x.group ? x.stores.join(', ') : 'stores not syncing by assortment'}</div></td>
            {kinds.map((k) => <td key={k} className="num">{rowsOf(x, k) != null ? rowsOf(x, k).toLocaleString() : '—'}</td>)}
            <td>{x.files} · {bytes(x.bytes)}</td><td>{when(x.builtAtUtc + 'Z')}</td>
          </tr>)}
          {!s.snapshots.length && <tr><td colSpan={kinds.length + 3} className="empty">None yet. The first read starts when the first handheld syncs, or with Full read.</td></tr>}
        </tbody></table></div></div>
        <div className="card"><header><h2>Recent reads</h2></header><div className="scroll"><table><thead><tr><th>Read</th><th>Started</th><th>Took</th><th className="num">D365FO requests</th><th>Result</th></tr></thead><tbody>
          {s.history.map((h) => <tr key={h.started}>
            <td><b>{h.kind}</b> · {h.store || 'all stores'}<div className="note">{h.by}</div></td>
            <td>{when(h.started)}</td><td>{h.finished ? duration((new Date(h.finished) - new Date(h.started)) / 1000) : '—'}</td>
            <td className="num">{h.d365Calls} · {duration(h.d365Seconds)}</td>
            <td>{h.error ? <span className="warn">{h.error}</span> : 'Done'}</td>
          </tr>)}
          {!s.history.length && <tr><td colSpan="5" className="empty">No reads yet.</td></tr>}
        </tbody></table></div></div>
        {s.rowVersion && !s.method?.rowVersions && <RowVersionCard v={s.rowVersion} />}
        <Confirm ask={ask} onClose={() => setAsk(null)} />
      </>)
    }}</Loaded>
  </>)
}

/** How item changes are found (docs/row-version-sync-plan.md, phase 4, 16 Dec 2026), and the last reads by row version. */
function MethodCard({ m, hasCopy, onSwitch }) {
  const state = !m.rowVersions ? null : m.message ? m.message : !m.checkedUtc ? 'Not checked yet. The first check runs within 5 minutes.'
    : `Checked ${ago(m.checkedUtc)}. D365FO's safe point last moved ${ago(m.pointMovedUtc)}.`
  return (<div className="card"><header><h2>How item changes are found</h2></header>
    <div className="pad">
      <p className="mtext"><b>{m.rowVersions ? 'By row version, every 5 minutes' : 'By modified date'}</b>{m.by && <span className="note"> · set by {m.by}, {when(m.at)}</span>}</p>
      {state && <p className={m.message ? 'warn' : 'mtext'}>{state}</p>}
      {m.rowVersions && m.checkedUtc && !m.usable && <p className="mtext">D365FO can't give row versions now, so changes are read by modified date.</p>}
      <button className="btn" onClick={() => onSwitch(!m.rowVersions)}>{m.rowVersions ? 'Use modified dates' : 'Use row versions'}</button>
      {!hasCopy && <p className="note">Nothing is read yet. The first read is a full one.</p>}
    </div>
    {m.rowVersions && <div className="scroll"><table><thead><tr><th>Read</th><th className="num">Items changed</th><th className="num">Rows sent to handhelds</th><th className="num">Files written</th><th className="num">Store groups cut</th><th className="num">D365FO requests</th><th>Result</th></tr></thead><tbody>
      {m.log.map((r) => <tr key={r.at}>
        <td>{when(r.at)}<div className="note">{r.kind === 'changes' ? '5-minute check' : 'incremental read'}</div></td>
        <td className="num">{r.items.toLocaleString()}</td><td className="num">{r.rows.toLocaleString()}</td><td className="num">{r.files.toLocaleString()}</td><td className="num">{r.stores.toLocaleString()}</td>
        <td className="num">{r.calls} · {duration(r.seconds)}</td><td>{r.error ? <span className="warn">{r.error}</span> : 'Done'}</td>
      </tr>)}
      {!m.log.length && <tr><td colSpan="7" className="empty">No changes read yet. Checks that find nothing are not listed.</td></tr>}
    </tbody></table></div>}
  </div>)
}

/**
 * Row versions next to modified dates (docs/row-version-sync-plan.md, phase 3, 16 Dec 2026): shown only where
 * the middleware compares them. Handhelds still get what the modified dates found.
 */
function RowVersionCard({ v }) {
  return (<div className="card"><header><h2>Row versions compared with modified dates</h2></header>
    <div className="pad">
      <p className="mtext">A test next to the normal reads. Handhelds still get what the modified dates found.</p>
      {v.message && <p className="warn">Not compared: {v.message}</p>}
      {v.runs > 0 && <p className="mtext">{v.sinceUtc ? `Since ${when(v.sinceUtc)}: ` : ''}<b>{v.items.toLocaleString()}</b> changed item(s) in {v.runs} read(s). Missed by date: <b>{v.stale.toLocaleString()}</b>. Missed by row version: <b>{v.missed.toLocaleString()}</b>{v.pending ? `, ${v.pending} waiting for the next reads` : ''}.</p>}
    </div>
    <div className="scroll"><table><thead><tr><th>Read</th><th className="num">By row version</th><th className="num">By date</th><th className="num">Checked</th><th>Missed by date</th><th>Missed by row version</th><th className="num">Extra D365FO requests</th></tr></thead><tbody>
      {v.log.map((r) => <tr key={r.at}>
        <td>{when(r.at)}{r.note && <div className="note">{r.note}</div>}</td>
        <td className="num">{r.items.toLocaleString()}</td><td className="num">{r.dateItems.toLocaleString()}</td><td className="num">{r.checked.toLocaleString()}</td>
        <td>{r.staleCount ? <><b className="warn">{r.staleCount}</b>{r.stale.map((x) => <div key={x.item} className="note">{x.item}: {x.areas} ({x.tables})</div>)}</> : '0'}</td>
        <td>{r.missed.length ? <><b className="warn">{r.missed.length}</b><div className="note">{r.missed.join(', ')}</div></> : '0'}</td>
        <td className="num">{r.calls} · {duration(r.seconds)}</td>
      </tr>)}
      {!v.log.length && <tr><td colSpan="7" className="empty">Nothing compared yet. It starts with the next read.</td></tr>}
    </tbody></table></div></div>)
}

/**
 * Handheld data (user, 3 Dec 2026): each kind of data the handhelds keep - how often it syncs, the
 * menus that use it, and the fleet's last and next sync. A kind no menu uses is not sent.
 */
/** Settings › Middleware sync (user, 4 Dec 2026): the schedules of the middleware's copies of D365FO data. */
export function MiddlewareScheduleCard({ company, run }) {
  const q = useLoad(() => readItemSync(company), [company], { cache: `itemsync|${company}` })
  return (<Loaded q={q}>{(s) => {
    if (!s) return <div className="card pad"><p className="note">The middleware has no sync data for this company yet.</p></div>
    const busy = !!(s.running || s.queued?.length)
    return <CopiesCard company={company} run={run} mode="schedule" items={{ c: s.copy, schedule: s.schedule, nextUtc: s.nextUtc, masters: s.masters, running: busy, reload: q.reload }} />
  }}</Loaded>)
}

export function HandheldDataCard({ company, run, emptyText }) {
  const q = useLoad(() => readHandheldData(company), [company], { refreshMs: 30000, cache: `hhdata|${company}` })
  const [edit, setEdit] = useState({})
  const [bad, setBad] = useState({})
  const list = q.data || []
  if (!list.length) return emptyText && q.data ? <div className="card pad"><p className="note">{emptyText}</p></div> : null
  const val = (r, k) => (edit[r.kind]?.[k] ?? r.setting[k])
  const change = (r, k, v) => setEdit((e) => {
    const row = { ...e[r.kind], [k]: v }
    Object.keys(row).forEach((x) => row[x] === r.setting[x] && delete row[x]) // back to what is saved: no change
    const n = { ...e, [r.kind]: row }
    if (!Object.keys(row).length) delete n[r.kind]
    return n
  })
  const flag = (key, b) => setBad((x) => (!!x[key] === b ? x : { ...x, [key]: b }))
  const changes = Object.values(edit).reduce((n, row) => n + Object.keys(row).length, 0)
  const anyBad = Object.values(bad).some(Boolean)
  const save = async () => {
    const body = list.map((r) => ({ kind: r.kind, syncMinutes: Number(val(r, 'syncMinutes')), fullHours: Number(val(r, 'fullHours')), fullWifiCharging: !!val(r, 'fullWifiCharging') }))
    const ok = await run(() => api.saveHandheldData(company, body), 'Handheld data saved. Handhelds take it at their next check.')
    if (ok !== undefined) { setEdit({}); setBad({}); q.reload() }
  }
  const t = (s) => (s ? when(s) : '—')
  const next = (s) => (!s ? '—' : new Date(s) <= new Date() ? 'Due now' : when(s))
  return (
    <div className="card"><header><h2>Handheld data</h2><span className="note nowrap">what the handhelds keep, and how often · times in your time zone</span></header>
      <div className="scroll"><table className="hhdata"><thead><tr>
        <th>Data</th><th>Sync every</th><th>Full sync every</th><th>Last sync</th><th>Next sync</th><th>Handhelds</th></tr></thead><tbody>
        {list.map((r) => (
          <tr key={r.kind} className={r.used ? '' : 'off'}>
            <td className="nowrap"><b>{r.label}</b><div className="note">{r.detail}</div></td>
            <td><EveryPicker label={`${r.label}: sync every`} minutes value={Number(val(r, 'syncMinutes'))}
              onChange={(v) => change(r, 'syncMinutes', v)} onBad={(b) => flag(r.kind + ':m', b)} /></td>
            <td>{r.hasFull ? <>
              <EveryPicker label={`${r.label}: full sync every`} value={Number(val(r, 'fullHours'))}
                onChange={(v) => change(r, 'fullHours', v)} onBad={(b) => flag(r.kind + ':h', b)} />
              <label className="note nowrap" style={{ display: 'flex', gap: 6, alignItems: 'center', marginTop: 6 }}><input type="checkbox" checked={!!val(r, 'fullWifiCharging')} onChange={(e) => change(r, 'fullWifiCharging', e.target.checked)} /> Wi-Fi + charging</label>
            </> : <span className="note nowrap">always whole</span>}</td>
            <td className="nowrap">{r.used ? t(r.lastSyncUtc) : '—'}{r.used && r.hasFull && r.lastFullUtc && <div className="note">full {t(r.lastFullUtc)}</div>}</td>
            <td className="nowrap">{r.used ? next(r.nextSyncUtc) : 'Not sent'}{r.used && r.hasFull && r.nextFullUtc && <div className="note">full {next(r.nextFullUtc)}</div>}</td>
            <td className="nowrap">{!r.used ? '—' : !r.devices ? <span className="note">none reported yet</span>
              : <><span className={`ltag ${r.behind.length ? 'lwarn' : 'lok'}`}>{r.behind.length ? `${r.behind.length} of ${r.devices} behind` : `${r.devices} of ${r.devices} up to date`}</span>
                {r.behind.map((b) => <div key={b.deviceId} className="note">{b.name}: {b.lastUtc ? when(b.lastUtc) : 'never'}</div>)}</>}</td>
          </tr>
        ))}
      </tbody></table></div>
      <div className="pad" style={{ display: 'flex', alignItems: 'center', gap: 16, flexWrap: 'wrap' }}>
        <button className="btn p" disabled={!changes || anyBad} onClick={save}>Save</button>
        {changes > 0 && <span className="note nowrap" style={{ color: '#8e6a00' }}>{changes} change{changes > 1 ? 's' : ''} not saved</span>}
        <span className="note">Last sync: the oldest of the handhelds seen in the last 7 days. Next sync: the soonest due.</span>
      </div>
    </div>
  )
}

// Sync every in minutes, full sync every in hours: the usual times as buttons, Custom for the rest.
const EVERY_MIN = [15, 30, 60, 120, 360, 1440]
const EVERY_FULL_H = [0, 12, 24, 72, 168]
const durationWords = (m) => {
  const d = Math.floor(m / 1440), h = Math.floor((m % 1440) / 60), mi = m % 60
  return [d && `${d} day${d > 1 ? 's' : ''}`, h && `${h} hour${h > 1 ? 's' : ''}`, mi && `${mi} minute${mi > 1 ? 's' : ''}`].filter(Boolean).join(' ')
}
const chipText = (m) => (m === 0 ? 'Off' : m % 1440 === 0 ? `${m / 1440}d` : m % 60 === 0 ? `${m / 60}h` : `${m}m`)
const UNIT_MIN = { minutes: 1, hours: 60, days: 1440 }
// A time of day (9 Dec 2026): kept as minutes after midnight UTC, shown and typed in this browser's time zone.
const tzShift = () => new Date().getTimezoneOffset()
const utcToLocal = (m) => (m === '' || m === null || m === undefined ? '' : ((Number(m) - tzShift()) % 1440 + 1440) % 1440)
const localToUtc = (m) => (m === '' ? '' : ((m + tzShift()) % 1440 + 1440) % 1440)
const hhmm = (m) => (m === '' ? '' : `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`)
/** The time of day to save with an every: only with whole days, else none. */
const atFor = (everyMinutes, at) => (everyMinutes > 0 && everyMinutes % 1440 === 0 && at !== '' && at !== null && at !== undefined ? Number(at) : null)

/**
 * Handheld data's time picker (user, 3 Dec 2026, mock C): buttons for the usual times and Custom - a
 * number and a unit, the time in words under it. Sync every: 15 minutes to 7 days. Full sync every:
 * Off or 1 hour to 30 days. A custom time matching a button lights the button.
 */
function EveryPicker({ value, minutes = false, off = false, zeroText, onChange, onBad, label, at, onAt }) {
  const toM = (v) => (minutes ? v : v * 60)
  const fromM = (m) => (minutes ? m : m / 60)
  const presets = (minutes ? (off ? [0, ...EVERY_MIN] : EVERY_MIN) : EVERY_FULL_H).map(toM)
  const cur = toM(value)
  const [custom, setCustom] = useState(() => !presets.includes(cur))
  const start = () => (cur && cur % 1440 === 0 ? ['days', cur / 1440] : cur && cur % 60 === 0 ? ['hours', cur / 60] : [minutes ? 'minutes' : 'hours', minutes ? cur : cur / 60])
  const [box, setBox] = useState(() => { const [u, n] = start(); return { unit: u, num: String(n) } })
  const lo = minutes ? 15 : 60, hi = minutes ? 7 * 1440 : 30 * 1440
  const typed = Number(box.num) * UNIT_MIN[box.unit]
  const why = !custom ? '' : !(Number(box.num) > 0) ? 'Enter a number.' : typed < lo ? `At least ${durationWords(lo)}.` : typed > hi ? `At most ${durationWords(hi)}.`
    : !minutes && typed % 60 ? 'Whole hours only.' : ''
  useEffect(() => { onBad(!!why) }, [why])
  const pick = (m) => { setCustom(false); onChange(fromM(m)) }
  const type = (b) => {
    setBox(b)
    const m = Number(b.num) * UNIT_MIN[b.unit]
    if (Number(b.num) > 0 && presets.includes(m)) { pick(m); return }
    if (Number(b.num) > 0 && m >= lo && m <= hi && (minutes || m % 60 === 0)) onChange(fromM(m))
  }
  const openCustom = () => { const [u, n] = start(); setBox({ unit: u, num: String(n) }); setCustom(true) }
  return (<div className="every">
    <div className="chips" role="group" aria-label={label}>
      {presets.map((p) => <button key={p} type="button" className={!custom && p === cur ? 'on' : ''} onClick={() => pick(p)}>{chipText(p)}</button>)}
      <button type="button" className={custom ? 'on' : ''} onClick={openCustom}>Custom</button>
    </div>
    {custom && <div className={`custom${why ? ' bad' : ''}`}>
      <input type="number" min="1" aria-label={`${label}: number`} value={box.num} onChange={(e) => type({ ...box, num: e.target.value })} />
      <select aria-label={`${label}: unit`} value={box.unit} onChange={(e) => type({ ...box, unit: e.target.value })}>
        {(minutes ? ['minutes', 'hours', 'days'] : ['hours', 'days']).map((u) => <option key={u}>{u}</option>)}
      </select>
    </div>}
    {why ? <div className="everr">{why}</div>
      : <div className="note nowrap">{(custom ? typed : cur) === 0 ? (zeroText || (minutes ? 'Only when asked' : 'No scheduled full sync')) : <>Every <b>{durationWords(custom ? typed : cur)}</b>
        {onAt && (custom ? typed : cur) % 1440 === 0 && (at === '' || at === null || at === undefined ? ', from the last sync' : <> at <b>{hhmm(utcToLocal(at))}</b></>)}</>}</div>}
    {/* Every whole days: the time it runs (user, 9 Dec 2026: "not sure when sync will happen"). Blank: a day after the last sync. */}
    {onAt && !why && (custom ? typed : cur) > 0 && (custom ? typed : cur) % 1440 === 0 && <label className="everat"><span>at</span>
      <input type="time" aria-label={`${label}: at`} value={hhmm(utcToLocal(at ?? ''))}
        onChange={(e) => { const [h, mm] = e.target.value.split(':').map(Number); onAt(e.target.value ? String(localToUtc(h * 60 + mm)) : '') }} />
      {at !== '' && at !== null && at !== undefined && <button type="button" className="linkbtn" onClick={() => onAt('')}>Any time</button>}</label>}
  </div>)
}

/**
 * The middleware's own copies of D365FO's lists (user, 3 Dec 2026): the portal and handhelds are
 * answered from them and never wait on D365FO. Each has its own sync and full sync, on demand and on
 * its own schedule (0 = that periodic run off).
 */
/**
 * The middleware's copies of D365FO data. mode 'status' (Data sync): lines, last/next sync and Sync buttons.
 * mode 'schedule' (Settings, 4 Dec 2026): how often each list syncs, with Save.
 */
function CopiesCard({ company, run, items, mode = 'status' }) {
  const sched = mode === 'schedule'
  const q = useLoad(() => readCopies(company), [company], { refreshMs: 15000, cache: `copies|${company}` })
  const [edit, setEdit] = useState({})
  const [busy, setBusy] = useState('')
  const [copyBad, setCopyBad] = useState({})
  // The item read's lists and the warehouses/vendors lists: a parent row each, its lists as children (closed at first).
  const [open, setOpen] = useState({})
  const list = q.data || []
  if (!list.length) return null
  const sync = async (set, full) => {
    setBusy(set + (full ? ':full' : ':sync'))
    await run(() => api.syncCopy(company, set, full), (r) => (r?.lastError ? r.lastError : `${r?.label || set}: ${(r?.rows ?? 0).toLocaleString()} line(s) after ${full ? 'full sync' : 'sync'}.`))
    setBusy(''); q.reload()
  }
  const val = (c, k) => (edit[c.set]?.[k] ?? String(c.schedule[k] ?? ''))
  // Back to the saved time: no change, no Save.
  const change = (c, k, v) => setEdit((e) => {
    const row = { ...e[c.set], [k]: v }
    if (v === String(c.schedule[k] ?? '')) delete row[k]
    const n = { ...e, [c.set]: row }
    if (!Object.keys(row).length) delete n[c.set]
    return n
  })
  const flagCopy = (c, k, b) => setCopyBad((x) => (!!x[c.set + k] === b ? x : { ...x, [c.set + k]: b }))
  const save = async (c) => {
    const sm = Number(val(c, 'syncMinutes')), fh = Number(val(c, 'fullHours'))
    const ok = await run(() => api.saveCopySchedule(company, c.set, sm, fh, { syncAt: atFor(sm, val(c, 'syncAt')), fullAt: atFor(fh * 60, val(c, 'fullAt')) }), `${c.label}: schedule saved.`)
    if (ok !== undefined) { setEdit((e) => { const n = { ...e }; delete n[c.set]; return n }); q.reload() }
  }
  // The item read's schedule (3 Dec 2026): one for the item lists, one for warehouses and vendors; saved together.
  const ig = items && { set: '_items', label: 'Item read', schedule: items.schedule }
  const igDirty = !!edit._items && Object.keys(edit._items).length > 0
  const igBad = !!copyBad._itemsm || !!copyBad._itemsh || !!copyBad._itemsw
  const saveItems = async () => {
    const sm = Number(val(ig, 'syncMinutes')), fh = Number(val(ig, 'fullHours')), wm = Number(val(ig, 'mastersMinutes'))
    const ok = await run(() => api.saveItemSchedule(company, sm, fh, wm, { syncAt: atFor(sm, val(ig, 'syncAt')), fullAt: atFor(fh * 60, val(ig, 'fullAt')), mastersAt: atFor(wm, val(ig, 'mastersAt')) }), 'Item read: schedule saved.')
    if (ok !== undefined) { setEdit((e) => { const n = { ...e }; delete n._items; return n }); items.reload() }
  }
  const t = (s) => (s ? when(s) : '—')
  const next = (s) => (!s ? 'Off' : new Date(s) <= new Date() ? 'Due now' : when(s))
  return (
    <div className="card"><header><h2>{sched ? 'Middleware sync schedule' : 'Data kept in the middleware'}</h2><span className="note">times in your time zone</span>
        {items && <span className="hdrend acts">
          <button type="button" className="btn sm" onClick={() => setOpen({ items: true, masters: true })}>Expand all</button>
          <button type="button" className="btn sm" onClick={() => setOpen({})}>Collapse all</button>
        </span>}</header>
      <div className="scroll"><table className="hhdata"><thead><tr>
        <th>List</th><th className="num">Lines</th><th>Last sync</th><th>Next sync</th>
        {sched && <><th>Sync every</th><th>Full sync every</th></>}<th /></tr></thead><tbody>
        {items && (() => {
          // Every list the item read takes from D365FO, one row each (user, 3 Dec 2026): read together -
          // changes nightly at the read hour, a full read every N days - so they share times and buttons.
          const ic = items.c
          const sc = items.schedule
          const nightly = !sc.saved && Number(val(ig, 'syncMinutes')) === sc.syncMinutes
          const nextRead = items.nextUtc?.sync || ''
          const nextFull = items.nextUtc?.full || ''
          const areas = ic?.lines?.length ? ic.lines : Object.keys(DATA_KINDS).map((area) => ({ area, rows: null }))
          const ms = items.masters
          const msEvery = sc.mastersMinutes
          const msNext = ms?.checkedUtc && msEvery > 0 ? new Date(new Date(ms.checkedUtc).getTime() + msEvery * 60000).toISOString() : ''
          const saveBtn = igDirty && <button className="btn p sm" disabled={igBad} onClick={saveItems}>Save</button>
          const masters = [['Item warehouses', null], ['Vendors', ms?.vendors ?? null], ['Approved vendor rules', null], ['Return reasons and actions', null]]
          const lines = (n) => (n != null ? n.toLocaleString() : '—')
          const sum = (rs) => (rs.some((r) => r != null) ? rs.reduce((a, r) => a + (r || 0), 0) : null)
          const head = (id, name, note, count) => (
            <td><div className="grp">
              <button type="button" className="twist" aria-expanded={!!open[id]} aria-label={`${open[id] ? 'Collapse' : 'Expand'} ${name}`}
                onClick={() => setOpen((o) => ({ ...o, [id]: !o[id] }))}>{open[id] ? '▾' : '▸'}</button>
              <div><b>{name}</b><div className="note">{note} · {count} lists</div></div>
            </div></td>)
          const kids = (id, rows) => open[id] && rows.map(([name, n], i) => (
            <tr key={id + ':' + name} className={`kid${i === rows.length - 1 ? ' last' : ''}`}>
              <td>{name}</td><td className="num">{lines(n)}</td><td colSpan={sched ? 5 : 3} />
            </tr>))
          return (<>
            <tr className="parent">
              {head('items', 'Items and barcodes', 'item read', areas.length)}
              <td className="num">{lines(sum(areas.map((l) => l.rows)))}</td>
              <td>{items.running ? 'Running…' : t(ic?.lastIncremental || (ic?.builtAtUtc ? ic.builtAtUtc + 'Z' : ''))}<div className="note">full {t(ic?.lastFull)}</div></td>
              <td>{next(nextRead)}<div className="note">full {next(nextFull)}</div></td>
              {sched && <><td><EveryPicker key={'im' + sc.syncMinutes} label="Item read: sync every" minutes off zeroText="Off" value={Number(val(ig, 'syncMinutes'))}
                onChange={(v) => change(ig, 'syncMinutes', String(v))} onBad={(b) => flagCopy(ig, 'm', b)}
                at={val(ig, 'syncAt')} onAt={(v) => change(ig, 'syncAt', v)} />
                {nightly && <div className="note nowrap">nightly at {String(sc.readHourUtc).padStart(2, '0')}:00 UTC until saved</div>}</td>
              <td><EveryPicker key={'ih' + sc.fullHours} label="Item read: full sync every" zeroText="Off" value={Number(val(ig, 'fullHours'))}
                onChange={(v) => change(ig, 'fullHours', String(v))} onBad={(b) => flagCopy(ig, 'h', b)}
                at={val(ig, 'fullAt')} onAt={(v) => change(ig, 'fullAt', v)} /></td></>}
              <td className="nowrap">
                {sched ? saveBtn : <>
                  <button className="btn sm" disabled={items.running} onClick={() => items.syncNow('incremental')}>Sync</button>
                  <button className="btn sm" disabled={items.running} onClick={() => items.syncNow('full')}>Full sync</button></>}
              </td>
            </tr>
            {kids('items', areas.map((l) => [kindName(l.area), l.rows]))}
            <tr className="parent">
              {head('masters', 'Warehouses and vendors', 'read with the items', masters.length)}
              <td className="num">{lines(sum(masters.map((m) => m[1])))}</td>
              <td>{t(ms?.checkedUtc)}<div className="note">always whole</div></td>
              <td>{next(msNext)}</td>
              {sched && <><td><EveryPicker key={'iw' + msEvery} label="Warehouses and vendors: sync every" minutes off zeroText="Off" value={Number(val(ig, 'mastersMinutes'))}
                onChange={(v) => change(ig, 'mastersMinutes', String(v))} onBad={(b) => flagCopy(ig, 'w', b)}
                at={val(ig, 'mastersAt')} onAt={(v) => change(ig, 'mastersAt', v)} /></td>
              <td className="note">always whole</td></>}
              <td className="nowrap">{sched && saveBtn}</td>
            </tr>
            {kids('masters', masters)}
          </>)
        })()}
        {list.map((c) => {
          const dirty = !!edit[c.set] && Object.keys(edit[c.set]).some((k) => k !== 'bad')
          return (
            <tr key={c.set}>
              <td><b>{c.label}</b>{c.company === 'ALL' && <div className="note">all companies</div>}
                {c.lastError && <div className="warn">{c.lastError} ({t(c.lastErrorUtc)})</div>}</td>
              <td className="num">{c.rows.toLocaleString()}</td>
              <td>{c.running ? 'Running…' : t(c.lastSyncUtc)}<div className="note">full {t(c.lastFullUtc)}</div></td>
              <td>{next(c.nextSyncUtc)}<div className="note">full {next(c.nextFullUtc)}</div></td>
              {sched && <><td><EveryPicker key={'m' + c.schedule.syncMinutes} label={`${c.label}: sync every`} minutes off zeroText="Off" value={Number(val(c, 'syncMinutes'))}
                onChange={(v) => change(c, 'syncMinutes', String(v))} onBad={(b) => flagCopy(c, 'm', b)}
                at={val(c, 'syncAt')} onAt={(v) => change(c, 'syncAt', v)} /></td>
              <td><EveryPicker key={'h' + c.schedule.fullHours} label={`${c.label}: full sync every`} zeroText="Off" value={Number(val(c, 'fullHours'))}
                onChange={(v) => change(c, 'fullHours', String(v))} onBad={(b) => flagCopy(c, 'h', b)}
                at={val(c, 'fullAt')} onAt={(v) => change(c, 'fullAt', v)} /></td></>}
              <td className="nowrap">
                {sched ? dirty && <button className="btn p sm" disabled={!!copyBad[c.set + 'm'] || !!copyBad[c.set + 'h']} onClick={() => save(c)}>Save</button> : <>
                  <button className="btn sm" disabled={!!busy || c.running} onClick={() => sync(c.set, false)}>{busy === c.set + ':sync' ? 'Syncing…' : 'Sync'}</button>
                  <button className="btn sm" disabled={!!busy || c.running} onClick={() => sync(c.set, true)}>{busy === c.set + ':full' ? 'Syncing…' : 'Full sync'}</button></>}
              </td>
            </tr>
          )
        })}
      </tbody></table></div>
      <p className="note pad">{sched ? 'Sync adds and updates; full sync also removes what D365FO no longer has. The schedule is checked every 15 minutes. Sync now is on Data sync.' : 'Sync adds and updates; full sync also removes what D365FO no longer has.'}</p>
    </div>
  )
}

const STEP_NAMES = { lists: 'Store lists', scope: 'Store scope', plan: 'Planning', read: 'Reading from D365FO', merge: 'Merging', commit: 'Saving the copy', index: 'Lookups', cut: 'Snapshots' }

/** A read's live progress: its steps, the reads with their pages, rows so far and time. */
function SyncProgress({ r }) {
  const reads = r.reads || []
  const done = reads.filter((x) => x.done).length
  const steps = (r.steps || []).filter((x) => x !== 'scope' || r.store)
  const at = steps.indexOf(r.step)
  const pct = r.step === 'read' && reads.length ? Math.round((done / reads.length) * 100) : at >= 0 ? Math.round((at / steps.length) * 100) : 0
  const elapsed = r.started ? (Date.now() - new Date(r.started).getTime()) / 1000 : 0
  return (<div className="mt">
    <p className="mtext"><b>{r.kind === 'full' ? 'Full' : 'Incremental'} read</b> for {r.store || ((r.hub || []).length ? `the Inventory hub stores (${r.hub.join(', ')})` : 'all items')} · {STEP_NAMES[r.step] || r.step} · {duration(elapsed)} so far · {r.d365Calls} D365FO requests · asked by {r.by}</p>
    <div className="syncbar" role="progressbar" aria-valuenow={pct} aria-valuemin="0" aria-valuemax="100"><i style={{ width: `${pct}%` }} /></div>
    <div className="syncsteps">{steps.map((x, i) => <span key={x} className={i < at ? 'done' : i === at ? 'on' : ''}>{STEP_NAMES[x] || x}</span>)}</div>
    {reads.length > 0 && <div className="scroll mt"><table><thead><tr><th>Data</th><th>Store</th><th>Part</th><th className="num">Pages</th><th>State</th></tr></thead><tbody>
      {reads.map((x, i) => {
        // A company read splits each kind of data into parts by key, read side by side.
        const same = reads.filter((y) => y.feed === x.feed && y.warehouse === x.warehouse)
        const part = same.length > 1 ? `${same.indexOf(x) + 1} of ${same.length}` : 'all'
        const range = x.from || x.upTo ? `${x.from || 'start'} to ${x.upTo || 'end'}` : ''
        return <tr key={i}><td>{kindName(x.feed)}</td><td>{x.warehouse || 'all'}</td><td>{part}{range && <div className="note code">{range}</div>}</td><td className="num">{x.pages}</td><td>{x.done ? 'Done' : x.started ? 'Reading' : 'Waiting'}</td></tr>
      })}
    </tbody></table></div>}
    {Object.keys(r.rows || {}).length > 0 && <p className="note">Rows read: {Object.entries(r.rows).map(([k, v]) => `${kindName(k)} ${Number(v).toLocaleString()}`).join(' · ')}</p>}
  </div>)
}

// ---------------- Data inquiry (admins): the middleware's copy of the item data ----------------

const DATA_AREAS = [['ITEMS', 'Items'], ['BARCODES', 'Barcodes'], ['VARIANTS', 'Variants'], ['UNITS', 'Units'], ['CATEGORIES', 'Categories']]

export function DataInquiryPage({ company }) {
  const stores = useLoad(() => api.warehouses(company).catch(() => []), [company], { cache: `warehouses|${company}` })
  const [f, setF] = useState({ area: 'ITEMS', q: '', category: '', store: '', page: 0, sort: -1, dir: 'asc' })
  const [typed, setTyped] = useState({ q: '', category: '' })
  // Sorting (user, 3 Dec 2026): the middleware sorts every match, then pages - click again to reverse.
  const q = useLoad(() => api.dataInquiry(company, { area: f.area, q: f.q, category: f.category, store: f.store, page: f.page, ...(f.sort >= 0 ? { sort: f.sort, dir: f.dir } : {}) })
    .catch((e) => (e.status === 409 ? null : Promise.reject(e))), [company, f.area, f.q, f.category, f.store, f.page, f.sort, f.dir],
  // The rows stay while the next page or search is read; an answer seen before shows at once and is read again (6 Dec 2026).
  { keep: true, cache: `inquiry|${company}|${JSON.stringify(f)}` })
  const sortBy = (i) => setF({ ...f, page: 0, sort: i, dir: f.sort === i && f.dir === 'asc' ? 'desc' : 'asc' })
  const apply = () => setF({ ...f, q: typed.q.trim(), category: typed.category.trim(), page: 0 })
  const clear = () => { setTyped({ q: '', category: '' }); setF({ ...f, q: '', category: '', page: 0 }) }
  // A category row opens its items.
  const openCategory = (cat) => { setTyped({ q: '', category: cat }); setF({ ...f, area: 'ITEMS', q: '', category: cat, page: 0 }) }
  const enter = (e) => { if (e.key === 'Enter') apply() }

  return (<>
    <PageHead caption={`${company} · devices`} title="Data inquiry" />
    <div className="card pad">
      <div className="seg">{DATA_AREAS.map(([k, l]) => <button key={k} className={f.area === k ? 'on' : ''} onClick={() => setF({ ...f, area: k, page: 0, sort: -1, dir: 'asc' })}>{l}</button>)}</div>
      <div style={{ display: 'flex', gap: 12, alignItems: 'flex-end', flexWrap: 'wrap' }}>
        <label className="field" style={{ flex: '1 1 240px' }}><span>Search (every word, any column)</span>
          <input value={typed.q} placeholder="e.g. vitamin 1000 or a barcode" onChange={(e) => setTyped({ ...typed, q: e.target.value })} onKeyDown={enter} /></label>
        <label className="field" style={{ flex: '1 1 240px' }}><span>Category (with its sub-categories)</span>
          <input value={typed.category} placeholder="e.g. Health Care" onChange={(e) => setTyped({ ...typed, category: e.target.value })} onKeyDown={enter} /></label>
        <label className="field" style={{ flex: '1 1 200px' }}><span>Store</span>
          <select value={f.store} onChange={(e) => setF({ ...f, store: e.target.value, page: 0 })}>
            <option value="">Whole company</option>
            {(stores.data || []).map((w) => <option key={w.id} value={w.id}>{w.id}{w.name ? ' · ' + w.name : ''}</option>)}
          </select></label>
        <button className="btn p" onClick={apply}>Search</button>
        {(f.q || f.category) && <button className="btn" onClick={clear}>Clear</button>}
      </div>
    </div>
    <Loaded q={q}>{(a) => {
      if (!a) return <div className="card pad"><p className="mtext"><b>No item data yet.</b> Read it from D365FO on the Data sync page.</p></div>
      const from = a.total ? a.page * a.pageSize + 1 : 0
      const to = a.page * a.pageSize + a.rows.length
      const last = Math.max(0, Math.ceil(a.total / a.pageSize) - 1)
      return (<div className="card">
        <header><h2>{DATA_AREAS.find(([k]) => k === a.area)?.[1]} · {a.total.toLocaleString()}</h2><span className="grow" />
          <span className="note">{a.store ? (a.storeByAssortment ? `as ${a.store}'s handhelds get it (its assortment)` : `${a.store}: every item (not by assortment)`) : 'whole company'} · data as of {when(a.builtAtUtc + 'Z')}</span></header>
        <div className="scroll"><table><thead><tr>{a.columns.map((c, i) => <th key={i} className={`sortable ${a.area === 'CATEGORIES' && i > 0 ? 'num' : ''}`} onClick={() => sortBy(i)}
          aria-sort={f.sort === i ? (f.dir === 'asc' ? 'ascending' : 'descending') : 'none'}>{c}{f.sort === i && <span className="sortmark">{f.dir === 'asc' ? ' ▲' : ' ▼'}</span>}</th>)}</tr></thead><tbody>
          {a.rows.map((r, n) => <tr key={n}>{a.columns.map((_, i) => {
            const v = r[i] ?? ''
            if (a.area === 'CATEGORIES' && i === 0) return <td key={i}><button className="link" onClick={() => openCategory(v)} title="Show its items">{v}</button></td>
            // Item numbers and barcodes never wrap (user, 3 Dec 2026).
            const id = i === 0 || /^(item|barcode)/i.test(a.columns[i] || '')
            return <td key={i} className={a.area === 'CATEGORIES' && i > 0 ? 'num' : `${i === 0 ? 'code' : ''} ${id ? 'iid' : ''}`}>{v === '' ? '—' : v}</td>
          })}</tr>)}
          {!a.rows.length && <tr><td colSpan={a.columns.length} className="empty">Nothing matches.</td></tr>}
        </tbody></table></div>
        <div className="pad acts"><span className="note grow">{a.total ? `${from.toLocaleString()}–${to.toLocaleString()} of ${a.total.toLocaleString()}` : ''}</span>
          <button className="btn" disabled={a.page === 0} onClick={() => setF({ ...f, page: a.page - 1 })}>Previous</button>
          <button className="btn" disabled={a.page >= last} onClick={() => setF({ ...f, page: a.page + 1 })}>Next</button></div>
      </div>)
    }}</Loaded>
  </>)
}
