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
        go("front-office/abha-queue.html", "01-queue", 3000)
        pg.click(f"[data-det='{ids['fresh']}']"); pg.wait_for_timeout(600); shot(pg, "02-details-qr")
        pg.keyboard.press("Escape")
        go(f"front-office/patient-registration.html?share={ids['share2']}", "03-register-from-details", 3500)
        pg.evaluate("window.scrollTo(0, document.body.scrollHeight / 2)"); pg.wait_for_timeout(400); shot(pg, "04-register-lower")
        ph = b.new_page(viewport={"width": 390, "height": 844}, device_scale_factor=1)
        ph.on("pageerror", lambda e: errors.append("phone: " + str(e)))
        for n, path in [("05-phone-share", "abha-share.html"), ("06-phone-details", f"abha-details.html?k={ids['freshKey']}")]:
            ph.goto(f"{BASE}/{path}"); ph.wait_for_timeout(1500); shot(ph, n)
        ph.evaluate("window.scrollTo(0, 900)"); ph.wait_for_timeout(300); shot(ph, "07-phone-details-2")
        ph.evaluate("window.scrollTo(0, 1900)"); ph.wait_for_timeout(300); shot(ph, "08-phone-details-3")
        ph.click("#go"); ph.wait_for_timeout(800); shot(ph, "09-phone-errors")
        ph.goto(f"{BASE}/abha-details.html?k={ids['key']}"); ph.wait_for_timeout(1500); shot(ph, "10-phone-filled")

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
