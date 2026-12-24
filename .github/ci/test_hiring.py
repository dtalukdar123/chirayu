"""CI only: change 097 purchase against a fresh database (see db-test.yml)."""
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
tab = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0001'")[0]); can = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0002'")[0])
sql(f"UPDATE scm.Item SET GstPercent = 12, BatchControl = 1, ExpiryControl = 1, IsSaleable = 1 WHERE ItemId IN ({tab}, {can}); UPDATE core.Facility SET StateCode = 'RJ' WHERE FacilityId = {fac};")
sql("INSERT scm.Vendor (Code, Name, StateCode, Gstin, CreditDays, CreatedBy) VALUES ('VENCI1', N'CI Pharma Distributors', 'RJ', '08AAAAA0000A1Z5', 30, 'ci'), ('VENCI2', N'CI Delhi Surgicals', 'DL', NULL, NULL, 'ci')")
v1 = int(sql("SELECT VendorId FROM scm.Vendor WHERE Code = 'VENCI1'")[0]); v2 = int(sql("SELECT VendorId FROM scm.Vendor WHERE Code = 'VENCI2'")[0])
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CISK2', N'CI store', 'ci'), ('CIPO', N'CI purchase officer', 'ci'), ('CIAP1', N'CI purchase head', 'ci'), ('CICEO', N'CI CEO', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT r.RoleId, v.p FROM sec.Role r JOIN (VALUES ('CISK2', 'scm.pr'), ('CISK2', 'scm.grn'), ('CISK2', 'scm.stock.view'), ('CIPO', 'scm.po'), ('CIPO', 'scm.pr'),"
    " ('CIAP1', 'scm.po.approve'), ('CICEO', 'scm.po.approve')) v(c, p) ON v.c = r.Code;")
sql(f"DELETE scm.PoApprovalLevel WHERE FacilityId = {fac}; INSERT scm.PoApprovalLevel (FacilityId, LevelNo, Name, RoleCode, FromAmount) VALUES ({fac}, 1, N'Purchase head', 'CIAP1', 0), ({fac}, 2, N'CEO', 'CICEO', 10000)")
sk = user("cistore2", "CISK2"); po_u = user("cipurch", "CIPO"); ap = user("ciphead", "CIAP1"); ceo = user("ciceo", "CICEO")
sql(f"INSERT scm.UserStore (UserId, StoreId) SELECT UserId, {ph} FROM sec.AppUser WHERE Username = 'cistore2'")
check("purchase permissions to roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission rp JOIN sec.Role r ON r.RoleId = rp.RoleId WHERE r.Code = 'PURCHASE_HEAD' AND rp.PermissionCode = 'scm.po.approve'")[0]) == 1)

# ---- purchase request
it = call("GET", f"/api/scm/purchase-items?storeId={ph}&q=Pantocid", token=sk)
check("purchase items: pack and GST", it and it[0]["packSize"] == 10 and it[0]["gstPercent"] == 12, it)
call("POST", "/api/scm/purchase-requests", {"storeId": ph, "lines": [{"itemId": tab, "qty": 1}, {"itemId": tab, "qty": 2}]}, sk, expect=400)
pr = call("POST", "/api/scm/purchase-requests", {"storeId": ph, "priority": "URGENT", "lines": [{"itemId": tab, "qty": 10}, {"itemId": can, "qty": 2}]}, sk)
prid = pr["head"]["id"]
check("request sent", pr["head"]["prNo"].startswith("PRQ/") and pr["head"]["status"] == "SUBMITTED", pr["head"])
call("GET", "/api/scm/purchase-requests?status=open", token=sk, expect=400)
check("purchase sees all requests", any(r["id"] == prid for r in call("GET", "/api/scm/purchase-requests?status=open", token=po_u)))

# ---- PO 1 from the request
call("POST", "/api/scm/purchase-orders", {"vendorId": v1, "storeId": ph, "lines": [{"itemId": tab, "qty": 10, "rate": 50}]}, sk, expect=403)
d1 = call("POST", "/api/scm/purchase-orders", {"vendorId": v1, "storeId": ph, "deliveryBy": (today + datetime.timedelta(days=7)).isoformat(), "lines": [
    {"itemId": tab, "qty": 10, "freeQty": 1, "rate": 50, "discountPercent": 10, "prId": prid, "prLineNum": 1},
    {"itemId": can, "qty": 2, "rate": 1500, "prId": prid, "prLineNum": 2}]}, po_u)
