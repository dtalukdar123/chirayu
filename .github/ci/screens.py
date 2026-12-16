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

    def live():
        pg.goto(f"{BASE}/lab/worklist.html?sampleId={ids['s3']}")
        pg.wait_for_selector("[data-p]")
        pg.wait_for_timeout(800)
        rows = pg.locator(".test:not(.locked) [data-p]")
        for i, v in enumerate(["8.4", "4.1", "31", "68", "20", "29.5", "16.8", "13200", "84", "10", "4", "1", "0", "120000"]):
            if i < rows.count(): rows.nth(i).fill(v)
        pg.wait_for_timeout(500)
        shot(pg, "1-worklist-live")
        pg.locator("[data-interp]").scroll_into_view_if_needed()
        shot(pg, "2-worklist-interp")
    step("live", live)
    def report():
        pg.evaluate("""async (id) => { const sh = await HMIS.api.get('/api/lab/report?labOrderId=' + id); const html = HMIS.lab.reportDocument(sh); document.open(); document.write(html); document.close(); }""", ids["lo1"])
        pg.wait_for_timeout(800)
        shot(pg, "3-report")
    step("report", report)
    def rules():
        pg.goto(f"{BASE}/lab/tests.html")
        pg.wait_for_timeout(2000)
        shot(pg, "4-test-rules")
        pg.click("#t-rules"); pg.wait_for_timeout(500)
        pg.locator("#list [data-id]").nth(1).click(); pg.wait_for_timeout(500)
        shot(pg, "5-rule")
        pg.click("#t-params"); pg.wait_for_timeout(500)
        pg.locator("#list [data-id]").first.click(); pg.wait_for_timeout(500)
        pg.locator("#n-l").scroll_into_view_if_needed()
        shot(pg, "6-param-notes")
    step("rules", rules)
    print("PAGE ERRORS", errors if errors else "none")
    b.close()
