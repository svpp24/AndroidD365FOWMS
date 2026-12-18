import { useEffect, useRef, useState } from 'react'
import { api } from '../api.js'
import { Chip, Filters, Icon, Loaded, Loading, LoadError, Modal, PageHead, Pager, Switch, Info } from '../components.jsx'
import { useLoad, useSettled } from '../hooks.js'
import { PASSWORD_RULE, passwordProblem } from './SignIn.jsx'
import { moduleLabel, when } from '../labels.js'

const isLocked = (u) => !!u.locked || (u.lockedUntil && new Date(u.lockedUntil).getTime() > Date.now())
const BLANK = { userId: '', name: '', personnelNumber: '', microsoftAccount: '', active: true, allowDeviceLogin: false, countSupervisor: false, portalAdmin: false, canPostJournals: false, supervisor: false, menuId: '', warehouses: [] }
// Flags (user, 2 Dec 2026): the portal is for count supervisors and portal admins; handhelds for users
// with Allow device login.
const FLAGS = [
  ['active', 'Active', null],
  ['allowDeviceLogin', 'Allow device login', 'May sign in on handhelds.'],
  ['supervisor', 'Supervisor', 'Supervisor rights on the handheld.'],
  ['countSupervisor', 'Count supervisor', 'Signs in to the portal and runs counts in their stores.'],
  ['portalAdmin', 'Portal admin', 'Signs in to the portal with every store and the admin pages.'],
  // May post count journals from the portal, when D365FO's Inventory hub parameters allow it (2 Dec 2026).
  ['canPostJournals', 'Can post journals', null],
]
/** The warehouses list, whether the server sends [{id, default}] or plain ids. */
const whs = (u) => (u.warehouses || []).map((w) => (typeof w === 'string' ? { id: w, default: false } : w))
const defaultWh = (u) => whs(u).find((w) => w.default)?.id || ''

function access(u) {
  const a = []
  if (u.portalAdmin) a.push('Portal admin'); else if (u.countSupervisor) a.push('Count supervisor')
  if (u.supervisor) a.push('Supervisor')
  if (u.canPostJournals) a.push('Can post journals')
  if (!u.allowDeviceLogin) a.push('No device login')
  return a.join(' · ') || 'Worker'
}

export function HubUsersPage({ company, run, store }) {
  const [filter, setFilter] = useState('active')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  const q = useSettled(search.trim())
  useEffect(() => setPage(1), [filter, q, store])
  // One page from the server, the counts worked out there (6 Dec 2026: 5,000 users were all sent and drawn).
  const list = useLoad(() => api.usersPage(company, { page, size, filter, q, store }), [company, page, size, filter, q, store], { keep: true })
  const extra = useLoad(async () => {
    const [menus, stores] = await Promise.all([api.menus(company).catch(() => []), api.stores(company).catch(() => [])])
    return { menus, stores }
  }, [company])
  const [sel, setSel] = useState(null) // the user picked, or BLANK for a new one
  const panel = useRef(null)
  const pick = (u) => { setSel(u); setTimeout(() => panel.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }), 30) }
  const reload = () => list.reload()
  const [adminMfa, setAdminMfa] = useState(false)

  return (<>
    <PageHead caption={`${company} · people`} title="Users">
      <button className="btn" onClick={() => setAdminMfa(true)}><Icon name="lock" size={18} /> Global admin</button>
      <button className="btn o" onClick={() => pick(BLANK)}><Icon name="plus" size={18} /> New user</button>
    </PageHead>
    {adminMfa && <GlobalAdminMfa company={company} run={run} onClose={() => setAdminMfa(false)} />}
    <Loaded q={list}>{(pg) => {
      const n = (k) => pg.counts?.[k] ?? 0
      const isNew = sel === BLANK
      const current = sel === null ? null : isNew ? BLANK : pg.rows.find((u) => u.userId === sel.userId) || sel
      // Personnel numbers already used: the panel says who has one (it needs only the number and the user).
      const allUsers = (pg.personnel || []).map(([personnelNumber, userId]) => ({ personnelNumber, userId }))
      return (
        <div className="split wide-left">
          <div className="card">
            <header>
              <h2>Users</h2>
              <Filters value={filter} onChange={setFilter} items={[['active', 'Active', n('active')], ['locked', 'Locked', n('locked')], ['inactive', 'Inactive', n('inactive')], ['portal', 'Portal', n('portal')], ['all', 'All', n('all')]]} />
              <input className="search" type="search" placeholder="Search ID, name, store" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Search users" />
            </header>
            <div className="scroll"><table><thead><tr><th>User</th><th>Default store</th><th>Access</th><th>State</th></tr></thead><tbody>
              {pg.rows.map((u) => (
                <tr key={u.userId} className={`click ${u.userId === current?.userId && !isNew ? 'sel' : ''} ${u.active === false ? 'muted' : ''}`} onClick={() => pick(u)}>
                  <td><b>{u.userId}</b> · {u.name}{u.personnelNumber && <div className="note">{u.personnelNumber}</div>}</td>
                  <td>{defaultWh(u) ? <Chip>{defaultWh(u)}</Chip> : '—'}{whs(u).length > 1 && <div className="note">+{whs(u).length - 1} more</div>}</td>
                  <td>{access(u)}</td>
                  <td>{u.active === false ? <span className="st grey">Inactive</span> : isLocked(u) ? <span className="st red">Locked{u.lockedUntil ? ` until ${when(u.lockedUntil)}` : ''}</span> : <span className="st green">Active</span>}
                    <div className="note">{u.lastSignIn ? `Signed in ${when(u.lastSignIn)}` : 'Never signed in'}</div></td>
                </tr>
              ))}
              {!pg.rows.length && <tr><td colSpan="4" className="empty">{n('all') ? 'No users match.' : 'No users yet.'}</td></tr>}
            </tbody></table></div>
            {pg.total > 50 && <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} label="users" onPage={setPage} onSize={(v) => { setSize(v); setPage(1) }} />}
          </div>
          <div ref={panel}>
            {current
              ? <UserPanel key={isNew ? '' : current.userId} company={company} run={run} user={current} isNew={isNew} menus={extra.data?.menus || []} stores={extra.data?.stores || []} allUsers={allUsers}
                onSaved={(id, saved) => { setSel({ ...saved, userId: id }); reload() }} onClose={() => setSel(null)} reload={reload} />
              : <div className="card pad"><p className="note">Pick a user.</p></div>}
          </div>
        </div>
      )
    }}</Loaded>
  </>)
}

