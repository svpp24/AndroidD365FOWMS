import { useState } from 'react'
import { api } from '../api.js'
import { Icon, Logo } from '../components.jsx'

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
    <div className="signin">
      <div className="intro"><div className="brandrow"><Logo />Inventory hub</div><h2>Control center</h2><p>Counts, devices and people for your stores.</p></div>
      <form className="box" onSubmit={submit}>
      <h1>Sign in</h1><p className="note">Use your Inventory hub user ID and PIN.</p>
      <label>User ID<input value={id} onChange={(e) => setId(e.target.value)} autoComplete="username" autoCapitalize="characters" autoFocus /></label>
      <label>PIN<input type="password" value={pin} onChange={(e) => setPin(e.target.value)} autoComplete="current-password" inputMode="numeric" /></label>
      {err && <div className="err">{err}</div>}
      <button className="btn o wide" disabled={busy}>{busy ? 'Signing in…' : 'Sign in'}<Icon name="chev" size={16} /></button>
      <p className="note">One sign-in covers every legal entity where your user ID has Portal access.</p>
    </form></div>
  )
}
