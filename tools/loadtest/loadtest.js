// Portal load test (19 Dec 2026): 200 people using the dev portal at once, as the portal's refresh timers call it.
// Sessions come from release/loadtest/sessions.json (python setup.py sessions); test users LT01-LT20, store LOADTEST only.
// Run: k6 run tools/loadtest/loadtest.js   (PEAK_MIN=30 VUS=200 by default; SMOKE=1 for a 1-minute, 5-user check)
import http from 'k6/http'
import { sleep } from 'k6'
import { Counter } from 'k6/metrics'

const HOST = __ENV.HUB_HOST || 'https://func-hsmobileops-token-dev-uaen-cyd4h2hxewhac6a9.uaenorth-01.azurewebsites.net'
const API = `${HOST}/api/portal-api`
const CO = 'BSP', STORE = 'LOADTEST'
const SESSIONS = JSON.parse(open('../../release/loadtest/sessions.json'))
const SMOKE = !!__ENV.SMOKE
const VUS = Number(__ENV.VUS || 200), PEAK = Number(__ENV.PEAK_MIN || 30)
const NAMES = ['counts', 'badges', 'count', 'count-log', 'review-items', 'overview', 'overview-12w', 'company-log', 'counters', 'saved-counts', 'suggestions', 'export']

const status429 = new Counter('status_429'), status503 = new Counter('status_503'), status5xx = new Counter('status_5xx'), status401 = new Counter('status_401'), status4xx = new Counter('status_4xx_other')

export const options = {
  scenarios: {
    portal: SMOKE
      ? { executor: 'constant-vus', vus: 5, duration: '1m' }
      : { executor: 'ramping-vus', startVUs: 0, stages: [{ duration: '5m', target: VUS }, { duration: `${PEAK}m`, target: VUS }, { duration: '1m', target: 0 }], gracefulRampDown: '30s' },
  },
  noCookiesReset: true, // a tab keeps its session cookie (renewed by every answer) from tick to tick
  summaryTrendStats: ['min', 'med', 'p(95)', 'p(99)', 'max', 'count'],
  // One threshold per endpoint, so the summary breaks the times down by endpoint; failing on errors over 5%.
  thresholds: Object.fromEntries([...NAMES.map((n) => [`http_req_duration{name:${n}}`, ['p(99)<60000']]), ['http_req_failed', ['rate<0.05']]]),
  insecureSkipTLSVerify: false,
}

export function setup() {
  const jar = http.cookieJar()
  jar.set(HOST, 'hsmo_portal', SESSIONS[0].cookie, { path: '/api/' })
  const r = http.get(`${API}/counts?company=${CO}&store=${STORE}`, { headers: { 'X-Portal-Idle': '0', Accept: 'application/json' } })
  const body = r.json()
  const rows = Array.isArray(body) ? body : (body.payload || body.counts || [])
  const ids = rows.filter((c) => (c.store || '').toUpperCase() === STORE).map((c) => c.countId)
  if (!ids.length) throw new Error(`no LOADTEST counts (status ${r.status})`)
  return { ids }
}

function get(path, name) {
  const r = http.get(`${API}${path}${path.includes('?') ? '&' : '?'}company=${CO}`, { headers: { 'X-Portal-Idle': '0', Accept: 'application/json' }, tags: { name }, timeout: '60s' })
  if (r.status === 429) status429.add(1, { name })
  else if (r.status === 503) status503.add(1, { name })
  else if (r.status >= 500) status5xx.add(1, { name })
  else if (r.status === 401) status401.add(1, { name })
  else if (r.status >= 400) status4xx.add(1, { name })
  return r
}

// Each virtual user is one open portal tab: a 20-second tick runs what the page's timers would call in that time.
export default function (data) {
  const me = SESSIONS[(__VU - 1) % SESSIONS.length]
  if (__ITER === 0) {
    http.cookieJar().set(HOST, 'hsmo_portal', me.cookie, { path: '/api/' })
    sleep(Math.random() * 20) // tabs open at different moments
  }
  const started = Date.now()
  const onCount = __VU % 2 === 0 // half on a count or its review, half on Overview, Counts and the other pages
  const id = data.ids[__VU % data.ids.length]
  get(`/counts?store=${STORE}`, 'counts') // every page, every 20 s
  if (__ITER % 6 === 0) get('/badges', 'badges') // every 2 min
  if (onCount) {
    get(`/counts/${id}`, 'count') // a count page or Review: the count every 20 s
    if (__VU % 4 === 0) get(`/counts/${id}/log`, 'count-log') // a count page also reads its log
    else if (__ITER % 15 === 0) get(`/counts/${id}/review-items?page=1`, 'review-items') // Review: items when opened / changed
  } else if (__ITER % 3 === 0) {
    // Other pages every 60 s.
    const page = __VU % 8
    if (page < 3) get(`/overview?store=${STORE}&weeks=4`, 'overview')
    else if (page < 5) get(`/log?store=${STORE}`, 'company-log')
    else if (page === 5) get(`/counters?store=${STORE}`, 'counters')
    else if (page === 6) get('/saved-counts', 'saved-counts')
    else get('/suggestions', 'suggestions')
  }
  // Now and then a heavy call: 12 weeks of the Overview, or a review's export of every item.
  const roll = Math.random()
  if (roll < 0.004) get(`/overview?store=${STORE}&weeks=12`, 'overview-12w')
  else if (roll < 0.008) get(`/counts/${id}/review-items?all=1`, 'export')
  const left = 20 - (Date.now() - started) / 1000
  if (left > 0) sleep(left)
}

export function handleSummary(d) {
  return { '../../release/loadtest/summary.json': JSON.stringify(d, null, 1), stdout: textSummary(d) }
}

function textSummary(d) {
  const m = d.metrics, line = [], ms = (v) => (v === undefined ? '-' : `${Math.round(v)} ms`)
  line.push(`requests ${m.http_reqs?.values.count} (${(m.http_reqs?.values.rate || 0).toFixed(1)}/s), failed ${((m.http_req_failed?.values.rate || 0) * 100).toFixed(2)}%`)
  line.push(`429 ${m.status_429?.values.count || 0} · 503 ${m.status_503?.values.count || 0} · other 5xx ${m.status_5xx?.values.count || 0} · 401 ${m.status_401?.values.count || 0} · other 4xx ${m.status_4xx_other?.values.count || 0}`)
  line.push('endpoint            count     p50      p95      p99      max')
  for (const n of NAMES) {
    const t = m[`http_req_duration{name:${n}}`]?.values
    if (!t || !t.count) continue
    line.push(`${n.padEnd(18)} ${String(t.count).padStart(6)} ${ms(t.med).padStart(8)} ${ms(t['p(95)']).padStart(8)} ${ms(t['p(99)']).padStart(8)} ${ms(t.max).padStart(8)}`)
  }
  return line.join('\n') + '\n'
}
