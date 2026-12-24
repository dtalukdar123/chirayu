"""CI only: change 092 ward medicines and diet against a fresh database (see db-test.yml)."""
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
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
beds = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]

def admit(u, bed):
    call("POST", "/api/ipd/admissions", {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": bed, "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": 2000}}, tok)
    return int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{u}' AND a.Status = 'ADMITTED'")[0])

nurse = user("cinurse", "NURSE")
sql("INSERT ipd.NursingStationUser (NursingStationId, UserId) SELECT ns.NursingStationId, u.UserId FROM ipd.NursingStation ns CROSS JOIN sec.AppUser u WHERE ns.Code = 'NSCI' AND u.Username = 'cinurse'")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIBILL', N'CI biller', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, 'nur.view' FROM sec.Role WHERE Code = 'CIBILL';")
viewer = user("civiewer", "CIBILL")

aid = admit(P, beds[0])
ph = call("GET", f"/api/nursing/pharmacy?admissionId={aid}", token=tok)
store = ph["defaultStoreId"]
tab = call("GET", f"/api/nursing/pharmacy/items?storeId={store}&q=panto", token=tok)[0]
stock = lambda: int(float(sql(f"SELECT SUM(Qty) FROM scm.StockBatch WHERE ItemId = {tab['id']} AND StoreId = {store}")[0]))
r = call("POST", "/api/nursing/med-grid", {"admissionId": aid, "storeId": store, "lines": [{"itemId": tab["id"], "qty": 4}]}, tok)
ind = call("GET", f"/api/pharmacy/indent?id={r['indentId']}", token=tok)
call("POST", f"/api/pharmacy/indent/issue?id={r['indentId']}", {"lines": [{"lineId": ind["lines"][0]["id"], "qty": 4, "closeRest": False}]}, tok)
s0 = stock()

# ---- drug requests: receive
rq = call("GET", "/api/nursing/requests?status=receive", token=nurse)
check("issued, to receive", any(x["id"] == r["indentId"] for x in rq["items"]) and rq["counts"]["toReceive"] >= 1, rq)
call("POST", f"/api/nursing/requests/receive?id={r['indentId']}", {}, viewer, expect=403)
call("POST", f"/api/nursing/requests/receive?id={r['indentId']}", {}, nurse, expect=204)
rq = call("GET", "/api/nursing/requests?status=receive", token=nurse)
check("received", not any(x["id"] == r["indentId"] for x in rq["items"]), rq)
t = call("GET", "/api/tasks?keys=nur.receive,nur.nodiet", token=nurse)
check("tasks", t.get("nur.receive") == 0 and t.get("nur.nodiet", 0) >= 1, t)

# ---- returns (account)
rt = call("GET", f"/api/nursing/returnable?admissionId={aid}", token=nurse)
check("returnable", len(rt) == 1 and rt[0]["returnable"] == 4, rt)
iss = rt[0]["issueId"]
call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "Stopped", "lines": [{"issueId": iss, "qty": 5}]}, nurse, expect=400)
call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "", "lines": [{"issueId": iss, "qty": 2}]}, nurse, expect=400)
rr = call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "Medicine stopped", "lines": [{"issueId": iss, "qty": 2}]}, nurse)[0]
check("return sent", rr["returnNo"].startswith("RTN/") and rr["status"] == "REQUESTED", rr)
check("pending counted", call("GET", f"/api/nursing/returnable?admissionId={aid}", token=nurse)[0]["returnable"] == 2)
t = call("GET", "/api/tasks?keys=phm.returns", token=tok)
check("pharmacy task", t.get("phm.returns") == 1, t)
pl = call("GET", f"/api/pharmacy/returns?storeId={store}", token=tok)
check("pharmacy sees it", any(x["id"] == rr["id"] for x in pl), pl)
ln = rr["lines"][0]["id"]
call("POST", f"/api/pharmacy/return/accept?id={rr['id']}", {"lines": [{"lineId": ln, "qty": 1}]}, tok, expect=400)          # not all: needs a note
a1 = call("POST", f"/api/pharmacy/return/accept?id={rr['id']}", {"lines": [{"lineId": ln, "qty": 1, "note": "Strip cut"}]}, tok)
check("part taken back", a1["status"] == "PARTIAL" and a1["creditAmount"] == 9 and a1["lines"][0]["acceptedQty"] == 1, a1)
check("stock back", stock() == s0 + 1, (stock(), s0))
ch = sql(f"SELECT CAST(Qty AS varchar) + '|' + CAST(GrossAmount AS varchar) + '|' + Status FROM bill.IpCharge WHERE AdmissionId = {aid} AND Source = 'PHARM'")
check("account charge down to 3", ch == ["3|27.00|ACTIVE"], ch)
call("POST", f"/api/pharmacy/return/accept?id={rr['id']}", {"lines": [{"lineId": ln, "qty": 1, "note": "x"}]}, tok, expect=409)   # decided
w = call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "Extra", "lines": [{"issueId": iss, "qty": 1}]}, nurse)[0]
call("POST", f"/api/nursing/returns/withdraw?id={w['id']}", {}, nurse, expect=204)
r2 = call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "Going home", "lines": [{"issueId": iss, "qty": 3}]}, nurse)[0]
call("POST", f"/api/pharmacy/return/reject?id={r2['id']}", {}, tok, expect=400)
rj = call("POST", f"/api/pharmacy/return/reject?id={r2['id']}", {"note": "Seal broken"}, tok)
check("rejected", rj["status"] == "REJECTED" and stock() == s0 + 1, rj)
r3 = call("POST", "/api/nursing/returns", {"admissionId": aid, "reason": "Going home", "lines": [{"issueId": iss, "qty": 3}]}, nurse)[0]
a3 = call("POST", f"/api/pharmacy/return/accept?id={r3['id']}", {"lines": [{"lineId": r3["lines"][0]["id"], "qty": 3}]}, tok)
ch = sql(f"SELECT Status FROM bill.IpCharge WHERE AdmissionId = {aid} AND Source = 'PHARM'")
check("all back: charge off", a3["status"] == "ACCEPTED" and ch == ["CANCELLED"] and stock() == s0 + 4, (a3["status"], ch))
lst = call("GET", "/api/nursing/returns?status=done", token=nurse)
check("ward list", len(lst) == 4 and all(x["lines"] for x in lst), [x["status"] for x in lst])

