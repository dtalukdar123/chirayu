"""CI only: change 100 HR onboarding and time against a fresh database (see db-test.yml)."""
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
from datetime import date, datetime, timedelta, timezone
T = (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)).date()
W0 = T - timedelta(days=T.weekday() + 21)
if (W0 + timedelta(days=6)).month != W0.month: W0 -= timedelta(days=7)
D = [W0 + timedelta(days=i) for i in range(7)]          # Monday .. Sunday, all in one month, at least two weeks back
ds = lambda d: d.isoformat()
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
sql(f"INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy) VALUES ({fac}, 'CI-NUR', N'Nursing (CI)', 'CLINICAL', 'ci')")
dep2 = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-NUR'")[0])
doj2, doj3 = T - timedelta(days=170), T - timedelta(days=40)
def emp(code, first, last, g, d, doj, cat, rep="NULL", prob="NULL"):
    sql(f"""INSERT hr.Employee (FacilityId, EmpCode, FirstName, LastName, GenderCode, DepartmentId, DesignationCode, StaffCategoryCode, DateOfJoining, ReportsToEmployeeId, ProbationStatus, CreatedBy)
            VALUES ({fac}, '{code}', N'{first}', N'{last}', '{g}', {d}, NULL, '{cat}', '{doj}', {rep}, {prob}, 'ci')""")
    return int(sql(f"SELECT EmployeeId FROM hr.Employee WHERE EmpCode = '{code}'")[0])
E1 = emp("CIE001", "Asha", "Head", "F", dep, "2024-01-01", "MEDICAL", prob="'CONFIRMED'")
E2 = emp("CIE002", "Neha", "Nurse", "F", dep, doj2, "NURSING", rep=E1)
E3 = emp("CIE003", "Ravi", "Tech", "M", dep, doj3, "PARAMED", rep=E1)
E4 = emp("CIE004", "Om", "Other", "M", dep2, "2025-06-01", "NURSING", prob="'CONFIRMED'")
E5 = emp("CIE005", "Hari", "Hrofficer", "M", dep, "2023-04-01", "ADMIN", rep=E1, prob="'CONFIRMED'")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIHR', N'CI HR time office', 'ci'), ('CIHEAD', N'CI head', 'ci'), ('CISTAFF', N'CI staff', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT r.RoleId, v.p FROM sec.Role r JOIN (VALUES ('CIHR', 'hr.time.manage'), ('CIHEAD', 'hr.roster'), ('CISTAFF', 'patient.view')) v(c, p) ON v.c = r.Code;")
hrm = user("cihrm", "CIHR"); head = user("cihead", "CIHEAD"); nurse = user("cinurse", "CISTAFF"); tech = user("citech", "CISTAFF")
sql(f"UPDATE sec.AppUser SET EmployeeId = {E1} WHERE Username = 'cihead'; UPDATE sec.AppUser SET EmployeeId = {E2} WHERE Username = 'cinurse'; UPDATE sec.AppUser SET EmployeeId = {E3} WHERE Username = 'citech'; UPDATE sec.AppUser SET EmployeeId = {E5} WHERE Username = 'admin';")
check("time office to HR roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission rp WHERE rp.PermissionCode = 'hr.hiring.manage' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'hr.time.manage')")[0]) == 0)

# ---- set-up
st = call("GET", "/api/hr/time/setup", token=nurse)
check("setup for staff", st["can"] == {"manage": False, "view": False, "roster": False} and st["me"]["id"] == E2 and len(st["shifts"]) == 4 and [t["code"] for t in st["leaveTypes"]] == ["CL", "SL", "EL", "ML", "CO", "LWP"]
      and st["settings"]["weeklyOff"] == 7 and len(st["inductionItems"]) == 12, (st["can"], st["settings"]))
