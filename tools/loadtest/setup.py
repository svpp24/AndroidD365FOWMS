"""
Portal load test helper (19 Dec 2026). Test users LT01-LT20 and their sessions; never real users or BSP's real counts.
Secrets (test passwords, authenticator keys, session cookies) live in the git-ignored release/loadtest/ only and are
never printed.

  python setup.py prepare   test passwords for LT01-LT20 -> release/loadtest/users.json
  python setup.py users     asks an admin to sign in (in this terminal), creates LT01-LT20 (count supervisors of LOADTEST
                            only), then runs "first" and "counts"
  python setup.py remove    asks an admin to sign in, makes LT01-LT20 inactive and cancels the LOADTEST counts
  python setup.py first     first sign-in of each: new password + authenticator set-up -> keys saved
  python setup.py counts    10 released counts in store LOADTEST (LT01's session)
  python setup.py sessions  a fresh sign-in of each -> release/loadtest/sessions.json, read by loadtest.js
"""
import base64, hashlib, hmac, json, os, secrets, string, struct, sys, time, urllib.request, urllib.error, http.cookiejar

HOST = os.environ.get("HUB_HOST", "https://func-hsmobileops-token-dev-uaen-cyd4h2hxewhac6a9.uaenorth-01.azurewebsites.net")
API = HOST + "/api/portal-api"
DIR = os.path.join(os.path.dirname(__file__), "..", "..", "release", "loadtest")
USERS = os.path.join(DIR, "users.json")
SESSIONS = os.path.join(DIR, "sessions.json")
COMPANY, STORE = "BSP", "LOADTEST"
IDS = [f"LT{i:02d}" for i in range(1, 21)]


def password():
    a = string.ascii_letters + string.digits
    while True:
        p = "".join(secrets.choice(a) for _ in range(16))
        if any(c.isalpha() for c in p) and any(c.isdigit() for c in p):
            return p


def totp(key_b32, at=None):
    key = base64.b32decode(key_b32.upper() + "=" * (-len(key_b32) % 8))
    step = int((at or time.time()) // 30)
    h = hmac.new(key, struct.pack(">Q", step), hashlib.sha1).digest()
    o = h[-1] & 15
    return f"{(struct.unpack('>I', h[o:o + 4])[0] & 0x7FFFFFFF) % 1000000:06d}"


def call(opener, method, path, body=None, company=None):
    url = API + path + (f"?company={company}" if company else "")
    data = json.dumps(body or {}).encode() if method == "POST" else None
    req = urllib.request.Request(url, data=data, method=method, headers={"Content-Type": "application/json", "Accept": "application/json", "X-Portal-Idle": "0"})
    try:
        with opener.open(req, timeout=60) as r:
            return r.status, json.loads(r.read() or b"{}")
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read() or b"{}")


def load():
    with open(USERS, encoding="utf-8") as f:
        return json.load(f)


def save(d):
    with open(USERS, "w", encoding="utf-8") as f:
        json.dump(d, f, indent=1)


def opener():
    jar = http.cookiejar.CookieJar()
    return urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar)), jar


def wait_next_step():
    time.sleep(30 - time.time() % 30 + 1)


def sign_in(u, first):
    o, jar = opener()
    body = {"userId": u["id"], "pin": u["initial"] if first else u["password"]}
    if first:
        body["newPin"] = u["password"]
    s, r = call(o, "POST", "/signin", body)
    p = r.get("payload") or r
    if s != 200 or not p.get("mfaToken"):
        return None, f"{u['id']} password step: {s} {r.get('errorCode') or p.get('errorCode')}"
    if p.get("mfa") == "setup":
        u["key"] = p["key"]
    if not u.get("key"):
        return None, f"{u['id']}: no authenticator key saved"
    s, r = call(o, "POST", "/signin/mfa", {"mfaToken": p["mfaToken"], "code": totp(u["key"])})
    if s != 200:
        return None, f"{u['id']} code step: {s} {r.get('errorCode')}"
    cookie = next((c.value for c in jar if c.name == "hsmo_portal"), None)
    return (o, cookie), None


