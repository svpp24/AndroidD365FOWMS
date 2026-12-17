// The lists the middleware makes of a count's lines, a page at a time, on made-up data: JournalLines.cs, LocationItems.cs,
// ReviewItems.cs and ItemCatalog.cs (azure-token-function/TokenFunction).
import { DIMS, PAGE_SIZE, latest, linesOf, liveBins, nameOf, natural, same, shown, stockKey, stockOf, sum, up } from './rules.js'

export const clampSize = (size, fallback = PAGE_SIZE) => { const n = parseInt(size, 10); return n >= 25 && n <= 1000 ? n : fallback }
export function pageOf(rows, page, size) {
  const pages = Math.max(1, Math.ceil(rows.length / size))
  const at = Math.min(pages, Math.max(1, parseInt(page, 10) || 1))
  return { rows: rows.slice((at - 1) * size, at * size), total: rows.length, page: at, size, pages }
}
const itemAndDims = (l) => ({ itemId: l.itemId, ...Object.fromEntries(DIMS.map((d) => [d, l[d] || ''])), wmsLocationId: l.wmsLocationId || '' })
const total = (xs, f) => xs.reduce((t, x) => t + f(x), 0)
const needle = (q) => (q || '').trim().toLowerCase()

// ---------- the journal ----------
/** Stock nobody found goes to the journal as 0: a cycle count's items, a wall-to-wall count's stock in its bins' locations. */
function notFoundPairs(co, c) {
  const places = [...new Set(liveBins(c).map((b) => b.location).filter(Boolean))].sort(natural)
  if (c.type === 'Cycle') return (places.length ? places : [c.location]).flatMap((p) => c.items.map((i) => [p, i]))
  if (c.type !== 'WallToWall') return []
  return places.flatMap((p) => [...new Set(co.stock.filter((s) => s.store === c.store && same(s.loc, p) && s.onHand !== 0).map((s) => s.itemId))].map((i) => [p, i]))
}

export function journalRows(co, c) {
  const by = new Map()
  for (const b of liveBins(c).filter((x) => x.state === 'Accepted')) {
    for (const l of linesOf(c, b, (shown(b) || latest(b)).number)) {
      const key = stockKey(l)
      const r = by.get(key) || { ...itemAndDims(l), counted: 0, onHand: l.onHand, unitCost: l.unitCost, bins: [], notFound: false, name: '' }
      r.counted = sum([r.counted, l.quantity])
      if (!r.bins.includes(b.binId)) r.bins.push(b.binId)
      by.set(key, r)
    }
  }
  const found = [...by.values()]
  const place = (loc, item) => `${up(loc)}|${item}`
  const whole = new Set(found.filter((r) => DIMS.every((d) => !r[d])).map((r) => place(r.wmsLocationId, r.itemId)))
  const zero = notFoundPairs(co, c).filter(([p, i]) => !whole.has(place(p, i))).map(([p, itemId]) => {
    const key = { ...itemAndDims({ itemId }), wmsLocationId: p }
    const stock = c.d365Down ? { onHand: null, unitCost: null } : stockOf(co, c.store, key)
    const countedThere = total(found.filter((r) => r.itemId === itemId && same(r.wmsLocationId, p)), (r) => r.onHand || 0)
    return { ...key, counted: 0, onHand: stock.onHand === null ? null : sum([stock.onHand, -countedThere]), unitCost: stock.unitCost, bins: [], notFound: true, name: nameOf(co, itemId) }
  })
  return [...found, ...zero].sort((a, b) => natural(a.itemId, b.itemId) || natural(a.wmsLocationId, b.wmsLocationId))
}

