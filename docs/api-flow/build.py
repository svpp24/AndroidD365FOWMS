"""Builds docs/api-flow/index.html: the API call flows between the handheld, the middleware and D365FO.

Edit FLOWS below and run:  python docs/api-flow/build.py
Source of truth is the code (Gateway.cs, Functions.cs, PortalApi.cs, app LiveApis/BinCounts); last checked 3 Dec 2026.
"""
import html
import pathlib

LANES = {
    "P": ("Portal (browser)", "#6929c4"),
    "A": ("Handheld app", "#ea6a12"),
    "M": ("Middleware (Azure Function)", "#00203e"),
    "S": ("Azure Storage", "#00a5a4"),
    "D": ("D365FO", "#0f62fe"),
    "F": ("Firebase FCM", "#8e6a00"),
    "X": ("Outside system", "#525252"),
    "E": ("Entra ID", "#393939"),
}

# Each flow: title, note, lanes used, steps. Step: (from, to, label, kind) - kind: "call", "reply", "self", "note".
FLOWS = [
    ("1. Device setup and session", "One-time setup from the QR code, then a 60-minute session token on every call.", "AMSDE", [
        ("A", "A", "Make P-256 key in Android Keystore", "self"),
        ("A", "M", "POST /api/register  (setup code + public key, signed)", "call"),
        ("M", "S", "HsmoSetupCodes: check code hash, uses, expiry · HsmoDevices: save key", "call"),
        ("M", "D", "MiddlewareSvc/licenceStatus  (cached 5 min)", "call"),
        ("M", "A", "registered", "reply"),
        ("A", "M", "POST /api/session  (signed, nonce, timestamp)", "call"),
        ("M", "S", "UsedNonces: replay check · HsmoDevices: active + licensed", "call"),
        ("M", "A", "60-min HMAC session token (renewed 5 min before expiry)", "reply"),
        ("M", "E", "client credentials, federated (managed identity) - no secret", "call"),
        ("E", "M", "D365FO token, cached until 5 min before expiry", "reply"),
    ]),
    ("2. Worker sign-in", "Worker identity is the hub user and PIN; it reaches D365FO only as CallerJson written by the middleware.", "AMSD", [
        ("A", "M", "UserSvc/signIn  (user, PIN)", "call"),
        ("M", "D", "MiddlewareSvc/licenceStatus", "call"),
        ("M", "S", "HsmoUsers: PIN + lockout, AllowDeviceLogin, device limit", "call"),
        ("M", "D", "OData Warehouses + getSkuPage HUBWAREHOUSES  (10-min cache)", "call"),
        ("M", "A", "worker, warehouses, modules", "reply"),
        ("A", "M", "SessionSvc/startSession · then checkSession every 10 min", "call"),
        ("M", "S", "HsmoWorkerSessions (12 h) · HsmoSignInLog", "call"),
        ("A", "M", "MenuSvc/getMenu · DeviceWorkSvc/getAppControl (every 30 min)", "call"),
        ("M", "A", "menu, switched-off modules", "reply"),
    ]),
    ("3. Item master sync", "The middleware builds the copy from D365FO on its own timer; handhelds never wait on D365FO for it.", "AMSD", [
        ("M", "M", "Timer skuBuild every 5 min: nightly read (21:00 UTC), full every 7 days, store lists every 30 min", "self"),
        ("M", "D", "SkuPageSvc/getSkuPage  STORES, ASSORTMENTS, HUBSCOPE, ITEMS, BARCODES, VARIANTS, UNITS, CATEGORIES...", "call"),
        ("D", "M", "pages (hub/assortment scope: only the stores' items)", "reply"),
        ("M", "S", "hsmo-sku: base.json + parts, stores.json, lookup/ copies", "call"),
        ("A", "A", "Worker: changes every 2 h · full daily on Wi-Fi + charging · Sync changes / Full sync", "self"),
        ("A", "M", "SkuPageSvc/getSkuSnapshot", "call"),
        ("M", "A", "manifest  (or NO_SNAPSHOT: the app pages instead)", "reply"),
        ("A", "M", "getSkuSnapshotPart  Feed=URL", "call"),
        ("M", "A", "30-min read-only SAS link", "reply"),
        ("A", "S", "GET part file straight from blob storage", "call"),
        ("A", "M", "getSkuPage  (changes since the snapshot)", "call"),
        ("M", "D", "getSkuPage on a cache miss only (15-min page cache)", "call"),
        ("M", "S", "devices/{id}.json: per-device sync history (portal Devices)", "call"),
        ("A", "M", "SkuPageSvc/reportSync", "call"),
    ]),
    ("4. On-demand lookups", "Items, barcodes, units, vendors come from the middleware's copies; stock and prices are live from D365FO.", "AMSD", [
        ("A", "M", "ItemSvc/getItem, getBarcode · UnitSvc/getItemUnits · OrderCreateSvc/getOrderItem, listVendors...", "call"),
        ("M", "S", "lookup/ copies (assortment stores: own items only)", "call"),
        ("M", "A", "answer from the copy", "reply"),
        ("A", "M", "InquirySvc/getOnHand, validate* · PriceCheckSvc/checkPrice · OrderCreateSvc/getStock, priceLines", "call"),
        ("M", "D", "passed through  (CallerJson set by the middleware)", "call"),
        ("D", "M", "answer", "reply"),
        ("M", "A", "answer", "reply"),
    ]),
    ("5. Postings: receive, transfer, order create", "Saved on the device first, sent by the queue worker; nothing is lost offline.", "AMD", [
        ("A", "A", "Queue: send at once, on reconnect, and every 15 min (safety net)", "self"),
        ("A", "M", "PostingSvc/postProductReceipt · postTransferShipment / Receipt · pickTransferLine", "call"),
        ("A", "M", "OrderCreateSvc/createPurchaseOrder, createTransferOrder, confirmPurchaseOrder, createPurchaseReturn", "call"),
        ("M", "D", "passed through", "call"),
        ("D", "M", "queued / posted", "reply"),
        ("M", "A", "result", "reply"),
        ("A", "M", "PostingSvc/getQueueStatus, processPending  (every 2 min for 30 min)", "call"),
        ("M", "D", "passed through", "call"),
    ]),
    ("6. Store count: portal to handheld to D365FO", "Counts live in the middleware; D365FO sees only on-hand reads, the journal and the post.", "PMSAFD", [
        ("P", "M", "POST /counts  (create, bins upload, release)", "call"),
        ("M", "S", "HsmoCounts, HsmoCountBins", "call"),
        ("M", "F", "push: count released (data-only, per store)", "call"),
        ("F", "A", "notification", "reply"),
        ("A", "M", "CountBinSvc/listCounts, getCount (+ store locations for All locations)", "call"),
        ("M", "D", "OData WarehouseLocations  (1 h cache)", "call"),
        ("A", "M", "CountBinSvc/claimBin · saveProgress · submitBin · myLines", "call"),
        ("M", "S", "HsmoBinLines (versions, counted location)", "call"),
        ("P", "M", "GET /counts/{id}  (review)", "call"),
        ("M", "D", "CountJournalSvc/getOnHand  (500 keys a call)", "call"),
        ("P", "M", "POST /recount  /accept-all", "call"),
        ("M", "F", "push: recount asked", "call"),
        ("P", "M", "POST /journal", "call"),
        ("M", "D", "CountJournalSvc/writeJournal", "call"),
        ("P", "M", "POST /post  (CanPost + D365 AllowPosting)", "call"),
        ("M", "D", "CountJournalSvc/postJournal", "call"),
        ("M", "M", "Timer countSweep every 5 min: free stale claims, resend journals, journalStatus", "self"),
    ]),
    ("7. Hazard count from an outside system", "Optional: on only when HAZARD_API_* settings exist.", "XMSD", [
        ("X", "M", "POST /api/counts/hazard  (Entra bearer token)", "call"),
        ("M", "S", "HsmoHazardRequests + hsmo-hub body", "call"),
        ("M", "M", "Timer hazardQueue every minute: request -> count", "self"),
        ("M", "D", "count flow as in 6 (on-hand, journal, post)", "call"),
        ("M", "X", "webhook POST  (retries 1, 5, 15 min, 1 h, 6 h)", "call"),
    ]),
    ("8. Device health, work backup, feedback", "All answered by the middleware.", "AMS", [
        ("A", "M", "SkuPageSvc/heartbeat  (every 15 min)", "call"),
        ("M", "S", "HsmoDeviceCheckIns", "call"),
        ("A", "M", "DeviceWorkSvc/syncWork, listWork", "call"),
        ("M", "S", "HsmoDeviceWork + hsmo-hub work/", "call"),
        ("A", "M", "FeedbackSvc/submitFeedback (queued)", "call"),
        ("M", "S", "HsmoFeedback + hsmo-hub feedback/", "call"),
        ("A", "M", "CountBinSvc/pushConfig, registerDevice", "call"),
        ("M", "S", "HsmoPushTokens", "call"),
    ]),
    ("9. Middleware timers", "Times in UTC.", "MSD", [
        ("M", "M", "skuBuild  every 5 min (4-min budget)", "self"),
        ("M", "D", "getSkuPage feeds · hourly lookups: WAREHOUSES, APPROVEDVENDORS, listVendors, listReturnReasons", "call"),
        ("M", "M", "countSweep  every 5 min", "self"),
        ("M", "D", "writeJournal (resend), journalStatus", "call"),
        ("M", "M", "cleanUp  21:40 daily", "self"),
        ("M", "D", "MiddlewareSvc/cleanUp", "call"),
        ("M", "M", "backupDaily 02:10 (off on dev) · nonceCleanup hourly · hazardQueue every minute", "self"),
        ("M", "S", "hsmo-backup · UsedNonces", "call"),
    ]),
]

