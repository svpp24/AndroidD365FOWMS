import { api } from '../data/api.js'
import { Loaded } from '../components/index.js'
import { useLoad } from '../hooks.js'
import { unitName, when } from '../labels.js'

const OPEN = ['Draft', 'Counting', 'WaitingForRecounts', 'ToReview', 'Accepted']
const MAX_COUNTS = 30

// Who counted what in the open counts: the bins of each open count (one call per count).
export default function Counters({ company, store }) {
  const q = useLoad(async () => {
    const all = (await api.counts(company)).filter((c) => OPEN.includes(c.state))
    const open = all.slice(0, MAX_COUNTS)
    const details = await Promise.all(open.map((c) => api.count(company, c.countId).catch(() => null)))
    const rows = []
    details.filter(Boolean).forEach(({ count: c, bins }) => bins.forEach((b) => {
      if (b.state === 'Deleted') return
      const v = b.versions?.length ? b.versions[b.versions.length - 1] : null
      if (b.state === 'Counting' && b.claimedBy) rows.push({ key: `${c.countId}|${b.binId}|now`, who: b.claimedBy, count: c.countId, store: c.store, bin: unitName(c, b), n: (b.versions?.length || 0) + 1, device: '', at: null, now: true })
      else if (v) rows.push({ key: `${c.countId}|${b.binId}`, who: v.countedBy, count: c.countId, store: c.store, bin: unitName(c, b), n: v.number, device: v.deviceId, at: v.submitted, now: false })
    }))
    rows.sort((a, b) => (a.now === b.now ? String(b.at || '').localeCompare(String(a.at || '')) : a.now ? -1 : 1))
    return { rows, more: all.length - open.length }
  }, [company], { refreshMs: 20000 })

  return (<><h1>Counters</h1>
    <Loaded q={q}>{({ rows: allRows, more }) => { const rows = allRows.filter((r) => !store || r.store === store); return (<>
      <div className="card scroll"><table><thead><tr><th>Counter</th><th>Count</th><th>Bin or location</th><th>Handheld</th><th>When</th><th>State</th></tr></thead><tbody>
        {rows.map((r) => <tr key={r.key}><td>{r.who}</td><td>{r.count}</td><td>{r.bin}{r.n > 1 ? ` (v${r.n})` : ''}</td><td>{r.device || '—'}</td><td>{r.now ? 'now' : when(r.at)}</td><td>{r.now ? <span className="st teal">Counting</span> : <span className="st green">Submitted</span>}</td></tr>)}
        {!rows.length && <tr><td colSpan="6" className="empty">Nobody yet.</td></tr>}
      </tbody></table></div>
      {more > 0 && <p className="note">Showing the newest {MAX_COUNTS} open counts; {more} more are not shown.</p>}
    </>) }}</Loaded></>)
}
