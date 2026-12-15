import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Confirm, CountLogCard, LoadError, Loaded, Pager, Pill } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when, money } from '../labels.js'

const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId', 'wmsLocationId']
const dimsOf = (l) => DIMS.map((d) => l[d]).filter(Boolean).join(' · ')
const keyOf = (l) => [l.itemId, ...DIMS.map((d) => l[d] || '')].join('|')

export default function Journal({ company, route, go, run }) {
  // Read every 5 s while D365FO posts in the background (9 Dec 2026), else every 20 s.
  const [posting, setPosting] = useState(false)
  const q = useLoad(() => api.count(company, route.id), [company, route.id], { refreshMs: posting ? 5000 : 20000 })
  const nowPosting = !!q.data?.count?.postRequested && !q.data?.count?.posted
  useEffect(() => { setPosting(nowPosting) }, [nowPosting])
  const [logStamp, setLogStamp] = useState(0)
  const log = { reload: () => setLogStamp((n) => n + 1) }
  // Lines one page at a time (user, 4 Dec 2026): size blank = the company's Lines per page.
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const [busy, setBusy] = useState(false)
  const [ask, setAsk] = useState(null)
  // Every journal line by default; the flag narrows to lines with a variance (user, 1 Dec 2026).
  const [onlyVariance, setOnlyVariance] = useState(false)
  const lines = useLoad(() => api.journalLines(company, route.id, { page, size, variance: onlyVariance ? 1 : '', q: query }), [company, route.id, page, size, onlyVariance, query])
  const act = async (fn, ok) => { setBusy(true); await run(fn, ok); setBusy(false); q.reload(); log.reload() }

  return (<>
    <div className="crumb"><a onClick={() => go('count', { id: route.id })}>{route.id}</a> › Journal</div>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
    <Loaded q={q}>{({ count: c, posting }) => {
      const posted = c.state === 'Posted' || !!c.posted
      const written = !!c.journalId
      // Posting (user, 2 Dec 2026): Post now shows for users who can post, and is enabled when D365FO's
      // Inventory hub parameters allow posting this count type; otherwise the journal is posted in D365FO.
      const canPost = !!posting?.canPost
      const allowed = posting?.allowed === true
      // A large count is split into several journals (user, 4 Dec 2026).
      // Counts written before the split (4 Dec 2026) have no parts: their one journal is shown as one.
      const parts = c.journals?.length ? c.journals : c.journalId ? [{ part: 1, journalId: c.journalId, posted: c.posted || null }] : []
      const many = parts.length > 1
      // Deleted in D365FO (user, 4 Dec 2026: "add the journal not found message").
      const lost = parts.filter((p) => p.missing && !p.posted)
      return (<>
        {q.error && <LoadError error={q.error} />}
        {posting?.reachable === false && <div className="err mb">D365FO is not reachable right now, so nothing can be posted from here. Journals still to write are tried again when it is back. Reload to check again.</div>}
        {lost.length > 0 && <div className="err mb"><b>{lost.length === 1 ? `Journal ${lost[0].journalId} is not in D365FO any more.` : `${lost.length} journals are not in D365FO any more: ${lost.map((p) => p.journalId).join(', ')}.`}</b> {lost.length === 1 ? "It was" : "They were"} deleted there, so nothing was posted from {lost.length === 1 ? "it" : "them"} and the on-hand did not change by {lost.length === 1 ? "it" : "them"}.
          {' '}Write again makes a new journal from the counted lines; it is not posted until someone posts it. Cancel count closes the count without a journal.
          {' '}{lost.length === parts.filter((p) => !p.posted).length && !parts.some((p) => p.posted) && <><button className="btn d" disabled={busy} onClick={() => setAsk({ title: `Cancel count ${c.countId}?`, text: 'Its journals are gone from D365FO and none was posted. The count is closed as cancelled; nothing reaches D365FO.', yes: 'Cancel count', no: 'Keep count', run: () => act(() => api.cancel(company, c.countId), `${c.countId} cancelled.`) })}>Cancel count</button>{' '}</>}
          <button className="btn" disabled={busy} onClick={() => setAsk({ title: 'Write the journal again?', text: `A new counting journal is made in D365FO from this count's lines, in place of ${lost.map((p) => p.journalId).join(', ')}. Nothing is posted.`, yes: 'Write again', no: 'Not now', danger: false, run: () => act(() => api.rewriteJournal(company, c.countId), 'Journal written again.') })}>Write again</button></div>}
        {c.state === 'JournalCreated' && !lost.length && <div className="ok mb">{many ? `${parts.length} journals created in D365FO.` : `Journal ${c.journalId} created in D365FO.`}</div>}
        {c.state === 'JournalWaiting' && c.journalStopped && <div className="err mb acts"><span className="grow"><b>Not written to D365FO: it refused the journal {c.journalTries} times, so it is no longer tried automatically.</b>{c.journalError ? ` D365FO said: ${c.journalError}` : ''} Fix the problem in D365FO, then press Write again.</span>
          <button className="btn" disabled={busy} onClick={() => act(() => api.journal(company, c.countId), 'Journal written to D365FO.')}>Write again</button></div>}
        {c.state === 'JournalWaiting' && !c.journalStopped && <div className="warn mb">{many ? `Writing to D365FO: ${parts.filter((p) => p.journalId).length} of ${parts.length} journals written. The rest follow in the background.` : 'Not in D365FO yet.'}{c.journalError ? ` D365FO said: ${c.journalError}` : ''}{c.journalNextTry ? ` Next try: ${when(c.journalNextTry)}.` : ''}</div>}
        {c.postRequested && !posted && <div className="info mb">{many ? `Posting in D365FO: ${parts.filter((p) => p.posted).length} of ${parts.length} journals posted. The rest follow in the background.` : `Posting ${c.journalId} in D365FO. You can keep working; this page updates when it is done.`}</div>}
        {c.state !== 'JournalWaiting' && c.journalError && <div className="err mb">D365FO said: {c.journalError}</div>}
        <div className="titlerow"><h1>{c.countId}{c.journalId ? ` · ${c.journalId}` : ''}</h1><Pill s={c.state} />{c.hold && <span className="st grey">On hold</span>}</div>
        <p className="sub">{posted ? `Posted ${when(c.posted)}` : c.hold ? 'On hold' : 'Not posted'}</p>
        {parts.length > 0 && <Journals c={c} parts={parts} />}
        <div className="card"><header><h2>Journal lines</h2>
          <label className="cb"><input type="checkbox" checked={onlyVariance} onChange={(e) => { setOnlyVariance(e.target.checked); setPage(1) }} /><span>Only lines with variance</span></label>
          <span className="grow" />
          {!posted && written && <>
            <button className="btn" disabled={busy} onClick={() => act(() => api.hold(company, c.countId, !c.hold), c.hold ? 'Released for posting.' : 'On hold.')}>{c.hold ? 'Release' : 'Hold'}</button>
            {canPost && <button className="btn p" disabled={busy || !allowed || c.hold || lost.length > 0} onClick={() => setAsk({ title: many ? `Post ${parts.length} journals?` : `Post journal ${c.journalId}?`, text: `D365FO posts ${many ? 'them' : 'it'} in the background and the on-hand changes by the variance. You can keep working; this page shows when ${many ? 'each journal is' : 'it is'} posted. This cannot be undone.`, yes: 'Post now', no: 'Not now', danger: false, run: () => act(() => api.post(company, c.countId), (r) => (r?.started === false ? 'Already posted.' : 'Posting started. This page shows when it is done.')) })}>Post now</button>}
          </>}</header>
          {!posted && written && canPost && posting?.allowed === false && <div className="warn mb">Posting {posting.typeText} journals from the portal is off in D365FO (Inventory hub parameters). Post {c.journalId} in D365FO.</div>}
          {!posted && written && canPost && posting?.reachable !== false && (posting?.allowed === null || posting?.allowed === undefined) && <div className="warn mb">D365FO's Inventory hub parameters could not be read, so posting is not offered. Reload to try again.</div>}
          {!posted && written && !canPost && <div className="info mb">A user who can post journals, or D365FO, posts {c.journalId}.</div>}
          <div className="pad pager-top"><input className="search" type="search" placeholder="Search item, location, batch or serial" value={search}
            onChange={(e) => setSearch(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') { setQuery(search.trim()); setPage(1) } }} aria-label="Search journal lines" />
            <button className="btn" onClick={() => { setQuery(search.trim()); setPage(1) }}>Search</button>
            {query && <button className="btn" onClick={() => { setSearch(''); setQuery(''); setPage(1) }}>Clear</button>}</div>
          <Loaded q={lines}>{(pg) => {
            // One page from the server (user, 4 Dec 2026: lines per page); the summary covers every line.
            const known = (l) => l.onHand !== null && l.onHand !== undefined
            const s = pg.summary
            const bins = (x) => (Array.isArray(x) ? x.join(', ') : x || '')
            return (<>
              <SummaryTiles s={s} />
              <div className="scroll"><table><thead><tr><th>Item</th><th className="num">Counted</th><th className="num">On-hand</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Counted value</th><th className="num">On-hand value</th><th className="num">Variance value</th></tr></thead><tbody>
                {pg.rows.map((l) => {
                  const d = known(l) ? l.counted - l.onHand : null
                  const cost = l.unitCost
                  const has = cost !== null && cost !== undefined
                  return <tr key={keyOf(l)}><td><span className="iid">{l.itemId}</span>{dimsOf(l) && <div className="note">{dimsOf(l)}</div>}{!c.noBins && bins(l.bins) && <div className="note">bins {bins(l.bins)}</div>}</td>
                    <td className="num">{l.counted}</td><td className="num">{known(l) ? l.onHand : <span className="note">not read</span>}</td><td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{d === null ? '' : `${d > 0 ? '+' : ''}${d}`}</td>
                    <td className="num">{has ? money(cost, true) : <span className="note">not known</span>}</td>
                    <td className="num">{has ? money(l.counted * cost) : ''}</td><td className="num">{has && known(l) ? money(l.onHand * cost) : ''}</td>
                    <td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{has && d !== null ? `${d > 0 ? '+' : ''}${money(d * cost)}` : ''}</td></tr>
                })}
                {!pg.rows.length && <tr><td colSpan="8" className="empty">{query ? 'No line matches the search.' : onlyVariance ? 'No variance.' : 'No lines.'}</td></tr>}
                {s.lines > 0 && <tr className="total"><td colSpan="5"><b>Whole count</b><div className="note">every line, with or without variance</div></td><td className="num"><b>{money(s.countedValue)}</b></td><td className="num"><b>{money(s.onHandValue)}</b></td><td className={`num ${s.varianceValue < 0 ? 'diff' : 'pos'}`}><b>{s.varianceValue > 0 ? '+' : ''}{money(s.varianceValue)}</b></td></tr>}
              </tbody></table></div>
              <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
            </>)
          }}</Loaded></div>
        {/* Not found as grids of their own under the lines (user, 7 Dec 2026: "go with B"). */}
        {lines.data?.summary?.missingCount > 0 && <NotFoundCard company={company} countId={route.id} kind="missing" count={lines.data.summary.missingCount} stamp={`${lines.data.summary.lines}|${lines.data.summary.notFoundOnHand}`}
          title="Not found: counted as 0" note={c.type === 'WallToWall' ? `Items D365FO holds in these locations that ${c.noBins ? 'nobody' : 'no bin'} found. Each goes to the journal as 0, so its on-hand here becomes 0.` : "Items of this count nobody found. Each goes to the journal as 0, so its on-hand here becomes 0."} />}
        {lines.data?.summary?.otherStockCount > 0 && <NotFoundCard company={company} countId={route.id} kind="other" count={lines.data.summary.otherStockCount} stamp={`${lines.data.summary.lines}|${lines.data.summary.notFoundOnHand}`}
          title="Other stock counted as 0" note="Items counted by batch above. Their stock here in any batch not counted goes to the journal as 0; the batches counted keep their count." />}
      </>)
    }}</Loaded>
    <CountLogCard company={company} id={route.id} stamp={logStamp} />
  </>)
}

/**
 * One step of the journal stepper (user, 4 Dec 2026: "use B · Stepper"): a dot on a line, the step's name and a
 * note. A running step fills its line as far as it has got.
 */
function Step({ state, label, note, pct }) {
  return (<div className={`jstep ${state}`} style={state === 'now' ? { '--fill': `${pct || 0}%` } : undefined}>
    <span className="dot" /><b>{label}</b><small>{note}</small></div>)
}

/**
 * The count's journals in D365FO and how far they are (user, 4 Dec 2026: "in portal we should be able to see the
 * journals created for that count and its progress"): written and posted out of all, and each journal's state.
 */
function Journals({ c, parts }) {
  const written = parts.filter((p) => p.journalId).length
  const posted = parts.filter((p) => p.posted).length
  const failed = parts.filter((p) => !p.journalId && p.error).length
  const gone = parts.filter((p) => p.missing && !p.posted).length
  const known = parts.some((p) => p.lines != null)
  const sent = parts.reduce((t, p) => t + (p.lines || 0), 0)
  const inD365 = parts.reduce((t, p) => t + (p.journalLines ?? 0), 0)
  const n = parts.length
  const allWritten = written === n
  const allPosted = posted === n
  // The latest time of a kind across the journals.
  const last = (k) => parts.map((p) => p[k]).filter(Boolean).sort().at(-1)
  const state = (p) => p.posted ? ['Posted', 'green'] : p.missing ? ['Not in D365FO', 'red'] : p.journalId ? ['Written', 'teal'] : p.error ? ['Not written', 'red'] : c.journalWorking ? ['Writing', 'navy'] : ['Waiting', 'grey']
  return (<div className="card"><header><h2>Journals in D365FO</h2>
    <span className="note">{known ? `${sent.toLocaleString()} counted lines in ` : ''}{parts.length} journal{parts.length === 1 ? '' : 's'}{c.differencesOnly ? ', only lines with a difference sent' : ''}</span></header>
    <div className="pad">
      <div className="jsteps">
        <Step state="done" label="Accepted" note={known ? `${sent.toLocaleString()} counted lines` : '—'} />
        <Step state={failed || gone ? 'bad' : allWritten ? 'done' : 'now'} pct={(written / n) * 100}
          label={allWritten ? `Written ${n} of ${n}` : `Writing ${written} of ${n}`}
          note={gone ? `${gone} not in D365FO any more` : allWritten ? [parts.some((p) => p.journalLines != null) && `${inD365.toLocaleString()} line${inD365 === 1 ? '' : 's'} in D365FO`, last('written') && when(last('written'))].filter(Boolean).join(' · ') || '—' : failed ? `${failed} not written yet` : `${n - written} journal${n - written === 1 ? '' : 's'} to go`} />
        <Step state={allPosted ? 'done' : c.postRequested ? 'now' : 'todo'} pct={(posted / n) * 100}
          label={allPosted ? `Posted ${n} of ${n}` : 'Posting'}
          note={allPosted ? (last('posted') ? when(last('posted')) : when(c.posted)) : c.postRequested ? `${posted} of ${n} posted` : c.hold ? 'On hold' : allWritten ? 'Not asked yet' : '—'} />
        <Step state={allPosted ? 'done' : 'todo'} label={allPosted ? 'Done' : 'Posted'} note={allPosted ? 'On-hand updated in D365FO' : '—'} />
      </div>
      {failed > 0 && <p className="note diff">{failed} journal{failed === 1 ? '' : 's'} not written yet: {c.journalStopped ? 'no longer tried automatically; press Write again once fixed in D365FO.' : 'D365FO is asked again later.'}</p>}
    </div>
    <div className="scroll"><table><thead><tr><th>Part</th><th>Journal</th><th>State</th><th className="num">Counted lines</th><th className="num">Lines in D365FO</th><th>Written</th><th>Posted</th></tr></thead><tbody>
      {parts.map((p) => { const [t, k] = state(p); return <tr key={p.part}><td>{p.part}</td><td><span className="iid">{p.journalId || '—'}</span>{p.error && !p.journalId && <div className="note diff">{p.error}</div>}</td>
        <td><span className={`st ${k}`}>{t}</span></td><td className="num">{p.lines != null ? p.lines.toLocaleString() : '—'}</td><td className="num">{p.journalLines != null ? p.journalLines.toLocaleString() : '—'}</td>
        <td>{p.written ? when(p.written) : '—'}</td><td>{p.posted ? when(p.posted) : '—'}</td></tr> })}
    </tbody>{parts.length > 1 && <tfoot><tr><td colSpan={3}>Total</td><td className="num">{sent.toLocaleString()}</td><td className="num">{written ? inD365.toLocaleString() : '—'}</td><td colSpan={2} /></tr></tfoot>}</table></div>
  </div>)
}

/** The whole journal at a glance, over every line (user, 7 Dec 2026: in place of the loose "5 line(s) · 3 with variance"). */
function SummaryTiles({ s }) {
  const sign = (v) => `${v > 0 ? '+' : ''}${money(v)}`
  const nfValue = s.notFoundValue || 0
  const zero = (s.missingCount || 0) + (s.otherStockCount || 0)
  return (<div className="jtiles">
    <div><span>Counted lines</span><b>{s.lines.toLocaleString()}</b><small>{s.varianceLines.toLocaleString()} with variance{s.notRead ? ` · ${s.notRead.toLocaleString()} without on-hand` : ''}</small></div>
    {zero > 0 && <div><span>Counted as 0</span><b>{zero.toLocaleString()}</b><small>on-hand {(s.notFoundOnHand || 0).toLocaleString()} goes to 0</small></div>}
    <div><span>Counted value</span><b>{money(s.countedValue)}</b><small>on-hand {money(s.onHandValue)}</small></div>
    <div><span>Variance of counted lines</span><b className={s.varianceValue < 0 ? 'diff' : s.varianceValue > 0 ? 'pos' : ''}>{sign(s.varianceValue)}</b></div>
    {zero > 0 && <div><span>Variance with counted as 0</span><b className={s.varianceValue + nfValue < 0 ? 'diff' : 'pos'}>{sign(s.varianceValue + nfValue)}</b><small>counted as 0 {sign(nfValue)}</small></div>}
  </div>)
}

/** Lines of 0 for stock nobody found, one page at a time with their on-hand (user, 7 Dec 2026). */
function NotFoundCard({ company, countId, kind, count, title, note, stamp }) {
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(null)
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const q = useLoad(() => api.journalLines(company, countId, { page, size, nf: kind, q: query }), [company, countId, kind, page, size, query, stamp], { keep: true })
  const known = (v) => v !== null && v !== undefined
  const go = () => { setQuery(search.trim()); setPage(1) }
  return (<div className="card"><header><h2>{title}</h2><span className="st grey">{count.toLocaleString()}</span></header>
    <p className="note pad">{note}</p>
    <div className="pad pager-top"><input className="search" type="search" placeholder="Search item, name or location" value={search}
      onChange={(e) => setSearch(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') go() }} aria-label={`Search ${title}`} />
      <button className="btn" onClick={go}>Search</button>
      {query && <button className="btn" onClick={() => { setSearch(''); setQuery(''); setPage(1) }}>Clear</button>}</div>
    <Loaded q={q}>{(pg) => {
      const onHand = pg.rows.reduce((t, l) => t + (l.onHand || 0), 0)
      return (<>
        <div className="scroll"><table><thead><tr><th>Item</th><th>Name</th><th>Location</th><th className="num">On-hand</th><th className="num">Counted</th><th className="num">Variance</th><th className="num">Unit cost</th><th className="num">Variance value</th></tr></thead><tbody>
          {pg.rows.map((l) => {
            const has = known(l.unitCost)
            const d = known(l.onHand) ? -l.onHand : null
            return <tr key={keyOf(l)}><td><span className="iid">{l.itemId}</span></td><td>{l.name || <span className="note">not known</span>}</td><td>{l.wmsLocationId}</td>
              <td className="num">{known(l.onHand) ? l.onHand : <span className="note">not read</span>}</td><td className="num">0</td>
              <td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{d === null ? '' : d > 0 ? `+${d}` : d}</td>
              <td className="num">{has ? money(l.unitCost, true) : <span className="note">not known</span>}</td>
              <td className={`num ${d < 0 ? 'diff' : d > 0 ? 'pos' : ''}`}>{has && d !== null ? `${d > 0 ? '+' : ''}${money(d * l.unitCost)}` : ''}</td></tr>
          })}
          {!pg.rows.length && <tr><td colSpan="8" className="empty">{query ? 'No line matches the search.' : 'No lines.'}</td></tr>}
          {pg.rows.length > 0 && pg.pages > 1 && <tr className="total"><td colSpan="3"><b>This page</b></td><td className="num"><b>{onHand.toLocaleString()}</b></td><td colSpan="4" /></tr>}
        </tbody></table></div>
        <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
      </>)
    }}</Loaded></div>)
}
