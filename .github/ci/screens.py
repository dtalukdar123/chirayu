"""CI only: screenshots of the change-090 screens against the running API (see db-test.yml)."""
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
        go("index.html?module=queue", "q0-module", 2500)
        go("lab/collection.html", "q1-collection", 3000)
        pg.locator(".pt-item").first.click(); pg.wait_for_timeout(1200); shot(pg, "q1b-collection-patient")
        go("queue/counter-display.html?q=LAB", "q2-lab-display", 3000)
    def pages():
        go("index.html?module=plans", "h0-module", 2500)
        go("plans/plans.html", "h1-plans", 2500)
        pg.locator(".hp-card").first.click(); pg.wait_for_timeout(800); shot(pg, "h1b-plan-edit")
        go(f"plans/assign.html?uhid={ids['p']}", "h2-assign", 3000)
        pg.locator("input[name=plan]").last.check(force=True); pg.wait_for_timeout(600); shot(pg, "h2b-assign-plan")
        go("plans/ledger.html?state=ALL", "h3-ledger", 2500)
        go(f"plans/ledger.html?open={ids['eid']}", "h3b-ledger-detail", 3000)
        pg.keyboard.press("Escape"); pg.locator("input[name=tab][value=sum]").check(force=True); pg.wait_for_timeout(1500); shot(pg, "h3c-summary")
        go(f"plans/wallet.html?uhid={ids['p']}", "h4-wallet", 3000)
        go(f"front-office/op-bill.html?uhid={ids['q']}", "h5-opbill", 3500)
        pg.locator("#add-q").fill("Complete blood"); pg.wait_for_timeout(1200); pg.keyboard.press("Enter"); pg.wait_for_timeout(2500); shot(pg, "h5b-opbill-line")

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
