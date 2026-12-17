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
        go("bloodbank/donors.html", "1-queue")
        go(f"bloodbank/donors.html?donor={ids['fresh']}", "2-donor")
        pg.click("#start"); pg.wait_for_timeout(800)
        pg.locator(".q").nth(3).locator(".y").click(); pg.locator(".q").nth(3).locator(".n").click()
        pg.locator(".q[data-q='TATTOO'] .y").click(); pg.wait_for_timeout(300)
        shot(pg, "3-questionnaire")
        pg.click("#q-allno"); pg.wait_for_timeout(300)
        pg.locator(".q[data-q='TATTOO'] .n").click()
        for c in pg.locator(".cs").all(): c.check()
        box = pg.locator("#sig").bounding_box()
        pg.mouse.move(box["x"] + 40, box["y"] + 90); pg.mouse.down()
        for i in range(12): pg.mouse.move(box["x"] + 40 + i * 30, box["y"] + 90 + (25 if i % 2 else -25))
        pg.mouse.up(); pg.wait_for_timeout(200)
        pg.locator("#q-verdict").scroll_into_view_if_needed(); shot(pg, "4-consent-signed")
        pg.click("#q-save"); pg.wait_for_timeout(1500)
        shot(pg, "5-saved-to-doctor")
        go(f"bloodbank/donors.html?donor={ids['exam']}", "6-exam")
        pg.fill("#x-weightKg", "68"); pg.fill("#x-hbGdl", "11.9"); pg.fill("#x-bpSys", "126"); pg.fill("#x-bpDia", "82"); pg.fill("#x-pulse", "78")
        pg.wait_for_timeout(300); pg.locator("#x-verdict").scroll_into_view_if_needed(); shot(pg, "7-exam-low-hb")
        go(f"bloodbank/donors.html?donor={ids['d8']}", "8-aftercare")
        go(f"bloodbank/donors.html?donor={ids['donor']}", "9-done")
        go("bloodbank/camps.html", "10-camps")
        go("bloodbank/setup.html?tab=questions", "11-questions")
        go(f"bloodbank/donations.html?id={ids['donation']}", "12-bag-released")
        go(f"bloodbank/donations.html?id={ids['lab']}", "14-tti-repeats")
        go(f"bloodbank/donations.html?id={ids['resolved']}", "15-grouping-resolved")
        go(f"bloodbank/donations.html?show=INFORM&id={ids['reactive']}", "16-reactive-inform")
        go("bloodbank/qc.html", "17-qc")
        go(f"bloodbank/requests.html?id={ids['req']}", "18-request-op")
        go(f"bloodbank/requests.html?id={ids['ward']}", "19-request-ward")
        go(f"bloodbank/reactions.html?id={ids['reaction']}", "20-reaction")
        go(f"nursing/chart.html?admissionId={ids['aid']}#blood", "21-ward-blood", 3500)
        pg.click("[data-b='req']"); pg.wait_for_timeout(1200); shot(pg, "22-requisition")
        go("bloodbank/equipment.html", "23-equipment")
        pg.click(f".eq[data-id='{ids['fridge']}']"); pg.wait_for_timeout(1200); shot(pg, "24-fridge-chart")
        pg.keyboard.press("Escape"); pg.wait_for_timeout(300)
        pg.click(f"[data-log='{ids['fridge']}']"); pg.wait_for_timeout(400); pg.fill("#t-c", "7.2"); pg.wait_for_timeout(300); shot(pg, "25-log-out-of-range")
        pg.keyboard.press("Escape")
        go("bloodbank/supplies.html", "26-supplies")
        pg.click(f"tr[data-id='{ids['bag']}'] td >> nth=0"); pg.wait_for_timeout(1200); shot(pg, "27-bag-lots")
        go("bloodbank/recall.html?show=ALL", "28-recall")
        go("bloodbank/reports.html?kind=COLLECTION", "29-register")
        go("bloodbank/reports.html?kind=TEMP", "30-temp-register")
        go("bloodbank/reports.html?tab=month", "31-monthly", 2500)
        go(f"bloodbank/donations.html?id={ids['nb1']}", "32-bag-from-stock")
        go("index.html?module=bloodbank", "13-module")

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