# ---- returns (paid at the pharmacy): a refund to approve
sql("UPDATE core.PayerType SET PharmacyMode = 'CASH' WHERE Code = 'CASH'")
aid2 = admit(Q, beds[1])
r4 = call("POST", "/api/nursing/med-grid", {"admissionId": aid2, "storeId": store, "lines": [{"itemId": tab["id"], "qty": 3}]}, tok)
i4 = call("GET", f"/api/pharmacy/indent?id={r4['indentId']}", token=tok)
call("POST", f"/api/pharmacy/indent/issue?id={r4['indentId']}", {"lines": [{"lineId": i4["lines"][0]["id"], "qty": 3, "closeRest": False}], "payments": [{"mode": "CASH", "amount": 27}]}, tok)
iss2 = call("GET", f"/api/nursing/returnable?admissionId={aid2}", token=nurse)[0]["issueId"]
r5 = call("POST", "/api/nursing/returns", {"admissionId": aid2, "reason": "Stopped", "lines": [{"issueId": iss2, "qty": 2}]}, nurse)[0]
a5 = call("POST", f"/api/pharmacy/return/accept?id={r5['id']}", {"lines": [{"lineId": r5["lines"][0]["id"], "qty": 2}]}, tok)
rf = sql(f"SELECT CAST(Amount AS varchar) + '|' + Status + '|' + Source FROM bill.Refund WHERE Reason LIKE '%{r5['returnNo']}%'")
check("refund for the cash bill", a5["refundAmount"] == 18 and rf == ["18.00|PENDING|BILL"], (a5, rf))
sql("UPDATE core.PayerType SET PharmacyMode = 'ACCOUNT' WHERE Code = 'CASH'")

# ---- diet
d = call("GET", "/api/nursing/diet", token=nurse)
check("diet board", any(p["admissionId"] == aid and not p.get("dietCode") for p in d["patients"]) and len(d["types"]) == 12, d["counts"])
call("POST", "/api/nursing/diet", {"admissionId": aid, "dietCode": "PIZZA"}, nurse, expect=400)
call("POST", "/api/nursing/diet", {"admissionId": aid, "dietCode": "SOFT"}, viewer, expect=403)
call("POST", "/api/nursing/diet", {"admissionId": aid, "dietCode": "SOFT", "notes": "No egg"}, nurse)
call("POST", "/api/nursing/diet", {"admissionId": aid, "dietCode": "NPO", "npoUntil": "2020-01-01T00:00:00Z"}, nurse, expect=400)
call("POST", "/api/nursing/diet", {"admissionId": aid2, "dietCode": "DIABETIC"}, nurse)
d = call("GET", "/api/nursing/diet", token=nurse)
pa = [p for p in d["patients"] if p["admissionId"] == aid][0]
check("diet set", pa["dietCode"] == "SOFT" and pa["dietNotes"] == "No egg" and any(c["code"] == "DIABETIC" and c["count"] == 1 for c in d["counts"]), (pa, d["counts"]))
h = call("GET", f"/api/nursing/diet/history?admissionId={aid}", token=nurse)
check("diet history", len(h) == 1 and not h[0].get("endAt"), h)

json.dump({"aid": aid, "aid2": aid2}, open("/tmp/ci-ids.json", "w"))
# one return left open, for the screens
call("POST", "/api/nursing/returns", {"admissionId": aid2, "reason": "Patient going home", "lines": [{"issueId": iss2, "qty": 1}]}, nurse)
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
