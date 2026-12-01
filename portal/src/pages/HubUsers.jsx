import { useEffect, useRef, useState } from 'react'
import { api } from '../api.js'
import { Chip, Filters, Icon, Loaded, Loading, LoadError, Modal, PageHead, Switch } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { moduleLabel, when } from '../labels.js'

const isLocked = (u) => !!u.locked || (u.lockedUntil && new Date(u.lockedUntil).getTime() > Date.now())
const BLANK = { userId: '', name: '', personnelNumber: '', active: true, portalAccess: false, portalAdmin: false, cycleCountSupervisor: false, supervisor: false, externalCounter: false, menuId: '', warehouses: [] }
const FLAGS = [
  ['active', 'Active', null],
  ['cycleCountSupervisor', 'Cycle count supervisor', null],
  ['supervisor', 'Supervisor', null],
  ['externalCounter', 'External counter', null],
  ['portalAccess', 'Portal access', null],
  ['portalAdmin', 'Portal admin', null],
]
/** The warehouses list, whether the server sends [{id, default}] or plain ids. */
const whs = (u) => (u.warehouses || []).map((w) => (typeof w === 'string' ? { id: w, default: false } : w))
const defaultWh = (u) => whs(u).find((w) => w.default)?.id || ''

function access(u) {
  const a = []
  if (u.portalAdmin) a.push('Portal admin'); else if (u.portalAccess) a.push('Portal')
  if (u.cycleCountSupervisor) a.push('Cycle count supervisor')
  if (u.supervisor) a.push('Supervisor')
  if (u.externalCounter) a.push('External counter')
  return a.join(' · ') || 'Worker'
}

export function HubUsersPage({ company, run, store }) {
  const q = useLoad(async () => {
    const [users, menus, stores] = await Promise.all([api.users(company), api.menus(company).catch(() => []), api.stores(company).catch(() => [])])
    return { users, menus, stores }
  }, [company])
  const [filter, setFilter] = useState('active')
  const [search, setSearch] = useState('')
  const [sel, setSel] = useState(null) // userId, or '' for a new user
  const panel = useRef(null)
  const pick = (id) => { setSel(id); setTimeout(() => panel.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }), 30) }

  return (<>
    <PageHead caption={`${company} · people`} title="Users">
      <button className="btn o" onClick={() => pick('')}><Icon name="plus" size={18} /> New user</button>
    </PageHead>
    <Loaded q={q}>{({ users: everyUser, menus, stores }) => {
      const users = everyUser.filter((u) => !store || whs(u).some((w) => w.id === store))
      const n = { active: users.filter((u) => u.active !== false).length, locked: users.filter(isLocked).length, inactive: users.filter((u) => u.active === false).length, portal: users.filter((u) => u.portalAccess || u.portalAdmin).length }
      const s = search.trim().toLowerCase()
      const list = users
        .filter((u) => (filter === 'active' ? u.active !== false : filter === 'locked' ? isLocked(u) : filter === 'inactive' ? u.active === false : filter === 'portal' ? (u.portalAccess || u.portalAdmin) : true))
        .filter((u) => !s || [u.userId, u.name, u.personnelNumber, ...whs(u).map((w) => w.id)].some((v) => String(v || '').toLowerCase().includes(s)))
      const current = sel === null ? null : sel === '' ? BLANK : users.find((u) => u.userId === sel)
      return (
        <div className="split wide-left">
          <div className="card">
            <header>
              <h2>Users</h2>
              <Filters value={filter} onChange={setFilter} items={[['active', 'Active', n.active], ['locked', 'Locked', n.locked], ['inactive', 'Inactive', n.inactive], ['portal', 'Portal', n.portal], ['all', 'All', users.length]]} />
              <input className="search" type="search" placeholder="Search ID, name, store" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Search users" />
            </header>
            <div className="scroll"><table><thead><tr><th>User</th><th>Default store</th><th>Access</th><th>State</th></tr></thead><tbody>
              {list.map((u) => (
                <tr key={u.userId} className={`click ${u.userId === sel ? 'sel' : ''} ${u.active === false ? 'muted' : ''}`} onClick={() => pick(u.userId)}>
                  <td><b>{u.userId}</b> · {u.name}{u.personnelNumber && <div className="note">{u.personnelNumber}</div>}</td>
                  <td>{defaultWh(u) ? <Chip>{defaultWh(u)}</Chip> : '—'}{whs(u).length > 1 && <div className="note">+{whs(u).length - 1} more</div>}</td>
                  <td>{access(u)}</td>
                  <td>{u.active === false ? <span className="st grey">Inactive</span> : isLocked(u) ? <span className="st red">Locked{u.lockedUntil ? ` until ${when(u.lockedUntil)}` : ''}</span> : <span className="st green">Active</span>}
                    <div className="note">{u.lastSignIn ? `Signed in ${when(u.lastSignIn)}` : 'Never signed in'}</div></td>
                </tr>
              ))}
              {!list.length && <tr><td colSpan="4" className="empty">{users.length ? 'No users match.' : 'No users yet.'}</td></tr>}
            </tbody></table></div>
          </div>
          <div ref={panel}>
            {current
              ? <UserPanel key={sel} company={company} run={run} user={current} isNew={sel === ''} menus={menus} stores={stores} onSaved={(id) => { setSel(id); q.reload() }} onClose={() => setSel(null)} reload={q.reload} />
              : <div className="card pad"><p className="note">Pick a user.</p></div>}
          </div>
        </div>
      )
    }}</Loaded>
  </>)
}

