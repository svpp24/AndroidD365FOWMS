import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Confirm, Icon, Loaded, PageHead, Switch } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { MODULES, moduleLabel } from '../labels.js'

const KINDS = { Module: 'Module', SubMenu: 'Sub-menu' }
// Switches in the handheld's order (labels.js MODULES), unknown ones last.
const order = (m) => { const i = Object.keys(MODULES).indexOf(m); return i < 0 ? 999 : i }
const inAppOrder = (list) => [...list].sort((a, b) => order(a.module) - order(b.module))
const renumber = (lines) => lines.map((l, i) => ({ ...l, lineNum: i + 1 }))

export function MenusPage({ company, run }) {
  // Shown at once from the last visit, then read again (6 Dec 2026).
  const menus = useLoad(() => api.menus(company), [company], { cache: `menus|${company}` })
  const switches = useLoad(() => api.switches(company), [company], { cache: `switches|${company}` })
  return (<>
    <PageHead caption={`${company} · people`} title="Menus and switches" />
    <div className="split even">
      <Loaded q={switches}>{(list) => <SwitchesCard key={JSON.stringify(list)} company={company} run={run} initial={inAppOrder(list)} reload={switches.reload} />}</Loaded>
      <Loaded q={menus}>{(list) => <MenusCard company={company} run={run} menus={list} reload={menus.reload} />}</Loaded>
    </div>
  </>)
}

function SwitchesCard({ company, run, initial, reload }) {
  const [list, setList] = useState(() => initial.map((s) => ({ ...s })))
  const [busy, setBusy] = useState(false)
  const dirty = JSON.stringify(list) !== JSON.stringify(initial)
  const set = (i, k, v) => setList(list.map((s, j) => (j === i ? { ...s, [k]: v } : s)))
  // Modules without a switch row yet can be added (all symbols of HSMobileOpsModule).
  const missing = Object.keys(MODULES).filter((m) => !list.some((s) => s.module === m))
  const [add, setAdd] = useState('')
  const save = async () => { setBusy(true); if (await run(() => api.saveSwitches(company, list), 'Module switches saved.')) reload(); setBusy(false) }
  return (
    <div className="card">
      <header><h2>Module switches</h2></header>
      <div className="pad">
        {list.map((s, i) => (
          <div key={s.module} className="swrow">
            <Switch on={!s.disabled} onChange={(v) => set(i, 'disabled', !v)} label={moduleLabel(s.module)} note={s.disabled ? 'Off' : 'On'} />
            {s.disabled && <div className="form two">
              <label>Only for app versions<input value={s.appVersions || ''} onChange={(e) => set(i, 'appVersions', e.target.value)} placeholder="Every version" /></label>
              <label>Message on the handheld<input value={s.message || ''} onChange={(e) => set(i, 'message', e.target.value)} placeholder="Off during year-end count" /></label>
            </div>}
          </div>
        ))}
        {!list.length && <p className="note">No switches.</p>}
        {missing.length > 0 && <div className="acts mt">
          <select value={add} onChange={(e) => setAdd(e.target.value)} aria-label="Module to add"><option value="">Add a module…</option>{missing.map((m) => <option key={m} value={m}>{moduleLabel(m)}</option>)}</select>
          <button className="btn" disabled={!add} onClick={() => { setList([...list, { module: add, disabled: true, appVersions: '', message: '' }]); setAdd('') }}>Add switch</button>
        </div>}
        <div className="acts mt2">
          <button className="btn p" onClick={save} disabled={busy || !dirty}>{busy ? 'Saving…' : 'Save switches'}</button>
          {dirty && <button className="btn" onClick={() => setList(initial.map((s) => ({ ...s })))} disabled={busy}>Undo changes</button>}
        </div>
      </div>
    </div>
  )
}

