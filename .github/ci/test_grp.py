import os, sys, json
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
from playwright.sync_api import sync_playwright
adm = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})
row = {"name": "Grpcheck 500 Tablet", "category": "Medicines", "itemGroup": "Pharmacy > Fresh group > Brand new", "purchaseUom": "STRIP", "packSize": "10",
       "issueUom": "TAB", "gstPercent": "5", "manualCode": "GC1"}
errs = []
with sync_playwright() as p:
    b = p.chromium.launch(); pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errs.append(str(e)))
    pg.goto("http://localhost:5080/login.html"); pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", adm)
    pg.goto("http://localhost:5080/admin/items.html"); pg.wait_for_timeout(2500)
    # the page is open; now an import (same tab) makes a new group
    r = pg.evaluate("row => HMIS.api.post('/api/scm/items/import', { dryRun: false, firstRow: 2, rows: [row] })", row)
    print("import:", json.dumps(r)[:200])
    pg.click("text=Find item"); pg.wait_for_timeout(500)
    pg.keyboard.type("Grpcheck"); pg.wait_for_timeout(1500); pg.keyboard.press("Enter"); pg.wait_for_timeout(2500)
    path = pg.inner_text("#grp-path"); print("grp-path:", path, "| name:", pg.input_value("#i-name"))
    check("group shows", "Brand new" in path, path)
    b.close()
check("no errors", not errs, errs)
if FAILS: sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
