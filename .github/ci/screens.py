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

    def add():
        pg.goto(f"{BASE}/asset/register.html")
        pg.wait_for_timeout(2000)
        pg.get_by_role("button", name="Add asset").first.click()
        pg.wait_for_selector("#e-nameSel")
        pg.wait_for_timeout(400)
        shot(pg, "1-add-empty")
        pg.select_option("#e-categoryId", label="Patient monitor")
        pg.wait_for_timeout(300)
        pg.locator("#e-nameSel").click()
        shot(pg, "2-names")
        pg.keyboard.press("Escape")
        pg.select_option("#e-nameSel", "__new")
        pg.wait_for_timeout(300)
        shot(pg, "3-new-name")
    step("add", add)
    def setup():
        pg.goto(f"{BASE}/asset/setup.html")
        pg.wait_for_timeout(1500)
        pg.click("[data-tab=names]")
        pg.wait_for_timeout(500)
        shot(pg, "4-setup-names")
    step("setup", setup)
    print("PAGE ERRORS", errors if errors else "none")
    b.close()
