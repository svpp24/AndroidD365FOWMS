import { useEffect, useRef, useState } from 'react'
import { money } from './labels.js'

/**
 * The Overview's charts (user, 19 Dec 2026: gallery numbers 1, 2, 3, 8 and 9; mock docs/mocks/overview-graph-gallery.html).
 * Plain SVG, drawn at the card's own width so text keeps its size. Pointing at or tapping a part shows its figures; every
 * chart also has a table (Graph's "Show table"), which is what keyboard and screen-reader users get.
 */
const NONE = 'not enough counted'
const has = (n) => n !== null && n !== undefined
const pct = (n) => (has(n) ? `${n}%` : NONE)
const short = (n) => (Math.abs(n) >= 10000 ? n.toLocaleString(undefined, { notation: 'compact' }) : n.toLocaleString())

/** Measures its width, draws with it, and shows the tip of whatever is pointed at (an element with data-tip). */
function Plot({ label, children }) {
  const box = useRef(null)
  const [w, setW] = useState(0)
  const [tip, setTip] = useState(null)
  useEffect(() => {
    const el = box.current
    const see = () => setW(Math.floor(el.clientWidth))
    see()
    const ro = new ResizeObserver(see)
    ro.observe(el)
    return () => ro.disconnect()
  }, [])
  const point = (e) => {
    const t = e.target.closest?.('[data-tip]')
    setTip(t ? { text: t.getAttribute('data-tip'), x: e.clientX, y: e.clientY } : null)
  }
  const { h, body } = w > 0 ? children(w) : { h: 200, body: null }
  return (<div className="plot" ref={box} onPointerMove={point} onPointerDown={point} onPointerLeave={() => setTip(null)}>
    <svg viewBox={`0 0 ${w || 1} ${h}`} height={h} role="img" aria-label={label}>{body}</svg>
    {tip && <div className="ptip" style={{ left: Math.max(8, Math.min(tip.x + 14, window.innerWidth - 268)), ...(tip.y > 170 ? { bottom: window.innerHeight - tip.y + 12 } : { top: tip.y + 18 }) }}>{tip.text}</div>}
  </div>)
}

const Text = ({ x, y, at = 'start', cls, children, ...rest }) => <text x={x} y={y} textAnchor={at} className={cls} {...rest}>{children}</text>
const smooth = (p) => p.map((q, i) => { if (!i) return `M${q}`; const a = p[i - 1]; const m = (a[0] + q[0]) / 2; return `C${m},${a[1]} ${m},${q[1]} ${q}` }).join('')
const back = (p) => smooth([...p].reverse()).replace('M', 'L')
/** Stretches of points without a gap: a week with too little counted leaves a hole, it is never drawn through. */
const runs = (points) => points.reduce((r, p) => { if (p) r[r.length - 1].push(p); else if (r[r.length - 1].length) r.push([]); return r }, [[]]).filter((r) => r.length)
const Line = ({ points, color, dash }) => runs(points).map((r, i) => (r.length === 1 ? <circle key={i} cx={r[0][0]} cy={r[0][1]} r="3" fill={color} />
  : <path key={i} d={smooth(r)} fill="none" stroke={color} strokeWidth="2" strokeLinecap="round" strokeDasharray={dash} />))
/** Week names under a chart, as many as fit, always the newest. */
const Weeks = ({ weeks, day, X, y, width }) => { const step = Math.max(1, Math.ceil((weeks.length * 54) / width)); return weeks.map((w, i) => ((weeks.length - 1 - i) % step === 0 ? <Text key={w} x={X(i)} y={y} at="middle">{day(w)}</Text> : null)) }
const Lines = ({ ticks, Y, x1, x2, show, zero }) => ticks.map((t) => <g key={t}><line x1={x1} x2={x2} y1={Y(t)} y2={Y(t)} stroke={t === zero ? 'var(--line2)' : 'var(--line)'} /><Text x={x1 - 6} y={Y(t) + 4} at="end">{show(t)}</Text></g>)
const Keys = ({ items }) => <div className="legend">{items.map(([color, text, cls]) => <span key={text}><i className={cls} style={{ background: color }} />{text}</span>)}</div>
const Hits = ({ weeks, X, width, h, tip }) => { const c = weeks.length > 1 ? width / (weeks.length - 1) : width; return weeks.map((w, i) => <rect key={i} x={X(i) - c / 2} y="0" width={c} height={h} fill="transparent" data-tip={tip(i)} />) }
/** A round step (1, 2 or 5 and zeros) that gives about <n> steps up to <max>. */
const step = (max, n) => { const raw = Math.max(max, 1) / n; const p = 10 ** Math.floor(Math.log10(raw)); return [1, 2, 5, 10].map((k) => k * p).find((s) => s >= raw) }

