"""CI only: screenshots of the change-108 CRM screens against the running API (see db-test.yml)."""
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
        except Exception as e:
            errors.append(f"{name}: {e}")
            try: shot(pg, name + "-error")
            except Exception: pass

    def go(path, name, wait=2500):
        pg.goto(f"{BASE}/{path}")
        pg.wait_for_timeout(wait)
        shot(pg, name)

    def pages():
        go("index.html?module=crm", "module")
        go("crm/referrers.html", "referrers")
        pg.click(f"tr[data-id='{ids['referrer']}']"); pg.wait_for_timeout(1500); shot(pg, "referrer-card")
        pg.click("[data-a='visit']"); pg.wait_for_timeout(800); shot(pg, "visit-form"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("[data-a='edit']"); pg.wait_for_timeout(800); shot(pg, "referrer-edit"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300); pg.keyboard.press("Escape")
        go("crm/referrals.html", "referrals")
        pg.click("#v-un"); pg.wait_for_timeout(1200); shot(pg, "unlisted")
        go("crm/visits.html?x=1", "visits")
        pg.select_option("#who", "all"); pg.wait_for_timeout(1500); shot(pg, "visits-all")
        go("crm/tasks.html", "tasks")
        pg.click("[data-s='byme']"); pg.wait_for_timeout(800); pg.click("[data-o='CLOSED']"); pg.wait_for_timeout(1000); shot(pg, "tasks-closed")
        pg.click("#new"); pg.wait_for_timeout(800); shot(pg, "task-form"); pg.keyboard.press("Escape")
        go("crm/targets.html", "targets")
        go("crm/payouts.html", "payouts")
        pg.click(f"tr[data-id='{ids['payout']}']"); pg.wait_for_timeout(1200); shot(pg, "payout")
        go("front-office/patient-registration.html", "registration", 3000)
        pg.click("#add-ref"); pg.wait_for_timeout(800)
        pg.locator(".ref-name").first.fill("Shar"); pg.wait_for_timeout(1200)
        pg.locator(".ref-name").first.scroll_into_view_if_needed(); shot(pg, "registration-referral")
    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
