"""CI only: screenshots of the change-097 screens against the running API (see db-test.yml)."""
import json, os, urllib.request
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
os.makedirs("/tmp/shots", exist_ok=True)
ids = json.load(open("/tmp/ci-ids.json"))
req = urllib.request.Request(BASE + "/api/auth/login", method="POST", headers={"Content-Type": "application/json"},
                             data=json.dumps({"username": "admin", "password": os.environ["ADMIN_PW"]}).encode())
session = json.loads(urllib.request.urlopen(req).read())
errors = []


def shot(page, name):
    import base64
    path = f"/tmp/shots/{name}.jpg"
    page.screenshot(path=path, full_page=False, type="jpeg", quality=55)
    print("shot", name, flush=True)
    data = base64.b64encode(open(path, "rb").read()).decode()
    for i in range(0, len(data), 1500):
        print(f"B64|{name}|{i // 1500}|{data[i:i + 1500]}", flush=True)


with sync_playwright() as p:
    b = p.chromium.launch()
    pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errors.append(str(e)))
    pg.goto(BASE + "/login.html")
    pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", session)

    def step(name, fn):
        try:
            fn()
        except Exception as e:  # keep going: the other screens still help
            errors.append(f"{name}: {e}")
            try: shot(pg, name + "-error")
            except Exception: pass

    def go(path, name, wait=2500):
        pg.goto(f"{BASE}/{path}")
        pg.wait_for_timeout(wait)
        shot(pg, name)

    def pages():
        pg.evaluate(f"localStorage.setItem('hmis.scmStore', '{ids['ph']}')")
        go("scm/purchase-requests.html", "01-pr-new", 2500)
        pg.fill("#q", "Panto"); pg.wait_for_timeout(1500); pg.keyboard.press("Enter"); pg.wait_for_timeout(800); shot(pg, "02-pr-line")
        go("scm/purchase-orders.html?id=" + str(ids["po"]), "03-po-view", 3000)
        go("scm/purchase-orders.html?id=" + str(ids["po2"]), "04-po2", 3000)
        go("scm/purchase-orders.html", "05-po-list", 2500)
        pg.click("input[name=tab][value=edit]", force=True); pg.wait_for_timeout(1000)
        pg.fill("#iq", "Panto"); pg.wait_for_timeout(1500); pg.keyboard.press("Enter"); pg.wait_for_timeout(800); shot(pg, "06-po-editor")
        go("scm/po-approval.html", "07-approval", 2500)
        go("scm/grn.html?id=" + str(ids["grn"]), "08-grn", 3000)
        go("scm/purchase-return.html", "09-return", 2500)
        pg.click("input[name=tab][value=list]", force=True); pg.wait_for_timeout(1500); pg.click("#list .mv-i >> nth=0"); pg.wait_for_timeout(1200); shot(pg, "10-debit-note")

    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
