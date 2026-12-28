"""CI only: change 088 Front Office desk against a fresh database (see db-test.yml)."""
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
desk_role = sql("SELECT TOP 1 r.Code FROM sec.Role r JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId AND rp.PermissionCode = 'patient.edit' WHERE r.Code <> 'ADMIN' ORDER BY r.RoleId")[0]
desk = user("cidesk", desk_role)
check("front desk role can record deaths", sql(f"SELECT COUNT(*) FROM sec.RolePermission rp JOIN sec.Role r ON r.RoleId = rp.RoleId WHERE r.Code = '{desk_role}' AND rp.PermissionCode = 'patient.deceased'")[0] == "1")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIMERGE', N'CI merge', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('patient.merge'), ('patient.view')) v(p) WHERE Code = 'CIMERGE';")
merger = user("cimerge", "CIMERGE")

dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
beds = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]
bt = int(sql("SELECT BedTypeId FROM ipd.BedType WHERE Code = 'BTCI'")[0])
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
desk_role = sql("SELECT TOP 1 r.Code FROM sec.Role r JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId AND rp.PermissionCode = 'patient.register' WHERE r.Code <> 'ADMIN' ORDER BY r.RoleId")[0]
fd = user("cifd", desk_role)
P, Q = sql("SELECT TOP 2 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND IsDeceased = 0 ORDER BY PatientId DESC")
sql(f"UPDATE pat.Patient SET GenderCode = 'M', DateOfBirth = '1980-01-01' WHERE Uhid = '{P}'")
tomorrow = (today + datetime.timedelta(days=1)).isoformat()

# ---- roster
call("POST", "/api/fo/roster/duty", {"doctorId": doc, "date": today.isoformat(), "kind": "NIGHT"}, fd, expect=403)
call("POST", "/api/fo/roster/duty", {"doctorId": doc, "date": today.isoformat(), "kind": "X"}, tok, expect=400)
d1 = call("POST", "/api/fo/roster/duty", {"doctorId": doc, "date": today.isoformat(), "kind": "ON_CALL", "start": "20:00", "end": "08:00", "note": "Medicine", "repeatDays": 3}, tok)
d2 = call("POST", "/api/fo/roster/duty", {"doctorId": doc, "date": today.isoformat(), "kind": "ON_CALL"}, tok)
check("duties", d1["made"] == 3 and d2["made"] == 0, (d1, d2))
sql(f"INSERT opd.DoctorLeave (DoctorId, FromDate, ToDate, Reason, CreatedBy) VALUES ({doc}, DATEADD(day, 1, CAST(GETDATE() AS date)), DATEADD(day, 1, CAST(GETDATE() AS date)), N'Conference', 'ci')")
ro = call("GET", f"/api/fo/roster?from={today.isoformat()}&days=7", token=fd)
me = [d for d in ro["doctors"] if d["id"] == doc][0]
check("roster", len(me["days"]) == 7 and me["days"][0]["duties"][0]["kind"] == "ON_CALL" and me["days"][1]["leave"] == "Conference" and len(me["days"][3]["duties"]) == 0, me["days"][:2])
call("POST", f"/api/fo/roster/duty/remove?id={me['days'][2]['duties'][0]['id']}", {}, tok, expect=204)

# ---- health check-up packages
call("POST", "/api/fo/checkup/packages", {"name": "Basic health check", "price": 1500, "items": [{"name": "CBC"}]}, fd, expect=403)
call("POST", "/api/fo/checkup/packages", {"name": "Basic health check", "price": 1500, "items": []}, tok, expect=400)
pk = call("POST", "/api/fo/checkup/packages", {"name": "Basic health check", "price": 1500, "forGender": "A", "fasting": True, "dailyLimit": 2,
          "items": [{"name": "Fasting blood sugar", "station": "Sample room"}, {"name": "CBC", "station": "Sample room"}, {"name": "ECG", "station": "Cardiology"}, {"name": "Physician review", "station": "OPD 4"}]}, tok)
