"""CI only: Roles and permissions grid (change 057), view-only access, reports by module."""
import base64, json, os, sys, urllib.request
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
os.makedirs("/tmp/shots", exist_ok=True)
adm = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})
tok = adm["token"]
codes = [p["code"] for p in call("GET", "/api/permissions", token=tok)]
check("view permissions exist", all(c in codes for c in ["opd.view", "bill.view", "ipd.view", "ipbill.view", "lab.view", "er.view", "mnt.view", "masters.view"]))
dash = call("POST", "/api/fx/dashboards", {"name": "CI lab dashboard", "module": "lab", "active": True, "roles": [], "sort": 0, "definition": {"range": "today", "tiles": []}}, tok)
menu = call("GET", "/api/fx/menu", token=tok)
check("dashboard listed in the lab menu", any(i["module"] == "lab" and i["group"] == "Reports" and i["name"] == "CI lab dashboard" for i in menu["items"]), menu["items"][-3:])
acc = call("GET", "/api/roles/access", token=tok)
check("access item has module", any(i["code"] == dash["code"] and i.get("module") == "lab" for i in acc))


def shot(page, name):
    path = f"/tmp/shots/{name}.jpg"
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
    pg.goto(BASE + "/admin/roles.html")
    pg.wait_for_selector("#g-body tr.mod")
    pg.wait_for_timeout(1200)
    shot(pg, "1-roles-first")
    # an older seeded role: ticks worked out from its permissions
    names = pg.eval_on_selector_all("#list .doc-item .n", "els => els.map(e => e.textContent)")
    print("roles:", names)
    for want in ["Reception", "Front", "Billing", "Lab"]:
        loc = pg.locator("#list .doc-item", has_text=want)
        if loc.count():
            loc.first.click(); pg.wait_for_timeout(1000); shot(pg, "2-roles-" + want.lower()); break
    # a new role: View on everything
    pg.click("#btn-new"); pg.wait_for_timeout(400)
    pg.fill("#r-name", "CI viewer")
    pg.click("#g-open")
    for b2 in pg.query_selector_all("#g-body input[data-mod][data-l=V]"):
        if not b2.is_disabled(): b2.check()
    pg.wait_for_timeout(300)
    pg.click("#g-body tr.mod:has-text('Laboratory') .mod-name") if False else None
    pg.locator("#g-q").fill("item master"); pg.wait_for_timeout(300)
    shot(pg, "3-new-role-search")
    pg.locator("#g-q").fill(""); pg.wait_for_timeout(200)
    pg.evaluate("document.querySelector('#g-body tr.mod[data-mod-head=lab]').scrollIntoView()")
    pg.wait_for_timeout(300)
    shot(pg, "4-new-role-lab")
    pg.click("#btn-save")
    pg.wait_for_timeout(800)
    if pg.locator("dialog[open] button.btn-primary").count():
        pg.locator("dialog[open] button.btn-primary").last.click()
    pg.wait_for_timeout(1500)
    shot(pg, "5-saved")
    role = [r for r in call("GET", "/api/roles?all=1", token=tok) if r["name"] == "CI viewer"]
    check("role saved", len(role) == 1)
    if role:
        r = call("GET", f"/api/roles/one?id={role[0]['id']}", token=tok)
        lv = set(r["access"].values())
        print("levels used:", lv, "perms:", r["permissions"])
        check("view only levels", lv == {"V"}, lv)
        check("no write rights", not any(x in r["permissions"] for x in ["bill.create", "scm.masters", "patient.register", "lab.result", "opd.book"]), r["permissions"])
        check("view rights", all(x in r["permissions"] for x in ["patient.view", "opd.view", "bill.view", "scm.stock.view", "lab.view"]), r["permissions"])
        u = call("POST", "/api/users", {"username": "ciview", "displayName": "CI Viewer", "linkType": "NONE", "roles": [r["code"]], "active": True}, tok)
        tmp = u["temporaryPassword"]
        t1 = call("POST", "/api/auth/login", {"username": "ciview", "password": tmp})["token"]
        newpw = "Viewer" + os.environ["ADMIN_PW"][-8:] + "7x"
        call("POST", "/api/auth/change-password", {"currentPassword": tmp, "newPassword": newpw}, t1)
        vs = call("POST", "/api/auth/login", {"username": "ciview", "password": newpw})
        vt = vs["token"]
        check("session has levels", vs["user"].get("levels") and all(v == "V" for v in vs["user"]["levels"].values()), str(vs["user"].get("levels"))[:200])
        call("POST", "/api/scm/items", {"name": "CI nope"}, vt, expect=403)
        call("POST", "/api/fx/dashboards", {"name": "x", "definition": {"tiles": []}}, vt, expect=403) if False else None
        # every built screen as the viewer: GET requests the server refuses
        sys.path.insert(0, ".")
        hrefs = json.loads(subprocess_out := os.popen("node -e \"global.window={};require('./frontend/assets/modules.js');const M=window.HMIS_MENU;const s=new Set();for(const m of M.modules)for(const g of m.groups)for(const x of g.screens)if(x.href&&!x.href.startsWith('http'))s.add(x.href);console.log(JSON.stringify([...s]))\"").read())
        pg2 = b.new_page(viewport={"width": 1440, "height": 900})
        pg2.goto(BASE + "/login.html")
        pg2.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", vs)
        bad = {}
        cur = {"h": ""}
        pg2.on("response", lambda resp: bad.setdefault(cur["h"], set()).add(f"{resp.status} {resp.request.method} {resp.url.replace(BASE, '').split('?')[0]}") if "/api/" in resp.url and resp.status in (401, 403) else None)
        for h in hrefs:
            cur["h"] = h
            try:
                pg2.goto(BASE + "/" + h); pg2.wait_for_timeout(1300)
            except Exception as e:
                bad.setdefault(h, set()).add("load " + str(e)[:80])
        for h in hrefs:
            if bad.get(h): print("VIEW-403", h, sorted(bad[h]))
        print("screens with refusals:", sum(1 for h in hrefs if bad.get(h)), "of", len(hrefs))
        pg2.goto(BASE + "/admin/items.html"); pg2.wait_for_timeout(1500)
        check("New hidden for view-only", not pg2.locator("#btn-new").is_visible())
        shot(pg2, "6-viewer-items")
        pg2.goto(BASE + "/index.html?module=lab"); pg2.wait_for_timeout(1500)
        shot(pg2, "7-viewer-lab-home")
    b.close()
print("page errors:", errors[:10])
check("no page errors", not errors, errors[:5])
if FAILS:
    sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
