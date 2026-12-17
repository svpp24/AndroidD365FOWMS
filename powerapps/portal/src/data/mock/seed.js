// The made-up data the portal starts with. No customer data: every name, item and number here is invented.
// TEST-C-0001 to 0010 mirror powerapps/dataverse/test_data.py, so the portal and the handheld show the same counts;
// 0011 and on are the states the handheld never sees (drafts, reviews with variances, journals).
import { accept, acceptAll, cancel, claim, clock, deleteBin, emptyCount, handheld, hold, line, portal, readOnHand, recount, release, resolveItems, submit, itemsOf, createJournal, releaseBin } from './rules.js'
import { journalRows } from './views.js'

export const USERS = [
  { userId: 'TESTADM', name: 'Test Administrator', note: 'Admin, all stores, two companies, can post', defaultCompany: 'TEST', companies: { TEST: { admin: true, stores: ['*'], canPost: true, countSupervisor: true }, TST2: { admin: true, stores: ['*'], canPost: false, countSupervisor: true } } },
  { userId: 'TESTSUP', name: 'Test Supervisor', note: 'Count supervisor of both stores, can\'t post', defaultCompany: 'TEST', companies: { TEST: { admin: false, stores: ['TEST-01', 'TEST-02'], canPost: false, countSupervisor: true } } },
  { userId: 'TESTSUP2', name: 'Test Supervisor of the second store only', note: 'One store', defaultCompany: 'TEST', companies: { TEST: { admin: false, stores: ['TEST-02'], canPost: true, countSupervisor: true } } },
  { userId: 'TESTER1', name: 'Test Counter One', note: 'Not a count supervisor: refused', defaultCompany: 'TEST', companies: { TEST: { admin: false, stores: ['TEST-01'], canPost: false, countSupervisor: false } } },
  { userId: '', name: 'Nobody', note: 'A Microsoft account the portal doesn\'t know', companies: {} },
]

const ONE = 'TEST-01', TWO = 'TEST-02'
const item = (itemId, name, unit, category, cost, stores = [ONE]) => ({ itemId, name, unit, category, cost, stores })
const ITEMS = [
  item('T1001', 'Test rice 5 kg', 'BAG', 'Food > Dry goods', 21.5),
  item('T1002', 'Test sugar 1 kg', 'PCS', 'Food > Dry goods', 3.25),
  item('T1003', 'Test oil 1.5 l', 'PCS', 'Food > Dry goods', 11.75),
  item('T1004', 'Test water 500 ml', 'PCS', 'Food > Drinks', 0.55),
  item('T1005', 'Test milk 1 l, counted by batch', 'PCS', 'Food > Chilled', 4.1),
  item('T1006', 'Test yoghurt, counted by batch', 'PCS', 'Food > Chilled', 1.9),
  item('T1007', 'Test phone, counted by serial number', 'PCS', 'Electronics', 899),
  item('T1008', 'Test soap', 'PCS', 'Household > Cleaning', 2.2),
  item('T1009', 'Test tissue', 'PCS', 'Household > Paper', 1.35),
  item('T1010', 'Test biscuit with a long name, to see that the whole name wraps on the handheld', 'PCS', 'Food > Snacks', 5),
  item('T1011', 'Test cheese by weight', 'KG', 'Food > Chilled', 42.8),
  item('T1012', 'Test coffee 200 g', 'PCS', 'Food > Drinks', null), // D365FO has no cost for it
  item('T1013', 'Test shirt, with sizes and colours', 'PCS', 'Clothing', 35),
  item('T1014', 'Test medicine, batch and serial number', 'PCS', 'Pharmacy', 64),
  item('T1016', 'Test juice 250 ml, three units', 'PCS', 'Food > Drinks', 1.1),
  item('T1017', 'Test item without a barcode', 'PCS', '', 7),
  item('T1018', 'Test "quoted" tea & coffee, 50% off / 12 x 10 g', 'PCS', 'Food > Drinks', 9.9),
  item('T2001', 'Second store sugar 2 kg', 'BAG', 'Food > Dry goods', 6.4, [TWO]),
  item('T2002', 'Second store salt 500 g', 'PCS', 'Food > Dry goods', 1.2, [TWO]),
  // Enough items for more than one page.
  ...Array.from({ length: 160 }, (_, i) => item(`T${3001 + i}`, `Test shelf item ${i + 1}`, 'PCS', ['Food > Snacks', 'Food > Drinks', 'Household > Cleaning', 'Household > Paper'][i % 4], 1 + (i % 20) * 0.75)),
]

