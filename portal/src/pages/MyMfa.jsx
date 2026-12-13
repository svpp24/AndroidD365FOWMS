import { useEffect, useState } from 'react'
import QRCode from 'qrcode'
import { api } from '../api.js'
import { Modal } from '../components.jsx'

// Recovery codes (user, 13 Dec 2026: "yes add recovery codes"): the way in when the phone with the authenticator
// is lost. Shown once at set-up and whenever new ones are made; the middleware keeps only a keyed hash of each.

export const RECOVERY_NOTE = 'Each code works once. Keep them somewhere safe - they are the way in if you lose your phone.'

async function copyText(text) {
  try { await navigator.clipboard.writeText(text); return true } catch { /* not allowed: fall back */ }
  try {
    const t = document.createElement('textarea')
    t.value = text; t.setAttribute('readonly', ''); t.style.position = 'fixed'; t.style.opacity = '0'
    document.body.appendChild(t); t.select()
    const ok = document.execCommand('copy')
    document.body.removeChild(t)
    return ok
  } catch { return false }
}

const codesText = (userId, codes) => [
  `Inventory hub - recovery codes for ${userId}`,
  `Made ${new Date().toLocaleString()}`,
  RECOVERY_NOTE,
  '',
  ...codes,
  '',
].join('\r\n')

/** The codes, with Copy and Download (.txt). The caller adds the "I've saved them" button. */
export function RecoveryCodes({ userId, codes }) {
  const [copied, setCopied] = useState('')
  const copy = async () => setCopied((await copyText(codesText(userId, codes))) ? 'Copied.' : 'Copy did not work here - use Download instead.')
  const download = () => {
    const url = URL.createObjectURL(new Blob([codesText(userId, codes)], { type: 'text/plain' }))
    const a = document.createElement('a')
    a.href = url; a.download = `inventory-hub-recovery-codes-${userId}.txt`
    document.body.appendChild(a); a.click(); a.remove()
    setTimeout(() => URL.revokeObjectURL(url), 1000)
  }
  return (
    <div className="rc">
      <div className="warn" role="status">{RECOVERY_NOTE} This is the only time they are shown.</div>
      <ol className="rc-list mono">{codes.map((c) => <li key={c}>{c}</li>)}</ol>
      <div className="rc-btns">
        <button type="button" className="btn" onClick={copy}>Copy</button>
        <button type="button" className="btn" onClick={download}>Download (.txt)</button>
      </div>
      {copied && <p className="note" role="status">{copied}</p>}
    </div>
  )
}

/**
 * The signed-in user's own sign-in security: recovery codes left, new recovery codes, and moving the
 * authenticator to a new phone. `fresh` = { token, until } from the code step: changes within those minutes
 * need no code; after that, the current 6-digit code. `note` = what the sign-in said (a recovery code was used,
 * or codes are offered to a user set up before they existed).
 */
