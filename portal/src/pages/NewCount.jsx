import { useState } from 'react'
import { api, templateUrl } from '../api.js'
import { Chip, Loaded } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { BIN_RE, COUNT_TYPE, binId, csvToBins, dueToIso, fileToCsv, typeLabel } from '../labels.js'

const pad = (n) => String(n).padStart(2, '0')
function tomorrow6pm() {
  const d = new Date(); d.setDate(d.getDate() + 1)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T18:00`
}

export function addResultText(r, what = 'bins added') {
  if (!r) return ''
  const parts = [`${r.added ?? 0} ${what}`]
  if (r.duplicates) parts.push(`${r.duplicates} already in the count`)
  let t = parts.join(', ') + '.'
  if (r.errors?.length) t += ` Not loaded: ${r.errors.join('; ')}`
  return t
}

export default function NewCount({ company, go, say, run }) {
  const stores = useLoad(() => api.stores(company), [company])
  return (
    <Loaded q={stores}>{(list) => list.length
      ? <Wizard company={company} stores={list.map((s) => s.id)} go={go} say={say} run={run} />
      : <><h1>New count</h1><div className="warn">You have no stores in {company}, so you can't create a count here.</div></>}
    </Loaded>
  )
}

function Wizard({ company, stores, go, say, run }) {
  const [step, setStep] = useState(1)
  const [f, setF] = useState({ type: 'Blind', store: stores[0], location: '', due: tomorrow6pm(), desc: '' })
  const [mode, setMode] = useState('gen')
  const [g, setG] = useState({ prefix: 'F', start: 1, digits: 2, n: 12 })
  const [typed, setTyped] = useState('')
  const [bins, setBins] = useState([])
  const [msg, setMsg] = useState(null)
  const [busy, setBusy] = useState(false)

  // Adds rows to the list; the server checks them again when the count is created.
  const add = (rows, firstRow = 1) => {
    let added = 0, dup = 0
    const bad = []
    const next = [...bins]
    rows.forEach((r, i) => {
      const raw = (r.binId || '').trim()
      const id = raw.toUpperCase()
      if (!id) return
      if (!BIN_RE.test(id)) { bad.push(`row ${i + firstRow}: "${raw}" is not a valid bin (letters, digits, - _ . up to 20)`); return }
      if (next.some((b) => b.binId === id)) { dup++; return }
      next.push({ binId: id, location: r.location || '', description: r.description || '' }); added++
    })
    setBins(next)
    return { added, duplicates: dup, errors: bad }
  }

  const upload = async (file) => {
    setMsg(null)
    try {
      const { headerOk, rows } = csvToBins(await fileToCsv(file))
      if (!headerOk) return setMsg(['warn', 'The first row must be the template header: Bin, Location, Description.'])
      const r = add(rows, 2)
      setMsg([r.errors.length ? 'warn' : 'ok', `${file.name}: ${addResultText(r)}`])
    } catch {
      setMsg(['warn', `${file.name} could not be read. Use the template as CSV or Excel (.xlsx).`])
    }
  }

  const create = async (release) => {
    setBusy(true)
    const r = await run(() => api.createCount(company, {
      store: f.store, type: f.type, location: f.location.trim(), description: f.desc.trim(), due: dueToIso(f.due), bins, release,
    }))
    setBusy(false)
    if (!r) return
    const extra = r.errors?.length || r.duplicates ? ` ${addResultText(r)}` : ''
    say(`${r.countId} ${release ? `released. Handhelds in ${f.store} are notified.` : 'saved as draft.'}${extra}`, !!r.errors?.length)
    go('count', { id: r.countId })
  }

  return (<>
    <div className="stepper">{['Count', 'Bins', 'Release'].map((s, i) => <span key={s} className={step === i + 1 ? 'on' : step > i + 1 ? 'done' : ''}>{i + 1} {s}</span>)}</div>

    {step === 1 && (<><h1>New count</h1><p className="sub">Step 1 of 3 · {company}</p>
      <div className="card pad"><div className="form">
        <label>Count type<select value={f.type} onChange={(e) => setF({ ...f, type: e.target.value })}>{Object.entries(COUNT_TYPE).map(([k, l]) => <option key={k} value={k}>{l}</option>)}</select></label>
        <label>Store<select value={f.store} onChange={(e) => setF({ ...f, store: e.target.value })}>{stores.map((s) => <option key={s} value={s}>{s}</option>)}</select></label>
        <label>Location<input value={f.location} placeholder="All locations" onChange={(e) => setF({ ...f, location: e.target.value })} /></label>
        <label>Due<input type="datetime-local" value={f.due} onChange={(e) => setF({ ...f, due: e.target.value })} /></label>
        <label>Description<input value={f.desc} placeholder="e.g. December front-shop count" onChange={(e) => setF({ ...f, desc: e.target.value })} /></label>
      </div><p className="note">Leave Location empty to count all locations. Wall to wall: every item in the store.</p>
        <div className="acts"><button className="btn" onClick={() => go('counts')}>Cancel</button><button className="btn p" onClick={() => setStep(2)}>Next: bins</button></div></div></>)}

    {step === 2 && (<><h1>Bins</h1><p className="sub">Step 2 of 3 · {f.store} · generate, type or upload. × removes a bin.</p>
      <div className="card pad">
        <div className="seg">{[['gen', 'Generate'], ['type', 'Type'], ['up', 'Upload file']].map(([k, l]) => <button key={k} className={mode === k ? 'on' : ''} onClick={() => setMode(k)}>{l}</button>)}</div>
        {mode === 'gen' && (<><div className="form mt">
          <label>Prefix<input value={g.prefix} onChange={(e) => setG({ ...g, prefix: e.target.value.toUpperCase() })} /></label>
          <label>Start at<input type="number" min="0" value={g.start} onChange={(e) => setG({ ...g, start: Math.max(0, +e.target.value || 0) })} /></label>
          <label>Digits<select value={g.digits} onChange={(e) => setG({ ...g, digits: +e.target.value })}>{[1, 2, 3, 4].map((d) => <option key={d}>{d}</option>)}</select></label>
          <label>Number of bins<input type="number" min="1" max="500" value={g.n} onChange={(e) => setG({ ...g, n: Math.min(500, Math.max(1, +e.target.value || 1)) })} /></label></div>
          <p className="note">Preview: {binId(g.prefix, g.start, g.digits)} … {binId(g.prefix, g.start + g.n - 1, g.digits)}</p>
          <button className="btn p" onClick={() => say(addResultText(add(Array.from({ length: g.n }, (_, i) => ({ binId: binId(g.prefix, g.start + i, g.digits) })))))}>Add these bins</button></>)}
        {mode === 'type' && (<><label className="mt block">One bin per line (or paste from Excel: Bin, Location, Description)<textarea rows="5" value={typed} onChange={(e) => setTyped(e.target.value)} /></label>
          <button className="btn p" onClick={() => {
            const rows = typed.split(/\r?\n/).map((l) => { const c = l.split(/\t|,/); return { binId: c[0], location: (c[1] || '').trim(), description: (c[2] || '').trim() } })
            const r = add(rows); say(addResultText(r), r.errors.length > 0); if (!r.errors.length) setTyped('')
          }}>Add these bins</button></>)}
        {mode === 'up' && (<><div className="acts mt"><a className="btn" href={templateUrl} download>Download template</a>
          <label className="btn p">Upload file<input type="file" accept=".csv,.xlsx" hidden onChange={(e) => { const file = e.target.files[0]; e.target.value = ''; if (file) upload(file) }} /></label></div>
          <p className="note">Columns: <b>Bin</b> (required; letters, digits, - _ . up to 20), <b>Location</b>, <b>Description</b>. CSV or Excel (first sheet). Bins already in the list are skipped; rows with errors are listed and not loaded.</p>
          {msg && <div className={msg[0]}>{msg[1]}</div>}</>)}
        <h3>Bins in this count: {bins.length}</h3>
        <div className="bins">{bins.length
          ? bins.map((b) => <div key={b.binId} className="bin">{b.binId}{b.location && <small>{b.location}</small>}<button className="x" title="Remove" aria-label={`Remove ${b.binId}`} onClick={() => setBins(bins.filter((x) => x.binId !== b.binId))}>×</button></div>)
          : <span className="note">No bins yet.</span>}</div>
        <div className="acts mt"><button className="btn" onClick={() => setStep(1)}>Back</button>{bins.length > 0 && <button className="btn d" onClick={() => setBins([])}>Remove all</button>}<button className="btn p" disabled={!bins.length} onClick={() => setStep(3)}>Next: release</button></div>
      </div></>)}

    {step === 3 && (<><h1>Release</h1><p className="sub">Step 3 of 3</p>
      <div className="card"><div className="scroll"><table><tbody>
        <tr><td>Type</td><td><b>{typeLabel(f.type)}</b></td></tr>
        <tr><td>Store</td><td><Chip>{f.store}</Chip> {f.location.trim() || 'all locations'}</td></tr>
        <tr><td>Description</td><td>{f.desc.trim() || '—'}</td></tr>
        <tr><td>Bins</td><td>{bins.length} ({bins.slice(0, 4).map((b) => b.binId).join(', ')}{bins.length > 4 ? ' …' : ''})</td></tr>
        <tr><td>Due</td><td>{f.due ? f.due.replace('T', ' ') : 'No due date'}</td></tr>
        <tr><td>Handhelds</td><td>The handhelds signed in to {f.store} are notified when you release.</td></tr>
      </tbody></table></div>
        <div className="pad acts"><button className="btn" onClick={() => setStep(2)} disabled={busy}>Back</button><button className="btn" disabled={busy} onClick={() => create(false)}>Save as draft</button><button className="btn o" disabled={busy} onClick={() => create(true)}>Release to store</button></div></div></>)}
  </>)
}