const held = (loc, itemId, onHand, dims = {}, store = ONE) => ({ store, loc, itemId, onHand, ...dims })
const batch = (inventBatchId) => ({ inventBatchId })
const serial = (inventSerialId) => ({ inventSerialId })
const shirt = (inventSizeId, inventColorId) => ({ inventSizeId, inventColorId })
const STOCK = [
  held('A-01', 'T1001', 14), held('A-01', 'T1002', 40), held('A-01', 'T1003', 12), held('A-01', 'T1005', 8, batch('TB-01')), held('A-01', 'T1005', 6, batch('TB-02')), held('A-01', 'T1010', 24),
  held('A-02', 'T1001', 5), held('A-02', 'T1004', 120), held('A-02', 'T1007', 1, serial('SN-0001')), held('A-02', 'T1007', 1, serial('SN-0002')), held('A-02', 'T1008', 30), held('A-02', 'T1009', 18),
  held('A-02', 'T1013', 4, shirt('M', 'Blue')), held('A-02', 'T1013', 2, shirt('L', 'Red')), held('A-02', 'T1012', 9),
  held('COLDROOM', 'T1011', 12.5), held('COLDROOM', 'T1006', 20, batch('YB-07')), held('COLDROOM', 'T1005', 10, batch('TB-02')), held('COLDROOM', 'T1014', 1, { ...batch('MB-1'), ...serial('MS-1') }),
  ...Array.from({ length: 160 }, (_, i) => held('B-01', `T${3001 + i}`, (i * 7) % 50 + 1)),
  held('SHOP', 'T2001', 30, {}, TWO), held('SHOP', 'T2002', 75, {}, TWO),
]

const WORKERS = [
  { userId: 'TESTER1', name: 'Test Counter One', stores: [ONE], active: true }, { userId: 'TESTER2', name: 'Test Counter Two', stores: [ONE, TWO], active: true },
  { userId: 'TESTSUP', name: 'Test Supervisor', stores: [ONE, TWO], active: true }, { userId: 'TESTER9', name: 'Test Counter, no longer active', stores: [ONE], active: false },
]

const company = (id, more) => ({ id, stores: [], items: [], stock: [], workers: [], counts: [], numbers: {}, journalNumber: 100, allowPosting: { Hazard: false, WallToWall: true, Cycle: true }, ...more })
const L = (itemId, quantity, dims) => line(itemId, quantity, ITEMS.find((i) => i.itemId === itemId).unit, dims)
const ADM = portal('TESTADM'), SUP = portal('TESTSUP')
const HH1 = handheld('TESTER1'), HH2 = handheld('TESTER2')
const D1 = 'TEST-HH-01', D2 = 'TEST-HH-02'

