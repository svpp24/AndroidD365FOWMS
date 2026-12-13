import { useEffect, useState } from 'react'
import QRCode from 'qrcode'
import { api } from '../api.js'
import { Icon } from '../components.jsx'
import logo from '../assets/app-logo.png'
import { RecoveryCodes } from './MyMfa.jsx'

/** Passwords replace PINs (user, 6 Dec 2026): the middleware's rule, checked here first so the form can say so at once. */
export const PASSWORD_RULE = 'At least 8 characters, with at least one letter and one digit. It works on the handhelds too.'
export const passwordProblem = (p) => (p.length < 8 || !/\p{L}/u.test(p) || !/\d/.test(p) ? 'The password must be at least 8 characters, with at least one letter and one digit.' : p.length > 128 ? 'The password must be at most 128 characters.' : '')

export default function SignIn({ onSignIn, notice }) {
  const [id, setId] = useState('')
  const [pin, setPin] = useState('')
  const [err, setErr] = useState('')
  const [busy, setBusy] = useState(false)
  // A forced change (user, 1 Dec 2026; a password since 6 Dec): the middleware answers MUST_CHANGE_PIN, the form asks for a new password.
  const [mustChange, setMustChange] = useState(false)
  const [newPin, setNewPin] = useState('')
  const [newPin2, setNewPin2] = useState('')
  // MFA (13 Dec 2026): after the password, the authenticator app's code; the first time, set-up with a QR code.
  const [mfa, setMfa] = useState(null) // { kind: 'code' | 'setup', token, key, uri }
  const [code, setCode] = useState('')
  const [qr, setQr] = useState('')
  useEffect(() => {
    if (mfa?.kind !== 'setup') return setQr('')
    QRCode.toDataURL(mfa.uri, { errorCorrectionLevel: 'M', margin: 2, width: 240, color: { dark: '#0F172A', light: '#FFFFFF' } })
      .then(setQr, () => setQr(''))
  }, [mfa])

  const restart = () => { setMfa(null); setCode(''); setErr('') }

  // Recovery codes (13 Dec 2026): a first set-up ends with them, shown here once before the portal opens.
  const [shown, setShown] = useState(null) // the sign-in answer while its recovery codes are on screen
  const after = (r) => onSignIn(r.user, {
    fresh: r.freshToken ? { token: r.freshToken, until: Date.now() + 9 * 60 * 1000 } : null,
    recoveryUsed: !!r.recoveryUsed, recoveryCodesLeft: r.recoveryCodesLeft ?? 0, offerRecoveryCodes: !!r.offerRecoveryCodes,
  })

  const submitCode = async (e) => {
    e.preventDefault()
    const typed = code.trim()
    // The 6-digit code, or (once set up) a recovery code: 10 letters and digits, with or without the dash.
    const six = /^\d{6}$/.test(typed.replace(/\s/g, ''))
    const recovery = mfa.kind === 'code' && /^[A-Za-z0-9]{10}$/.test(typed.replace(/[\s-]/g, ''))
    if (!six && !recovery) return setErr(mfa.kind === 'code' ? 'Enter the 6-digit code from your authenticator app, or one of your recovery codes.' : 'Enter the 6-digit code from your authenticator app.')
    setBusy(true); setErr('')
    try {
      const r = await api.signInCode(mfa.token, six ? typed.replace(/\s/g, '') : typed)
      setCode('')
      if (r.recoveryCodes?.length) return setShown(r)
      after(r)
    } catch (ex) {
      setCode('')
      if (ex.errorCode === 'MFA_EXPIRED' || ex.errorCode === 'LOCKED_OUT') setMfa(null)
      setErr(ex.message)
    } finally {
      setBusy(false)
    }
  }

  const submit = async (e) => {
    e.preventDefault()
    if (!id.trim() || !pin) return setErr(mustChange ? 'Enter your current password or PIN.' : 'Enter your user ID and password.')
    if (mustChange) {
      if (!newPin) return setErr('Enter a new password.')
      if (passwordProblem(newPin)) return setErr(passwordProblem(newPin))
      if (newPin !== newPin2) return setErr('The two new passwords are not the same.')
      if (newPin === pin) return setErr('The new password must be different from the current one.')
    }
    setBusy(true); setErr('')
    try {
      const r = await api.signIn(id.trim(), pin, mustChange ? newPin : undefined)
      setPin(''); setNewPin(''); setNewPin2('')
      if (r.mfa) { setMustChange(false); setMfa({ kind: r.mfa, token: r.mfaToken, key: r.key, uri: r.uri }); return }
      onSignIn(r.user)
    } catch (ex) {
      if (ex.errorCode === 'MUST_CHANGE_PIN') setMustChange(true)
      setErr(ex.message)
    } finally {
      setBusy(false)
    }
  }

  return (
    // Sign-in (user, 2 Dec 2026): a navy dot grid with a teal glow, the white card in the middle and the
    // app's logo on a rounded white tile over its top edge - the same look as the handheld sign-in.
    <div className="si">
      <div className="si-card">
        <div className="si-logo"><img src={logo} alt="" /></div>
        <div className="si-name">Inventory hub</div>
        {shown ? (
          <div className="si-rc">
            <h1>Save your recovery codes</h1>
            <p className="note">If you lose your phone, sign in with one of these instead of the 6-digit code.</p>
            <RecoveryCodes userId={shown.user.userId} codes={shown.recoveryCodes} />
            <button type="button" className="btn o wide" onClick={() => after(shown)}>I've saved them<Icon name="chev" size={16} /></button>
          </div>
        ) : mfa ? (
          <form onSubmit={submitCode}>
            <h1>{mfa.kind === 'setup' ? 'Set up your authenticator' : 'Enter your code'}</h1>
            {mfa.kind === 'setup' ? <>
              <p className="note">The portal asks for a code from an authenticator app (Microsoft Authenticator, Google Authenticator or similar) each time you sign in. In the app, add an account and scan this code:</p>
              <div className="qrbox si-qr">{qr ? <img src={qr} alt="QR code to add Inventory hub to your authenticator app" /> : null}</div>
              <p className="note">Can't scan it? Enter this key in the app instead: <span className="mono si-key">{mfa.key.match(/.{1,4}/g).join(' ')}</span></p>
            </> : <p className="note">Open your authenticator app and enter the 6-digit code it shows for Inventory hub ({id.trim().toUpperCase()}). Lost your phone? Enter one of your recovery codes instead.</p>}
            {mfa.kind === 'setup'
              ? <label>6-digit code<input value={code} onChange={(e) => setCode(e.target.value)} inputMode="numeric" autoComplete="one-time-code" maxLength={7} autoFocus /></label>
              : <label>6-digit code or recovery code<input value={code} onChange={(e) => setCode(e.target.value)} autoComplete="one-time-code" autoCapitalize="characters" spellCheck={false} maxLength={14} autoFocus /></label>}
            {err && <div className="err" role="alert">{err}</div>}
            <button className="btn o wide" disabled={busy}>{busy ? 'Checking…' : mfa.kind === 'setup' ? 'Confirm and sign in' : 'Sign in'}<Icon name="chev" size={16} /></button>
            <button type="button" className="btn wide si-back" onClick={restart} disabled={busy}>Back</button>
          </form>
        ) : (
        <form onSubmit={submit}>
          <h1>{mustChange ? 'Set your password' : 'Sign in'}</h1>
          <label>User ID<input value={id} onChange={(e) => { setId(e.target.value); setMustChange(false) }} autoComplete="username" autoCapitalize="characters" autoFocus /></label>
          <label>{mustChange ? 'Current password or PIN' : 'Password'}<input type="password" value={pin} onChange={(e) => setPin(e.target.value)} autoComplete="current-password" /></label>
          {mustChange && <>
            <label>New password<input type="password" value={newPin} onChange={(e) => setNewPin(e.target.value)} autoComplete="new-password" autoFocus /></label>
            <label>New password again<input type="password" value={newPin2} onChange={(e) => setNewPin2(e.target.value)} autoComplete="new-password" /></label>
            <p className="note">{PASSWORD_RULE}</p>
          </>}
          {notice && !err && <div className="warn" role="status">{notice} Sign in again.</div>}
          {err && <div className={mustChange && (err.startsWith('Your password must be changed') || err.startsWith('Passwords replace PINs')) ? 'warn' : 'err'} role="alert">{err}</div>}
          <button className="btn o wide" disabled={busy}>{busy ? (mustChange ? 'Changing…' : 'Signing in…') : (mustChange ? 'Set password and sign in' : 'Sign in')}<Icon name="chev" size={16} /></button>
        </form>
        )}
      </div>
    </div>
  )
}
