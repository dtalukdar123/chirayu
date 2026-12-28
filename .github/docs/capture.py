"""Docs only: a screenshot of every screen in the menu, signed in as the administrator, plus a few screens part way through a task."""
import json, os, re, urllib.request
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
OUT = "/tmp/shots"
os.makedirs(OUT, exist_ok=True)
req = urllib.request.Request(BASE + "/api/auth/login", method="POST", headers={"Content-Type": "application/json"},
                             data=json.dumps({"username": "admin", "password": os.environ["ADMIN_PW"]}).encode())
session = json.loads(urllib.request.urlopen(req).read())
pages = json.load(open(".github/docs/pages.json"))
manifest = []
slug = lambda s: re.sub(r"[^a-z0-9]+", "-", s.lower()).strip("-")[:50]

with sync_playwright() as p:
    b = p.chromium.launch()
    pg = b.new_page(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    errs = []
    pg.on("pageerror", lambda e: errs.append(str(e)))
    pg.goto(BASE + "/login.html")
    pg.wait_for_timeout(800)
    pg.screenshot(path=f"{OUT}/000-login.jpg", type="jpeg", quality=82)
    manifest.append({"file": "000-login.jpg", "module": "start", "name": "Sign in", "path": "login.html"})
    pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", session)

    def snap(name, module, path, wait=2600, before=None):
        errs.clear()
        f = f"{len(manifest):03d}-{module}-{slug(name)}.jpg"
        try:
            pg.goto(f"{BASE}/{path}")
            pg.wait_for_timeout(wait)
            if before:
                before()
                pg.wait_for_timeout(1500)
            pg.screenshot(path=f"{OUT}/{f}", type="jpeg", quality=82)
            manifest.append({"file": f, "module": module, "name": name, "path": path, "errors": errs[:3]})
            print("shot", f, flush=True)
        except Exception as e:
            print("fail", name, e, flush=True)
            manifest.append({"file": None, "module": module, "name": name, "path": path, "errors": [str(e)[:300]]})
        try: pg.keyboard.press("Escape")
        except Exception: pass

    snap("Home", "start", "index.html", 3000)
    seen = set()
    for mod, name, path in pages:
        if (mod, path) in seen: continue
        seen.add((mod, path))
        snap(name, mod, path, 4000 if any(k in path for k in ("dashboard", "census", "revenue", "analytics")) else 2600)

    def click_first(sel):
        def f():
            pg.click(sel, timeout=4000)
        return f
    # part way through a task
    extra = [
        ("Patient found", "front-office", "front-office/patient-search.html", click_first("tbody tr >> nth=0")),
        ("Appointment booking: a doctor chosen", "front-office", "front-office/appointments.html", click_first(".doc-card, [data-doctor], tbody tr >> nth=0")),
        ("OP bill for a patient", "front-office", "front-office/bills.html", click_first("tbody tr >> nth=0")),
        ("Admitted patient opened", "adt", "ipd/admit.html?m=adt#list", click_first("tbody tr >> nth=0")),
        ("IP bill opened", "billing", "billing/ip-bill.html?m=billing", click_first("tbody tr >> nth=0")),
        ("Lab worklist: a sample opened", "lab", "lab/worklist.html", click_first("tbody tr >> nth=0")),
        ("Imaging: a study opened", "radiology", "radiology/worklist.html", click_first("tbody tr >> nth=0")),
        ("Nursing station: a patient opened", "nursing", "nursing/station.html", click_first(".bed-card, [data-adm], tbody tr >> nth=0")),
        ("Doctor worklist: a visit opened", "physician", "doctor/worklist.html", click_first("tbody tr >> nth=0, .wl-row >> nth=0")),
        ("Discharge summary opened", "physician", "doctor/discharge-list.html", click_first("tbody tr >> nth=0")),
        ("Purchase order opened", "inventory", "scm/purchase-orders.html", click_first("tbody tr >> nth=0")),
        ("GRN opened", "inventory", "scm/grn.html", click_first("tbody tr >> nth=0")),
        ("Indent opened", "inventory", "scm/indents.html", click_first("tbody tr >> nth=0")),
        ("Sale opened", "pharmacy", "pharmacy/sales.html", click_first("tbody tr >> nth=0")),
        ("Donor opened", "bloodbank", "bloodbank/donors.html", click_first("tbody tr >> nth=0")),
        ("Blood request opened", "bloodbank", "bloodbank/requests.html", click_first("tbody tr >> nth=0")),
        ("Asset opened", "assets", "asset/register.html", click_first("tbody tr >> nth=0")),
        ("Complaint opened", "maint", "maint/queue.html", click_first("tbody tr >> nth=0")),
        ("Candidate opened", "hrms", "hr/candidates.html", click_first("tbody tr >> nth=0")),
        ("MRF opened", "hrms", "hr/requisitions.html", click_first("tbody tr >> nth=0")),
        ("Employee salary opened", "hrms", "hr/salary.html", click_first("tbody tr >> nth=0")),
        ("Payroll payslip opened", "hrms", "hr/payroll.html", click_first("tbody tr >> nth=0")),
        ("Exit opened", "hrms", "hr/separations.html?tab=relieved", click_first("tbody tr button >> nth=0")),
        ("Structure opened", "hrms", "hr/salary.html?tab=structs", click_first("tbody tr >> nth=0")),
    ]
    for name, mod, path, fn in extra:
        snap(name, mod, path, 2600, fn)
    b.close()
json.dump(manifest, open(f"{OUT}/manifest.json", "w"), indent=1)
print("shots:", sum(1 for m in manifest if m["file"]), "of", len(manifest))
