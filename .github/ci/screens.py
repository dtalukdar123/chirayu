"""CI only: screenshots of the change-115 ICU screens against the running API (see db-test.yml)."""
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
        go("index.html?module=icu", "module")
        go("icu/board.html", "board", 2500)
        go(f"icu/flowsheet.html?admissionId={ids['admission']}&date={ids['day']}", "flowsheet", 2500)
        pg.click("#out thead button >> nth=-1"); pg.wait_for_timeout(900); shot(pg, "flow-form"); pg.keyboard.press("Escape")
        go(f"icu/scores.html?admissionId={ids['admission']}", "scores-sofa", 2500)
        pg.click("[data-k='NEWS2']"); pg.wait_for_timeout(800); shot(pg, "scores-news2")
        go("icu/flowsheet.html", "flow-pick")
    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
