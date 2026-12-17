// The middleware through a Power Platform connector: the one place that knows the connector. NOT TRIED YET: it needs the
// connector, a connection and `pa app add data-source` (see README.md, "Connecting it"). A code app may not call the
// middleware itself (its security policy blocks every direct request), and it never calls D365FO.
//
// Wanted from the connector: one pass-through operation, so that every /api/portal-api/... call goes through it and a new
// call needs no change here or in the connector.
//   in:  { method, path, query, body }   body and query are JSON text ('' when none); a bins file goes as { csv } in body
//   out: { status, body }                body is the middleware's answer as JSON text, also when it refuses (the operation itself
//                                        answers 200), so its errorCode and message reach the page
import { getClient } from '@microsoft/power-apps/data'

// Both names come from the generated files (src/generated, .power/schemas) once the connector is added.
const DATA_SOURCE = import.meta.env.VITE_CONNECTOR || 'inventoryhub'
const OPERATION = import.meta.env.VITE_CONNECTOR_OPERATION || 'PortalCall'

const text = (type, name) => ({ name, in: 'body', required: false, type })
const dataSourcesInfo = {
  [DATA_SOURCE]: {
    tableId: '', version: '', primaryKey: '', dataSourceType: 'Connector',
    apis: { [OPERATION]: { path: '/{connectionId}/portal/call', method: 'POST', parameters: [{ name: 'connectionId', in: 'path', required: true, type: 'string' }, text('object', 'request')], responseInfo: { 200: { type: 'object' } } } },
  },
}
let client = null

/** The backend for api.js: {method, path, query, body, csv} -> {status, body}. Throws when nothing answered. */
export async function call({ method, path, query, body, csv }) {
  client ||= getClient(dataSourcesInfo)
  const request = { method, path, query: JSON.stringify(query || {}), body: csv !== undefined ? JSON.stringify({ csv }) : body === undefined ? '' : JSON.stringify(body) }
  const res = await client.executeAsync({ connectorOperation: { tableName: DATA_SOURCE, operationName: OPERATION, parameters: { request } } })
  if (!res.success) throw new Error(res.error?.message || 'The connector did not answer.')
  const { status, body: answer } = res.data
  return { status, body: typeof answer === 'string' ? (answer ? JSON.parse(answer) : null) : answer }
}
