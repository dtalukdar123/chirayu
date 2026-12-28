"""CI only: screenshots of the change-107 CRM screens against the running API (see db-test.yml)."""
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
    pg.wait_for_timeout(1200)
    shot(pg, "login")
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
        go("index.html", "home")
        go("crm/leads.html", "board")
        pg.click(f".crm-lc[data-id='{ids['lead']}']"); pg.wait_for_timeout(1500); shot(pg, "lead-card")
        pg.click("[data-a='log']"); pg.wait_for_timeout(800); shot(pg, "log-contact"); pg.keyboard.press("Escape"); pg.wait_for_timeout(400)
        pg.click("[data-a='book']"); pg.wait_for_timeout(800)
        pg.select_option("[name='doctorId']", index=1); pg.wait_for_timeout(1500); shot(pg, "book"); pg.keyboard.press("Escape"); pg.wait_for_timeout(400)
        pg.keyboard.press("Escape"); pg.wait_for_timeout(400)
        pg.click("#v-list"); pg.wait_for_timeout(1500); shot(pg, "list")
        pg.click("#new"); pg.wait_for_timeout(800); shot(pg, "new-lead"); pg.keyboard.press("Escape")
        go("crm/followups.html?kind=lead&scope=all", "followups")
        pg.click("[data-w='all']"); pg.wait_for_timeout(1200); shot(pg, "followups-all")
        go("crm/followups.html?kind=patient", "reminders")
        pg.click("[data-w='done']"); pg.wait_for_timeout(1200); shot(pg, "reminders-done")
        pg.click("[data-w='all']"); pg.wait_for_timeout(800); pg.click("#add"); pg.wait_for_timeout(800); shot(pg, "add-reminder"); pg.keyboard.press("Escape")
        go("crm/campaigns.html", "campaigns")
        pg.click("tr[data-id] >> nth=0"); pg.wait_for_timeout(800); shot(pg, "campaign-edit"); pg.keyboard.press("Escape")
        go("crm/dashboard.html", "dashboard", 3500)
        go("index.html?module=crm", "module", 2500)
        pg.set_viewport_size({"width": 390, "height": 844})
        go("crm/leads.html", "phone-board")
    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