sh = {s["code"]: s["id"] for s in st["shifts"]}
call("PUT", "/api/hr/time/settings", {"weeklyOff": 7}, nurse, expect=403)
call("PUT", "/api/hr/time/settings", {"weeklyOff": 7, "presentPct": 50, "halfPct": 60}, hrm, expect=400)
call("PUT", "/api/hr/time/settings", {"weeklyOff": 7, "defaultShiftId": sh["SH001"], "probationMonths": 6, "presentPct": 75, "halfPct": 40}, hrm, expect=204)
call("POST", "/api/hr/time/shifts", {"name": "Bad", "start": "08:00", "end": "08:00"}, hrm, expect=400)
ld = call("POST", "/api/hr/time/shifts", {"name": "Long day", "start": "08:00", "end": "20:00", "breakMinutes": 60, "graceMinutes": 15, "color": "#e87ba4"}, hrm)
check("new shift code", sql(f"SELECT Code FROM hr.Shift WHERE ShiftId = {ld['id']}")[0] == "SH005")
call("POST", "/api/hr/time/holidays", {"date": ds(D[3]), "name": "CI festival", "kind": "FESTIVAL"}, hrm)
call("POST", "/api/hr/time/holidays", {"date": ds(D[3]), "name": "Again"}, hrm, expect=409)
call("POST", "/api/hr/time/leave-types", {"code": "STL", "name": "Study leave", "daysPerYear": 10, "accrual": "YEARLY"}, hrm)
call("POST", "/api/hr/time/leave-types", {"code": "CL", "name": "Dup", "daysPerYear": 1}, hrm, expect=400)

# ---- induction
call("GET", "/api/hr/time/induction", token=nurse, expect=403)
ind = {r["id"]: r for r in call("GET", "/api/hr/time/induction", token=hrm)}
check("new joiners listed", E3 in ind and E2 in ind and E1 not in ind and ind[E2]["items"] == 12 and ind[E3]["items"] == 11 and ind[E3]["done"] == 0 and ind[E2]["overdue"] == 12, ind)
one = call("GET", f"/api/hr/time/induction/one?employeeId={E3}", token=hrm)
item = one["items"][0]["id"]
call("POST", "/api/hr/time/induction/tick", {"employeeId": E3, "itemId": item, "done": True, "note": "Card 1234"}, nurse, expect=403)
call("POST", "/api/hr/time/induction/tick", {"employeeId": E3, "itemId": item, "done": True, "note": "Card 1234"}, hrm, expect=204)
bls = int(sql(f"SELECT ItemId FROM hr.InductionItem WHERE FacilityId = {fac} AND StaffCategoryCode = 'NURSING'")[0])
call("POST", "/api/hr/time/induction/tick", {"employeeId": E3, "itemId": bls, "done": True}, hrm, expect=404)    # not for his category
one = call("GET", f"/api/hr/time/induction/one?employeeId={E3}", token=hrm)
check("ticked", one["items"][0]["doneBy"] == "cihrm" and one["items"][0]["note"] == "Card 1234" and len(one["items"]) == 11, one["items"][0])
t = call("GET", "/api/tasks?keys=hr.induct,hr.probation", token=hrm)
check("tasks: induction and probation", t.get("hr.induct", 0) >= 1 and t.get("hr.probation") == 1, t)

