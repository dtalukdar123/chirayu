import csv, os, sys, json, base64
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
from playwright.sync_api import sync_playwright
adm = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]}); tok = adm["token"]
rows = list(csv.DictReader(open(".github/ci/items-sample.csv", encoding="utf-8-sig")))
for i in range(0, len(rows), 2000):
    r = call("POST", "/api/scm/items/import", {"dryRun": False, "firstRow": i + 2, "rows": rows[i:i + 2000]}, tok)
    print("import", r.get("added"), r.get("updated"), r.get("failed"))
print("groups:", sql("SELECT COUNT(*) FROM scm.ItemGroup"), "items no group:", sql("SELECT COUNT(*) FROM scm.Item WHERE ItemGroupId IS NULL"))
print("sample:", sql("SELECT TOP 1 CONCAT(Code,'|',Name,'|',ItemGroupId,'|',scm.fnItemGroupPath(ItemGroupId)) FROM scm.Item WHERE ManualCode = 'AZ1'"))
g = call("GET", "/api/scm/item-groups?all=1", token=tok)
print("item-groups api:", len(g), json.dumps(g[-3:])[:600])
it = [x for x in call("GET", "/api/scm/items?limit=5&q=AZ1", token=tok)][0]
one = call("GET", f"/api/scm/items/one?id={it['id']}", token=tok) if True else None
print("item one keys:", {k: one.get(k) for k in ["id", "name", "itemGroupId", "itemGroupPath", "categoryId"]})
errs = []
with sync_playwright() as p:
    b = p.chromium.launch(); pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errs.append(str(e))); pg.on("console", lambda m: errs.append("console " + m.text) if m.type == "error" else None)
    pg.goto("http://localhost:5080/login.html"); pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", adm)
    pg.goto(f"http://localhost:5080/admin/items.html?id={it['id']}"); pg.wait_for_timeout(3000)
    print("grp-path:", pg.inner_text("#grp-path") if pg.locator("#grp-path").count() else "none", "| name:", pg.input_value("#i-name"))
    print("groups in page:", pg.evaluate("() => typeof groups"))
    path = "/tmp/g.jpg"; pg.screenshot(path=path, type="jpeg", quality=55)
    d = base64.b64encode(open(path, "rb").read()).decode()
    for i in range(0, len(d), 1500): print(f"B64|grp|{i // 1500}|{d[i:i + 1500]}")
    b.close()
print("errors:", errs[:10])
