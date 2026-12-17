/** KPI tiles (Carbon): a flat grid of white tiles, the label on top and a light number below.
 *  items: [label, number, colour, onClick]. Colour (amber, red, violet) tints the number. */
export function Tiles({ items, children }) {
  return (
    <div className="tiles">
      {children}
      {items.map(([l, n, c, onClick]) => {
        const body = <span className="tbody"><span>{l}</span><b>{n}</b></span>
        return onClick
          ? <button key={l} className={`tile ${c || ''}`} onClick={onClick}>{body}</button>
          : <div key={l} className={`tile ${c || ''}`}>{body}</div>
      })}
    </div>
  )
}
