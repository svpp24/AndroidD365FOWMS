import { useState } from 'react'
import { api } from '../api.js'
import { Chip, Confirm, Loaded, Modal, Switch } from '../components.jsx'
import { useLoad } from '../hooks.js'
import { when } from '../labels.js'

// Hazard API webhooks (1 Dec 2026): one per calling app. Requests from an app with a webhook switched
// on - or bigger than the limit - are answered "queued"; the count is made in the background and the
// app's webhook is called with the result, signed with its secret.
const STATE = { Queued: ['Queued', 'amber'], Created: ['Created', 'green'], Failed: ['Failed', 'red'] }
const DELIVERY = { None: ['No webhook', 'grey'], Waiting: ['Waiting', 'amber'], Delivered: ['Delivered', 'green'], Failed: ['Not delivered', 'red'] }
const tag = ([text, colour]) => <span className={`st ${colour === 'red' ? 'amber' : colour}`}>{text}</span>

export function WebhooksPage({ company, run, go, embedded }) {
  const q = useLoad(() => api.webhooks(company), [company], { refreshMs: 30000, cache: `webhooks|${company}` })
  const [edit, setEdit] = useState(null)
  const [secret, setSecret] = useState(null)
  const [ask, setAsk] = useState(null)
  const [busy, setBusy] = useState(false)
  const act = async (fn, ok) => { setBusy(true); const r = await run(fn, ok); setBusy(false); q.reload(); return r }

  return (<>
    {!embedded && <h1>Webhooks</h1>}
    <p className="sub">Hazard counts from other systems: where each system is told that its count was made</p>
    <Confirm ask={ask} onClose={() => setAsk(null)} />
    {edit && <EditHook company={company} hook={edit} free={edit.free} busy={busy} onClose={() => setEdit(null)}
      onSave={async (body) => {
        const r = await act(() => api.saveWebhook(company, body), 'Webhook saved.')
        if (r) { setEdit(null); if (r.secret) setSecret({ app: body.name || body.clientId, value: r.secret }) }
      }} />}
    {secret && <Modal title="Signing secret" onClose={() => setSecret(null)} actions={<button className="btn p" onClick={() => setSecret(null)}>Done</button>}>
      <p className="mtext">Give this secret to the team running {secret.app}. Their system checks each call with it.</p>
      <div className="warn">It is shown only now. If it is lost, make a new one.</div>
      <div className="acts mt"><code className="code grow" style={{ wordBreak: 'break-all' }}>{secret.value}</code>
        <button className="btn" onClick={() => navigator.clipboard?.writeText(secret.value)}>Copy</button></div>
    </Modal>}
    <Loaded q={q}>{(d) => {
      const saved = d.apps.filter((a) => a.hook)
      const free = d.apps.filter((a) => !a.hook).map((a) => a.clientId)
      return (<>
        <div className="card"><header><h2>Systems</h2><span className="grow" />
          <button className="btn p" onClick={() => setEdit({ clientId: free[0] || '', name: '', url: '', enabled: true, isNew: true, free })}>Add webhook</button></header>
          <div className="scroll"><table><thead><tr><th>System</th><th>Webhook address</th><th>State</th><th>Secret made</th><th /></tr></thead><tbody>
            {saved.map(({ hook: h, allowed }) => <tr key={h.clientId}>
              <td>{h.name || '—'}<div className="note code">{h.clientId}</div>{!allowed && <div className="note">Not allowed to call the hazard API</div>}</td>
              <td className="code" style={{ wordBreak: 'break-all' }}>{h.url}</td>
              <td>{h.enabled ? tag(['On', 'green']) : tag(['Off', 'grey'])}</td>
              <td>{h.secretMade ? when(h.secretMade) : '—'}</td>
              <td><div className="acts">
                <button className="btn sm" disabled={busy} onClick={() => setEdit({ ...h, isNew: false })}>Edit</button>
                <button className="btn sm" disabled={busy} onClick={async () => {
                  const r = await act(() => api.pingWebhook(company, h.clientId))
                  if (r) run(() => Promise.resolve(r), r.ok ? `Test call answered ${r.status}.` : `Test call failed: ${r.error || r.status}`)
                }}>Test</button>
                <button className="btn sm" disabled={busy} onClick={() => setAsk({
                  title: `New secret for ${h.name || h.clientId}?`, text: 'The old secret stops working at once. Their system needs the new one before the next call.',
                  yes: 'Make new secret', no: 'Keep the old one',
                  run: async () => { const r = await act(() => api.webhookSecret(company, h.clientId)); if (r) setSecret({ app: h.name || h.clientId, value: r.secret }) },
                })}>New secret</button>
                <button className="btn sm d" disabled={busy} onClick={() => setAsk({
                  title: `Remove the webhook of ${h.name || h.clientId}?`, text: 'Its requests are no longer queued unless they are big, and nothing more is sent to this address.',
                  yes: 'Remove', no: 'Keep', run: () => act(() => api.deleteWebhook(company, h.clientId), 'Webhook removed.'),
                })}>Remove</button>
              </div></td>
            </tr>)}
            {!saved.length && <tr><td colSpan="5" className="empty">No webhooks yet.</td></tr>}
          </tbody></table></div>
          <div className="pad note">
            A request is answered <b>queued</b> when the system has a webhook switched on, or when it has more than {d.largeRequest.toLocaleString()} bins and items.
            The count is made within a minute. The webhook then gets <span className="code">count.created</span> or <span className="code">count.failed</span>,
            signed: <span className="code">X-InventoryHub-Signature: sha256=</span>HMAC-SHA256 of <span className="code">{'{X-InventoryHub-Timestamp}.{body}'}</span> with the secret.
            If it does not answer 2xx it is tried again after 1, 5 and 15 minutes, 1 and 6 hours.
          </div>
        </div>
        <div className="card"><header><h2>Queued requests</h2></header>
          <div className="scroll"><table><thead><tr><th>Received</th><th>Reference</th><th>Store</th><th className="num">Lines</th><th>Count</th><th>Webhook</th><th /></tr></thead><tbody>
            {d.requests.map((r) => <tr key={r.requestId}>
              <td>{when(r.received)}<div className="note code">{r.requestId}</div></td>
              <td>{r.reference}<div className="note">{(saved.find((a) => a.hook.clientId === r.client)?.hook.name) || r.client}</div></td>
              <td><Chip>{r.store}</Chip></td>
              <td className="num">{r.lines.toLocaleString()}</td>
              <td>{tag(STATE[r.state] || [r.state, 'grey'])}
                {r.countId && <div><a onClick={() => go('count', { id: r.countId })}>{r.countId}</a></div>}
                {r.message && <div className="note">{r.errorCode ? `${r.errorCode}: ` : ''}{r.message}</div>}</td>
              <td>{r.state === 'Queued' ? '—' : tag(DELIVERY[r.delivery] || [r.delivery, 'grey'])}
                {r.deliveryTries > 0 && <div className="note">{r.deliveryTries} {r.deliveryTries === 1 ? 'try' : 'tries'}{r.delivered ? ` · ${when(r.delivered)}` : ''}</div>}
                {r.deliveryError && <div className="note">{r.deliveryError}</div>}
                {r.delivery === 'Waiting' && r.nextDelivery && r.deliveryTries > 0 && <div className="note">Next try {when(r.nextDelivery)}</div>}</td>
              <td>{['Delivered', 'Failed'].includes(r.delivery) && <button className="btn sm" disabled={busy}
                onClick={() => act(() => api.resendWebhook(company, r.requestId), 'Sent again within a minute.')}>Send again</button>}</td>
            </tr>)}
            {!d.requests.length && <tr><td colSpan="7" className="empty">No queued requests.</td></tr>}
          </tbody></table></div>
        </div>
      </>)
    }}</Loaded>
  </>)
}

