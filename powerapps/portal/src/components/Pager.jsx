/**
 * Pages of a long list (user, 4 Dec 2026: lines per page): "1–100 of 301", a Show picker and First / Previous / Next / Last.
 * The page and size are the server's, so only one page is ever loaded.
 */
export function Pager({ page, pages, total, size, onPage, onSize, sizes = [50, 100, 250, 500], label = 'lines' }) {
  const from = total ? (page - 1) * size + 1 : 0
  const to = Math.min(total, page * size)
  const choices = [...new Set([...sizes, size])].sort((a, b) => a - b)
  return (<div className="pager">
    <span className="note">{from.toLocaleString()}–{to.toLocaleString()} of {total.toLocaleString()} {label}</span>
    <span className="grow" />
    <label className="pgsize"><span>Show</span><select value={size} onChange={(e) => onSize(parseInt(e.target.value, 10))} aria-label="Lines per page">
      {choices.map((n) => <option key={n} value={n}>{n}</option>)}</select></label>
    <button className="btn" disabled={page <= 1} onClick={() => onPage(1)}>First</button>
    <button className="btn" disabled={page <= 1} onClick={() => onPage(page - 1)}>Previous</button>
    <span className="pgno">Page {page.toLocaleString()} of {pages.toLocaleString()}</span>
    <button className="btn" disabled={page >= pages} onClick={() => onPage(page + 1)}>Next</button>
    <button className="btn" disabled={page >= pages} onClick={() => onPage(pages)}>Last</button>
  </div>)
}
