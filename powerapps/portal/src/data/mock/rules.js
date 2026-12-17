// The middleware's count rules on made-up data, in the browser: azure-token-function/TokenFunction/Counting
// (CountRules.cs, CountService.cs), with the same messages, states and log lines. The lists a page shows (journal lines,
// items by location, the review's items) are in views.js. Only for the made-up data: the real app asks the middleware.

export class Refused extends Error {
  constructor(status, code, message) { super(message); this.status = status; this.code = code }
}
const no = (code, message) => { throw new Refused(['NO_COUNT', 'NO_BIN', 'NO_VERSION'].includes(code) ? 404 : 400, code, message) }
const conflict = (code, message) => { throw new Refused(409, code, message) }

/** The seed writes the past with this; null is now. */
export const clock = { at: null }
export const nowIso = () => new Date(clock.at ?? Date.now()).toISOString()

export const up = (s) => String(s ?? '').trim().toUpperCase()
export const same = (a, b) => up(a) === up(b)
export const sum = (xs) => Math.round(xs.reduce((t, x) => t + x, 0) * 10000) / 10000
export const natural = (a, b) => String(a).localeCompare(String(b), undefined, { numeric: true, sensitivity: 'base' })
const money2 = (n) => Math.round(n * 100) / 100
const plural = (xs, n) => xs.slice(0, n).join(', ') + (xs.length > n ? ` and ${xs.length - n} more` : '')

export const PAGE_SIZE = 100
export const MAX_RECOUNTS = 5
export const MAX_ITEMS = 20000
const MAX_BINS = 2000
const POST_MS = 6000

// ---------- lines ----------
export const DIMS = ['configId', 'inventSizeId', 'inventColorId', 'inventStyleId', 'inventBatchId', 'inventSerialId']
export const stockKey = (l) => [l.itemId, ...DIMS.map((d) => l[d]), l.wmsLocationId].join('|').toUpperCase()
export const line = (itemId, quantity, unitId, dims = {}) => ({
  lineId: '', itemId, configId: '', inventSizeId: '', inventColorId: '', inventStyleId: '', inventBatchId: '', inventSerialId: '', wmsLocationId: '',
  quantity, unitId, countedAt: nowIso(), onHand: null, unitCost: null, ...dims,
})
/** Numbers the lines and gives those without a location the bin's. */
const numbered = (lines, place) => lines.map((l, i) => ({ ...l, lineId: String(i + 1).padStart(5, '0'), wmsLocationId: l.wmsLocationId || place }))

// ---------- bins and states ----------
export const latest = (b) => b.versions[b.versions.length - 1] || null
const accepted = (b) => (b.acceptedVersion > 0 ? b.versions.find((v) => v.number === b.acceptedVersion) || null : null)
/** The round that counts for a bin: the accepted one, or else the latest. */
export const shown = (b) => accepted(b) || latest(b)
const isDeleted = (b) => b.state === 'Deleted'
export const liveBins = (c) => c.bins.filter((b) => !isDeleted(b))
export const linesOf = (c, b, n) => c.lines[`${b.binId}|${n}`] || []
const toCount = (b) => ['NotStarted', 'Counting', 'RecountRequested'].includes(b.state)
const placeOf = (c, b) => b.location || c.store

export function stateOf(c) {
  if (c.cancelled) return 'Cancelled'
  if (c.posted) return 'Posted'
  if (c.journalId) return 'JournalCreated'
  if (c.journalRequested) return 'JournalWaiting'
  if (!c.released) return 'Draft'
  const live = liveBins(c)
  if (!live.length || live.some((b) => ['NotStarted', 'Counting'].includes(b.state))) return 'Counting'
  if (live.every((b) => b.state === 'Accepted')) return 'Accepted'
  return live.some((b) => b.state === 'RecountRequested') ? 'WaitingForRecounts' : 'ToReview'
}
const EDITABLE = ['Draft', 'Counting', 'WaitingForRecounts', 'ToReview', 'Accepted']
const mustBeEditable = (c) => {
  const st = stateOf(c)
  if (!EDITABLE.includes(st)) no('COUNT_CLOSED', `${c.countId} can't be changed any more (${st}).`)
}
const log = (c, who, what) => { c.log.push({ at: nowIso(), who: who.user, where: who.where, what }) }
export const portal = (user) => ({ user, where: 'Portal' })
export const handheld = (user) => ({ user, where: 'Handheld' })
export const binOf = (c, id) => {
  const b = c.bins.find((x) => x.binId === up(id))
  if (!b || isDeleted(b)) no('NO_BIN', `Bin ${id} is not in this count.`)
  return b
}