/**
 * The global admin (user ID admin) has no user record, so it is not in the list (user, 13 Dec 2026: "admin does
 * not have a user record how can we reset mfa"). Any portal admin can reset its authenticator here, as for a user.
 */
function GlobalAdminMfa({ company, run, onClose }) {
  const [busy, setBusy] = useState(false)
  const reset = async () => {
    setBusy(true)
    const ok = await run(() => api.resetMfa(company, 'admin'), 'The global admin (admin) sets up the authenticator app again at its next portal sign-in.')
    setBusy(false)
    if (ok) onClose()
  }
  return (
    <Modal title="Global admin · admin" info="The global admin signs in with user ID admin and has no user record, so it is not in the users list." onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn p" onClick={reset} disabled={busy}>{busy ? 'Resetting…' : 'Reset authenticator'}</button>
    </>}>
      <p className="mtext">If its phone is lost, reset its authenticator here. At the next sign-in as admin, the portal shows a new QR code to scan. The old authenticator and its recovery codes stop working.</p>
    </Modal>
  )
}

function UserPanel({ company, run, user, isNew, menus, stores, allUsers = [], onSaved, onClose, reload }) {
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
  // A worker has one user ID (user, 1 Dec 2026): the workers other users already have.
  const takenBy = Object.fromEntries(allUsers.filter((x) => x.personnelNumber && (isNew || x.userId !== user?.userId))
    .map((x) => [x.personnelNumber.toUpperCase(), x.userId]))
  const takenNow = takenBy[(u.personnelNumber || '').trim().toUpperCase()]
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

  const pinOk = !isNew || (!passwordProblem(pin.pin) && pin.pin === pin.again)
  // The account this user counts with in Power Apps (17 Dec 2026). The middleware refuses one another user has.
  const account = (u.microsoftAccount || '').trim().toLowerCase()
  const accountOk = !account || account.includes('@')
  const ok = u.userId.trim() && u.name.trim() && pinOk && !takenNow && accountOk
  const save = async () => {
    setBusy(true)
    const { locked: _l, lockedUntil: _lu, lastSignIn: _ls, ...rest } = u
    const body = { ...rest, userId: u.userId.trim(), name: u.name.trim(), personnelNumber: (u.personnelNumber || '').trim(), microsoftAccount: account }
    if (isNew) body.pin = pin.pin
    const r = await run(() => api.saveUser(company, body), isNew ? `${body.userId} added. They change the password at first sign-in.` : `${body.userId} saved.`)
    setBusy(false)
    if (r) onSaved(body.userId, body)
  }
  const unlock = async () => { setBusy(true); if (await run(() => api.unlock(company, user.userId), `${user.userId} unlocked.`)) reload(); setBusy(false) }
  // A lost or new phone (MFA, 13 Dec 2026): the user scans a new QR code at their next portal sign-in.
  const resetMfa = async () => { setBusy(true); await run(() => api.resetMfa(company, user.userId), `${user.userId} sets up the authenticator app again at their next portal sign-in.`); setBusy(false) }

  return (
    <div className="card">
      <header>
        <h2>{isNew ? 'New user' : `${user.userId} · ${user.name}`}</h2>
        {!isNew && (user.active === false ? <span className="st grey">Inactive</span> : locked ? <span className="st red">Locked</span> : <span className="st green">Active</span>)}
        <button className="btn sm icononly hdrend" onClick={onClose} aria-label="Close"><Icon name="x" size={18} /></button>
      </header>
      <div className="pad">
        {/* User ID, same-as box, personnel number, name, password, password again, menu (user, 1 Dec 2026; password 6 Dec). */}
        <div className="form two">
          <label>User ID<input value={u.userId} onChange={(e) => set('userId', e.target.value)} disabled={!isNew || sameId} maxLength={20} /></label>
          {isNew ? <label className="cb"><input type="checkbox" checked={sameId} onChange={(e) => toggleSame(e.target.checked)} /><span>Same as personnel number</span></label> : <span />}
          <div className="field">
            <span className="flabel">Personnel number</span>
            <WorkerPicker workers={workerList} loading={workers.loading} value={u.personnelNumber || ''} onChange={pickPersonnel} takenBy={takenBy} />
            {u.personnelNumber && !worker && !workers.loading && <span className="note">Not a worker in D365FO.</span>}
            {takenNow && <span className="err">Worker {u.personnelNumber.trim()} is already user {takenNow}. A worker can have only one user ID.</span>}
          </div>
          <label>Name<input value={u.name} onChange={(e) => set('name', e.target.value)} maxLength={60} disabled={!!worker} title={worker ? 'From the worker in D365FO' : undefined} /></label>
          {isNew && <>
            <label><span>Password<Info label="Password">{PASSWORD_RULE}</Info></span><input type="password" autoComplete="new-password" value={pin.pin} onChange={(e) => setPin({ ...pin, pin: e.target.value })} /></label>
            <label>Password again<input type="password" autoComplete="new-password" value={pin.again} onChange={(e) => setPin({ ...pin, again: e.target.value })} /></label>
          </>}
          <label>Menu<select value={u.menuId || ''} onChange={(e) => set('menuId', e.target.value)}>
            <option value="">The default menu</option>
            {menus.map((m) => <option key={m.menuId} value={m.menuId}>{m.name || m.menuId}{m.isDefault ? ' (default)' : ''}</option>)}
            {u.menuId && !menus.some((m) => m.menuId === u.menuId) && <option value={u.menuId}>{u.menuId}</option>}
          </select></label>
          <label><span>Microsoft account<Info label="Microsoft account">For counting in Power Apps. Blank: not linked.</Info></span><input type="email" autoComplete="off" spellCheck={false} placeholder="name@company.com" value={u.microsoftAccount || ''} onChange={(e) => set('microsoftAccount', e.target.value)} maxLength={200} />
            {!accountOk && <span className="err">Enter the account as name@company.com.</span>}</label>
        </div>
        {isNew && pin.pin && passwordProblem(pin.pin) && <p className="note"><span className="warn">{passwordProblem(pin.pin)}</span></p>}
        {isNew && pin.again && pin.pin !== pin.again && <div className="err">The two passwords are not the same.</div>}

        <div className="caption mt">Flags</div>
        <div className="flags">{FLAGS.map(([k, l, note]) => <Switch key={k} on={u[k]} label={l} info={note} onChange={(v) => set(k, v)} />)}</div>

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
            <button className="btn" onClick={() => setDialog('pin')} disabled={busy}><Icon name="lock" size={18} /> Set password</button>
            <button className="btn" onClick={() => setDialog('modules')} disabled={busy}>Module access</button>
            {locked && <button className="btn" onClick={unlock} disabled={busy}>Unlock</button>}
            {(user.portalAdmin || user.countSupervisor) && <button className="btn" onClick={resetMfa} disabled={busy}>Reset authenticator</button>}
          </>}
        </div>
        {locked && user.lockedUntil && <p className="note">Locked until {when(user.lockedUntil)} after wrong passwords.</p>}
      </div>
      {dialog === 'pin' && <PinDialog company={company} run={run} user={user} onClose={() => setDialog('')} />}
      {dialog === 'modules' && <ModulesDialog company={company} run={run} user={user} onClose={() => setDialog('')} />}
    </div>
  )
}

