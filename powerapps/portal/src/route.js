import { useCallback, useEffect, useState } from 'react'

/** A route as text: count?id=TEST-C-0001. */
function pathOf({ page, ...rest }) {
  const qs = new URLSearchParams(Object.entries(rest).filter(([, v]) => v !== undefined && v !== null && v !== '')).toString()
  return `${page}${qs ? `?${qs}` : ''}`
}
const read = (text, pages) => {
  const [page, qs] = text.replace(/^#\/?/, '').split('?')
  return { page: pages[page] ? page : 'overview', ...Object.fromEntries(new URLSearchParams(qs || '')) }
}

/**
 * Which page is open: [{page, id, bin, ...}, go(page, {id, ...})]. As in today's portal it is in the address after #, for the
 * back button, and the portal always opens on Overview. The page itself follows React's state, so it also moves when Power
 * Apps' player does not let the app change its address.
 */
export function useRoute(pages) {
  const [route, setRoute] = useState({ page: 'overview' })
  const show = useCallback((r) => { setRoute(r); window.scrollTo(0, 0) }, [])
  useEffect(() => {
    const { pathname, search } = window.location
    try { if (window.location.hash) window.history.replaceState(null, '', pathname + search) } catch { /* not allowed here */ }
    const onPop = () => show(read(window.location.hash, pages))
    window.addEventListener('popstate', onPop)
    return () => window.removeEventListener('popstate', onPop)
  }, [pages, show])
  const go = useCallback((page, extra = {}) => {
    const path = pathOf({ page, ...extra })
    try { if (window.location.hash !== `#${path}`) window.history.pushState(null, '', `#${path}`) } catch { /* not allowed here */ }
    show(read(path, pages))
  }, [pages, show])
  return [route, go]
}
