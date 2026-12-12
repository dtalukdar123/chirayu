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

    def chart():
        pg.goto(f"{BASE}/nursing/chart.html?admissionId={ids['aid']}#mar")
        pg.wait_for_timeout(2500)
        shot(pg, "1-chart-medicines")
        pg.locator("[data-do=med]").first.click()
        pg.wait_for_selector(".gd-tbl")
        pg.wait_for_timeout(800)
        pg.fill("#g-rows tr:first-child [data-k=item]", "panto")
        pg.wait_for_selector(".emr-ta:not([hidden]) .pp-hit")
        pg.click(".emr-ta:not([hidden]) .pp-hit")
        pg.wait_for_timeout(400)
        pg.fill("#g-rows tr:first-child [data-k=dose]", "1 tab")
        pg.select_option("#g-rows tr:first-child [data-k=routeCode]", "ORAL")
        pg.select_option("#g-rows tr:first-child [data-k=frequencyCode]", "BD")
        pg.fill("#g-rows tr:first-child [data-k=days]", "5")
        pg.wait_for_timeout(300)
        rows = pg.locator("#g-rows tr:not(.gd-more)")
        rows.nth(1).locator("[data-k=item]").fill("cannula")
        pg.wait_for_selector(".emr-ta:not([hidden]) .pp-hit")
        pg.click(".emr-ta:not([hidden]) .pp-hit")
        pg.wait_for_timeout(500)
        shot(pg, "2-medicine-grid")
        pg.click("dialog .modal-foot [data-v=save]")
        pg.wait_for_timeout(2000)
        shot(pg, "3-after-order")

    def services():
        pg.goto(f"{BASE}/nursing/chart.html?admissionId={ids['aid2']}#orders")
        pg.reload()
        pg.wait_for_timeout(2500)
        pg.locator("[data-do=test]").first.click()
        pg.wait_for_selector(".gd-tbl")
        pg.fill("#g-rows tr:first-child [data-k=serviceId]", "blood count")
        pg.wait_for_selector(".emr-ta:not([hidden]) .pp-hit")
        pg.click(".emr-ta:not([hidden]) .pp-hit")
        pg.wait_for_timeout(800)
        pg.fill("#g-rows tr:first-child [data-k=qty]", "2")
        pg.wait_for_timeout(300)
        shot(pg, "4-service-grid")
        pg.keyboard.press("Escape")

    def pharmacy():
        pg.goto(f"{BASE}/scm/ip-issue.html?m=pharmacy")
        pg.wait_for_timeout(2000)
        pg.click("#list .ii-item")
        pg.wait_for_timeout(1500)
        shot(pg, "5-ip-issue")

    def cash():
        pg.goto(f"{BASE}/scm/ip-issue.html?m=pharmacy")
        pg.wait_for_timeout(1500)
        pg.select_option("#f-status", "issued")
        pg.wait_for_timeout(1500)
        shot(pg, "6-ip-issue-issued")

    def payer():
        pg.goto(f"{BASE}/admin/payer-types.html")
        pg.wait_for_timeout(1500)
        pg.locator("#rows button").first.click()
        pg.wait_for_timeout(800)
        shot(pg, "7-payer-type")
        pg.keyboard.press("Escape")

    def account():
        pg.goto(f"{BASE}/billing/ip-bill.html#a={ids['aid']}")
        pg.wait_for_timeout(2500)
        shot(pg, "8-ip-account")

    def items():
        pg.goto(f"{BASE}/admin/items.html")
        pg.wait_for_timeout(2000)
        pg.click("[data-tool=excel]")
        pg.click("[data-tool=import]")
        pg.wait_for_timeout(500)
        pg.set_input_files("#imp-file", ".github/ci/items-sample.csv")
        pg.wait_for_timeout(1200)
        pg.click("dialog .modal-foot [data-v=check]")
        pg.wait_for_selector(".imp-counts", timeout=120000)
        pg.wait_for_timeout(500)
        shot(pg, "9-item-import-check")
        pg.click("#imp-tpl")
        pg.wait_for_timeout(600)
        shot(pg, "10-template-choice")

    for n, f in [("items", items), ("chart", chart), ("services", services), ("pharmacy", pharmacy), ("cash", cash), ("payer", payer), ("account", account)]:
        step(n, f)
    b.close()

print("page errors:" if errors else "no page errors", *errors, sep="\n  ")