function UserPanel({ company, run, user, isNew, menus, stores, onSaved, onClose, reload }) {
  const [u, setU] = useState(() => ({ ...BLANK, ...user, warehouses: whs(user) }))
  const [pin, setPin] = useState({ pin: '', again: '' })
  // D365FO's workers and the company's stores (warehouses, named by their store when one uses them).
  const workers = useLoad(() => api.workers(company).catch(() => []), [company])
  const choices = useLoad(() => api.warehouses(company).catch(() => []), [company])
  const [sameId, setSameId] = useState(isNew)
  const [whFilter, setWhFilter] = useState('')
  const [busy, setBusy] = useState(false)
  const [dialog, setDialog] = useState('')
  const set = (k, v) => setU((x) => ({ ...x, [k]: v }))
  const locked = !isNew && isLocked(user)
  const known = new Set(u.warehouses.map((w) => w.id))
  const workerList = workers.data || []
  const worker = workerList.find((w) => w.personnelNumber.toUpperCase() === (u.personnelNumber || '').trim().toUpperCase())
  // A personnel number picked: the name is the worker's; with "same as personnel number", so is the user ID.
  const pickPersonnel = (value) => setU((x) => {
    const w = workerList.find((k) => k.personnelNumber.toUpperCase() === value.trim().toUpperCase())
    return { ...x, personnelNumber: value, ...(w ? { name: w.name } : {}), ...(isNew && sameId ? { userId: value.trim().toUpperCase().slice(0, 20) } : {}) }
  })
  const toggleSame = (on) => { setSameId(on); if (on) set('userId', (u.personnelNumber || '').trim().toUpperCase().slice(0, 20)) }

  const toggleWarehouse = (id, on) => {
    if (on) { if (!known.has(id)) set('warehouses', [...u.warehouses, { id, default: u.warehouses.length === 0 }]); return }
    const rest = u.warehouses.filter((w) => w.id !== id)
    if (rest.length && !rest.some((w) => w.default)) rest[0] = { ...rest[0], default: true }
    set('warehouses', rest)
  }
  const storeName = (id) => (choices.data || []).find((s) => s.id.toUpperCase() === id.toUpperCase())?.name || ''
  const makeDefault = (id) => set('warehouses', u.warehouses.map((w) => ({ ...w, default: w.id === id })))

  const pinOk = !isNew || (pin.pin && pin.pin === pin.again)
  const ok = u.userId.trim() && u.name.trim() && pinOk
  const save = async () => {
    setBusy(true)
    const { locked: _l, lockedUntil: _lu, lastSignIn: _ls, ...rest } = u
    const body = { ...rest, userId: u.userId.trim(), name: u.name.trim(), personnelNumber: (u.personnelNumber || '').trim() }
    if (isNew) body.pin = pin.pin
    const r = await run(() => api.saveUser(company, body), isNew ? `${body.userId} added. They change the PIN at first sign-in.` : `${body.userId} saved.`)
    setBusy(false)
    if (r) onSaved(body.userId)
  }
  const unlock = async () => { setBusy(true); if (await run(() => api.unlock(company, user.userId), `${user.userId} unlocked.`)) reload(); setBusy(false) }

  return (
    <div className="card">
      <header>
        <h2>{isNew ? 'New user' : `${user.userId} · ${user.name}`}</h2>
        {!isNew && (user.active === false ? <span className="st grey">Inactive</span> : locked ? <span className="st red">Locked</span> : <span className="st green">Active</span>)}
        <button className="btn sm icononly hdrend" onClick={onClose} aria-label="Close"><Icon name="x" size={18} /></button>
      </header>
      <div className="pad">
        <div className="form two">
          <label>Personnel number<input list="workerlist" value={u.personnelNumber || ''} onChange={(e) => pickPersonnel(e.target.value)} maxLength={25}
            placeholder={workers.loading ? 'Loading workers…' : 'Search by number or name'} />
            <datalist id="workerlist">{workerList.map((w) => <option key={w.personnelNumber} value={w.personnelNumber}>{w.name}</option>)}</datalist>
            {u.personnelNumber && !worker && !workers.loading && <span className="note">Not a worker in D365FO.</span>}
          </label>
          <label>Name<input value={u.name} onChange={(e) => set('name', e.target.value)} maxLength={60} disabled={!!worker} title={worker ? 'From the worker in D365FO' : undefined} /></label>
          <label>User ID<input value={u.userId} onChange={(e) => set('userId', e.target.value)} disabled={!isNew || sameId} maxLength={20} />
            {isNew && <span className="check"><input type="checkbox" checked={sameId} onChange={(e) => toggleSame(e.target.checked)} /> Same as personnel number</span>}
          </label>
          <label>Menu<select value={u.menuId || ''} onChange={(e) => set('menuId', e.target.value)}>
            <option value="">The default menu</option>
            {menus.map((m) => <option key={m.menuId} value={m.menuId}>{m.name || m.menuId}{m.isDefault ? ' (default)' : ''}</option>)}
            {u.menuId && !menus.some((m) => m.menuId === u.menuId) && <option value={u.menuId}>{u.menuId}</option>}
          </select></label>
          {isNew && <>
            <label>PIN<input type="password" autoComplete="new-password" value={pin.pin} onChange={(e) => setPin({ ...pin, pin: e.target.value })} /></label>
            <label>PIN again<input type="password" autoComplete="new-password" value={pin.again} onChange={(e) => setPin({ ...pin, again: e.target.value })} /></label>
          </>}
        </div>
        {isNew && pin.again && pin.pin !== pin.again && <div className="err">The two PINs are not the same.</div>}

        <div className="caption mt">Flags</div>
        <div className="flags">{FLAGS.map(([k, l, note]) => <Switch key={k} on={u[k]} label={l} note={note} onChange={(v) => set(k, v)} />)}</div>

        <div className="caption mt">Stores{u.warehouses.length ? ` · ${u.warehouses.length} selected` : ''}</div>
        {u.warehouses.length > 0 && <div className="whs">
          {u.warehouses.map((w) => (
            <div key={w.id} className={`wh ${w.default ? 'def' : ''}`}>
              <Chip>{w.id}</Chip>{storeName(w.id) && <span>{storeName(w.id)}</span>}
              <label className="radio"><input type="radio" name="defwh" checked={!!w.default} onChange={() => makeDefault(w.id)} /> Default</label>
            </div>
          ))}
        </div>}
        <input className="mt" placeholder="Search stores" value={whFilter} onChange={(e) => setWhFilter(e.target.value)} aria-label="Search stores" />
        <div className="picklist">
          {(choices.data || []).filter((s) => !whFilter.trim() || `${s.id} ${s.name}`.toLowerCase().includes(whFilter.trim().toLowerCase())).map((s) => (
            <label key={s.id} className="pick"><input type="checkbox" checked={known.has(s.id)} onChange={(e) => toggleWarehouse(s.id, e.target.checked)} />
              <b>{s.id}</b><span>{s.name}</span></label>
          ))}
          {choices.loading && <p className="note pad">Loading stores…</p>}
          {!choices.loading && !(choices.data || []).length && <p className="note pad">No warehouses from D365FO.</p>}
          {u.warehouses.filter((w) => !(choices.data || []).some((s) => s.id === w.id)).map((w) => (
            <label key={w.id} className="pick"><input type="checkbox" checked onChange={() => toggleWarehouse(w.id, false)} /><b>{w.id}</b><span className="note">not in D365FO</span></label>
          ))}
        </div>

        <div className="acts mt2">
          <button className="btn p" onClick={save} disabled={busy || !ok}>{busy ? 'Saving…' : isNew ? 'Add user' : 'Save'}</button>
          {!isNew && <>
            <button className="btn" onClick={() => setDialog('pin')} disabled={busy}><Icon name="lock" size={18} /> Set PIN</button>
            <button className="btn" onClick={() => setDialog('modules')} disabled={busy}>Module access</button>
            {locked && <button className="btn" onClick={unlock} disabled={busy}>Unlock</button>}
          </>}
        </div>
        {locked && user.lockedUntil && <p className="note">Locked until {when(user.lockedUntil)} after wrong PINs.</p>}
      </div>
      {dialog === 'pin' && <PinDialog company={company} run={run} user={user} onClose={() => setDialog('')} />}
      {dialog === 'modules' && <ModulesDialog company={company} run={run} user={user} onClose={() => setDialog('')} />}
    </div>
  )
}

