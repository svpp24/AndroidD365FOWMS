// The made-up middleware: answers the same calls as azure-token-function/TokenFunction/Portal/PortalApi.cs with the same
// shapes, rights checks and messages, from data kept in this browser tab. Nothing leaves the browser.
import * as rules from './rules.js'
import * as views from './views.js'
import { USERS, seed } from './seed.js'

const KEY = 'hsmo.powerapps.mock.v1'
const DELAY_MS = 150

let state = null
const load = () => {
  if (state) return state
  try { state = JSON.parse(sessionStorage.getItem(KEY)) } catch { /* no storage: this visit only */ }
  return (state ||= seed())
}
const save = () => { try { sessionStorage.setItem(KEY, JSON.stringify(state)) } catch { /* this visit only */ } }

const ok = (body) => ({ status: 200, body })
const fail = (status, errorCode, message) => ({ status, body: { success: false, errorCode, message, payload: null } })
const NOT_FOUND = () => fail(404, 'NOT_FOUND', 'No such call.')
const COUNTING = ['stores', 'locations', 'counters', 'log', 'counts', 'item-categories', 'items']
const newestFirst = (a, b) => (a.at < b.at ? 1 : a.at > b.at ? -1 : 0)
const itemJson = ({ itemId, name, category }) => ({ itemId, name, category })

/** Bins.csv: Bin, Location, Description (comma or semicolon, quoted when needed). */
function parseCsv(text) {
  const rows = text.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').split('\n').filter((l) => l.trim())
  if (!rows.length || !/^bin/i.test(rows[0].trim())) throw new rules.Refused(400, 'BAD_FILE', 'The first row must be the template header: Bin, Location, Description.')
  const cells = (l) => [...l.matchAll(/(?:^|[,;])(?:"((?:[^"]|"")*)"|([^,;]*))/g)].map((m) => (m[1] !== undefined ? m[1].replace(/""/g, '"') : m[2]))
  return rows.slice(1).map((l) => { const [binId = '', location = '', description = ''] = cells(l); return { binId, location, description } })
}

export function answer({ method, path, query = {}, body = {}, csv }) {
  const p = path.replace(/^\//, '').split('/').map(decodeURIComponent)
  const q = Object.fromEntries(Object.entries(query).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => [k, String(v)]))
  const user = USERS.find((u) => u.userId === state.user)
  if (!user?.userId) return fail(401, 'NOT_LINKED', 'Your Microsoft account is not linked to a portal user. Ask your administrator to add you in Users.')
  if (p[0] === 'me') { const { note, ...u } = user; return ok({ success: true, user: u }) }

  const access = user.companies[q.company], co = state.companies[q.company]
  if (!access || !co) return fail(403, 'NO_ACCESS', `You have no portal access in ${q.company || 'this company'}.`)
  if (COUNTING.includes(p[0]) && !(access.admin || access.countSupervisor)) return fail(403, 'NO_ACCESS', 'Counting is for count supervisors. Ask your administrator to make you one in Users.')
  const mayUse = (store) => access.admin || access.stores.includes('*') || access.stores.includes(store)
  const store = (method === 'GET' ? q.store : body.store || '')?.trim().toUpperCase() || ''
  const visible = co.counts.filter((c) => mayUse(c.store))
  const who = rules.portal(user.userId)

  switch (p[0]) {
    case 'stores': return ok(co.stores.filter((s) => mayUse(s.id)).map(({ id, name }) => ({ id, name })).sort((a, b) => rules.natural(a.id, b.id)))
    case 'locations': {
      const s = co.stores.find((x) => x.id === store)
      if (!s || !mayUse(store)) return fail(403, 'NO_ACCESS', `You can't see ${store}.`)
      return s.locations ? ok(s.locations) : fail(409, 'NOT_READ', `The locations of ${store} could not be read.`)
    }
    case 'counters': return mayUse(store) ? ok(rules.countersOf(co, store).map(({ userId, name }) => ({ userId, name }))) : fail(403, 'NO_ACCESS', `You can't see ${store}.`)
    case 'log': return companyLog(visible, q)
    case 'items':
    case 'item-categories': return items(co, p, method, store, q, body, mayUse)
    case 'counts': break
    default: return NOT_FOUND()
  }

  if (p.length === 1) {
    if (method === 'GET') return ok(visible.filter((c) => !store || c.store === store).sort((a, b) => (a.created < b.created ? 1 : -1)).map(rules.summary))
    if (!mayUse(store) || !co.stores.some((s) => s.id === store)) return fail(403, 'NO_ACCESS', `You can't make counts in ${store}.`)
    return ok(rules.createCount(co, body, who))
  }
  const id = p[1].toUpperCase()
  const c = visible.find((x) => x.countId === id)
  if (!c) return fail(404, 'NO_COUNT', `Count ${id} was not found.`)
  return method === 'GET' ? readCount(co, c, p, q, access) : changeCount(co, c, p, body, csv, access, who)
}

