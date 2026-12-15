// Human words for the server's states, dates, and turning typed / uploaded bins into rows.

// CountSummary.state -> [label, colour]
export const COUNT_STATE = {
  Draft: ['Draft', 'grey'],
  Counting: ['Counting', 'teal'],
  WaitingForRecounts: ['Waiting for recounts', 'violet'],
  ToReview: ['To review', 'amber'],
  Accepted: ['Accepted', 'green'],
  JournalWaiting: ['Journal waiting to write', 'amber'],
  JournalCreated: ['Journal created', 'green'],
  Posted: ['Posted', 'green'],
  Cancelled: ['Cancelled', 'grey'],
}

// Bin.state -> [label, bin tile class] on the count page
export const BIN_STATE = {
  NotStarted: ['Not started', ''],
  Counting: ['Counting', 'counting'],
  Counted: ['Counted', 'counted'],
  Empty: ['Empty', 'empty'],
  RecountRequested: ['Recount out', 'recount'],
  Accepted: ['Accepted', 'accepted'],
  Deleted: ['Deleted', 'deleted'],
}

// Bin.state -> [label, pill colour] on the review page
export const REVIEW_BIN_STATE = {
  NotStarted: ['Not started', 'grey'],
  Counting: ['Counting', 'teal'],
  Counted: ['To review', 'amber'],
  Empty: ['Empty: to review', 'grey'],
  RecountRequested: ['Recount out', 'violet'],
  Accepted: ['Accepted', 'green'],
  Deleted: ['Deleted', 'grey'],
}

export const COUNT_TYPE = { Blind: 'Blind', Hazard: 'Hazard', WallToWall: 'Wall to wall', Cycle: 'Cycle count' }
// New counts: Blind is gone (user, 1 Dec 2026) - Hazard is the same count. Old blind counts still show as Blind.
export const NEW_COUNT_TYPE = { Hazard: 'Hazard', WallToWall: 'Wall to wall', Cycle: 'Cycle count' }
export const typeLabel = (t) => COUNT_TYPE[t] || t

export const REVIEWABLE = ['ToReview', 'WaitingForRecounts', 'Accepted']
export const HAS_JOURNAL = ['JournalWaiting', 'JournalCreated', 'Posted']
export const CLOSED = ['Posted', 'Cancelled']

/** What a count is split into: its bins or, made without bins (user, 15 Dec 2026), its locations. */
export const unitWords = (c) => (c?.noBins ? { one: 'location', many: 'locations', One: 'Location', Many: 'Locations' } : { one: 'bin', many: 'bins', One: 'Bin', Many: 'Bins' })
/** What to call one of them: the bin ID, or the location (the store when it has none). */
export const unitName = (c, b) => (c?.noBins ? b.location || c.store : b.binId)

/** Bins in play (total; deleted bins are counted separately) and how many of them are done. */
export function binProgress(c) {
  const b = c.binCounts || {}
  const live = b.total || 0
  const done = Math.max(0, live - (b.notStarted || 0) - (b.counting || 0))
  return { live, done, deleted: b.deleted || 0 }
}

