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
        go("index.html", "0-home", 2500)
        go("hr/requisitions.html", "1-mrf-form", 2000)
        pg.locator("[data-t=NEW]").click(); pg.locator("#m-level [data-v=JUNIOR]").click(); pg.locator("#m-med [data-v=false]").click(); pg.wait_for_timeout(1200); shot(pg, "1b-mrf-new")
        pg.locator("[data-t=REPLACEMENT]").click(); pg.locator("#m-med [data-v=true]").click(); pg.wait_for_timeout(1200); shot(pg, "1c-mrf-replacement")
        go(f"hr/requisitions.html?tab=mine&status=&id={ids['rq']}", "1d-mrf-mine", 2500)
        go(f"hr/mrf-approvals.html?id={ids['rq2']}", "1e-mrf-approvals", 2500)
        go(f"hr/mrf-register.html?id={ids['rq']}", "1f-mrf-register", 2500)
        go("hr/mrf-matrix.html", "1g-mrf-matrix", 2500)
        pg.locator("#t-go").click(); pg.wait_for_timeout(1000); shot(pg, "1h-mrf-try")
        go("hr/review.html", "1i-review", 2500)
        pg.locator(".rv-n.l1").nth(1).click(); pg.wait_for_timeout(1500); shot(pg, "1j-review-type")
        go(f"hr/review-one.html?id={ids['app3']}", "1k-review-one", 3500)
        go("hr/review-scopes.html", "1l-review-scopes", 2000)
        go("hr/cbt-exams.html", "c1-cbt-exams", 2500)
        pg.locator(f".ce-it[data-id='{ids['exam']}']").click(); pg.wait_for_timeout(1500); shot(pg, "c1b-cbt-exam")
        for t in ["blueprint", "questions", "preview"]:
            pg.locator(f"#tabs input[value={t}]").check(force=True); pg.wait_for_timeout(1500); shot(pg, "c1c-cbt-exam-" + t)
        go("hr/cbt-mapping.html", "c2-cbt-mapping", 2500)
        go("hr/cbt-examday.html", "c3-cbt-day-calls", 2500)
        go("hr/cbt-examday.html?tab=links", "c3b-cbt-day-links", 2500)
        go("hr/cbt-examday.html?tab=locks", "c3c-cbt-day-locks", 2500)
        go("hr/cbt-monitor.html", "c4-cbt-monitor", 2500)
        go("hr/cbt-results.html", "c5-cbt-results", 2500)
        pg.locator("input[name=tab][value=qs]").check(); pg.wait_for_timeout(800); shot(pg, "c5b-cbt-questions")
        go(f"hr/cbt-results.html?sheet={ids['attempt']}", "c5c-cbt-sheet", 3000)
        go("hr/cbt-psych.html", "c6-cbt-psych", 2500)
        pg.locator("#st").select_option(""); pg.wait_for_timeout(500); pg.locator("tr.r").first.click(); pg.wait_for_timeout(1500); shot(pg, "c6b-cbt-psych-one")
        go(f"hr/review-one.html?id={ids['app']}", "c7-review-cbt-card", 3500)
        go(f"exam.html?t={ids['cbt']}", "c8-exam-instructions", 2500)
        pg.locator("#ok").check(); pg.locator("#start").click(); pg.wait_for_timeout(2500); shot(pg, "c8b-exam-paper")
        pg.locator(".opt, [data-opt]").first.click(); pg.wait_for_timeout(500); pg.locator("#next").click(); pg.wait_for_timeout(800); shot(pg, "c8c-exam-answered")
        go("exam.html?exam=NURSE-L2", "c9-exam-checkin", 2500)
        go("hr/openings.html?status=", "2-openings", 2500)
        pg.locator("input[name=f-st][value='']").check(); pg.wait_for_timeout(1200); shot(pg, "2b-openings-all")
        go(f"hr/candidates.html?opening={ids['op2']}", "3-candidates", 2500)
        go("hr/candidates.html?view=DONE", "4-done", 2000)
        go(f"hr/candidates.html?view=DONE&id={ids['app']}", "5-candidate-window", 3000)
        for t in ["interviews", "offer", "docs", "log"]:
            pg.locator(f"[data-tab={t}]").click(); pg.wait_for_timeout(500); shot(pg, "6-tab-" + t)
        go("hr/interviews.html", "7-interviews", 2000)
        pg.locator("input[name=f-who][value=all]").check(); pg.wait_for_timeout(1200); shot(pg, "7b-all-interviews")
        go("hr/joining.html", "8-joining", 2500)
        go("careers.html", "9-careers", 2500)
        pg.locator("[data-code]").first.click(); pg.wait_for_timeout(500); shot(pg, "9b-apply")
        go(f"candidate.html?k={ids['key']}", "10-candidate-page", 2500)

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
