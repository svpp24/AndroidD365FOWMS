import { useCallback, useEffect, useRef, useState } from 'react'

/**
 * Loads data with `loader()` when `deps` change. With `refreshMs`, loads again on that interval
 * while the page is visible, and right away when the tab becomes visible again.
 * Background refreshes keep the last data on screen and do not flash a loading state.
 */
// keep: a change of deps keeps showing the last answer until the new one comes (pages read a page at a time, 6 Dec 2026).
// cache: a key; the last answer under it (this tab, this visit) shows at once and is then read again (6 Dec 2026).
const lastAnswers = new Map()
const pending = new Map()
/** Starts reading what a card further down will show, so it does not wait for the page above it; that card's useLoad uses this read. */
export function prefetch(key, loader) {
  if (pending.has(key) || lastAnswers.has(key)) return // a card with a last answer reads again itself
  const p = loader().then((d) => { lastAnswers.set(key, d); return d }).finally(() => pending.delete(key))
  p.catch(() => { /* the card's own read shows the error */ })
  pending.set(key, p)
}
export function useLoad(loader, deps, { refreshMs = 0, keep = false, cache = '' } = {}) {
  const [state, setState] = useState(() => (cache && lastAnswers.has(cache) ? { data: lastAnswers.get(cache), error: null, loading: true } : { data: undefined, error: null, loading: true }))
  const seq = useRef(0)
  const loaderRef = useRef(loader)
  loaderRef.current = loader
  const cacheRef = useRef(cache)
  cacheRef.current = cache

  // Cards under one key share a read in flight (Settings › Counting: three cards, one count-settings read); reload
  // (after a save) always reads afresh.
  const load = useCallback(async (quiet, fresh = false) => {
    const n = ++seq.current
    if (!quiet) setState((s) => ({ ...s, loading: true, error: null }))
    try {
      const key = cacheRef.current
      let read = key && !fresh ? pending.get(key) : undefined
      if (!read) {
        read = loaderRef.current()
        if (key) { pending.set(key, read); read.catch(() => {}).finally(() => { if (pending.get(key) === read) pending.delete(key) }) }
      }
      const data = await read
      if (n === seq.current) { if (cacheRef.current) lastAnswers.set(cacheRef.current, data); setState({ data, error: null, loading: false }) }
    } catch (error) {
      if (n === seq.current) setState((s) => (quiet && s.data !== undefined ? { ...s, loading: false } : { data: undefined, error, loading: false }))
    }
  }, [])

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => {
    const known = cache && lastAnswers.has(cache) ? lastAnswers.get(cache) : undefined
    if (known !== undefined) setState({ data: known, error: null, loading: true })
    else if (keep) setState((s) => ({ ...s, loading: true, error: null }))
    else setState({ data: undefined, error: null, loading: true })
    load(known !== undefined || (keep && state.data !== undefined))
  }, deps)

  useEffect(() => {
    if (!refreshMs) return undefined
    const tick = () => { if (document.visibilityState === 'visible') load(true) }
    const t = setInterval(tick, refreshMs)
    const onVis = () => { if (document.visibilityState === 'visible') load(true) }
    document.addEventListener('visibilitychange', onVis)
    return () => { clearInterval(t); document.removeEventListener('visibilitychange', onVis) }
  }, [refreshMs, load])

  return { ...state, reload: () => load(true, true) }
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

/** Whether a media query matches now, also after the window is resized or turned. */
export function useMedia(query) {
  const [on, setOn] = useState(() => window.matchMedia(query).matches)
  useEffect(() => {
    const m = window.matchMedia(query), change = () => setOn(m.matches)
    change(); m.addEventListener('change', change)
    return () => m.removeEventListener('change', change)
  }, [query])
  return on
}
