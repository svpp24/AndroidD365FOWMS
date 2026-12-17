import { useState } from 'react'
import { testing } from './server.js'
import './TestStrip.css'

/** Only with made-up data: says so, changes who is signed in, counts as the handhelds would, and starts over. */
export default function TestStrip({ company, countId, onChange, say }) {
  const [user, setUser] = useState(testing.user())
  const signInAs = (id) => { testing.setUser(id); setUser(id); onChange() }
  const countBins = () => {
    const n = testing.countWaiting(company, countId)
    say(n ? `${n} waiting bin(s) counted, as the handhelds would.` : 'This count has no bins waiting to be counted.')
    onChange()
  }
  return (
    <section className="teststrip" aria-label="Test data">
      <span><b>Made-up data.</b> Nothing is sent: journals and posting are pretend.</span>
      <label>Signed in as
        <select value={user} onChange={(e) => signInAs(e.target.value)}>
          {testing.users.map((u) => <option key={u.userId} value={u.userId}>{u.userId || 'No portal user'}: {u.note}</option>)}
        </select>
      </label>
      {countId && <button className="btn" onClick={countBins}>Count the waiting bins of {countId}</button>}
      <button className="btn" onClick={() => { testing.reset(); setUser(testing.user()); say('Made-up data as at the start.'); onChange() }}>Start over</button>
    </section>
  )
}
