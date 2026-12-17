import { useEffect, useState } from 'react'
import { api } from '../api.js'
import { Chip, Filters, Icon, Loaded, Modal, PageHead, Pager } from '../components.jsx'
import * as G from '../hazardGuide.js'
import { useLoad, useSettled } from '../hooks.js'
import { when } from '../labels.js'
import { copyText } from './Devices.jsx'

// Hazard count's two pages (user, 17 Dec 2026): the requests other systems sent, and what they need to call the API.
const STATE = { Queued: ['Queued', 'amber'], Created: ['Count made', 'green'], Failed: ['Refused', 'red'], Repeated: ['Sent again', 'grey'] }
const DELIVERY = { Waiting: 'Webhook waiting', Delivered: 'Webhook delivered', Failed: 'Webhook not delivered' }
const State = ({ s }) => { const [t, c] = STATE[s] || [s, 'grey']; return <span className={`st ${c}`}>{t}</span> }
const pretty = (t) => { try { return JSON.stringify(JSON.parse(t), null, 2) } catch { return t } }

function Copy({ text, label = 'Copy', className = 'btn sm' }) {
  const [done, setDone] = useState('')
  useEffect(() => { if (!done) return undefined; const t = setTimeout(() => setDone(''), 2000); return () => clearTimeout(t) }, [done])
  return <button className={className} onClick={async () => setDone(await copyText(text) ? 'Copied' : 'Could not copy')}>{done || label}</button>
}

/** Text to copy, whole: long lines wrap. */
const Code = ({ title, text, note }) => (
  <div className="codebox"><div className="codehead"><b>{title}</b><Copy text={text} /></div>{note && <p className="note">{note}</p>}<pre className="code">{text}</pre></div>
)

// ---------------- Requests ----------------

export function HazardRequestsPage({ company, go, store }) {
  const [state, setState] = useState('')
  const [typed, setTyped] = useState('')
  const find = useSettled(typed.trim())
  const [page, setPage] = useState(1)
  const [size, setSize] = useState(50)
  const [open, setOpen] = useState('')
  useEffect(() => setPage(1), [state, find, size, store])
  const q = useLoad(() => api.hazardRequests(company, { state, q: find, page, size, store }), [company, state, find, page, size, store], { refreshMs: 30000, keep: true })
  return (<>
    <PageHead caption="All companies · hazard counts" title="Hazard requests">
      <button className="btn" onClick={() => go('hazardsetup')}><Icon name="link" size={18} /> API setup</button>
      <button className="btn" onClick={q.reload}><Icon name="sync" size={18} /> Refresh</button>
    </PageHead>
    {open && <RequestDialog company={company} id={open} go={go} onClose={() => setOpen('')} />}
    <div className="acts mb">
      <input className="grow" type="search" value={typed} onChange={(e) => setTyped(e.target.value)} placeholder="Reference, store, company, count or request" aria-label="Search" />
    </div>
    <Loaded q={q}>{(d) => (<>
      <Filters value={state} onChange={setState} items={[['', 'All', d.all], ['Created', 'Count made', d.created], ['Queued', 'Queued', d.queued], ['Failed', 'Refused', d.failed], ['Repeated', 'Sent again', d.repeated]]} />
      <div className="card">
        <div className="scroll"><table><thead><tr><th>Received</th><th>Reference</th><th>From</th><th>Store</th><th className="num">Bins and items</th><th>Result</th><th>Count</th></tr></thead><tbody>
          {d.rows.map((r) => (
            <tr key={r.requestId} className="click" onClick={() => setOpen(r.requestId)}>
              <td>{when(r.received)}<div className="note code wrapall">{r.requestId}</div></td>
              <td><b className="wrapall">{r.reference || '—'}</b></td>
              <td>{r.clientName || <span className="code wrapall">{r.client}</span>}</td>
              <td>{r.store ? <Chip>{r.store}</Chip> : '—'}{r.company && <div className="note">{r.company}</div>}</td>
              <td className="num">{r.lines.toLocaleString()}</td>
              <td><State s={r.state} />{(r.message || r.note) && <div className="note">{[r.message, r.note].filter(Boolean).join(' ')}</div>}
                {DELIVERY[r.delivery] && <div className="note">{DELIVERY[r.delivery]}</div>}</td>
              <td>{r.countId || '—'}</td>
            </tr>
          ))}
          {!d.rows.length && <tr><td colSpan="7" className="empty">{state || find || store ? 'No requests found.' : 'No requests yet.'}</td></tr>}
        </tbody></table></div>
        {d.total > 50 && <Pager page={d.page} pages={d.pages} total={d.total} size={size} label="requests" onPage={setPage} onSize={setSize} />}
        <div className="pad note">
          Every request from an allowed system, from 17 December 2026; before that only queued ones. {d.keptDays > 0 ? `${company}'s are kept ${d.keptDays} days (Settings, Clean-up).` : `${company}'s are not removed by clean-up.`} Calls
          with a wrong token are refused and not listed.
        </div>
      </div>
    </>)}</Loaded>
  </>)
}

