import { useCallback, useEffect, useRef, useState } from 'react'

/**
 * Loads data with `loader()` when `deps` change. With `refreshMs`, loads again on that interval
 * while the page is visible, and right away when the tab becomes visible again.
 * Background refreshes keep the last data on screen and do not flash a loading state.
 */
// keep: a change of deps keeps showing the last answer until the new one comes (pages read a page at a time, 6 Dec 2026).
export function useLoad(loader, deps, { refreshMs = 0, keep = false } = {}) {
  const [state, setState] = useState({ data: undefined, error: null, loading: true })
  const seq = useRef(0)
  const loaderRef = useRef(loader)
  loaderRef.current = loader

  const load = useCallback(async (quiet) => {
    const n = ++seq.current
    if (!quiet) setState((s) => ({ ...s, loading: true, error: null }))
    try {
      const data = await loaderRef.current()
      if (n === seq.current) setState({ data, error: null, loading: false })
    } catch (error) {
      if (n === seq.current) setState((s) => (quiet && s.data !== undefined ? { ...s, loading: false } : { data: undefined, error, loading: false }))
    }
  }, [])

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { if (keep) setState((s) => ({ ...s, loading: true, error: null })); else setState({ data: undefined, error: null, loading: true }); load(keep && state.data !== undefined) }, deps)

  useEffect(() => {
    if (!refreshMs) return undefined
    const tick = () => { if (document.visibilityState === 'visible') load(true) }
    const t = setInterval(tick, refreshMs)
    const onVis = () => { if (document.visibilityState === 'visible') load(true) }
    document.addEventListener('visibilitychange', onVis)
    return () => { clearInterval(t); document.removeEventListener('visibilitychange', onVis) }
  }, [refreshMs, load])

  return { ...state, reload: () => load(true) }
}

/** The value, once it has stopped changing for ms (a search box: one request when typing pauses). */
export function useSettled(value, ms = 300) {
  const [v, setV] = useState(value)
  useEffect(() => { const t = setTimeout(() => setV(value), ms); return () => clearTimeout(t) }, [value, ms])
  return v
}

/** Remembered value in localStorage; storage may be blocked, so every access is guarded. */
export const store = {
  get(key) { try { return localStorage.getItem(key) } catch { return null } },
  set(key, v) { try { localStorage.setItem(key, v) } catch { /* not available */ } },
}
