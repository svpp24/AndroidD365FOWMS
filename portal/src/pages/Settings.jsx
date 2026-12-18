import { useMemo } from 'react'
import { api } from '../api.js'
import { PageHead } from '../components.jsx'
import { prefetch } from '../hooks.js'
import { CleanupPage, CountingSettings, PageSize } from './Admin.jsx'
import { HandheldDataCard, MiddlewareScheduleCard, readCopies, readHandheldData, readItemSync } from './Operations.jsx'
import { WebhooksPage } from './Webhooks.jsx'

/**
 * Settings (user, 4 Dec 2026: "a settings section in the portal ... all common and global settings"):
 * every setting the portal holds, in one place, a tab each. Each tab saves on its own, as before.
 */
const TABS = [
  ['general', 'General'],
  ['counting', 'Counting'],
  ['middleware', 'Middleware sync'],
  ['handheld', 'Handheld data'],
  ['cleanup', 'Clean-up'],
  ['webhooks', 'Webhooks'],
]

/** The pages that were in the menu before Settings: their old links open the tab. */
export const LEGACY_SETTINGS = { setup: 'counting', cleanup: 'cleanup', webhooks: 'webhooks' }

/**
 * Every tab's reads, keyed as its cards key them (user, 6 Dec 2026: "make settings page faster"): started together when
 * Settings opens, so the next tab is already there; a tab seen before shows its last answer at once and reads again.
 */
const READS = (co) => [
  [`countset|${co}`, () => api.countSettings(co)],
  [`setup|${co}`, () => api.setup(co, false)],
  [`itemsync|${co}`, () => readItemSync(co)],
  [`copies|${co}`, () => readCopies(co)],
  [`hhdata|${co}`, () => readHandheldData(co)],
  [`cleanup|${co}`, () => api.cleanup(co)],
  [`webhooks|${co}`, () => api.webhooks(co)],
]

export function SettingsPage(ctx) {
  const { company, route, go } = ctx
  useMemo(() => READS(company).forEach(([k, read]) => prefetch(k, read)), [company])
  const tab = TABS.some(([k]) => k === route.tab) ? route.tab : 'general'
  return (<>
    <PageHead caption={`${company} · admin`} title="Settings" />
    <div className="tabs" role="tablist" aria-label="Settings">
      {TABS.map(([k, label]) => (
        <button key={k} role="tab" aria-selected={k === tab} className={k === tab ? 'on' : ''} onClick={() => go('settings', { tab: k })}>{label}</button>
      ))}
    </div>
    <div role="tabpanel" key={tab}>
      {tab === 'general' && <PageSize {...ctx} />}
      {tab === 'counting' && <CountingSettings {...ctx} />}
      {tab === 'middleware' && <MiddlewareScheduleCard {...ctx} />}
      {tab === 'handheld' && <HandheldDataCard {...ctx} emptyText="The middleware has no handheld data settings for this company yet." />}
      {tab === 'cleanup' && <CleanupPage {...ctx} embedded />}
      {tab === 'webhooks' && <WebhooksPage {...ctx} embedded />}
    </div>
  </>)
}