function RequestDialog({ company, id, go, onClose }) {
  const q = useLoad(() => api.hazardRequest(company, id), [company, id])
  return (
    <Modal title={id} wide onClose={onClose} actions={<button className="btn p" onClick={onClose}>Close</button>}>
      <Loaded q={q}>{({ request: r, body, answer }) => (<>
        <p className="mtext"><State s={r.state} /> {[r.reference, r.company, r.store, when(r.received)].filter(Boolean).join(' · ')}<br />
          <span className="note">From {r.clientName ? `${r.clientName}, ` : ''}<span className="code wrapall">{r.client}</span></span></p>
        {r.countId && <p className="mtext">Count {r.company === company ? <a onClick={() => go('count', { id: r.countId })}>{r.countId}</a> : <>{r.countId} <span className="note">(in {r.company})</span></>}</p>}
        {r.note && <div className="warn mb">{r.note}</div>}
        {r.deliveryError && <div className="warn mb">Webhook: {r.deliveryError}</div>}
        {body === null || body === undefined ? <p className="note">The request itself was not kept. Queued requests from before 17 December 2026 lost it once their count was made.</p>
          : <Code title="Request" text={pretty(body)} />}
        <Code title={r.direct ? `Answer (HTTP ${r.httpStatus})` : 'Result (first answered 202 Queued)'} text={pretty(answer)} />
      </>)}</Loaded>
    </Modal>
  )
}

// ---------------- API setup ----------------

const Seg = ({ items, value, onChange }) => <div className="seg">{items.map(([k, l]) => <button key={k} className={value === k ? 'on' : ''} aria-pressed={value === k} onClick={() => onChange(k)}>{l}</button>)}</div>

