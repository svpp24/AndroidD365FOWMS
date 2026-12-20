// Every call to the middleware's portal API (docs/portal-api.md). Same origin, cookie session.
export const BASE = '/api/portal-api'

export class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || (status ? `The server answered ${status}.` : 'The server could not be reached.'))
    this.status = status
    this.errorCode = body?.errorCode || ''
    this.payload = body?.payload
  }
}

// Signed out after 30 minutes without use, and 12 hours after signing in (user, 6 Dec 2026). Use is a click, key, scroll or
// touch in any portal tab (kept in localStorage, shared by the tabs); every call tells the middleware how long since the
// last one, so the page's own refreshes do not keep a session open.
const USED = 'hsmo.portal.usedAt', SIGNED_IN = 'hsmo.portal.signedInAt'
const IDLE_MS = 30 * 60 * 1000, LIMIT_MS = 12 * 60 * 60 * 1000
const readTime = (k) => { try { return Number(localStorage.getItem(k)) || 0 } catch { return 0 } }
const writeTime = (k, t) => { try { localStorage.setItem(k, String(t)) } catch { /* private mode: this tab only */ } }
let usedAt = Date.now() // opening or reloading the page is use
let written = 0
const used = () => { usedAt = Date.now(); if (usedAt - written > 5000) { written = usedAt; writeTime(USED, usedAt) } }
if (typeof window !== 'undefined') {
  for (const e of ['pointerdown', 'keydown', 'wheel', 'touchstart']) window.addEventListener(e, used, { capture: true, passive: true })
  used()
}
const idleMs = () => Math.max(0, Date.now() - Math.max(usedAt, readTime(USED)))
/** Why the session ended, when the browser can tell (said once; nothing after the Sign out button); null otherwise. */
export function signedOutReason() {
  const at = readTime(SIGNED_IN)
  if (!at) return null
  const why = idleMs() >= IDLE_MS ? 'You were signed out after 30 minutes without use.'
    : Date.now() - at >= LIMIT_MS ? 'You were signed out 12 hours after signing in.' : null
  if (why) { try { localStorage.removeItem(SIGNED_IN) } catch { /* nothing kept */ } }
  return why
}

/** How long until the session ends, and why: {ms, limit} (limit = the 12 hours, which use cannot extend). */
export function sessionLeft() {
  const idleLeft = IDLE_MS - idleMs()
  const at = readTime(SIGNED_IN)
  const limitLeft = at ? at + LIMIT_MS - Date.now() : Infinity
  return limitLeft < idleLeft ? { ms: limitLeft, limit: true } : { ms: idleLeft, limit: false }
}
/** The time ran out in this page: show the sign-in page, saying why. */
export function sessionEnded() {
  const why = signedOutReason() || 'You were signed out after 30 minutes without use.'
  onSignedOut(why)
  call('POST', '/signout').catch(() => { /* the session is gone either way */ })
}

let onSignedOut = () => {}
/** Called when any call answers 401 (the session has ended): the app shows the sign-in page. */
export function setOnSignedOut(fn) { onSignedOut = fn }

async function call(method, path, { company, query, body, csv } = {}) {
  const q = new URLSearchParams()
  if (company) q.set('company', company)
  Object.entries(query || {}).forEach(([k, v]) => { if (v !== undefined && v !== null && v !== '') q.set(k, v) })
  const qs = q.toString()
  const init = { method, credentials: 'same-origin', headers: { Accept: 'application/json', 'X-Portal-Idle': String(Math.floor(idleMs() / 1000)) } }
  if (csv !== undefined) { init.headers['Content-Type'] = 'text/csv'; init.body = csv }
  else if (body !== undefined) { init.headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(body) }
  else if (method === 'POST') { init.headers['Content-Type'] = 'application/json'; init.body = '{}' }

  let res
  try { res = await fetch(`${BASE}${path}${qs ? `?${qs}` : ''}`, init) } catch { throw new ApiError(0, null) }
  const text = await res.text()
  let data = null
  try { data = text ? JSON.parse(text) : null } catch { data = null }
  if (!res.ok || (data && data.success === false)) {
    const err = new ApiError(res.status, data)
    if (res.status === 401 && path !== '/signin' && path !== '/me') onSignedOut(signedOutReason() || (err.errorCode === 'SIGNED_OUT_IDLE' ? err.message : null))
    throw err
  }
  return data
}