def admin_session():
    import getpass
    o, _ = opener()
    uid = input("Admin user ID: ").strip()
    s, r = call(o, "POST", "/signin", {"userId": uid, "pin": getpass.getpass("Password (hidden): ")})
    p = r.get("payload") or r
    if s != 200:
        sys.exit(f"sign-in refused: {s} {r.get('errorCode')}")
    if p.get("mfaToken"):
        s, r = call(o, "POST", "/signin/mfa", {"mfaToken": p["mfaToken"], "code": getpass.getpass("Authenticator code (hidden): ").strip()})
        if s != 200:
            sys.exit(f"code refused: {s} {r.get('errorCode')}")
    return o


def main(mode):
    os.makedirs(DIR, exist_ok=True)
    if mode == "prepare":
        if os.path.exists(USERS):
            print("users.json already exists; kept")
            return
        save({"initial": password(), "users": [{"id": i, "password": password()} for i in IDS]})
        print("prepared", len(IDS), "test users")
    elif mode == "users":
        d = load()
        o = admin_session()
        for u in d["users"]:
            s, r = call(o, "POST", "/admin/users", {"userId": u["id"], "name": f"Load test {u['id'][2:]}", "pin": d["initial"], "active": True,
                "countSupervisor": True, "portalAdmin": False, "allowDeviceLogin": False, "canPostJournals": False,
                "warehouses": [{"id": STORE, "default": True}]}, COMPANY)
            print(u["id"], "created" if s == 200 else f"{s} {r.get('errorCode')} {r.get('message')}")
        main("first")
        main("counts")
    elif mode == "remove":
        d = load()
        o = admin_session()
        for u in d["users"]:
            s, r = call(o, "POST", "/admin/users", {"userId": u["id"], "active": False}, COMPANY)
            print(u["id"], "inactive" if s == 200 else f"{s} {r.get('errorCode')}")
        s, r = call(o, "GET", "/counts", None, COMPANY)
        for c in (r.get("payload") or r if isinstance(r.get("payload") or r, list) else []):
            if c.get("store") == STORE and c.get("state") not in ("Cancelled", "Posted"):
                s2, r2 = call(o, "POST", f"/counts/{c['countId']}/cancel", {}, COMPANY)
                print(c["countId"], "cancelled" if s2 == 200 else f"{s2} {r2.get('errorCode')}")
    elif mode == "first":
        d = load()
        for u in d["users"]:
            if u.get("key"):
                continue
            u["initial"] = d["initial"]
            got, err = sign_in(u, first=True)
            u.pop("initial", None)
            save(d)
            print(err or f"{u['id']} ready")
    elif mode == "counts":
        d = load()
        got, err = sign_in(d["users"][0], first=False)
        if err:
            sys.exit(err)
        o, _ = got
        for n in range(1, 11):
            bins = [{"binId": f"LT{n:02d}-{b:02d}", "location": f"LT-LOC-{(b - 1) // 5 + 1}", "description": ""} for b in range(1, 21)]
            s, r = call(o, "POST", "/counts", {"store": STORE, "type": "Hazard", "location": "", "description": f"Load test {n}", "release": True, "noBins": False, "bins": bins}, COMPANY)
            p = r.get("payload") or r
            print(s, p.get("countId") or r.get("errorCode"), r.get("message") or "")
    elif mode == "sessions":
        d = load()
        out = []
        for u in d["users"]:
            got, err = sign_in(u, first=False)
            if err:
                print(err)
                continue
            out.append({"id": u["id"], "cookie": got[1]})
        with open(SESSIONS, "w", encoding="utf-8") as f:
            json.dump(out, f)
        print(len(out), "sessions saved")
    else:
        print(__doc__)


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "")
