export function Loading() { return <div className="empty">Loading…</div> }

/** Shows a load error with the server's message, and a Try again button. */
export function LoadError({ error, retry }) {
  if (!error) return null
  return <div className="err mb">{error.message}{retry && <> <button className="btn" onClick={retry}>Try again</button></>}</div>
}

/** Standard wrapper for a page's loaded data: loading, error, or the content. */
export function Loaded({ q, children }) {
  if (q.error && q.data === undefined) return <LoadError error={q.error} retry={q.reload} />
  if (q.data === undefined) return <Loading />
  return children(q.data)
}