export function journalPage(rows, { page, size, variance, q, nf }) {
  const found = rows.filter((r) => !r.notFound), zero = rows.filter((r) => r.notFound)
  const counted = new Set(found.map((r) => r.itemId))
  const other = zero.filter((r) => counted.has(r.itemId)), missing = zero.filter((r) => !counted.has(r.itemId))
  const varied = (r) => r.onHand !== null && r.counted !== r.onHand
  const priced = found.filter((r) => r.unitCost !== null)
  const summary = {
    lines: found.length, varianceLines: found.filter(varied).length, notRead: found.filter((r) => r.onHand === null).length,
    countedValue: total(priced, (r) => r.counted * r.unitCost), onHandValue: total(priced, (r) => (r.onHand || 0) * r.unitCost),
    varianceValue: total(priced.filter(varied), (r) => (r.counted - r.onHand) * r.unitCost),
    missingCount: missing.length, missing: missing.slice(0, 200).map((r) => r.itemId), otherStockCount: other.length, otherStock: other.slice(0, 200).map((r) => r.itemId),
    notFoundOnHand: total(zero, (r) => r.onHand || 0), notFoundValue: total(zero.filter((r) => r.unitCost !== null), (r) => -(r.onHand || 0) * r.unitCost),
  }
  const base = nf === 'missing' ? missing : nf === 'other' ? other : variance === '1' ? found.filter(varied) : found
  const find = needle(q)
  const list = base.filter((r) => !find || [r.itemId, r.name, r.wmsLocationId, r.inventBatchId, r.inventSerialId].some((x) => x.toLowerCase().includes(find)))
  return { ...pageOf(list, page, clampSize(size)), defaultSize: PAGE_SIZE, summary }
}

// ---------- items by location ----------
const binLocation = (b) => (shown(b)?.location || b.location || '').trim()
const countedBins = (c) => liveBins(c).filter((b) => b.versions.length)

/** Every item at every location, from each counted bin's round that counts. */
export function locationRows(co, c) {
  const by = new Map()
  for (const b of countedBins(c)) {
    for (const l of linesOf(c, b, shown(b).number)) {
      const loc = l.wmsLocationId || binLocation(b)
      const key = [loc, l.itemId, ...DIMS.map((d) => l[d])].join('|').toUpperCase()
      const r = by.get(key) || { key, loc, name: nameOf(co, l.itemId), ...itemAndDims(l), qty: 0, onHand: null, cost: null, bins: {} }
      r.qty = sum([r.qty, l.quantity])
      r.bins[b.binId] = sum([r.bins[b.binId] || 0, l.quantity])
      r.onHand ??= l.onHand
      r.cost ??= l.unitCost
      by.set(key, r)
    }
  }
  return [...by.values()].map((r) => {
    const vq = r.onHand === null ? null : sum([r.qty, -r.onHand])
    return { ...r, vq, vv: vq === null || r.cost === null ? null : vq * r.cost, nBins: Object.keys(r.bins).length, dims: DIMS.map((d) => r[d]).filter(Boolean).join(' · ') }
  }).sort((a, b) => natural(a.itemId, b.itemId) || natural(a.dims, b.dims))
}

/** Sorts by a column, blanks last whichever the direction. */
const byColumn = (get, dir) => (a, b) => {
  const x = get(a), y = get(b), nx = x === null || x === '', ny = y === null || y === ''
  return nx || ny ? nx - ny : (typeof x === 'number' ? x - y : natural(x, y)) * (dir === '-1' ? -1 : 1)
}
const PASSES = { all: () => true, over: (r) => r.vq > 0, short: (r) => r.vq < 0, multi: (r) => r.nBins > 1 }
const COLUMNS = { item: (r) => r.itemId, loc: (r) => r.loc, onhand: (r) => r.onHand, qty: (r) => r.qty, vq: (r) => r.vq, vv: (r) => r.vv, cost: (r) => r.cost }
const filterCounts = (rows, names) => Object.fromEntries(names.map((f) => [f, rows.filter(PASSES[f]).length]))
const totals = (rows, items) => ({ items, counted: sum(rows.map((r) => r.qty)), onHand: sum(rows.map((r) => r.onHand || 0)), varianceValue: total(rows, (r) => r.vv || 0) })

export function locationItems(co, c, query) {
  const names = ['all', 'over', 'short', 'multi']
  const rows = locationRows(co, c), bins = countedBins(c)
  const passes = PASSES[names.includes(query.filter) ? query.filter : 'all'], find = needle(query.q)
  const loc = query.loc ? (query.loc === '~' ? '' : query.loc) : null
  const list = rows.filter((r) => passes(r) && (!find || `${r.itemId} ${r.name} ${r.dims}`.toLowerCase().includes(find)) && (loc === null || same(r.loc, loc)))
    .sort(byColumn(COLUMNS[query.sort] || COLUMNS.loc, query.dir))
  const places = [...new Set([...rows.map((r) => r.loc), ...bins.map(binLocation)])].sort((a, b) => (!a) - (!b) || natural(a, b))
  const locations = places.map((l) => {
    const at = rows.filter((r) => same(r.loc, l))
    const tot = (g) => (at.length ? sum(at.map((r) => g(r) || 0)) : null)
    return {
      loc: l, items: at.length, bins: bins.filter((b) => same(binLocation(b), l)).map((b) => ({ binId: b.binId, round: b.versions.length - 1 })),
      onHand: tot((r) => r.onHand), counted: tot((r) => r.qty), variance: tot((r) => r.vq), varianceValue: tot((r) => r.vv),
    }
  }).filter((s) => s.loc || s.items)
  const all = query.all === '1'
  return {
    ...pageOf(list, all ? 1 : query.page, all ? Math.max(1, list.length) : clampSize(query.size)), defaultSize: PAGE_SIZE,
    locations: query.lean === '1' ? null : locations, filterCounts: filterCounts(rows, names), totals: totals(rows, new Set(rows.map((r) => r.itemId)).size),
    noLocationBins: rows.some((r) => !r.loc) ? bins.filter((b) => !shown(b).empty && !binLocation(b)).map((b) => b.binId) : [],
  }
}

