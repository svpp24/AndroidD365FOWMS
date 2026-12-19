// Purchase orders, transfer orders, inventory adjustments, BOM journals and breakdowns (user, 14 Dec 2026: "screens in portal for po,
// to, adjustment and bom" -> view + create). The list is what handhelds and the portal asked the middleware to create
// (kept 30 days); New... sends a document through the same path as a handheld, under the user's own rights.
// Journals are made unposted; Post now needs "Can post journals" and Allow posting in D365FO's Inventory hub parameters.
import { Fragment, useMemo, useRef, useState } from 'react'
import { api } from '../api.js'
import { Chip, Confirm, Filters, Icon, Loaded, Modal, PageHead, Pill, usePages, Info } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when } from '../labels.js'

const KINDS = {
  po: { title: 'Purchase orders', one: 'purchase order', module: 'PO_CREATE', dateLabel: 'Delivery date' },
  to: { title: 'Transfer orders', one: 'transfer order', module: 'TO_CREATE', dateLabel: 'Ship date' },
  adjustment: { title: 'Inventory adjustments', one: 'inventory adjustment', module: 'INVENTORY_ADJUSTMENT', journal: true },
  bom: { title: 'BOM journals', one: 'BOM journal', module: 'BOM_JOURNAL', journal: true },
  // Phase 4: a carcass breakdown - a batch order on a breakdown formula, its picking list and report as finished unposted.
  breakdown: { title: 'Breakdowns', one: 'breakdown', module: 'BREAKDOWN', journal: true },
}
const STATE = { Saving: ['Being created', 'amber'], Created: ['Created', 'green'], Refused: ['Refused by D365FO', 'red'] }
const qty = (n) => (Number.isFinite(n) ? n.toLocaleString(undefined, { maximumFractionDigits: 4 }) : '')
const money = (n) => (Number.isFinite(n) ? n.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 }) : '')
const newKey = () => `portal-${(crypto.randomUUID?.() || `${Date.now()}${Math.random()}`).replace(/[^a-zA-Z0-9]/g, '')}`

function DocumentsPage({ kind, company, store, access, run }) {
  const k = KINDS[kind]
  const q = useLoad(() => api.documents(company, kind, store), [company, kind, store], { refreshMs: 30000 })
  const [filter, setFilter] = useState('all')
  const [open, setOpen] = useState(null)
  const [creating, setCreating] = useState(false)
  const paged = usePages(k.title.toLowerCase(), `${filter}|${store}`)
  return (<>
    <PageHead caption={`${company} · documents`} title={k.title}>
      <button className="btn" onClick={q.reload}><Icon name="sync" size={18} /> Refresh</button>
      <button className="btn p" onClick={() => setCreating(true)}><Icon name="plus" size={18} /> New {k.one}</button>
    </PageHead>
    <Loaded q={q}>{(all) => {
      const shown = filter === 'all' ? all : all.filter((d) => d.state === filter)
      const { rows, pager } = paged(shown)
      return (<>
        <Filters value={filter} onChange={setFilter} items={[['all', 'All', all.length], ...Object.entries(STATE).map(([s, [l]]) => [s, l, all.filter((d) => d.state === s).length])]} />
        <div className="card">
          <header><h2>Made by handhelds and the portal</h2><span className="note">The last 30 days</span></header>
          <div className="scroll"><table><thead><tr>
            <th>Number</th><th>State</th><th>{kind === 'to' ? 'From → to' : 'Warehouse'}</th>{kind === 'po' && <th>Vendor</th>}{kind === 'breakdown' && <th>Formula item</th>}
            <th className="num">Lines</th><th>By</th><th>When</th><th>{k.journal ? 'Note' : 'D365FO said'}</th>
          </tr></thead><tbody>
            {rows.map((d) => (
              <tr key={d.key} className="click" onClick={() => setOpen(d.key)} tabIndex={0} onKeyDown={(e) => { if (e.key === 'Enter') setOpen(d.key) }}>
                <td><b className="code iid">{d.number || '—'}</b></td>
                <td><Pill s={d.state} map={STATE} /></td>
                <td><Chip>{d.warehouse}</Chip>{d.toWarehouse && <> → <Chip>{d.toWarehouse}</Chip></>}</td>
                {kind === 'po' && <td className="code">{d.vendor || '—'}</td>}
                {kind === 'breakdown' && <td className="code">{d.item || '—'}</td>}
                <td className="num">{d.lines}</td>
                <td>{d.user || '—'}<div className="note">{d.from}</div></td>
                <td>{when(d.received)}</td>
                <td className={d.error ? 'errtext' : ''}>{d.error || d.note || '—'}</td>
              </tr>
            ))}
            {!shown.length && <tr><td colSpan={kind === 'po' || kind === 'breakdown' ? 8 : 7} className="empty">No {k.title.toLowerCase()} {filter === 'all' ? 'in the last 30 days' : 'in this state'}.</td></tr>}
          </tbody></table></div>
          {pager}
        </div>
      </>)
    }}</Loaded>
    {open && <DocumentDialog company={company} docKey={open} kind={kind} canPost={!!access?.canPost} run={run} onClose={() => { setOpen(null); q.reload() }} />}
    {creating && <CreateDialog company={company} kind={kind} store={store} onClose={(made) => { setCreating(false); q.reload(); if (made) setOpen(made) }} />}
  </>)
}