wpk = call("POST", "/api/fo/checkup/packages", {"name": "Women's wellness", "price": 3500, "forGender": "F", "minAge": 30, "items": [{"name": "Pap smear"}]}, tok)
pl = call("GET", "/api/fo/checkup/packages", token=fd)
check("packages", any(p["id"] == pk["id"] and len(p["items"]) == 4 and p["fasting"] for p in pl), pl)
call("POST", "/api/fo/checkup/book", {"uhid": P, "packageId": wpk["id"], "date": tomorrow}, fd, expect=400)    # P is a man
call("POST", "/api/fo/checkup/book", {"uhid": P, "packageId": pk["id"], "date": (today - datetime.timedelta(days=1)).isoformat()}, fd, expect=400)
b1 = call("POST", "/api/fo/checkup/book", {"uhid": P, "packageId": pk["id"], "date": today.isoformat(), "arriveTime": "08:00", "company": "Acme Ltd"}, fd)
call("POST", "/api/fo/checkup/book", {"uhid": P, "packageId": pk["id"], "date": today.isoformat()}, fd, expect=400)    # one a day
b2 = call("POST", "/api/fo/checkup/book", {"name": "Ramesh Gupta", "mobile": "9829012345", "packageId": pk["id"], "date": today.isoformat()}, fd)
call("POST", "/api/fo/checkup/book", {"name": "Third", "mobile": "9829012346", "packageId": pk["id"], "date": today.isoformat()}, fd, expect=400)    # full
check("booked", b1["bookingNo"].startswith("HC/"), b1)
call("POST", f"/api/fo/checkup/arrive?id={b2['id']}", {}, fd, expect=400)
call("POST", f"/api/fo/checkup/arrive?id={b2['id']}", {"uhid": Q}, fd, expect=204)
call("POST", f"/api/fo/checkup/arrive?id={b1['id']}", {}, fd, expect=204)
one = call("GET", f"/api/fo/checkup?id={b1['id']}", token=fd)
check("steps made", len(one["steps"]) == 4 and one["booking"]["status"] == "ARRIVED", one)
call("POST", f"/api/fo/checkup/complete?id={b1['id']}", None, fd, expect=400)
for s in one["steps"][:3]: call("POST", f"/api/fo/checkup/step?id={b1['id']}", {"stepId": s["id"], "status": "DONE"}, fd)
call("POST", f"/api/fo/checkup/step?id={b1['id']}", {"stepId": one["steps"][3]["id"], "status": "SKIPPED"}, fd, expect=400)
st = call("POST", f"/api/fo/checkup/step?id={b1['id']}", {"stepId": one["steps"][3]["id"], "status": "SKIPPED", "note": "Doctor on leave; review tomorrow"}, fd)
check("all checks done", st["left"] == 0)
call("POST", f"/api/fo/checkup/complete?id={b1['id']}", None, fd, expect=204)
b3 = call("POST", "/api/fo/checkup/book", {"uhid": P, "packageId": pk["id"], "date": tomorrow}, fd)
call("POST", f"/api/fo/checkup/noshow?id={b3['id']}", None, fd, expect=400)
call("POST", f"/api/fo/checkup/cancel?id={b3['id']}", {"reason": "Travelling"}, fd, expect=204)
day = call("GET", f"/api/fo/checkups?date={today.isoformat()}", token=fd)
check("day list", len(day["rows"]) == 2 and day["counts"][0]["booked"] == 2, day["counts"])
t = call("GET", "/api/tasks?keys=fo.checkups", token=fd)
check("task: check-ups today", t.get("fo.checkups") == 1, t)

