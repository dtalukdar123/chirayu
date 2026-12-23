"""CI only: screenshots of the change-054 screens against the running API (see db-test.yml)."""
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
        go("index.html?module=front-office", "h0-module", 2500)
        go("front-office/roster.html", "h1-roster", 3000)
        go("front-office/checkups.html", "h2-checkups", 2500)
        pg.locator("tr.r").first.click(); pg.wait_for_timeout(1500); shot(pg, "h2b-checkup-one")
        go("front-office/checkups.html?tab=pkg", "h2c-packages", 2500)
        go("front-office/home-care.html", "h3-home-care", 3000)
        go("front-office/registration-queue.html", "h4-reg-queue", 3000)
        pg.locator("input[name=v][value=all]").check(); pg.wait_for_timeout(1000); shot(pg, "h4b-reg-all")
        go("queue/registration-display.html", "h5-reg-display", 3000)

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