h = d1["head"]; p1 = h["id"]
check("PO amounts and GST", h["status"] == "DRAFT" and h["taxableAmount"] == 3450 and h["gstAmount"] == 414 and h["netAmount"] == 3864 and not h["interState"] and h["paymentTerms"] == "30 days credit", h)
s1 = call("POST", f"/api/scm/purchase-order/submit?id={p1}", token=po_u)
check("sent to the purchase head", s1["head"]["status"] == "PENDING" and s1["waitingFor"] == "Purchase head" and s1["head"]["levelsNeeded"] == 1, (s1["head"]["status"], s1.get("waitingFor")))
check("request ordered", call("GET", f"/api/scm/purchase-request?id={prid}", token=sk)["head"]["status"] == "ORDERED")
call("POST", f"/api/scm/purchase-order/decide?id={p1}", {"approve": True}, po_u, expect=403)
check("in the head's list", any(o["id"] == p1 for o in call("GET", "/api/scm/purchase-orders?status=toapprove", token=ap)))
check("not in the CEO's list", not any(o["id"] == p1 for o in call("GET", "/api/scm/purchase-orders?status=toapprove", token=ceo)))
call("POST", f"/api/scm/purchase-order/decide?id={p1}", {"approve": True}, ceo, expect=409)
a1 = call("POST", f"/api/scm/purchase-order/decide?id={p1}", {"approve": True, "note": "ok"}, ap)
check("PO approved", a1["head"]["status"] == "APPROVED" and a1["head"].get("approvedAt"), a1["head"]["status"])

# ---- PO 2: two levels, rejection, change, resubmit, cancel
d2 = call("POST", "/api/scm/purchase-orders", {"vendorId": v2, "storeId": ph, "lines": [{"itemId": can, "qty": 5, "rate": 2000}]}, po_u)
p2 = d2["head"]["id"]
check("other state: IGST", d2["head"]["interState"] and d2["head"]["netAmount"] == 11200, d2["head"])
call("POST", f"/api/scm/purchase-order/submit?id={p2}", token=po_u)
r = call("POST", f"/api/scm/purchase-order/decide?id={p2}", {"approve": True}, ap)
check("first level done, now with the CEO", r["head"]["status"] == "PENDING" and r["waitingFor"] == "CEO", r.get("waitingFor"))
call("POST", f"/api/scm/purchase-order/decide?id={p2}", {"approve": True}, ap, expect=409)
call("POST", f"/api/scm/purchase-order/decide?id={p2}", {"approve": False}, ceo, expect=400)
r = call("POST", f"/api/scm/purchase-order/decide?id={p2}", {"approve": False, "note": "Rate too high"}, ceo)
check("rejected back to draft", r["head"]["status"] == "DRAFT" and "Rate too high" in (r["head"].get("rejectNote") or "") and all(a["superseded"] for a in r["approvals"]), r["head"])
r = call("POST", "/api/scm/purchase-orders", {"id": p2, "vendorId": v2, "storeId": ph, "lines": [{"itemId": can, "qty": 4, "rate": 2000}]}, po_u)
check("changed draft", r["head"]["netAmount"] == 8960 and r["head"]["poNo"] == d2["head"]["poNo"], r["head"])
r = call("POST", f"/api/scm/purchase-order/submit?id={p2}", token=po_u)
check("under the CEO level now", r["head"]["levelsNeeded"] == 1)
call("POST", "/api/scm/purchase-orders", {"id": p2, "vendorId": v2, "storeId": ph, "lines": [{"itemId": can, "qty": 1, "rate": 1}]}, po_u, expect=409)
call("POST", f"/api/scm/purchase-order/cancel?id={p2}", {"reason": "Not needed"}, po_u, expect=204)
check("PO cancelled", call("GET", f"/api/scm/purchase-order?id={p2}", token=po_u)["head"]["status"] == "CANCELLED")

# ---- GRN on PO 1
exp = (today + datetime.timedelta(days=400)).isoformat()
base = {"poId": p1, "invoiceNo": "inv-001", "invoiceDate": today.isoformat(), "invoiceAmount": 3662}
call("POST", "/api/scm/grns", {**base, "invoiceNo": ""}, sk, expect=400)
call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "batchNo": "GB1", "expiry": exp, "qty": 11, "mrpPerPack": 80}]}, sk, expect=400)
call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "batchNo": "GB1", "expiry": exp, "qty": 6, "mrpPerPack": 50}]}, sk, expect=400)
call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "batchNo": "GB1", "expiry": today.isoformat(), "qty": 6, "mrpPerPack": 80}]}, sk, expect=400)
call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "expiry": exp, "qty": 6, "mrpPerPack": 80}]}, sk, expect=400)
g1 = call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "batchNo": "gb1", "expiry": exp, "qty": 6, "freeQty": 1, "mrpPerPack": 80},
                                                       {"poLineNum": 2, "batchNo": "C1", "expiry": exp, "qty": 2, "mrpPerPack": 2000}]}, sk)
