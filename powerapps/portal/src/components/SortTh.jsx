/** The next sort after a click on a column: the other way round on the same column, else that column from low to high. */
export const nextSort = (sort, col) => ({ col, dir: sort.col === col ? -sort.dir : 1 })

/** A column heading that sorts its table: click again to reverse. sort = { col, dir }; onSort(col). */
export function SortTh({ col, sort, onSort, className = '', children }) {
  const on = sort.col === col
  return (
    <th className={`sortable ${className}`} onClick={() => onSort(col)} aria-sort={on ? (sort.dir > 0 ? 'ascending' : 'descending') : 'none'}>
      {children}{on && <span className="sortmark">{sort.dir > 0 ? ' ▲' : ' ▼'}</span>}
    </th>
  )
}
