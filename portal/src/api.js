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

let onSignedOut = () => {}
/** Called when any call answers 401 (the session has ended): the app shows the sign-in page. */
export function setOnSignedOut(fn) { onSignedOut = fn }

async function call(method, path, { company, query, body, csv } = {}) {
  const q = new URLSearchParams()
  if (company) q.set('company', company)
  Object.entries(query || {}).forEach(([k, v]) => { if (v !== undefined && v !== null && v !== '') q.set(k, v) })
  const qs = q.toString()
  const init = { method, credentials: 'same-origin', headers: { Accept: 'application/json' } }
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
    if (res.status === 401 && path !== '/signin' && path !== '/me') onSignedOut()
    throw err
  }
  return data
}

const enc = encodeURIComponent
const cp = (id) => `/counts/${enc(id)}`

export const api = {
  // sign-in
  me: () => call('GET', '/me'),
  signIn: (userId, pin) => call('POST', '/signin', { body: { userId, pin } }),
  signOut: () => call('POST', '/signout'),

  // counts
  stores: (company) => call('GET', '/stores', { company }),
  counts: (company, store) => call('GET', '/counts', { company, query: { store } }),
  createCount: (company, body) => call('POST', '/counts', { company, body }),
  count: (company, id) => call('GET', cp(id), { company }),
  version: (company, id, bin, n) => call('GET', `${cp(id)}/bins/${enc(bin)}/versions/${n}`, { company }),
  countLog: (company, id) => call('GET', `${cp(id)}/log`, { company }),
  addBins: (company, id, bins) => call('POST', `${cp(id)}/bins`, { company, body: { bins, firstRow: 1 } }),
  uploadBins: (company, id, csv) => call('POST', `${cp(id)}/bins/upload`, { company, csv }),
  deleteBin: (company, id, bin) => call('POST', `${cp(id)}/bins/${enc(bin)}/delete`, { company }),
  restoreBin: (company, id, bin) => call('POST', `${cp(id)}/bins/${enc(bin)}/restore`, { company }),
  release: (company, id) => call('POST', `${cp(id)}/release`, { company }),
  cancel: (company, id) => call('POST', `${cp(id)}/cancel`, { company }),
  recount: (company, id, bins) => call('POST', `${cp(id)}/recount`, { company, body: { bins } }),
  acceptBin: (company, id, bin, version) => call('POST', `${cp(id)}/bins/${enc(bin)}/accept`, { company, body: { version } }),
  acceptAll: (company, id) => call('POST', `${cp(id)}/accept-all`, { company }),
  overlaps: (company, id) => call('GET', `${cp(id)}/overlaps`, { company }),
  decide: (company, id, stockKey, otherCountId, decision) => call('POST', `${cp(id)}/overlaps`, { company, body: { stockKey, otherCountId, decision } }),
  journal: (company, id) => call('POST', `${cp(id)}/journal`, { company }),
  journalLines: (company, id) => call('GET', `${cp(id)}/journal-lines`, { company }),
  post: (company, id) => call('POST', `${cp(id)}/post`, { company }),
  hold: (company, id, hold) => call('POST', `${cp(id)}/hold`, { company, body: { hold } }),
  log: (company) => call('GET', '/log', { company }),

  // admin
  users: (company) => call('GET', '/admin/users', { company }),
  unlock: (company, userId) => call('POST', `/admin/users/${enc(userId)}/unlock`, { company }),
  status: (company) => call('GET', '/admin/status', { company }),
  setup: (company) => call('GET', '/admin/setup', { company }),
  saveSetup: (company, body) => call('POST', '/admin/setup', { company, body }),
}

export const templateUrl = `${BASE}/bins-template`
