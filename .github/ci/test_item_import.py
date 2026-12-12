"""CI only: item master import from the converted medicines sheet."""
import csv, json, os, sys, time, urllib.request, urllib.error
BASE = "http://localhost:5080"
FAILS = []
def call(method, path, body=None, token=None, expect=200):
    req = urllib.request.Request(BASE + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=600) as r: code, data = r.status, r.read()
    except urllib.error.HTTPError as e: code, data = e.code, e.read()
    if code != expect: raise SystemExit(f"{method} {path} -> {code}: {data[:800]!r}")
    return json.loads(data) if data else None
def check(n, ok, d=""):
    print(("PASS " if ok else "FAIL ") + n + ("" if ok else "  " + str(d)[:600])); 
    if not ok: FAILS.append(n)
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
rows = list(csv.DictReader(open(".github/ci/items-sample.csv", encoding="utf-8-sig")))
def run(rs, dry, first=2):
    return call("POST", "/api/scm/items/import", {"dryRun": dry, "firstRow": first, "rows": rs}, tok)
t = time.time(); r = run(rows[:2000], True); dt = time.time() - t
check(f"dry run 2000 rows ({dt:.1f}s): all to add", r["added"] == 2000 and r["failed"] == 0, [x for x in r["rows"] if x["result"] == "refused"][:5])
tot = 0; t = time.time()
for i in range(0, len(rows), 2000):
    r = run(rows[i:i + 2000], False, i + 2); tot += r["added"]
    if r["failed"]: print("refused:", [x for x in r["rows"] if x["result"] == "refused"][:5])
check(f"import {len(rows)} rows in {time.time() - t:.1f}s", tot == len(rows), tot)
one = call("GET", "/api/scm/items?q=Augmentin%20625&limit=5", token=tok)
check("item searchable", any(x["name"] == "Augmentin 625 Duo Tablet" for x in one), one)
it = call("GET", f"/api/scm/items/one?id={[x for x in one if x['name'] == 'Augmentin 625 Duo Tablet'][0]['id']}", token=tok)
check("item fields: strip of 10 tab, GST 5, HSN 3004, group path, generic, manufacturer",
      it["purchaseUom"] == "STRIP" and it["packSize"] == 10 and it["issueUom"] == "TAB" and it["gstPercent"] == 5 and it["hsnCode"] == "3004"
      and "Tablets" in (it["itemGroupPath"] or "") and it["genericId"] and it["manufacturerName"] and it["manualCode"] == "AZ1", it)
# again: the same sheet updates instead of adding
r = run(rows[:500], True)
check("re-import: matched by old code, updates", r["updated"] == 500 and r["added"] == 0, (r["added"], r["updated"], r["failed"]))
ch = [dict(rows[0], code="", remarks="changed by CI", name="")]
ch[0] = {"manualCode": "AZ1", "remarks": "changed by CI", "ipDiscountPercent": "10"}
r = run(ch, False)
it2 = call("GET", f"/api/scm/items/one?id={it['id']}", token=tok)
check("partial update keeps other columns", it2["remarks"] == "changed by CI" and it2["ipDiscountPercent"] == 10 and it2["packSize"] == 10 and it2["name"] == it["name"], it2)
bad = run([{"name": "CI Bad", "category": "Nope", "itemGroup": "Pharmacy > Medicines", "purchaseUom": "XX", "issueUom": "TAB", "gstPercent": "5"},
           {"name": "Augmentin 625 Duo Tablet", "category": "Medicines", "itemGroup": "Pharmacy > Medicines", "purchaseUom": "STRIP", "issueUom": "TAB", "packSize": "10", "gstPercent": "5"},
           {"code": "ITM999999", "name": "x"}], True)
check("refusals explained", bad["failed"] == 3 and "Category" in bad["rows"][0]["message"] and "already" in bad["rows"][1]["message"] and "No item has the code" in bad["rows"][2]["message"], bad["rows"])
sheet = call("GET", "/api/scm/items/sheet?limit=5000&after=0", token=tok)
check("sheet with data pages", len(sheet) == 5000 and sheet[0]["code"].startswith("ITM") and " > " in (sheet[-1]["itemGroup"] or ""), sheet[:2])
print(f"\n{len(FAILS)} failed" if FAILS else "\nall passed"); sys.exit(1 if FAILS else 0)
