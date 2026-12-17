// What a calling system needs to know about the hazard count API (Counting/HazardApi.cs, HazardHooks.cs): the samples,
// JSON Schemas and calls of the Hazard API setup page, and the same as one Markdown document. Keep in step with the
// middleware. No secrets here: the system's team puts in its own.
const json = (x) => JSON.stringify(x, null, 2)
const DRAFT = 'https://json-schema.org/draft/2020-12/schema'
const STATES = ['Draft', 'Counting', 'WaitingForRecounts', 'ToReview', 'Accepted', 'JournalWaiting', 'JournalCreated', 'Posted', 'Cancelled']
const str = (description, more = {}) => ({ type: 'string', description, ...more })

export const requestSample = json({
  company: 'BSP', store: 'S0104', reference: 'HZ-1001', description: 'Leak in aisle 4', due: '2026-12-20T08:00:00Z', location: '',
  items: [{ itemId: '8000027' }, { itemId: '8000031', inventBatchId: 'LOT-7' }],
  bins: [{ binId: 'A4-1', location: 'SHOP', description: 'Aisle 4, left' }],
})
export const requestSchema = json({
  $schema: DRAFT, title: 'Hazard count request', type: 'object', required: ['company', 'store', 'reference'],
  properties: {
    company: str('D365FO legal entity. It must be set up in Inventory hub.', { minLength: 1 }),
    store: str('Warehouse (store) ID in D365FO. It must be an Inventory hub store of the company.', { minLength: 1 }),
    reference: str("The calling system's own number for this request. The same reference again answers the count already made.", { minLength: 1, maxLength: 60 }),
    description: str('What the count is for. Left out: "Hazard " and the reference.'),
    due: str('When it must be done, ISO 8601. Without an offset it is read as UTC. A date that cannot be read is left out.', { format: 'date-time' }),
    location: str('Only this location of the store. Left out: the whole store.'),
    items: {
      type: 'array', description: 'The items to count. Left out: anything in the bins.',
      items: {
        type: 'object', required: ['itemId'],
        properties: {
          itemId: str('Item number in D365FO.', { minLength: 1 }), configId: str('Configuration. Left out: any.'), inventSizeId: str('Size. Left out: any.'),
          inventColorId: str('Colour. Left out: any.'), inventStyleId: str('Style. Left out: any.'), inventBatchId: str('Batch. Left out: any.'),
        },
      },
    },
    bins: {
      type: 'array', description: 'Where to count. Left out: the supervisor adds the bins in the portal before releasing the count.',
      items: {
        type: 'object', required: ['binId'],
        properties: { binId: str('Letters, digits, dot, dash and underscore.', { minLength: 1, maxLength: 20 }), location: str('Location of the bin.'), description: str('What or where the bin is.') },
      },
    },
  },
})

const error = { type: 'object', required: ['success', 'errorCode', 'message'], properties: { success: { const: false }, errorCode: str('See the error codes.'), message: str('What was wrong, in words.') } }
const result = (evt) => {
  const bad = evt === 'count.failed'
  return {
    event: evt, requestId: 'HZQ-20261217-0A1B2C3D4E', state: bad ? 'Failed' : 'Created', company: 'BSP', store: 'S0104', reference: 'HZ-1001',
    countId: bad ? '' : 'S0104-C-0012', errorCode: bad ? 'UNKNOWN_STORE' : '', message: bad ? 'S0104 is not an Inventory hub store of BSP.' : '', binsAdded: bad ? 0 : 12, binsNotAdded: [],
    received: '2026-12-17T08:15:02.1234567+00:00', done: '2026-12-17T08:16:00.5432100+00:00',
  }
}
const resultSchema = {
  type: 'object',
  properties: {
    event: { enum: ['count.queued', 'count.created', 'count.failed'] }, requestId: str('The queued request.'), state: { enum: ['Queued', 'Created', 'Failed'] },
    company: { type: 'string' }, store: { type: 'string' }, reference: { type: 'string' }, countId: str('Blank until the count is made.'),
    errorCode: str('Blank unless it failed.'), message: { type: 'string' },
    binsAdded: { type: 'integer' }, binsNotAdded: { type: 'array', items: { type: 'string' }, description: 'Bins left out and why: the first 100, then how many more.' },
    received: { type: 'string', format: 'date-time' }, done: { type: ['string', 'null'], format: 'date-time' },
  },
}

