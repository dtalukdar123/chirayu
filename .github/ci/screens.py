"""CI only: screenshots of the change-097 screens against the running API (see db-test.yml)."""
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
        go("hr/salary.html", "01-salaries", 3000)
        pg.click("#body tbody tr >> nth=0"); pg.wait_for_timeout(1500); shot(pg, "02-salary-detail")
        pg.click("#sal"); pg.wait_for_timeout(800); shot(pg, "03-salary-dialog"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#tabs [data-k=heads]"); pg.wait_for_timeout(800); shot(pg, "04-heads")
        pg.click("#tabs [data-k=rules]"); pg.wait_for_timeout(800); shot(pg, "05-rules")
        go(f"hr/payroll.html?month={ids['PM']}", "06-payroll", 3500)
        pg.click("#body tbody tr >> nth=1"); pg.wait_for_timeout(1500); shot(pg, "07-slip-dialog"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        go("hr/payslips.html", "08-my-payslips", 3500)
        go("hr/statutory.html", "09-pf", 3000)
        pg.click("#tabs [data-k=esi]"); pg.wait_for_timeout(600); shot(pg, "10-esi")
        go("hr/loans.html?", "11-loans", 2500)
        pg.click("#tabs [data-k=CLOSED]"); pg.wait_for_timeout(1000); shot(pg, "12-loans-closed")
        go("hr/reimbursements.html?tab=all", "13-claims", 3000)

    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
