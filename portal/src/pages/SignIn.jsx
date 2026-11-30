import { useState } from 'react'
import { api } from '../api.js'
import { Icon } from '../components.jsx'
import photo from '../assets/signin-warehouse.jpg'

export default function SignIn({ onSignIn }) {
  const [id, setId] = useState('')
  const [pin, setPin] = useState('')
  const [err, setErr] = useState('')
  const [busy, setBusy] = useState(false)

  const submit = async (e) => {
    e.preventDefault()
    if (!id.trim() || !pin) return setErr('Enter your user ID and PIN.')
    setBusy(true); setErr('')
    try {
      const r = await api.signIn(id.trim(), pin)
      setPin('')
      onSignIn(r.user)
    } catch (ex) {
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
          <h1>Sign in</h1>
          <label>User ID<input value={id} onChange={(e) => setId(e.target.value)} autoComplete="username" autoCapitalize="characters" autoFocus /></label>
          <label>PIN<input type="password" value={pin} onChange={(e) => setPin(e.target.value)} autoComplete="current-password" inputMode="numeric" /></label>
          {err && <div className="err" role="alert">{err}</div>}
          <button className="btn o wide" disabled={busy}>{busy ? 'Signing in…' : 'Sign in'}<Icon name="chev" size={16} /></button>
        </form>
      </div>
    </div>
  )
}