export function MyMfaDialog({ user, fresh, note, onClose }) {
  const [info, setInfo] = useState(null)
  const [view, setView] = useState('home') // home | codes | phone | phoneDone
  const [codes, setCodes] = useState([])
  const [phone, setPhone] = useState(null) // { key, uri }
  const [qr, setQr] = useState('')
  const [code, setCode] = useState('')
  const [err, setErr] = useState('')
  const [busy, setBusy] = useState(false)
  const freshOk = fresh?.token && Date.now() < fresh.until

  const load = () => api.myMfa().then(setInfo, (ex) => setErr(ex.message))
  useEffect(() => { load() }, [])
  useEffect(() => {
    if (!phone) return setQr('')
    QRCode.toDataURL(phone.uri, { errorCorrectionLevel: 'M', margin: 2, width: 240, color: { dark: '#0F172A', light: '#FFFFFF' } }).then(setQr, () => setQr(''))
  }, [phone])

  const proof = () => (freshOk ? { freshToken: fresh.token } : { code: code.replace(/\s/g, '') })
  const act = async (fn) => {
    if (!freshOk && !/^\d{6}$/.test(code.replace(/\s/g, ''))) return setErr('Enter the 6-digit code your authenticator app shows now.')
    setBusy(true); setErr('')
    try { await fn() } catch (ex) { setErr(ex.message) } finally { setBusy(false); setCode('') }
  }
  const newCodes = () => act(async () => { const r = await api.newRecoveryCodes(proof()); setCodes(r.recoveryCodes); setView('codes') })
  const newPhone = () => act(async () => { const r = await api.newAuthenticator(proof()); setPhone(r); setView('phone') })
  const confirmPhone = async (e) => {
    e.preventDefault()
    if (!/^\d{6}$/.test(code.replace(/\s/g, ''))) return setErr('Enter the 6-digit code the app on your new phone shows.')
    setBusy(true); setErr('')
    try { await api.confirmAuthenticator(code.replace(/\s/g, '')); setPhone(null); setView('phoneDone'); load() } catch (ex) { setErr(ex.message) } finally { setBusy(false); setCode('') }
  }
  const back = () => { setView('home'); setErr(''); setCodes([]); load() }

  if (view === 'codes') {
    return (
      <Modal title="Your new recovery codes" onClose={back} actions={<button className="btn p" onClick={back}>I've saved them</button>}>
        <p className="mtext">Your earlier recovery codes no longer work.</p>
        <RecoveryCodes userId={user.userId} codes={codes} />
      </Modal>
    )
  }
  if (view === 'phone' && phone) {
    return (
      <Modal title="Set up your authenticator again" onClose={back} busy={busy} actions={<>
        <button className="btn" onClick={back} disabled={busy}>Cancel</button>
        <button className="btn p" onClick={confirmPhone} disabled={busy}>{busy ? 'Checking…' : 'Confirm'}</button>
      </>}>
        <form onSubmit={confirmPhone}>
          <p className="mtext">In the authenticator app on your new phone, add an account and scan this code. Until you confirm, your old phone's codes keep working.</p>
          <div className="qrbox si-qr">{qr ? <img src={qr} alt="QR code to add Inventory hub to your authenticator app" /> : null}</div>
          <p className="note">Can't scan it? Enter this key in the app instead: <span className="mono si-key">{phone.key.match(/.{1,4}/g).join(' ')}</span></p>
          <label className="fld">6-digit code from the new phone<input value={code} onChange={(e) => setCode(e.target.value)} inputMode="numeric" autoComplete="one-time-code" maxLength={7} autoFocus /></label>
          {err && <div className="err" role="alert">{err}</div>}
        </form>
      </Modal>
    )
  }
  return (
    <Modal title="Sign-in security" onClose={onClose} busy={busy} actions={<button className="btn" onClick={onClose} disabled={busy}>Close</button>}>
      {view === 'phoneDone' && <div className="ok" role="status">Your new phone is set up. Codes from the old phone no longer work.</div>}
      {note?.recoveryUsed && view === 'home' && (
        <div className="warn" role="status">
          You signed in with a recovery code. {note.recoveryCodesLeft === 1 ? '1 code is' : `${note.recoveryCodesLeft} codes are`} left.
          {' '}If you lost your phone, set up the authenticator on your new phone now.
        </div>
      )}
      {note?.offerRecoveryCodes && !note?.recoveryUsed && view === 'home' && (
        <div className="warn" role="status">Recovery codes are the way in if you lose your phone. Create them now and keep them somewhere safe.</div>
      )}
      <p className="mtext rc-left">
        {info ? <>Recovery codes left: <b>{info.recoveryCodesLeft}</b>{info.recoveryCodesLeft === 0 ? ' - create some so you can still sign in if you lose your phone.' : ''}</> : 'Loading…'}
      </p>
      {!freshOk && (
        <label className="fld">6-digit code from your authenticator app
          <input value={code} onChange={(e) => setCode(e.target.value)} inputMode="numeric" autoComplete="one-time-code" maxLength={7} />
          <span className="note">Each code works once: if you just signed in with one, wait for the next.</span>
        </label>
      )}
      {err && <div className="err" role="alert">{err}</div>}
      <div className="rc-btns">
        <button className="btn p" onClick={newCodes} disabled={busy}>{info?.recoveryCodesLeft ? 'New recovery codes' : 'Create recovery codes'}</button>
        <button className="btn" onClick={newPhone} disabled={busy}>Set up authenticator again</button>
      </div>
      <p className="note">New recovery codes replace the old ones. Setting up again moves your sign-in codes to another phone.</p>
    </Modal>
  )
}
