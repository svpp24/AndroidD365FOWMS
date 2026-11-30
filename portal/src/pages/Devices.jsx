import { useEffect, useState } from 'react'
import QRCode from 'qrcode'
import { api } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, Loading, Modal, PageHead, Pill, Tiles } from '../components.jsx'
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

export function DevicesPage({ company, go, run }) {
  const q = useLoad(async () => {
    const [devices, lic] = await Promise.all([api.devices(company), api.licence(company).catch(() => null)])
    return { devices, lic }
  }, [company], { refreshMs: 60000 })
  const [filter, setFilter] = useState('active')
  const [search, setSearch] = useState('')
  const [newCode, setNewCode] = useState(false)

  return (<>
    <PageHead caption={`${company} · admin`} title="Devices">
      <button className="btn o" onClick={() => setNewCode(true)}><Icon name="plus" size={18} /> New setup code</button>
    </PageHead>
    <Loaded q={q}>{({ devices, lic }) => {
      const newest = newestVersion(devices)
      const rows = devices.map((d) => ({ d, s: deviceState(d, newest) }))
      const n = (k) => rows.filter((r) => (k === 'active' ? r.d.active : r.s[0] === k)).length
      const week = devices.filter((d) => d.active && d.lastSignIn && Date.now() - new Date(d.lastSignIn).getTime() < 7 * 86400000).length
      const s = search.trim().toLowerCase()
      const shown = rows
        .filter((r) => (filter === 'all' ? true : filter === 'active' ? r.d.active : r.s[0] === filter))
        .filter((r) => !s || [r.d.deviceId, r.d.name, r.d.lastUser, r.d.lastWarehouse, r.d.model, r.d.brand].some((v) => String(v || '').toLowerCase().includes(s)))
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
          <div className="scroll"><table><thead><tr><th>Device</th><th>App</th><th>Last user</th><th>Store</th><th>Last sign-in</th><th>State</th></tr></thead><tbody>
            {shown.map(({ d, s: st }) => (
              <tr key={d.deviceId} className="click" onClick={() => go('device', { id: d.deviceId })}>
                <td><div className="dev"><span className="dic"><Icon name="phone" /></span><div><b>{devName(d)}</b><div className="note">{model(d) || d.deviceId}</div></div></div></td>
                <td>{d.appVersion || '—'}</td><td>{d.lastUser || '—'}</td><td>{d.lastWarehouse ? <Chip>{d.lastWarehouse}</Chip> : '—'}</td>
                <td>{d.lastSignIn ? when(d.lastSignIn) : '—'}</td>
                <td><span className={`st ${st[2]}`}>{st[1]}</span>{d.waitingWork > 0 && <div className="note">{d.waitingWork} unsent</div>}</td>
              </tr>
            ))}
            {!shown.length && <tr><td colSpan="6" className="empty">{devices.length ? 'No devices match.' : 'No devices yet. Make a setup code and scan it on a handheld.'}</td></tr>}
          </tbody></table></div>
        </div>
        {newest && <p className="note">Newest app version on a device: {newest}. Devices below it count as "old app".</p>}
        {newCode && <NewCodeFlow company={company} run={run} lic={lic} devices={devices} onClose={() => setNewCode(false)} onMade={() => {}} />}
      </>)
    }}</Loaded>
  </>)
}

export function DevicePage({ company, route, go, run }) {
  const id = route.id
  const q = useLoad(() => api.device(company, id), [company, id])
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
        text: 'The handheld stops getting tokens and signs out. Its licence slot is freed. To use it again, activate it here or set it up with a new setup code.',
        warn: d.lastSignIn ? `Last used by ${d.lastUser || 'someone'} ${when(d.lastSignIn)}${d.lastWarehouse ? ` in ${d.lastWarehouse}` : ''}.${d.waitingWork ? ` It has ${d.waitingWork} unsent work item(s).` : ''}` : null,
        yes: 'Deactivate',
        run: async () => { if (await run(() => api.setDeviceActive(company, d.deviceId, false), `${devName(d)} deactivated.`)) q.reload() },
      } : {
        title: `Activate ${devName(d)}?`, text: 'It takes a licence slot again and can sign in.', yes: 'Activate', danger: false,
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
            <p className="note">Deactivating frees its licence slot. The handheld gets "device inactive" on its next call.</p>
          </div>
        </div>
      </>)
    }}</Loaded>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
  </>)
}

// ---------------- Setup codes ----------------

