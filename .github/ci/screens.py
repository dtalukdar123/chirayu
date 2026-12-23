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
        go(f"framework/layout-designer.html?id={ids['card']}", "1-card-design", 3500)
        pg.click("#b-prev"); pg.wait_for_timeout(600)
        pg.fill("#pv-ref", ids["uhid"]); pg.locator("dialog[open] button:has-text('Show')").click(); pg.wait_for_timeout(2500)
        shot(pg, "2-card-preview-with-photo")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#b-set"); pg.wait_for_timeout(500); shot(pg, "3-settings-print-button")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#b-list"); pg.wait_for_timeout(300); pg.click("#new"); pg.wait_for_timeout(500)
        pg.select_option("#n-src", "doc:OP_BILL"); pg.wait_for_timeout(200); pg.fill("#n-name", "CI bill A5")
        pg.locator("dialog[open] button:has-text('Create')").click(); pg.wait_for_timeout(800)
        shot(pg, "4-new-bill-starter")
        pg.click("#b-prev"); pg.wait_for_timeout(600); pg.locator("dialog[open] button:has-text('Show')").click(); pg.wait_for_timeout(1500)
        shot(pg, "5-bill-preview-sample")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click("#b-list"); pg.wait_for_timeout(300); pg.click("#new"); pg.wait_for_timeout(500)
        if pg.locator("dialog[open] button:has-text('Leave')").count(): pg.locator("dialog[open] button:has-text('Leave')").click(); pg.wait_for_timeout(500)
        pg.select_option("#n-src", "doc:PATIENT_STICKER"); pg.wait_for_timeout(200)
        pg.locator("dialog[open] button:has-text('Create')").click(); pg.wait_for_timeout(800)
        pg.click("#b-prev"); pg.wait_for_timeout(600); pg.fill("#pv-ref", ids["uhid"]); pg.locator("dialog[open] button:has-text('Show')").click(); pg.wait_for_timeout(1500)
        shot(pg, "6-sticker-preview")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        go(f"front-office/patient-search.html?q={ids['uhid']}", "7-search", 3000)
        # the print button prints the default design (with the photo) instead of the standard card
        res = pg.evaluate("""async () => { const r = await HMIS.api.get('/api/patients/record?uhid=' + encodeURIComponent('%s'));
            HMIS.card.print(r); for (let i = 0; i < 30; i++) { await new Promise(x => setTimeout(x, 100));
              const ch = document.querySelector('dialog[open] [data-i="0"]'); if (ch) { window.__choice = [...document.querySelectorAll('dialog[open] [data-i]')].map(b => b.textContent); ch.click(); }
              const f = [...document.querySelectorAll('iframe')].find(x => x.contentDocument && x.contentDocument.querySelector('.lp'));
              if (f) return { choices: window.__choice, layout: true, photo: !!f.contentDocument.querySelector('.lp img[src^="data:image/png"]'), barcode: !!f.contentDocument.querySelector('.lp svg'), size: f.contentDocument.head.innerHTML.includes('85.6mm 54mm') }; }
            return { layout: false }; }""" % ids["uhid"])
        print("PRINTED", json.dumps(res), flush=True)

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
