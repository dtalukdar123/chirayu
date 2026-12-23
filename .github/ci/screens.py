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
        go("index.html?module=front-office", "f0-module", 2500)
        go("front-office/patient-merge.html", "f1-duplicates", 2500)
        go("front-office/patient-merge.html?tab=hist", "f1b-merge-history", 2500)
        go("front-office/patient-merge.html?tab=merge", "f1c-merge-pick", 1500)
        pg.locator("#pk-a input").fill(ids["k"]); pg.wait_for_timeout(1500); pg.keyboard.press("Enter"); pg.wait_for_timeout(800)
        pg.locator("#pk-b input").fill(ids["f"]); pg.wait_for_timeout(1500); pg.keyboard.press("Enter"); pg.wait_for_timeout(2000); shot(pg, "f1d-merge-compare")
        go(f"front-office/deceased.html?uhid={ids['k']}", "f2-deceased-record", 3000)
        go(f"front-office/deceased.html?uhid={ids['f']}", "f2b-deceased-form", 3000)
        go("front-office/deceased.html?tab=reg", "f2c-deceased-register", 2500)
        go(f"front-office/family.html?uhid={ids['k']}", "f3-family", 3000)
        go(f"front-office/patient-documents.html?uhid={ids['d']}", "f4-documents", 3000)
        pg.locator("details summary").first.click(); pg.wait_for_timeout(300); pg.locator(".pd-doc").first.click(); pg.wait_for_timeout(1500); shot(pg, "f4b-document-open")
        go("front-office/patient-documents.html?tab=reg", "f4c-document-register", 2500)
        pg.locator("#r-from").fill("2000-01-01"); pg.locator("#r-rem").check(); pg.wait_for_timeout(1200); shot(pg, "f4d-register-all")
        go(f"front-office/patient-search.html?uhid={ids['d']}", "f5-find-alias", 3500)
        go(f"front-office/patient-registration.html?familyOf={ids['f']}", "f6-register-family", 3500)

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
