import { useState } from 'react'
import { api } from '../api.js'
import { Icon } from '../components.jsx'
import photo from '../assets/signin-warehouse.jpg'

export default function SignIn({ onSignIn }) {
  const [id, setId] = useState('')
  const [pin, setPin] = useState('')
  const [err, setErr] = useState('')
  const [busy, setBusy] = useState(false)
  // A forced PIN change (user, 1 Dec 2026): the middleware answers MUST_CHANGE_PIN, the form asks for a new PIN.
  const [mustChange, setMustChange] = useState(false)
  const [newPin, setNewPin] = useState('')
  const [newPin2, setNewPin2] = useState('')

  const submit = async (e) => {
    e.preventDefault()
    if (!id.trim() || !pin) return setErr(mustChange ? 'Enter your current PIN.' : 'Enter your user ID and PIN.')
    if (mustChange) {
      if (!newPin) return setErr('Enter a new PIN.')
      if (newPin !== newPin2) return setErr('The two new PINs are not the same.')
      if (newPin === pin) return setErr('The new PIN must be different from the current one.')
    }
    setBusy(true); setErr('')
    try {
      const r = await api.signIn(id.trim(), pin, mustChange ? newPin : undefined)
      setPin(''); setNewPin(''); setNewPin2('')
      onSignIn(r.user)
    } catch (ex) {
      if (ex.errorCode === 'MUST_CHANGE_PIN') setMustChange(true)
      setErr(ex.message)
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="si">
      <div className="si-photo" style={{ backgroundImage: `url(${photo})` }}>
        <div className="si-pad">
          <div className="si-logo"><b>IH</b>Inventory hub</div>
          <div className="si-claim"><h2>Control center</h2><span>Counts, devices and people for your stores.</span></div>
        </div>
      </div>
      <div className="si-form">
        <form onSubmit={submit}>
          <h1>{mustChange ? 'Change your PIN' : 'Sign in'}</h1>
          <label>User ID<input value={id} onChange={(e) => { setId(e.target.value); setMustChange(false) }} autoComplete="username" autoCapitalize="characters" autoFocus /></label>
          <label>{mustChange ? 'Current PIN' : 'PIN'}<input type="password" value={pin} onChange={(e) => setPin(e.target.value)} autoComplete="current-password" inputMode="numeric" /></label>
          {mustChange && <>
            <label>New PIN<input type="password" value={newPin} onChange={(e) => setNewPin(e.target.value)} autoComplete="new-password" inputMode="numeric" autoFocus /></label>
            <label>New PIN again<input type="password" value={newPin2} onChange={(e) => setNewPin2(e.target.value)} autoComplete="new-password" inputMode="numeric" /></label>
            <p className="note">Digits only, at least 3. It works on the handhelds too.</p>
          </>}
          {err && <div className={mustChange && err.startsWith('Your PIN must be changed') ? 'warn' : 'err'} role="alert">{err}</div>}
          <button className="btn o wide" disabled={busy}>{busy ? (mustChange ? 'Changing…' : 'Signing in…') : (mustChange ? 'Change PIN and sign in' : 'Sign in')}<Icon name="chev" size={16} /></button>
        </form>
      </div>
    </div>
  )
}
