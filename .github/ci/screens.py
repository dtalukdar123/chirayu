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

    def worklist():
        pg.goto(f"{BASE}/radiology/worklist.html?status=ALL")
        pg.wait_for_timeout(2500)
        shot(pg, "1-worklist")
        pg.locator(f"[data-id='{ids['sid']}']").first.click()
        pg.wait_for_timeout(1500)
        shot(pg, "2-verified-report")

    def editor():
        pg.goto(f"{BASE}/radiology/worklist.html?status=DONE&id={ids['draft']}")
        pg.wait_for_timeout(2500)
        shot(pg, "3-report-editor")
        pg.select_option("#r-tpl", index=1)
        pg.wait_for_timeout(600)
        shot(pg, "4-template-filled")

    def ward():
        pg.goto(f"{BASE}/radiology/worklist.html?status=CRIT&id={ids['wid']}")
        pg.wait_for_timeout(2500)
        shot(pg, "5-critical-ward")

    def setup():
        pg.goto(f"{BASE}/radiology/setup.html")
        pg.wait_for_timeout(2000)
        shot(pg, "6-setup-tests")
        pg.click("#tab-tpl")
        pg.locator("#tp-list .doc-item").first.click()
        pg.wait_for_timeout(600)
        shot(pg, "7-setup-templates")

    def home():
        pg.goto(f"{BASE}/index.html?module=radiology")
        pg.wait_for_timeout(2000)
        shot(pg, "8-module")

    for n, f in [("worklist", worklist), ("editor", editor), ("ward", ward), ("setup", setup), ("home", home)]:
        step(n, f)
    b.close()

print("page errors:", errors if errors else "none")