# ---- home care
call("POST", "/api/fo/home/book", {"uhid": P, "service": "X", "date": today.isoformat()}, fd, expect=400)
call("POST", "/api/fo/home/book", {"uhid": P, "service": "SAMPLE", "date": today.isoformat(), "from": "11:00", "to": "09:00"}, fd, expect=400)
h1 = call("POST", "/api/fo/home/book", {"uhid": P, "service": "SAMPLE", "details": "CBC, LFT", "date": today.isoformat(), "from": "09:00", "to": "11:00", "charges": 200, "address": "12 MI Road", "pin": "302001"}, fd)
h2 = call("POST", "/api/fo/home/book", {"uhid": Q, "service": "INJECTION", "date": today.isoformat()}, fd)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "ON_THE_WAY"}, fd, expect=400)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "ASSIGNED", "assignedTo": "nobody"}, fd, expect=400)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "ASSIGNED", "assignedTo": "cifd"}, fd, expect=204)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "ON_THE_WAY"}, fd, expect=204)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "DONE"}, fd, expect=400)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "DONE", "outcome": "2 samples collected"}, fd, expect=204)
call("POST", f"/api/fo/home/update?id={h1['id']}", {"status": "CANCELLED", "reason": "x"}, fd, expect=400)
hv = call("GET", f"/api/fo/home?date={today.isoformat()}", token=fd)
check("home visits", [x["status"] for x in hv["rows"] if x["id"] == h1["id"]] == ["DONE"] and len(hv["rows"]) == 2 and hv["staff"], [x["status"] for x in hv["rows"]])
mine = call("GET", f"/api/fo/home?date={today.isoformat()}&mine=1", token=fd)
check("my visits", [x["id"] for x in mine["rows"]] == [h1["id"]])
t = call("GET", "/api/tasks?keys=fo.homecare", token=fd)
check("task: home visits", t.get("fo.homecare") == 1, t)

# ---- registration queue
t1 = call("POST", "/api/fo/token", {"purpose": "NEW", "name": "Sita", "mobile": "9829011122"}, fd)
t2 = call("POST", "/api/fo/token", {"purpose": "NEW"}, fd)
t3 = call("POST", "/api/fo/token", {"purpose": "BILLING", "priority": True, "priorityNote": "Senior citizen"}, fd)
call("POST", "/api/fo/token", {"purpose": "NEW", "mobile": "123"}, fd, expect=400)
check("tokens", (t1["token"], t2["token"], t3["token"]) == ("R001", "R002", "B001") and t2["ahead"] == 1, (t1, t2, t3))
call("POST", "/api/fo/token/call", {}, fd, expect=400)
c1 = call("POST", "/api/fo/token/call", {"counter": "1"}, fd)
check("priority first", c1["token"] == "B001", c1)
c2 = call("POST", "/api/fo/token/call", {"counter": "2", "purpose": "NEW"}, fd)
check("by purpose, oldest first", c2["token"] == "R001", c2)
disp = call("GET", "/api/fo/tokens/display", token=fd)
check("display", disp["called"][0]["token"] == "R001" and disp["called"][0]["counter"] == "2" and disp["waiting"][0]["count"] == 1, disp)
call("POST", f"/api/fo/token/done?id={c2['id']}", {"status": "DONE", "uhid": P}, fd, expect=204)
call("POST", f"/api/fo/token/done?id={c1['id']}", {"status": "NOSHOW"}, fd, expect=204)
again = call("POST", "/api/fo/token/call", {"counter": "1", "tokenId": c1["id"]}, fd)
qq = call("GET", "/api/fo/tokens", token=fd)
r1 = [r for r in qq["rows"] if r["id"] == c2["id"]][0]; r3 = [r for r in qq["rows"] if r["id"] == c1["id"]][0]
check("queue", r1["status"] == "DONE" and r1["uhid"] == P and r3["callCount"] == 2 and qq["stats"]["waiting"] == 1 and qq["stats"]["served"] == 1, (r1, r3, qq["stats"]))
t = call("GET", "/api/tasks?keys=fo.regq", token=fd)
check("task: waiting at registration", t.get("fo.regq") == 1, t)

json.dump({"p": P, "b1": b1["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