/** 3: this week on a dial, a mark for the 4 weeks before, the weeks chosen as a line under it. */
export function AccuracyDial({ tiles, weeks, day }) {
  const { accuracy: now, accuracyBefore: before, accuracyLines: lines } = tiles
  return (<Plot label={`Stock accuracy this week: ${pct(now)}`}>{(w) => {
    const cx = w / 2; const cy = 106; const R = 90
    const at = (v, r = R) => { const a = ((-210 + 2.4 * v) * Math.PI) / 180; return [cx + r * Math.cos(a), cy + r * Math.sin(a)] }
    const arc = (v) => `M${at(0)}A${R},${R} 0 ${v * 2.4 > 180 ? 1 : 0} 1 ${at(v)}`
    const diff = has(now) && has(before) ? Math.round((now - before) * 10) / 10 : null
    const known = weeks.map((x) => x.accuracy).filter(has)
    const lo = Math.min(...known); const span = Math.max(...known) - lo || 1
    const half = Math.min(120, w / 2 - 12)
    const X = (i) => (weeks.length > 1 ? cx - half + (2 * half * i) / (weeks.length - 1) : cx)
    const points = weeks.map((x, i) => (has(x.accuracy) ? [X(i), 238 - (34 * (x.accuracy - lo)) / span] : null))
    const last = points[points.length - 1]
    return { h: 250, body: <>
      <path d={arc(100)} fill="none" stroke="var(--gtrack)" strokeWidth="16" strokeLinecap="round" />
      {has(now) && <path d={arc(Math.max(1, now))} fill="none" stroke="var(--g1)" strokeWidth="16" strokeLinecap="round" />}
      {has(before) && <path d={`M${at(before, R - 13)}L${at(before, R + 13)}`} stroke="var(--ink)" strokeWidth="2" />}
      {has(now) ? <Text x={cx} y={cy + 4} at="middle" cls="big">{now}%</Text> : <Text x={cx} y={cy} at="middle" cls="k">{NONE}</Text>}
      {diff !== null && <Text x={cx} y={cy + 25} at="middle" cls="k">{diff === 0 ? 'no change' : `${diff > 0 ? '+' : '−'}${Math.abs(diff)} points`}</Text>}
      {has(before) && <Text x={cx} y={cy + 43} at="middle">4-week average {before}%</Text>}
      <Text x={cx} y={cy + 76} at="middle">{lines.toLocaleString()} items counted</Text>
      <Line points={points} color="var(--g1)" />
      {last && <circle cx={last[0]} cy={last[1]} r="4" fill="var(--g1)" />}
      {weeks.map((x, i) => <rect key={x.week} x={X(i) - half / weeks.length} y="194" width={(2 * half) / weeks.length} height="56" fill="transparent" data-tip={`${day(x.week)}\n${pct(x.accuracy)}\n${x.lines} items`} />)}
    </> }
  }}</Plot>)
}

