import { Fragment, Suspense, lazy, useCallback, useEffect, useRef, useState } from 'react'
import { MOCK, api, setOnNoAccess } from './data/api.js'
import { CompanyPicker, Icon, Loading } from './components/index.js'
import { store, useLoad, useMedia } from './hooks.js'
import { useRoute } from './route.js'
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

const TestStrip = import.meta.env.VITE_DATA !== 'connector' ? lazy(() => import('./data/mock/TestStrip.jsx')) : null

const PAGES = {
  overview: Overview, counts: CountsPage, new: NewCount, count: CountPage, queue: Queue, review: Review, bin: BinVersions, locitems: LocationItems,
  journal: Journal, counters: Counters, log: LogPage,
}
// The menu, as in today's portal: [caption, [[page, label, icon, badge]]]. `under`: pages that light up a menu item.
const NAV = [
  ['Counting', [['overview', 'Overview', 'home'], ['counts', 'Counts', 'count', 'open'], ['queue', 'To review', 'review', 'toReview'], ['counters', 'Counters', 'badge'], ['log', 'Count log', 'log']]],
]
const UNDER = { counts: ['count', 'new', 'journal'], queue: ['review', 'bin', 'locitems'] }
const COMPANY_KEY = 'countControl.company'

function pickCompany(user) {
  const list = Object.keys(user.companies || {})
  const saved = store.get(COMPANY_KEY)
  if (saved && list.includes(saved)) return saved
  return list.includes(user.defaultCompany) ? user.defaultCompany : list[0] || ''
}

export default function App() {
  const [session, setSession] = useState({ checked: false, user: null, error: null })
  const [company, setCompanyState] = useState('')
  const [route, go] = useRoute(PAGES)
  const [toast, setToast] = useState(null)
  const toastTimer = useRef(0)
  const [visit, setVisit] = useState(0) // the test strip changed the data or the user: read everything again

  const say = useCallback((text, bad = false) => {
    setToast({ text, bad })
    clearTimeout(toastTimer.current)
    toastTimer.current = setTimeout(() => setToast(null), bad ? 7000 : 3500)
  }, [])

  // Who it is comes from the Microsoft sign-in; the middleware says which portal user that is.
  const signIn = useCallback(() => {
    api.me().then((r) => { setCompanyState(pickCompany(r.user)); setSession({ checked: true, user: r.user, error: null }) })
      .catch((error) => setSession({ checked: true, user: null, error }))
  }, [])
  useEffect(() => { setOnNoAccess((error) => setSession({ checked: true, user: null, error })); signIn() }, [signIn])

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

  const { user } = session
  const phone = useMedia('(max-width:699px)')
  // The company's counts: the menu's numbers, Overview and To review. Read again every 20 s while visible.
  const counts = useLoad(() => (user && company ? api.counts(company) : Promise.resolve([])), [user?.userId, company, visit], { refreshMs: 20000 })
  // One store for every page, chosen in the header.
  const storeList = useLoad(() => (user && company ? api.stores(company).catch(() => []) : Promise.resolve([])), [user?.userId, company, visit])
  const [storeSel, setStoreSel] = useState('')
  useEffect(() => { setStoreSel(company ? store.get(`hsmo-store-${company}`) || '' : '') }, [company])
  const pickStore = (s) => { setStoreSel(s); if (company) store.set(`hsmo-store-${company}`, s) }

  const onTestChange = () => { signIn(); setVisit((v) => v + 1) }
  const strip = MOCK && TestStrip && <Suspense fallback={null}><TestStrip company={company} countId={user ? route.id : ''} onChange={onTestChange} say={say} /></Suspense>
  const toastBox = toast && <div className={`toast ${toast.bad ? 'bad' : ''}`} role="status" onClick={() => setToast(null)}>{toast.text}</div>

  if (!session.checked) return <div className="signin"><div className="box"><Loading /></div></div>
  if (!user || !company) return <>{strip}<NoAccess error={session.error} onRetry={signIn} />{toastBox}</>

  const access = user.companies[company] || { admin: false, stores: [] }
  const isAdmin = !!access.admin
  const stores = storeList.data || []
  const storeOn = stores.some((s) => s.id === storeSel) ? storeSel : '' // a remembered store no longer in the list: all stores
  const shownCounts = storeOn && counts.data ? { ...counts, data: counts.data.filter((c) => c.store === storeOn) } : counts
  const list = shownCounts.data || []
  const badges = { open: list.filter((c) => !['Posted', 'Cancelled'].includes(c.state)).length, toReview: list.filter((c) => c.state === 'ToReview').length }
  const Page = PAGES[route.page]

  return (
    <div className="app">
      <header className="hdr">
        <span className="prod">Inventory hub <span>Control center</span></span>
        <CompanyPicker user={user} company={company} onPick={setCompany} />
        {stores.length > 1 && (
          <select className="storepick" value={storeOn} onChange={(e) => pickStore(e.target.value)} aria-label="Store">
            <option value="">All stores</option>
            {/* The whole name, never cut: on a phone the ID alone (the list is the browser's own). */}
            {stores.map((s) => <option key={s.id} value={s.id}>{s.name && !phone ? `${s.id} · ${s.name}` : s.id}</option>)}
          </select>
        )}
        <div className="user">
          <div className="who"><b>{user.name} · {user.userId}</b><small>{isAdmin ? 'Admin · ' : ''}{access.stores?.includes('*') ? 'all stores' : (access.stores || []).join(', ') || 'no stores'}</small></div>
        </div>
      </header>
      {strip}
      <Shell page={route.page} badges={badges} go={go}>
        <Page key={`${user.userId}|${company}|${route.page}|${route.id || ''}|${route.bin || ''}|${visit}`} user={user} company={company} isAdmin={isAdmin} access={access}
          counts={shownCounts} store={storeOn} go={go} say={say} run={run} route={route} />
      </Shell>
      {toastBox}
    </div>
  )
}

