import { useEffect, useState } from 'react'
import QRCode from 'qrcode'
import { api } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, Loading, Modal, PageHead, Pill, Tiles, usePages } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { CODE_STATE, compareVersions, when } from '../labels.js'

// ---------------- helpers ----------------

/** The newest app version any device runs: devices below it are "on an older app version". */
function newestVersion(devices) {
  return devices.reduce((m, d) => (d.appVersion && compareVersions(d.appVersion, m) > 0 ? d.appVersion : m), '')
}
function deviceState(d, newest) {
  if (!d.active) return ['deactivated', 'Deactivated', 'grey']
  if (!d.lastSignIn) return ['waiting', 'Waiting for first sign-in', 'teal']
  if (newest && d.appVersion && compareVersions(d.appVersion, newest) < 0) return ['old', 'Active · old app', 'amber']
  return ['active', 'Active', 'green']
}
const devName = (d) => d.name || d.deviceId
const model = (d) => [d.brand, d.model].filter(Boolean).join(' ') + (d.platform ? ` · ${d.platform}` : '')

async function copyText(text) {
  try { await navigator.clipboard.writeText(text); return true } catch { /* not allowed: fall back */ }
  try {
    const t = document.createElement('textarea')
    t.value = text; t.setAttribute('readonly', ''); t.style.position = 'fixed'; t.style.opacity = '0'
    document.body.appendChild(t); t.select()
    const ok = document.execCommand('copy')
    document.body.removeChild(t)
    return ok
  } catch { return false }
}

/** Licence meter: "86 / 100" licensed devices in use. */
function LicenceMeter({ lic, devices }) {
  const used = lic?.activeDevices ?? devices.filter((d) => d.active).length
  const max = lic?.maxDevices
  const pct = max ? Math.min(100, (used / max) * 100) : 0
  return (
    <div className={`tile meter ${max && used >= max ? 'red' : 'teal'}`}>
      <span className="tic"><Icon name="key" /></span>
      <span className="tbody"><span>Licensed devices in use</span><b className="code">{used}{max ? <small> / {max}</small> : null}</b>
        {max ? <span className="bar"><i style={{ width: `${pct}%` }} /></span> : <span className="note">{lic ? 'No device limit' : 'Licence not read'}</span>}
      </span>
    </div>
  )
}

// ---------------- Devices ----------------