// ---------- the review's items ----------
const VARIANT = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId']
const itemKey = (r) => [r.itemId, ...VARIANT.map((d) => r[d])].join('|').toUpperCase()

/** One item's locations, batches and serial numbers. */
function oneItem(rows, key) {
  return rows.filter((r) => itemKey(r) === up(key))
    .sort((a, b) => (!a.loc) - (!b.loc) || natural(a.loc, b.loc) || natural(a.inventBatchId, b.inventBatchId) || natural(a.inventSerialId, b.inventSerialId))
    .map((r) => ({ loc: r.loc, batch: r.inventBatchId, serial: r.inventSerialId, qty: r.qty, onHand: r.onHand, vq: r.vq, vv: r.vv, bins: r.bins }))
}

export function reviewItems(co, c, query) {
  const rows = locationRows(co, c)
  if (query.item) return oneItem(rows, query.item)
  const by = new Map()
  rows.forEach((r) => by.set(itemKey(r), [...(by.get(itemKey(r)) || []), r]))
  const known = (rs, g) => { const xs = rs.map(g).filter((x) => x !== null); return xs.length ? sum(xs) : null }
  const items = [...by.entries()].map(([key, rs]) => ({
    key, itemId: rs[0].itemId, name: rs[0].name, variant: VARIANT.map((d) => rs[0][d]).filter(Boolean).join(' · '),
    qty: sum(rs.map((r) => r.qty)), onHand: known(rs, (r) => r.onHand), cost: rs.find((r) => r.cost !== null)?.cost ?? null, vq: known(rs, (r) => r.vq), vv: known(rs, (r) => r.vv),
    places: new Set(rs.map((r) => up(r.loc))).size, bins: new Set(rs.flatMap((r) => Object.keys(r.bins))).size,
  }))
  const names = ['all', 'over', 'short'], passes = PASSES[names.includes(query.filter) ? query.filter : 'all'], find = needle(query.q)
  const list = items.filter((r) => passes(r) && (!find || `${r.itemId} ${r.name} ${r.variant}`.toLowerCase().includes(find))).sort(byColumn(COLUMNS[query.sort] || COLUMNS.item, query.dir))
  const all = query.all === '1'
  return { ...pageOf(list, all ? 1 : query.page, all ? Math.max(1, list.length) : clampSize(query.size)), filterCounts: filterCounts(items, names), totals: totals(items, items.length) }
}

// ---------- a store's items, to choose a cycle count's ----------
/** Every category and level above it, with how many items it has. */
export function categoriesOf(items) {
  const n = {}
  for (const i of items.filter((x) => x.category)) {
    const parts = i.category.split(' > ')
    parts.forEach((_, k) => { const path = parts.slice(0, k + 1).join(' > '); n[path] = (n[path] || 0) + 1 })
  }
  return Object.entries(n).map(([category, count]) => ({ category, items: count })).sort((a, b) => (up(a.category) < up(b.category) ? -1 : 1))
}
export function lookupItems(items, ids) {
  const found = [], notFound = []
  for (const id of new Map(ids.map((x) => [up(x), x.trim()])).values()) {
    const i = id && items.find((x) => same(x.itemId, id))
    if (i) found.push(i)
    else if (id) notFound.push(id)
  }
  return { found, notFound }
}
export const searchItems = (items, q) => { const find = needle(q); return find ? items.filter((i) => `${i.itemId} ${i.name} ${i.category}`.toLowerCase().includes(find)) : items }