/** Every answer: [key, label, when, sample]. */
export const responses = [
  ['made', '201 Created', 'The count is made, in Draft. The supervisor adds bins if needed and releases it in the portal. binsNotAdded lists every bin left out, and why (row 1 is the first).', json({ success: true, created: true, countId: 'S0104-C-0012', state: 'Draft', binsAdded: 1, binsNotAdded: ['row 2: "BAD BIN!" is not a valid bin (letters, digits, - _ . up to 20)'] })],
  ['again', '200 Already made', 'The same company and reference again: the count already made, with its state now. No second count.', json({ success: true, created: false, countId: 'S0104-C-0012', state: 'Counting' })],
  ['queued', '202 Queued', 'The system has a webhook, or the request is big. The count is made within about a minute. Ask statusUrl, or wait for the webhook.',
    json({ success: true, queued: true, requestId: 'HZQ-20261217-0A1B2C3D4E', state: 'Queued', statusUrl: '/api/counts/hazard/requests/HZQ-20261217-0A1B2C3D4E' })],
  ['error', '4xx, 503 Refused', 'No count was made.', json({ success: false, errorCode: 'INVALID_REQUEST', message: 'company, store and reference (up to 60 characters) are required.' })],
]
// Bins left out: in the 201 answer only, not when the count was already made.
const BINS = { binsAdded: { type: 'integer', description: '201 only: bins in the count.' }, binsNotAdded: { type: 'array', items: { type: 'string' }, description: '201 only: every bin left out and why. Empty when all were added.' } }
export const responseSchema = json({
  $schema: DRAFT, title: 'Answer to a hazard count request',
  oneOf: [
    { title: '201 made, 200 already made', type: 'object', required: ['success', 'created', 'countId', 'state'],
      properties: { success: { const: true }, created: { type: 'boolean', description: 'false: the count was already made for this reference.' }, countId: { type: 'string' }, state: { enum: STATES }, ...BINS } },
    { title: '202 queued', type: 'object', required: ['success', 'queued', 'requestId', 'state', 'statusUrl'],
      properties: { success: { const: true }, queued: { const: true }, requestId: { type: 'string' }, state: { const: 'Queued' }, statusUrl: str('Path on the same host.') } },
    { title: '4xx, 503 refused', ...error },
  ],
})
export const statusSample = json({
  success: true, countId: 'S0104-C-0012', store: 'S0104', state: 'JournalCreated', released: true, bins: 12, binsDone: 12,
  journalId: 'BSP-JN-000123', journalIds: ['BSP-JN-000123'], posted: null, cancelled: false,
})
export const statusSchema = json({
  $schema: DRAFT, title: 'State of a hazard count', type: 'object',
  properties: {
    success: { const: true }, countId: { type: 'string' }, store: { type: 'string' }, state: { enum: STATES }, released: { type: 'boolean', description: 'Sent to the handhelds.' },
    bins: { type: 'integer' }, binsDone: { type: 'integer', description: 'Bins counted, empty or accepted.' }, journalId: str('Counting journal in D365FO, once made.'),
    journalIds: { type: 'array', items: { type: 'string' }, description: 'A big count can have several journals.' },
    posted: { type: ['string', 'null'], format: 'date-time', description: 'When the journal was posted.' }, cancelled: { type: 'boolean' },
  },
})
export const queuedSample = json(result('count.created'))
export const webhookSamples = [['count.created', json(result('count.created'))], ['count.failed', json(result('count.failed'))]]
export const resultSchemaText = json({ $schema: DRAFT, title: 'Result of a queued request', ...resultSchema })

/** [HTTP status, errorCode, what it means, what to do]. */
export const errors = [
  ['400', 'INVALID_REQUEST', 'The body is not JSON, a required field is missing, or an item has no itemId.', 'Correct the request. The message says what is wrong.'],
  ['400', 'UNKNOWN_COMPANY', 'The company is not set up in Inventory hub.', 'Check the company.'],
  ['400', 'UNKNOWN_STORE', 'The store is not an Inventory hub store of the company. A new store is known within about an hour.', 'Check the store.'],
  ['401', 'NOT_ALLOWED', 'The token is missing, expired, for another audience or tenant, or from an app that is not allowed.', 'Get a new token. If it goes on, check the client ID and the scope.'],
  ['404', 'NO_COUNT', 'No hazard count with this reference in the company.', 'Check the reference and ?company=.'],
  ['404', 'NO_REQUEST', 'No queued request with this ID from this system.', 'Use the requestId from the 202 answer.'],
  ['404', 'NOT_FOUND', 'The address is not one of these calls.', 'Check the address.'],
  ['503', 'NOT_CONFIGURED', 'The hazard API is not set up in this middleware.', 'Ask the Inventory hub administrator.'],
  ['500', '—', 'The middleware could not do it now.', 'Send the same request again, with the same reference.'],
]

export function addresses(setup, origin) {
  const base = `${origin}/api/counts/hazard`
  return {
    create: base, status: `${base}/{reference}?company={company}`, queued: `${base}/requests/{requestId}`,
    token: `https://login.microsoftonline.com/${setup.tenantId || '{tenant ID}'}/oauth2/v2.0/token`,
    scope: `${setup.audience || '{audience}'}/.default`,
  }
}