function MenusCard({ company, run, menus, reload }) {
  const [sel, setSel] = useState(menus[0]?.menuId ?? null)
  const [m, setM] = useState(null)
  const [busy, setBusy] = useState(false)
  const [ask, setAsk] = useState(null)
  const isNew = sel === ''
  useEffect(() => {
    if (sel === '') setM({ menuId: '', name: '', isDefault: false, lines: [] })
    else { const f = menus.find((x) => x.menuId === sel); setM(f ? { ...f, lines: (f.lines || []).map((l) => ({ ...l })) } : null) }
  }, [sel, menus])
  const others = menus.filter((x) => x.menuId !== m?.menuId)
  const setLine = (i, k, v) => setM({ ...m, lines: m.lines.map((l, j) => (j === i ? { ...l, [k]: v } : l)) })
  const move = (i, d) => { const ls = [...m.lines]; const [x] = ls.splice(i, 1); ls.splice(i + d, 0, x); setM({ ...m, lines: renumber(ls) }) }
  const remove = (i) => setM({ ...m, lines: renumber(m.lines.filter((_, j) => j !== i)) })
  const addLine = () => setM({ ...m, lines: renumber([...m.lines, { kind: 'Module', module: '', label: '', subMenuId: '' }]) })
  const ok = m && m.menuId.trim() && m.lines.every((l) => (l.kind === 'SubMenu' ? l.subMenuId : l.module))
  const save = async () => {
    setBusy(true)
    const body = { ...m, menuId: m.menuId.trim(), lines: renumber(m.lines) }
    const r = await run(() => api.saveMenu(company, body), `Menu ${body.menuId} saved.`)
    setBusy(false)
    if (r) { reload(); setSel(body.menuId) }
  }
  // Delete (user, 7 Dec 2026): the server refuses while a user, another menu or the default needs it.
  const del = () => setAsk({
    title: `Delete menu ${m.menuId}?`,
    text: 'It is removed for good. Users and other menus must not use it.',
    yes: 'Delete menu',
    no: 'Keep menu',
    run: async () => { const r = await run(() => api.deleteMenu(company, m.menuId), `Menu ${m.menuId} deleted.`); if (r) { setSel(null); reload() } },
  })
  return (
    <div className="card">
      <Confirm ask={ask} onClose={() => setAsk(null)} />
      <header>
        <h2>Menus</h2>
        <select value={sel ?? ''} onChange={(e) => setSel(e.target.value)} aria-label="Menu" className="hdrend">
          {sel === '' && <option value="">New menu</option>}
          {menus.map((x) => <option key={x.menuId} value={x.menuId}>{x.name || x.menuId}{x.isDefault ? ' (default)' : ''}</option>)}
        </select>
        <button className="btn sm" onClick={() => setSel('')}><Icon name="plus" size={16} /> New menu</button>
      </header>
      {!m ? <div className="empty">{menus.length ? 'Pick a menu.' : 'No menus yet.'}</div> : (
        <div className="pad">
          <div className="form two">
            <label>Menu ID<input value={m.menuId} onChange={(e) => setM({ ...m, menuId: e.target.value })} disabled={!isNew} maxLength={20} /></label>
            <label>Name<input value={m.name || ''} onChange={(e) => setM({ ...m, name: e.target.value })} maxLength={60} /></label>
          </div>
          <div className="mt"><Switch on={m.isDefault} onChange={(v) => setM({ ...m, isDefault: v })} label="Default menu" note="For users with no menu of their own. Only one menu is the default." /></div>
          <div className="caption mt">Lines</div>
          <div className="mlines">
            {m.lines.map((l, i) => (
              <div key={i} className="mline">
                <span className="code lnum">{i + 1}</span>
                <div className="form mlf">
                  <label>Kind<select value={l.kind || 'Module'} onChange={(e) => setLine(i, 'kind', e.target.value)}>{Object.entries(KINDS).map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select></label>
                  {(l.kind || 'Module') === 'Module'
                    ? <label>Module<select value={l.module || ''} onChange={(e) => setLine(i, 'module', e.target.value)}><option value="">Pick a module</option>{Object.keys(MODULES).map((k) => <option key={k} value={k}>{moduleLabel(k)}</option>)}{l.module && !MODULES[l.module] && <option value={l.module}>{l.module}</option>}</select></label>
                    : <label>Opens menu<select value={l.subMenuId || ''} onChange={(e) => setLine(i, 'subMenuId', e.target.value)}><option value="">Pick a menu</option>{others.map((x) => <option key={x.menuId} value={x.menuId}>{x.name || x.menuId}</option>)}{l.subMenuId && !others.some((x) => x.menuId === l.subMenuId) && <option value={l.subMenuId}>{l.subMenuId}</option>}</select></label>}
                  <label>Label<input value={l.label || ''} onChange={(e) => setLine(i, 'label', e.target.value)} placeholder="Optional" /></label>
                  {(l.kind || 'Module') === 'Module' && l.module === 'INVENTORY_COUNT' && <label>Count location<input value={l.countLocationId || ''} onChange={(e) => setLine(i, 'countLocationId', e.target.value)} /></label>}
                </div>
                <div className="acts mlacts">
                  <button className="btn sm icononly" disabled={i === 0} onClick={() => move(i, -1)} aria-label="Move up">▲</button>
                  <button className="btn sm icononly" disabled={i === m.lines.length - 1} onClick={() => move(i, 1)} aria-label="Move down">▼</button>
                  <button className="btn sm icononly d" onClick={() => remove(i)} aria-label="Remove line"><Icon name="x" size={16} /></button>
                </div>
              </div>
            ))}
            {!m.lines.length && <p className="note">No lines yet.</p>}
          </div>
          <div className="acts mt"><button className="btn" onClick={addLine}><Icon name="plus" size={16} /> Add line</button></div>
          <div className="acts mt2">
            <button className="btn p" onClick={save} disabled={busy || !ok}>{busy ? 'Saving…' : isNew ? 'Add menu' : 'Save menu'}</button>
            {isNew && <button className="btn" onClick={() => setSel(menus[0]?.menuId ?? null)} disabled={busy}>Cancel</button>}
            {!isNew && <><span className="grow" /><button className="btn d" onClick={del} disabled={busy}>Delete menu</button></>}
          </div>
        </div>
      )}
    </div>
  )
}
