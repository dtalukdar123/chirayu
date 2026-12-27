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
        go("hr/leave.html", "01-my-leave", 3000)
        go("hr/leave.html?tab=all", "02-all-leave", 3000)
        go("hr/leave-rules.html", "03-holidays", 2500)
        pg.click("#tabs [data-k=types]"); pg.wait_for_timeout(800); shot(pg, "04-leave-types")
        pg.click("#tabs [data-k=rules]"); pg.wait_for_timeout(800); shot(pg, "05-rules")
        go(f"hr/roster.html?from={ids['W0']}&departmentId={ids['dep']}", "06-roster", 3500)
        pg.click("#tabs [data-k=shifts]"); pg.wait_for_timeout(800); shot(pg, "07-shifts")
        go(f"hr/attendance.html?date={ids['D1']}&departmentId={ids['dep']}", "08-attendance-day", 3500)
        go(f"hr/attendance.html?tab=month&month={ids['mon']}&departmentId={ids['dep']}", "09-muster", 3500)
        go("hr/attendance.html?tab=punches", "10-punches", 3000)
        go(f"hr/induction.html?employeeId={ids['E3']}", "11-induction", 3500)
        go("hr/probation.html", "12-probation", 2500)
        pg.click("#tabs [data-k=decided]"); pg.wait_for_timeout(1200); shot(pg, "13-probation-decided")
        go("hr/leave.html?tab=approve", "14-approve", 2500)

    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
