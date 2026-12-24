"""CI only: screenshots of the change-095 screens against the running API (see db-test.yml)."""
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
        go("pharmacy/rx-review.html?status=all&encounterId=" + str(ids["enc"]), "01-rx-review", 3500)
        go("pharmacy/op-sale.html?storeId=" + str(ids["ph"]) + "&uhid=" + ids["C"], "02-op-sale", 3500)
        pg.fill("#q", "Pantocid"); pg.wait_for_timeout(1500); shot(pg, "03-search")
        pg.keyboard.press("Enter"); pg.wait_for_timeout(1500)
        pg.fill("#lines tr input.q", "3"); pg.wait_for_timeout(1500); shot(pg, "04-lines")
        go("pharmacy/sales.html?id=" + str(ids["bill"]), "05-sales", 3500)
        go("pharmacy/sales.html?tab=h1", "06-h1", 3000)
        go("doctor/rx-queries.html", "07-doctor-queries", 2500)

    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
