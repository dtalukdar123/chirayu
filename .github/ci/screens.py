"""CI only: screenshots of the change-112 CRM feedback screens against the running API (see db-test.yml)."""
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
        go("index.html?module=crm", "module")
        go("crm/feedback.html", "to-collect")
        pg.click(f"[data-take='OP'][data-id='{ids['visit']}']"); pg.wait_for_timeout(1200)
        pg.locator(".fb-nps button[data-v='9']").click(); pg.locator(".fb-stars").first.locator("button[data-v='4']").click(); pg.wait_for_timeout(300); shot(pg, "take-feedback")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click(f"[data-link='OP'][data-id='{ids['visit']}']"); pg.wait_for_timeout(1000); shot(pg, "send-link"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        go("crm/feedback.html?view=got", "received")
        pg.click(f"tr[data-id='{ids['feedback']}']"); pg.wait_for_timeout(1000); shot(pg, "feedback-one"); pg.keyboard.press("Escape")
        go("crm/grievances.html?view=all", "grievances")
        pg.click(f"tr[data-id='{ids['grievance']}']"); pg.wait_for_timeout(1200); shot(pg, "grievance")
        pg.click("[data-act='edit']"); pg.wait_for_timeout(800); shot(pg, "grievance-edit"); pg.keyboard.press("Escape"); pg.wait_for_timeout(300); pg.keyboard.press("Escape")
        pg.click("#add"); pg.wait_for_timeout(1000); shot(pg, "grievance-new"); pg.keyboard.press("Escape")
        go("crm/feedback-dashboard.html", "dashboard", 3500)
        go("crm/feedback-questions.html", "questions")
        pg.click("tr[data-id]"); pg.wait_for_timeout(700); shot(pg, "question-edit"); pg.keyboard.press("Escape")
        pg.set_viewport_size({"width": 390, "height": 844})
        go("feedback.html?t=" + ids["token"], "public-form")
        pg.locator(".nps button[data-v='4']").click(); pg.locator(".stars").first.locator("button[data-v='2']").click(); pg.wait_for_timeout(300); shot(pg, "public-filled")
        pg.click("#send"); pg.wait_for_timeout(1500); shot(pg, "public-done")
        go("feedback.html?t=" + ids["token"], "public-used")
    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