/** 1: accuracy by week inside the band from the weakest to the best store. With a store chosen: its line, and all stores dashed. */
export function AccuracyRange({ weeks, stores, store, day }) {
  const ends = weeks.map((_, i) => {
    const l = stores.map((s) => ({ store: s.store, v: s.weeks[i]?.accuracy })).filter((s) => has(s.v)).sort((a, b) => a.v - b.v)
    return l.length > 1 ? { lo: l[0], hi: l[l.length - 1] } : null
  })
  const values = [...weeks.flatMap((x) => [x.accuracy, store ? x.allAccuracy : null]), ...ends.flatMap((e) => (e ? [e.lo.v] : []))].filter(has)
  if (values.length === 0) return <p className="note">Not enough counted in these weeks.</p>
  const from = Math.min(90, Math.max(0, Math.floor((Math.min(...values) - 2) / 10) * 10))
  const ticks = []; for (let t = from; t <= 100; t += from < 50 ? 20 : 10) ticks.push(t)
  const n = weeks.length - 1; const end = ends[n]
  return (<>
    <Plot label="Stock accuracy by week, with the range of stores">{(w) => {
      const l = 42; const r = end ? Math.max(48, ...[end.lo, end.hi].map((s) => s.store.length * 7.5 + 14)) : 48; const h = 240
      const X = (i) => l + ((w - l - r) * i) / Math.max(1, n); const Y = (v) => 10 + ((h - 40) * (100 - v)) / (100 - from)
      const pts = (f) => weeks.map((x, i) => (has(f(x, i)) ? [X(i), Y(f(x, i))] : null))
      const main = pts((x) => x.accuracy); const last = main[n]
      const free = (y) => !last || Math.abs(y - last[1]) > 14
      return { h, body: <>
        <Lines ticks={ticks} Y={Y} x1={l} x2={w - r} show={(t) => `${t}%`} />
        {runs(ends.map((e, i) => (e ? { top: [X(i), Y(e.hi.v)], low: [X(i), Y(e.lo.v)] } : null))).map((g, i) => (g.length === 1
          ? <line key={i} x1={g[0].top[0]} x2={g[0].top[0]} y1={g[0].top[1]} y2={g[0].low[1]} stroke="var(--gband)" strokeWidth="10" strokeLinecap="round" />
          : <path key={i} d={`${smooth(g.map((p) => p.top))}${back(g.map((p) => p.low))}z`} fill="var(--gband)" opacity=".75" />))}
        {store && <Line points={pts((x) => x.allAccuracy)} color="var(--muted)" dash="6 5" />}
        <Line points={main} color="var(--g1)" />
        {last && <><circle cx={last[0]} cy={last[1]} r="5" fill="var(--g1)" stroke="var(--page)" strokeWidth="2" /><Text x={last[0] + 10} y={last[1] + 4} cls="v">{weeks[n].accuracy}%</Text></>}
        {end && free(Y(end.hi.v)) && <Text x={X(n) + 10} y={Y(end.hi.v) + 4}>{end.hi.store}</Text>}
        {end && free(Y(end.lo.v)) && Y(end.lo.v) - Y(end.hi.v) > 14 && <Text x={X(n) + 10} y={Y(end.lo.v) + 4}>{end.lo.store}</Text>}
        <Weeks weeks={weeks.map((x) => x.week)} day={day} X={X} y={h - 6} width={w - l - r} />
        <Hits weeks={weeks} X={X} width={w - l - r} h={h - 30} tip={(i) => [day(weeks[i].week), `${store || 'Accuracy'}: ${pct(weeks[i].accuracy)} · ${weeks[i].lines} items`, store && `All your stores: ${pct(weeks[i].allAccuracy)}`, ends[i] && `Best: ${ends[i].hi.store} ${ends[i].hi.v}%`, ends[i] && `Weakest: ${ends[i].lo.store} ${ends[i].lo.v}%`].filter(Boolean).join('\n')} />
      </> }
    }}</Plot>
    <Keys items={[['var(--g1)', store || 'Accuracy', 'line'], ...(store ? [['var(--muted)', 'All your stores', 'line']] : []), ...(ends.some(Boolean) ? [['var(--gband)', 'Weakest to best store']] : [])]} />
  </>)
}

const BLUES = ['var(--b1)', 'var(--b2)', 'var(--b3)', 'var(--b4)', 'var(--b5)']
const ORANGES = ['var(--o1)', 'var(--o2)', 'var(--o3)', 'var(--o4)', 'var(--o5)']
const level = (v, edges) => edges.filter((e) => v >= e).length
const on = (k) => (k > 3 ? '#FFFFFF' : '#161616')
const FIRST = 12

