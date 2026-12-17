import { useState } from 'react'
import { api } from '../api.js'
import { Chip, Confirm, Icon, Loaded, PageHead, Pill } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { typeLabel } from '../labels.js'
import { Wizard } from './NewCount.jsx'

// Saved counts (user, 18 Dec 2026; docs/suggested-counts-plan.md, part D): a count set up once, used again by hand,
// every week or every month. The middleware makes the due ones (Counting/SavedCounts.cs).

export const DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']
const pad = (n) => String(n).padStart(2, '0')
export const hhmm = (min) => `${pad(Math.floor(min / 60))}:${pad(min % 60)}`
const nth = (d) => `${d}${d % 10 === 1 && d !== 11 ? 'st' : d % 10 === 2 && d !== 12 ? 'nd' : d % 10 === 3 && d !== 13 ? 'rd' : 'th'}`

/** "Every Monday at 06:00", "Every month on the 1st at 06:00", or "Only when used". */
export function repeatWords(s) {
  if (s.repeat === 'Weekly') return `Every ${DAYS[s.day]} at ${hhmm(s.at)}`
  if (s.repeat === 'Monthly') return `Every month on the ${nth(s.day)} at ${hhmm(s.at)}`
  return 'Only when used'
}

/** A moment in the store's own time zone: "Mon 21/12 06:00". */
export function whenIn(iso, timeZone) {
  if (!iso) return ''
  try {
    const p = Object.fromEntries(new Intl.DateTimeFormat('en-GB', { timeZone, weekday: 'short', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
      .formatToParts(new Date(iso)).map((x) => [x.type, x.value]))
    const thisYear = p.year === String(new Date().getFullYear())
    return `${p.weekday} ${p.day}/${p.month}${thisYear ? '' : `/${p.year}`} ${p.hour}:${p.minute}`
  } catch { return iso }
}

export function SavedCountsPage({ company, store, go, say, run }) {
  const q = useLoad(() => api.savedCounts(company), [company], { refreshMs: 60000 })
  const [ask, setAsk] = useState(null)
  const [busy, setBusy] = useState('')
  const act = async (id, fn, ok) => { setBusy(id); const r = await run(fn, ok); setBusy(''); q.reload(); return r }
  const use = async (s) => {
    const r = await act(s.id, () => api.useSavedCount(company, s.id))
    if (r?.countId) { say(`${r.countId} made ${r.released ? 'and released' : 'as a draft'}.${r.message ? ` ${r.message}` : ''}`, !!r.message); go('count', { id: r.countId }) }
  }
  return (<>
    <PageHead caption={`${company} · counts set up once`} title="Saved counts">
      <button className="btn o" onClick={() => go('savededit')}>New saved count<Icon name="plus" size={16} /></button>
    </PageHead>
    <p className="sub">Set up a count once, then use it again with one click, or let it repeat every week or every month. A saved count makes no new count while the last one it made is still open.</p>
    <Loaded q={q}>{(all) => {
      const list = all.filter((s) => !store || s.store === store)
      if (!list.length) return <div className="card pad"><div className="empty">{all.length ? `No saved counts for ${store}.` : 'No saved counts yet.'}</div></div>
      return (<div className="card"><div className="scroll"><table className="savedlist"><thead><tr><th>Saved count</th><th>Store</th><th>When</th><th>Next</th><th>Last count</th><th /></tr></thead><tbody>
        {list.map((s) => (
          <tr key={s.id}>
            <td><b>{s.name}</b>
              <div className="note">{typeLabel(s.type)} · {s.noBins ? 'by location' : `${s.bins} bin${s.bins === 1 ? '' : 's'}`}{s.location ? ` in ${s.location}` : ''}
                {s.type === 'Cycle' && ` · ${[s.items ? `${s.items} item${s.items === 1 ? '' : 's'}` : '', s.categories.length ? `${s.categories.length} categor${s.categories.length === 1 ? 'y' : 'ies'}` : ''].filter(Boolean).join(', ')}`}
                {' · '}{s.release ? 'released at once' : 'made as a draft'}{s.dueHours ? `, due after ${s.dueHours % 24 ? `${s.dueHours} hours` : `${s.dueHours / 24} day${s.dueHours === 24 ? '' : 's'}`}` : ''}</div>
              {s.message && <div className={`note mt ${/^(Skipped|Not made|Made as a draft|The middleware)/.test(s.message) ? 'warnline' : ''}`}>{s.message}{s.messageAt && <> ({whenIn(s.messageAt, s.timeZone || undefined)})</>}</div>}
            </td>
            <td><Chip>{s.store}</Chip></td>
            <td>{repeatWords(s)}{s.repeat && <div className="note">{s.timeZone}</div>}</td>
            <td>{s.paused ? <span className="st grey">Paused</span> : s.next ? whenIn(s.retryAt || s.next, s.timeZone) : '—'}{s.retryAt && !s.paused && <div className="note">tried again</div>}</td>
            <td>{s.lastCountId ? <><button className="linkbtn code" onClick={() => go('count', { id: s.lastCountId })}>{s.lastCountId}</button><div><Pill s={s.lastState} /></div></> : <span className="note">None yet</span>}</td>
            <td><div className="acts">
              <button className="btn p" disabled={busy === s.id} onClick={() => use(s)}>Use now</button>
              <button className="btn" disabled={busy === s.id} onClick={() => go('savededit', { id: s.id })}>Edit</button>
              {s.repeat && <button className="btn" disabled={busy === s.id} onClick={() => act(s.id, () => api.pauseSavedCount(company, s.id, !s.paused), s.paused ? `${s.name} goes on: next ${'turn'} as planned.` : `${s.name} paused.`)}>{s.paused ? 'Resume' : 'Pause'}</button>}
              <button className="btn d" disabled={busy === s.id} onClick={() => setAsk({
                title: `Delete ${s.name}?`, text: 'The saved count is deleted. The counts it made stay as they are.', yes: 'Delete',
                run: () => act(s.id, () => api.deleteSavedCount(company, s.id), `${s.name} deleted.`),
              })}>Delete</button>
            </div></td>
          </tr>
        ))}
      </tbody></table></div></div>)
    }}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

/** New saved count (no id) or edit one: the New count steps, with a schedule at the end instead of Release. */
export function SavedCountEdit({ company, route, go, say, run }) {
  const id = route.id || ''
  const stores = useLoad(() => api.stores(company), [company])
  const saved = useLoad(async () => {
    if (!id) return null
    const s = await api.savedCount(company, id)
    // The picked items with their names; ones the store no longer has stay, named so.
    let picked = []
    if (s.items.length) {
      const r = await api.lookupItems(company, s.store, s.items).catch(() => null)
      picked = r ? [...r.found, ...r.notFound.map((itemId) => ({ itemId, name: `not an item of ${s.store} any more` }))] : s.items.map((itemId) => ({ itemId, name: '' }))
    }
    return { ...s, picked }
  }, [company, id])
  return (
    <Loaded q={stores}>{(list) => <Loaded q={saved}>{(s) => {
      const ids = list.map((x) => x.id)
      if (s && !ids.includes(s.store)) ids.push(s.store)
      return ids.length
        ? <Wizard company={company} stores={ids} go={go} say={say} run={run} saved={s || {}} />
        : <><h1>New saved count</h1><div className="warn">You have no stores in {company}, so you can't set up a count here.</div></>
    }}</Loaded>}</Loaded>
  )
}
