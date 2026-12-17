# Inventory hub portal as a Power Apps code app: the count pages

Runs in the browser on made-up data. Nothing is connected to Power Platform, the middleware or D365FO yet.

    npm install      (once)
    npm run dev      http://localhost:5186
    npm test         the made-up middleware's rules
    npm run build    dist/

## Pages

Overview, Counts, New count, Count, To review, Review, Bin versions, Items by location, Journal, Counters, Count log, with today's header and menu.

The yellow strip exists only with made-up data. It changes who is signed in (administrator, supervisor of two stores, of one store, a counter without the right, an unknown account), counts a count's waiting bins as the handhelds would, and starts over. Data is kept in the browser tab. TEST-C-0001 to 0010 are the handheld's test counts (`powerapps/dataverse/test_data.py`); 0011 to 0021 are drafts, reviews and journals.

## What is where

| Path | What |
|---|---|
| `src/App.jsx`, `src/route.js` | Header, menu, company and store choice; which page is open |
| `src/pages/` | The pages, copied from `portal/src/pages`; only imports and shared parts changed |
| `src/components/` | Shared parts (tables, dialogs, pager, search box, tabs, sortable headings, log, tags), split out of `portal/src/components.jsx` |
| `src/data/api.js` | Every call the pages make. The only file that knows there are two backends |
| `src/data/mock/` | Made-up middleware: `rules.js` (states, rights, messages), `views.js` (lists), `seed.js` (data), `server.js` (the calls), the yellow strip |
| `src/data/connector.js` | The middleware through a connector. **Not tried yet** |
| `src/styles.css`, `src/fonts`, `src/labels.js`, `src/hooks.js`, `public/` | Copied from `portal/`. `styles.css` is unchanged; additions are in `src/app.css` |

A change to a count page in `portal/` has to be made here too, until one of the two is dropped.

## What differs from today's portal

- No sign-in page, Sign out, Sign-in security or 30-minute warning: a code app uses the person's Microsoft sign-in. An account that is not a portal user gets a page that says so.
- Only the Counting menu. The other pages stay in today's portal.
- The bins template is made in the browser instead of downloaded from the middleware.
- The number on the red "To review" badge is white on a tablet (today it is grey on red), and the store choice fits a phone.

## Connecting it

1. An administrator turns on "Power Apps code apps" for the environment (Power Platform admin center > Manage > Environments > the environment > Settings > Product > Features).
2. The middleware accepts a Microsoft sign-in and finds the linked portal user (plan, section 2).
3. A custom connector with one operation that passes a call on: `{method, path, query, body}` in, `{status, body}` out, where `query` and `body` are JSON text. The operation answers 200 also when the middleware refuses; otherwise its message may not reach the page.
4. `npx @microsoft/power-apps-cli app init` (writes `power.config.json`), then `app add data-source` for the connector. Put the generated names in `src/data/connector.js`.
5. Build with `VITE_DATA=connector`. That build holds no made-up data.

Not known until tried: whether a code app may call our custom connector (the documentation does not say; Microsoft's command-line tool has code for it), file downloads and uploads inside the Power Apps player, and the address after `#` there (the app works without it). Users need Power Apps Premium or another plan that covers it.