export function HazardSetupPage({ company, go }) {
  const q = useLoad(() => api.hazardSetup(company), [company])
  const [tool, setTool] = useState('curl')
  const [req, setReq] = useState('sample')
  const [res, setRes] = useState('made')
  const [st, setSt] = useState('sample')
  const origin = window.location.origin
  return (<Loaded q={q}>{(s) => {
    const a = G.addresses(s, origin)
    const text = G.guide(s, origin)
    const save = () => {
      const url = URL.createObjectURL(new Blob([text], { type: 'text/markdown' }))
      const l = document.createElement('a')
      l.href = url; l.download = 'hazard-count-api.md'; l.click()
      setTimeout(() => URL.revokeObjectURL(url), 1000)
    }
    const answer = G.responses.find(([k]) => k === res)
    return (<>
      <PageHead caption="All companies · hazard counts" title="Hazard API setup">
        <button className="btn" onClick={() => go('hazardlog')}><Icon name="download" size={18} /> Requests</button>
        <button className="btn" onClick={save}>Download guide</button>
        <Copy text={text} label="Copy whole guide" className="btn p" />
      </PageHead>
      {!s.configured && <div className="warn mb"><b>The hazard API is off.</b> Every call is answered 503 until the middleware has the settings HAZARD_API_CLIENTS (the calling
        systems' client IDs) and HAZARD_API_AUDIENCE. setup.ps1 sets them with -HazardClients and -HazardAudience.</div>}

      <div className="card"><header><h2>Addresses</h2></header><div className="scroll"><table><tbody>
        {[['Ask for a count', 'POST', a.create], ['State of a count', 'GET', a.status], ['State of a queued request', 'GET', a.queued], ['Token', 'POST', a.token], ['Scope', '', a.scope]].map(([l, m, v]) => (
          <tr key={l}><td><b>{l}</b></td><td>{m}</td><td className="code wrapall">{v}</td><td><Copy text={v} /></td></tr>))}
      </tbody></table></div></div>

      <div className="card"><header><h2>Systems allowed to call</h2></header><div className="scroll"><table><thead><tr><th>System</th><th>Client ID</th><th>Webhook</th><th /></tr></thead><tbody>
        {s.apps.map((x) => <tr key={x.clientId}><td>{x.name || '—'}</td><td className="code wrapall">{x.clientId}</td><td>{x.webhook ? 'Yes' : 'No'}</td><td><Copy text={x.clientId} /></td></tr>)}
        {!s.apps.length && <tr><td colSpan="4" className="empty">No system is allowed yet.</td></tr>}
      </tbody></table></div><div className="pad note">The list is the middleware setting HAZARD_API_CLIENTS. Webhooks are set up in <a onClick={() => go('settings', { tab: 'webhooks' })}>Settings</a>.</div></div>

      <div className="card"><header><h2>How to call it</h2></header><div className="pad">
        <p className="mtext">The system signs in with its own Entra app and sends the token with each call. Its team puts in its own client ID and secret.</p>
        <Seg items={[['curl', 'curl'], ['powershell', 'PowerShell']]} value={tool} onChange={setTool} />
        {G.calls(s, origin)[tool].map(([t, c]) => <Code key={t} title={t} text={c} />)}
      </div></div>

      <div className="card"><header><h2>Request</h2></header><div className="pad">
        <p className="mtext">Only company, store and reference are required. Without bins, the supervisor adds them in the portal before releasing the count.</p>
        <Seg items={[['sample', 'Sample'], ['schema', 'JSON Schema']]} value={req} onChange={setReq} />
        {req === 'sample' ? <Code title="Request sample" text={G.requestSample} /> : <Code title="Request schema" text={G.requestSchema} />}
      </div></div>

      <div className="card"><header><h2>Response</h2></header><div className="pad">
        <Seg items={[...G.responses.map(([k, l]) => [k, l]), ['schema', 'JSON Schema']]} value={res} onChange={setRes} />
        {answer ? <Code title={answer[1]} text={answer[3]} note={answer[2]} /> : <Code title="Response schema" text={G.responseSchema} />}
      </div></div>

      <div className="card"><header><h2>State</h2></header><div className="pad">
        <Seg items={[['sample', 'Count'], ['schema', 'Count: JSON Schema'], ['queued', 'Queued request'], ['queuedSchema', 'Queued request: JSON Schema']]} value={st} onChange={setSt} />
        {st === 'sample' && <Code title="State of a count" text={G.statusSample} />}
        {st === 'schema' && <Code title="State schema" text={G.statusSchema} />}
        {st === 'queued' && <Code title="State of a queued request" text={G.queuedSample} note={`Requests with more than ${s.largeRequest.toLocaleString()} bins and items, and every request of a system with a webhook, are queued.`} />}
        {st === 'queuedSchema' && <Code title="Queued request schema" text={G.resultSchemaText} />}
      </div></div>

      <div className="card"><header><h2>Errors</h2></header><div className="scroll"><table><thead><tr><th>HTTP</th><th>errorCode</th><th>Meaning</th><th>What to do</th></tr></thead><tbody>
        {G.errors.map(([h, c, w, d]) => <tr key={h + c}><td>{h}</td><td className="code">{c}</td><td>{w}</td><td>{d}</td></tr>)}
      </tbody></table></div></div>

      <div className="card"><header><h2>Webhook calls</h2></header>
        <div className="pad"><p className="mtext">Optional. The result of each queued request is sent to the system's https address. {G.RETRIES}</p></div>
        <div className="scroll"><table><thead><tr><th>Header</th><th>Value</th></tr></thead><tbody>{G.headers.map(([h, v]) => <tr key={h}><td className="code wrapall">{h}</td><td>{v}</td></tr>)}</tbody></table></div>
        <div className="pad">{G.webhookSamples.map(([e, t]) => <Code key={e} title={e} text={t} />)}</div></div>
    </>)
  }}</Loaded>)
}
