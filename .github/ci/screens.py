"""CI only: screenshots of the change-114 OT screens against the running API (see db-test.yml)."""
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
        go("index.html?module=ot", "module")
        go(f"ot/schedule.html?date={ids['day']}", "schedule", 3000)
        pg.click(f".ot-wait [data-id='{ids['waiting']}']"); pg.wait_for_timeout(900); shot(pg, "schedule-form"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#setup"); pg.wait_for_timeout(1000); shot(pg, "theatres"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        go("ot/requests.html?view=all", "requests")
        pg.click("#add"); pg.wait_for_timeout(1000); shot(pg, "request-form"); pg.keyboard.press("Escape")
        go(f"ot/surgery.html?id={ids['surgery']}", "surgery-details", 2500)
        for t in ["anaes", "checklist", "notes", "recovery", "consumables", "bill"]:
            pg.click(f".ot-tabs [data-tab='{t}']"); pg.wait_for_timeout(1500); shot(pg, "surgery-" + t)
        go(f"ot/surgery.html?id={ids['waiting']}#checklist", "checklist-waiting", 2000)
        go("ot/worklist.html?view=done", "worklist")
        go("ot/pac.html", "pac-waiting")
        go(f"ot/pac.html?surgery={ids['waiting']}", "pac-form", 2500)
        pg.evaluate("window.scrollTo(0, 900)"); pg.wait_for_timeout(300); shot(pg, "pac-form-2")
        pg.click(".ot-tabs [data-t='old']"); pg.wait_for_timeout(800); shot(pg, "pac-old")
        pg.click("[data-pac]"); pg.wait_for_timeout(1200); shot(pg, "pac-view"); pg.keyboard.press("Escape")
        go(f"ot/surgery.html?id={ids['emergency']}#anaes", "anaes-emergency", 2000)
        go("ot/worklist.html?view=recovery", "recovery-list")
    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