// ---------- dates ----------
const pad = (n) => String(n).padStart(2, '0')
export function when(iso) {
  if (!iso) return ''
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return String(iso)
  const t = `${pad(d.getHours())}:${pad(d.getMinutes())}`
  const today = new Date()
  if (d.toDateString() === today.toDateString()) return `Today ${t}`
  const y = d.getFullYear() === today.getFullYear() ? '' : `/${d.getFullYear()}`
  return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}${y} ${t}`
}
export function ago(iso) {
  if (!iso) return 'never'
  const s = (Date.now() - new Date(iso).getTime()) / 1000
  if (Number.isNaN(s)) return String(iso)
  if (s < 90) return 'just now'
  if (s < 5400) return `${Math.round(s / 60)} min ago`
  if (s < 129600) return `${Math.round(s / 3600)} hours ago`
  return when(iso)
}
/** datetime-local value -> ISO, or null when empty. */
export const dueToIso = (v) => (v ? new Date(v).toISOString() : null)

// ---------- bins ----------
export const BIN_RE = /^[A-Z0-9._-]{1,20}$/
export const binId = (prefix, i, digits) => prefix + String(i).padStart(digits, '0')

/** Parse CSV text (quotes allowed) into rows of cells. */
export function parseCsv(text) {
  const rows = []
  let row = [], cell = '', q = false
  const s = String(text).replace(/^﻿/, '')
  for (let i = 0; i < s.length; i++) {
    const ch = s[i]
    if (q) {
      if (ch === '"' && s[i + 1] === '"') { cell += '"'; i++ }
      else if (ch === '"') q = false
      else cell += ch
    } else if (ch === '"') q = true
    else if (ch === ',' || ch === ';' || ch === '\t') { row.push(cell); cell = '' }
    else if (ch === '\n' || ch === '\r') {
      if (ch === '\r' && s[i + 1] === '\n') i++
      row.push(cell); rows.push(row); row = []; cell = ''
    } else cell += ch
  }
  if (cell !== '' || row.length) { row.push(cell); rows.push(row) }
  return rows.filter((r) => r.some((c) => c.trim() !== ''))
}

/** Rows (the first is the header) saved as an Excel file - numbers stay numbers. */
export async function downloadXlsx(fileName, sheetName, rows) {
  const XLSX = await import('xlsx')
  const ws = XLSX.utils.aoa_to_sheet(rows)
  ws['!cols'] = rows[0].map((_, i) => ({ wch: Math.min(40, Math.max(8, ...rows.map((r) => String(r[i] ?? '').length + 2))) }))
  const wb = XLSX.utils.book_new()
  XLSX.utils.book_append_sheet(wb, ws, sheetName.slice(0, 31))
  XLSX.writeFile(wb, fileName.replace(/[\\/:*?"<>|]/g, '-') + '.xlsx')
}

/** Sorts rows by a getter: numbers as numbers, text naturally (F2 before F10), blanks always last. */
export function sortRows(rows, get, dir) {
  return rows.slice().sort((a, b) => {
    const x = get(a); const y = get(b)
    const nx = x === null || x === undefined || x === ''; const ny = y === null || y === undefined || y === ''
    if (nx || ny) return nx === ny ? 0 : nx ? 1 : -1
    return (typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true })) * dir
  })
}

/** An uploaded .csv or .xlsx file -> CSV text with the template header (Bin,Location,Description). */
export async function fileToCsv(file) {
  if (/\.xlsx$/i.test(file.name)) {
    const XLSX = await import('xlsx')
    const wb = XLSX.read(await file.arrayBuffer(), { type: 'array' })
    const sheet = wb.Sheets[wb.SheetNames[0]]
    if (!sheet) return ''
    return XLSX.utils.sheet_to_csv(sheet, { blankrows: false })
  }
  return await file.text()
}

/** CSV text in the template layout -> {rows: [{binId, location, description}], headerOk}. */
export function csvToBins(csv) {
  const rows = parseCsv(csv)
  const head = (rows.shift() || []).map((c) => c.trim().toLowerCase())
  const headerOk = head[0] === 'bin'
  const col = (name, dflt) => { const i = head.indexOf(name); return i >= 0 ? i : dflt }
  const ib = col('bin', 0), il = col('location', 1), id = col('description', 2)
  return {
    headerOk,
    rows: rows.map((r) => ({ binId: (r[ib] || '').trim(), location: (r[il] || '').trim(), description: (r[id] || '').trim() })),
  }
}

// ---------- admin areas (middleware v2) ----------
// HSMobileOpsModule symbol -> label (the enum's labels in D365FO). Unknown modules show their symbol.
// What the handheld calls each module: the Home row, then the entry inside it (user, 1 Dec 2026).
export const MODULES = {
  ON_HAND: 'On-hand (Home card)', PO_RECEIVING: 'Receive › Purchase orders', TRANSFER_RECEIVE: 'Receive › Transfers', TRANSFER_SHIP: 'Ship › Transfers',
  INVENTORY_COUNT: 'Count', PO_CREATE: 'Create › Purchase order', PO_CONFIRM: 'Create › Purchase order: confirm',
  TO_CREATE: 'Create › Transfer order', PURCHASE_RETURN: 'Create › Return to vendor', LOCATION_INQUIRY: 'Enquiry › Location enquiry',
  PO_OF_TODAY: 'Enquiry › Purchase orders', TRANSFER_ORDERS: 'Enquiry › Transfer orders', PRICE_CHECK: 'Enquiry › Price check',
  ITEMS_BY_CATEGORY: 'Enquiry › Items by category',
  INVENTORY_ADJUSTMENT: 'Stock › Inventory adjustment', BOM_JOURNAL: 'Stock › Assemble (BOM)', BREAKDOWN: 'Stock › Breakdown',
}
export const moduleLabel = (m) => MODULES[m] || m || '—'

// HSMobileOpsFeedbackStatus -> [label, pill colour]
export const FEEDBACK_STATUS = { New: ['New', 'amber'], InProgress: ['In progress', 'teal'], Done: ['Done', 'green'], WontDo: ["Won't do", 'grey'] }
export const FEEDBACK_TYPE = { Problem: 'Problem', Idea: 'Idea', Question: 'Question' }

// Setup code state -> [label, pill colour]
export const CODE_STATE = { Open: ['Open', 'green'], UsedUp: ['Used up', 'grey'], Expired: ['Expired', 'grey'], Closed: ['Closed', 'grey'] }

/** Compares app versions like 1.5.30 and 1.6.2 numerically. */
export function compareVersions(a, b) {
  const pa = String(a || '').split(/[.-]/).map((x) => parseInt(x, 10) || 0)
  const pb = String(b || '').split(/[.-]/).map((x) => parseInt(x, 10) || 0)
  for (let i = 0; i < Math.max(pa.length, pb.length); i++) { const d = (pa[i] || 0) - (pb[i] || 0); if (d) return d < 0 ? -1 : 1 }
  return 0
}
/** Money and unit costs: 2 decimals (up to 4 for a unit cost below 1), thousands grouped; blank when not known. */
export function money(n, unit = false) {
  if (n === null || n === undefined || Number.isNaN(Number(n))) return ''
  const v = Number(n)
  return v.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: unit && Math.abs(v) < 1 ? 4 : 2 })
}

export function bytes(n) {
  if (n === undefined || n === null) return '—'
  if (n < 1024) return `${n} B`
  if (n < 1048576) return `${Math.round(n / 1024)} KB`
  return `${(n / 1048576).toFixed(n < 10485760 ? 1 : 0)} MB`
}
export function duration(sec) {
  if (sec === undefined || sec === null || sec <= 0) return ''
  if (sec < 90) return `${Math.round(sec)} s`
  if (sec < 5400) return `${Math.round(sec / 60)} min`
  if (sec < 129600) return `${Math.round(sec / 3600)} hours`
  return `${Math.round(sec / 86400)} days`
}