/** A log line of a count without bins, naming its locations instead of its bins. */
export function words(c, text) {
  if (!c.noBins || !text) return text
  for (const b of [...c.bins].sort((x, y) => y.binId.length - x.binId.length)) {
    const id = b.binId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
    text = text.replace(new RegExp(`(?<![A-Z0-9._-])([Bb]in )?${id}(?![A-Z0-9_-])`, 'g'),
      (_, w) => (w === 'Bin ' ? 'Location ' : w ? 'location ' : '') + placeOf(c, b))
  }
  return text.replace(/\bbin(s?)\b/g, 'location$1').replace(/\bBin(s?)\b/g, 'Location$1')
}

const newBin = (r) => ({
  binId: r.binId, location: r.location, description: r.description, assignedTo: r.assignedTo, state: 'NotStarted', stateBeforeDelete: '', deletedBy: '',
  claimedBy: '', claimedAt: null, progressLines: 0, progressQuantity: 0, progressAt: null, progressDevice: '', acceptedVersion: 0, recountAskedBy: '', versions: [],
})

/** Checks rows for a list of bins: bad names reported by row, names already there skipped and counted. */
function checkRows(existing, rows, firstRow) {
  const have = new Set(existing.map((b) => b.binId))
  const added = [], errors = []
  let duplicates = 0
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i], id = up(r.binId), row = i + firstRow
    if (!id) continue
    if (!/^[A-Z0-9._-]{1,20}$/.test(id)) { errors.push(`row ${row}: "${String(r.binId).trim()}" is not a valid bin (letters, digits, - _ . up to 20)`); continue }
    if (have.has(id)) { duplicates++; continue }
    have.add(id)
    if (have.size > MAX_BINS) { errors.push(`row ${row}: a count can have at most ${MAX_BINS} bins`); break }
    added.push(newBin({ binId: id, location: (r.location || '').trim(), description: (r.description || '').trim(), assignedTo: up(r.assignedTo) }))
  }
  return { added, duplicates, errors }
}

/** Why a new count's bins don't cover its locations, else null. */
function locationProblem(bins, storeLocations, countLocation) {
  if (!storeLocations.length) return null
  const given = bins.filter((b) => up(b.binId))
  const known = new Set(storeLocations.map(up))
  const noPlace = given.filter((b) => !up(b.location)).map((b) => b.binId.trim())
  if (noPlace.length) return `Every bin needs a location. No location: ${plural(noPlace, 10)}.`
  const unknown = [...new Set(given.map((b) => b.location.trim()).filter((l) => !known.has(up(l))))]
  if (unknown.length) return `Not a location of this store: ${plural(unknown, 10)}.`
  const outside = countLocation ? given.filter((b) => !same(b.location, countLocation)).map((b) => b.binId.trim()) : []
  if (outside.length) return `This count is of ${countLocation} only, so its bins must be in ${countLocation}. Not in it: ${plural(outside, 10)}.`
  const covered = new Set(given.map((b) => up(b.location)))
  const missing = (countLocation ? [countLocation] : [...storeLocations].sort(natural)).filter((l) => !covered.has(up(l)))
  return missing.length ? `Every location needs at least one bin. No bins yet: ${plural(missing, 10)}.` : null
}

