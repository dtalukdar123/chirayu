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
        go(f"framework/layout-designer.html?id={ids['id']}", "1-designer", 3500)
        pg.locator('.it[data-id="e"]').click(); pg.wait_for_timeout(400)
        shot(pg, "2-field-selected")
        pg.locator('[data-bl="groupFooter.0"]').click(); pg.wait_for_timeout(300)
        shot(pg, "3-band")
        pg.click("#b-prev"); pg.wait_for_timeout(800)
        pg.fill("#pv-f", "2020-01-01"); pg.locator("dialog[open] button:has-text('Show')").click(); pg.wait_for_timeout(2500)
        shot(pg, "4-preview")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(400)
        pg.click("#b-data"); pg.wait_for_timeout(600); shot(pg, "5-data")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#b-list"); pg.wait_for_timeout(300); pg.click("#new"); pg.wait_for_timeout(500)
        pg.fill("#n-name", "CI new MIS list"); pg.select_option("#n-src", "op_bills")
        pg.locator("dialog[open] button:has-text('Create')").click(); pg.wait_for_timeout(800)
        shot(pg, "6-new-quick-list")
        go(f"framework/layout.html?code={ids['code']}&from=2020-01-01&run=1", "7-run", 3500)
        go("framework/layout.html", "8-library")

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