const enc = encodeURIComponent
const cp = (id) => `/counts/${enc(id)}`

export const api = {
  // sign-in
  me: () => call('GET', '/me'),
  // With MFA (13 Dec 2026) the password step answers { mfa: 'code' | 'setup', mfaToken, ... } and no session yet.
  signIn: async (userId, pin, newPin) => {
    const r = await call('POST', '/signin', { body: newPin ? { userId, pin, newPin } : { userId, pin } })
    if (!r.mfa) { used(); writeTime(USED, usedAt); writeTime(SIGNED_IN, Date.now()) }
    return r
  },
  signInCode: async (mfaToken, code) => {
    const r = await call('POST', '/signin/mfa', { body: { mfaToken, code } })
    used(); writeTime(USED, usedAt); writeTime(SIGNED_IN, Date.now())
    return r
  },
  // The signed-in user's own MFA (13 Dec 2026): recovery codes and a new phone. `proof` = { code } or { freshToken }.
  myMfa: () => call('GET', '/me/mfa'),
  newRecoveryCodes: (proof) => call('POST', '/me/recovery-codes', { body: proof }),
  newAuthenticator: (proof) => call('POST', '/me/authenticator', { body: proof }),
  confirmAuthenticator: (code) => call('POST', '/me/authenticator/confirm', { body: { code } }),
  signOut: () => { try { localStorage.removeItem(SIGNED_IN) } catch { /* nothing kept */ } return call('POST', '/signout') },

  // counts
  stores: (company) => call('GET', '/stores', { company }),
  locations: (company, store) => call('GET', '/locations', { company, query: { store } }),
  workers: (company) => call('GET', '/admin/workers', { company }),
  warehouses: (company) => call('GET', '/admin/warehouses', { company }),
  counts: (company, store) => call('GET', '/counts', { company, query: { store } }),
  // Suggested counts (counting plan phase 5).
  suggestions: (company) => call('GET', '/suggestions', { company }),
  removeSuggestion: (company, store, itemId, removed) => call('POST', '/suggestions/remove', { company, body: { store, itemId, removed } }),
  startSuggested: (company, store) => call('POST', '/suggestions/start', { company, body: { store } }),
  suggestionSetup: (company) => call('GET', '/admin/suggestion-setup', { company }),
  saveSuggestionSetup: (company, body) => call('POST', '/admin/suggestion-setup', { company, body }),
  // Overview (counting plan phase 3): the graphs, and one cause's differences.
  overview: (company, query) => call('GET', '/overview', { company, query }),
  overviewDifferences: (company, query) => call('GET', '/overview/differences', { company, query }),
  createCount: (company, body) => call('POST', '/counts', { company, body }),
  // Cycle counts: the store's items and categories, from the middleware's item copy.
  itemCategories: (company, store) => call('GET', '/item-categories', { company, query: { store } }),
  searchItems: (company, store, q) => call('GET', '/items', { company, query: { store, q } }),
  lookupItems: (company, store, ids) => call('POST', '/items/lookup', { company, body: { store, ids } }),
  // The store's items as a list to tick (9 Dec 2026): one page, or every match with all: 1.
  listItems: (company, store, query) => call('GET', '/items/list', { company, query: { store, ...query } }),
  cyclePreview: (company, store, items, categories) => call('POST', '/items/preview', { company, body: { store, items, categories } }),
  count: (company, id) => call('GET', cp(id), { company }),
  version: (company, id, bin, n) => call('GET', `${cp(id)}/bins/${enc(bin)}/versions/${n}`, { company }),
  countLog: (company, id) => call('GET', `${cp(id)}/log`, { company }),
  // One page of a count's log, newest first (6 Dec 2026): page, size, q, bin.
  countLogPage: (company, id, query) => call('GET', `${cp(id)}/log`, { company, query }),
  latestLines: (company, id) => call('GET', `${cp(id)}/latest-lines`, { company }),
  itemNames: (company, id, bin) => call('GET', `${cp(id)}/item-names`, { company, query: { bin } }),
  countItems: (company, id) => call('GET', `${cp(id)}/items`, { company }),
  addBins: (company, id, bins) => call('POST', `${cp(id)}/bins`, { company, body: { bins, firstRow: 1 } }),
  uploadBins: (company, id, csv) => call('POST', `${cp(id)}/bins/upload`, { company, csv }),
  deleteBin: (company, id, bin) => call('POST', `${cp(id)}/bins/${enc(bin)}/delete`, { company }),
  restoreBin: (company, id, bin) => call('POST', `${cp(id)}/bins/${enc(bin)}/restore`, { company }),
  markEmpty: (company, id, bin) => call('POST', `${cp(id)}/bins/${enc(bin)}/empty`, { company }),
  releaseBin: (company, id, bin, keep) => call('POST', `${cp(id)}/bins/${enc(bin)}/release`, { company, body: { keep } }),
  release: (company, id) => call('POST', `${cp(id)}/release`, { company }),
  cancel: (company, id) => call('POST', `${cp(id)}/cancel`, { company }),
  recount: (company, id, bins) => call('POST', `${cp(id)}/recount`, { company, body: { bins } }),
  recountItem: (company, id, itemId, bins) => call('POST', `${cp(id)}/recount-item`, { company, body: { itemId, bins } }),
  acceptBin: (company, id, bin, version) => call('POST', `${cp(id)}/bins/${enc(bin)}/accept`, { company, body: { version } }),
  acceptAll: (company, id) => call('POST', `${cp(id)}/accept-all`, { company }),
  journal: (company, id) => call('POST', `${cp(id)}/journal`, { company }),
  journalLines: (company, id, query) => call('GET', `${cp(id)}/journal-lines`, { company, query }),
  // Items by location one page at a time (4 Dec 2026): page, size, filter, q, loc ('~' = no location), sort, dir; all=1 for Excel.
  // The review's items: a page of them, or (item) one item's locations and bins.
  reviewItems: (company, id, query) => call('GET', `${cp(id)}/review-items`, { company, query }),
  reviewCauses: (company, id) => call('GET', `${cp(id)}/causes`, { company }),
  // Who can count in a store, and who counts these bins ('' = anyone).
  counters: (company, store) => call('GET', '/counters', { company, query: { store } }),
  assignBins: (company, id, bins, userId) => call('POST', `${cp(id)}/assign`, { company, body: { bins, userId } }),
  locationItems: (company, id, query) => call('GET', `${cp(id)}/location-items`, { company, query }),
  post: (company, id) => call('POST', `${cp(id)}/post`, { company }),
  rewriteJournal: (company, id) => call('POST', `${cp(id)}/rewrite-journal`, { company }),
  hold: (company, id, hold) => call('POST', `${cp(id)}/hold`, { company, body: { hold } }),
  log: (company, query) => call('GET', '/log', { company, query }),
  // Saved counts (18 Dec 2026): set up once, used again by hand, every week or every month.
  savedCounts: (company) => call('GET', '/saved-counts', { company }),
  savedCount: (company, id) => call('GET', `/saved-counts/${enc(id)}`, { company }),
  saveSavedCount: (company, id, body) => call('POST', id ? `/saved-counts/${enc(id)}` : '/saved-counts', { company, body }),
  useSavedCount: (company, id) => call('POST', `/saved-counts/${enc(id)}/use`, { company }),
  pauseSavedCount: (company, id, paused) => call('POST', `/saved-counts/${enc(id)}/pause`, { company, body: { paused } }),
  deleteSavedCount: (company, id) => call('POST', `/saved-counts/${enc(id)}/delete`, { company }),

  // admin: Hub users (the middleware is the master; docs/middleware-v2.md section 3)
  hazardRequests: (company, query) => call('GET', '/admin/hazard/requests', { company, query }),
  hazardRequest: (company, id) => call('GET', `/admin/hazard/requests/${enc(id)}`, { company }),
  hazardSetup: (company) => call('GET', '/admin/hazard/setup', { company }),
  webhooks: (company) => call('GET', '/admin/webhooks', { company }),
  saveWebhook: (company, body) => call('POST', '/admin/webhooks', { company, body }),
  webhookSecret: (company, id) => call('POST', `/admin/webhooks/${enc(id)}/secret`, { company }),
  pingWebhook: (company, id) => call('POST', `/admin/webhooks/${enc(id)}/ping`, { company }),
  deleteWebhook: (company, id) => call('POST', `/admin/webhooks/${enc(id)}/delete`, { company }),
  resendWebhook: (company, id) => call('POST', `/admin/webhooks/requests/${enc(id)}/resend`, { company }),
  users: (company) => call('GET', '/admin/users', { company }),
  // One page (6 Dec 2026): page, size, filter, q, store; with counts and the personnel numbers in use.
  usersPage: (company, query) => call('GET', '/admin/users', { company, query }),
  saveUser: (company, user) => call('POST', '/admin/users', { company, body: user }),
  setPin: (company, userId, pin, mustChange) => call('POST', `/admin/users/${enc(userId)}/pin`, { company, body: { pin, mustChange } }),
  unlock: (company, userId) => call('POST', `/admin/users/${enc(userId)}/unlock`, { company }),
  resetMfa: (company, userId) => call('POST', `/admin/users/${enc(userId)}/reset-mfa`, { company }),
  userModules: (company, userId) => call('GET', `/admin/users/${enc(userId)}/modules`, { company }),
  saveUserModules: (company, userId, list) => call('POST', `/admin/users/${enc(userId)}/modules`, { company, body: list }),

  // admin: devices, licence, setup codes
  devices: (company) => call('GET', '/admin/devices', { company }),
  // One page by name (6 Dec 2026): page, size, filter, q, store; with counts, signed in this week, newest version.
  devicesPage: (company, query) => call('GET', '/admin/devices', { company, query }),
  device: (company, id) => call('GET', `/admin/devices/${enc(id)}`, { company }),
  renameDevice: (company, id, name) => call('POST', `/admin/devices/${enc(id)}/rename`, { company, body: { name } }),
  setDeviceActive: (company, id, active) => call('POST', `/admin/devices/${enc(id)}/active`, { company, body: { active } }),
  licence: (company) => call('GET', '/admin/licence', { company }),
  setupCodes: (company) => call('GET', '/admin/setup-codes', { company }),
  newSetupCode: (company, label, uses, days) => call('POST', '/admin/setup-codes', { company, body: { label, uses, days } }),
  regenerateSetupCode: (company, id) => call('POST', `/admin/setup-codes/${enc(id)}/regenerate`, { company }),
  closeSetupCode: (company, id) => call('POST', `/admin/setup-codes/${enc(id)}/close`, { company }),

  // admin: menus and module switches
  menus: (company) => call('GET', '/admin/menus', { company }),
  saveMenu: (company, menu) => call('POST', '/admin/menus', { company, body: menu }),
  deleteMenu: (company, id) => call('POST', `/admin/menus/${enc(id)}/delete`, { company }),
  switches: (company) => call('GET', '/admin/switches', { company }),
  saveSwitches: (company, list) => call('POST', '/admin/switches', { company, body: list }),

  // feedback (any portal user, their stores)
  badges: (company) => call('GET', '/badges', { company }),
  // One page, newest first (6 Dec 2026): status (open, New, InProgress, Done, WontDo, all), type, store, page, size.
  feedback: (company, query) => call('GET', '/feedback', { company, query }),
  answerFeedback: (company, id, status, response) => call('POST', `/feedback/${enc(id)}`, { company, body: { status, response } }),

  // admin: operations, health, sync
  // Documents (Portal/Documents.cs): kind = po | to | adjustment | bom.
  documents: (company, kind, store) => call('GET', '/documents', { company, query: { kind, store } }),
  document: (company, key) => call('GET', `/documents/${enc(key)}`, { company }),
  documentPick: (company, what, query) => call('GET', `/documents/pick/${what}`, { company, query }),
  createDocument: (company, body) => call('POST', '/documents', { company, body }),
  postDocument: (company, key) => call('POST', `/documents/${enc(key)}/post`, { company }),
  failedPostings: (company) => call('GET', '/admin/failed-postings', { company }),
  retryPosting: (company, id) => call('POST', `/admin/failed-postings/${enc(id)}/retry`, { company }),
  cancelPosting: (company, id) => call('POST', `/admin/failed-postings/${enc(id)}/cancel`, { company }),
  // One page, worst first, with the tiles (6 Dec 2026): page, size, store.
  deviceHealth: (company, query) => call('GET', '/admin/device-health', { company, query }),
  itemSync: (company) => call('GET', '/admin/item-sync', { company }),
  // Data inquiry: one page of the item copy's rows (area ITEMS, BARCODES, VARIANTS, UNITS, CATEGORIES).
  dataInquiry: (company, query) => call('GET', '/admin/data', { company, query }),
  readItems: (company, kind, store, force) => call('POST', '/admin/item-sync/read', { company, body: { kind, store, force: !!force } }),
  runItemSync: (company) => call('POST', '/admin/item-sync/run', { company }),
  deviceSyncs: (company) => call('GET', '/admin/item-sync/devices', { company }),
  setItemSyncMethod: (company, rowVersions) => call('POST', '/admin/item-sync/method', { company, body: { rowVersions } }),
  clearItemSync: (company) => call('POST', '/admin/item-sync/clear', { company }),
  saveItemSchedule: (company, syncMinutes, fullHours, mastersMinutes, at = {}) => call('POST', '/admin/item-sync/schedule', { company, body: { syncMinutes, fullHours, mastersMinutes, ...at } }),
  // The middleware's copies of D365FO's workers, warehouses, store names and locations: each synced on its own schedule.
  copies: (company) => call('GET', '/admin/copies', { company }),
  syncCopy: (company, set, full) => call('POST', `/admin/copies/${enc(set)}/${full ? 'full' : 'sync'}`, { company }),
  // What the handhelds keep, how often each kind of data syncs, and the fleet's last and next times.
  handheldData: (company) => call('GET', '/admin/handheld-data', { company }),
  saveHandheldData: (company, settings) => call('POST', '/admin/handheld-data', { company, body: settings }),
  saveCopySchedule: (company, set, syncMinutes, fullHours, at = {}) => call('POST', `/admin/copies/${enc(set)}/schedule`, { company, body: { syncMinutes, fullHours, ...at } }),
  status: (company) => call('GET', '/admin/status', { company }),
  setup: (company, fresh) => call('GET', '/admin/setup', { company, query: { fresh: fresh ? '1' : '' } }),
  countSettings: (company) => call('GET', '/admin/count-settings', { company }),
  // Count rules (counting plan parts B and C): portal admins only.
  countReasons: (company) => call('GET', '/admin/count-reasons', { company }),
  saveCountReasons: (company, setup) => call('POST', '/admin/count-reasons', { company, body: setup }),
  reviewReasons: (company, id) => call('GET', `${cp(id)}/reasons`, { company }),
  setReason: (company, id, key, reason) => call('POST', `${cp(id)}/reason`, { company, body: { key, reason } }),
  countRules: (company) => call('GET', '/admin/count-rules', { company }),
  saveCountRules: (company, body) => call('POST', '/admin/count-rules', { company, body }),
  previewCountRules: (company, countId, rules) => call('POST', '/admin/count-rules/preview', { company, body: { countId, rules } }),
  takeBack: (company, id, key) => call('POST', `${cp(id)}/take-back`, { company, body: { key } }),
  saveCountSettings: (company, body) => call('POST', '/admin/count-settings', { company, body }),
  cleanup: (company) => call('GET', '/admin/cleanup', { company }),
  saveCleanup: (company, body) => call('POST', '/admin/cleanup', { company, body }),
  runCleanup: (company) => call('POST', '/admin/cleanup/run', { company }),
}

export const templateUrl = `${BASE}/bins-template`
/** The picture of a feedback, as an <img> source (same origin, the cookie goes with it). */
export const feedbackPictureUrl = (company, id) => `${BASE}/feedback/${enc(id)}/picture?company=${enc(company)}`
