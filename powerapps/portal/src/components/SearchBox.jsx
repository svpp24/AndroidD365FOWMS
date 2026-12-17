/** A search asked of the server on Enter or Search; Clear shows while a search is on. value = the box, query = what was searched for. */
export function SearchBox({ value, onChange, onSearch, query, onClear, placeholder, label }) {
  return (<>
    <input className="search" type="search" placeholder={placeholder} value={value} aria-label={label}
      onChange={(e) => onChange(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') onSearch() }} />
    <button className="btn" onClick={onSearch}>Search</button>
    {query && <button className="btn" onClick={onClear}>Clear</button>}
  </>)
}
