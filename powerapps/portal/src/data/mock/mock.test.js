// npm test: the made-up middleware behaves like the real one where the pages depend on it.
import assert from 'node:assert/strict'
import { beforeEach, test } from 'node:test'
import { call, testing } from './server.js'

const get = async (path, query = {}) => (await call({ method: 'GET', path, query: { company: 'TEST', ...query } }))
const post = async (path, body = {}, more = {}) => (await call({ method: 'POST', path, query: { company: 'TEST' }, body, ...more }))
const count = async (id) => (await get(`/counts/${id}`)).body
beforeEach(() => testing.reset())

test('the test counts are in the states the handheld test data says', async () => {
  const list = (await get('/counts')).body
  const state = Object.fromEntries(list.map((c) => [c.countId.slice(-4), c.state]))
  assert.deepEqual(state, {
    '0001': 'Counting', '0002': 'Counting', '0003': 'Counting', '0004': 'Counting', '0005': 'Counting', '0006': 'WaitingForRecounts', '0007': 'Counting', '0008': 'ToReview', '0009': 'Cancelled', '0010': 'Counting',
    '0011': 'Draft', '0012': 'Accepted', '0013': 'JournalWaiting', '0014': 'JournalWaiting', '0015': 'JournalCreated', '0016': 'JournalCreated', '0017': 'Posted', '0018': 'ToReview', '0019': 'ToReview', '0020': 'JournalCreated', '0021': 'JournalCreated',
  })
  const five = list.find((c) => c.countId === 'TEST-C-0005').binCounts
  assert.deepEqual(five, { total: 7, notStarted: 2, counting: 1, counted: 1, empty: 1, recount: 1, accepted: 1, deleted: 1 })
  assert.equal(list.find((c) => c.countId === 'TEST-C-0007').binCounts.total, 60)
})

test('a count goes from new to posted', async () => {
  const bins = ['A-01', 'A-02', 'B-01', 'COLDROOM'].map((location, i) => ({ binId: `n-${i}`, location }))
  const made = await post('/counts', { store: 'TEST-01', type: 'WallToWall', bins, release: true })
  const id = made.body.countId
  assert.equal(id, 'TEST-01-C-0001')
  assert.equal((await post(`/counts/${id}/journal`)).body.errorCode, 'NOT_ACCEPTED')
  assert.equal(testing.countWaiting('TEST', id), 4)
  assert.equal((await count(id)).count.state, 'ToReview')
  assert.ok((await count(id)).count.varianceLines > 0)
  await post(`/counts/${id}/recount`, { bins: ['N-0'] })
  assert.equal((await count(id)).count.state, 'WaitingForRecounts')
  testing.countWaiting('TEST', id)
  await post(`/counts/${id}/accept-all`)
  assert.equal((await count(id)).count.state, 'Accepted')
  const j = await post(`/counts/${id}/journal`)
  assert.match(j.body.journalId, /^TESTJ-/)
  assert.equal((await post(`/counts/${id}/bins/N-1/delete`)).body.errorCode, 'COUNT_CLOSED')
  assert.equal((await post(`/counts/${id}/post`)).body.started, true)
})

test('bins: delete, restore, release with and without the lines', async () => {
  const at = '/counts/TEST-C-0005/bins'
  assert.equal((await post(`${at}/ST-1/delete`)).body.removed, true)
  assert.equal((await post(`${at}/ST-3/delete`)).body.removed, false)
  await post(`${at}/ST-3/restore`)
  const kept = (await post(`${at}/ST-2/release`, { keep: true })).body.kept
  assert.equal(kept, 3)
  const bin = (await count('TEST-C-0005')).bins.find((b) => b.binId === 'ST-2')
  assert.equal(bin.state, 'Counted')
  assert.equal(bin.versions[0].countedBy, 'TESTER2')
  assert.equal((await get(`${at}/ST-2/versions/1`)).body.length, 3)
})

test('rights: other stores, no counting right, no posting right, no portal user', async () => {
  testing.setUser('TESTSUP2')
  assert.deepEqual([...new Set((await get('/counts')).body.map((c) => c.store))], ['TEST-02'])
  assert.equal((await get('/counts/TEST-C-0001')).status, 404)
  testing.setUser('TESTER1')
  assert.equal((await get('/counts')).status, 403)
  testing.setUser('TESTSUP')
  assert.equal((await post('/counts/TEST-C-0015/post')).body.errorCode, 'NO_POST_RIGHT')
  testing.setUser('')
  assert.equal((await get('/counts')).status, 401)
})

test('five recounts are the most; the journal writes stock nobody found as 0', async () => {
  const r = await post('/counts/TEST-C-0018/recount', { bins: ['A-01-ALL'] })
  assert.equal(r.body.errorCode, 'MAX_RECOUNTS')
  const j = (await get('/counts/TEST-C-0012/journal-lines', { page: 1 })).body
  assert.ok(j.summary.missingCount > 0 && j.summary.otherStockCount > 0)
  const missing = (await get('/counts/TEST-C-0012/journal-lines', { page: 1, nf: 'missing' })).body.rows
  assert.ok(missing.every((x) => x.counted === 0 && x.notFound))
})

test('pages of a large count, and a bins file', async () => {
  const p = (await get('/counts/TEST-C-0019/review-items', { page: 2, size: 25, sort: 'qty', dir: -1 })).body
  assert.equal(p.page, 2)
  assert.equal(p.rows.length, 25)
  assert.ok(p.total > 100)
  const up = await post('/counts/TEST-C-0011/bins/upload', undefined, { csv: 'Bin,Location,Description\r\nx1,A-01,"One, two"\r\nx1,A-01,\r\nbad id!,A-01,' })
  assert.deepEqual([up.body.added, up.body.duplicates, up.body.errors.length], [1, 1, 1])
  assert.equal((await count('TEST-C-0011')).bins.find((b) => b.binId === 'X1').description, 'One, two')
  assert.equal((await post('/counts/TEST-C-0011/bins/upload', undefined, { csv: 'x1,A-01' })).body.errorCode, 'BAD_FILE')
})
