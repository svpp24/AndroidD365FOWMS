import { Fragment, useCallback, useEffect, useRef, useState } from 'react'
import { api, setOnSignedOut, signedOutReason, sessionLeft, sessionEnded } from './api.js'
import { CompanyPicker, Icon, Loading, Modal } from './components.jsx'
import { store, useLoad } from './hooks.js'
import SignIn from './pages/SignIn.jsx'
import { MyMfaDialog } from './pages/MyMfa.jsx'
import { ColoursDialog } from './pages/Colours.jsx'
import { UserMenu } from './UserMenu.jsx'
import { Overview, CountsPage } from './pages/Overview.jsx'
import NewCount from './pages/NewCount.jsx'
import CountPage from './pages/CountPage.jsx'
import Queue from './pages/Queue.jsx'
import Review from './pages/Review.jsx'
import BinVersions from './pages/BinVersions.jsx'
import LocationItems from './pages/LocationItems.jsx'
import Journal from './pages/Journal.jsx'
import Counters from './pages/Counters.jsx'
import LogPage from './pages/LogPage.jsx'
import { StoresPage, StatusPage } from './pages/Admin.jsx'
import { SettingsPage, LEGACY_SETTINGS } from './pages/Settings.jsx'
import { MenusPage } from './pages/Menus.jsx'
import { DevicesPage, DevicePage, SetupCodesPage, LicencePage } from './pages/Devices.jsx'
import { HubUsersPage } from './pages/HubUsers.jsx'
import { FeedbackPage, FailedPostingsPage, DeviceHealthPage, ItemSyncPage, DataInquiryPage } from './pages/Operations.jsx'
import { HazardRequestsPage, HazardSetupPage } from './pages/HazardApi.jsx'
import { SavedCountsPage, SavedCountEdit } from './pages/SavedCounts.jsx'
import { SuggestedPage } from './pages/Suggested.jsx'
import { PurchaseOrdersPage, TransferOrdersPage, AdjustmentsPage, BomJournalsPage, BreakdownsPage } from './pages/Documents.jsx'

const PAGES = {
  overview: Overview, counts: CountsPage, new: NewCount, count: CountPage, queue: Queue, review: Review, bin: BinVersions, locitems: LocationItems,
  journal: Journal, counters: Counters, log: LogPage, settings: SettingsPage, stores: StoresPage, users: HubUsersPage, status: StatusPage,
  devices: DevicesPage, device: DevicePage, codes: SetupCodesPage, licence: LicencePage, menus: MenusPage,
  feedback: FeedbackPage, failed: FailedPostingsPage,
  purchase: PurchaseOrdersPage, transfer: TransferOrdersPage, adjustments: AdjustmentsPage, bomjournals: BomJournalsPage, breakdowns: BreakdownsPage, health: DeviceHealthPage, itemsync: ItemSyncPage, data: DataInquiryPage, hazardlog: HazardRequestsPage, hazardsetup: HazardSetupPage,
  saved: SavedCountsPage, savededit: SavedCountEdit, suggested: SuggestedPage,
}
const ADMIN_PAGES = ['settings', 'menus', 'stores', 'users', 'status', 'devices', 'device', 'codes', 'licence', 'failed', 'health', 'itemsync', 'data', 'hazardlog', 'hazardsetup']
// The menu, counting first (user, 17 Dec 2026; docs/suggested-counts-plan.md, part A): [caption, [[page, label, icon, badge
// key, admin only]], icon]. A group with an icon folds: shut until it is opened or one of its pages is open. Page addresses
// are unchanged, so old links work.
const NAV = [
  ['', [['overview', 'Overview', 'home']]],
  ['Plan', [['suggested', 'Suggested', 'spark'], ['saved', 'Saved counts', 'repeat'], ['hazardlog', 'Hazard requests', 'download', null, true], ['counters', 'Counters', 'badge']]],
  ['Count', [['counts', 'Counts', 'count', 'open']]],
  ['Review', [['queue', 'To review', 'review', 'toReview']]],
  ['Results', [['log', 'Count log', 'log']]],
  // Documents (user, 14 Dec 2026): what handhelds and the portal created, and New... for each.
  ['Other stock work', [['purchase', 'Purchase orders', 'cart'], ['transfer', 'Transfer orders', 'truck'], ['adjustments', 'Adjustments', 'plusminus'], ['bomjournals', 'BOM journals', 'layers'], ['breakdowns', 'Breakdowns', 'split'],
    ['failed', 'Failed postings', 'alert', 'failed', true], ['feedback', 'Feedback', 'msg', 'feedback']], 'box'],
  ['Setup', [['settings', 'Settings', 'gear', null, true], ['devices', 'Devices', 'phone', 'devices', true], ['codes', 'Setup codes', 'qr', 'codes', true], ['health', 'Device health', 'pulse', null, true], ['itemsync', 'Data sync', 'sync', null, true],
    ['data', 'Data inquiry', 'data', null, true], ['users', 'Users', 'users', 'users', true], ['menus', 'Menus and switches', 'sliders', null, true], ['stores', 'Stores', 'store', null, true], ['hazardsetup', 'Hazard API setup', 'link', null, true],
    ['licence', 'Licence', 'key', null, true], ['status', 'System status', 'server', null, true]], 'wrench'],
]
// Every menu icon has its own colour (user, 21 Dec 2026; option 4 of docs/mocks/portal-icon-colours.html), the same in every
// colour scheme: at least 3.6 to 1 on the menu and on the selected row, neighbours never alike, red only for Failed postings.
const INK = { navy: '#1E3A8A', purple: '#7C3AED', blue: '#0274BE', orange: '#C1501E', green: '#15803D', teal: '#0B7285', slate: '#5B6675', pink: '#BE185D', gold: '#946200', red: '#DA1E28' }
const ICON_INK = {
  overview: INK.navy, suggested: INK.gold, saved: INK.purple, hazardlog: INK.orange, counters: INK.teal, counts: INK.blue, queue: INK.green, log: INK.slate,
  'Other stock work': INK.teal, purchase: INK.blue, transfer: INK.orange, adjustments: INK.purple, bomjournals: INK.teal, breakdowns: INK.gold, failed: INK.red, feedback: INK.pink,
  Setup: INK.slate, settings: INK.slate, devices: INK.blue, codes: INK.purple, health: INK.pink, itemsync: INK.green, data: INK.gold, users: INK.navy, menus: INK.orange,
  stores: INK.teal, hazardsetup: INK.purple, licence: INK.gold, status: INK.green,
}
// A page without its own menu entry belongs to the one it opens from.
const MENU_OF = { savededit: 'saved', count: 'counts', new: 'counts', journal: 'counts', review: 'queue', bin: 'queue', locitems: 'queue', device: 'devices' }
const COMPANY_KEY = 'countControl.company'

