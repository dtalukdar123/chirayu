"""CI only: screenshots of the change-094 screens against the running API (see db-test.yml)."""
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
        go("admin/registration-setup.html", "01-reg-setup")
        go("front-office/patient-registration.html?uhid=" + ids["A"], "02-edit-a", 3500)
        pg.evaluate("document.querySelector('#perm-same').scrollIntoView({block:'start'})"); pg.wait_for_timeout(400); shot(pg, "03-edit-a-address")
        pg.evaluate("document.querySelector('#ref-rows').scrollIntoView({block:'center'})"); pg.wait_for_timeout(400); shot(pg, "04-edit-a-referrals")
        go("front-office/patient-registration.html?uhid=" + ids["C"], "05-edit-c", 3500)
        pg.evaluate("document.querySelector('#letter-box').scrollIntoView({block:'start'})"); pg.wait_for_timeout(400); shot(pg, "06-edit-c-letter")
        go("front-office/op-bill.html?uhid=" + ids["C"], "07-opbill-letter", 3500)
        # a new patient: register and bill on one screen
        go("front-office/patient-registration.html", "08-new", 3000)
        pg.fill("#firstName", "Meena"); pg.fill("#lastName", "Kumari")
        pg.click("#gender-seg label:has-text('Female')")
        pg.fill("#age", "64"); pg.fill("#mobile", "9876501234")
        pg.fill("#addr1", "5 Tonk Road"); pg.fill("#city", "Jaipur")
        pg.wait_for_timeout(300); shot(pg, "09-new-senior")
        pg.click("#save-bill")
        pg.wait_for_timeout(1500)
        if pg.locator("dialog[open]").count():
            shot(pg, "10-dialog")
            btns = pg.locator("dialog[open] .btn-primary")
            if btns.count(): btns.last.click()
        pg.wait_for_timeout(5000)
        shot(pg, "11-done-billing")
        pg.evaluate("document.querySelector('#done-billing').scrollIntoView({block:'start'})"); pg.wait_for_timeout(600); shot(pg, "12-billing-frame")
        fr = pg.frame_locator("#bill-frame")
        fr.locator("#add-q").fill("CBC"); pg.wait_for_timeout(600); fr.locator("#add-q").press("Enter"); pg.wait_for_timeout(1500)
        shot(pg, "13-billing-lines")
        fr.locator("#btn-save-only").click(); pg.wait_for_timeout(2500)
        shot(pg, "14-bill-saved-dialog")
        fr.locator("dialog[open] .btn-primary").last.click(); pg.wait_for_timeout(1500)
        pg.evaluate("window.scrollTo(0,0)"); pg.wait_for_timeout(300)
        shot(pg, "15-done-with-bill")
        print("billed:", pg.locator("#done-billed").inner_text(), flush=True)

    step("pages", pages)
    b.close()
print("page errors:", errors if errors else "none", flush=True)