function PinDialog({ company, run, user, onClose }) {
  const [p, setP] = useState({ pin: '', again: '', mustChange: true })
  const [busy, setBusy] = useState(false)
  const ok = p.pin && p.pin === p.again
  const save = async () => {
    setBusy(true)
    const r = await run(() => api.setPin(company, user.userId, p.pin, p.mustChange), `New PIN set for ${user.userId}.`)
    setBusy(false)
    if (r) onClose()
  }
  return (
    <Modal title={`Set PIN · ${user.userId}`} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn p" onClick={save} disabled={busy || !ok}>{busy ? 'Saving…' : 'Set PIN'}</button>
    </>}>
      <div className="form two">
        <label>New PIN<input type="password" autoComplete="new-password" value={p.pin} onChange={(e) => setP({ ...p, pin: e.target.value })} autoFocus /></label>
        <label>New PIN again<input type="password" autoComplete="new-password" value={p.again} onChange={(e) => setP({ ...p, again: e.target.value })} /></label>
      </div>
      {p.again && p.pin !== p.again && <div className="err">The two PINs are not the same.</div>}
      <div className="mt"><Switch on={p.mustChange} onChange={(v) => setP({ ...p, mustChange: v })} label="Must change the PIN at the next sign-in" /></div>
    </Modal>
  )
}

