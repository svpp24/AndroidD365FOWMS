/** A row of buttons with one chosen: items = [[key, label]]. tabs: it switches the card below, so it is announced as tabs. */
export function Seg({ items, value, onChange, tabs = false }) {
  return (
    <div className="seg" role={tabs ? 'tablist' : undefined}>
      {items.map(([k, l]) => (
        <button key={k} className={value === k ? 'on' : ''} role={tabs ? 'tab' : undefined} aria-selected={tabs ? value === k : undefined} onClick={() => onChange(k)}>{l}</button>
      ))}
    </div>
  )
}