// Item sync (2 Dec 2026): each device's last sync from the middleware's log.
const SYNC_STATE = {
  synced: ['Synced', 'green'], syncing: ['Syncing', 'teal'], behind: ['Behind', 'amber'], unfinished: ['Not finished', 'amber'],
  failed: ['Failed', 'red'], never: ['Never synced', 'grey'],
}
const syncKind = { snapshot: 'Snapshot', changes: 'Changes', paging: 'Paging (no snapshot)' }
const took = (a, b) => {
  if (!a || !b) return '—'
  const s = Math.max(0, Math.round((new Date(b) - new Date(a)) / 1000))
  return s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min ${s % 60} s` : `${Math.floor(s / 3600)} h ${Math.floor((s % 3600) / 60)} min`
}
function SyncCell({ s }) {
  if (!s) return <span className="st grey">Never synced</span>
  const st = SYNC_STATE[s.state] || SYNC_STATE.never
  const h = s.history?.[0]
  return (<><span className={`st ${st[1]}`}>{st[0]}</span>{h && <div className="note">{when(h.finished || h.last)}</div>}</>)
}

export function DevicesPage({ company, go, run, store }) {
  // The list shows as soon as it is read; the licence (from D365FO, up to 8 s when it is slow) and item syncs fill in after.
  const q = useLoad(async () => ({ devices: await api.devices(company) }), [company], { refreshMs: 60000 })
  const licQ = useLoad(() => api.licence(company).catch(() => null), [company], { refreshMs: 60000 })
  const syncQ = useLoad(() => api.deviceSyncs(company).catch(() => []), [company], { refreshMs: 60000 })
  const lic = licQ.data ?? null
  const [filter, setFilter] = useState('active')
  const [search, setSearch] = useState('')
  const [newCode, setNewCode] = useState(false)
  const paged = usePages('devices', `${filter}|${search}|${store}`)

  return (<>
    <PageHead caption={`${company} · admin`} title="Devices">
      <button className="btn o" onClick={() => setNewCode(true)}><Icon name="plus" size={18} /> New setup code</button>
    </PageHead>
    <Loaded q={q}>{({ devices: everyDevice }) => {
      const syncById = new Map((syncQ.data || []).map((x) => [x.deviceId, x]))
      const syncOf = (id) => syncById.get(id)
      const devices = everyDevice.filter((d) => !store || d.lastWarehouse === store)
      const newest = newestVersion(devices)
      const rows = devices.map((d) => ({ d, s: deviceState(d, newest) }))
      const n = (k) => rows.filter((r) => (k === 'active' ? r.d.active : r.s[0] === k)).length
      const week = devices.filter((d) => d.active && d.lastSignIn && Date.now() - new Date(d.lastSignIn).getTime() < 7 * 86400000).length
      const s = search.trim().toLowerCase()
      const shown = rows
        .filter((r) => (filter === 'all' ? true : filter === 'active' ? r.d.active : r.s[0] === filter))
        .filter((r) => !s || [r.d.deviceId, r.d.name, r.d.lastUser, r.d.lastWarehouse, r.d.model, r.d.brand].some((v) => String(v || '').toLowerCase().includes(s)))
      const { rows: pageRows, pager } = paged(shown)
      return (<>
        <Tiles items={[
          ['Signed in this week', week, 'green', null, 'check'],
          ['On an older app version', n('old'), n('old') ? 'amber' : 'teal', () => setFilter('old'), 'alert'],
          ['Waiting for first sign-in', n('waiting'), 'navy', () => setFilter('waiting'), 'phone'],
          ['Deactivated', n('deactivated'), 'violet', () => setFilter('deactivated'), 'power'],
        ]}><LicenceMeter lic={lic} devices={devices} /></Tiles>
        {lic && lic.valid === false && <div className="err mb">{lic.message || 'The licence is not valid.'}</div>}
        <div className="card">
          <header>
            <h2>Handhelds</h2>
            <Filters value={filter} onChange={setFilter} items={[['active', 'Active', n('active')], ['waiting', 'Waiting', n('waiting')], ['old', 'Old app', n('old')], ['deactivated', 'Deactivated', n('deactivated')], ['all', 'All', devices.length]]} />
            <input className="search" type="search" placeholder="Search name, user, store" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Search devices" />
          </header>
          <div className="scroll"><table><thead><tr><th>Device</th><th>App</th><th>Last user</th><th>Store</th><th>Last sign-in</th><th>Item sync</th><th>State</th></tr></thead><tbody>
            {pageRows.map(({ d, s: st }) => (
              <tr key={d.deviceId} className="click" onClick={() => go('device', { id: d.deviceId })}>
                <td><div className="dev"><span className="dic"><Icon name="phone" /></span><div><b>{devName(d)}</b><div className="note">{model(d) || d.deviceId}</div></div></div></td>
                <td>{d.appVersion || '—'}</td><td>{d.lastUser || '—'}</td><td>{d.lastWarehouse ? <Chip>{d.lastWarehouse}</Chip> : '—'}</td>
                <td>{d.lastSignIn ? when(d.lastSignIn) : '—'}</td>
                <td><SyncCell s={syncOf(d.deviceId)} /></td>
                <td><span className={`st ${st[2]}`}>{st[1]}</span>{d.waitingWork > 0 && <div className="note">{d.waitingWork} unsent</div>}</td>
              </tr>
            ))}
            {!shown.length && <tr><td colSpan="7" className="empty">{devices.length ? 'No devices match.' : 'No devices yet.'}</td></tr>}
          </tbody></table></div>
          {pager}
        </div>
        {newest && <p className="note">Newest app version: {newest}</p>}
        {newCode && <NewCodeFlow company={company} run={run} lic={lic} devices={devices} onClose={() => setNewCode(false)} onMade={() => {}} />}
      </>)
    }}</Loaded>
  </>)
}

export function DevicePage({ company, route, go, run }) {
  const id = route.id
  const q = useLoad(() => api.device(company, id), [company, id])
  const sq = useLoad(() => api.deviceSyncs(company).then((l) => l.find((x) => x.deviceId === id) || null).catch(() => null), [company, id], { refreshMs: 10000 })
  const [name, setName] = useState('')
  const [ask, setAsk] = useState(null)
  useEffect(() => { if (q.data?.device) setName(q.data.device.name || '') }, [q.data])

  return (<>
    <div className="crumb"><a onClick={() => go('devices')}>Devices</a> › {id}</div>
    <Loaded q={q}>{({ device: d, signIns }) => {
      const st = d.active ? (d.lastSignIn ? ['Active', 'green'] : ['Waiting for first sign-in', 'teal']) : ['Deactivated', 'grey']
      const save = async () => { if (await run(() => api.renameDevice(company, d.deviceId, name.trim()), 'Name saved.')) q.reload() }
      const toggle = () => setAsk(d.active ? {
        title: `Deactivate ${devName(d)}?`,
        text: 'The handheld signs out and its licence slot is freed.',
        warn: d.lastSignIn ? `Last used by ${d.lastUser || 'someone'} ${when(d.lastSignIn)}${d.lastWarehouse ? ` in ${d.lastWarehouse}` : ''}.${d.waitingWork ? ` It has ${d.waitingWork} unsent work item(s).` : ''}` : null,
        yes: 'Deactivate',
        run: async () => { if (await run(() => api.setDeviceActive(company, d.deviceId, false), `${devName(d)} deactivated.`)) q.reload() },
      } : {
        title: `Activate ${devName(d)}?`, yes: 'Activate', danger: false,
        run: async () => { if (await run(() => api.setDeviceActive(company, d.deviceId, true), `${devName(d)} activated.`)) q.reload() },
      })
      return (<>
        <PageHead caption="Devices" title={devName(d)}><span className={`st ${st[1]}`}>{st[0]}</span></PageHead>
        <div className="split">
          <div className="card">
            <header><h2>Recent sign-ins</h2></header>
            <div className="scroll"><table><thead><tr><th>When</th><th>User</th><th>Store</th><th>App</th></tr></thead><tbody>
              {(signIns || []).map((s, i) => <tr key={i}><td>{when(s.at)}</td><td>{s.user || '—'}</td><td>{s.warehouse ? <Chip>{s.warehouse}</Chip> : '—'}</td><td>{s.appVersion || '—'}</td></tr>)}
              {!signIns?.length && <tr><td colSpan="4" className="empty">No sign-ins yet.</td></tr>}
            </tbody></table></div>
            <header><h2>Item sync history</h2><SyncCell s={sq.data} /></header>
            <div className="scroll"><table><thead><tr><th>Started</th><th>Type</th><th>Store</th><th className="num">Files</th><th className="num">Pages</th><th className="num">Rows</th><th>Took</th><th>Result</th></tr></thead><tbody>
              {(sq.data?.history || []).map((h, i) => {
                const st = h.error && !h.finished ? ['Failed: ' + h.error, 'red'] : h.finished ? ['Done', 'green'] : i === 0 && sq.data.state === 'syncing' ? ['Syncing', 'teal'] : ['Not finished', 'amber']
                return (<tr key={h.started + i}>
                  <td>{when(h.started)}</td><td>{syncKind[h.kind] || h.kind}</td><td>{h.warehouse ? <Chip>{h.warehouse}</Chip> : '—'}</td>
                  <td className="num">{h.kind === 'snapshot' ? `${h.filesDone} / ${h.files}` : '—'}</td><td className="num">{h.pages || '—'}</td>
                  <td className="num">{Number(h.rows || 0).toLocaleString()}</td><td>{took(h.started, h.finished || h.last)}</td>
                  <td><span className={`st ${st[1]}`}>{st[0]}</span></td>
                </tr>)
              })}
              {!sq.data?.history?.length && <tr><td colSpan="8" className="empty">No item syncs yet.</td></tr>}
            </tbody></table></div>
          </div>
          <div className="card pad panel">
            <div className="dev"><span className="dic"><Icon name="phone" /></span><div><b className="big">{devName(d)}</b><div className="note">{model(d) || '—'}</div></div></div>
            <label className="field">Name<input value={name} onChange={(e) => setName(e.target.value)} maxLength={60} /></label>
            <dl className="facts">
              <dt>Device ID</dt><dd className="wrapall">{d.deviceId}</dd>
              <dt>App</dt><dd>{d.appVersion || '—'}</dd>
              <dt>Device key</dt><dd>{d.keyRegistered ? 'Registered' : 'Not registered'}</dd>
              <dt>First seen</dt><dd>{d.firstSeen ? when(d.firstSeen) : '—'}</dd>
              <dt>Last sign-in</dt><dd>{d.lastSignIn ? `${when(d.lastSignIn)}${d.lastUser ? ` · ${d.lastUser}` : ''}` : '—'}</dd>
              <dt>Set up with</dt><dd>{d.setUpWith || '—'}</dd>
              <dt>Unsent work</dt><dd>{d.waitingWork ? d.waitingWork : 'None'}</dd>
            </dl>
            <div className="acts">
              <button className="btn p" onClick={save} disabled={name.trim() === (d.name || '')}>Save name</button>
              {d.active
                ? <button className="btn d" onClick={toggle}><Icon name="power" size={18} /> Deactivate</button>
                : <button className="btn" onClick={toggle}><Icon name="power" size={18} /> Activate</button>}
            </div>
          </div>
        </div>
      </>)
    }}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

// ---------------- Setup codes ----------------

export function SetupCodesPage({ company, run }) {
  // The codes show as soon as they are read; the licence and devices (only for a new code) fill in after.
  const q = useLoad(async () => ({ codes: await api.setupCodes(company) }), [company])
  const licQ = useLoad(() => api.licence(company).catch(() => null), [company])
  const devQ = useLoad(() => api.devices(company).catch(() => []), [company])
  const lic = licQ.data ?? null
  const devices = devQ.data || []
  const [filter, setFilter] = useState('Open')
  const paged = usePages('codes', filter)
  const [newCode, setNewCode] = useState(false)
  const [shown, setShown] = useState(null)
  const [ask, setAsk] = useState(null)

  return (<>
    <PageHead caption={`${company} · admin`} title="Device setup codes">
      <button className="btn o" onClick={() => setNewCode(true)}><Icon name="plus" size={18} /> New setup code</button>
    </PageHead>
    <Loaded q={q}>{({ codes }) => {
      const n = (k) => codes.filter((c) => c.state === k).length
      const list = codes.filter((c) => filter === 'all' || c.state === filter)
      const { rows: pageRows, pager } = paged(list)
      const regenerate = (c) => setAsk({
        title: `Show a new QR for "${c.label}"?`,
        text: 'The old QR stops working.',
        yes: 'Make a new QR', danger: false,
        run: async () => {
          const r = await run(() => api.regenerateSetupCode(company, c.id))
          if (r?.qrText) { setShown({ ...c, qrText: r.qrText }); q.reload() }
        },
      })
      const close = (c) => setAsk({
        title: `Close "${c.label}"?`,
        text: 'No more devices can be set up with it.',
        yes: 'Close code', no: 'Keep it open',
        run: async () => { if (await run(() => api.closeSetupCode(company, c.id), 'Code closed.')) q.reload() },
      })
      return (<>
        <div className="card">
          <header><h2>Codes</h2>
            <Filters value={filter} onChange={setFilter} items={[['Open', 'Open', n('Open')], ['UsedUp', 'Used up', n('UsedUp')], ['Expired', 'Expired', n('Expired')], ['Closed', 'Closed', n('Closed')], ['all', 'All', codes.length]]} />
          </header>
          <div className="scroll"><table><thead><tr><th>For</th><th>Company</th><th>Devices set up</th><th>Expires</th><th>Last device</th><th>State</th><th /></tr></thead><tbody>
            {pageRows.map((c) => (
              <tr key={c.id}>
                <td><b>{c.label}</b></td><td>{c.company || company}</td>
                <td><span className="code num20">{c.uses ?? 0} of {c.maxUses ?? '—'}</span></td>
                <td>{c.expiresUtc ? when(c.expiresUtc) : '—'}</td><td>{c.lastDeviceId || '—'}</td>
                <td><Pill s={c.state} map={CODE_STATE} /></td>
                <td>{c.state === 'Open' && <div className="acts nowrapacts">
                  <button className="btn sm" onClick={() => regenerate(c)}><Icon name="qr" size={16} /> Show QR</button>
                  <button className="btn sm d" onClick={() => close(c)}>Close</button>
                </div>}</td>
              </tr>
            ))}
            {!list.length && <tr><td colSpan="7" className="empty">{codes.length ? 'No codes in this list.' : 'No setup codes yet.'}</td></tr>}
          </tbody></table></div>
          {pager}
        </div>
        {newCode && <NewCodeFlow company={company} run={run} lic={lic} devices={devices} onClose={() => setNewCode(false)} onMade={() => q.reload()} />}
      </>)
    }}</Loaded>
    {shown && <QrShown code={shown} company={company} run={run} onClose={() => setShown(null)} />}
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

/** The "New setup code" dialog, then the QR (shown once). */
function NewCodeFlow({ company, run, lic, devices, onClose, onMade }) {
  const [f, setF] = useState({ label: '', uses: 5, days: 7 })
  const [busy, setBusy] = useState(false)
  const [made, setMade] = useState(null)
  const used = lic?.activeDevices ?? devices.filter((d) => d.active).length
  const room = lic?.maxDevices ? Math.max(0, lic.maxDevices - used) : null
  const ok = f.label.trim() && f.uses >= 1 && f.days >= 1
  if (made) return <QrShown code={made} company={company} run={run} onClose={onClose} />
  const make = async () => {
    setBusy(true)
    const r = await run(() => api.newSetupCode(company, f.label.trim(), +f.uses, +f.days))
    setBusy(false)
    if (r?.qrText) {
      setMade({ id: r.id, label: f.label.trim(), maxUses: +f.uses, uses: 0, expiresUtc: new Date(Date.now() + f.days * 86400000).toISOString(), qrText: r.qrText, company })
      onMade()
    }
  }
  return (
    <Modal title="New device setup code" onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn o" onClick={make} disabled={busy || !ok}>{busy ? 'Making…' : 'Make code'}</button>
    </>}>
      <div className="form two">
        <label className="span2">What it is for<input value={f.label} onChange={(e) => setF({ ...f, label: e.target.value })} placeholder="AAC handhelds" maxLength={60} autoFocus /></label>
        <label>Legal entity<input value={company} disabled /></label>
        <label>How many devices<input type="number" min="1" max="500" value={f.uses} onChange={(e) => setF({ ...f, uses: Math.max(0, parseInt(e.target.value, 10) || 0) })} /></label>
        <label>Valid for<select value={f.days} onChange={(e) => setF({ ...f, days: +e.target.value })}>{[1, 3, 7, 14, 30].map((d) => <option key={d} value={d}>{d} day{d > 1 ? 's' : ''}</option>)}</select></label>
      </div>
      {room === null
        ? <div className="warn mt">{lic ? 'The licence sets no device limit.' : 'The licence could not be read.'}</div>
        : room === 0
          ? <div className="err">{used} of {lic.maxDevices} devices in use: no room.</div>
          : <div className={`${f.uses > room ? 'warn' : 'ok'} mt`}>{used} of {lic.maxDevices} devices in use: room for {room} more.{f.uses > room ? ` Only ${room} of the ${f.uses} devices can register now.` : ''}</div>}
    </Modal>
  )
}

/** The QR of a code, shown once: print view, copy text. */
function QrShown({ code, company, onClose, run }) {
  const [img, setImg] = useState('')
  const [err, setErr] = useState('')
  const [copied, setCopied] = useState(false)
  useEffect(() => {
    let live = true
    QRCode.toDataURL(code.qrText, { errorCorrectionLevel: 'M', margin: 2, width: 360, color: { dark: '#0F172A', light: '#FFFFFF' } })
      .then((u) => { if (live) setImg(u) })
      .catch((e) => { if (live) setErr(e.message || 'The QR code could not be drawn. Use the text below.') })
    return () => { live = false }
  }, [code.qrText])
  const copy = async () => { const ok = await copyText(code.qrText); setCopied(ok); if (!ok) run(() => Promise.reject(new Error('Copy is blocked in this browser. Select the text and copy it.'))) }
  const print = () => { document.body.classList.add('printing'); setTimeout(() => { window.print(); document.body.classList.remove('printing') }, 50) }
  return (
    <Modal title={code.label} onClose={onClose} wide className="qrprint" actions={<>
      <button className="btn p" onClick={print} disabled={!img}><Icon name="print" size={18} /> Print</button>
      <button className="btn" onClick={copy}><Icon name="copy" size={18} /> {copied ? 'Copied' : 'Copy text'}</button>
      <button className="btn" onClick={onClose}>Close</button>
    </>}>
      <p className="mtext note">{code.company || company} · up to {code.maxUses ?? '—'} device{code.maxUses === 1 ? '' : 's'}{code.expiresUtc ? ` · valid until ${when(code.expiresUtc)}` : ''}</p>
      <div className="qrwrap">
        <div className="qrbox">{img ? <img src={img} alt={`Setup QR code for ${code.label}`} /> : err ? <div className="err">{err}</div> : <Loading />}</div>
        <div className="qrside">
          <div className="warn noprint">Shown once. Print it or keep this window open.</div>
          <div className="caption">Or type it</div>
          <div className="mono">{code.qrText}</div>
        </div>
      </div>
    </Modal>
  )
}

// ---------------- Licence ----------------

export function LicencePage({ company }) {
  // The licence answer has the active devices itself (6 Dec 2026: the whole device list was read only for that count).
  const q = useLoad(async () => ({ lic: await api.licence(company), devices: [] }), [company])
  return (<>
    <PageHead caption={`${company} · admin`} title="Licence" />
    <Loaded q={q}>{({ lic, devices }) => {
      const days = lic.expiresUtc ? Math.floor((new Date(lic.expiresUtc).getTime() - Date.now()) / 86400000) : null
      return (<>
        <div className="tiles">
          <LicenceMeter lic={lic} devices={devices} />
          <div className={`tile ${lic.valid ? 'green' : 'red'}`}><span className="tic"><Icon name={lic.valid ? 'check' : 'alert'} /></span><span className="tbody"><span>Licence</span><b className="code">{lic.valid ? 'Valid' : 'Not valid'}</b></span></div>
          <div className={`tile ${days !== null && days < 30 ? 'amber' : 'navy'}`}><span className="tic"><Icon name="log" /></span><span className="tbody"><span>{days === null ? 'No expiry date' : days < 0 ? `Expired ${when(lic.expiresUtc)}` : `Days left · until ${when(lic.expiresUtc)}`}</span><b className="code">{days === null ? '—' : days < 0 ? 'Expired' : days}</b></span></div>
        </div>
        <div className="card pad">
          <dl className="facts">
            <dt>Customer</dt><dd>{lic.customer || '—'}</dd>
            <dt>Expires</dt><dd>{lic.expiresUtc ? when(lic.expiresUtc) : '—'}</dd>
            <dt>Device limit</dt><dd>{lic.maxDevices || 'None'}</dd>
            <dt>Active devices</dt><dd>{lic.activeDevices ?? '—'}</dd>
          </dl>
          {lic.message && <div className={lic.valid ? 'ok mt' : 'err'}>{lic.message}</div>}
        </div>
      </>)
    }}</Loaded>
  </>)
}