function DocumentDialog({ company, docKey, kind, canPost, run, onClose }) {
  const k = KINDS[kind]
  const q = useLoad(() => api.document(company, docKey), [company, docKey])
  const [ask, setAsk] = useState(null)
  return (
    <Modal wide title={`${k.title.replace(/s$/, '')} ${q.data?.document?.number || ''}`.trim()} onClose={onClose}
      actions={<button className="btn" onClick={onClose}>Close</button>}>
      <Loaded q={q}>{(x) => {
        const d = x.document, j = x.journal
        const postable = k.journal && d.state === 'Created' && j?.exists && !j.posted
        return (<>
          <dl className="facts">
            <div><dt>State</dt><dd><Pill s={d.state} map={STATE} />{j?.posted && <> <span className="st green">Posted {when(j.postedAt)}</span></>}{j && j.exists === false && <> <span className="st grey">No longer in D365FO</span></>}</dd></div>
            <div><dt>{kind === 'to' ? 'From → to' : 'Warehouse'}</dt><dd><Chip>{d.warehouse}</Chip>{d.toWarehouse && <> → <Chip>{d.toWarehouse}</Chip></>}</dd></div>
            {kind === 'po' && <div><dt>Vendor</dt><dd className="code">{d.vendor}</dd></div>}
            {kind === 'breakdown' && <div><dt>Formula item</dt><dd className="code">{d.item}</dd></div>}
            {(x.deliveryDate || x.shipDate) && <div><dt>{k.dateLabel}</dt><dd>{x.deliveryDate || x.shipDate}</dd></div>}
            <div><dt>By</dt><dd>{d.user} · {d.from}</dd></div>
            <div><dt>Asked</dt><dd>{when(d.received)}</dd></div>
            {d.note && <div><dt>Note</dt><dd>{d.note}</dd></div>}
          </dl>
          {d.error && <div className="err mb">D365FO said: {d.error}</div>}
          {d.state === 'Saving' && <div className="warn mb">D365FO has not answered yet. The middleware keeps trying; this page shows the number once D365FO has made it.</div>}
          {x.journalError && <div className="warn mb">{x.journalError}</div>}
          {kind === 'breakdown' && j?.lines?.length ? (<>
            <h3>Batch order lines in D365FO<Info label="Batch order lines">Posting posts the picking list and the report as finished journals. Ending the batch order and its costing are done in D365FO.</Info></h3>
            <div className="scroll"><table><thead><tr><th>Item</th><th className="num">In</th><th className="num">Out</th></tr></thead><tbody>
              {j.lines.map((l, i) => (
                <tr key={i}>
                  <td><b className="code iid">{l.itemId}</b> {l.itemName}<div className="note">{l.component ? 'Picking list (input)' : 'Report as finished (output)'}</div></td>
                  <td className="num">{l.component ? `${qty(-l.qty)} ${l.unit}` : ''}</td>
                  <td className="num">{l.component ? '' : `${qty(l.qty)} ${l.unit}`}</td>
                </tr>
              ))}
            </tbody></table></div>
          </>) : j?.lines?.length ? (<>
            <h3>Lines in D365FO<Info label="Lines in D365FO">Cost is D365FO's: stock taken out at the running average, stock added at the item's cost price, settled by inventory close.</Info></h3>
            <div className="scroll"><table><thead><tr><th>Item</th><th>Location</th><th className="num">Quantity</th><th className="num">Cost price</th><th className="num">Cost amount</th></tr></thead><tbody>
              {j.lines.map((l, i) => (
                <tr key={i}>
                  <td><b className="code iid">{l.itemId}</b> {l.itemName}{l.component && <div className="note">Component used</div>}{(l.batch || l.serial) && <div className="note">{[l.batch && `Batch ${l.batch}`, l.serial && `Serial ${l.serial}`].filter(Boolean).join(' · ')}</div>}</td>
                  <td>{l.location || '—'}</td>
                  <td className="num">{qty(l.qty)} {l.unit}</td>
                  <td className="num">{money(l.costPrice)}</td>
                  <td className="num">{money(l.costAmount)}</td>
                </tr>
              ))}
              <tr className="total"><td colSpan="4">{kind === 'bom' ? 'Value of what was made' : 'Total'}</td><td className="num"><b>{money(j.total)}</b></td></tr>
            </tbody></table></div>
          </>) : (<>
            <h3>Lines asked for</h3>
            <div className="scroll"><table><thead><tr><th>Item</th><th>Location</th><th className="num">Quantity</th></tr></thead><tbody>
              {x.lines.map((l, i) => <tr key={i}><td><b className="code iid">{l.itemId}</b> {l.itemName}{kind === 'bom' && l.qty < 0 && <div className="note">Component used</div>}</td><td>{l.location || '—'}</td><td className="num">{qty(l.qty)} {l.unit}</td></tr>)}
            </tbody></table></div>
          </>)}
          {postable && (
            <div className="acts mt">
              {canPost
                ? <button className="btn p" onClick={() => setAsk({
                  title: `Post ${d.number}?`, danger: false, yes: 'Post now', no: 'Not now',
                  text: kind === 'breakdown' ? 'The input is taken out of stock and the products weighed out are added. Posting can\'t be undone.' : kind === 'bom' ? 'The components are taken out of stock and the made items added, at D365FO\'s cost. Posting can\'t be undone.' : 'The stock is added and taken out at D365FO\'s cost. Posting can\'t be undone.',
                  run: async () => { if (await run(() => api.postDocument(company, docKey), `${d.number} posted.`)) q.reload() },
                })}>Post now</button>
                : <span className="note">A user with "Can post journals" posts this journal.</span>}
            </div>
          )}
          <Confirm ask={ask} onClose={() => setAsk(null)} />
        </>)
      }}</Loaded>
    </Modal>
  )
}