gl = {l["batchNo"]: l for l in g1["lines"]}
check("GRN amounts and cost per unit", g1["head"]["grnNo"].startswith("GRN/") and gl["GB1"]["amount"] == 302.4 and gl["GB1"]["unitCost"] == 4.32 and gl["C1"]["unitCost"] == 16.8 and g1["head"]["netAmount"] == 3662, g1)
b = sql(f"SELECT CAST(Qty AS int), CAST(UnitMrp AS decimal(10,2)), CAST(UnitCost AS decimal(10,2)) FROM scm.StockBatch WHERE StoreId = {ph} AND ItemId = {tab} AND BatchNo = 'GB1'")
check("stock in: units with free, MRP per unit", b == ["70", "8.00", "4.32"], b)
check("PO part received", call("GET", f"/api/scm/purchase-order?id={p1}", token=po_u)["head"]["status"] == "PARTIAL")
call("POST", "/api/scm/grns", {**base, "lines": [{"poLineNum": 1, "batchNo": "GB2", "expiry": exp, "qty": 4, "mrpPerPack": 80}]}, sk, expect=400)
call("POST", "/api/scm/grns", {**base, "invoiceNo": "INV-002", "lines": [{"poLineNum": 1, "batchNo": "GB2", "expiry": exp, "qty": 4, "freeQty": 1, "mrpPerPack": 80}]}, sk, expect=400)
g2 = call("POST", "/api/scm/grns", {**base, "invoiceNo": "INV-002", "invoiceAmount": 202, "lines": [{"poLineNum": 1, "batchNo": "GB2", "expiry": exp, "qty": 4, "mrpPerPack": 80}]}, sk)
check("PO received", call("GET", f"/api/scm/purchase-order?id={p1}", token=po_u)["head"]["status"] == "RECEIVED")
call("POST", f"/api/scm/purchase-order/close?id={p1}", {"reason": "x"}, po_u, expect=409)
check("GRN list", {x["grnNo"] for x in call("GET", "/api/scm/grns", token=sk)} >= {g1["head"]["grnNo"], g2["head"]["grnNo"]})

# ---- purchase return
gb1 = int(sql(f"SELECT BatchId FROM scm.StockBatch WHERE StoreId = {ph} AND ItemId = {tab} AND BatchNo = 'GB1'")[0])
late = int(sql(f"SELECT BatchId FROM scm.StockBatch WHERE StoreId = {ph} AND ItemId = {tab} AND BatchNo = 'B-LATE'")[0])
call("POST", "/api/scm/purchase-returns", {"storeId": ph, "reason": "", "lines": [{"batchId": gb1, "qty": 10, "reasonCode": "DAMAGED"}]}, sk, expect=400)
call("POST", "/api/scm/purchase-returns", {"storeId": ph, "reason": "Old stock", "lines": [{"batchId": late, "qty": 1, "reasonCode": "EXCESS"}]}, sk, expect=400)
rt = call("POST", "/api/scm/purchase-returns", {"storeId": ph, "reason": "Strips damaged in transit", "lines": [{"batchId": gb1, "qty": 10, "reasonCode": "DAMAGED"}]}, sk)
check("debit note to the GRN's vendor", rt["head"]["returnNo"].startswith("PRT/") and rt["head"]["vendorName"] == "CI Pharma Distributors" and rt["head"]["amount"] == 43.2 and rt["lines"][0]["grnNo"] == g1["head"]["grnNo"], rt["head"])
check("stock out", sql(f"SELECT CAST(Qty AS int) FROM scm.StockBatch WHERE BatchId = {gb1}")[0] == "60")
call("POST", "/api/scm/purchase-returns", {"storeId": ph, "vendorId": v2, "reason": "Old stock", "lines": [{"batchId": late, "qty": 1, "reasonCode": "EXCESS"}]}, sk)
check("returns list", len(call("GET", f"/api/scm/purchase-returns?storeId={ph}", token=sk)) == 2)

# ---- a request cancelled
pr2 = call("POST", "/api/scm/purchase-requests", {"storeId": ph, "lines": [{"itemId": can, "qty": 1}]}, sk)
call("POST", f"/api/scm/purchase-request/cancel?id={pr2['head']['id']}", {"reason": "Duplicate"}, sk, expect=204)
call("POST", f"/api/scm/purchase-request/cancel?id={prid}", {"reason": "x"}, sk, expect=409)

json.dump({"ph": ph, "po": p1, "po2": p2, "grn": g1["head"]["id"], "pr": prid}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