export function SetupCodesPage({ company, run }) {
  const q = useLoad(async () => {
    const [codes, lic, devices] = await Promise.all([api.setupCodes(company), api.licence(company).catch(() => null), api.devices(company).catch(() => [])])
    return { codes, lic, devices }
  }, [company])
  const [filter, setFilter] = useState('Open')
  const [newCode, setNewCode] = useState(false)
  const [shown, setShown] = useState(null)
  const [ask, setAsk] = useState(null)

  return (<>
    <PageHead caption={`${company} · admin`} title="Device setup codes">
      <button className="btn o" onClick={() => setNewCode(true)}><Icon name="plus" size={18} /> New setup code</button>
    </PageHead>
    <Loaded q={q}>{({ codes, lic, devices }) => {
      const n = (k) => codes.filter((c) => c.state === k).length
      const list = codes.filter((c) => filter === 'all' || c.state === filter)
      const regenerate = (c) => setAsk({
        title: `Show a new QR for "${c.label}"?`,
        text: 'A new code value is made and shown once. The old QR stops working. Devices already set up keep working.',
        yes: 'Make a new QR', danger: false,
        run: async () => {
          const r = await run(() => api.regenerateSetupCode(company, c.id))
          if (r?.qrText) { setShown({ ...c, qrText: r.qrText }); q.reload() }
        },
      })
      const close = (c) => setAsk({
        title: `Close "${c.label}"?`,
        text: 'No more devices can be set up with this code. Devices already set up keep working.',
        yes: 'Close code', no: 'Keep it open',
        run: async () => { if (await run(() => api.closeSetupCode(company, c.id), 'Code closed. Devices already set up keep working.')) q.reload() },
      })
      return (<>
        <div className="card">
          <header><h2>Codes</h2>
            <Filters value={filter} onChange={setFilter} items={[['Open', 'Open', n('Open')], ['UsedUp', 'Used up', n('UsedUp')], ['Expired', 'Expired', n('Expired')], ['Closed', 'Closed', n('Closed')], ['all', 'All', codes.length]]} />
          </header>
          <div className="scroll"><table><thead><tr><th>For</th><th>Company</th><th>Devices set up</th><th>Expires</th><th>Last device</th><th>State</th><th /></tr></thead><tbody>
            {list.map((c) => (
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
        </div>
        <p className="note">A code's QR is shown once, when it is made. "Show QR" makes a new code value and the old QR stops working: only a hash of the code is kept.</p>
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
      <p className="mtext note">Scan it on a handheld's first start to connect it through the middleware. No client secret on the device.</p>
      <div className="form two">
        <label className="span2">What it is for<input value={f.label} onChange={(e) => setF({ ...f, label: e.target.value })} placeholder="AAC handhelds" maxLength={60} autoFocus /></label>
        <label>Legal entity<input value={company} disabled /></label>
        <label>How many devices<input type="number" min="1" max="500" value={f.uses} onChange={(e) => setF({ ...f, uses: Math.max(0, parseInt(e.target.value, 10) || 0) })} /></label>
        <label>Valid for<select value={f.days} onChange={(e) => setF({ ...f, days: +e.target.value })}>{[1, 3, 7, 14, 30].map((d) => <option key={d} value={d}>{d} day{d > 1 ? 's' : ''}</option>)}</select></label>
      </div>
      {room === null
        ? <div className="warn mt">{lic ? 'The licence sets no device limit.' : 'The licence could not be read. The server checks the room when a device registers.'}</div>
        : room === 0
          ? <div className="err">{used} of {lic.maxDevices} devices in use: no room. Deactivate a device first, or devices set up with this code will be refused.</div>
          : <div className={`${f.uses > room ? 'warn' : 'ok'} mt`}>{used} of {lic.maxDevices} devices in use: room for {room} more.{f.uses > room ? ` Only ${room} of the ${f.uses} devices can register now.` : ''}</div>}
    </Modal>
  )
}

/** The QR of a code, shown once: print view, copy text, steps. */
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
          <div className="warn noprint">This is the only time the code is shown. Print it, or keep this window open while setting up the handhelds.</div>
          <ol className="steps">
            <li>Install Inventory hub on the handheld.</li>
            <li>On "This device is not configured yet", tap <b>Scan connection QR</b>.</li>
            <li>Scan this code. The handheld registers its own key and is ready.</li>
          </ol>
          <div className="caption">Or type it</div>
          <div className="mono">{code.qrText}</div>
        </div>
      </div>
    </Modal>
  )
}

// ---------------- Licence ----------------

export function LicencePage({ company }) {
  const q = useLoad(async () => {
    const [lic, devices] = await Promise.all([api.licence(company), api.devices(company).catch(() => [])])
    return { lic, devices }
  }, [company])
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
        <p className="note">The licence file is kept in D365FO. The middleware reads it and keeps it for 5 minutes.</p>
      </>)
    }}</Loaded>
  </>)
}