/** 2: a square for every store and week. The weakest stores first; a long list opens on request. */
export function StoreWeeks({ weeks, stores, store, day }) {
  const [all, setAll] = useState(false)
  if (stores.length === 0) return <p className="note">No wall-to-wall counts in these weeks.</p>
  const mean = (s) => { const k = s.weeks.filter((x) => has(x.accuracy)); return k.length ? k.reduce((t, x) => t + x.accuracy * x.lines, 0) / k.reduce((t, x) => t + x.lines, 0) : 101 }
  const sorted = [...stores].sort((a, b) => mean(a) - mean(b) || a.store.localeCompare(b.store))
  const rows = all ? sorted : sorted.filter((s, i) => i < FIRST || s.store === store)
  return (<>
    <Plot label="Accuracy by store and week">{(w) => {
      const l = Math.max(...rows.map((s) => s.store.length)) * 8 + 12; const c = (w - l) / weeks.length; const rh = 32; const h = rows.length * rh + 24
      const gap = Math.max(1, Math.ceil(50 / c))
      return { h, body: <>
        {rows.map((s, j) => <g key={s.store}>
          <Text x="0" y={j * rh + 20} cls={s.store === store ? 'v' : 'k'}>{s.store}</Text>
          {s.weeks.map((x, i) => { const k = has(x.accuracy) ? level(x.accuracy, [60, 70, 80, 90]) : -1; return (<g key={i}>
            <rect className="hit" x={l + i * c} y={j * rh} width={Math.max(2, c - 2)} height={rh - 2} rx="3" fill={k < 0 ? 'var(--page)' : BLUES[k]} stroke={k < 0 ? 'var(--line)' : 'none'} data-tip={`${s.store} · ${day(weeks[i])}\n${pct(x.accuracy)}\n${x.lines} items`} />
            {c > 34 && k >= 0 && <Text x={l + i * c + c / 2 - 1} y={j * rh + 20} at="middle" cls="in" style={{ fill: on(k) }}>{Math.round(x.accuracy)}</Text>}</g>) })}
        </g>)}
        {weeks.map((x, i) => ((weeks.length - 1 - i) % gap === 0 ? <Text key={x} x={Math.min(l + i * c + c / 2, w - 20)} y={h - 4} at="middle">{day(x)}</Text> : null))}
      </> }
    }}</Plot>
    <Keys items={[...['Under 60%', '60–70%', '70–80%', '80–90%', '90% and over'].map((t, i) => [BLUES[i], t]), ['var(--page)', 'Not enough counted', 'box']]} />
    {sorted.length > rows.length && <button className="btn sm more" onClick={() => setAll(true)}>Show all {sorted.length} stores</button>}
  </>)
}

/** 9: stock found above the line, missing under it, and what is left after they cancel out. */
export function NetWaves({ weeks, day }) {
  const up = Math.max(...weeks.map((x) => x.over)); const down = Math.max(...weeks.map((x) => x.short))
  if (up === 0 && down === 0) return <p className="note">No differences in these weeks.</p>
  const s = step(up + down, 4); const top = Math.ceil(up / s) * s; const low = Math.ceil(down / s) * s
  const ticks = []; for (let t = top; t >= -low; t -= s) ticks.push(t)
  const n = weeks.length - 1
  return (<>
    <Plot label="Found more or less than D365FO, by week">{(w) => {
      const l = Math.max(...ticks.map((t) => short(Math.abs(t)).length)) * 7.5 + 12; const r = 24; const h = 240
      const X = (i) => l + ((w - l - r) * i) / Math.max(1, n); const Y = (v) => 10 + ((h - 40) * (top - v)) / (top + low)
      const wave = (f, color) => { const p = weeks.map((x, i) => [X(i), Y(f(x))]); return <><path d={`${smooth(p)}L${X(n)},${Y(0)}L${X(0)},${Y(0)}z`} fill={color} opacity=".25" /><Line points={p} color={color} /></> }
      return { h, body: <>
        <Lines ticks={ticks} Y={Y} x1={l} x2={w - r} show={(t) => short(Math.abs(t))} zero={0} />
        {wave((x) => x.over, 'var(--g1)')}{wave((x) => -x.short, 'var(--g2)')}
        <Line points={weeks.map((x, i) => [X(i), Y(x.over - x.short)])} color="var(--ink)" />
        <Weeks weeks={weeks.map((x) => x.week)} day={day} X={X} y={h - 6} width={w - l - r} />
        <Hits weeks={weeks} X={X} width={w - l - r} h={h - 30} tip={(i) => { const x = weeks[i]; return `${day(x.week)}\nOver ${money(x.over)} · ${x.overLines} lines\nShort ${money(x.short)} · ${x.shortLines} lines\nNet ${money(x.over - x.short)}` }} />
      </> }
    }}</Plot>
    <Keys items={[['var(--g1)', 'Over'], ['var(--g2)', 'Short'], ['var(--ink)', 'Net', 'line']]} />
  </>)
}

