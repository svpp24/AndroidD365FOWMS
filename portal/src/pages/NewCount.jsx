import { useEffect, useState } from 'react'
import { api, templateUrl } from '../api.js'
import { Chip, Icon, Info, Loaded, Pager } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { AssignTable } from './Assign.jsx'
import { BIN_RE, NEW_COUNT_TYPE, binId, csvToBins, dueToIso, fileToCsv, typeLabel, unitWords } from '../labels.js'
import { DAYS, hhmm, repeatWords } from './SavedCounts.jsx'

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

// The browser's time zone, the first guess at the store's.
const HERE = (() => { try { return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC' } catch { return 'UTC' } })()
const ZONES = (() => { try { return Intl.supportedValuesOf('timeZone') } catch { return [HERE] } })()
const DUE_HOURS = [[0, 'No due date'], [4, '4 hours'], [8, '8 hours'], [12, '12 hours'], [24, '1 day'], [48, '2 days'], [72, '3 days'], [168, '7 days']]

/** saved: set up a saved count instead ({} new, or the saved count to edit): no due date, and a schedule at the end. */
export function Wizard({ company, stores, go, say, run, saved }) {
  const sv = saved || null
  const [step, setStep] = useState(1)
  const [f, setF] = useState({ type: sv?.type || 'Hazard', store: sv?.store || stores[0], location: sv?.location || '', due: tomorrow6pm(), desc: sv?.name || '' })
  // A cycle count counts only chosen items: picked one by one, or every item of the chosen categories.
  const [picked, setPicked] = useState(sv?.picked || [])
  const [cats, setCats] = useState(sv?.categories || [])
  const [sch, setSch] = useState({ release: !!sv?.release, dueHours: sv?.id ? sv.dueHours : 24, repeat: sv?.id ? sv.repeat : 'Weekly', day: sv?.id ? sv.day : 1, at: hhmm(sv?.id ? sv.at : 360), timeZone: sv?.timeZone || HERE })
  const [preview, setPreview] = useState(null)
  const cycle = f.type === 'Cycle'
  const last = sv ? 'Schedule' : 'Release'
  const steps = cycle ? ['Count', 'Items', 'Bins', 'Assign', last] : ['Count', 'Bins', 'Assign', last]
  // Step numbers by name, so the cycle count's extra step moves the rest along.
  const S = (name) => steps.indexOf(name) + 1
  const [mode, setMode] = useState('gen')
  const [g, setG] = useState({ loc: '', prefix: 'F', start: 1, digits: 2, n: 3 })
  const [typed, setTyped] = useState('')
  const [bins, setBins] = useState(sv?.noBins ? [] : (sv?.bins || []).map(({ binId: b, location, description }) => ({ binId: b, location, description })))
  // The bin step skipped (user, 15 Dec 2026): the count is by location. Bins typed before stay here, unused, until Next is pressed.
  const [noBins, setNoBins] = useState(!!sv?.noBins)
  // Who counts what: bin ID (or location) -> user ID. Nothing here: anyone (the Assign step can be skipped too).
  const [who, setWho] = useState(() => Object.fromEntries((sv?.bins || []).filter((b) => b.assignedTo).map((b) => [sv.noBins ? b.location || sv.store : b.binId, b.assignedTo])))
  const [msg, setMsg] = useState(null)
  const [busy, setBusy] = useState(false)
  // The selected store's locations from D365FO (WarehouseLocations); the count may be of one, or all.
  const locations = useLoad(() => (f.store ? api.locations(company, f.store).catch(() => null) : Promise.resolve([])), [company, f.store])

  // Every location gets bins (user, 7 Dec 2026): the count's one location, or every location of the store. Empty
  // while the locations load or when they can't be read - then bins need no location, as before.
  const locs = f.location.trim() ? [f.location.trim()] : (locations.data || [])
  const notRead = !locations.loading && locations.data === null && !f.location.trim()
  const words = unitWords({ noBins })
  const units = (noBins ? (locs.length ? locs : ['']).map((l) => ({ id: l || f.store, name: l || f.store, location: l })) : bins.map((b) => ({ id: b.binId, name: b.binId, location: b.location })))
    .map((u) => ({ ...u, assignedTo: who[u.id] || '' }))
  const assigned = units.filter((u) => u.assignedTo)
  const binsIn = (l) => bins.filter((b) => b.location.toUpperCase() === l.toUpperCase())
  const missing = locs.filter((l) => binsIn(l).length === 0)
  // Generate: one location at a time; the prefix is the location (bin IDs stay unique in the count).
  const prefixOf = (l) => l.toUpperCase().replace(/[^A-Z0-9._-]/g, '-') + '-'
  const firstFree = (prefix, digits, list = bins) => { let i = 1; while (list.some((b) => b.binId === binId(prefix, i, digits))) i++; return i }
  const pickLoc = (l, list = bins) => setG((x) => ({ ...x, loc: l, prefix: prefixOf(l), start: firstFree(prefixOf(l), x.digits, list) }))
  const genLoc = locs.find((l) => l.toUpperCase() === g.loc.toUpperCase()) || ''
  const firstMissing = missing[0] || locs[0] || ''
  useEffect(() => { if (firstMissing && !genLoc) pickLoc(firstMissing) }, [firstMissing, genLoc]) // eslint-disable-line react-hooks/exhaustive-deps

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
      let location = (r.location || '').trim()
      if (locs.length) {
        if (!location) { bad.push(`row ${i + firstRow}: ${id} has no location`); return }
        const known = locs.find((l) => l.toUpperCase() === location.toUpperCase())
        if (!known) { bad.push(`row ${i + firstRow}: ${location} is not ${f.location.trim() ? `this count's location (${f.location.trim()})` : `a location of ${f.store}`}`); return }
        location = known
      }
      next.push({ binId: id, location, description: r.description || '' }); added++
    })
    setBins(next)
    return { added, duplicates: dup, errors: bad, next }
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
      store: f.store, type: f.type, location: f.location.trim(), description: f.desc.trim(), due: dueToIso(f.due), release, noBins,
      bins: noBins ? assigned.map((u) => ({ location: u.location, assignedTo: u.assignedTo })) : bins.map((b) => ({ ...b, assignedTo: who[b.binId] || '' })),
      ...(cycle ? { items: picked.map((i) => i.itemId), categories: cats } : {}),
    }))
    setBusy(false)
    if (!r) return
    const extra = r.errors?.length || r.duplicates ? ` ${addResultText(r)}` : ''
    say(`${r.countId} ${release ? `released. Handhelds in ${f.store} are notified.` : 'saved as draft.'}${extra}`, !!r.errors?.length)
    go('count', { id: r.countId })
  }

  const save = async () => {
    const [h, m] = sch.at.split(':').map((x) => parseInt(x, 10))
    setBusy(true)
    const r = await run(() => api.saveSavedCount(company, sv.id || '', {
      name: f.desc.trim(), store: f.store, type: f.type, location: f.location.trim(), noBins,
      bins: noBins ? assigned.map((u) => ({ location: u.location, assignedTo: u.assignedTo })) : bins.map((b) => ({ ...b, assignedTo: who[b.binId] || '' })),
      ...(cycle ? { items: picked.map((i) => i.itemId), categories: cats } : {}),
      release: sch.release, dueHours: sch.dueHours, repeat: sch.repeat, day: sch.day, at: (h || 0) * 60 + (m || 0), timeZone: sch.timeZone,
    }))
    setBusy(false)
    if (!r) return
    say(`${f.desc.trim()} saved.`)
    go('saved')
  }
  const dayChoices = sch.repeat === 'Weekly' ? DAYS.map((d, i) => [i, d]) : Array.from({ length: 28 }, (_, i) => [i + 1, String(i + 1)])
  const pickRepeat = (repeat) => setSch((x) => ({ ...x, repeat, day: repeat === 'Weekly' ? (x.day <= 6 ? x.day : 1) : repeat === 'Monthly' ? Math.min(Math.max(x.day, 1), 28) : x.day }))

  return (<>
    <div className="stepper">{steps.map((s, i) => <span key={s} className={step === i + 1 ? 'on' : step > i + 1 ? 'done' : ''}>{i + 1} {s}</span>)}</div>

    {step === 1 && (<><h1>{sv ? (sv.id ? `Edit ${sv.name}` : 'New saved count') : 'New count'}</h1><p className="sub">Step 1 of {steps.length} · {company}</p>
      <div className="card pad"><div className="form">
        <label><span>Count type{cycle && <Info label="Cycle count">A cycle count counts only the items you choose next. Handhelds refuse any other item, and a chosen item nobody finds goes to the journal as 0.{sv && ' The categories are worked out each time the count is made, so new items are in it.'}</Info>}</span><select value={f.type} onChange={(e) => setF({ ...f, type: e.target.value })}>{Object.entries(NEW_COUNT_TYPE).map(([k, l]) => <option key={k} value={k}>{l}</option>)}</select></label>
        <label>Store<select value={f.store} onChange={(e) => { setF({ ...f, store: e.target.value, location: '' }); setPicked([]); setCats([]); setWho({}) }}>{stores.map((s) => <option key={s} value={s}>{s}</option>)}</select></label>
        <label>Location<select value={f.location} disabled={locations.loading} onChange={(e) => setF({ ...f, location: e.target.value })}>
          <option value="">{locations.loading ? 'Loading locations…' : 'All locations'}</option>
          {(locations.data || []).map((l) => <option key={l} value={l}>{l}</option>)}
        </select></label>
        {!sv && <label>Due<input type="datetime-local" value={f.due} onChange={(e) => setF({ ...f, due: e.target.value })} /></label>}
        {sv
          ? <label><span>Name<Info label="Name">The name is also the description of each count made from it.</Info></span><input value={f.desc} maxLength={100} placeholder="e.g. Monday front-shop count" onChange={(e) => setF({ ...f, desc: e.target.value })} /></label>
          : <label>Description<input value={f.desc} placeholder="e.g. December front-shop count" onChange={(e) => setF({ ...f, desc: e.target.value })} /></label>}
      </div>
        <div className="acts"><button className="btn" onClick={() => go(sv ? 'saved' : 'counts')}>Cancel</button><button className="btn p" disabled={!!sv && !f.desc.trim()} onClick={() => setStep(2)}>{cycle ? 'Next: items' : 'Next: bins'}</button></div></div></>)}

    {cycle && step === S('Items') && <ItemsStep company={company} store={f.store} picked={picked} setPicked={setPicked} cats={cats} setCats={setCats} say={say}
      back={() => setStep(1)} next={async () => { setPreview(await run(() => api.cyclePreview(company, f.store, picked.map((i) => i.itemId), cats))); setStep(S('Bins')) }} />}

    {step === S('Bins') && (<><h1>Bins<Info label="Bins">You can skip this: the count is then by location.</Info></h1><p className="sub">Step {S('Bins')} of {steps.length} · {f.store}</p>
      <div className="card pad">
        <div className="seg">{[['gen', 'Generate'], ['type', 'Type'], ['up', 'Upload file']].map(([k, l]) => <button key={k} className={mode === k ? 'on' : ''} onClick={() => setMode(k)}>{l}</button>)}</div>
        {mode === 'gen' && (<><div className="form mt">
          {locs.length > 0 && <label>Location<select value={genLoc} onChange={(e) => pickLoc(e.target.value)}>
            {locs.map((l) => { const k = binsIn(l).length; return <option key={l} value={l}>{l} ({k ? `${k} bin${k > 1 ? 's' : ''}` : 'no bins yet'})</option> })}
          </select></label>}
          <label>Prefix<input value={g.prefix} onChange={(e) => setG({ ...g, prefix: e.target.value.toUpperCase() })} /></label>
          <label>Start at<input type="number" min="0" value={g.start} onChange={(e) => setG({ ...g, start: Math.max(0, +e.target.value || 0) })} /></label>
          <label>Digits<select value={g.digits} onChange={(e) => setG({ ...g, digits: +e.target.value })}>{[1, 2, 3, 4].map((d) => <option key={d}>{d}</option>)}</select></label>
          <label>Number of bins<input type="number" min="1" max="500" value={g.n} onChange={(e) => setG({ ...g, n: Math.min(500, Math.max(1, +e.target.value || 1)) })} /></label></div>
          <p className="note">Preview: {binId(g.prefix, g.start, g.digits)}{g.n > 1 && ` … ${binId(g.prefix, g.start + g.n - 1, g.digits)}`}{genLoc && ` in ${genLoc}`} ({g.n} bin{g.n > 1 ? 's' : ''}){genLoc && '. The prefix is the location; change it if you like.'}</p>
          <button className="btn p" onClick={() => {
            const r = add(Array.from({ length: g.n }, (_, i) => ({ binId: binId(g.prefix, g.start + i, g.digits), location: genLoc })))
            say(addResultText(r, genLoc ? `bins added to ${genLoc}` : 'bins added'), r.errors.length > 0)
            if (genLoc && r.added) { const left = locs.filter((l) => !r.next.some((b) => b.location.toUpperCase() === l.toUpperCase())); pickLoc(left[0] || genLoc, r.next) }
          }}>Add these bins</button></>)}
        {mode === 'type' && (<><label className="mt block">{locs.length ? 'Bins, one per line: bin, location (a description may follow)' : 'Bins, one per line'}<textarea rows="5" value={typed} onChange={(e) => setTyped(e.target.value)} /></label>
          <button className="btn p" onClick={() => {
            const rows = typed.split(/\r?\n/).map((l) => { const c = l.split(/\t|,/); return { binId: c[0], location: (c[1] || '').trim(), description: (c[2] || '').trim() } })
            const r = add(rows); say(addResultText(r), r.errors.length > 0); if (!r.errors.length) setTyped('')
          }}>Add these bins</button></>)}
        {mode === 'up' && (<><div className="acts mt"><a className="btn" href={templateUrl} download>Download template</a><Info label="Upload file">Columns: <b>Bin</b>, <b>Location</b>, <b>Description</b>{locs.length > 0 && <>. Every bin needs a location of {f.location.trim() || f.store}.</>}</Info>
          <label className="btn p">Upload file<input type="file" accept=".csv,.xlsx" hidden onChange={(e) => { const file = e.target.files[0]; e.target.value = ''; if (file) upload(file) }} /></label></div>
          {msg && <div className={msg[0]}>{msg[1]}</div>}</>)}
        <h3>Bins in this count: {bins.length}</h3>
        {locations.loading && !f.location.trim() && <p className="note">Loading the locations of {f.store}…</p>}
        {!locations.loading && !locs.length && <p className="note">The locations of {f.store} could not be read, so bins are added without a location{notRead ? ', and this step can\'t be skipped' : ''}.</p>}
        {missing.length > 0 && <div className="warn mb">Every location of {f.location.trim() || f.store} needs at least one bin before the count is released. No bins yet: <b>{missing.slice(0, 20).join(', ')}{missing.length > 20 ? ` and ${missing.length - 20} more` : ''}</b>.</div>}
        {!bins.length && <span className="note">No bins yet.</span>}
        {[...locs.filter((l) => binsIn(l).length), ...(bins.some((b) => !b.location) ? [''] : [])].map((l) => {
          const list = l ? binsIn(l) : bins.filter((b) => !b.location)
          return <div key={l || '-'}>{(locs.length > 0) && <p className="note mt">{l || 'No location'} · {list.length} bin{list.length > 1 ? 's' : ''}</p>}
            <div className="bins">{list.map((b) => <div key={b.binId} className="bin">{b.binId}{b.location && <small>{b.location}</small>}<button className="x" title="Remove" aria-label={`Remove ${b.binId}`} onClick={() => setBins(bins.filter((x) => x.binId !== b.binId))}>×</button></div>)}</div></div>
        })}
        <div className="acts mt"><button className="btn" onClick={() => setStep(S('Bins') - 1)}>Back</button>{bins.length > 0 && <button className="btn d" onClick={() => setBins([])}>Remove all</button>}<button className="btn" disabled={notRead || (locations.loading && !f.location.trim())} onClick={() => { setNoBins(true); setWho({}); setStep(S('Assign')) }}>Skip: no bins</button><button className="btn p" disabled={!bins.length || missing.length > 0 || (locations.loading && !f.location.trim())} onClick={() => { if (noBins) setWho({}); setNoBins(false); setStep(S('Assign')) }}>Next: assign</button></div>
      </div></>)}

    {step === S('Assign') && (<><h1>Assign {words.many} to counters<Info label="Assign">An assigned {words.one} shows only on that counter's handheld. You can change it later on the count's page.</Info></h1><p className="sub">Step {S('Assign')} of {steps.length} · {f.store}</p>
      <div className="card pad">
        <AssignTable company={company} store={f.store} units={units} words={words} showLocation={!noBins && locs.length > 0}
          onAssign={(ids, user) => setWho((x) => ({ ...x, ...Object.fromEntries(ids.map((i) => [i, user])) }))} />
        <div className="acts mt"><button className="btn" onClick={() => setStep(S('Bins'))}>Back</button><button className="btn" onClick={() => { setWho({}); setStep(S(last)) }}>Skip: anyone can count</button><button className="btn p" disabled={!assigned.length} onClick={() => setStep(S(last))}>{sv ? 'Next: schedule' : 'Next: release'}</button></div>
      </div></>)}

    {sv && step === S('Schedule') && (<><h1>Schedule<Info label="Schedule">No new count is made while the last one is still open. A location or counter that is gone makes a draft that says so.</Info></h1><p className="sub">Step {S('Schedule')} of {steps.length} · {f.desc.trim()} · {f.store}</p>
      <div className="card pad"><div className="form">
        <label>Made as<select value={sch.release ? '1' : ''} onChange={(e) => setSch({ ...sch, release: !!e.target.value })}><option value="">Draft, released by hand</option><option value="1">Released at once</option></select></label>
        <label>Due after<select value={sch.dueHours} onChange={(e) => setSch({ ...sch, dueHours: +e.target.value })}>
          {[...DUE_HOURS, ...(DUE_HOURS.some(([v]) => v === sch.dueHours) ? [] : [[sch.dueHours, `${sch.dueHours} hours`]])].map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select></label>
        <label>Repeat<select value={sch.repeat} onChange={(e) => pickRepeat(e.target.value)}><option value="">No, only when used</option><option value="Weekly">Every week</option><option value="Monthly">Every month</option></select></label>
        {sch.repeat && <label>{sch.repeat === 'Weekly' ? 'Day' : 'Day of the month'}<select value={sch.day} onChange={(e) => setSch({ ...sch, day: +e.target.value })}>{dayChoices.map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select></label>}
        {sch.repeat && <label>Time<input type="time" value={sch.at} onChange={(e) => setSch({ ...sch, at: e.target.value || '00:00' })} /></label>}
        {sch.repeat && <label>Store's time zone<select value={sch.timeZone} onChange={(e) => setSch({ ...sch, timeZone: e.target.value })}>{[...new Set([sch.timeZone, ...ZONES])].map((z) => <option key={z} value={z}>{z}</option>)}</select></label>}
      </div>
        <p className="note">{sch.repeat ? `${repeatWords({ ...sch, at: (() => { const [h, m] = sch.at.split(':'); return (+h || 0) * 60 + (+m || 0) })() })}, ${sch.timeZone} time` : 'Made only when someone presses Use now'}: {sch.release ? 'released to the store at once' : 'a draft to release by hand'}.</p>
        <div className="acts mt"><button className="btn" onClick={() => setStep(S('Schedule') - 1)} disabled={busy}>Back</button><button className="btn p" disabled={busy || !f.desc.trim()} onClick={save}>Save</button></div>
      </div></>)}

    {!sv && step === S('Release') && (<><h1>Release</h1><p className="sub">Step {S('Release')} of {steps.length}</p>
      <div className="card"><div className="scroll"><table><tbody>
        <tr><td>Type</td><td><b>{typeLabel(f.type)}</b></td></tr>
        <tr><td>Store</td><td><Chip>{f.store}</Chip> {f.location.trim() || 'all locations'}</td></tr>
        <tr><td>Description</td><td>{f.desc.trim() || '—'}</td></tr>
        {cycle && <tr><td>Items to count</td><td><b>{preview ? preview.items.toLocaleString() : '—'}</b> item(s){picked.length > 0 && <div className="note">{picked.length} picked: {picked.slice(0, 4).map((i) => i.itemId).join(', ')}{picked.length > 4 ? ' …' : ''}</div>}{cats.length > 0 && <div className="note">Categories: {cats.join('; ')}</div>}</td></tr>}
        {noBins ? <tr><td>Bins</td><td>No bins: counted by location{locs.length > 0 && <div className="note">{locs.join(', ')}</div>}</td></tr> : <tr><td>Bins</td><td>{bins.length}{locs.length > 0
          ? <div className="note">{locs.map((l) => `${l}: ${binsIn(l).map((b) => b.binId).join(', ')}`).join(' · ')}</div>
          : ` (${bins.slice(0, 4).map((b) => b.binId).join(', ')}${bins.length > 4 ? ' …' : ''})`}</td></tr>}
        <tr><td>Counters</td><td>{assigned.length ? <>{Object.entries(assigned.reduce((m, u) => ({ ...m, [u.assignedTo]: [...(m[u.assignedTo] || []), u.name] }), {})).map(([u, names]) => <div key={u}><b>{u}</b>: {names.join(', ')}</div>)}{assigned.length < units.length && <div className="note">The other {units.length - assigned.length}: anyone</div>}</> : 'Anyone in the store'}</td></tr>
        <tr><td>Due</td><td>{f.due ? f.due.replace('T', ' ') : 'No due date'}</td></tr>
      </tbody></table></div>
        <div className="pad acts"><button className="btn" onClick={() => setStep(S('Release') - 1)} disabled={busy}>Back</button><button className="btn" disabled={busy} onClick={() => create(false)}>Save as draft</button><button className="btn o" disabled={busy} onClick={() => create(true)}>Release to store</button></div></div></>)}
  </>)
}

// ---------------- Cycle count: which items ----------------

/** A category's own name: D365FO repeats the parent in it ("Beauty Care > Beauty Care.Skin Care" is "Skin Care"). */
export function shortName(path) {
  const parts = path.split(' > ')
  const own = parts[parts.length - 1]
  const parent = parts[parts.length - 2]
  return parent && own.startsWith(parent + '.') ? own.slice(parent.length + 1) : own
}

/** Pick items (search, or paste item numbers) or whole categories of the store's items. */
function ItemsStep({ company, store, picked, setPicked, cats, setCats, say, back, next }) {
  // Item list (user, 9 Dec 2026: "list of items with multi selection and a search"), paste item numbers, or categories.
  const [mode, setMode] = useState('list')
  const [pasted, setPasted] = useState('')
  const [catFilter, setCatFilter] = useState('')
  // Collapse (user, 3 Dec 2026): the categories opened; null until the list loads - then the top level is open.
  const [open, setOpen] = useState(null)
  const categories = useLoad(() => api.itemCategories(company, store), [company, store])
  const has = (id) => picked.some((p) => p.itemId === id)
  const addItems = (list) => setPicked((prev) => [...prev, ...list.filter((i) => !prev.some((p) => p.itemId === i.itemId))])
  const lookup = async () => {
    const ids = pasted.split(/[\s,;]+/).map((x) => x.trim()).filter(Boolean)
    if (!ids.length) return
    const r = await api.lookupItems(company, store, ids).catch(() => null)
    if (!r) return say('The items could not be checked. Try again.', true)
    addItems(r.found)
    say(`${r.found.length} item(s) added.${r.notFound.length ? ` Not in ${store}: ${r.notFound.join(', ')}` : ''}`, r.notFound.length > 0)
    if (!r.notFound.length) setPasted('')
  }
  // A category includes its sub-categories: ticking "Health Care" covers "Health Care > Vitamins".
  const covered = (path) => cats.some((c) => path === c || path.startsWith(c + ' > '))
  const toggle = (path) => setCats((prev) => prev.includes(path) ? prev.filter((c) => c !== path) : [...prev.filter((c) => !c.startsWith(path + ' > ')), path])
  const empty = !picked.length && !cats.length

  return (<><h1>Items</h1><p className="sub">Only these items are counted · {store}</p>
    <div className="card pad">
      <div className="seg">{[['list', 'Item list'], ['paste', 'Paste item numbers'], ['cats', 'Categories']].map(([k, l]) => <button key={k} className={mode === k ? 'on' : ''} onClick={() => setMode(k)}>{l}</button>)}</div>
      {mode === 'list' && <ItemList company={company} store={store} picked={picked} setPicked={setPicked} has={has} addItems={addItems} say={say} />}
      {mode === 'paste' && (<>
        <label className="mt block">Item numbers, one per line or separated by commas<textarea rows="5" value={pasted} onChange={(e) => setPasted(e.target.value)} /></label>
        <button className="btn" onClick={lookup}>Add these items</button>
      </>)}
      {mode === 'cats' && (<Loaded q={categories}>{(list) => {
        const opened = open ?? new Set(list.filter((c) => !c.category.includes(' > ')).map((c) => c.category))
        const parentOf = (path) => path.split(' > ').slice(0, -1).join(' > ')
        const hasKids = (path) => list.some((c) => c.category.startsWith(path + ' > '))
        // Shown when every ancestor is open; a filter shows every match.
        const visible = (path) => { for (let p = parentOf(path); p; p = parentOf(p)) if (!opened.has(p)) return false; return true }
        const flip = (path) => { const n = new Set(opened); if (n.has(path)) n.delete(path); else n.add(path); setOpen(n) }
        return (<>
        <div style={{ display: 'flex', gap: 12, alignItems: 'flex-end', flexWrap: 'wrap' }}>
          <label className="field grow"><span>Filter</span><input value={catFilter} placeholder="e.g. Vitamins" onChange={(e) => setCatFilter(e.target.value)} /></label>
          <button className="btn" disabled={!!catFilter} onClick={() => setOpen(new Set(list.filter((c) => hasKids(c.category)).map((c) => c.category)))}>Expand all</button>
          <button className="btn" disabled={!!catFilter} onClick={() => setOpen(new Set())}>Collapse all</button>
        </div>
        <div className="scroll mt"><table><thead><tr><th>Category</th><th className="num">Items in {store}</th></tr></thead><tbody>
          {list.filter((c) => (catFilter ? c.category.toLowerCase().includes(catFilter.toLowerCase()) : visible(c.category))).map((c) => {
            const depth = c.category.split(' > ').length - 1
            const inParent = covered(c.category) && !cats.includes(c.category)
            const kids = hasKids(c.category)
            const isOpen = catFilter || opened.has(c.category)
            return <tr key={c.category}><td><div style={{ display: 'flex', gap: 8, alignItems: 'center', paddingLeft: depth * 24 }}>
              {kids && !catFilter
                ? <button className="twist" aria-expanded={!!isOpen} aria-label={`${isOpen ? 'Collapse' : 'Expand'} ${shortName(c.category)}`} onClick={() => flip(c.category)}>{isOpen ? '▾' : '▸'}</button>
                : <span className="twist" aria-hidden="true" />}
              <label style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
              <input type="checkbox" checked={covered(c.category)} disabled={inParent} onChange={() => toggle(c.category)} />
              <span>{shortName(c.category)}{inParent && <span className="note"> (in {cats.find((x) => c.category.startsWith(x + ' > '))})</span>}</span></label></div></td>
              <td className="num">{c.items.toLocaleString()}</td></tr>
          })}
          {!list.length && <tr><td colSpan="2" className="empty">No categories in the item copy yet.</td></tr>}
        </tbody></table></div></>)
      }}</Loaded>)}

      <h3>In this count</h3>
      {empty ? <span className="note">No items or categories chosen yet.</span> : (<div className="scroll"><table><thead><tr><th>Chosen</th><th>What</th><th /></tr></thead><tbody>
        {cats.map((c) => <tr key={c}><td>Category</td><td><b>{c}</b><div className="note">every item of {store} in it, sub-categories too</div></td>
          <td><button className="btn icononly" title="Remove" aria-label={`Remove ${c}`} onClick={() => setCats(cats.filter((x) => x !== c))}><Icon name="trash" size={16} /></button></td></tr>)}
        {picked.map((i) => <tr key={i.itemId}><td>Item</td><td><b><span className="iid">{i.itemId}</span></b> {i.name}</td>
          <td><button className="btn icononly" title="Remove" aria-label={`Remove ${i.itemId}`} onClick={() => setPicked(picked.filter((x) => x.itemId !== i.itemId))}><Icon name="trash" size={16} /></button></td></tr>)}
      </tbody></table></div>)}
      <div className="acts mt"><button className="btn" onClick={back}>Back</button>{!empty && <button className="btn d" onClick={() => { setPicked([]); setCats([]) }}>Remove all</button>}
        <button className="btn p" disabled={empty} onClick={next}>Next: bins</button></div>
    </div></>)
}

/** The store's items to tick, one page at a time, with a search (user, 9 Dec 2026). */
function ItemList({ company, store, picked, setPicked, has, addItems, say }) {
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  const [busy, setBusy] = useState(false)
  const q = useLoad(() => api.listItems(company, store, { q: query, page, size }), [company, store, query, page, size], { keep: true })
  const go = () => { setQuery(search.trim()); setPage(1) }
  const drop = (ids) => setPicked((prev) => prev.filter((p) => !ids.includes(p.itemId)))
  const flip = (i) => (has(i.itemId) ? drop([i.itemId]) : addItems([i]))
  const allMatching = async (total) => {
    setBusy(true)
    const r = await api.listItems(company, store, { q: query, all: 1 }).catch(() => null)
    setBusy(false)
    if (!r) return say('The items could not be read. Try again.', true)
    addItems(r.rows)
    say(r.total > r.rows.length ? `${r.rows.length.toLocaleString()} of ${r.total.toLocaleString()} selected: a count takes at most ${r.max.toLocaleString()} items.` : `${total.toLocaleString()} item(s) selected.`, r.total > r.rows.length)
  }
  return (<>
    <div className="pad pager-top" style={{ paddingLeft: 0, paddingRight: 0 }}>
      <input className="search" type="search" placeholder="Search item number, name or category" value={search} aria-label="Search the items"
        onChange={(e) => setSearch(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') go() }} />
      <button className="btn" onClick={go}>Search</button>
      {query && <button className="btn" onClick={() => { setSearch(''); setQuery(''); setPage(1) }}>Clear</button>}
      <span className="grow" />
      <span className="note">{picked.length.toLocaleString()} selected</span>
      {picked.length > 0 && <button className="btn" onClick={() => setPicked([])}>Clear selection</button>}
    </div>
    <Loaded q={q}>{(pg) => {
      const onPage = pg.rows.filter((i) => has(i.itemId)).length
      const all = pg.rows.length > 0 && onPage === pg.rows.length
      return (<>
        <div className="scroll"><table><thead><tr>
          <th style={{ width: 40 }}><input type="checkbox" aria-label="Select every item on this page" checked={all} ref={(el) => { if (el) el.indeterminate = onPage > 0 && !all }}
            onChange={() => (all ? drop(pg.rows.map((i) => i.itemId)) : addItems(pg.rows))} /></th>
          <th>Item</th><th>Name</th><th>Category</th></tr></thead><tbody>
          {pg.rows.map((i) => <tr key={i.itemId} className={has(i.itemId) ? 'sel' : ''} onClick={() => flip(i)} style={{ cursor: 'pointer' }}>
            <td><input type="checkbox" aria-label={`Select ${i.itemId}`} checked={has(i.itemId)} onChange={() => flip(i)} onClick={(e) => e.stopPropagation()} /></td>
            <td><span className="iid">{i.itemId}</span></td><td>{i.name}</td><td className="note">{i.category || '—'}</td></tr>)}
          {!pg.rows.length && <tr><td colSpan="4" className="empty">{query ? `No item of ${store} matches.` : `No items of ${store} in the item copy yet.`}</td></tr>}
        </tbody></table></div>
        <Pager page={pg.page} pages={pg.pages} total={pg.total} size={pg.size} sizes={[25, 50, 100, 250]} label="items" onPage={setPage} onSize={(n) => { setSize(n); setPage(1) }} />
        {pg.total > pg.rows.length && <div className="acts"><button className="btn" disabled={busy} onClick={() => allMatching(pg.total)}>{busy ? 'Selecting…' : `Select all ${pg.total.toLocaleString()} ${query ? 'matching' : 'items'}`}</button></div>}
      </>)
    }}</Loaded>
  </>)
}