function ModulesDialog({ company, run, user, onClose }) {
  const q = useLoad(() => api.userModules(company, user.userId), [company, user.userId])
  const [list, setList] = useState(null)
  const [busy, setBusy] = useState(false)
  useEffect(() => { if (q.data) setList(q.data.map((m) => ({ ...m }))) }, [q.data])
  const save = async () => {
    setBusy(true)
    const r = await run(() => api.saveUserModules(company, user.userId, list), `Module access saved for ${user.userId}.`)
    setBusy(false)
    if (r) onClose()
  }
  const all = (v) => setList(list.map((m) => ({ ...m, allowed: v })))
  return (
    <Modal title={`Module access · ${user.userId}`} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn p" onClick={save} disabled={busy || !list}>{busy ? 'Saving…' : 'Save'}</button>
    </>}>
      {q.error && !list ? <LoadError error={q.error} retry={q.reload} /> : !list ? <Loading /> : (<>
        <div className="acts mb"><button className="btn sm" onClick={() => all(true)}>Allow all</button><button className="btn sm" onClick={() => all(false)}>Allow none</button></div>
        <div className="flags">
          {list.map((m, i) => <Switch key={m.module} on={m.allowed} label={moduleLabel(m.module)} onChange={(v) => setList(list.map((x, j) => (j === i ? { ...x, allowed: v } : x)))} />)}
          {!list.length && <p className="note">No modules.</p>}
        </div>
      </>)}
    </Modal>
  )
}
