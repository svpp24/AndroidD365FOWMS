import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Chip, Loaded, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { COUNT_TYPE, ago, when } from '../labels.js'

const pad = (n) => String(n).padStart(2, '0')
const localHour = (utcHour) => { const d = new Date(); d.setUTCHours(utcHour, 0, 0, 0); return `${pad(d.getHours())}:${pad(d.getMinutes())}` }

export function Setup({ company, run }) {
  const q = useLoad(() => api.setup(company), [company])
  return (<><h1>Setup · {company}</h1><p className="sub">Admin only. Settings for this legal entity.</p>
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
      {Object.entries(COUNT_TYPE).map(([k, l]) => <tr key={k}><td>{l}</td><td><input type="checkbox" aria-label={`Auto-post ${l}`} checked={!!s.autoPost?.[k]} onChange={(e) => setS({ ...s, autoPost: { ...(s.autoPost || {}), [k]: e.target.checked } })} /></td></tr>)}
    </tbody></table></div>
    <div className="card pad form">
      <label>Auto-post time (UTC)<select value={hour} onChange={(e) => setS({ ...s, autoPostHourUtc: +e.target.value })}>{Array.from({ length: 24 }, (_, h) => <option key={h} value={h}>{pad(h)}:00 UTC ({localHour(h)} your time)</option>)}</select></label>
    </div>
    <p className="note">Journals on hold are skipped by auto-post until released.</p>
    <button className="btn p" disabled={busy} onClick={save}>Save</button>
  </>)
}

export function StoresPage({ company }) {
  const q = useLoad(async () => {
    const [stores, users] = await Promise.all([api.stores(company), api.users(company).catch(() => [])])
    return { stores, users }
  }, [company])
  return (<><h1>Stores · {company}</h1><p className="sub">Every store seen in this legal entity's users and counts. Stores are set up in D365FO.</p>
    <Loaded q={q}>{({ stores, users }) => (
      <div className="card scroll"><table><thead><tr><th>Store</th><th>Portal users</th></tr></thead><tbody>
        {stores.map((s) => {
          const who = users.filter((u) => u.active !== false && u.portalAccess && !u.portalAdmin && (u.warehouses || []).includes(s.id)).map((u) => u.userId)
          return <tr key={s.id}><td><Chip>{s.id}</Chip></td><td>{who.join(', ') || <span className="note">Admins only</span>}</td></tr>
        })}
        {!stores.length && <tr><td colSpan="2" className="empty">No stores yet.</td></tr>}
      </tbody></table></div>
    )}</Loaded></>)
}

export function UsersPage({ company, run }) {
  const q = useLoad(() => api.users(company), [company])
  const [busy, setBusy] = useState('')
  const locked = (u) => u.lockedUntil && new Date(u.lockedUntil).getTime() > Date.now()
  return (<><h1>Portal users · {company}</h1><p className="sub">Hub users from D365FO. Change them in D365FO.</p>
    <Loaded q={q}>{(users) => (
      <div className="card scroll"><table><thead><tr><th>User ID</th><th>Name</th><th>Access</th><th>Stores</th><th>Last sign-in</th><th>State</th><th /></tr></thead><tbody>
        {users.map((u) => (
          <tr key={u.userId} className={u.active === false ? 'muted' : ''}>
            <td>{u.userId}</td><td>{u.name}</td>
            <td><span className={`st ${u.portalAdmin ? 'teal' : u.portalAccess ? 'grey' : 'grey'}`}>{u.portalAdmin ? 'Admin' : u.portalAccess ? 'Portal' : 'Handheld only'}</span></td>
            <td>{u.portalAdmin ? 'All' : (u.warehouses || []).join(', ') || '—'}</td>
            <td>{u.lastSignIn ? when(u.lastSignIn) : 'never'}</td>
            <td>{u.active === false ? <span className="st grey">Inactive</span> : locked(u) ? <span className="st red">Locked until {when(u.lockedUntil)}: wrong PINs</span> : <span className="st green">Active</span>}</td>
            <td>{locked(u) && <button className="btn" disabled={busy === u.userId} onClick={async () => { setBusy(u.userId); await run(() => api.unlock(company, u.userId), `${u.userId} unlocked.`); setBusy(''); q.reload() }}>Unlock</button>}</td>
          </tr>
        ))}
        {!users.length && <tr><td colSpan="7" className="empty">No users received from D365FO yet.</td></tr>}
      </tbody></table></div>
    )}</Loaded></>)
}

export function StatusPage({ company, go }) {
  const q = useLoad(() => api.status(company), [company], { refreshMs: 60000 })
  return (<><h1>System status · {company}</h1><p className="sub">Is the middleware healthy?</p>
    <Loaded q={q}>{(s) => {
      const fresh = s.usersLastReceived && Date.now() - new Date(s.usersLastReceived).getTime() < 24 * 3600 * 1000
      const waiting = s.journalsWaiting || []
      const failed = s.journalsFailed || []
      return (<>
        <Tiles items={[
          ['Users last received', ago(s.usersLastReceived), fresh ? 'green' : 'amber'],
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
          {!waiting.length && <tr><td colSpan="4" className="empty">None. Waiting journals are sent again automatically.</td></tr>}
        </tbody></table></div></div>
      </>)
    }}</Loaded></>)
}