/** A count without bins has one unit per location, or one for the whole store. Its ID is never a location's own name. */
function locationUnits(storeLocations, countLocation, storeId) {
  const locs = countLocation ? [countLocation] : storeLocations
  const taken = new Set([...storeLocations, ...locs].map(up))
  const idFor = (name) => {
    const stem = up(name).replace(/[^A-Z0-9._-]/g, '-')
    for (let n = 1; ; n++) {
      const end = n === 1 ? '-ALL' : `-ALL${n}`
      const id = stem.slice(0, 20 - end.length) + end
      if (!taken.has(id)) { taken.add(id); return id }
    }
  }
  return locs.length ? locs.map((l) => ({ binId: idFor(l), location: l })) : [{ binId: idFor(storeId), location: '' }]
}

/** Who can count in a store: active, with the store and the count module. */
export const countersOf = (co, store) => co.workers.filter((w) => w.active && w.stores.includes(store)).sort((a, b) => natural(a.userId, b.userId))
function checkCounters(co, store, asked) {
  const can = new Set(countersOf(co, store).map((w) => w.userId))
  const not = [...new Set(asked.map(up).filter(Boolean))].filter((u) => !can.has(u))
  if (not.length) no('NOT_A_COUNTER', `Can't count in ${store}: ${not.join(', ')}. A counter needs this store, the count module and device sign-in.`)
}

// ---------- items a cycle count counts ----------
export const itemsOf = (co, store) => co.items.filter((i) => i.stores.includes(store)).sort((a, b) => natural(a.itemId, b.itemId))
export const nameOf = (co, id) => co.items.find((i) => i.itemId === id)?.name || ''
export function resolveItems(items, picked, categories) {
  const inCategory = (i) => categories.some((c) => same(i.category, c) || up(i.category).startsWith(`${up(c)} > `))
  return [...new Set([...picked.map((p) => items.find((i) => same(i.itemId, p))?.itemId).filter(Boolean), ...items.filter(inCategory).map((i) => i.itemId)])]
}

// ---------- set up ----------
export const emptyCount = (h) => ({
  location: '', description: '', due: null, createdBy: '', created: nowIso(), released: false, cancelled: false, externalRef: '', noBins: false, requested: [], itemCount: 0,
  categories: [], journalRequested: false, journalId: '', journalError: '', journalTries: 0, journalNextTry: null, journalStopped: false, hold: false, posted: null,
  postRequested: false, journals: [], differencesOnly: false, bins: [], lines: {}, log: [], items: [], ...h,
})

export function createCount(co, b, who) {
  const store = co.stores.find((s) => s.id === up(b.store))
  if (b.type === 'Blind') no('BAD_TYPE', 'Blind counts are now hazard counts: choose Hazard.')
  if (!['Hazard', 'WallToWall', 'Cycle'].includes(b.type)) no('BAD_TYPE', 'Count type must be Hazard, Wall to wall or Cycle count.')
  const cycle = b.type === 'Cycle'
  const items = cycle ? resolveItems(itemsOf(co, store.id), b.items || [], b.categories || []) : []
  if (cycle && !items.length) no('NO_ITEMS', 'Choose the items or categories this cycle count counts.')
  const location = (b.location || '').trim()
  let rows = b.bins || []
  if (b.noBins) {
    if (store.locations === null && !location) conflict('LOCATIONS_NOT_READ', `The locations of ${store.id} could not be read, so a count without bins can't be made now. Try again, or add bins.`)
    const asked = new Map(rows.filter((r) => r.assignedTo).map((r) => [up(r.location), r.assignedTo]))
    rows = locationUnits(store.locations || [], location, store.id).map((r) => ({ ...r, assignedTo: asked.get(up(r.location)) || '' }))
  }
  const problem = b.noBins ? null : locationProblem(rows, store.locations || [], location)
  if (problem) no('BIN_LOCATIONS', problem)
  checkCounters(co, store.id, rows.map((r) => r.assignedTo))
  const { added, duplicates, errors } = checkRows([], rows, 1)
  if (b.release && !added.length) no('NO_BINS', 'Add at least one bin before releasing the count.')
  co.numbers[store.id] = (co.numbers[store.id] || 0) + 1
  const c = emptyCount({
    countId: `${store.id}-C-${String(co.numbers[store.id]).padStart(4, '0')}`, company: co.id, store: store.id, type: b.type, location, description: (b.description || '').trim(),
    due: b.due || null, createdBy: who.user, released: !!b.release, noBins: !!b.noBins, itemCount: items.length, items, categories: cycle ? b.categories || [] : [], bins: added,
  })
  co.counts.push(c)
  log(c, who, `Created ${c.noBins ? `without bins, ${added.length} location(s)` : `with ${added.length} bins`}${items.length ? ` and ${items.length} item(s) to count` : ''}${b.release ? '; released' : ' (draft)'}`)
  return { countId: c.countId, added: added.length, duplicates, errors }
}

