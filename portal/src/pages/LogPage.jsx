import { api } from '../api.js'
import { Loaded, LogTable } from '../components.jsx'
import { useLoad } from '../hooks.js'

export default function LogPage({ company }) {
  const q = useLoad(() => api.log(company), [company])
  return (<><h1>Count log</h1><p className="sub">Every action, with the user ID and where it happened. The last 200 over your counts.</p>
    <div className="acts mb"><button className="btn" onClick={q.reload}>Refresh</button></div>
    <div className="card"><Loaded q={q}>{(rows) => <LogTable rows={rows} showCount />}</Loaded></div></>)
}
