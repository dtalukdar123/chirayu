"""CI only: asset parts and issue from store (change 059)."""
import os, sys, json, base64
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
from playwright.sync_api import sync_playwright
adm = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]}); tok = adm["token"]
S = call("GET", "/api/assets/setup", token=tok)
print("stores", S["stores"][:3], "deps", len(S["departments"]), "cats", [k["name"] for k in S["categories"]][:8])
cat = next((k for k in S["categories"] if "omputer" in k["name"]), S["categories"][0])
store = S["stores"][0]["id"]; dep = S["departments"][0]["id"]
a = call("POST", "/api/assets", {"name": "Desktop Computer", "categoryId": cat["id"], "make": "Dell", "model": "OptiPlex 7010", "serialNo": "DSK001", "status": "IN_STORE", "storeId": store,
    "criticality": "MEDIUM", "contractType": "NONE", "purchaseDate": "2026-12-01", "warrantyTill": "2029-11-30",
    "parts": [{"name": "Monitor", "make": "Dell", "model": "P2422H", "serialNo": "MON001"}, {"name": "Keyboard", "make": "Dell"}, {"name": "Mouse", "make": "Dell", "qty": 1}]}, tok)
print("asset", a["assetNo"], [(p["assetNo"], p["name"], p["status"]) for p in a["parts"]])
check("3 parts numbered", [p["assetNo"] for p in a["parts"]] == [a["assetNo"] + "-1", a["assetNo"] + "-2", a["assetNo"] + "-3"], a["parts"])
check("in store", a["status"] == "IN_STORE" and a["storeId"] == store and a["storeName"])
m = call("GET", f"/api/assets/one?id={a['parts'][0]['id']}", token=tok)
check("part knows parent, store, warranty", m["parentAssetNo"] == a["assetNo"] and m["storeId"] == store and m["warrantyTill"] == "2029-11-30" and m["serialNo"] == "MON001", m)
call("POST", "/api/assets/issue", {"assetIds": [m["id"]], "departmentId": dep, "receivedBy": "X"}, tok, expect=400)
s = call("POST", "/api/assets/issue", {"assetIds": [a["id"]], "departmentId": dep, "location": "OPD block, room 12", "custodian": "Ravi", "receivedBy": "Ravi Kumar", "note": "Indent 45"}, tok)
print("slip", s["issueNo"], len(s["lines"]), [l["assetNo"] for l in s["lines"]])
check("slip has asset and parts", len(s["lines"]) == 4 and s["storeName"] and s["departmentName"])
a2 = call("GET", f"/api/assets/one?id={a['id']}", token=tok)
check("in use at department", a2["status"] == "IN_USE" and a2["departmentId"] == dep and a2["location"] == "OPD block, room 12" and a2.get("storeId") is None)
check("parts followed", all(p["status"] == "IN_USE" for p in a2["parts"]))
m2 = call("GET", f"/api/assets/one?id={a['parts'][0]['id']}", token=tok)
check("monitor at department", m2["departmentId"] == dep and m2["custodian"] == "Ravi", m2)
call("POST", "/api/assets/issue", {"assetIds": [a["id"]], "departmentId": dep, "receivedBy": "Y"}, tok, expect=400)
# replace the keyboard: take it off, add a new one
keep = [{"id": p["id"], "name": p["name"], "make": p.get("make"), "model": p.get("model"), "serialNo": p.get("serialNo")} for p in a2["parts"] if p["name"] != "Keyboard"]
body = {k: a2.get(k) for k in ["name", "categoryId", "make", "model", "serialNo", "status", "criticality", "contractType", "departmentId", "location", "custodian", "purchaseDate", "warrantyTill"]}
a3 = call("PUT", f"/api/assets?id={a['id']}", dict(body, parts=keep + [{"name": "Keyboard", "make": "Logitech", "model": "K120"}]), tok)
print("after replace", [(p["assetNo"], p["name"], p.get("make")) for p in a3["parts"]])
check("new keyboard is -4", any(p["assetNo"] == a["assetNo"] + "-4" and p.get("make") == "Logitech" for p in a3["parts"]) and len(a3["parts"]) == 3)
old_kb = call("GET", f"/api/assets/one?id={a['parts'][1]['id']}", token=tok)
check("old keyboard in store on its own", old_kb.get("parentAssetId") is None and old_kb["status"] == "IN_STORE", old_kb)
call("PUT", f"/api/assets?id={a['id']}", dict(body, parts=keep + [{"name": "Monitor 2", "serialNo": "MON001"}]), tok, expect=400)
r = call("POST", "/api/assets/return", {"assetIds": [a["id"]], "storeId": store, "receivedBy": "Ravi Kumar", "note": "Ward closed"}, tok)
check("return slip", r["issueNo"].startswith("ART/") and len(r["lines"]) == 4, r)
a4 = call("GET", f"/api/assets/one?id={a['id']}", token=tok)
check("back in store with parts", a4["status"] == "IN_STORE" and a4["storeId"] == store and all(p["status"] == "IN_STORE" for p in a4["parts"]))
check("slips list", len(call("GET", "/api/assets/issues?days=30", token=tok)) == 2)


def shot(page, name):
    path = f"/tmp/{name}.jpg"; page.screenshot(path=path, full_page=False, type="jpeg", quality=55)
    d = base64.b64encode(open(path, "rb").read()).decode()
    for i in range(0, len(d), 1500): print(f"B64|{name}|{i // 1500}|{d[i:i + 1500]}", flush=True)


errs = []
with sync_playwright() as p:
    b = p.chromium.launch(); pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errs.append(str(e)))
    pg.goto("http://localhost:5080/login.html"); pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", adm)
    pg.goto("http://localhost:5080/asset/register.html"); pg.wait_for_timeout(2000)
    pg.click("#add"); pg.wait_for_timeout(600)
    pg.fill("#e-name", "Desktop Computer"); pg.select_option("#e-categoryId", str(cat["id"])); pg.select_option("#e-status", "IN_STORE"); pg.select_option("#e-storeId", str(store))
    for q in ["Monitor", "Keyboard", "Mouse"]: pg.click(f"[data-quick='{q}']")
    rows = pg.query_selector_all("#e-parts tr")
    rows[0].query_selector("[data-k=serialNo]").fill("MON777"); rows[0].query_selector("[data-k=make]").fill("HP")
    pg.evaluate("document.querySelector('.parts-f').scrollIntoView({block:'center'})"); pg.wait_for_timeout(300)
    shot(pg, "1-add-with-parts")
    pg.click("dialog[open] button:has-text('Add to the register')"); pg.wait_for_timeout(2000)
    shot(pg, "2-asset-with-parts")
    pg.click("[data-a=issue]"); pg.wait_for_timeout(600)
    pg.select_option("#i-dep", str(dep)); pg.fill("#i-loc", "ICU, bed 4"); pg.fill("#i-rec", "Sister Anita")
    shot(pg, "3-issue")
    with pg.expect_popup() as pop:
        pg.click("dialog[open] button:has-text('Issue and print the slip')")
    sp = pop.value; sp.wait_for_timeout(800); shot(sp, "4-slip"); sp.close()
    pg.wait_for_timeout(1200); shot(pg, "5-after-issue")
    pg.goto("http://localhost:5080/asset/register.html?due=store"); pg.wait_for_timeout(1500); shot(pg, "6-in-store")
    b.close()
check("no page errors", not errs, errs[:5])
if FAILS: sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
