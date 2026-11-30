import { useCallback, useEffect, useRef, useState } from 'react'
import { api, setOnSignedOut } from './api.js'
import { CompanyPicker, Icon, Loading } from './components.jsx'
import { store, useLoad } from './hooks.js'
import SignIn from './pages/SignIn.jsx'
import { Overview, CountsPage } from './pages/Overview.jsx'
import NewCount from './pages/NewCount.jsx'
import CountPage from './pages/CountPage.jsx'
import Queue from './pages/Queue.jsx'
import Review from './pages/Review.jsx'
import BinVersions from './pages/BinVersions.jsx'
import Overlap from './pages/Overlap.jsx'
import Journal from './pages/Journal.jsx'
import Counters from './pages/Counters.jsx'
import LogPage from './pages/LogPage.jsx'
import { Setup, StoresPage, UsersPage, StatusPage } from './pages/Admin.jsx'

const PAGES = {
  overview: Overview, counts: CountsPage, new: NewCount, count: CountPage, queue: Queue, review: Review, bin: BinVersions,
  overlap: Overlap, journal: Journal, counters: Counters, log: LogPage, setup: Setup, stores: StoresPage, users: UsersPage, status: StatusPage,
}
const SUB_PAGES = { new: 'New count', count: 'Count', review: 'Review', bin: 'Bin versions', overlap: 'Items in another count', journal: 'Journal' }
const ADMIN_PAGES = ['setup', 'stores', 'users', 'status']
const COMPANY_KEY = 'countControl.company'

// Route lives in the hash (#count?id=S0104-C-0008) so reload and the back button work.
function readHash() {
  const h = window.location.hash.replace(/^#\/?/, '')
  const [page, qs] = h.split('?')
  const p = Object.fromEntries(new URLSearchParams(qs || ''))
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
  const [route, setRoute] = useState(readHash)
  const [toast, setToast] = useState(null)
  const toastTimer = useRef(0)

  const say = useCallback((text, bad = false) => {
    setToast({ text, bad })
    clearTimeout(toastTimer.current)
    toastTimer.current = setTimeout(() => setToast(null), bad ? 7000 : 3500)
  }, [])

  const signedIn = (user) => { setCompanyState(pickCompany(user)); setSession({ checked: true, user }) }

  useEffect(() => {
    setOnSignedOut(() => setSession({ checked: true, user: null }))
    api.me().then((r) => signedIn(r.user)).catch(() => setSession({ checked: true, user: null }))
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
      if (e.status !== 401) say(e.message, true)
      return undefined
    }
  }, [say])

  const user = session.user
  // The company's counts: the nav badge, overview and queue. Refreshed every 20 s while visible.
  const counts = useLoad(() => (user && company ? api.counts(company) : Promise.resolve([])), [user?.userId, company], { refreshMs: 20000 })

  if (!session.checked) return <div className="signin"><div className="box"><Loading /></div></div>
  if (!user) return <SignIn onSignIn={signedIn} />

  const access = user.companies?.[company] || { admin: false, stores: [] }
  const isAdmin = !!access.admin
  const allStores = access.stores?.includes('*')
  const page = ADMIN_PAGES.includes(route.page) && !isAdmin ? 'overview' : route.page
  const Page = PAGES[page] || PAGES.overview
  const list = counts.data || []
  const toReview = list.filter((c) => c.state === 'ToReview').length

  const signOut = async () => {
    try { await api.signOut() } catch { /* the session is gone either way */ }
    setSession({ checked: true, user: null })
    go('overview')
  }

  const ctx = { user, company, isAdmin, access, counts, go, say, run, route }
  const on = (p) => page === p || (p === 'counts' && ['count', 'new', 'journal'].includes(page)) || (p === 'queue' && ['review', 'bin', 'overlap'].includes(page))
  // Home rows, as on the handheld: icon, bold label, a big number (or a chevron).
  const navItem = (p, label, icon, n) => (
    <button className={on(p) ? 'on' : ''} onClick={() => go(p)}>
      <Icon name={icon} /><span className="lbl">{label}</span>
      {n ? <span className="n code">{n}</span> : <span className="chev"><Icon name="chev" size={18} /></span>}
    </button>
  )
  const open = list.filter((c) => !['Posted', 'Cancelled'].includes(c.state)).length
  const recounts = list.filter((c) => c.state === 'WaitingForRecounts').length

  return (
    <div>
      <header className="top">
        <CompanyPicker user={user} company={company} onPick={setCompany} />
        <b className="brand">Count control</b>
        <div className="who">
          <b>{user.name} · {user.userId}</b>
          <small>{isAdmin ? 'Admin · ' : ''}{allStores ? 'all stores' : (access.stores || []).join(', ') || 'no stores'}</small>
        </div>
      </header>
      <div className="tline" />
      <div className="shell">
        <nav>
          {navItem('overview', 'Overview', 'home')}
          {navItem('counts', 'Counts', 'count', open)}
          {navItem('queue', 'To review', 'review', toReview)}
          {navItem('counters', 'Counters', 'users')}
          {navItem('log', 'Count log', 'log')}
          {isAdmin && <><h6>Admin</h6>{navItem('setup', 'Setup', 'gear')}{navItem('stores', 'Stores', 'store')}{navItem('users', 'Portal users', 'users')}{navItem('status', 'System status', 'pulse')}</>}
          <h6>{user.userId}</h6>
          <button onClick={signOut}><Icon name="out" /><span className="lbl">Sign out</span></button>
        </nav>
        <main>
          <div className="mobilenav">
            <select value={page} onChange={(e) => go(e.target.value)} aria-label="Page">
              <option value="overview">Overview</option><option value="counts">Counts</option>
              <option value="queue">To review{toReview ? ` (${toReview})` : ''}</option><option value="counters">Counters</option><option value="log">Count log</option>
              {isAdmin && <><option value="setup">Setup</option><option value="stores">Stores</option><option value="users">Portal users</option><option value="status">System status</option></>}
              {SUB_PAGES[page] && <option value={page} disabled>{SUB_PAGES[page]}{route.id ? ` · ${route.id}` : ''}</option>}
            </select>
            <button className="btn" onClick={signOut}>Sign out</button>
          </div>
          <Page key={`${company}|${page}|${route.id || ''}|${route.bin || ''}`} {...ctx} />
        </main>
      </div>
      {toast && <div className={`toast ${toast.bad ? 'bad' : ''}`} role="status" onClick={() => setToast(null)}>{toast.text}</div>}
    </div>
  )
}
