"""CI only: change 098 sample dispatch and home collection against a fresh database (see db-test.yml)."""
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
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIPHLEB', N'CI phlebotomist', 'ci'), ('CILT', N'CI lab tech', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('lab.view'), ('lab.collect')) v(p) WHERE Code = 'CIPHLEB';"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('lab.view'), ('lab.result')) v(p) WHERE Code = 'CILT';")
phleb = user("ciphleb", "CIPHLEB"); lt = user("cilt", "CILT")
P, Q = sql("SELECT TOP 2 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND IsDeceased = 0 ORDER BY PatientId DESC")
pid = int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{P}'")[0]); qid = int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{Q}'")[0])
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, CreatedBy)
      VALUES ('OPB/CI/D1', {fac}, {pid}, 900, 0, 0, 0, 900, 900, 0, 0, 'ci'), ('OPB/CI/D2', {fac}, {qid}, 300, 0, 0, 0, 300, 300, 0, 0, 'ci');
    INSERT lab.LabOrder (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName)
      SELECT {fac}, {pid}, BillId, n, {cbc}, N'Complete blood count' FROM bill.Bill CROSS JOIN (VALUES (1), (2), (3)) v(n) WHERE BillNo = 'OPB/CI/D1';
    INSERT lab.LabOrder (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName)
      SELECT {fac}, {qid}, BillId, 1, {cbc}, N'Complete blood count' FROM bill.Bill WHERE BillNo = 'OPB/CI/D2';""")
o = [int(x) for x in sql(f"SELECT LabOrderId FROM lab.LabOrder WHERE PatientId = {pid} ORDER BY LabOrderId")]
oq = int(sql(f"SELECT LabOrderId FROM lab.LabOrder WHERE PatientId = {qid}")[0])

# ---- collection points
s1 = call("POST", "/api/lab/collect", {"labOrderIds": o[:1], "point": "Room 1"}, phleb)[0]
s2 = call("POST", "/api/lab/collect", {"labOrderIds": o[1:2], "point": "Ward 5"}, phleb)[0]
s3 = call("POST", "/api/lab/collect", {"labOrderIds": o[2:3]}, phleb)[0]
check("collection point kept", (s1["collectedPoint"], s2["collectedPoint"], s3.get("collectedPoint")) == ("Room 1", "Ward 5", None), (s1, s3))
ts = call("GET", "/api/lab/dispatch/to-send?point=Room%201", token=phleb)
ta = call("GET", "/api/lab/dispatch/to-send", token=lt)
check("to send by point", [r["sampleNo"] for r in ts["rows"]] == [s1["sampleNo"]] and len(ta["rows"]) == 3 and set(ta["points"]) == {"Room 1", "Ward 5"} and ts["rows"][0]["tests"] == "Complete blood count", (ts, ta["points"]))
t = call("GET", "/api/tasks?keys=smp.tosend", token=phleb)
check("task: samples to send", t.get("smp.tosend") == 2, t)

# ---- dispatch
call("POST", "/api/lab/dispatch", {"sampleIds": [s1["id"]], "fromPoint": "Room 1"}, lt, expect=403)
call("POST", "/api/lab/dispatch", {"sampleIds": [], "fromPoint": "Room 1"}, phleb, expect=400)
call("POST", "/api/lab/dispatch", {"sampleIds": [s1["id"]], "fromPoint": " "}, phleb, expect=400)
d1 = call("POST", "/api/lab/dispatch", {"sampleIds": [s1["id"], s2["id"]], "fromPoint": "Room 1", "carriedBy": "Ramesh (porter)", "boxTemp": "2-8 C", "note": "Morning bag"}, phleb)
dno = "D" + today.strftime("%y%m%d") + "001"
check("dispatch made", d1["dispatch"]["dispatchNo"] == dno and d1["dispatch"]["status"] == "SENT" and d1["dispatch"]["samples"] == 2 and d1["dispatch"]["sentByName"] == "CIPHLEB"
      and sorted(l["lineStatus"] for l in d1["lines"]) == ["SENT", "SENT"], d1)
call("POST", "/api/lab/dispatch", {"sampleIds": [s1["id"]], "fromPoint": "Room 1"}, phleb, expect=409)
ta = call("GET", "/api/lab/dispatch/to-send", token=phleb)
check("sent samples leave the list", [r["id"] for r in ta["rows"]] == [s3["id"]], ta)
t = call("GET", "/api/tasks?keys=lab.dispatches", token=lt)
check("task: dispatches to receive", t.get("lab.dispatches") == 1, t)
byno = call("GET", "/api/lab/dispatch/one?no=" + dno, token=lt)
check("open by number", byno["dispatch"]["id"] == d1["dispatch"]["id"] and byno["dispatch"]["carriedBy"] == "Ramesh (porter)", byno["dispatch"])
call("GET", "/api/lab/dispatch/one?no=D000000999", token=lt, expect=404)

# ---- receive in the lab
did = d1["dispatch"]["id"]
call("POST", f"/api/lab/dispatch/receive?id={did}", {"sampleIds": [s1["id"]], "close": False}, phleb, expect=403)
call("POST", f"/api/lab/dispatch/receive?id={did}", {"sampleIds": [s3["id"]], "close": False}, lt, expect=400)
call("POST", f"/api/lab/dispatch/receive?id={did}", {"sampleIds": [], "close": False}, lt, expect=400)
r = call("POST", f"/api/lab/dispatch/receive?id={did}", {"sampleIds": [s1["id"]], "close": False}, lt)
check("receive part", r["dispatch"]["status"] == "SENT" and r["dispatch"]["received"] == 1 and r["dispatch"]["receivedBy"] == "cilt"
      and sql(f"SELECT CONCAT(sm.Status, '|', lo.Status) FROM lab.Sample sm JOIN lab.LabOrder lo ON lo.SampleId = sm.SampleId WHERE sm.SampleId = {s1['id']}")[0] == "RECEIVED|RECEIVED", r["dispatch"])
r = call("POST", f"/api/lab/dispatch/receive?id={did}", {"sampleIds": [], "close": True, "note": "Ward 5 tube not in bag"}, lt)
check("close with missing", r["dispatch"]["status"] == "PARTIAL" and r["dispatch"]["missing"] == 1 and r["dispatch"]["receiveNote"] == "Ward 5 tube not in bag", r["dispatch"])
call("POST", "/api/lab/samples/receive?no=" + s2["sampleNo"], token=lt)
r = call("GET", f"/api/lab/dispatch/one?id={did}", token=lt)
check("missing sample found later", r["dispatch"]["status"] == "RECEIVED" and r["dispatch"]["missing"] == 0 and r["dispatch"]["received"] == 2, r["dispatch"])
t = call("GET", "/api/tasks?keys=lab.dispatches", token=lt)
check("task clears", t.get("lab.dispatches") == 0, t)

d2 = call("POST", "/api/lab/dispatch", {"sampleIds": [s3["id"]], "fromPoint": "Lab room"}, phleb)
check("second number", d2["dispatch"]["dispatchNo"] == "D" + today.strftime("%y%m%d") + "002", d2["dispatch"])
d2id = d2["dispatch"]["id"]
call("POST", f"/api/lab/dispatch/receive?id={d2id}", {"close": True, "note": "Bag empty"}, lt)
call("PUT", f"/api/lab/samples/reject?id={s3['id']}", {"reason": "Not received in the lab"}, lt)
r = call("GET", f"/api/lab/dispatch/one?id={d2id}", token=lt)
check("rejected missing sample", r["dispatch"]["status"] == "RECEIVED" and r["dispatch"]["rejected"] == 1 and r["lines"][0]["lineStatus"] == "REJECTED"
      and sql(f"SELECT Status FROM lab.LabOrder WHERE LabOrderId = {o[2]}")[0] == "ORDERED", r)
call("POST", f"/api/lab/dispatch/receive?id={d2id}", {"sampleIds": [s3["id"]], "close": False}, lt, expect=409)
ls = call("GET", "/api/lab/dispatches", token=lt)
check("dispatch list", [d["dispatchNo"] for d in ls] == [d2["dispatch"]["dispatchNo"], dno] or sorted(d["dispatchNo"] for d in ls) == sorted([dno, d2["dispatch"]["dispatchNo"]]), ls)
wl = call("GET", "/api/lab/worklist", token=lt)
check("worklist shows dispatch no.", any(x["sampleNo"] == s1["sampleNo"] and x["dispatchNo"] == dno and x["collectedPoint"] == "Room 1" for x in wl), [x for x in wl if x["sampleNo"] == s1["sampleNo"]])

# ---- home collection
hv = call("POST", "/api/fo/home/book", {"uhid": Q, "service": "SAMPLE", "details": "CBC fasting", "address": "12 Malviya Nagar, Jaipur", "pin": "302017", "contactPhone": "9829011122",
                                        "date": today.isoformat(), "from": "07:00", "to": "08:00", "charges": 150}, tok)
call("POST", "/api/fo/home/book", {"uhid": Q, "service": "NURSING", "address": "12 Malviya Nagar, Jaipur", "contactPhone": "9829011122", "date": today.isoformat()}, tok)
h = call("GET", "/api/lab/home", token=phleb)
check("home list: sample visits only", len(h) == 1 and h[0]["visitNo"] == hv["visitNo"] and h[0]["toCollect"] == 1 and h[0]["timeFrom"] == "07:00" and h[0]["status"] == "BOOKED", h)
check("mine: none yet", call("GET", "/api/lab/home?mine=1", token=phleb) == [])
t = call("GET", "/api/tasks?keys=smp.home", token=phleb)
check("task: home collections", t.get("smp.home") == 1, t)
call("POST", f"/api/lab/home/status?id={hv['id']}", {"status": "ASSIGNED"}, lt, expect=403)
call("POST", f"/api/lab/home/status?id={hv['id']}", {"status": "ASSIGNED"}, phleb, expect=204)
call("POST", f"/api/lab/home/status?id={hv['id']}", {"status": "ON_THE_WAY"}, phleb, expect=204)
m = call("GET", "/api/lab/home?mine=1", token=phleb)
check("taken and on the way", len(m) == 1 and m[0]["assignedTo"] == "ciphleb" and m[0]["assignedName"] == "CIPHLEB" and m[0]["status"] == "ON_THE_WAY", m)
call("POST", "/api/lab/collect", {"labOrderIds": [o[2]], "homeVisitId": hv["id"]}, phleb, expect=400)       # another patient
call("POST", f"/api/lab/home/status?id={hv['id']}", {"status": "DONE"}, phleb, expect=400)                    # needs what was done
hs = call("POST", "/api/lab/collect", {"labOrderIds": [oq], "homeVisitId": hv["id"]}, phleb)
check("home sample", hs[0]["collectedPoint"] == "Home " + hv["visitNo"] and int(sql(f"SELECT HomeVisitId FROM lab.Sample WHERE SampleId = {hs[0]['id']}")[0]) == hv["id"], hs)
one = call("GET", f"/api/lab/home/one?id={hv['id']}", token=phleb)
check("visit closed by collecting", one["visit"]["status"] == "DONE" and one["visit"]["samples"] == 1 and hs[0]["sampleNo"] in one["visit"]["outcome"]
      and [x["status"] for x in one["orders"]] == ["COLLECTED"], one)
call("POST", f"/api/lab/home/status?id={hv['id']}", {"status": "CANCELLED", "reason": "x"}, phleb, expect=409)
hv2 = call("POST", "/api/fo/home/book", {"uhid": Q, "service": "SAMPLE", "address": "12 Malviya Nagar, Jaipur", "contactPhone": "9829011122", "date": today.isoformat()}, tok)
call("POST", f"/api/lab/home/status?id={hv2['id']}", {"status": "CANCELLED"}, phleb, expect=400)
call("POST", f"/api/lab/home/status?id={hv2['id']}", {"status": "CANCELLED", "reason": "Patient will come to the hospital"}, phleb, expect=204)
hv3 = call("POST", "/api/fo/home/book", {"uhid": P, "service": "SAMPLE", "details": "Repeat CBC", "address": "4 C-Scheme, Jaipur", "contactPhone": "9829011133", "date": today.isoformat(), "from": "09:00", "to": "10:00"}, tok)
h = call("GET", "/api/lab/home", token=phleb)
check("home list order", [x["status"] for x in h] == ["BOOKED", "DONE", "CANCELLED"] and h[0]["toCollect"] == 1, [(x["visitNo"], x["status"]) for x in h])
t = call("GET", "/api/tasks?keys=smp.home", token=phleb)
check("home task after", t.get("smp.home") == 1, t)
call("POST", "/api/lab/collect", {"labOrderIds": [o[2]], "point": "Room 1"}, phleb)    # leaves one sample to send for the screens

json.dump({"d1": did, "dno": dno, "hv": hv["id"], "hv3": hv3["id"], "P": P}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