/** Fills a rectangle with blocks sized by value, as square as they can be (squarified treemap). Largest first. */
export function blocks(items, x, y, w, h) {
  const list = items.filter((i) => i.value > 0).sort((a, b) => b.value - a.value)
  let left = list.reduce((t, i) => t + i.value, 0); const out = []
  const worst = (row, sum, side, area) => { const deep = (sum * area) / side; return Math.max(...row.map((i) => { const len = (i.value * area) / deep; return Math.max(deep / len, len / deep) })) }
  while (list.length && w > 0 && h > 0) {
    const side = Math.min(w, h); const area = (w * h) / left
    const row = [list.shift()]; let sum = row[0].value
    while (list.length && worst([...row, list[0]], sum + list[0].value, side, area) <= worst(row, sum, side, area)) { sum += list[0].value; row.push(list.shift()) }
    const deep = (sum * area) / side; let at = 0
    for (const i of row) { const len = (i.value * area) / deep; out.push(w >= h ? { ...i, x, y: y + at, w: deep, h: len } : { ...i, x: x + at, y, w: len, h: deep }); at += len }
    if (w >= h) { x += deep; w -= deep } else { y += deep; h -= deep }
    left -= sum
  }
  return out
}

/** 8: size is the value of the differences, colour the share of lines that differ. The 12 largest stores, the rest together. */
export function ValueMap({ rows }) {
  const by = new Map()
  for (const r of rows) if (r.value > 0) by.set(r.store, [...(by.get(r.store) || []), r])
  const stores = [...by].map(([store, l]) => ({ store, parts: l, value: l.reduce((t, r) => t + r.value, 0) })).sort((a, b) => b.value - a.value)
  if (stores.length === 0) return <p className="note">No differences in wall-to-wall counts in these weeks.</p>
  const rest = stores.slice(FIRST)
  const shown = [...stores.slice(0, FIRST), ...(rest.length ? [{ store: `${rest.length} other stores`, parts: null, value: rest.reduce((t, s) => t + s.value, 0) }] : [])]
  const fits = (t, w) => t.length * 7 + 14 < w
  return (<>
    <Plot label="Value of differences by store and category">{(w) => {
      const h = w < 420 ? 360 : 300
      return { h, body: blocks(shown, 0, 0, w, h).map((s) => {
        const name = fits(s.store, s.w) && s.h > 44
        const top = name ? 20 : 0
        const parts = s.parts ? blocks(s.parts, s.x, s.y + top, s.w - 4, s.h - top - 4) : [{ category: '', value: s.value, share: null, x: s.x, y: s.y + top, w: s.w - 4, h: s.h - top - 4 }]
        return (<g key={s.store}>
          {name && <Text x={s.x + 1} y={s.y + 14} cls="v">{s.store}</Text>}
          {parts.map((p) => { const k = has(p.share) ? level(p.share, [5, 10, 20, 30]) : -1; const t = p.category.split('>').pop().trim(); const show = fits(t, p.w) && p.h > 24; return (<g key={p.category}>
            <rect className="hit" x={p.x} y={p.y} width={Math.max(1, p.w - 2)} height={Math.max(1, p.h - 2)} rx="3" fill={!s.parts ? 'var(--line2)' : k < 0 ? 'var(--line)' : ORANGES[k]}
              data-tip={s.parts ? `${s.store} · ${p.category}\n${money(p.value)}\n${has(p.share) ? `${p.share}% of ${p.lines} lines with a difference` : `${NONE} (${p.lines} lines)`}` : `${s.store}\n${money(s.value)}`} />
            {show && <Text x={p.x + 7} y={p.y + 17} cls="in" style={{ fill: on(k) }}>{t}</Text>}
            {show && p.h > 42 && fits(money(p.value), p.w) && <Text x={p.x + 7} y={p.y + 33} cls="in" style={{ fill: on(k), fontWeight: 600 }}>{money(p.value)}</Text>}</g>) })}
        </g>) }) }
    }}</Plot>
    <Keys items={[...['Under 5% of lines differ', '5–10%', '10–20%', '20–30%', '30% and over'].map((t, i) => [ORANGES[i], t]), ['var(--line)', 'Not enough counted'], ...(rest.length ? [['var(--line2)', 'Other stores together']] : [])]} />
  </>)
}