W_LANE, TOP, ROW = 210, 70, 34


def esc(s):
    return html.escape(s, quote=True)


def flow_svg(lanes, steps):
    xs = {k: 30 + i * W_LANE + W_LANE // 2 for i, k in enumerate(lanes)}
    width = 60 + len(lanes) * W_LANE + 420
    height = TOP + len(steps) * ROW + 30
    out = [f'<svg viewBox="0 0 {width} {height}" width="{width}" role="img" xmlns="http://www.w3.org/2000/svg">',
           '<defs><marker id="ar" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">'
           '<path d="M0,0 L10,5 L0,10 z" fill="context-stroke"/></marker></defs>']
    for k in lanes:
        name, col = LANES[k]
        x = xs[k]
        out.append(f'<rect x="{x - 92}" y="10" width="184" height="40" rx="4" fill="{col}"/>'
                   f'<text x="{x}" y="35" text-anchor="middle" class="lh">{esc(name)}</text>'
                   f'<line x1="{x}" y1="50" x2="{x}" y2="{height - 10}" stroke="#c6c6c6" stroke-dasharray="4 4"/>')
    for i, (a, b, label, kind) in enumerate(steps):
        y = TOP + i * ROW + 14
        col = LANES[a][1]
        if kind == "self" or a == b:
            x = xs[a]
            out.append(f'<rect x="{x - 6}" y="{y - 10}" width="12" height="20" fill="{col}" opacity=".85"/>'
                       f'<text x="{x + 14}" y="{y + 4}" class="st">{esc(label)}</text>')
            continue
        x1, x2 = xs[a], xs[b]
        dash = ' stroke-dasharray="6 4"' if kind == "reply" else ""
        out.append(f'<line x1="{x1}" y1="{y}" x2="{x2 + (-6 if x2 > x1 else 6)}" y2="{y}" stroke="{col}" stroke-width="2"{dash} marker-end="url(#ar)"/>')
        lx = min(x1, x2) + 8
        out.append(f'<text x="{lx}" y="{y - 6}" class="{"rp" if kind == "reply" else "cl"}">{i + 1}. {esc(label)}</text>')
    out.append("</svg>")
    return "".join(out)


def overview_svg():
    return '''<svg viewBox="0 0 980 300" width="980" xmlns="http://www.w3.org/2000/svg" role="img">
<defs><marker id="ov" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0,0 L10,5 L0,10 z" fill="#161616"/></marker></defs>
<rect x="20" y="40" width="190" height="80" rx="6" fill="#ea6a12"/><text x="115" y="75" class="bx">Handheld app</text><text x="115" y="97" class="bs">Kotlin · offline queue</text>
<rect x="20" y="180" width="190" height="80" rx="6" fill="#6929c4"/><text x="115" y="215" class="bx">Portal</text><text x="115" y="237" class="bs">React · hsmo_portal cookie</text>
<rect x="380" y="100" width="220" height="100" rx="6" fill="#00203e"/><text x="490" y="140" class="bx">Middleware</text><text x="490" y="162" class="bs">Azure Function · gateway,</text><text x="490" y="180" class="bs">counts, item copies, timers</text>
<rect x="770" y="40" width="190" height="80" rx="6" fill="#0f62fe"/><text x="865" y="75" class="bx">D365FO</text><text x="865" y="97" class="bs">HSMobileOps X++ services</text>
<rect x="770" y="180" width="190" height="80" rx="6" fill="#00a5a4"/><text x="865" y="215" class="bx">Azure Storage</text><text x="865" y="237" class="bs">Hsmo* tables · hsmo-sku/hub</text>
<rect x="380" y="10" width="220" height="44" rx="6" fill="#8e6a00"/><text x="490" y="38" class="bx">Firebase FCM</text>
<line x1="210" y1="80" x2="378" y2="130" stroke="#161616" stroke-width="2" marker-end="url(#ov)" marker-start="url(#ov)"/><text x="230" y="92" class="ol">/api/services · /api/data · Bearer</text>
<line x1="210" y1="220" x2="378" y2="175" stroke="#161616" stroke-width="2" marker-end="url(#ov)"/><text x="232" y="232" class="ol">/api/portal-api</text>
<line x1="600" y1="130" x2="768" y2="80" stroke="#161616" stroke-width="2" marker-end="url(#ov)"/><text x="600" y="62" class="ol">X++ services · OData · Entra token</text>
<line x1="600" y1="170" x2="768" y2="220" stroke="#161616" stroke-width="2" marker-end="url(#ov)"/><text x="630" y="232" class="ol">tables · blobs</text>
<line x1="490" y1="100" x2="490" y2="56" stroke="#161616" stroke-width="2" marker-end="url(#ov)"/>
<path d="M380 32 C 260 30, 160 30, 125 38" fill="none" stroke="#8e6a00" stroke-width="2" stroke-dasharray="6 4" marker-end="url(#ov)"/><text x="230" y="24" class="ol">push</text>
<path d="M210 112 C 450 290, 650 280, 768 245" fill="none" stroke="#00a5a4" stroke-width="2" stroke-dasharray="6 4" marker-end="url(#ov)"/><text x="350" y="282" class="ol">SKU parts via 30-min SAS link</text>
<text x="490" y="296" class="ol" text-anchor="middle">The app never calls D365FO directly: every D365FO call goes through the middleware.</text>
</svg>'''


def page():
    toc = "".join(f'<li><a href="#f{i}">{esc(t)}</a></li>' for i, (t, *_rest) in enumerate(FLOWS))
    body = "".join(
        f'<section id="f{i}"><h2>{esc(t)}</h2><p class="n">{esc(note)}</p>'
        f'<div class="sc">{flow_svg(list(lanes), steps)}</div></section>'
        for i, (t, note, lanes, steps) in enumerate(FLOWS))
    return f'''<!doctype html><html lang="en"><head><meta charset="utf-8"><title>API flow: handheld, middleware, D365FO</title>
<style>
body{{margin:0;font-family:"IBM Plex Sans","Segoe UI",sans-serif;background:#f4f4f4;color:#161616}}
header{{background:#00203e;color:#fff;padding:18px 28px}}header h1{{margin:0;font-weight:400;font-size:26px}}header p{{margin:4px 0 0;color:#a8c4dd;font-size:14px}}
main{{padding:20px 28px;max-width:1400px}}section{{background:#fff;padding:16px 20px;margin-bottom:18px}}
h2{{margin:0 0 4px;font-weight:400;font-size:21px}}.n{{margin:0 0 10px;color:#525252;font-size:14px}}
.sc{{overflow-x:auto}}ul.toc{{columns:3;font-size:14px;padding-left:18px}}a{{color:#0f62fe}}
.lh{{fill:#fff;font-size:13px;font-weight:600}}.cl{{font-size:12px;fill:#161616}}.rp{{font-size:12px;fill:#525252;font-style:italic}}.st{{font-size:12px;fill:#393939;font-weight:600}}
.bx{{fill:#fff;font-size:17px;font-weight:600;text-anchor:middle}}.bs{{fill:#dde6ee;font-size:12px;text-anchor:middle}}.ol{{font-size:12px;fill:#161616}}
.legend{{font-size:13px;color:#525252}}
</style></head><body>
<header><h1>API flow: handheld, middleware and D365FO</h1><p>From the code on 3 Dec 2026 (all sessions' changes) · solid arrow = call, dashed = answer</p></header>
<main><section><h2>Overview</h2><div class="sc">{overview_svg()}</div><ul class="toc">{toc}</ul></section>{body}</main></body></html>'''


out = pathlib.Path(__file__).with_name("index.html")
out.write_text(page(), encoding="utf-8")
print("wrote", out)