export function addBins(c, rows, firstRow, who) {
  mustBeEditable(c)
  if (c.noBins) no('NO_BINS_HERE', `${c.countId} was made without bins, so bins can't be added to it.`)
  const { added, duplicates, errors } = checkRows(c.bins, rows, firstRow)
  c.bins.push(...added)
  if (added.length) log(c, who, `${added.length} bins added (${added.slice(0, 5).map((b) => b.binId).join(', ')}${added.length > 5 ? ', ...' : ''})`)
  return { added: added.length, duplicates, errors }
}

export function release(c, who) {
  if (c.released) return {}
  if (!liveBins(c).length) no('NO_BINS', 'Add at least one bin before releasing the count.')
  c.released = true
  log(c, who, 'Released')
  return {}
}

export function cancel(c, who) {
  const st = stateOf(c)
  if (st === 'JournalCreated') {
    if (c.journals.some((p) => p.posted)) no('JOURNAL_POSTED', "Part of this count is posted in D365FO; it can't be cancelled.")
    const still = c.journals.filter((p) => p.journalId && !p.missing).map((p) => p.journalId)
    if (still.length) no('JOURNAL_EXISTS', `Delete ${still.join(', ')} in D365FO first, then cancel the count.`)
  }
  if (st === 'Posted') no('JOURNAL_EXISTS', 'The journal is made; delete it in D365FO first, then cancel the count.')
  c.cancelled = true
  log(c, who, 'Cancelled')
  return {}
}

export function assign(co, c, binIds, userId, who) {
  const user = up(userId)
  checkCounters(co, c.store, [user])
  mustBeEditable(c)
  const ids = new Set((binIds || []).map(up))
  const picked = liveBins(c).filter((b) => ids.has(b.binId))
  if (!picked.length) no('NO_BIN', 'Pick the bins to assign.')
  picked.forEach((b) => { b.assignedTo = user })
  const names = plural(picked.map((b) => b.binId), 20)
  log(c, who, user ? `Assigned to ${user}: ${names}` : `For any counter again: ${names}`)
  return { assigned: picked.length }
}

export function deleteBin(c, id, who) {
  mustBeEditable(c)
  const b = binOf(c, id)
  if (b.state === 'NotStarted' && !b.versions.length) {
    c.bins = c.bins.filter((x) => x !== b)
    log(c, who, `Bin ${b.binId} deleted (not started)`)
    return { removed: true }
  }
  Object.assign(b, { stateBeforeDelete: b.state, state: 'Deleted', deletedBy: who.user })
  log(c, who, `Bin ${b.binId} marked deleted${b.claimedBy ? ` while ${b.claimedBy} was counting it (${b.progressLines} line(s) so far, kept in case it is restored)` : ''}`)
  return { removed: false }
}

export function restoreBin(c, id, who) {
  mustBeEditable(c)
  const b = c.bins.find((x) => x.binId === up(id))
  if (!b || !isDeleted(b)) no('NOT_DELETED', `Bin ${id} is not deleted.`)
  Object.assign(b, { state: b.stateBeforeDelete || 'NotStarted', stateBeforeDelete: '', deletedBy: '' })
  log(c, who, `Bin ${b.binId} restored`)
  return {}
}

// ---------- counting (the handheld's side: the seed and the test strip use it) ----------
function unclaim(c, b) {
  Object.assign(b, { claimedBy: '', claimedAt: null, progressLines: 0, progressQuantity: 0, progressAt: null, progressDevice: '' })
  delete c.lines[`${b.binId}|0`]
  if (b.state === 'Counting') b.state = b.versions.length ? 'Counted' : 'NotStarted'
}

