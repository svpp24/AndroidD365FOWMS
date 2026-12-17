// Every call the count pages make, with the same names as today's portal (portal/src/api.js). Two backends answer them:
// made-up data (mock/server.js) or the middleware's /api/portal-api/... calls through a connector (connector.js), chosen
// when the app is built by VITE_DATA. Pages never know which one it is.
export const MOCK = import.meta.env.VITE_DATA !== 'connector'
// Loaded on first use, so a build for the middleware carries no made-up data.
const backend = () => (import.meta.env.VITE_DATA !== 'connector' ? import('./mock/server.js') : import('./connector.js'))

export class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || (status ? `The server answered ${status}.` : 'The server could not be reached.'))
    this.status = status
    this.errorCode = body?.errorCode || ''
    this.payload = body?.payload
  }
}

let onNoAccess = () => {}
/** Called when a call answers 401 (no portal user for this Microsoft account): the app shows the page that says so. */
export function setOnNoAccess(fn) { onNoAccess = fn }

async function call(method, path, { company, query, body, csv } = {}) {
  const wanted = Object.fromEntries(Object.entries({ company, ...query }).filter(([, v]) => v !== undefined && v !== null && v !== ''))
  let res
  try { res = await (await backend()).call({ method, path, query: wanted, body: method === 'POST' && csv === undefined ? body ?? {} : body, csv }) } catch (e) {
    console.error(e)
    throw new ApiError(0, null)
  }
  if (res.status >= 400 || res.body?.success === false) {
    const err = new ApiError(res.status, res.body)
    if (res.status === 401) onNoAccess(err)
    throw err
  }
  return res.body
}

const enc = encodeURIComponent
const cp = (id) => `/counts/${enc(id)}`
const bp = (id, bin) => `${cp(id)}/bins/${enc(bin)}`

export const api = {
  me: () => call('GET', '/me'),
  stores: (company) => call('GET', '/stores', { company }),
  locations: (company, store) => call('GET', '/locations', { company, query: { store } }),
  // Who can count in a store.
  counters: (company, store) => call('GET', '/counters', { company, query: { store } }),
  // One page of the company's log: after, size, q, store.
  log: (company, query) => call('GET', '/log', { company, query }),

  // A store's items, to choose a cycle count's.
  itemCategories: (company, store) => call('GET', '/item-categories', { company, query: { store } }),
  lookupItems: (company, store, ids) => call('POST', '/items/lookup', { company, body: { store, ids } }),
  // One page, or every match with all: 1.
  listItems: (company, store, query) => call('GET', '/items/list', { company, query: { store, ...query } }),
  cyclePreview: (company, store, items, categories) => call('POST', '/items/preview', { company, body: { store, items, categories } }),

  // Counts
  counts: (company, store) => call('GET', '/counts', { company, query: { store } }),
  createCount: (company, body) => call('POST', '/counts', { company, body }),
  count: (company, id) => call('GET', cp(id), { company }),
  countItems: (company, id) => call('GET', `${cp(id)}/items`, { company }),
  // One page of a count's log, newest first: page, size, q, bin.
  countLogPage: (company, id, query) => call('GET', `${cp(id)}/log`, { company, query }),
  release: (company, id) => call('POST', `${cp(id)}/release`, { company }),
  cancel: (company, id) => call('POST', `${cp(id)}/cancel`, { company }),

  // Its bins
  addBins: (company, id, bins) => call('POST', `${cp(id)}/bins`, { company, body: { bins, firstRow: 1 } }),
  uploadBins: (company, id, csv) => call('POST', `${cp(id)}/bins/upload`, { company, csv }),
  deleteBin: (company, id, bin) => call('POST', `${bp(id, bin)}/delete`, { company }),
  restoreBin: (company, id, bin) => call('POST', `${bp(id, bin)}/restore`, { company }),
  markEmpty: (company, id, bin) => call('POST', `${bp(id, bin)}/empty`, { company }),
  releaseBin: (company, id, bin, keep) => call('POST', `${bp(id, bin)}/release`, { company, body: { keep } }),
  // Who counts these bins ('' = anyone).
  assignBins: (company, id, bins, userId) => call('POST', `${cp(id)}/assign`, { company, body: { bins, userId } }),
  version: (company, id, bin, n) => call('GET', `${bp(id, bin)}/versions/${n}`, { company }),
  itemNames: (company, id, bin) => call('GET', `${cp(id)}/item-names`, { company, query: { bin } }),

  // Review
  recount: (company, id, bins) => call('POST', `${cp(id)}/recount`, { company, body: { bins } }),
  acceptBin: (company, id, bin, version) => call('POST', `${bp(id, bin)}/accept`, { company, body: { version } }),
  acceptAll: (company, id) => call('POST', `${cp(id)}/accept-all`, { company }),
  // The review's items: a page of them, or (item) one item's locations and bins.
  reviewItems: (company, id, query) => call('GET', `${cp(id)}/review-items`, { company, query }),
  // Items by location a page at a time: page, size, filter, q, loc ('~' = no location), sort, dir; all=1 for Excel.
  locationItems: (company, id, query) => call('GET', `${cp(id)}/location-items`, { company, query }),

  // Journal
  journal: (company, id) => call('POST', `${cp(id)}/journal`, { company }),
  journalLines: (company, id, query) => call('GET', `${cp(id)}/journal-lines`, { company, query }),
  post: (company, id) => call('POST', `${cp(id)}/post`, { company }),
  rewriteJournal: (company, id) => call('POST', `${cp(id)}/rewrite-journal`, { company }),
  hold: (company, id, hold) => call('POST', `${cp(id)}/hold`, { company, body: { hold } }),
}
