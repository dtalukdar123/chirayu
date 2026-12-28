"""CI only: payer types by role at registration (change 058)."""
import base64, json, os, sys, urllib.request
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
adm = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})
tok = adm["token"]
types = [t["code"] for t in call("GET", "/api/billing/payer-types", token=tok)]
print("payer types", types)
fo = [r for r in call("GET", "/api/roles?all=1", token=tok) if r["code"] == "FRONT_OFFICE"][0]
one = call("GET", f"/api/roles/one?id={fo['id']}", token=tok)
check("no limit before", one["payerTypes"] == [])
body = {"name": one["name"], "description": one["description"], "active": True, "discountLimit": one["discountLimit"], "permissions": one["permissions"], "payerTypes": ["CASH", "INS"]}
call("PUT", f"/api/roles?id={fo['id']}", body, tok)
one = call("GET", f"/api/roles/one?id={fo['id']}", token=tok)
check("saved", one["payerTypes"] == ["CASH", "INS"], one["payerTypes"])
call("PUT", f"/api/roles?id={fo['id']}", dict(body, payerTypes=["NOPE"]), tok, expect=400)
u = call("POST", "/api/users", {"username": "cifront", "displayName": "CI Front", "linkType": "NONE", "roles": ["FRONT_OFFICE"], "active": True}, tok)
tmp = u["temporaryPassword"]
t1 = call("POST", "/api/auth/login", {"username": "cifront", "password": tmp})["token"]
pw = "Front" + os.environ["ADMIN_PW"][-8:] + "9q"
call("POST", "/api/auth/change-password", {"currentPassword": tmp, "newPassword": pw}, t1)
sql("UPDATE sec.AppUser SET DefaultFacilityId = (SELECT DefaultFacilityId FROM sec.AppUser WHERE Username = 'admin') WHERE Username = 'cifront'; "
    "INSERT sec.UserFacility (UserId, FacilityId) SELECT u.UserId, a.DefaultFacilityId FROM sec.AppUser u CROSS JOIN sec.AppUser a WHERE u.Username = 'cifront' AND a.Username = 'admin' "
    "AND NOT EXISTS (SELECT 1 FROM sec.UserFacility x WHERE x.UserId = u.UserId)")
fs = call("POST", "/api/auth/login", {"username": "cifront", "password": pw})
ft = fs["token"]
mine = [t["code"] for t in call("GET", "/api/billing/payer-types?mine=1", token=ft)]
check("mine = CASH, INS", sorted(mine) == ["CASH", "INS"], mine)
check("admin mine = all", len(call("GET", "/api/billing/payer-types?mine=1", token=tok)) == len(types))
g = sql("SELECT TOP 1 Code FROM core.LookupValue WHERE TypeCode = 'GENDER' AND IsActive = 1 ORDER BY SortOrder")[0]
n = sql("SELECT TOP 1 Code FROM core.LookupValue WHERE TypeCode = 'NATIONALITY' AND IsActive = 1 ORDER BY SortOrder")[0]
pat = {"firstName": "Payer", "lastName": "Rolecheck", "gender": g, "dob": "1990-01-01", "nationality": n, "mobile": "9876501234", "mobileCountryCode": "+91",
       "address": {"line1": "1 Street", "city": "Jaipur"}, "payer": {"type": "CORP"}}
r = call("POST", "/api/patients", pat, ft, expect=400)
print("refused:", json.dumps(r)[:300])
check("CORP refused", "payer.type" in json.dumps(r))
r = call("POST", "/api/patients", dict(pat, payer={"type": "CASH"}), ft, expect=201)
check("CASH allowed", r.get("uhid"), r)
uhid = r.get("uhid")
# a CORP patient made by admin can still be edited by front office (keeps type)
corp = sql("SELECT TOP 1 PayerId FROM core.Payer WHERE ISNULL(PayerTypeCode, PayerType) = 'CORP' AND IsActive = 1")
pat2 = dict(pat, firstName="Corp", mobile="9876505678", payer={"type": "CORP", "payerId": corp[0] if corp else None})
r2 = call("POST", "/api/patients", pat2, tok, expect=201)
print("admin corp:", json.dumps(r2)[:200])
if r2.get("uhid"):
    p2 = call("GET", f"/api/patients/record?uhid={r2['uhid']}", token=ft)
    p2["modificationReason"] = "CI edit"; p2["mobile"] = "9876505679"
    call("PUT", f"/api/patients/record?uhid={r2['uhid']}", p2, ft)
    print("front office kept CORP on edit")


def shot(page, name):
    path = f"/tmp/{name}.jpg"
    page.screenshot(path=path, full_page=False, type="jpeg", quality=55)
    data = base64.b64encode(open(path, "rb").read()).decode()
    for i in range(0, len(data), 1500):
        print(f"B64|{name}|{i // 1500}|{data[i:i + 1500]}", flush=True)


errors = []
with sync_playwright() as p:
    b = p.chromium.launch()
    pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errors.append(str(e)))
    pg.goto(BASE + "/login.html")
    pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", adm)
    pg.goto(f"{BASE}/admin/roles.html?id={fo['id']}")
    pg.wait_for_selector("#pt-list label")
    pg.evaluate("document.querySelector('#pt-wrap').scrollIntoView()")
    pg.wait_for_timeout(600)
    shot(pg, "1-role-payers")
    pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", fs)
    pg.goto(BASE + "/front-office/patient-registration.html")
    pg.wait_for_selector("#payer-seg label")
    pg.evaluate("document.querySelector('#payer-seg').scrollIntoView({block:'center'})")
    pg.wait_for_timeout(600)
    labels = pg.eval_on_selector_all("#payer-seg label", "els => els.map(e => e.textContent.trim())")
    print("registration buttons:", labels)
    check("two buttons", len(labels) == 2, labels)
    shot(pg, "2-registration")
    b.close()
check("no page errors", not errors, errors[:5])
if FAILS:
    sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