# ---- probation
pr = call("GET", "/api/hr/time/probation", token=hrm)
check("probation due", [r["id"] for r in pr["rows"]] == [E2] and pr["months"] == 6, pr["rows"])
check("probation all", sorted(r["id"] for r in call("GET", "/api/hr/time/probation?show=all", token=hrm)["rows"]) == sorted([E2, E3]))
call("POST", "/api/hr/time/probation/decide", {"employeeId": E2, "decision": "EXTEND", "months": 3}, hrm, expect=400)
call("POST", "/api/hr/time/probation/decide", {"employeeId": E2, "decision": "EXTEND", "months": 3, "remarks": "x"}, nurse, expect=403)
end2 = date(doj2.year + (doj2.month + 5) // 12, (doj2.month + 5) % 12 + 1, 1)
x = call("POST", "/api/hr/time/probation/decide", {"employeeId": E2, "decision": "EXTEND", "months": 3, "rating": 3, "remarks": "Needs more practice on the ward"}, hrm)
check("extended", x["decision"] == "EXTEND" and x["months"] == 3 and sql(f"SELECT ProbationStatus FROM hr.Employee WHERE EmployeeId = {E2}")[0] == "EXTENDED"
      and x["endDateAfter"] > x["endDateBefore"], x)
x = call("POST", "/api/hr/time/probation/decide", {"employeeId": E2, "decision": "CONFIRM", "rating": 4, "remarks": "Good progress", "effectiveOn": ds(T)}, hrm)
check("confirmed", sql(f"SELECT CONCAT(ProbationStatus, '|', CONVERT(char(10), ConfirmedOn, 23)) FROM hr.Employee WHERE EmployeeId = {E2}")[0] == f"CONFIRMED|{T}", x)
call("POST", "/api/hr/time/probation/decide", {"employeeId": E2, "decision": "END", "remarks": "x"}, hrm, expect=409)
check("decided list", len(call("GET", "/api/hr/time/probation", token=hrm)["decided"]) == 2)

# ---- roster
call("GET", f"/api/hr/time/roster?departmentId={dep}&from={ds(D[0])}", token=nurse, expect=403)
call("GET", f"/api/hr/time/roster?departmentId={dep2}&from={ds(D[0])}", token=head, expect=403)
r = call("GET", f"/api/hr/time/roster?from={ds(D[0])}", token=head)
check("roster of my department", r["departmentId"] == dep and sorted(e["id"] for e in r["employees"]) == sorted([E1, E2, E3, E5]) and r["canEdit"], r["employees"])
cells = [(E2, 0, sh["SH002"], False), (E2, 1, sh["SH004"], False), (E2, 2, None, True), (E2, 3, sh["SH001"], False), (E3, 0, sh["SH001"], False), (E3, 1, sh["SH001"], False)]
call("PUT", "/api/hr/time/roster", {"cells": [{"employeeId": E4, "date": ds(D[0]), "shiftId": sh["SH001"], "off": False, "clear": False}]}, head, expect=400)
call("PUT", "/api/hr/time/roster", {"cells": [{"employeeId": e, "date": ds(D[i]), "shiftId": s, "off": o, "clear": False} for e, i, s, o in cells]}, head)
r = call("GET", f"/api/hr/time/roster?from={ds(D[0])}", token=head)
check("roster saved", len(r["cells"]) == 6 and any(c["employeeId"] == E2 and c["date"] == ds(D[2]) and c["shiftId"] is None for c in r["cells"]) and r["holidays"][0]["date"] == ds(D[3]), r["cells"])
cp = call("POST", "/api/hr/time/roster/copy", {"fromDate": ds(D[0]), "toDate": ds(D[0] + timedelta(days=7)), "days": 7}, head)
check("roster copied", cp["copied"] == 6, cp)

# ---- punches
t = lambda d, hm: f"{ds(d)} {hm}"
rows = [{"code": "CIE002", "at": t(D[0], "07:58"), "device": "Gate 1"}, {"code": "CIE002", "at": D[0].strftime("%d/%m/%Y") + " 14:05"},
        {"code": "CIE002", "at": D[1].strftime("%d-%m-%Y") + " 20:20:00"}, {"code": "CIE002", "at": t(D[2], "08:01")},
        {"code": "CIE002", "at": t(D[3], "09:00")}, {"code": "CIE002", "at": t(D[4], "09:05")}, {"code": "CIE002", "at": t(D[4], "13:00")},
        {"code": "CIE003", "at": t(D[0], "08:55")}, {"code": "CIE003", "at": t(D[0], "08:55")}, {"code": "CIE003", "at": t(D[0], "17:10")},
        {"code": "ZZ999", "at": t(D[0], "09:00")}, {"code": "CIE003", "at": "garbage"}]
call("POST", "/api/hr/time/punches/import", {"fileName": "x.csv", "rows": rows}, head, expect=403)
im = call("POST", "/api/hr/time/punches/import", {"fileName": "device.csv", "rows": rows}, hrm)
check("punch import", (im["total"], im["added"], im["duplicates"], im["unmatched"], im["unreadable"], im["unmatchedCodes"]) == (12, 9, 1, 1, 1, ["ZZ999"]), im)
im = call("POST", "/api/hr/time/punches/import", {"fileName": "device.csv", "rows": rows[:3]}, hrm)
check("import again adds nothing", im["added"] == 0 and im["duplicates"] == 3, im)
check("imports listed", call("GET", "/api/hr/time/punches/imports", token=hrm)[0]["fileName"] == "device.csv")

# ---- leave
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": 0, "from": ds(D[5]), "reason": "x"}, nurse, expect=400)
lt = {x["code"]: x["id"] for x in st["leaveTypes"]}
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["CL"], "from": ds(D[5]), "to": ds(D[5]), "reason": "Family function"}, nurse, expect=400)   # too far back for self
a1 = call("POST", "/api/hr/time/leave/apply", {"employeeId": E2, "leaveTypeId": lt["CL"], "from": ds(D[5]), "to": ds(D[5]), "reason": "Family function"}, hrm)
check("HR applies for the employee", a1["days"] == 1 and a1["leaveNo"].startswith("LV/"), a1)
call("POST", "/api/hr/time/leave/apply", {"employeeId": E2, "leaveTypeId": lt["CL"], "from": ds(D[5]), "to": ds(D[5]), "reason": "again"}, hrm, expect=409)
pend = call("GET", "/api/hr/time/leave/list?scope=approve", token=head)
check("waiting for the reporting officer", [p["id"] for p in pend] == [a1["id"]] and pend[0]["approver"] == "Asha Head", pend)
check("task: leave to approve", call("GET", "/api/tasks?keys=hr.leaveme", token=head).get("hr.leaveme") == 1)
call("POST", f"/api/hr/time/leave/decide?id={a1['id']}", {"approve": True}, tech, expect=403)
call("POST", f"/api/hr/time/leave/decide?id={a1['id']}", {"approve": True}, nurse, expect=403)
call("POST", f"/api/hr/time/leave/decide?id={a1['id']}", {"approve": True}, head)
call("POST", f"/api/hr/time/leave/decide?id={a1['id']}", {"approve": True}, head, expect=409)
# future casual leave: three working days, Sundays and holidays left out
f0 = T + timedelta(days=10)
while f0.weekday() == 6: f0 += timedelta(days=1)
span = [f0 + timedelta(days=i) for i in range(4)]
workdays = [d for d in span if d.weekday() != 6]
end = span[-1] if len(workdays) <= 3 else span[2]
want = len([d for d in [f0 + timedelta(days=i) for i in range((end - f0).days + 1)] if d.weekday() != 6])
fut = call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["CL"], "from": ds(f0), "to": ds(end), "reason": "Travel", "contact": "9829011122"}, nurse)
check("days without weekly off", fut["days"] == want, (fut, want, f0, end))
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["CL"], "from": ds(f0), "to": ds(f0), "reason": "x"}, nurse, expect=409)
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["CL"], "from": ds(T + timedelta(days=40)), "to": ds(T + timedelta(days=45)), "reason": "x"}, nurse, expect=400)   # more than 3 at a time
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["EL"], "from": ds(T + timedelta(days=2)), "reason": "x"}, nurse, expect=400)   # 7 days notice
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["ML"], "from": ds(T + timedelta(days=60)), "reason": "x"}, tech, expect=400)  # not for him
def earned(days, doj, year, monthly=False):
    first = 1 if doj.year < year else (doj.month if doj.day <= 15 else doj.month + 1)
    if doj.year > year: return 0
    if monthly:
        last = 12 if year < T.year else (0 if year > T.year else T.month - 1)
        return round(days * max(0, last - first + 1) / 12 * 2) / 2
    return 0 if first > 12 else round(days * (13 - first) / 12 * 2 + 1e-9) / 2