/** The calls, ready to paste: {curl, powershell} of [title, text]. */
export function calls(setup, origin) {
  const a = addresses(setup, origin)
  const body = JSON.stringify({ company: 'BSP', store: 'S0104', reference: 'HZ-1001', items: [{ itemId: '8000027' }] })
  return {
    curl: [
      ['1. Get a token', `curl -X POST "${a.token}" \\\n  -d "grant_type=client_credentials" \\\n  -d "client_id=YOUR_CLIENT_ID" \\\n  --data-urlencode "client_secret=YOUR_CLIENT_SECRET" \\\n  --data-urlencode "scope=${a.scope}"`],
      ['2. Ask for a count', `curl -X POST "${a.create}" \\\n  -H "Authorization: Bearer ACCESS_TOKEN" \\\n  -H "Content-Type: application/json" \\\n  -d '${body}'`],
      ['3. Ask for its state', `curl "${a.create}/HZ-1001?company=BSP" \\\n  -H "Authorization: Bearer ACCESS_TOKEN"`],
      ['After a 202: ask for the queued request', `curl "${a.create}/requests/REQUEST_ID" \\\n  -H "Authorization: Bearer ACCESS_TOKEN"`],
    ],
    powershell: [
      ['1. Get a token', `$token = (Invoke-RestMethod -Method Post -Uri "${a.token}" -Body @{\n  grant_type    = "client_credentials"\n  client_id     = "YOUR_CLIENT_ID"\n  client_secret = "YOUR_CLIENT_SECRET"\n  scope         = "${a.scope}"\n}).access_token`],
      ['2. Ask for a count', `Invoke-RestMethod -Method Post -Uri "${a.create}" -Headers @{ Authorization = "Bearer $token" } -ContentType "application/json" -Body '${body}'`],
      ['3. Ask for its state', `Invoke-RestMethod -Uri "${a.create}/HZ-1001?company=BSP" -Headers @{ Authorization = "Bearer $token" }`],
      ['After a 202: ask for the queued request', `Invoke-RestMethod -Uri "${a.create}/requests/REQUEST_ID" -Headers @{ Authorization = "Bearer $token" }`],
    ],
  }
}

export const headers = [
  ['X-InventoryHub-Event', 'count.created, count.failed, or ping for a test call'],
  ['X-InventoryHub-Delivery', 'The request ID. The same on every try, so a repeat can be recognised'],
  ['X-InventoryHub-Timestamp', 'Unix seconds'],
  ['X-InventoryHub-Signature', 'sha256= and the hex HMAC-SHA256 of "{timestamp}.{body}" with the signing secret'],
]
export const RETRIES = 'Answer 2xx within 20 seconds. Anything else is tried again after 1, 5 and 15 minutes, 1 and 6 hours.'

/** The whole guide as Markdown, to send to the calling system's team. */
export function guide(setup, origin) {
  const a = addresses(setup, origin)
  const block = (lang, text) => `\`\`\`${lang}\n${text}\n\`\`\``
  return [
    '# Hazard count API', 'Asks Inventory hub for a hazard count of a store. The count is made as a draft. The supervisor releases it in the portal.',
    '## Addresses', `| What | Value |\n|---|---|\n| Ask for a count | \`POST ${a.create}\` |\n| State of a count | \`GET ${a.status}\` |\n| State of a queued request | \`GET ${a.queued}\` |\n| Token | \`POST ${a.token}\` |\n| Scope | \`${a.scope}\` |`,
    'Sign in with your own Entra app (client credentials). Its client ID must be allowed in the middleware first. URL-encode special characters of a reference in an address. A reference with a slash (/) can be used to ask for a count, but not for its state.',
    '## Calls', ...calls(setup, origin).curl.map(([t, c]) => `### ${t}\n\n${block('bash', c)}`),
    '## Request', block('json', requestSample), '### Request schema', block('json', requestSchema),
    '## Response', ...responses.map(([, l, w, s]) => `### ${l}\n\n${w}\n\n${block('json', s)}`), '### Response schema', block('json', responseSchema),
    '## State of a count', block('json', statusSample), '### State schema', block('json', statusSchema),
    '## State of a queued request', `A request is queued when it has more than ${setup.largeRequest.toLocaleString('en-US')} bins and items, or the system has a webhook.`, block('json', queuedSample), '### Queued request schema', block('json', resultSchemaText),
    '## Errors', `| HTTP | errorCode | Meaning | What to do |\n|---|---|---|---|\n${errors.map((e) => `| ${e.join(' | ')} |`).join('\n')}`,
    '## Webhook', `Optional. The result of each queued request is sent by POST to your https address. ${RETRIES}`,
    `| Header | Value |\n|---|---|\n${headers.map((h) => `| ${h.join(' | ')} |`).join('\n')}`, ...webhookSamples.map(([e, s]) => `### ${e}\n\n${block('json', s)}`),
  ].join('\n\n') + '\n'
}
