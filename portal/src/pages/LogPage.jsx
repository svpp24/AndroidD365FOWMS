import { api } from '../api.js'
import { Loaded, LogTable } from '../components.jsx'
import { useLoad } from '../hooks.js'

export default function LogPage({ company, store }) {
  const q = useLoad(() => api.log(company), [company])
  return (<><h1>Count log</h1>
    <div className="acts mb"><button className="btn" onClick={q.reload}>Refresh</button></div>
    <div className="card"><Loaded q={q}>{(rows) => <LogTable rows={rows.filter((r) => !store || String(r.countId || '').startsWith(`${store}-C-`))} showCount />}</Loaded></div></>)
}