/** A worker opens a bin and has counted these lines so far. */
export function claim(c, id, user, lines, device) {
  const b = binOf(c, id)
  Object.assign(b, {
    claimedBy: user, claimedAt: nowIso(), progressLines: lines.length, progressQuantity: sum(lines.map((l) => l.quantity)),
    progressAt: lines.length ? nowIso() : null, progressDevice: device,
  })
  if (b.state === 'NotStarted') b.state = 'Counting'
  if (lines.length) c.lines[`${b.binId}|0`] = numbered(lines, b.location)
}

/** A bin counted, or marked empty when there are no lines: always a new version. */
export function submit(c, id, lines, device, who) {
  const b = binOf(c, id)
  const number = b.versions.length + 1
  const recount = b.versions.length > 0
  const place = lines.map((l) => l.wmsLocationId).find(Boolean) || b.location || c.location || latest(b)?.location || ''
  const kept = numbered(lines, place)
  b.versions.push({
    number, countedBy: who.user, deviceId: device, submitted: nowIso(), empty: !kept.length, lineCount: kept.length, quantity: sum(kept.map((l) => l.quantity)), isRecount: recount,
    location: place, varianceLines: 0, value: null, varianceValue: null, onHandRead: false,
  })
  unclaim(c, b)
  c.lines[`${b.binId}|${number}`] = kept
  b.state = kept.length ? 'Counted' : 'Empty'
  log(c, who, `${b.binId} v${number} ${kept.length ? `counted (${kept.length} lines)` : 'marked empty'}${recount ? ' - recount' : ''}`)
}

export function markEmpty(c, id, who) {
  mustBeEditable(c)
  if (!c.released) no('NOT_RELEASED', 'Release the count first.')
  const b = binOf(c, id)
  if (b.claimedBy) no('BIN_LOCKED', `Bin ${b.binId} is being counted by ${b.claimedBy}. Release it first.`)
  if (!toCount(b)) no('BIN_COUNTED', `Bin ${b.binId} is already counted. Send it back for a recount first.`)
  submit(c, b.binId, [], 'Portal', who)
  return { binId: b.binId, version: b.versions.length, existing: false, late: false }
}

export function releaseBin(c, id, keep, who) {
  mustBeEditable(c)
  const b = binOf(c, id)
  if (!b.claimedBy) no('NOT_LOCKED', `Nobody is counting bin ${b.binId}.`)
  const holder = b.claimedBy, n = b.progressLines
  if (keep && n) {
    submit(c, b.binId, linesOf(c, b, 0), b.progressDevice, { user: holder, where: `Kept by ${who.user} when releasing the bin in the portal` })
    log(c, who, `Bin ${b.binId} released from ${holder}: their ${n} line(s) kept`)
    return { binId: b.binId, kept: n }
  }
  unclaim(c, b)
  log(c, who, `Bin ${b.binId} released from ${holder}${n ? `: their ${n} line(s) deleted` : ''}`)
  return { binId: b.binId, kept: 0 }
}

// ---------- review ----------
/** Made-up D365FO stock of a key in a store: a blank dimension is all of it. */
export function stockOf(co, store, l) {
  const rows = co.stock.filter((s) => s.store === store && s.itemId === l.itemId && same(s.loc, l.wmsLocationId) && DIMS.every((d) => !l[d] || same(l[d], s[d])))
  return { onHand: sum(rows.map((r) => r.onHand)), unitCost: co.items.find((i) => i.itemId === l.itemId)?.cost ?? null }
}