function PinDialog({ company, run, user, onClose }) {
  const [p, setP] = useState({ pin: '', again: '', mustChange: true })
  const [busy, setBusy] = useState(false)
  const ok = !passwordProblem(p.pin) && p.pin === p.again
  const save = async () => {
    setBusy(true)
    const r = await run(() => api.setPin(company, user.userId, p.pin, p.mustChange), `New password set for ${user.userId}.`)
    setBusy(false)
    if (r) onClose()
  }
  return (
    <Modal title={`Set password · ${user.userId}`} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn p" onClick={save} disabled={busy || !ok}>{busy ? 'Saving…' : 'Set password'}</button>
    </>}>
      <div className="form two">
        <label><span>New password<Info label="New password">{PASSWORD_RULE}</Info></span><input type="password" autoComplete="new-password" value={p.pin} onChange={(e) => setP({ ...p, pin: e.target.value })} autoFocus /></label>
        <label>New password again<input type="password" autoComplete="new-password" value={p.again} onChange={(e) => setP({ ...p, again: e.target.value })} /></label>
      </div>
      {p.pin && passwordProblem(p.pin) && <p className="note"><span className="warn">{passwordProblem(p.pin)}</span></p>}
      {p.again && p.pin !== p.again && <div className="err">The two passwords are not the same.</div>}
      <div className="mt"><Switch on={p.mustChange} onChange={(v) => setP({ ...p, mustChange: v })} label="Must change the password at the next sign-in" /></div>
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

/**
 * D365FO's workers to pick from: matches the personnel number or the name anywhere, up to 8 at a
 * time, with the arrow keys and Enter. Replaces the browser's own suggestion list, which matched the
 * start of the number only and not at all in some browsers (1 Dec 2026).
 */
function WorkerPicker({ workers, loading, value, onChange, takenBy = {} }) {
  const [open, setOpen] = useState(false)
  const [at, setAt] = useState(0)
  const q = value.trim().toLowerCase()
  const exact = workers.some((w) => w.personnelNumber.toLowerCase() === q)
  const hits = q && !exact ? workers.filter((w) => w.personnelNumber.toLowerCase().includes(q) || (w.name || '').toLowerCase().includes(q)).slice(0, 8) : []
  const shown = open && hits.length > 0
  const taken = (w) => takenBy[w.personnelNumber.toUpperCase()]
  const pick = (w) => { if (taken(w)) return; onChange(w.personnelNumber); setOpen(false) }
  const key = (e) => {
    if (!shown) return
    if (e.key === 'ArrowDown') { e.preventDefault(); setAt((i) => Math.min(i + 1, hits.length - 1)) }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setAt((i) => Math.max(i - 1, 0)) }
    else if (e.key === 'Enter') { e.preventDefault(); pick(hits[Math.min(at, hits.length - 1)]) }
    else if (e.key === 'Escape') setOpen(false)
  }
  return (
    <div className="combo">
      <input value={value} maxLength={25} role="combobox" aria-expanded={shown} aria-autocomplete="list" aria-label="Personnel number"
        placeholder={loading ? 'Loading workers…' : 'Search by number or name'}
        onChange={(e) => { onChange(e.target.value); setOpen(true); setAt(0) }} onFocus={() => setOpen(true)}
        onBlur={() => setTimeout(() => setOpen(false), 150)} onKeyDown={key} />
      {shown && (
        <ul className="combo-list" role="listbox">
          {hits.map((w, i) => (
            <li key={w.personnelNumber} role="option" aria-selected={i === at} aria-disabled={!!taken(w)} className={(i === at ? 'on ' : '') + (taken(w) ? 'taken' : '')}
              onMouseDown={(e) => { e.preventDefault(); pick(w) }} onMouseEnter={() => setAt(i)}>
              <b>{w.personnelNumber}</b><span>{w.name}</span>{taken(w) && <em>already user {taken(w)}</em>}
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
