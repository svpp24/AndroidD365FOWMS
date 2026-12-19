import { useState } from 'react'
import { api } from '../api.js'
import { CountTable, Filters, Icon, Info, Loaded, Modal, Tiles } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { money } from '../labels.js'

/**
 * Overview (counting plan phase 3, 18 Dec 2026): how accurate the stock is and where differences come from, from the
 * results history's daily totals. The status tiles and the list of open counts moved to Counts.
 */
const WEEKS = [['4', '4 weeks'], ['8', '8 weeks'], ['12', '12 weeks']]
const FAIR = 'Wall-to-wall counts only'
const ALL = 'All counts'
const pct = (n) => (n === null || n === undefined ? null : `${n}%`)
const day = (w) => new Date(`${w}T00:00:00Z`).toLocaleDateString(undefined, { day: 'numeric', month: 'short', timeZone: 'UTC' })
const NotEnough = () => <span className="note">not enough counted</span>

export function Overview({ counts, go, company, access, store, isAdmin }) {
  const [weeks, setWeeks] = useState('4')
  const [open, setOpen] = useState(null)
  const q = useLoad(() => api.overview(company, { store, weeks }), [company, store, weeks], { keep: true })
  const stores = store ? `store ${store}` : access.stores?.includes('*') ? 'all stores' : `your stores: ${(access.stores || []).join(', ') || 'none'}`
  const list = counts.data || []
  const need = list.reduce((n, c) => n + (c.undecidedLines || 0), 0)
  const counting = list.filter((c) => c.state === 'Counting').length
  return (<>
    <div className="pagehead"><div className="ph"><div className="titleline"><h1>Overview</h1><span className="date">{new Date().toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long' })}</span></div>
      <div className="caption">{company} · {stores}</div></div>
      <div className="acts phacts"><Filters items={WEEKS} value={weeks} onChange={setWeeks} /></div></div>
    <Loaded q={q}>{(o) => (<>
      <Tiles items={[]}>
        <div className="tile kpi"><span className="tbody"><span>Stock accuracy this week</span>
          <b>{pct(o.tiles.accuracy) ?? <NotEnough />}</b>
          <span className="note">{o.tiles.accuracyLines} items counted wall-to-wall{o.tiles.accuracyBefore !== null && ` · 4-week average ${o.tiles.accuracyBefore}%`}</span></span></div>
        <div className="tile kpi"><span className="tbody"><span>Value of differences this week</span>
          <b>{money(o.tiles.differenceValue)}</b>
          <span className="note">{o.tiles.differencePct !== null ? `${o.tiles.differencePct}% of the value counted` : 'Nothing counted yet'}{o.tiles.differenceBefore !== null && ` · 4-week average ${money(o.tiles.differenceBefore)}`}</span></span></div>
        <button className="tile kpi teal" onClick={() => go('counts')}><span className="tbody"><span>Counting now</span><b>{counting}</b></span></button>
        <button className="tile kpi amber" onClick={() => go('queue', { tab: 'ToReview' })}><span className="tbody"><span>Items that need you</span><b>{need}</b><span className="note">Differences nobody has decided yet</span></span></button>
      </Tiles>
      <div className="graphs">
        <Graph title="Stock accuracy by week" used={FAIR} about={`Items with no difference the first time they were counted. Under ${o.enough} items in a week: not enough counted.`}
          table={store ? [['Week', store, 'Items', 'All your stores', 'Items'], ...o.accuracy.map((w) => [day(w.week), pct(w.accuracy) ?? 'not enough counted', w.lines, pct(w.allAccuracy) ?? 'not enough counted', w.allLines])]
            : [['Week', 'Accuracy', 'Items'], ...o.accuracy.map((w) => [day(w.week), pct(w.accuracy) ?? 'not enough counted', w.lines])]}>
          <div className="bars cols">{o.accuracy.map((w) => (
            <div key={w.week} className="col">
              <div className="pair">
                <Bar v={w.accuracy} max={100} label={pct(w.accuracy)} cls="a" title={`${store || 'Selected'}: ${pct(w.accuracy) ?? 'not enough counted'}`} />
                {store && <Bar v={w.allAccuracy} max={100} label={pct(w.allAccuracy)} cls="b" title={`All your stores: ${pct(w.allAccuracy) ?? 'not enough counted'}`} />}
              </div>
              <span className="note">{day(w.week)}</span>
            </div>))}
          </div>
          {store && <Legend items={[['a', store], ['b', 'All your stores']]} />}
        </Graph>
        <Graph title="Value of differences by likely cause" used={ALL} about="Open a cause for its differences."
          table={[['Likely cause', 'Lines', 'Value'], ...o.byCause.map((c) => [c.cause, c.lines, money(c.value)])]}>
          {o.byCause.length === 0 ? <p className="note pad">No differences in these weeks.</p>
            : <div className="bars rows">{o.byCause.map((c) => (
              <button key={c.cause} className="row" onClick={() => setOpen(c.cause)}>
                <span className="lbl">{c.cause}<span className="note"> · {c.lines} {c.lines === 1 ? 'line' : 'lines'}</span></span>
                <HBar v={c.value} max={o.byCause[0].value} label={money(c.value)} cls="c" />
              </button>))}</div>}
        </Graph>
        <Graph title="Found more or less than D365FO, by week" used={ALL} about="Short is stock D365FO has that was not found; over is stock found that D365FO does not have."
          table={[['Week', 'Over', 'Lines over', 'Short', 'Lines short', 'Net'], ...o.overShort.map((w) => [day(w.week), money(w.over), w.overLines, money(w.short), w.shortLines, money(w.over - w.short)])]}>
          <OverShort weeks={o.overShort} />
          <Legend items={[['o', 'Over'], ['s', 'Short']]} />
        </Graph>
        {isAdmin && <Graph title="Value of differences per 100 lines, by store" used={FAIR} about="By store code, whatever the store's size. Portal admins only."
          table={[['Store', 'Lines', 'Value per 100 lines'], ...o.perStore.map((s) => [s.store, s.lines, s.per100 === null ? 'not enough counted' : money(s.per100)])]}>
          {o.perStore.length === 0 ? <p className="note pad">No wall-to-wall counts in these weeks.</p>
            : <div className="bars rows">{o.perStore.map((s) => (
              <div key={s.store} className="row"><span className="lbl">{s.store}<span className="note"> · {s.lines} lines</span></span>
                {s.per100 === null ? <NotEnough /> : <HBar v={s.per100} max={Math.max(...o.perStore.map((x) => x.per100 || 0)) || 1} label={money(s.per100)} cls="a" />}</div>))}</div>}
        </Graph>}
        <Graph title="Share of lines with a difference, by store and category" used={FAIR}
          table={[['Store', 'Category', 'Lines', 'With a difference'], ...o.byCategory.map((c) => [c.store, c.category, c.lines, pct(c.share) ?? 'not enough counted'])]}>
          {o.byCategory.length === 0 ? <p className="note pad">No wall-to-wall counts in these weeks.</p>
            : <div className="bars rows">{o.byCategory.map((c) => (
              <div key={`${c.store}|${c.category}`} className="row"><span className="lbl">{c.store} · {c.category}<span className="note"> · {c.lines} lines</span></span>
                {c.share === null ? <NotEnough /> : <HBar v={c.share} max={100} label={pct(c.share)} cls="s" />}</div>))}</div>}
        </Graph>
        <div className="card graph"><header><h2>Items with repeated differences<Info label="Items with repeated differences">Different in 2 or more counts in the last 12 weeks.</Info></h2></header>
          {o.repeated.length === 0 ? <p className="note pad">None yet.</p>
            : <div className="scroll"><table><thead><tr><th>Store</th><th>Item</th><th>Category</th><th className="num">Counts</th><th className="num">Different</th><th className="num">Value</th></tr></thead>
              <tbody>{o.repeated.map((r) => <tr key={`${r.store}|${r.itemId}`}><td className="nowrap">{r.store}</td><td><span className="iid">{r.itemId}</span></td><td>{r.category}</td><td className="num">{r.counts}</td><td className="num">{r.different}</td><td className="num">{money(r.value)}</td></tr>)}</tbody></table></div>}
        </div>
      </div>
      <p className="note pad">Chosen counts: {o.apart[0].lines} items, accuracy {pct(o.apart[0].accuracy) ?? 'not enough counted'}, differences {money(o.apart[0].value)}.
        {' '}Hazard counts: {o.apart[1].lines} items, accuracy {pct(o.apart[1].accuracy) ?? 'not enough counted'}, differences {money(o.apart[1].value)}.
<Info label="Chosen and hazard counts">They pick items on purpose, so they are kept out of the accuracy figures. Values are in the company's currency; graphs are updated when a count is posted.</Info></p>
      {open && <Differences company={company} store={store} weeks={weeks} cause={open} onClose={() => setOpen(null)} go={go} />}
    </>)}</Loaded>
  </>)
}

function Graph({ title, used, about, table, children }) {
  const [asTable, setAsTable] = useState(false)
  return (<div className="card graph">
    <header><h2>{title}{about && <Info label={title}>{about}</Info>}</h2><span className="chip">{used}</span><span className="grow" />
      <button className="btn sm" onClick={() => setAsTable(!asTable)}>{asTable ? 'Show graph' : 'Show table'}</button></header>
    {asTable
      ? <div className="scroll"><table><thead><tr>{table[0].map((h, i) => <th key={i} className={i ? 'num' : ''}>{h}</th>)}</tr></thead>
        <tbody>{table.slice(1).map((r, j) => <tr key={j}>{r.map((x, i) => <td key={i} className={i ? 'num' : ''}>{x}</td>)}</tr>)}</tbody></table></div>
      : <div className="pad">{children}</div>}
  </div>)
}

const Bar = ({ v, max, label, cls, title }) => (
  <div className="vbar" title={title}>
    {v === null || v === undefined ? <span className="note na">—</span>
      : <><span className="v">{label}</span><span className={`fill ${cls}`} style={{ height: `${Math.max(2, (100 * v) / max)}%` }} /></>}
  </div>)

const HBar = ({ v, max, label, cls }) => (
  <span className="hbar"><span className={`fill ${cls}`} style={{ width: `calc((100% - 90px) * ${Math.max(0.01, Math.min(1, v / (max || 1)))})` }} /><span className="v">{label}</span></span>)

const Legend = ({ items }) => <div className="legend">{items.map(([c, l]) => <span key={c}><i className={`fill ${c}`} />{l}</span>)}</div>

function OverShort({ weeks }) {
  const max = Math.max(1, ...weeks.map((w) => Math.max(w.over, w.short)))
  return (<div className="bars cols diverge">{weeks.map((w) => (
    <div key={w.week} className="col" title={`Over ${money(w.over)} · short ${money(w.short)}`}>
      <div className="up">{w.over > 0 && <><span className="v">{money(w.over)}</span><span className="fill o" style={{ height: `${(100 * w.over) / max}%` }} /></>}</div>
      <div className="down">{w.short > 0 && <><span className="fill s" style={{ height: `${(100 * w.short) / max}%` }} /><span className="v">{money(w.short)}</span></>}</div>
      <span className="note">{day(w.week)}</span>
    </div>))}</div>)
}

/** A cause's differences in the weeks shown, the largest value first (opened from its bar). */
function Differences({ company, store, weeks, cause, onClose, go }) {
  const q = useLoad(() => api.overviewDifferences(company, { store, weeks, cause }), [company, store, weeks, cause])
  return (<Modal title={cause} onClose={onClose} wide>
    <Loaded q={q}>{(rows) => rows.length === 0 ? <p className="note">None.</p> : (
      <div className="scroll"><table><thead><tr><th>Count</th><th>Posted</th><th>Item</th><th>Location</th><th className="num">Counted</th><th className="num">On-hand</th><th className="num">Difference</th><th className="num">Value</th></tr></thead>
        <tbody>{rows.map((r, i) => <tr key={i}>
          <td className="nowrap"><a onClick={() => { onClose(); go('count', { id: r.countId }) }}>{r.countId}</a></td><td className="nowrap">{r.day}</td><td><span className="iid">{r.itemId}</span><div className="note">{r.category}</div></td><td>{r.location}</td>
          <td className="num">{r.counted}</td><td className="num">{r.onHand}</td><td className={`num ${r.difference < 0 ? 'diff' : 'pos'}`}>{r.difference}</td><td className="num">{money(r.value)}</td></tr>)}</tbody></table>
        {rows.length === 500 && <p className="note">The 500 largest.</p>}</div>)}</Loaded>
  </Modal>)
}

/** The six status tiles, moved here from Overview (counting plan phase 3: nothing is lost). */
function StatusTiles({ list, go }) {
  const n = (...s) => list.filter((c) => s.includes(c.state)).length
  return (<Tiles items={[
    ['Counting now', n('Counting'), 'teal', () => go('queue', { tab: 'Counting' }), 'count'],
    ['To review', n('ToReview'), 'amber', () => go('queue', { tab: 'ToReview' }), 'review'],
    ['Waiting for recounts', n('WaitingForRecounts'), 'violet', () => go('queue', { tab: 'WaitingForRecounts' }), 'redo'],
    ['Ready for journal', n('Accepted'), 'navy', () => go('queue', { tab: 'Accepted' }), 'check'],
    ['Journals created', n('JournalCreated', 'JournalWaiting'), 'navy', undefined, 'journal'],
    ['Posted', n('Posted'), 'green', undefined, 'book'],
  ]} />)
}

export function CountsPage({ counts, go }) {
  const [closed, setClosed] = useState(true)
  return (<><h1>Counts</h1>
    <Loaded q={counts}>{(list) => {
      const shown = list.filter((c) => closed || !['Posted', 'Cancelled'].includes(c.state))
      return (<>
        <StatusTiles list={list} go={go} />
        <div className="card"><header><h2>All counts</h2>
          <label className="note"><input type="checkbox" checked={closed} onChange={(e) => setClosed(e.target.checked)} /> Show posted and cancelled</label>
          <span className="grow" /><button className="btn o" onClick={() => go('new')}>New count<Icon name="plus" size={16} /></button></header>
          <CountTable counts={shown} go={go} /></div>
      </>)
    }}</Loaded></>)
}