yr = D[5].year
mine = call("GET", f"/api/hr/time/leave/mine?year={yr}", token=nurse)
cl = next(b for b in mine["balances"] if b["code"] == "CL")
pending_cl = want if f0.year == yr else 0
check("casual leave balance", cl["earned"] == earned(12, doj2, yr) and cl["taken"] == 1 and cl["pending"] == pending_cl and cl["available"] == cl["earned"] - 1 - pending_cl
      and not any(b["code"] == "ML" for b in mine["balances"] if not b["eligible"]) and mine["employee"]["approver"] == "Asha Head", (cl, doj2))
check("maternity only for women", next(b for b in call("GET", f"/api/hr/time/leave/mine?year={yr}", token=tech)["balances"] if b["code"] == "ML")["eligible"] is False)
call("POST", f"/api/hr/time/leave/cancel?id={fut['id']}", {"reason": "Plans changed"}, tech, expect=403)
call("POST", f"/api/hr/time/leave/cancel?id={fut['id']}", {"reason": "Plans changed"}, nurse, expect=204)
call("POST", f"/api/hr/time/leave/cancel?id={fut['id']}", {"reason": "again"}, nurse, expect=409)
l20 = T + timedelta(days=20)
if l20.weekday() == 6: l20 += timedelta(days=1)
lw = call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["LWP"], "from": ds(l20), "reason": "Personal"}, tech)
call("POST", f"/api/hr/time/leave/decide?id={lw['id']}", {"approve": False}, head, expect=400)
call("POST", f"/api/hr/time/leave/decide?id={lw['id']}", {"approve": False, "note": "Ward short of staff"}, head)
check("not approved", sql(f"SELECT CONCAT(Status, '|', DecisionNote) FROM hr.LeaveApplication WHERE LeaveId = {lw['id']}")[0] == "REJECTED|Ward short of staff")
call("PUT", "/api/hr/time/leave/opening", {"employeeId": E2, "leaveTypeId": lt["EL"], "year": T.year, "opening": 50}, hrm, expect=400)
call("PUT", "/api/hr/time/leave/opening", {"employeeId": E2, "leaveTypeId": lt["EL"], "year": T.year, "opening": 10, "adjust": 2}, hrm, expect=400)
call("PUT", "/api/hr/time/leave/opening", {"employeeId": E2, "leaveTypeId": lt["EL"], "year": T.year, "opening": 10, "adjust": 2, "note": "Two comp-offs"}, hrm, expect=204)
el = next(b for b in call("GET", f"/api/hr/time/leave/mine?employeeId={E2}&year={T.year}", token=hrm)["balances"] if b["code"] == "EL")
check("earned leave with opening", el["opening"] == 10 and el["adjust"] == 2 and el["earned"] == earned(18, doj2, T.year, True) and el["available"] == 12 + el["earned"], el)
call("GET", f"/api/hr/time/leave/mine?employeeId={E2}", token=tech, expect=403)
allv = call("GET", f"/api/hr/time/leave/list?scope=all&from={ds(D[0])}&to={ds(T + timedelta(days=60))}", token=hrm)
check("all leave for HR", len(allv) == 3, [(a["leaveNo"], a["status"]) for a in allv])
call("GET", "/api/hr/time/leave/list?scope=all", token=head, expect=403)