/** On-hand and cost of every line not read yet, as D365FO answers when a count is reviewed. */
export function readOnHand(co, c) {
  if (c.d365Down || !['ToReview', 'WaitingForRecounts', 'Accepted'].includes(stateOf(c))) return
  const keys = new Set()
  for (const b of liveBins(c)) {
    for (const v of b.versions.filter((x) => !x.onHandRead)) {
      const per = new Map()
      for (const l of linesOf(c, b, v.number)) {
        Object.assign(l, stockOf(co, c.store, l))
        const key = stockKey(l)
        keys.add(key)
        const p = per.get(key) || { qty: 0, onHand: l.onHand, cost: l.unitCost }
        p.qty = sum([p.qty, l.quantity])
        per.set(key, p)
      }
      const all = [...per.values()], priced = all.filter((x) => x.cost !== null)
      Object.assign(v, {
        onHandRead: true, varianceLines: all.filter((x) => x.onHand !== x.qty).length,
        value: money2(priced.reduce((t, x) => t + x.qty * x.cost, 0)), varianceValue: money2(priced.reduce((t, x) => t + (x.qty - x.onHand) * x.cost, 0)),
      })
    }
  }
  if (keys.size) log(c, { user: 'Middleware', where: 'D365FO' }, `On-hand and cost read for ${keys.size} item(s) in 1 call(s)`)
}

export function recount(c, binIds, who) {
  mustBeEditable(c)
  const ids = binIds ? new Set(binIds.map(up)) : null
  const counted = liveBins(c).filter((b) => (!ids || ids.has(b.binId)) && ['Counted', 'Empty', 'Accepted'].includes(b.state))
  if (!counted.length) no('NOTHING_TO_RECOUNT', 'Pick bins that have been counted.')
  const full = (b) => b.versions.length - 1 >= MAX_RECOUNTS
  const atLimit = counted.filter(full).map((b) => b.binId)
  const picked = counted.filter((b) => !full(b))
  if (!picked.length) {
    no('MAX_RECOUNTS', atLimit.length === 1 ? `Bin ${atLimit[0]} has had ${MAX_RECOUNTS} recount(s), the most allowed. Accept one of its counts.`
      : `These bins have had ${MAX_RECOUNTS} recount(s), the most allowed: ${atLimit.join(', ')}. Accept one of their counts.`)
  }
  picked.forEach((b) => Object.assign(b, { state: 'RecountRequested', acceptedVersion: 0, recountAskedBy: who.user }))
  log(c, who, `Recount asked: ${plural(picked.map((b) => b.binId), 20)}`)
  return { bins: picked.map((b) => b.binId), atLimit }
}

export function accept(c, id, version, who) {
  mustBeEditable(c)
  const b = binOf(c, id)
  if (!b.versions.some((v) => v.number === version)) no('NO_VERSION', `Bin ${id} has no version ${version}.`)
  Object.assign(b, { acceptedVersion: version, state: 'Accepted' })
  log(c, who, `Bin ${b.binId}: v${version} accepted`)
  return {}
}

export function acceptAll(c, who) {
  mustBeEditable(c)
  const picked = c.bins.filter((b) => ['Counted', 'Empty'].includes(b.state))
  picked.forEach((b) => Object.assign(b, { acceptedVersion: latest(b).number, state: 'Accepted' }))
  if (picked.length) log(c, who, `Accepted ${picked.length} bins`)
  return { accepted: picked.length }
}

// ---------- journal (pretend: nothing leaves the browser). lines = how many lines the count's journal has ----------
export const typeText = (type) => ({ WallToWall: 'wall to wall', Cycle: 'cycle' }[type] || 'hazard')

function writeJournal(co, c, lines, who) {
  const parts = c.journals.length ? c.journals : [{ part: 1, lines, journalLines: null, journalId: '', error: '', written: null, posted: null, missing: false }]
  for (const p of parts.filter((x) => !x.journalId)) {
    co.journalNumber++
    Object.assign(p, { journalId: `TESTJ-${String(co.journalNumber).padStart(6, '0')}`, journalLines: p.lines, written: nowIso(), error: '' })
  }
  Object.assign(c, { journals: parts, journalId: parts[0].journalId, journalRequested: true, journalError: '', journalTries: 0, journalStopped: false, journalNextTry: null })
  log(c, who, parts.length > 1 ? `${parts.length} of ${parts.length} journals written to D365FO` : `Journal ${c.journalId} written to D365FO (${lines} lines)`)
  return { journalId: c.journalId, journals: parts.length, lines }
}