// Route lives in the hash (#count?id=S0104-C-0008) so reload and the back button work.
function readHash() {
  const h = window.location.hash.replace(/^#\/?/, '')
  const [page, qs] = h.split('?')
  const p = Object.fromEntries(new URLSearchParams(qs || ''))
  // Old links to the setup pages now in Settings (4 Dec 2026) open that tab.
  if (LEGACY_SETTINGS[page]) return { page: 'settings', ...p, tab: LEGACY_SETTINGS[page] }
  return { page: PAGES[page] ? page : 'overview', ...p }
}
function writeHash(route) {
  const { page, ...rest } = route
  const qs = new URLSearchParams(Object.entries(rest).filter(([, v]) => v !== undefined && v !== null && v !== '')).toString()
  return `#${page}${qs ? `?${qs}` : ''}`
}

function pickCompany(user) {
  const list = Object.keys(user.companies || {})
  const saved = store.get(COMPANY_KEY)
  if (saved && list.includes(saved)) return saved
  if (list.includes(user.defaultCompany)) return user.defaultCompany
  return list[0] || ''
}

export default function App() {
  const [session, setSession] = useState({ checked: false, user: null })
  const [company, setCompanyState] = useState('')
  // The portal always opens on Overview (user, 1 Dec 2026); moving around inside it uses the address as before.
  const [route, setRoute] = useState(() => { if (window.location.hash) window.history.replaceState(null, '', window.location.pathname); return { page: 'overview' } })
  const [toast, setToast] = useState(null)
  const toastTimer = useRef(0)

  const say = useCallback((text, bad = false) => {
    setToast({ text, bad })
    clearTimeout(toastTimer.current)
    toastTimer.current = setTimeout(() => setToast(null), bad ? 7000 : 3500)
  }, [])

  // Sign-in security (recovery codes, 13 Dec 2026): opened from the header, and at once after a sign-in with a
  // recovery code or for a user offered codes for the first time. mfaOn: the middleware has MFA (GET me/mfa answers).
  const [colours, setColours] = useState(false)
  const [mfa, setMfa] = useState({ on: false, open: false, fresh: null, note: null })
  const signedIn = (user, how) => {
    setCompanyState(pickCompany(user)); setSession({ checked: true, user })
    const show = !!(how?.recoveryUsed || how?.offerRecoveryCodes)
    setMfa({ on: !!how?.fresh, open: show, fresh: how?.fresh || null, note: show ? how : null })
    if (!how?.fresh) api.myMfa().then(() => setMfa((m) => ({ ...m, on: true })), () => {})
  }

  useEffect(() => {
    setOnSignedOut((reason) => setSession((s) => ({ checked: true, user: null, reason: reason || s.reason })))
    api.me().then((r) => signedIn(r.user)).catch(() => setSession({ checked: true, user: null, reason: signedOutReason() }))
    const onHash = () => { setRoute(readHash()); window.scrollTo(0, 0) }
    window.addEventListener('hashchange', onHash)
    return () => window.removeEventListener('hashchange', onHash)
  }, [])

  const go = useCallback((page, extra = {}) => {
    const next = writeHash({ page, ...extra })
    if (window.location.hash === next) setRoute(readHash())
    else window.location.hash = next
  }, [])

  const setCompany = (c) => { setCompanyState(c); store.set(COMPANY_KEY, c); go('overview'); say(`Switched to ${c}`) }

  /** Runs an action; shows the server's message on failure. Returns the answer, or undefined on failure. */
  const run = useCallback(async (fn, ok) => {
    try {
      const r = await fn()
      if (ok) say(typeof ok === 'function' ? ok(r) : ok)
      return r ?? {}
    } catch (e) {
      // Still going in the background (large counts: journals written or posted in parts) is news, not an error.
      if (e.status !== 401) say(e.message, !['POSTING', 'JOURNAL_WRITING'].includes(e.errorCode))
      return undefined
    }
  }, [say])

  const user = session.user
  const adminHere = !!user?.companies?.[company]?.admin
  // Menu badges for the admin areas (and new feedback for everyone). Each call may fail on its own.
  const badges = useLoad(async () => {
    if (!user || !company) return {}
    // One call for every badge (user, 5 Dec 2026); a number the middleware could not count is left out.
    const b = await api.badges(company).catch(() => ({}))
    return { feedback: b.feedback ?? undefined, failed: b.failed ?? undefined, devices: b.devices ?? undefined, codes: b.codes ?? undefined, users: b.users ?? undefined }
  }, [user?.userId, company, adminHere], { refreshMs: 120000 })
  // The company's counts: the nav badge, overview and queue. Refreshed every 60 s (load test 18 Dec 2026: this call was half of all portal traffic).
  const counts = useLoad(() => (user && company ? api.counts(company) : Promise.resolve([])), [user?.userId, company], { refreshMs: 60000 })
  // A page change reads the list again, so a count just made, released or cancelled shows at once, not up to 60 s later.
  const countsReload = useRef(counts.reload)
  countsReload.current = counts.reload
  const firstPage = useRef(true)
  useEffect(() => { if (firstPage.current) { firstPage.current = false; return } countsReload.current() }, [route.page, route.id])
  // The store filter (user, 1 Dec 2026): one choice in the header, every page with store data follows it.
  const storeList = useLoad(async () => {
    if (!user || !company) return []
    // Each store with its name, for every portal user (the middleware adds the names).
    return (await api.stores(company).catch(() => [])).map((s) => ({ id: s.id, name: s.name || '' }))
  }, [user?.userId, company])
  const [storeSel, setStoreSel] = useState('')
  // The left menu can be folded to its icons, and starts folded each time the portal opens (user, 1 Dec 2026).
  const [navSmall, setNavSmall] = useState(true)
  // Tablet (user, 6 Dec 2026: "check if menus have scroll functionality in tablet view"): the menu is a strip across the
  // top there; a mouse wheel scrolls it sideways, and the open page's item is scrolled into view.
  const navRef = useRef(null)
  useEffect(() => {
    const nav = navRef.current
    if (!nav) return undefined
    const wheel = (e) => {
      if (getComputedStyle(nav).display !== 'flex' || nav.scrollWidth <= nav.clientWidth || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return
      e.preventDefault(); nav.scrollLeft += e.deltaY
    }
    nav.addEventListener('wheel', wheel, { passive: false })
    return () => nav.removeEventListener('wheel', wheel)
  })
  useEffect(() => {
    const nav = navRef.current
    const on = nav?.querySelector('button.on')
    if (on && getComputedStyle(nav).display === 'flex') { const o = on.getBoundingClientRect(), n = nav.getBoundingClientRect(); nav.scrollBy({ left: o.left - n.left - (nav.clientWidth - o.width) / 2, behavior: 'smooth' }) }
  }, [route.page])
  const toggleNav = () => setNavSmall((v) => !v)
  // Menu groups opened or shut by hand: { group: { open, at } }, at = the menu page it was done on.
  const [navOpen, setNavOpen] = useState({})
  useEffect(() => { setStoreSel(company ? store.get(`hsmo-store-${company}`) || '' : '') }, [company])
  const pickStore = (s) => { setStoreSel(s); if (company) store.set(`hsmo-store-${company}`, s) }

  // Tablet and phone: the nav is a scrolling tab strip; keep the current page's tab in view.
  useEffect(() => {
    const el = document.querySelector('.side button.on')
    const strip = el?.parentElement
    if (el && strip && strip.scrollWidth > strip.clientWidth) strip.scrollLeft = el.offsetLeft - (strip.clientWidth - el.offsetWidth) / 2
  }, [route.page, session.user])

  if (!session.checked) return <div className="signin"><div className="box"><Loading /></div></div>
  if (!user) return <SignIn onSignIn={signedIn} notice={session.reason} />

  const access = user.companies?.[company] || { admin: false, stores: [] }
  const isAdmin = !!access.admin
  const allStores = access.stores?.includes('*')
  const page = ADMIN_PAGES.includes(route.page) && !isAdmin ? 'overview' : route.page
  const Page = PAGES[page] || PAGES.overview
  // A remembered store no longer in the list: all stores.
  const storeIds = (storeList.data || []).map((s) => s.id)
  const storeOn = storeSel && storeIds.includes(storeSel) ? storeSel : ''
  const shownCounts = storeOn && counts.data ? { ...counts, data: counts.data.filter((c) => c.store === storeOn) } : counts
  const list = shownCounts.data || []
  const toReview = list.filter((c) => c.state === 'ToReview').length

  const signOut = async () => {
    try { await api.signOut() } catch { /* the session is gone either way */ }
    setSession({ checked: true, user: null })
    go('overview')
  }

  const ctx = { user, company, isAdmin, access, counts: shownCounts, store: storeOn, go, say, run, route }
  const here = MENU_OF[page] || page
  const on = (p) => here === p
  // Left nav links (Carbon): icon, label, the count on the right in Plex Mono; an urgent count is a red pill.
  const HOT = ['toReview', 'failed']
  const navItem = (p, label, icon, n, hot) => (
    <button className={on(p) ? 'on' : ''} onClick={() => go(p)} aria-current={on(p) ? 'page' : undefined}
      title={navSmall ? (n ? `${label} (${n})` : label) : undefined} aria-label={navSmall ? label : undefined}>
      <Icon name={icon} size={16} color={ICON_INK[p]} /><span className="lbl">{label}</span>
      {n ? <em className={hot ? 'hot' : ''}>{n}</em> : null}
    </button>
  )
  const open = list.filter((c) => !['Posted', 'Cancelled'].includes(c.state)).length
  const nums = { open, toReview, ...(badges.data || {}) }
  const groups = NAV.map(([cap, items, icon]) => [cap, items.filter((it) => !it[4] || isAdmin), icon]).filter(([, items]) => items.length)
  // Feedback is the one page of a user who does not count: their group starts open.
  const groupOpen = (cap, items) => {
    const hand = navOpen[cap], inside = items.some(([p]) => on(p))
    // Shut by hand, it stays shut until another of its pages is opened.
    if (hand && (hand.open || !inside || hand.at === here)) return hand.open
    return inside || (cap === 'Other stock work' && !isAdmin && !access.countSupervisor)
  }
  // A shut group still shows what needs attention inside it: failed postings in red, else new feedback.
  const groupNews = (items) => ['failed', 'feedback'].map((k) => items.find((it) => it[3] === k && nums[k])).find(Boolean)
  const groupButton = (cap, items, icon) => {
    const open = groupOpen(cap, items), news = open ? null : groupNews(items)
    const says = news ? `${news[1]} (${nums[news[3]]})` : ''
    return (
      <button className={`grpbtn${open ? ' open' : items.some(([p]) => on(p)) ? ' on' : ''}`} onClick={() => setNavOpen((v) => ({ ...v, [cap]: { open: !open, at: here } }))} aria-expanded={open}
        title={navSmall ? [cap, says].filter(Boolean).join(': ') : says || undefined} aria-label={[cap, says].filter(Boolean).join(': ')}>
        <Icon name={icon} size={16} color={ICON_INK[cap]} /><span className="lbl">{cap}</span>
        {news ? <em className={HOT.includes(news[3]) ? 'hot' : ''}>{nums[news[3]]}</em> : null}
        <span className="turn"><Icon name="chev" size={12} /></span>
      </button>
    )
  }

  return (
    <div className="app">
      <header className="hdr">
        <button className="prod" onClick={() => go('overview')} aria-label="Inventory hub Control center, go to Overview">Inventory hub <span>Control center</span></button>
        <CompanyPicker user={user} company={company} onPick={setCompany} />
        {storeIds.length > 1 && (
          <select className="storepick" value={storeOn} onChange={(e) => pickStore(e.target.value)} aria-label="Store">
            <option value="">All stores</option>
            {/* The whole name, never cut: on a phone the ID alone (the list is the browser's own). */}
            {(storeList.data || []).map((s) => <option key={s.id} value={s.id}>{s.name && window.innerWidth >= 700 ? `${s.id} · ${s.name}` : s.id}</option>)}
          </select>
        )}
        <UserMenu user={user} access={isAdmin ? 'Admin · ' + (allStores ? 'all stores' : (access.stores || []).join(', ') || 'no stores') : (allStores ? 'All stores' : (access.stores || []).join(', ') || 'No stores')}
          onSecurity={mfa.on ? () => setMfa((m) => ({ ...m, open: true })) : null} onColours={() => setColours(true)} onSignOut={signOut} />
      </header>
      <div className={`shell${navSmall ? ' small' : ''}`}>
        <nav ref={navRef} className={`side${navSmall ? ' small' : ''}`} aria-label="Pages">
          <button className="fold" onClick={toggleNav} aria-expanded={!navSmall} title={navSmall ? 'Show the menu' : 'Hide the menu'}>
            <Icon name="menu" size={16} /><span className="lbl">Hide menu</span>
          </button>
          {groups.map(([cap, items, icon]) => <Fragment key={cap}>{icon ? groupButton(cap, items, icon) : cap && <h6>{cap}</h6>}{(!icon || groupOpen(cap, items)) && items.map(([p, label, icon, b]) => <Fragment key={p}>{navItem(p, label, icon, b ? nums[b] : 0, HOT.includes(b))}</Fragment>)}</Fragment>)}
        </nav>
        <SignOutWarning />
        <main className="page">
          <Page key={`${company}|${page}|${route.id || ''}|${route.bin || ''}`} {...ctx} />
        </main>
      </div>
      {toast && <div className={`toast ${toast.bad ? 'bad' : ''}`} role="status" onClick={() => setToast(null)}>{toast.text}</div>}
      {colours && <ColoursDialog onClose={() => setColours(false)} />}
      {mfa.open && <MyMfaDialog user={user} fresh={mfa.fresh} note={mfa.note} onClose={() => setMfa((m) => ({ ...m, open: false, note: null }))} />}
    </div>
  )
}

// Two minutes before the session ends (30 minutes without use, or 12 hours after signing in), a dialog counts down
// (user, 6 Dec 2026). Staying signed in is use and renews the session; the 12 hours cannot be extended, so that one
// only says when it ends.
const WARN_MS = 2 * 60 * 1000
function SignOutWarning() {
  const [left, setLeft] = useState(() => sessionLeft())
  const [seenLimit, setSeenLimit] = useState(false)
  useEffect(() => {
    const t = setInterval(() => {
      const l = sessionLeft()
      if (l.ms <= 0) { clearInterval(t); sessionEnded() } else setLeft(l)
    }, 1000)
    return () => clearInterval(t)
  }, [])
  if (left.ms > WARN_MS || (left.limit && seenLimit)) return null
  const s = Math.max(0, Math.ceil(left.ms / 1000))
  const clock = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`
  const stay = () => { api.me().catch(() => { /* a 401 shows the sign-in page */ }); setLeft(sessionLeft()) }
  if (left.limit) {
    return (
      <Modal title="Your session is ending" onClose={() => setSeenLimit(true)}
        actions={<button className="btn p" onClick={() => setSeenLimit(true)}>OK</button>}>
        <p className="mtext" role="timer" aria-live="polite">You will be signed out in {clock}, 12 hours after you signed in. Finish what you are doing, then sign in again.</p>
      </Modal>
    )
  }
  return (
    <Modal title="You will be signed out soon" onClose={stay}
      actions={<button className="btn p" onClick={stay}>Stay signed in</button>}>
      <p className="mtext" role="timer" aria-live="polite">The portal has not been used for almost 30 minutes. You will be signed out in {clock}.</p>
    </Modal>
  )
}