# ---- attendance
call("POST", "/api/hr/time/attendance/process", {"from": ds(D[0]), "to": ds(D[6])}, head, expect=403)
call("POST", "/api/hr/time/attendance/process", {"from": ds(T), "to": ds(T + timedelta(days=1))}, hrm, expect=400)
pr = call("POST", "/api/hr/time/attendance/process", {"from": ds(D[0]), "to": ds(D[6]), "departmentId": dep}, hrm)
check("worked out", pr["employees"] == 4 and pr["days"] >= 21, pr)
def status(e):
    return [sql(f"SELECT CONCAT(Status, '|', LateMinutes, '|', WorkedMinutes) FROM hr.Attendance WHERE EmployeeId = {e} AND WorkDate = '{ds(d)}'")[0] for d in D]
s2 = status(E2)
check("nurse's week", [x.split("|")[0] for x in s2] == ["PRESENT", "PRESENT", "OFF", "MISSING", "HALF", "LEAVE", "OFF"] and s2[1].split("|")[1] == "20" and s2[0].split("|")[2] == "367" and s2[4].split("|")[2] == "205", s2)
s3 = [x.split("|")[0] for x in status(E3)]
check("tech's week", s3 == ["PRESENT", "ABSENT", "ABSENT", "HOLIDAY", "ABSENT", "ABSENT", "OFF"], s3)
call("PUT", "/api/hr/time/attendance", {"employeeId": E2, "date": ds(D[3]), "status": "PRESENT", "inAt": "09:00", "outAt": "17:00", "remarks": "Forgot to punch out"}, nurse, expect=403)
call("PUT", "/api/hr/time/attendance", {"employeeId": E2, "date": ds(D[3]), "status": "PRESENT", "inAt": "09:00", "outAt": "17:00"}, hrm, expect=400)
call("PUT", "/api/hr/time/attendance", {"employeeId": E2, "date": ds(D[3]), "status": "PRESENT", "inAt": "09:00", "outAt": "17:00", "remarks": "Forgot to punch out"}, hrm, expect=204)
pr = call("POST", "/api/hr/time/attendance/process", {"from": ds(D[0]), "to": ds(D[6]), "departmentId": dep}, hrm)
check("correction kept", pr["kept"] == 1 and sql(f"SELECT CONCAT(Status, '|', IsManual, '|', WorkedMinutes) FROM hr.Attendance WHERE EmployeeId = {E2} AND WorkDate = '{ds(D[3])}'")[0] == "PRESENT|1|480", pr)
lw2 = call("POST", "/api/hr/time/leave/apply", {"employeeId": E3, "leaveTypeId": lt["LWP"], "from": ds(D[4]), "to": ds(D[4]), "reason": "Was unwell"}, hrm)
call("POST", f"/api/hr/time/leave/decide?id={lw2['id']}", {"approve": True}, head)
check("approved leave marks the day", sql(f"SELECT Status FROM hr.Attendance WHERE EmployeeId = {E3} AND WorkDate = '{ds(D[4])}'")[0] == "LEAVE")
day1 = call("GET", f"/api/hr/time/attendance?date={ds(D[1])}", token=head)
check("day view for the head", day1["departmentId"] == dep and {r["employeeId"]: r["status"] for r in day1["rows"]}[E2] == "PRESENT"
      and next(r for r in day1["rows"] if r["employeeId"] == E2)["late"] == 20, day1)