export function createJournal(co, c, countLines, who) {
  if (c.journalId) return { journalId: c.journalId, journals: Math.max(1, c.journals.length), lines: null }
  if (!['Accepted', 'JournalWaiting'].includes(stateOf(c))) conflict('NOT_ACCEPTED', 'Every bin must have an accepted version first.')
  log(c, who, c.journalRequested ? 'Write again asked' : 'Create journal asked')
  // The made-up D365FO problems of the seed are solved by now: writing again works.
  if (c.d365Down) { delete c.d365Down; c.journalRequested = false; readOnHand(co, c) }
  return writeJournal(co, c, countLines(), who)
}

export function rewriteJournal(co, c, countLines, who) {
  const gone = c.journals.filter((p) => p.missing && !p.posted)
  if (c.posted || c.cancelled || !gone.length) conflict('NOTHING_MISSING', 'D365FO has every journal of this count.')
  log(c, who, `Write again asked: ${gone.map((p) => p.journalId).join(', ')} not in D365FO`)
  gone.forEach((p) => Object.assign(p, { journalId: '', written: null, journalLines: null, missing: false }))
  c.postRequested = false
  return writeJournal(co, c, countLines(), who)
}

export function hold(c, on, who) {
  c.hold = on
  log(c, who, on ? 'Journal held: auto-post skips it' : 'Journal released')
  return {}
}

export function post(co, c, who) {
  if (!c.journalId) conflict('NO_JOURNAL', 'There is no journal yet.')
  if (c.posted) return { started: false }
  if (c.hold) conflict('ON_HOLD', 'The journal is on hold. Release it first.')
  if (!co.allowPosting[c.type]) conflict('POSTING_NOT_ALLOWED', `Posting ${typeText(c.type)} journals from the portal is off in D365FO (Inventory hub parameters). Post ${c.journalId} in D365FO.`)
  Object.assign(c, { postRequested: true, journalError: '', postAskedAt: nowIso(), postAskedBy: who.user })
  log(c, who, 'Posting asked')
  return { started: true }
}

/** Posting goes on in the background: one journal after another, a few seconds each. True when something changed. */
export function postDue(c) {
  if (!c.postRequested || c.posted || Date.now() - new Date(c.postAskedAt) < POST_MS) return false
  const next = c.journals.find((p) => !p.posted && !p.missing)
  if (!next) return false
  next.posted = c.postAskedAt = nowIso()
  log(c, { user: c.postAskedBy, where: 'Portal' }, `Journal ${next.journalId} posted`)
  if (c.journals.every((p) => p.posted)) Object.assign(c, { posted: nowIso(), postRequested: false })
  return true
}

// ---------- what the API answers for a count and a bin ----------
export function summary(c) {
  const live = liveBins(c)
  const n = (s) => live.filter((b) => b.state === s).length
  return {
    countId: c.countId, company: c.company, store: c.store, type: c.type, description: c.description, location: c.location, noBins: c.noBins, due: c.due, created: c.created, createdBy: c.createdBy,
    state: stateOf(c), released: c.released, hold: c.hold, externalRef: c.externalRef, requested: c.requested, itemCount: c.itemCount, categories: c.categories, journalId: c.journalId,
    journalError: c.journalError, journalStopped: c.journalStopped, journalTries: c.journalTries, journalNextTry: c.journalNextTry, posted: c.posted, postRequested: c.postRequested,
    journals: c.journals, journalWorking: false, differencesOnly: c.differencesOnly,
    binCounts: { total: live.length, notStarted: n('NotStarted'), counting: n('Counting'), counted: n('Counted'), empty: n('Empty'), recount: n('RecountRequested'), accepted: n('Accepted'), deleted: c.bins.length - live.length },
    varianceLines: sum(live.map((b) => shown(b)?.varianceLines || 0)),
    recountBins: live.filter((b) => b.state === 'RecountRequested').map((b) => (c.noBins ? placeOf(c, b) : b.binId)),
  }
}
export function binJson(b) {
  const { stateBeforeDelete, progressDevice, versions, ...rest } = b
  return { ...rest, versions: versions.map(({ onHandRead, ...v }) => v) }
}