/** An item search: type, pick from the store's items (the middleware's item copy). */
function ItemSearch({ company, store, onPick, label = 'Add an item' }) {
  const [text, setText] = useState('')
  const q = useLoad(() => (text.trim().length >= 2 && store ? api.searchItems(company, store, text.trim()) : Promise.resolve([])), [company, store, text])
  return (
    <div className="field full">
      <span className="flabel">{label}</span>
      <input value={text} placeholder={store ? 'Item number or name' : 'Choose the warehouse first'} disabled={!store} onChange={(e) => setText(e.target.value)} />
      {text.trim().length >= 2 && (
        <div className="picklist docpick">
          {(q.data || []).slice(0, 20).map((i) => <button key={i.itemId} type="button" onClick={() => { onPick(i); setText('') }}><b className="code iid">{i.itemId}</b> {i.name}</button>)}
          {q.data && !q.data.length && <div className="note">No item matches.</div>}
          {q.error && <div className="err">{q.error.message}</div>}
        </div>
      )}
    </div>
  )
}

function CreateDialog({ company, kind, store, onClose }) {
  const k = KINDS[kind]
  const key = useRef(newKey())
  const whs = useLoad(() => api.documentPick(company, 'warehouses'), [company])
  const vendors = useLoad(() => (kind === 'po' ? api.documentPick(company, 'vendors') : Promise.resolve([])), [company, kind])
  const mine = (whs.data || []).filter((w) => w.mine)
  const [wh, setWh] = useState(store || '')
  const warehouse = wh || (mine.length === 1 ? mine[0].id : '')
  const [to, setTo] = useState('')
  const [vendor, setVendor] = useState('')
  const [date, setDate] = useState('')
  const [note, setNote] = useState('')
  const [lines, setLines] = useState([])
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [result, setResult] = useState(null)
  const locs = useLoad(() => (k.journal && warehouse ? api.locations(company, warehouse).catch(() => []) : Promise.resolve([])), [company, warehouse, k.journal])
  const boms = useLoad(() => (kind === 'bom' && warehouse ? api.documentPick(company, 'boms', { warehouse }) : Promise.resolve([])), [company, kind, warehouse])
  const formulas = useLoad(() => (kind === 'breakdown' && warehouse ? api.documentPick(company, 'breakdowns', { warehouse }) : Promise.resolve([])), [company, kind, warehouse])
  const [formulaId, setFormulaId] = useState('')
  const [inputQty, setInputQty] = useState('')
  const [outs, setOuts] = useState({})
  const formula = (formulas.data || []).find((f) => f.itemId === formulaId)
  // Each product out: what was typed, else the formula's share of the weight in (to be weighed and corrected).
  const planned = (o) => Math.round((Number(inputQty) || 0) * o.perInput * 1000) / 1000
  const outQty = (o) => (outs[o.itemId] !== undefined ? outs[o.itemId] : (Number(inputQty) > 0 ? String(planned(o)) : ''))
  const totalOut = formula ? formula.outputs.reduce((t, o) => t + (Number(outQty(o)) || 0), 0) : 0
  const whName = useMemo(() => Object.fromEntries((whs.data || []).map((w) => [w.id, w.name])), [whs.data])
  const vendorName = useMemo(() => Object.fromEntries((vendors.data || []).map((v) => [v.id, v.name])), [vendors.data])

  const add = async (item) => {
    if (lines.some((l) => l.itemId === item.itemId && !l.locationId)) return
    const units = await api.documentPick(company, 'units', { item: item.itemId }).catch(() => null)
    setLines((ls) => [...ls, { itemId: item.itemId, name: item.name, qty: '', sign: 1, locationId: '', unit: units?.inventoryUnit || '', components: item.components }])
  }
  // A finished item made from ingredients chosen here, not from a BOM (user, 15 Dec 2026).
  const addOwn = async (item) => {
    const units = await api.documentPick(company, 'units', { item: item.itemId }).catch(() => null)
    setLines((ls) => [...ls, { itemId: item.itemId, name: item.name, qty: '', sign: 1, locationId: '', unit: units?.inventoryUnit || '', own: true, parts: [] }])
  }
  const addPart = async (i, item) => {
    const units = await api.documentPick(company, 'units', { item: item.itemId }).catch(() => null)
    setLines((ls) => ls.map((l, n) => (n === i ? { ...l, parts: [...l.parts, { itemId: item.itemId, name: item.name, qty: '', locationId: '', unit: units?.inventoryUnit || '' }] } : l)))
  }
  const setPart = (i, m, patch) => setLines((ls) => ls.map((l, n) => (n === i ? { ...l, parts: patch ? l.parts.map((p, x) => (x === m ? { ...p, ...patch } : p)) : l.parts.filter((_, x) => x !== m) } : l)))
  const set = (i, patch) => setLines((ls) => ls.map((l, n) => (n === i ? { ...l, ...patch } : l)))
  const body = () => (kind === 'breakdown' ? {
    kind, key: key.current, warehouseId: warehouse, note, itemId: formulaId,
    lines: [{ itemId: formula.inputItemId, qty: Number(inputQty) || 0 },
      ...formula.outputs.filter((o) => Number(outQty(o)) > 0).map((o) => ({ itemId: o.itemId, qty: Number(outQty(o)) }))],
  } : {
    kind, key: key.current, warehouseId: warehouse, toWarehouseId: to, vendorAccount: vendor, date, note,
    lines: lines.flatMap((l) => [{ itemId: l.itemId, qty: (Number(l.qty) || 0) * (kind === 'adjustment' ? l.sign : 1), locationId: l.locationId },
      // Its own ingredients follow it, below 0.
      ...(l.parts || []).map((p) => ({ itemId: p.itemId, qty: -(Number(p.qty) || 0), locationId: p.locationId }))]),
  })
  const send = async () => {
    setBusy(true); setError('')
    try {
      // "Being created": the same document is asked for again (same key) until D365FO has answered - never a second one.
      let r = await api.createDocument(company, body())
      for (let n = 0; r.state === 'Saving' && n < 20; n++) { await new Promise((ok) => setTimeout(ok, 3000)); r = await api.createDocument(company, body()) }
      setResult(r)
    } catch (e) { setError(e.message) } finally { setBusy(false) }
  }
  const missing = !warehouse ? 'Choose the warehouse.' : kind === 'breakdown'
    ? (!formula ? 'Choose what is broken down.' : !(Number(inputQty) > 0) ? `Enter the weight of ${formula.inputItemId} going in.`
      : formula.outputs.some((o) => Number(outQty(o)) < 0) ? 'A product out cannot be below 0.'
        : !formula.outputs.some((o) => Number(outQty(o)) > 0) ? 'Enter at least one product coming out.' : '')
    : kind === 'to' && !to ? 'Choose where it goes.' : kind === 'po' && !vendor ? 'Choose the vendor.'
    : !lines.length ? 'Add at least one line.' : lines.some((l) => !(Number(l.qty) > 0)) ? 'Enter a quantity above 0 on every line.'
      : lines.some((l) => l.own && !l.parts.length) ? `Add the ingredients of ${lines.find((l) => l.own && !l.parts.length).itemId}.`
        : lines.some((l) => l.parts?.some((p) => !(Number(p.qty) > 0))) ? 'Enter a quantity above 0 for every ingredient.'
          : lines.some((l) => l.parts?.some((p) => p.itemId === l.itemId)) ? 'An item can\'t be an ingredient of itself.' : ''

  if (result) {
    const ok = result.state === 'Created'
    return (
      <Modal title={ok ? `${result.number} created` : result.state === 'Saving' ? 'Still being created' : 'D365FO refused it'} onClose={() => onClose(result.key)}
        actions={<button className="btn p" onClick={() => onClose(result.key)}>{ok ? 'Open it' : 'Close'}</button>}>
        {ok ? <p className="mtext">{result.message || `D365FO made ${result.number}.`}{k.journal ? ' It is not posted: a user with "Can post journals" posts it.' : ''}</p>
          : result.state === 'Saving' ? <div className="warn">D365FO has not answered yet. It is saved and the middleware keeps trying; the list shows the number when D365FO has made it.</div>
            : <div className="err">{result.message || result.errorCode}</div>}
      </Modal>
    )
  }
  return (
    <Modal wide title={`New ${k.one}`} onClose={() => onClose(null)} busy={busy}
      actions={<>
        <button className="btn" onClick={() => onClose(null)} disabled={busy}>Cancel</button>
        <button className="btn p" onClick={send} disabled={busy || !!missing}>{busy ? 'Creating…' : `Create ${k.one}`}</button>
      </>}>
      {error && <div className="err mb">{error}</div>}
      <div className="form mb">
        <label>{kind === 'to' ? 'Ship from' : 'Warehouse'}
          <select value={warehouse} onChange={(e) => { setWh(e.target.value); setLines([]) }}>
            <option value="">Choose…</option>
            {mine.map((w) => <option key={w.id} value={w.id}>{w.id}</option>)}
          </select>
          {/* The name under the box, never cut inside it. */}
          {whName[warehouse] && <span className="note">{whName[warehouse]}</span>}
        </label>
        {kind === 'to' && (
          <label>Ship to
            <select value={to} onChange={(e) => setTo(e.target.value)}>
              <option value="">Choose…</option>
              {(whs.data || []).filter((w) => w.id !== warehouse).map((w) => <option key={w.id} value={w.id}>{w.id}</option>)}
            </select>
            {whName[to] && <span className="note">{whName[to]}</span>}
          </label>
        )}
        {kind === 'po' && (
          <label>Vendor
            <input list="doc-vendors" value={vendor} placeholder="Vendor account" onChange={(e) => setVendor(e.target.value.trim())} />
            <datalist id="doc-vendors">{(vendors.data || []).map((v) => <option key={v.id} value={v.id}>{v.name}</option>)}</datalist>
            {vendor && <span className="note">{vendorName[vendor] || 'Not a vendor in the middleware\'s copy'}</span>}
          </label>
        )}
        {k.dateLabel && <label><span>{k.dateLabel}<Info label={k.dateLabel}>Blank: D365FO's default.</Info></span><input type="date" value={date} onChange={(e) => setDate(e.target.value)} /></label>}
        {k.journal && <label>Note<input value={note} maxLength={60} placeholder="Why (shown on the journal)" onChange={(e) => setNote(e.target.value)} /></label>}
      </div>
      {(whs.error || vendors.error || boms.error || formulas.error) && <div className="err mb">{(whs.error || vendors.error || boms.error || formulas.error).message}</div>}

      {kind === 'breakdown' ? (<>
        <div className="form mb">
          <label className="full"><span>What is broken down<Info label="What is broken down">D365FO makes a batch order on the formula, starts it and leaves its picking list and report as finished journals unposted. Weights are in each item's inventory unit.</Info></span>
            <select value={formulaId} disabled={!warehouse} onChange={(e) => { setFormulaId(e.target.value); setOuts({}) }}>
              <option value="">{!warehouse ? 'Choose the warehouse first' : formulas.data === undefined ? 'Loading formulas…' : formulas.data.length ? 'Choose a breakdown formula…' : 'No approved, active breakdown formula'}</option>
              {(formulas.data || []).map((f) => <option key={f.itemId} value={f.itemId}>{f.bomId} · {f.name}</option>)}
            </select>
            {formula && <span className="note">{formula.itemId} · uses {formula.inputItemId} {formula.inputName}</span>}
          </label>
          {formula && (
            <label>Weight in ({formula.inputItemId})
              <span><input className="qty" type="number" min="0" step="any" value={inputQty} onChange={(e) => setInputQty(e.target.value)} /> {formula.inputUnit}</span>
            </label>
          )}
        </div>
        {formula && (<>
          <div className="scroll"><table><thead><tr><th>Product out</th><th className="num">Planned</th><th className="num">Weighed</th></tr></thead><tbody>
            {formula.outputs.map((o) => (
              <tr key={o.itemId}>
                <td><b className="code iid">{o.itemId}</b> {o.name}<div className="note">{o.kind === 'By' ? 'By-product' : 'Co-product'} · {qty(o.perInput * 100)}% of the weight in</div></td>
                <td className="num">{qty(planned(o))} {o.unit}</td>
                <td className="num"><input className="qty" type="number" min="0" step="any" value={outQty(o)} onChange={(e) => setOuts((m) => ({ ...m, [o.itemId]: e.target.value }))} aria-label={`Weight of ${o.itemId}`} /> {o.unit}</td>
              </tr>
            ))}
            <tr className="total"><td>Out in total</td><td /><td className="num"><b>{qty(totalOut)}</b> of {qty(Number(inputQty) || 0)} in</td></tr>
          </tbody></table></div>
          {Number(inputQty) > 0 && Math.abs(totalOut - Number(inputQty)) > 0.0005 && <div className="warn mt">{totalOut < Number(inputQty) ? `${qty(Number(inputQty) - totalOut)} less comes out than goes in.` : `${qty(totalOut - Number(inputQty))} more comes out than goes in.`} Check the weights; you can still create it.</div>}
        </>)}
        {missing && <div className="warn mt">{missing}</div>}
      </>) : kind === 'bom' ? (
        <div className="form mb">
          <label className="full">Add a kit to assemble
            <select value="" disabled={!warehouse} onChange={(e) => { const b = (boms.data || []).find((x) => x.itemId === e.target.value); if (b) add({ itemId: b.itemId, name: b.name, components: b.components }) }}>
              <option value="">{!warehouse ? 'Choose the warehouse first' : boms.data === undefined ? 'Loading kits…' : boms.data.length ? 'Choose a kit…' : 'No item has an approved, active BOM or formula here'}</option>
              {(boms.data || []).map((b) => <option key={b.itemId} value={b.itemId}>{b.itemId} · {b.name}</option>)}
            </select>
          </label>
          <ItemSearch company={company} store={warehouse} onPick={addOwn} label="Or make any item from ingredients you choose" />
        </div>
      ) : <div className="form mb"><ItemSearch company={company} store={warehouse} onPick={add} /></div>}

      {kind !== 'breakdown' && (<>
      <div className="scroll"><table><thead><tr>
        <th>Item</th>{kind === 'adjustment' && <th>Add or remove</th>}<th className="num">Quantity<Info label="Quantity">{k.journal ? 'Quantities are in the item\'s inventory unit; D365FO sets the cost.' : 'Quantities are in the item\'s default unit for the order; D365FO sets the prices.'}</Info></th>{k.journal && <th>Location</th>}<th />
      </tr></thead><tbody>
        {lines.map((l, i) => (
          <Fragment key={i}>
          <tr>
            <td><b className="code iid">{l.itemId}</b> {l.name}</td>
            {kind === 'adjustment' && (
              <td><div className="seg inrow" role="group">
                <button type="button" className={l.sign > 0 ? 'on' : ''} aria-pressed={l.sign > 0} onClick={() => set(i, { sign: 1 })}>Add stock</button>
                <button type="button" className={l.sign < 0 ? 'on' : ''} aria-pressed={l.sign < 0} onClick={() => set(i, { sign: -1 })}>Remove stock</button>
              </div></td>
            )}
            <td className="num"><input className="qty" type="number" min="0" step="any" value={l.qty} onChange={(e) => set(i, { qty: e.target.value })} aria-label={`Quantity of ${l.itemId}`} /> {l.unit}</td>
            {k.journal && (
              <td><select value={l.locationId} onChange={(e) => set(i, { locationId: e.target.value })} aria-label={`Location of ${l.itemId}`}>
                <option value="">Default</option>
                {(locs.data || []).map((x) => <option key={x} value={x}>{x}</option>)}
              </select></td>
            )}
            <td><button className="btn sm icononly" onClick={() => setLines((ls) => ls.filter((_, n) => n !== i))} aria-label={`Remove ${l.itemId}`}><Icon name="trash" size={16} /></button></td>
          </tr>
          {/* The finished item's ingredients, for the quantity made (one until it is typed). */}
          {l.components?.map((c, n) => (
            <tr key={`c${n}`} className="ingredient">
              <td><b className="code iid">{c.itemId}</b> {c.name}<div className="note">Ingredient</div></td>
              <td className="num">{qty(c.qty * (Number(l.qty) || 1))} {c.unit}{!(Number(l.qty) > 0) && <div className="note">for one</div>}</td>
              <td colSpan="2" />
            </tr>
          ))}
          {l.parts?.map((p, m) => (
            <tr key={`p${m}`} className="ingredient">
              <td><b className="code iid">{p.itemId}</b> {p.name}<div className="note">Ingredient</div></td>
              <td className="num"><input className="qty" type="number" min="0" step="any" value={p.qty} onChange={(e) => setPart(i, m, { qty: e.target.value })} aria-label={`Quantity of ingredient ${p.itemId}`} /> {p.unit}</td>
              <td><select value={p.locationId} onChange={(e) => setPart(i, m, { locationId: e.target.value })} aria-label={`Location of ingredient ${p.itemId}`}>
                <option value="">Default</option>
                {(locs.data || []).map((x) => <option key={x} value={x}>{x}</option>)}
              </select></td>
              <td><button className="btn sm icononly" onClick={() => setPart(i, m, null)} aria-label={`Remove ingredient ${p.itemId}`}><Icon name="trash" size={16} /></button></td>
            </tr>
          ))}
          {l.own && <tr className="ingredient"><td colSpan="4"><ItemSearch company={company} store={warehouse} onPick={(it) => addPart(i, it)} label={`Add an ingredient of ${l.itemId} (what is used in all, not for one)`} /></td></tr>}
          </Fragment>
        ))}
        {!lines.length && <tr><td colSpan="5" className="empty">No lines yet.</td></tr>}
      </tbody></table></div>
      {missing && <div className="warn mt">{missing}</div>}
      </>)}
    </Modal>
  )
}

export const PurchaseOrdersPage = (p) => <DocumentsPage kind="po" {...p} />
export const TransferOrdersPage = (p) => <DocumentsPage kind="to" {...p} />
export const AdjustmentsPage = (p) => <DocumentsPage kind="adjustment" {...p} />
export const BomJournalsPage = (p) => <DocumentsPage kind="bom" {...p} />
export const BreakdownsPage = (p) => <DocumentsPage kind="breakdown" {...p} />
