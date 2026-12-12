"""CI only: item search speed on the full medicines file (246k items)."""
import csv, gzip, io, json, os, subprocess, sys, time, urllib.request, urllib.error
sys.path.insert(0, os.path.dirname(__file__))
from test_ip_pharmacy_lib import sql, call, check, FAILS  # noqa

tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
raw = urllib.request.urlopen("https://raw.githubusercontent.com/dtalukdar123/chirayu/data-import/item-master-medicines.csv.gz").read()
rows = list(csv.DictReader(io.StringIO(gzip.decompress(raw).decode("utf-8-sig"))))
print("rows", len(rows))
t0 = time.time()
for i in range(0, len(rows), 2000):
    r = call("POST", "/api/scm/items/import", {"dryRun": False, "firstRow": i + 2, "rows": rows[i:i + 2000]}, tok)
    if r.get("failed"):
        print("refused in chunk", i, [x for x in r["rows"] if x["result"] == "refused"][:3])
print("imported in", round(time.time() - t0), "s; items:", sql("SELECT COUNT(*) FROM scm.Item")[0])

# change 056 on a full table: drop and run it again
sql("DROP INDEX IX_ScmItem_SearchKey ON scm.Item; ALTER TABLE scm.Item DROP COLUMN SearchKey;")
t0 = time.time()
out = subprocess.run(["docker", "exec", "-i", "sql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-I", "-S", "localhost", "-U", "sa", "-P", os.environ["SA_PW"], "-d", "HMIS", "-b"],
                     stdin=open("database/056_item_search.sql"), capture_output=True, text=True)
check("056 on 246k items", out.returncode == 0 and "done" in out.stdout, out.stdout + out.stderr)
print("056 took", round(time.time() - t0, 1), "s")


def timed(path):
    best = 9e9
    for _ in range(3):
        s = time.time(); r = call("GET", path, token=tok); best = min(best, time.time() - s)
    return r, round(best * 1000)


for q, want in [("", None), ("dolo", "Dolo"), ("dolo 650", "Dolo 650 Tablet"), ("paracetamol", None), ("a", None), ("ITM056606", None), ("AZ1798", None),
                ("micro labs", None), ("650", None), ("zzqqxx", None)]:
    r, ms = timed("/api/scm/items?limit=150&q=" + urllib.parse.quote(q))
    names = [x["name"] for x in r]
    print(f"items q={q!r}: {len(r)} rows in {ms} ms; first: {names[:3]}")
    check(f"items q={q!r} under 400 ms", ms < 400, ms)
    if want:
        check(f"items q={q!r} first starts with {want}", names and names[0].startswith(want), names[:3])
r, _ = timed("/api/scm/items?limit=150&q=ITM056606")
check("exact code", len(r) == 1 and r[0]["code"] == "ITM056606", r[:1])
r, _ = timed("/api/scm/items?limit=150&q=AZ1798")
check("old code first", r and r[0]["manualCode"] == "AZ1798", r[:1])
r, _ = timed("/api/scm/items?limit=150&q=paracetamol")
check("generic match", r and all("paracetamol" in ((x["genericName"] or "") + x["name"]).lower() for x in r), [x["name"] for x in r[:5]])
grp = sql("SELECT GroupId FROM scm.ItemGroup WHERE Name = 'Syrups and suspensions'")[0]
r, ms = timed(f"/api/scm/items?limit=150&groupId={grp}&q=dolo")
print("group syrups dolo", len(r), ms, [x["name"] for x in r[:3]])
check("group filter", r and all("Syrups" in x["itemGroupPath"] for x in r), [x["itemGroupPath"] for x in r[:3]])
store = sql("SELECT TOP 1 StoreId FROM scm.Store WHERE IsSaleCounter = 1 AND IsActive = 1")[0]
for q in ["dolo", "para", "amox", "cannula"]:
    r, ms = timed(f"/api/nursing/pharmacy/items?storeId={store}&q={q}")
    print(f"ward q={q}: {len(r)} in {ms} ms; {[x['name'] for x in r[:3]]}")
    check(f"ward q={q} under 400 ms", ms < 400, ms)
r, ms = timed("/api/scm/manufacturers?limit=50")
print("manufacturers", ms)
if FAILS:
    sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