/** The left menu (folded to its icons each time the portal opens; a strip across the top on a tablet or phone) and the page. */
function Shell({ page, badges, go, children }) {
  const [small, setSmall] = useState(true)
  const nav = useRef(null)
  useEffect(() => {
    const el = nav.current
    // The strip: a mouse wheel scrolls it sideways.
    const wheel = (e) => {
      if (getComputedStyle(el).display !== 'flex' || el.scrollWidth <= el.clientWidth || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return
      e.preventDefault(); el.scrollLeft += e.deltaY
    }
    el.addEventListener('wheel', wheel, { passive: false })
    return () => el.removeEventListener('wheel', wheel)
  }, [])
  useEffect(() => {
    const el = nav.current, on = el.querySelector('button.on')
    if (!on || getComputedStyle(el).display !== 'flex') return
    const o = on.getBoundingClientRect(), n = el.getBoundingClientRect()
    el.scrollBy({ left: o.left - n.left - (el.clientWidth - o.width) / 2, behavior: 'smooth' })
  }, [page])

  return (
    <div className={`shell${small ? ' small' : ''}`}>
      <nav ref={nav} className={`side${small ? ' small' : ''}`} aria-label="Pages">
        <button className="fold" onClick={() => setSmall(!small)} aria-expanded={!small} title={small ? 'Show the menu' : 'Hide the menu'}>
          <Icon name="menu" size={16} /><span className="lbl">Hide menu</span>
        </button>
        {NAV.map(([caption, items]) => (
          <Fragment key={caption}><h6>{caption}</h6>
            {items.map(([p, label, icon, badge]) => {
              const on = page === p || UNDER[p]?.includes(page), n = badges[badge]
              return (
                <button key={p} className={on ? 'on' : ''} onClick={() => go(p)} aria-current={on ? 'page' : undefined}
                  title={small ? (n ? `${label} (${n})` : label) : undefined} aria-label={small ? label : undefined}>
                  <Icon name={icon} size={16} /><span className="lbl">{label}</span>
                  {n ? <em className={badge === 'toReview' ? 'hot' : ''}>{n}</em> : null}
                </button>
              )
            })}
          </Fragment>
        ))}
      </nav>
      <main className="page">{children}</main>
    </div>
  )
}

/** Signed in to Microsoft, but not a portal user (or the middleware did not answer). */
function NoAccess({ error, onRetry }) {
  return (
    <main className="page"><h1>Inventory hub</h1>
      <div className="card"><div className="err">{error?.message || 'You have no company in the portal. Ask your administrator to add you in Users.'}</div>
        <div className="acts"><button className="btn p" onClick={onRetry}>Try again</button></div></div>
    </main>
  )
}
