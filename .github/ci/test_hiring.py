"""CI only: change 096 store movements against a fresh database (see db-test.yml)."""
import json, os, subprocess, sys, urllib.request, urllib.error

BASE = "http://localhost:5080"
FAILS = []


def sql(q):
    out = subprocess.run(["docker", "exec", "sql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-I", "-S", "localhost", "-U", "sa", "-P", os.environ["SA_PW"],
                          "-d", "HMIS", "-h", "-1", "-W", "-b", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if out.returncode:
        raise SystemExit("SQL failed: " + q + "\n" + out.stdout + out.stderr)
    return [l for l in out.stdout.splitlines() if l.strip()]


def call(method, path, body=None, token=None, expect=200):
    req = urllib.request.Request(BASE + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req) as r:
            code, data = r.status, r.read()
    except urllib.error.HTTPError as e:
        code, data = e.code, e.read()
    j = json.loads(data) if data else None
    if code != expect:
        raise SystemExit(f"{method} {path} -> {code} (expected {expect}): {data[:600]!r}")
    return j


def check(name, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  " + str(detail)))
    if not ok:
        FAILS.append(name)


tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
uhid = sql("SELECT TOP 1 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 WHERE pp.PayerType = 'CASH' ORDER BY p.PatientId")[0]
uhid2 = sql("SELECT Uhid FROM pat.Patient WHERE Uhid <> '" + uhid + "' AND PatientId IN (SELECT PatientId FROM pat.PatientPayer WHERE IsDefault = 1 AND PayerType = 'CASH') ORDER BY PatientId OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY")[0]
import secrets, base64, datetime
today = datetime.date.today()
doc = int(sql("SELECT TOP 1 DoctorId FROM opd.Doctor ORDER BY DoctorId")[0])
fac = int(sql("SELECT FacilityId FROM pat.Patient WHERE Uhid = '" + uhid + "'")[0])
def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.upper(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]
P, Q, R = sql("SELECT TOP 3 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
ph = int(sql("SELECT TOP 1 StoreId FROM scm.StockBatch WHERE BatchNo = 'B-EARLY'")[0])
ward = int(sql("SELECT StoreId FROM scm.Store WHERE Code = 'ST900'")[0])
tab = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0001'")[0]); can = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0002'")[0])
sql(f"INSERT scm.StockBatch (StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty) VALUES ({ph}, {tab}, 'B-OLD', DATEADD(day, -1, CAST(GETDATE() AS date)), 9.00, 5.00, 50)")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CISK', N'CI store keeper', 'ci'), ('CIADJ', N'CI stock adjuster', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('scm.indent'), ('scm.issue'), ('scm.count'), ('scm.stock.view')) v(p) WHERE Code = 'CISK';"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('scm.count'), ('scm.adjust')) v(p) WHERE Code = 'CIADJ';")
wk = user("ciward", "CISK"); pk = user("cipstore", "CISK"); adj = user("ciadj", "CIADJ")
sql(f"INSERT scm.UserStore (UserId, StoreId) SELECT UserId, {ward} FROM sec.AppUser WHERE Username IN ('ciward', 'ciadj'); INSERT scm.UserStore (UserId, StoreId) SELECT UserId, {ph} FROM sec.AppUser WHERE Username = 'cipstore';")
def stock(store, item):
    return {r.split(':')[0]: float(r.split(':')[1]) for r in sql(f"SELECT CASE BatchNo WHEN '' THEN '-' ELSE BatchNo END + ':' + CAST(Qty AS varchar) FROM scm.StockBatch WHERE StoreId = {store} AND ItemId = {item}")}
check("permissions to store roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission rp JOIN sec.Role r ON r.RoleId = rp.RoleId WHERE r.Code = 'STORE_KEEPER' AND rp.PermissionCode IN ('scm.indent', 'scm.issue', 'scm.count')")[0]) == 3)

# ---- indent
items = call("GET", f"/api/scm/indent-items?fromStoreId={ward}&toStoreId={ph}&q=Pantocid", token=wk)
check("indent items show both stores' stock", items and items[0]["myStock"] == 0 and items[0]["theirStock"] == 104, items)
call("POST", "/api/scm/indents", {"fromStoreId": ward, "toStoreId": ph, "lines": [{"itemId": tab, "qty": 1}, {"itemId": tab, "qty": 2}]}, wk, expect=400)
call("POST", "/api/scm/indents", {"fromStoreId": ward, "toStoreId": ph, "lines": []}, wk, expect=400)
call("POST", "/api/scm/indents", {"fromStoreId": ph, "toStoreId": ward, "lines": [{"itemId": tab, "qty": 1}]}, wk, expect=409)
ind = call("POST", "/api/scm/indents", {"fromStoreId": ward, "toStoreId": ph, "priority": "URGENT", "lines": [{"itemId": tab, "qty": 10}, {"itemId": can, "qty": 5, "remarks": "for ICU"}]}, wk)
iid = ind["head"]["id"]
check("indent sent", ind["head"]["indentNo"].startswith("SIN/") and ind["head"]["status"] == "SUBMITTED" and len(ind["lines"]) == 2, ind["head"])
check("listed for the asking store", any(d["id"] == iid for d in call("GET", f"/api/scm/indents?storeId={ward}&side=raised", token=wk)))
check("listed to issue for the pharmacy", any(d["id"] == iid and d["priority"] == "URGENT" for d in call("GET", f"/api/scm/indents?storeId={ph}&side=issue", token=pk)))

# ---- issue
call("POST", f"/api/scm/indent/issue?id={iid}", {"lines": [{"lineNum": 1, "qty": 6}]}, wk, expect=409)
call("POST", f"/api/scm/indent/issue?id={iid}", {"lines": [{"lineNum": 1, "qty": 11}]}, pk, expect=400)
t1 = call("POST", f"/api/scm/indent/issue?id={iid}", {"lines": [{"lineNum": 1, "qty": 6}, {"lineNum": 2, "qty": 5}], "remarks": "first lot"}, pk)
check("issue by first expiry, split over batches", [(l["batchNo"], l["qty"]) for l in t1["lines"]] == [("B-EARLY", 4), ("B-LATE", 2), (None, 5)], t1["lines"])
check("stock left the pharmacy", stock(ph, tab) == {"B-EARLY": 0, "B-LATE": 98, "B-OLD": 50} and stock(ph, can) == {"-": 45}, (stock(ph, tab), stock(ph, can)))
check("indent part issued", call("GET", f"/api/scm/indent?id={iid}", token=wk)["head"]["status"] == "PARTIAL")
check("in transit, not yet in the ward", stock(ward, tab) == {} and t1["head"]["status"] == "SENT")

# ---- receive (one short)
call("POST", f"/api/scm/transfer/receive?id={t1['head']['id']}", {"lines": [{"lineNum": 3, "receivedQty": 4}]}, pk, expect=409)
call("POST", f"/api/scm/transfer/receive?id={t1['head']['id']}", {"lines": [{"lineNum": 3, "receivedQty": 4}]}, wk, expect=400)
r1 = call("POST", f"/api/scm/transfer/receive?id={t1['head']['id']}", {"lines": [{"lineNum": 3, "receivedQty": 4, "note": "1 box missing"}]}, wk)
check("received short", r1["head"]["status"] == "SHORT" and [l["receivedQty"] for l in r1["lines"]] == [4, 2, 4], r1["lines"])
check("in the ward with the same batches", stock(ward, tab) == {"B-EARLY": 4, "B-LATE": 2} and stock(ward, can) == {"-": 4}, (stock(ward, tab), stock(ward, can)))
check("shortfall back to the pharmacy", stock(ph, can) == {"-": 46})
ii = call("GET", f"/api/scm/indent?id={iid}", token=wk)
check("short item still to issue", [l["issuedQty"] for l in ii["lines"]] == [6, 4] and ii["head"]["status"] == "PARTIAL", ii["lines"])
call("POST", f"/api/scm/transfer/receive?id={t1['head']['id']}", {"lines": []}, wk, expect=409)
check("ledger: issue out and in", int(sql(f"SELECT COUNT(*) FROM scm.StockTxn WHERE RefNo = '{t1['head']['transferNo']}' AND TxnType IN ('ISSUE_OUT', 'ISSUE_IN', 'RET_IN')")[0]) == 7)

# ---- second issue skips the expired batch, finishes the indent
t2 = call("POST", f"/api/scm/indent/issue?id={iid}", {"lines": [{"lineNum": 1, "qty": 4}, {"lineNum": 2, "qty": 1}]}, pk)
check("expired batch not issued", [l["batchNo"] for l in t2["lines"]][0] == "B-LATE", t2["lines"])
check("indent issued", call("GET", f"/api/scm/indent?id={iid}", token=wk)["head"]["status"] == "ISSUED")
call("POST", f"/api/scm/transfer/receive?id={t2['head']['id']}", {}, wk)
check("ward stock after second issue", stock(ward, tab) == {"B-EARLY": 4, "B-LATE": 6} and stock(ward, can) == {"-": 5}, (stock(ward, tab), stock(ward, can)))
call("POST", f"/api/scm/indent/cancel?id={iid}", {"reason": "x"}, wk, expect=409)
call("POST", f"/api/scm/indent/close?id={iid}", {"reason": "x"}, wk, expect=409)
i2 = call("POST", "/api/scm/indents", {"fromStoreId": ward, "toStoreId": ph, "lines": [{"itemId": can, "qty": 2}]}, wk)
call("POST", f"/api/scm/indent/cancel?id={i2['head']['id']}", {"reason": ""}, wk, expect=400)
call("POST", f"/api/scm/indent/cancel?id={i2['head']['id']}", {"reason": "Raised by mistake"}, wk, expect=204)
check("indent cancelled", call("GET", f"/api/scm/indent?id={i2['head']['id']}", token=wk)["head"]["status"] == "CANCELLED")

# ---- department return
eb = int(sql(f"SELECT BatchId FROM scm.StockBatch WHERE StoreId = {ward} AND ItemId = {tab} AND BatchNo = 'B-EARLY'")[0])
pb = int(sql(f"SELECT BatchId FROM scm.StockBatch WHERE StoreId = {ph} AND ItemId = {tab} AND BatchNo = 'B-LATE'")[0])
bt = call("GET", f"/api/scm/store-batches?storeId={ward}&q=Pantocid", token=wk)
check("ward batches to return", {b["batchNo"] for b in bt} == {"B-EARLY", "B-LATE"}, bt)
call("POST", "/api/scm/returns", {"fromStoreId": ward, "lines": [{"batchId": eb, "qty": 2, "reasonCode": "OTHER"}]}, wk, expect=400)
call("POST", "/api/scm/returns", {"fromStoreId": ward, "lines": [{"batchId": pb, "qty": 2, "reasonCode": "EXCESS"}]}, wk, expect=400)
rt = call("POST", "/api/scm/returns", {"fromStoreId": ward, "remarks": "near expiry", "lines": [{"batchId": eb, "qty": 2, "reasonCode": "NEAR_EXPIRY"}]}, wk)
check("return sent to the supplying store", rt["head"]["transferNo"].startswith("SRT/") and rt["head"]["toStoreId"] == ph and rt["lines"][0]["reason"] == "Near expiry", rt["head"])
check("pharmacy sees the return", any(x["id"] == rt["head"]["id"] and x["kind"] == "RETURN" for x in call("GET", f"/api/scm/transfers?storeId={ph}&dir=in", token=pk)))
call("POST", f"/api/scm/transfer/receive?id={rt['head']['id']}", {}, pk)
check("return back in the pharmacy batch", stock(ph, tab)["B-EARLY"] == 2 and stock(ward, tab)["B-EARLY"] == 2, (stock(ph, tab), stock(ward, tab)))

# ---- physical stock verification
k = call("POST", "/api/scm/counts", {"storeId": ward, "remarks": "CI count"}, wk)
kid = k["head"]["id"]
check("count frozen", k["head"]["countNo"].startswith("PSV/") and len(k["lines"]) == 3, k["lines"])
call("POST", "/api/scm/counts", {"storeId": ward}, wk, expect=409)
counts = {"B-EARLY": 2, "B-LATE": 5, None: 6}
k = call("PUT", f"/api/scm/count/lines?id={kid}", {"lines": [{"lineNum": l["lineNum"], "countedQty": counts[l["batchNo"]], "note": "shelf" if l["batchNo"] == "B-LATE" else None} for l in k["lines"]]}, wk)
check("counts saved", k["head"]["countedLines"] == 3 and k["head"]["diffLines"] == 2, k["head"])
call("POST", f"/api/scm/count/post?id={kid}", {"reason": "Quarterly count"}, wk, expect=403)
call("POST", f"/api/scm/count/post?id={kid}", {"reason": ""}, adj, expect=400)
k = call("POST", f"/api/scm/count/post?id={kid}", {"reason": "Quarterly count"}, adj)
check("posted: values", k["head"]["status"] == "POSTED" and k["head"]["valuePlus"] == 20 and k["head"]["valueMinus"] == 7, k["head"])
check("stock adjusted", stock(ward, tab) == {"B-EARLY": 2, "B-LATE": 5} and stock(ward, can) == {"-": 6}, (stock(ward, tab), stock(ward, can)))
check("ledger: adjustments", int(sql(f"SELECT COUNT(*) FROM scm.StockTxn WHERE RefType = 'COUNT' AND RefId = {kid}")[0]) == 2)
k2 = call("POST", "/api/scm/counts", {"storeId": ward}, wk)
call("POST", f"/api/scm/count/cancel?id={k2['head']['id']}", {"reason": "Started by mistake"}, wk, expect=204)
call("GET", f"/api/scm/counts?storeId={ph}", token=wk, expect=409)

json.dump({"ward": ward, "ph": ph, "indent": iid, "count": kid}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