function EditHook({ hook, free, busy, onClose, onSave }) {
  const [h, setH] = useState(hook)
  const set = (k, v) => setH({ ...h, [k]: v })
  const ok = h.clientId.trim() && /^https:\/\//i.test(h.url.trim())
  return (
    <Modal title={h.isNew ? 'Add webhook' : `Webhook of ${h.name || h.clientId}`} onClose={onClose} busy={busy} actions={<>
      <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
      <button className="btn p" disabled={busy || !ok} onClick={() => onSave({ clientId: h.clientId.trim(), name: h.name.trim(), url: h.url.trim(), enabled: h.enabled })}>{busy ? 'Saving…' : 'Save'}</button>
    </>}>
      <div className="form">
        <label>System's app (Entra client ID)
          {h.isNew && free?.length
            ? <select value={h.clientId} onChange={(e) => set('clientId', e.target.value)}>{free.map((id) => <option key={id} value={id}>{id}</option>)}</select>
            : <input value={h.clientId} onChange={(e) => set('clientId', e.target.value)} disabled={!h.isNew} placeholder="00000000-0000-0000-0000-000000000000" />}
        </label>
        <label>Name<input value={h.name} onChange={(e) => set('name', e.target.value)} maxLength={60} placeholder="Hazard system" /></label>
        <label>Webhook address<input value={h.url} onChange={(e) => set('url', e.target.value)} placeholder="https://" /></label>
        <Switch on={h.enabled} onChange={(v) => set('enabled', v)} label="Send results to this address" note="Off: requests are answered at once again, unless they are big." />
      </div>
      {h.isNew && <p className="note mt">A signing secret is made when you save, and shown once.</p>}
    </Modal>
  )
}
