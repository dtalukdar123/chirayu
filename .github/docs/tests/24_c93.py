"""CI only: change 093 bed booking, retained beds, pre-authorisation against a fresh database (see db-test.yml)."""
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
P, Q, R, S = sql("SELECT TOP 4 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
from datetime import datetime, timedelta, timezone
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
bt = int(sql("SELECT BedTypeId FROM ipd.BedType WHERE Code = 'BTCI'")[0])
sql("INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy) SELECT FacilityId, RoomId, 'D', 'CIW-101-D', BedTypeId, 'ci' FROM ipd.Bed WHERE Code = 'CIW-101-A'")
A, B, C, D = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]
iso = lambda h: (datetime.now(timezone.utc) + timedelta(hours=h)).strftime("%Y-%m-%dT%H:%M:%SZ")
free = lambda q="": [b["bedId"] for b in call("GET", "/api/ipd/free-beds" + q, token=tok)]
def admit(u, bed, extra=None, expect=200):
    body = {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": bed, "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": 1000}}
    body.update(extra or {})
    return call("POST", "/api/ipd/admissions", body, tok, expect=expect)

# ---- bed booking holds a bed
call("POST", "/api/ipd/bookings", {"uhid": P, "expectedAt": iso(1)}, tok, expect=400)                       # no kind of bed
bk = call("POST", "/api/ipd/bookings", {"uhid": P, "expectedAt": iso(1), "expectedDays": 3, "bedId": C, "doctorId": doc, "purpose": "Lap cholecystectomy"}, tok)
check("booked", bk["bookingNo"].startswith("BKG/"), bk)
call("POST", "/api/ipd/bookings", {"uhid": P, "expectedAt": iso(30), "bedTypeId": bt}, tok, expect=409)       # one open booking per patient
call("POST", "/api/ipd/bookings", {"uhid": Q, "expectedAt": iso(3), "bedId": C}, tok, expect=409)            # bed booked near that time
check("held bed is not free", C not in free() and C in free(f"?bookingId={bk['id']}"))
h = call("GET", "/api/ipd/holds", token=tok)
check("hold shown", any(x["bedId"] == C and x["kind"] == "BOOKED" for x in h), h)
admit(Q, C, expect=409)
av = call("GET", "/api/ipd/availability", token=tok)
row = [r for r in av["rows"] if r["bedTypeId"] == bt][0]
check("availability", row["beds"] == 4 and row["bookedThatDay"] >= 1 and row["freeNow"] == 3, row)
ls = call("GET", "/api/ipd/bookings?state=open", token=tok)
check("bookings list", any(x["id"] == bk["id"] for x in ls["items"]) and ls["counts"]["open"] == 1, ls["counts"])
admit(P, C, {"bookingId": bk["id"]})
b1 = call("GET", f"/api/ipd/bookings/one?id={bk['id']}", token=tok)
check("admitted from booking", b1["status"] == "ADMITTED" and b1["ipNo"], b1)

# ---- a booking not kept
nb = call("POST", "/api/ipd/bookings", {"uhid": R, "expectedAt": iso(-8), "bedTypeId": bt}, tok)
ov = call("GET", "/api/ipd/bookings?state=overdue", token=tok)
check("not come", any(x["id"] == nb["id"] and x["state"] == "OVERDUE" for x in ov["items"]), ov)
t = call("GET", "/api/tasks?keys=adt.overdue", token=tok)
check("task overdue", t.get("adt.overdue") == 1, t)
call("POST", f"/api/ipd/bookings/close?id={nb['id']}", {"status": "CANCELLED"}, tok, expect=400)
call("POST", f"/api/ipd/bookings/close?id={nb['id']}", {"status": "NOSHOW"}, tok, expect=204)

# ---- retained bed
admit(Q, A)
qa = int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{Q}' AND a.Status = 'ADMITTED'")[0])
call("POST", f"/api/ipd/admissions/transfer?id={qa}", {"bedId": B, "reason": "To ICU", "retainBed": True}, tok, expect=400)
call("POST", f"/api/ipd/admissions/transfer?id={qa}", {"bedId": B, "reason": "To ICU", "retainBed": True, "retainReason": "Back after 2 days"}, tok)
check("kept bed not free", A not in free() and B not in free())
rt = call("GET", "/api/ipd/retained", token=tok)
check("retained list", len(rt) == 1 and rt[0]["bedCode"] == "CIW-101-A" and rt[0]["nowBedCode"] == "CIW-101-B", rt)
check("retained hold", any(x["bedId"] == A and x["kind"] == "RETAINED" for x in call("GET", "/api/ipd/holds", token=tok)))
call("POST", f"/api/ipd/admissions/transfer?id={qa}", {"bedId": A, "reason": "Back from ICU"}, tok)
check("back in the kept bed releases it", call("GET", "/api/ipd/retained", token=tok) == [] and B in free())
call("POST", f"/api/ipd/admissions/transfer?id={qa}", {"bedId": B, "reason": "To ICU again", "retainBed": True, "retainReason": "Back soon"}, tok)
rid = call("GET", "/api/ipd/retained", token=tok)[0]["id"]
t = call("GET", "/api/tasks?keys=adt.retained", token=tok)
check("task retained", t.get("adt.retained") == 1, t)
call("POST", f"/api/ipd/retained/release?id={rid}", {"reason": ""}, tok, expect=400)
call("POST", f"/api/ipd/retained/release?id={rid}", {"reason": "Stays in ICU"}, tok, expect=204)
call("POST", f"/api/ipd/retained/release?id={rid}", {"reason": "again"}, tok, expect=409)
check("released bed free", A in free())
hist = call("GET", "/api/ipd/retained?open=false", token=tok)
check("released history", len(hist) == 2 and all(x["releasedAt"] for x in hist), hist)

# ---- pre-authorisation
sql("IF NOT EXISTS (SELECT 1 FROM core.Payer WHERE Code = 'CIINS') INSERT core.Payer (PayerType, Code, Name, CreatedBy) VALUES ('INS', 'CIINS', N'CI Insurer', 'ci')")
sql(f"UPDATE pp SET PayerType = 'INS', PayerTypeCode = 'INS', PayerId = (SELECT PayerId FROM core.Payer WHERE Code = 'CIINS'), PolicyNumber = 'POL-1', MemberId = 'MEM-1' FROM pat.PatientPayer pp JOIN pat.Patient p ON p.PatientId = pp.PatientId WHERE p.Uhid = '{R}' AND pp.IsDefault = 1")
call("POST", "/api/ipd/preauth", {"uhid": P, "requestedAmount": 1000}, tok, expect=400)                   # a cash patient
rb = call("POST", "/api/ipd/bookings", {"uhid": R, "expectedAt": iso(2), "bedTypeId": bt, "purpose": "Knee replacement"}, tok)
pa = call("POST", "/api/ipd/preauth", {"bookingId": rb["id"], "diagnosis": "Osteoarthritis knee", "treatment": "TKR", "expectedDays": 5}, tok)
pid = pa["id"]
def step(kind, expect=200, **kw):
    return call("POST", f"/api/ipd/preauth/event?id={pid}", {"kind": kind, **kw}, tok, expect=expect)
x = call("GET", f"/api/ipd/preauth/one?id={pid}", token=tok)["preAuth"]
check("pre-auth draft from booking", x["status"] == "DRAFT" and x["payerType"] == "INS" and x["policyNumber"] == "POL-1" and x["bookingNo"] == rb["bookingNo"], x)
step("APPROVED", 409, amount=1000)
step("SENT", 400)
step("SENT", amount=50000)
step("QUERY", 400)
step("QUERY", note="Send the X-ray")
step("REPLY", note="X-ray sent")
r = step("APPROVED", amount=40000, refNo="CCN123")
check("approved", r["preAuth"]["status"] == "APPROVED" and r["preAuth"]["approvedAmount"] == 40000 and r["preAuth"]["payerRef"] == "CCN123", r["preAuth"])
r = step("ENHANCE_ASKED", amount=20000)
check("enhancement asked", r["preAuth"]["status"] == "ENHANCEMENT" and r["preAuth"]["requestedAmount"] == 70000, r["preAuth"])
r = step("REJECTED", note="Not justified")
check("enhancement refused keeps the approval", r["preAuth"]["status"] == "APPROVED" and r["preAuth"]["approvedAmount"] == 40000, r["preAuth"])
step("ENHANCE_ASKED", amount=10000)
step("ENHANCED", 400, amount=30000)
r = step("ENHANCED", amount=45000)
check("enhanced", r["preAuth"]["approvedAmount"] == 45000 and r["preAuth"]["status"] == "APPROVED", r["preAuth"])
admit(R, D, {"bookingId": rb["id"]})
ra = int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{R}' AND a.Status = 'ADMITTED'")[0])
fa = call("GET", f"/api/ipd/preauth/for-admission?admissionId={ra}", token=tok)
check("linked to the admission", fa["preAuth"]["id"] == pid and fa["preAuth"]["approvedAmount"] == 45000, fa)
r = step("FINAL", amount=44000, note="Final on discharge")
check("final", r["preAuth"]["status"] == "FINAL" and len(r["events"]) == 10, [e["kind"] for e in r["events"]])
step("NOTE", note="Papers filed")
step("CANCELLED", 409, note="x")
ls = call("GET", "/api/ipd/preauth?state=done", token=tok)
check("pre-auth list", any(x["id"] == pid for x in ls["items"]), ls["counts"])
t = call("GET", "/api/tasks?keys=adt.preauth,adt.bookings", token=tok)
check("tasks", t.get("adt.preauth") == 0 and t.get("adt.bookings") == 0, t)

# one open booking and one open pre-auth, for the screens
nb2 = call("POST", "/api/ipd/bookings", {"uhid": S, "expectedAt": iso(20), "bedTypeId": bt, "purpose": "Hernia repair", "doctorId": doc}, tok)
pa2 = call("POST", "/api/ipd/preauth", {"admissionId": ra, "requestedAmount": 15000, "diagnosis": "Post-op infection"}, tok)
call("POST", f"/api/ipd/preauth/event?id={pa2['id']}", {"kind": "SENT"}, tok)
json.dump({"pa": pid}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