call("GET", f"/api/hr/time/attendance?date={ds(D[1])}", token=tech, expect=403)
mon = D[0].strftime("%Y-%m")
mu = call("GET", f"/api/hr/time/muster?month={mon}&departmentId={dep}", token=hrm)
r2 = next(r for r in mu["rows"] if r["id"] == E2)
check("muster totals", (r2["present"], r2["half"], r2["leave"], r2["off"], r2["absent"], r2["missing"], r2["lateDays"], r2["payable"]) == (3, 1, 1, 2, 0, 0, 1, 6.5), r2)
r3 = next(r for r in mu["rows"] if r["id"] == E3)
check("unpaid leave not paid", (r3["leave"], r3["holiday"], r3["payable"]) == (1, 1, 3), r3)
me = call("GET", f"/api/hr/time/muster?month={mon}&mine=1", token=nurse)
check("my muster", [r["id"] for r in me["rows"]] == [E2] and me["rows"][0]["cells"][D[0].day - 1]["s"] == "PRESENT", me["rows"][0]["cells"][:3])
call("GET", f"/api/hr/time/muster?month={mon}&departmentId={dep}", token=nurse, expect=403)
emps = call("GET", "/api/hr/time/employees?q=CIE00", token=hrm)
check("employee search", len(emps) == 5, emps)
call("GET", "/api/hr/time/employees?q=CIE00", token=nurse, expect=403)
# leave waiting for the screens
call("POST", "/api/hr/time/leave/apply", {"leaveTypeId": lt["CL"], "from": ds(f0), "to": ds(f0), "reason": "Wedding in the family"}, nurse)

json.dump({"dep": dep, "W0": ds(D[0]), "D1": ds(D[1]), "mon": mon, "E3": E3}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
