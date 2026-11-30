# Count control portal

React + Vite front end for the Inventory hub middleware. It calls the API described in
`../docs/portal-api.md` (`/api/portal-api`, same origin, cookie session).

## Dev

```
npm install
npm run dev
```

Opens on http://localhost:5174/api/portal/. Calls to `/api/portal-api` are proxied to the
Function App on http://localhost:7071 (`func start`). Point it elsewhere with the `PORTAL_API`
environment variable, for example `PORTAL_API=https://<app>.azurewebsites.net npm run dev`.

The session cookie is `Secure`, so against a plain-http local Function App the browser may not
keep it; use an https target, or run the Function App with https.

## Build

```
npm run build
```

Writes the site into `../azure-token-function/TokenFunction/wwwroot/portal` (the folder is emptied
first). The Function App serves it at `/api/portal/`. Deploy the Function App to publish it.

## Layout

- `src/api.js`: every API call; errors carry the server's `message`.
- `src/labels.js`: state names, dates, bin parsing (CSV / Excel through SheetJS).
- `src/hooks.js`: loading with auto-refresh while the page is visible.
- `src/components.jsx`: shared pieces (top bar, tables, chips).
- `src/pages/*.jsx`: one file per screen.