function companyLog(counts, q) {
  const size = views.clampSize(q.size), find = (q.q || '').trim().toLowerCase(), from = Math.max(0, parseInt((q.after || '').replace(/^o:/, ''), 10) || 0)
  const rows = counts.filter((c) => !q.store || c.store === q.store).flatMap((c) => c.log.map((e) => ({ countId: c.countId, ...e })))
    .filter((e) => !find || `${e.countId} ${e.who} ${e.where} ${e.what}`.toLowerCase().includes(find)).sort(newestFirst)
  return ok({ rows: rows.slice(from, from + size), next: from + size < rows.length ? `o:${from + size}` : '', size, searchedTo: null })
}

function items(co, p, method, store, q, body, mayUse) {
  if (!mayUse(store)) return fail(403, 'NO_ACCESS', `You can't make counts in ${store}.`)
  const all = rules.itemsOf(co, store)
  if (p[0] === 'item-categories') return ok(views.categoriesOf(all))
  switch (`${method} ${p[1] || ''}`) {
    case 'GET ': return ok(q.q ? views.searchItems(all, q.q).slice(0, 50).map(itemJson) : [])
    case 'GET list': {
      const match = views.searchItems(all, q.q).map(itemJson)
      if (q.all === '1') return ok({ rows: match.slice(0, rules.MAX_ITEMS), total: match.length, max: rules.MAX_ITEMS })
      const size = parseInt(q.size, 10)
      return ok(views.pageOf(match, q.page, size >= 10 && size <= 500 ? size : 50))
    }
    case 'POST lookup': { const r = views.lookupItems(all, body.ids || []); return ok({ found: r.found.map(itemJson), notFound: r.notFound }) }
    case 'POST preview': return ok({ items: rules.resolveItems(all, body.items || [], body.categories || []).length, max: rules.MAX_ITEMS })
    default: return NOT_FOUND()
  }
}

function readCount(co, c, p, q, access) {
  const op = p[2] || ''
  if (!['log', 'items', 'item-names'].includes(op)) rules.readOnHand(co, c)
  switch (op) {
    case '': {
      const journal = c.journalId && !c.posted
      return ok({
        count: rules.summary(c), bins: c.bins.map(rules.binJson), maxRecounts: rules.MAX_RECOUNTS, pageSize: rules.PAGE_SIZE,
        posting: { canPost: !!access.canPost, allowed: journal ? !!co.allowPosting[c.type] : null, journalNameId: journal ? 'TESTCOUNT' : '', typeText: rules.typeText(c.type), reachable: true },
      })
    }
    case 'items': return ok(c.items.map((i) => itemJson(co.items.find((x) => x.itemId === i))))
    case 'item-names': {
      const ids = c.bins.filter((b) => !q.bin || b.binId === q.bin.toUpperCase()).flatMap((b) => b.versions.flatMap((v) => rules.linesOf(c, b, v.number).map((l) => l.itemId)))
      return ok(Object.fromEntries([...new Set(ids)].map((i) => [i, rules.nameOf(co, i)])))
    }
    case 'latest-lines': return ok(Object.fromEntries(rules.liveBins(c).filter((b) => rules.latest(b) && !rules.latest(b).empty).map((b) => [b.binId, rules.linesOf(c, b, rules.latest(b).number)])))
    case 'log': {
      const find = (q.q || '').trim().toLowerCase()
      const named = q.bin && new RegExp(`(^|[^A-Z0-9._-])${q.bin.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}([^A-Z0-9._-]|$)`)
      const rows = c.log.filter((e) => (!named || named.test(e.what)) && (!find || `${e.who} ${e.where} ${e.what}`.toLowerCase().includes(find)))
        .reverse().sort(newestFirst).map((e) => ({ ...e, what: rules.words(c, e.what) }))
      return ok(q.page ? views.pageOf(rows, q.page, views.clampSize(q.size)) : rows)
    }
    case 'journal-lines': { const rows = views.journalRows(co, c); return ok(q.page ? views.journalPage(rows, q) : rows) }
    case 'location-items': return ok(views.locationItems(co, c, q))
    case 'review-items': return ok(views.reviewItems(co, c, q))
    case 'bins': return p[4] === 'versions' ? ok(rules.linesOf(c, { binId: p[3].toUpperCase() }, Number(p[5]))) : NOT_FOUND()
    default: return NOT_FOUND()
  }
}