export function seed() {
  const start = Date.now()
  /** Runs fn as if it were that many hours ago. */
  const ago = (hours, fn) => { clock.at = start - hours * 3600000; try { return fn() } finally { clock.at = null } }
  const dueIn = (days) => { const d = new Date(start + days * 86400000); d.setHours(12, 0, 0, 0); return d.toISOString() }
  const co = company('TEST', {
    stores: [{ id: ONE, name: 'Test store one', locations: ['A-01', 'A-02', 'B-01', 'COLDROOM'] }, { id: TWO, name: 'Test store two, with a longer name to see that it wraps', locations: ['SHOP'] }],
    items: ITEMS, stock: STOCK, workers: WORKERS,
  })
  const tst2 = company('TST2', { stores: [{ id: 'TST2-01', name: 'Test store whose locations can\'t be read', locations: null }, { id: 'TST2-02', name: 'Test store without locations', locations: [] }], workers: [{ userId: 'TESTER2', name: 'Test Counter Two', stores: ['TST2-01', 'TST2-02'], active: true }] })

  let n = 0
  /** A count made in the portal that many hours ago; bins = [id, location, more]. */
  const make = (hours, type, description, bins, more = {}) => ago(hours, () => {
    const { draft, pick, ...rest } = more
    const items = pick ? resolveItems(itemsOf(co, rest.store || ONE), pick, rest.categories || []) : []
    const c = emptyCount({ countId: `TEST-C-${String(++n).padStart(4, '0')}`, company: 'TEST', store: ONE, type, description, createdBy: 'TESTSUP', items, itemCount: items.length, ...rest })
    c.bins = bins.map(([binId, location, extra]) => ({
      binId, location, description: '', assignedTo: '', state: 'NotStarted', stateBeforeDelete: '', deletedBy: '', claimedBy: '', claimedAt: null, progressLines: 0, progressQuantity: 0,
      progressAt: null, progressDevice: '', acceptedVersion: 0, recountAskedBy: '', versions: [], ...extra,
    }))
    co.counts.push(c)
    c.log.push({ at: new Date(clock.at).toISOString(), who: c.createdBy, where: 'Portal', what: `Created ${c.noBins ? `without bins, ${bins.length} location(s)` : `with ${bins.length} bins`}${items.length ? ` and ${items.length} item(s) to count` : ''} (draft)` })
    if (!draft) release(c, portal(c.createdBy))
    return c
  })
  const count = (hours, c, bin, lines, who = HH1, device = D1) => ago(hours, () => submit(c, bin, lines, device, who))

  // ---------- as on the handheld ----------
  make(70, 'Blind', 'Test count for the Power Apps handheld', [['BIN-1', 'A-01'], ['BIN-2', 'A-01'], ['BIN-3', 'A-02'], ['BIN-4', 'A-02']])
  make(60, 'Hazard', 'Hazard count, one bin only', [['HZ-1', 'B-01']], { due: dueIn(0) })
  make(55, 'Cycle', 'Cycle count of three items; other items are refused', [['CY-1', 'A-01'], ['CY-2', 'A-02']], { due: dueIn(1), pick: ['T1001', 'T1002', 'T1005'] })
  make(50, 'WallToWall', 'Wall to wall without bins, counted by location', [['A-01-ALL', 'A-01'], ['A-02-ALL', 'A-02'], ['COLDROOM-ALL', 'COLDROOM']], { noBins: true })

  const st = make(48, 'WallToWall', 'Every bin state, with a recount and bins of other counters', [
    ['ST-1', 'A-01', { description: 'Not counted yet' }], ['ST-2', 'A-01', { description: 'Being counted by someone else' }], ['ST-3', 'A-01'], ['ST-4', 'A-02'], ['ST-5', 'A-02'], ['ST-6', 'A-02'],
    ['ST-7', 'B-01', { assignedTo: 'TESTER2', description: 'Assigned to another counter' }], ['ST-8', 'B-01']], { due: dueIn(2) })
  count(6, st, 'ST-3', [L('T1001', 12), L('T1005', 8, batch('TB-01'))], HH2, D2)
  count(5, st, 'ST-4', [], HH2, D2)
  count(5, st, 'ST-5', [L('T1008', 25), L('T1009', 18)])
  count(4.5, st, 'ST-6', [L('T1004', 100)])
  ago(4, () => recount(st, ['ST-5', 'ST-6'], SUP))
  count(3.5, st, 'ST-6', [L('T1004', 120)], HH2, D2)
  ago(3, () => accept(st, 'ST-6', 2, SUP))
  ago(2.5, () => { claim(st, 'ST-8', 'TESTER1', [L('T3001', 2)], D1); deleteBin(st, 'ST-8', SUP) })
  ago(0.5, () => claim(st, 'ST-2', 'TESTER2', [L('T1002', 22), L('T1003', 9), L('T1010', 24)], D2))

  const rc = make(46, 'Hazard', 'Only recounts left', [['RC-1', 'A-01'], ['RC-2', 'A-02']], { due: dueIn(-1) })
  count(30, rc, 'RC-1', [L('T1003', 4)])
  count(29, rc, 'RC-2', [L('T1012', 9)])
  ago(28, () => { recount(rc, ['RC-1'], SUP); accept(rc, 'RC-2', 1, SUP) })
  make(44, 'WallToWall', 'Sixty bins in three locations, to test scrolling and a description long enough to need more than one line on a handheld',
    ['A-01', 'A-02', 'B-01'].flatMap((loc) => Array.from({ length: 20 }, (_, i) => [`${loc[0]}${loc.slice(-1)}-${String(i + 1).padStart(2, '0')}`, loc])))
  const rv = make(42, 'Cycle', 'To review: must not be offered for counting', [['RV-1', 'A-01']], { pick: ['T1001'] })
  count(26, rv, 'RV-1', [L('T1001', 3)], HH2, D2)
  const ca = make(40, 'Hazard', 'Cancelled: must not be offered for counting', [['CA-1', 'A-01']])
  ago(27, () => cancel(ca, SUP))
  make(38, 'Hazard', 'Second store: the same barcode is another item', [['S2-1', 'SHOP']], { store: TWO })

  // ---------- drafts, reviews and journals ----------
  make(2, 'Hazard', 'Draft: not released to the store yet', [['DR-1', 'A-01'], ['DR-2', 'COLDROOM', { assignedTo: 'TESTER1' }]], { draft: true, createdBy: 'TESTADM' })

  const W2W = [['W-1', 'A-01'], ['W-2', 'A-02'], ['W-3', 'A-02'], ['W-4', 'COLDROOM']]
  /** Counts over, short, right, by batch and serial number, and leaves stock nobody found. */
  const fillW2W = (c, h) => {
    count(h, c, 'W-1', [L('T1001', 14), L('T1002', 37), L('T1003', 12), L('T1005', 8, batch('TB-01')), L('T1010', 26)])
    count(h - 0.3, c, 'W-2', [L('T1001', 5), L('T1004', 118), L('T1007', 1, serial('SN-0001')), L('T1013', 4, shirt('M', 'Blue'))], HH2, D2)
    count(h - 0.5, c, 'W-3', [L('T1012', 11), L('T1009', 18)])
    count(h - 0.7, c, 'W-4', [L('T1011', 11.75), L('T1006', 20, batch('YB-07'))], HH2, D2)
    ago(h - 1, () => readOnHand(co, c))
    ago(h - 1.2, () => acceptAll(c, SUP))
  }
  const journal = (c, h) => ago(h, () => createJournal(co, c, () => journalRows(co, c).length, SUP))
  const w2w = (hours, text, more) => { const c = make(hours, 'WallToWall', text, W2W, more); fillW2W(c, hours - 10); return c }

  w2w(36, 'Accepted: ready to create the journal')

  const wait = w2w(35, 'Waiting for its journal: D365FO could not be reached, tried again in the background')
  const REACH = 'D365FO could not be reached (made-up message).'
  Object.assign(wait, { d365Down: true, journalRequested: true, journalTries: 2, journalNextTry: new Date(start + 20 * 60000).toISOString(), journalError: REACH })
  ago(0.4, () => wait.log.push({ at: new Date(clock.at).toISOString(), who: 'TESTSUP', where: 'Portal', what: `Journal not written: ${REACH}` }))

  const stopped = w2w(34, 'Journal refused three times: waits for Write again')
  const REFUSED = 'D365FO refused the journal: the period is closed for posting in the inventory module. This is a made-up message, long enough to need more than one line.'
  Object.assign(stopped, { d365Down: true, journalRequested: true, journalTries: 3, journalStopped: true, journalError: REFUSED })
  ago(0.3, () => stopped.log.push({ at: new Date(clock.at).toISOString(), who: 'TESTSUP', where: 'Portal', what: 'Journal writing stopped after 3 tries D365FO refused; fix the problem in D365FO, then Write again' }))

  journal(w2w(33, 'Journal created, not posted'), 20)

  const parts = w2w(32, 'Journal in three parts, one of them deleted in D365FO')
  parts.journals = [1, 2, 3].map((part) => ({ part, lines: 5, journalLines: null, journalId: '', error: '', written: null, posted: null, missing: false }))
  journal(parts, 19)
  parts.journals[1].missing = true

  const posted = w2w(80, 'Posted last week')
  journal(posted, 66)
  ago(65, () => {
    const at = new Date(clock.at).toISOString()
    posted.journals[0].posted = posted.posted = at
    posted.log.push({ at, who: 'TESTADM', where: 'Portal', what: `Journal ${posted.journalId} posted` })
  })

  const rounds = make(31, 'WallToWall', 'Counted by location, with several recounts', [['A-01-ALL', 'A-01'], ['A-02-ALL', 'A-02']], { noBins: true })
  const again = (h, qty) => { ago(h + 0.2, () => recount(rounds, ['A-01-ALL'], SUP)); count(h, rounds, 'A-01-ALL', [L('T1001', qty), L('T1002', 38 + qty % 3), ...(qty % 2 ? [L('T1010', 24)] : [])], qty % 2 ? HH1 : HH2, qty % 2 ? D1 : D2) }
  count(25, rounds, 'A-01-ALL', [L('T1001', 10), L('T1002', 40)])
  count(25, rounds, 'A-02-ALL', [L('T1004', 120), L('T1008', 28)])
  ago(24.8, () => readOnHand(co, rounds))
  ;[11, 12, 16, 13, 14].forEach((qty, i) => { again(24 - i, qty); ago(23.9 - i, () => readOnHand(co, rounds)) }) // five recounts: the most allowed

  const large = make(30, 'Hazard', 'A large count, to see pages', [['LG-1', 'B-01'], ['LG-2', 'B-01'], ['LG-3', 'B-01']])
  ;[0, 1, 2].forEach((b) => count(22 - b, large, `LG-${b + 1}`, ITEMS.filter((i) => i.itemId >= 'T3001').filter((_, i) => i % 3 === b || (b === 0 && i % 10 === 1)).map((i, k) => L(i.itemId, 1 + (k * 11) % 50)), b % 2 ? HH2 : HH1, b % 2 ? D2 : D1))

  const cycle = make(29, 'Cycle', 'Cycle count whose journal is on hold', [['CH-1', 'A-01'], ['CH-2', 'A-02']], { pick: ['T1001', 'T1002', 'T1003'], categories: ['Food > Chilled'] })
  count(21, cycle, 'CH-1', [L('T1001', 14), L('T1005', 7, batch('TB-01'))])
  count(21, cycle, 'CH-2', [], HH2, D2)
  ago(20, () => readOnHand(co, cycle))
  ago(19.5, () => acceptAll(cycle, SUP))
  journal(cycle, 19)
  ago(18, () => hold(cycle, true, SUP))

  const asked = make(28, 'Hazard', 'Asked for by another system', [['AS-1', 'A-02']], { externalRef: 'TEST-REF-0042', createdBy: 'API', requested: [{ itemId: 'T1013', configId: '', inventSizeId: 'M', inventColorId: 'Blue', inventStyleId: '', inventBatchId: '' }, { itemId: 'T1005', configId: '', inventSizeId: '', inventColorId: '', inventStyleId: '', inventBatchId: 'TB-02' }] })
  ago(17.5, () => claim(asked, 'AS-1', 'TESTER1', [L('T1013', 3, shirt('M', 'Blue'))], D1))
  ago(17, () => releaseBin(asked, 'AS-1', true, SUP))
  ago(16.5, () => { readOnHand(co, asked); acceptAll(asked, SUP) })
  journal(asked, 16)

  return { user: 'TESTADM', companies: { TEST: co, TST2: tst2 } }
}
