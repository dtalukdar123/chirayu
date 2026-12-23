"""CI only: screenshots of the change-054 screens against the running API (see db-test.yml)."""
import json, os, urllib.request
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
os.makedirs("/tmp/shots", exist_ok=True)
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
        go("index.html?module=hrms", "m1-hrms", 2500)
        pg.set_viewport_size({"width": 1920, "height": 1080}); go("index.html?module=hrms", "m1b-hrms-wide", 2500)
        pg.set_viewport_size({"width": 1440, "height": 900})
        pg.locator("#tileq").fill("exam"); pg.wait_for_timeout(500); shot(pg, "m1c-hrms-filter")
        go("index.html?module=front-office", "m2-front-office", 2500)
        go("index.html?module=pharmacy", "m3-pharmacy", 2500)
        go("index.html?module=adt", "m4-adt", 2500)
        pg.set_viewport_size({"width": 1366, "height": 768}); go("index.html?module=hrms", "m5-hrms-laptop", 2500)

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