function changeCount(co, c, p, body, csv, access, who) {
  const [, , op, bin, binOp] = p
  if (op === 'bins' && !bin) return ok(rules.addBins(c, body.bins || [], body.firstRow || 1, who))
  if (op === 'bins' && bin === 'upload') return ok(rules.addBins(c, parseCsv(csv || ''), 2, who))
  const lines = () => views.journalRows(co, c).length
  const action = {
    'bins delete': () => rules.deleteBin(c, bin, who), 'bins restore': () => rules.restoreBin(c, bin, who), 'bins empty': () => rules.markEmpty(c, bin, who),
    'bins release': () => rules.releaseBin(c, bin, !!body.keep, who), 'bins accept': () => rules.accept(c, bin, body.version || 0, who),
    assign: () => rules.assign(co, c, body.bins, body.userId, who), release: () => rules.release(c, who), cancel: () => rules.cancel(c, who),
    recount: () => rules.recount(c, body.bins || null, who), 'accept-all': () => rules.acceptAll(c, who), hold: () => rules.hold(c, !!body.hold, who),
    journal: () => rules.createJournal(co, c, lines, who), 'rewrite-journal': () => rules.rewriteJournal(co, c, lines, who),
    post: () => {
      if (!access.canPost) throw new rules.Refused(403, 'NO_POST_RIGHT', 'You can\'t post journals. Ask an admin for "Can post journals".')
      return rules.post(co, c, who)
    },
  }[op === 'bins' ? `bins ${binOp}` : op]
  return action ? ok(action()) : NOT_FOUND()
}

/** The backend for data/api.js: {method, path, query, body, csv} -> {status, body}. */
export async function call(req) {
  await new Promise((r) => { setTimeout(r, DELAY_MS) })
  load()
  for (const co of Object.values(state.companies)) co.counts.forEach(rules.postDue)
  let res
  try { res = answer(req) } catch (e) {
    if (!(e instanceof rules.Refused)) throw e
    res = fail(e.status, e.code, e.message)
  }
  save()
  return structuredClone(res) // as if it came over the network: the page never holds the data itself
}

// ---------- for the test strip only ----------
export const testing = {
  users: USERS,
  user: () => load().user,
  setUser(id) { load().user = id; save() },
  reset() { state = seed(); save() },
  /**
   * Stands in for the handhelds: counts every bin of a count that still waits for one, with the made-up stock of its
   * location, every fourth line one piece short. Answers how many bins.
   */
  countWaiting(company, countId) {
    load()
    const co = state.companies[company], c = co?.counts.find((x) => x.countId === countId)
    if (!c || !['Counting', 'WaitingForRecounts'].includes(rules.stateOf(c))) return 0
    const waiting = rules.liveBins(c).filter((b) => ['NotStarted', 'Counting', 'RecountRequested'].includes(b.state))
    for (const loc of new Set(waiting.map((b) => b.location))) {
      const bins = waiting.filter((b) => b.location === loc)
      const stock = co.stock.filter((s) => s.store === c.store && (!loc || s.loc === loc) && (c.type !== 'Cycle' || c.items.includes(s.itemId)))
      bins.forEach((b, i) => {
        const lines = stock.filter((_, k) => k % bins.length === i).map(({ store, loc: at, itemId, onHand, ...dims }, k) => rules.line(itemId,
          k % 4 === 3 && onHand > 1 ? onHand - 1 : onHand, co.items.find((x) => x.itemId === itemId).unit, { ...dims, wmsLocationId: at }))
        const counter = b.claimedBy || b.assignedTo || rules.countersOf(co, c.store)[0]?.userId || 'TESTER2'
        rules.submit(c, b.binId, lines, 'TEST-HH-01', rules.handheld(counter))
      })
    }
    save()
    return waiting.length
  },
}
