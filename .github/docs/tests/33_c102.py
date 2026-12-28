"""CI only: change 102 HRMS growth and separation against a fresh database (see db-test.yml)."""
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
from decimal import Decimal as Dm, ROUND_HALF_UP
from datetime import date, datetime, timedelta, timezone
import calendar
T = (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)).date()
R0 = lambda x: int(Dm(str(x)).quantize(Dm("1"), rounding=ROUND_HALF_UP))
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
sql(f"INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy) VALUES ({fac}, 'CI-ICU', N'Critical care (CI)', 'CLINICAL', 'ci')")
dep2 = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-ICU'")[0])
def emp(code, first, doj, rep="NULL", cat="ADMIN", des="NULL"):
    sql(f"INSERT hr.Employee (FacilityId, EmpCode, FirstName, LastName, GenderCode, DepartmentId, DesignationCode, StaffCategoryCode, DateOfJoining, ReportsToEmployeeId, ProbationStatus, CreatedBy)"
        f" VALUES ({fac}, '{code}', N'{first}', N'Ci', 'F', {dep}, {des}, '{cat}', '{doj}', {rep}, 'CONFIRMED', 'ci')")
    return int(sql(f"SELECT EmployeeId FROM hr.Employee WHERE EmpCode = '{code}'")[0])
DOJ_B = date(T.year - 6, T.month, 1) - timedelta(days=20)
A = emp("PPL001", "Asha", "2020-01-01", des="'PROF'")
B = emp("PPL002", "Bhavna", DOJ_B.isoformat(), A, "NURSING")
C = emp("PPL003", "Charu", (T - timedelta(days=30)).isoformat(), A, "NURSING")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIHR', N'CI HR', 'ci'), ('CIPLAIN', N'CI plain', 'ci'), ('CIIT', N'CI IT', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT r.RoleId, v.p FROM sec.Role r JOIN (VALUES ('CIHR', 'hr.people.manage'), ('CIPLAIN', 'patient.view'), ('CIIT', 'hr.nodues')) v(c, p) ON v.c = r.Code;")
hr = user("cihr", "CIHR"); ua = user("ciasha", "CIPLAIN"); ub = user("cibhavna", "CIPLAIN"); uc = user("cicharu", "CIPLAIN"); it = user("ciit", "CIIT")
sql(f"UPDATE sec.AppUser SET EmployeeId = {A} WHERE Username = 'ciasha'; UPDATE sec.AppUser SET EmployeeId = {B} WHERE Username = 'cibhavna'; UPDATE sec.AppUser SET EmployeeId = {C} WHERE Username = 'cicharu';")
json.dump({"A": A, "B": B, "C": C}, open("/tmp/ci-ids.json", "w"))

st = call("GET", "/api/hr/people/setup", token=hr)
check("setup", st["can"]["manage"] and st["can"]["view"] and len(st["areas"]) == 5 and len(st["credentialTypes"]) == 9, st["can"])
check("staff setup", call("GET", "/api/hr/people/setup", token=ub)["can"]["view"] is False and call("GET", "/api/hr/people/setup", token=ub)["me"] == B)
call("GET", "/api/hr/people/cycles", token=ub, expect=403)
check("employee search", [e["id"] for e in call("GET", "/api/hr/people/employees?q=PPL00", token=hr)] == [A, B, C])

# ---- appraisals
call("POST", "/api/hr/people/cycles", {"name": "x", "periodFrom": T.isoformat(), "periodTo": (T - timedelta(days=5)).isoformat()}, hr, expect=400)
cy = call("POST", "/api/hr/people/cycles", {"name": "Annual CI", "periodFrom": (T - timedelta(days=365)).isoformat(), "periodTo": T.isoformat(), "selfDue": (T + timedelta(days=7)).isoformat()}, hr)
al = {a["employeeId"]: a for a in call("GET", f"/api/hr/people/appraisals?scope=all&cycleId={cy['id']}", token=hr)}
check("cycle has the right people", A in al and B in al and C not in al and al[B]["managerId"] == A, list(al))
ab = call("GET", "/api/hr/people/appraisals?scope=mine", token=ub)[0]
check("task: self review", call("GET", "/api/tasks?keys=hr.apprself", token=ub).get("hr.apprself") == 1)
call("POST", f"/api/hr/people/appraisals/self?id={ab['id']}", {"ratings": [4, 4, 5], "comments": "x"}, ub, expect=400)
call("POST", f"/api/hr/people/appraisals/self?id={ab['id']}", {"ratings": [4, 4, 5, 3, 4], "comments": "Good year"}, ua, expect=403)
call("POST", f"/api/hr/people/appraisals/self?id={ab['id']}", {"ratings": [4, 4, 5, 3, 4], "comments": "Good year"}, ub, expect=204)
call("POST", f"/api/hr/people/appraisals/self?id={ab['id']}", {"ratings": [4, 4, 5, 3, 4], "comments": "again"}, ub, expect=409)
check("team waits for the officer", [a["id"] for a in call("GET", "/api/hr/people/appraisals?scope=team", token=ua) if a["status"] == "MANAGER"] == [ab["id"]]
      and call("GET", "/api/tasks?keys=hr.apprteam", token=ua).get("hr.apprteam") == 1)
call("POST", f"/api/hr/people/appraisals/manager?id={ab['id']}", {"ratings": [4, 4, 4, 4, 4], "comments": "Fine"}, uc, expect=403)
call("POST", f"/api/hr/people/appraisals/manager?id={ab['id']}", {"ratings": [4, 5, 4, 4, 4], "comments": "Reliable nurse"}, ua, expect=204)
call("POST", f"/api/hr/people/appraisals/final?id={ab['id']}", {"finalRating": 4, "recommendation": "INCREMENT"}, hr, expect=400)
call("POST", f"/api/hr/people/appraisals/final?id={ab['id']}", {"finalRating": 4.2, "recommendation": "INCREMENT", "incrementPct": 8}, ua, expect=403)
call("POST", f"/api/hr/people/appraisals/final?id={ab['id']}", {"finalRating": 4.2, "recommendation": "INCREMENT", "incrementPct": 8, "comments": "ok"}, hr, expect=204)
aa = call("GET", "/api/hr/people/appraisals?scope=all&cycleId=%d" % cy["id"], token=hr)
check("A without officer goes to HR", next(a for a in aa if a["employeeId"] == A)["status"] == "SELF")
call("POST", f"/api/hr/people/appraisals/self?id={al[A]['id']}", {"ratings": [3, 3, 3, 3, 3], "comments": "ok"}, ua, expect=204)
aa = {a["employeeId"]: a for a in call("GET", "/api/hr/people/appraisals?scope=all&cycleId=%d" % cy["id"], token=hr)}
check("appraisal states", aa[A]["status"] == "HR" and aa[B]["status"] == "DONE" and aa[B]["finalRating"] == 4.2 and aa[B]["incrementPct"] == 8 and aa[B]["mgrRatings"] == "4,5,4,4,4", aa[B])
cs = next(c for c in call("GET", "/api/hr/people/cycles", token=hr) if c["id"] == cy["id"])
check("cycle counts", (cs["hrPending"], cs["done"]) == (1, 1), cs)
call("POST", f"/api/hr/people/cycles/close?id={cy['id']}", token=hr, expect=204)
call("POST", f"/api/hr/people/appraisals/final?id={al[A]['id']}", {"finalRating": 3, "recommendation": "NONE"}, hr, expect=409)

# ---- credentials and training
ty = {t["name"]: t["id"] for t in st["credentialTypes"]}
bls, ncr = ty["Basic life support (BLS)"], ty["Nursing council registration"]
miss = call("GET", "/api/hr/people/credentials?show=missing", token=hr)
check("missing for nurses", sorted((m["employeeId"], m["typeId"]) for m in miss if m["employeeId"] in (A, B, C)) == sorted([(B, bls), (B, ncr), (C, bls), (C, ncr)]), miss)
call("POST", "/api/hr/people/credentials", {"employeeId": B, "typeId": bls, "issuedOn": (T + timedelta(days=1)).isoformat()}, hr, expect=400)
call("POST", "/api/hr/people/credentials", {"employeeId": B, "typeId": bls, "issuedOn": T.isoformat()}, ub, expect=403)
old = (date(T.year - 2, T.month, 1) + timedelta(days=20))
cr = call("POST", "/api/hr/people/credentials", {"employeeId": B, "typeId": bls, "number": "AHA-1", "issuedBy": "AHA", "issuedOn": old.isoformat()}, hr)
call("POST", "/api/hr/people/credentials", {"employeeId": B, "typeId": ncr, "number": "RNC-77", "issuedOn": "2022-05-01"}, hr)
exp = {(e["employeeId"], e["typeId"]): e for e in call("GET", "/api/hr/people/credentials?show=expiring", token=hr)}
check("BLS expiring", (B, bls) in exp and exp[(B, bls)]["daysLeft"] <= 60 and str(cr["expiresOn"])[:10] == date(old.year + 2, old.month, old.day).isoformat(), exp.get((B, bls)))
check("task: credentials", call("GET", "/api/tasks?keys=hr.creds", token=hr).get("hr.creds") >= 1)
check("mine", sorted(c["typeId"] for c in call("GET", "/api/hr/people/credentials?show=mine", token=ub)) == sorted([bls, ncr]))
call("GET", "/api/hr/people/credentials?show=all", token=ub, expect=403)
call("POST", "/api/hr/people/sessions", {"title": "BLS", "sessionDate": T.isoformat(), "hours": 4, "typeId": bls, "employeeIds": []}, hr, expect=400)
se = call("POST", "/api/hr/people/sessions", {"title": "BLS refresher", "sessionDate": T.isoformat(), "hours": 4, "typeId": bls, "trainer": "Dr CI", "employeeIds": [B, C]}, hr)
fut = call("POST", "/api/hr/people/sessions", {"title": "Fire drill", "sessionDate": (T + timedelta(days=3)).isoformat(), "hours": 1, "employeeIds": [A]}, hr)
call("POST", f"/api/hr/people/sessions/mark?id={fut['id']}", {"attended": [A]}, hr, expect=409)
call("POST", f"/api/hr/people/sessions/mark?id={se['id']}", {"attended": [A]}, hr, expect=400)
mk1 = call("POST", f"/api/hr/people/sessions/mark?id={se['id']}", {"attended": [B, C]}, hr)
mk2 = call("POST", f"/api/hr/people/sessions/mark?id={se['id']}", {"attended": [B]}, hr)
check("training gives BLS", mk1 == {"attended": 2, "credentialsGiven": 2} and mk2["credentialsGiven"] == 0, (mk1, mk2))
exp = {(e["employeeId"], e["typeId"]) for e in call("GET", "/api/hr/people/credentials?show=expiring", token=hr)}
miss = {(m["employeeId"], m["typeId"]) for m in call("GET", "/api/hr/people/credentials?show=missing", token=hr)}
check("renewed and un-marked", (B, bls) not in exp and (C, bls) in miss and (B, bls) not in miss, (exp, miss))
ses = call("GET", f"/api/hr/people/sessions/one?id={se['id']}", token=hr)
check("session", [p["attended"] for p in ses["people"] if p["id"] == B] == [True] and next(s for s in call("GET", "/api/hr/people/sessions", token=hr) if s["id"] == se["id"])["attended"] == 1)
nt = call("POST", "/api/hr/people/credential-types", {"name": "Phlebotomy certificate", "validityMonths": 36, "staffCategoryCode": "NURSING", "mandatory": False}, hr)
call("POST", f"/api/hr/people/credential-types?id={nt['id']}", {"name": "Phlebotomy certificate", "validityMonths": 300}, hr, expect=400)

# ---- transfers and promotions
call("POST", "/api/hr/people/movements", {"employeeId": B, "kind": "TRANSFER", "toDepartmentId": dep, "effectiveOn": T.isoformat(), "reason": "x"}, hr, expect=400)
call("POST", "/api/hr/people/movements", {"employeeId": B, "kind": "TRANSFER", "toDepartmentId": dep2, "effectiveOn": T.isoformat(), "reason": "x"}, ub, expect=403)
mv = call("POST", "/api/hr/people/movements", {"employeeId": B, "kind": "TRANSFER", "toDepartmentId": dep2, "toReportsTo": A, "effectiveOn": T.isoformat(), "reason": "ICU staffing"}, hr)
check("transfer in effect", mv["applied"] and mv["movementNo"].startswith("MV/") and sql(f"SELECT DepartmentId FROM hr.Employee WHERE EmployeeId = {B}")[0] == str(dep2), mv)
call("POST", "/api/hr/people/movements", {"employeeId": C, "kind": "PROMOTION", "effectiveOn": T.isoformat(), "reason": "x"}, hr, expect=400)
pr = call("POST", "/api/hr/people/movements", {"employeeId": C, "kind": "PROMOTION", "toDesignation": "PROF", "effectiveOn": (T + timedelta(days=10)).isoformat(), "reason": "Appraisal"}, hr)
call("POST", "/api/hr/people/movements", {"employeeId": C, "kind": "TRANSFER", "toDepartmentId": dep2, "effectiveOn": T.isoformat(), "reason": "x"}, hr, expect=409)
check("promotion waits", not pr["applied"] and sql(f"SELECT ISNULL(DesignationCode, '-') FROM hr.Employee WHERE EmployeeId = {C}")[0] == "-")
sql(f"UPDATE hr.Movement SET EffectiveOn = '{T.isoformat()}' WHERE MovementId = {pr['id']}")
ml = {m["id"]: m for m in call("GET", "/api/hr/people/movements", token=hr)}
check("due movement applied on listing", ml[pr["id"]]["status"] == "APPLIED" and sql(f"SELECT DesignationCode FROM hr.Employee WHERE EmployeeId = {C}")[0] == "PROF" and ml[mv["id"]]["toDepartment"] == "Critical care (CI)", ml[pr["id"]])
call("POST", f"/api/hr/people/movements/cancel?id={pr['id']}", token=hr, expect=409)

# ---- grievances and discipline
call("POST", "/api/hr/people/cases", {"kind": "DISCIPLINE", "employeeId": C, "category": "LATE", "subject": "x", "details": "y"}, ub, expect=403)
gv = call("POST", "/api/hr/people/cases", {"kind": "GRIEVANCE", "category": "WORKLOAD", "subject": "Night shifts", "details": "Five nights in a row"}, ub)
dc = call("POST", "/api/hr/people/cases", {"kind": "DISCIPLINE", "employeeId": C, "category": "LATE", "subject": "Late three times", "details": "Muster shows late coming"}, hr)
check("cases numbered", gv["caseNo"].startswith("CS/") and dc["caseNo"].startswith("CS/"))
call("GET", f"/api/hr/people/cases/one?id={gv['id']}", token=ua, expect=403)
call("GET", f"/api/hr/people/cases/one?id={dc['id']}", token=uc, expect=403)
check("my grievances", [k["id"] for k in call("GET", "/api/hr/people/cases?scope=mine", token=ub)] == [gv["id"]] and call("GET", "/api/hr/people/cases?scope=mine", token=uc) == [])
call("POST", f"/api/hr/people/cases/update?id={dc['id']}", {"note": "Heard her", "status": "REVIEW"}, hr, expect=204)
call("POST", f"/api/hr/people/cases/update?id={dc['id']}", {"status": "CLOSED", "action": "VERBAL_WARNING"}, hr, expect=400)
call("POST", f"/api/hr/people/cases/update?id={dc['id']}", {"status": "CLOSED", "action": "VERBAL_WARNING", "outcome": "Warned, to be on time"}, hr, expect=204)
call("POST", f"/api/hr/people/cases/update?id={dc['id']}", {"note": "late again"}, hr, expect=409)
one = call("GET", f"/api/hr/people/cases/one?id={dc['id']}", token=uc)
check("closed case seen by the employee without notes", one["case"]["action"] == "VERBAL_WARNING" and one["notes"] == [])
check("hr sees notes", len(call("GET", f"/api/hr/people/cases/one?id={dc['id']}", token=hr)["notes"]) == 1)

# ---- exit: C resigns and withdraws
call("POST", "/api/hr/people/separations", {"kind": "TERMINATION", "reason": "x"}, uc, expect=403)
sc = call("POST", "/api/hr/people/separations", {"reason": "Moving to Delhi", "requestedLastDay": (T + timedelta(days=20)).isoformat()}, uc)
check("resignation sent", sc["noticeDays"] == 30 and str(sc["noticeEnds"])[:10] == (T + timedelta(days=30)).isoformat(), sc)
call("POST", "/api/hr/people/separations", {"reason": "again"}, uc, expect=409)
check("task: resignation", call("GET", "/api/tasks?keys=hr.resign", token=hr).get("hr.resign") == 1)
call("POST", f"/api/hr/people/separations/withdraw?id={sc['id']}", {"note": "Stay"}, ub, expect=403)
call("POST", f"/api/hr/people/separations/withdraw?id={sc['id']}", {"note": "Family agreed to stay"}, uc, expect=204)
check("withdrawn", call("GET", "/api/hr/people/separations?scope=mine", token=uc)[0]["status"] == "WITHDRAWN")

# ---- exit: B, recorded by HR, with salary, a loan, earned leave and gratuity
call("POST", f"/api/hr/pay/salary?employeeId={B}", {"effectiveFrom": date(T.year - 1, T.month, 1).isoformat(), "monthlyGross": 30000}, tok)
call("POST", "/api/hr/pay/loans", {"employeeId": B, "kind": "ADVANCE", "amount": 3000, "emi": 1000, "startMonth": T.strftime("%Y-%m"), "givenOn": T.isoformat(), "reason": "Festival"}, tok)
sub = T - timedelta(days=20); lwd = T - timedelta(days=1)
sb = call("POST", "/api/hr/people/separations", {"employeeId": B, "kind": "RESIGNATION", "submittedOn": sub.isoformat(), "reason": "Higher studies", "requestedLastDay": lwd.isoformat()}, hr)
call("POST", f"/api/hr/people/separations/settlement?id={sb['id']}", token=hr, expect=409)
call("POST", f"/api/hr/people/separations/accept?id={sb['id']}", {"lastWorkingDay": (sub - timedelta(days=1)).isoformat()}, hr, expect=400)
call("POST", f"/api/hr/people/separations/accept?id={sb['id']}", {"lastWorkingDay": lwd.isoformat()}, ua, expect=403)
call("POST", f"/api/hr/people/separations/accept?id={sb['id']}", {"lastWorkingDay": lwd.isoformat(), "noticeWaived": True}, hr, expect=400)
call("POST", f"/api/hr/people/separations/accept?id={sb['id']}", {"lastWorkingDay": lwd.isoformat()}, hr, expect=204)
one = call("GET", f"/api/hr/people/separations/one?id={sb['id']}", token=hr)
check("accepted with no-dues", one["separation"]["status"] == "ACCEPTED" and len(one["noDues"]) == 7 and one["loanBalance"] == 3000, one["separation"]["status"])
check("officer sees dept no-dues", [s["id"] for s in call("GET", "/api/hr/people/separations?scope=nodues", token=ua)] == [sb["id"]]
      and call("GET", "/api/tasks?keys=hr.nodues", token=ua).get("hr.nodues") == 1 and call("GET", "/api/hr/people/separations?scope=nodues", token=uc) == [])
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=DEPT", {"cleared": True}, it, expect=403)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=HR", {"cleared": True}, it, expect=403)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=DEPT", {"cleared": True, "note": "Handover done"}, ua, expect=204)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=IT", {"cleared": True}, it, expect=204)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=FINANCE", {"cleared": True, "recovery": 500}, hr, expect=400)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=FINANCE", {"cleared": True, "recovery": 500, "note": "Uniform not returned"}, hr, expect=204)
call("POST", f"/api/hr/people/separations/exit-interview?id={sb['id']}", {"reason": "HIGHER_STUDY", "ratings": [4, 4, 3, 4, 5], "wouldRejoin": True, "comments": "Good place"}, ub, expect=204)
fnf = call("POST", f"/api/hr/people/separations/settlement?id={sb['id']}", token=hr)
st1 = call("GET", f"/api/hr/people/separations/one?id={sb['id']}", token=hr)["settlement"]
basic = 15000
dim = calendar.monthrange(lwd.year, lwd.month)[1]
days = lwd.day
sal = R0(Dm(30000) * days / dim)
enc = R0(Dm(basic) / 30 * Dm(str(st1["leaveDays"])))
tot = (lwd - DOJ_B).days + 1
yrs = int(tot // 365.25) + (1 if (tot / 365.25 - int(tot // 365.25)) >= 0.5 else 0)
gr = R0(Dm(basic) * 15 / 26 * yrs)
short = 30 - (lwd - sub).days
net = sal + enc + gr - R0(Dm(30000) / 30 * short) - 3000 - 500
check("settlement", (st1["status"], st1["basic"], st1["salaryDays"], st1["salaryAmount"], st1["leaveEncash"], st1["gratuity"], st1["noticeShortDays"], st1["noticeRecovery"], st1["loanRecovery"], st1["noDuesRecovery"])
      == ("DRAFT", basic, days, sal, enc, gr, short, R0(30000 / 30 * short), 3000, 500) and fnf["net"] == net, (st1, sal, enc, gr, net))
call("POST", f"/api/hr/people/separations/settlement/other?id={sb['id']}", {"otherEarn": 1000}, hr, expect=400)
oth = call("POST", f"/api/hr/people/separations/settlement/other?id={sb['id']}", {"otherEarn": 1000, "otherNote": "Bonus"}, hr)
check("other lines", oth["net"] == net + 1000, oth)
fnf2 = call("POST", f"/api/hr/people/separations/settlement?id={sb['id']}", token=hr)
check("work out again keeps other lines", fnf2["net"] == net + 1000, fnf2)
call("POST", f"/api/hr/people/separations/settlement/approve?id={sb['id']}", token=hr, expect=409)
call("POST", f"/api/hr/people/separations/relieve?id={sb['id']}", token=hr, expect=409)
for ar in ("STORES", "LIBRARY", "ADMIN", "HR"):
    call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area={ar}", {"cleared": True}, hr, expect=204)
call("POST", f"/api/hr/people/separations/settlement/paid?id={sb['id']}", {}, hr, expect=409)
call("POST", f"/api/hr/people/separations/settlement/approve?id={sb['id']}", token=hr, expect=204)
call("POST", f"/api/hr/people/separations/nodues?id={sb['id']}&area=IT", {"cleared": True}, it, expect=409)
call("POST", f"/api/hr/people/separations/withdraw?id={sb['id']}", {"note": "x"}, ub, expect=409)
check("task: to relieve", call("GET", "/api/tasks?keys=hr.relieve", token=hr).get("hr.relieve") == 1)
call("POST", f"/api/hr/people/separations/relieve?id={sb['id']}", token=hr, expect=204)
check("relieved", sql(f"SELECT CONCAT(e.IsActive, '|', e.DateOfLeaving, '|', u.IsActive) FROM hr.Employee e JOIN sec.AppUser u ON u.EmployeeId = e.EmployeeId WHERE e.EmployeeId = {B}")[0] == f"0|{lwd.isoformat()}|0")
call("POST", f"/api/hr/people/separations/settlement/paid?id={sb['id']}", {"paidOn": T.isoformat(), "reference": "UTR123"}, hr, expect=204)
check("advance closed", sql(f"SELECT Status FROM hr.Loan WHERE EmployeeId = {B}")[0] == "CLOSED")
one = call("GET", f"/api/hr/people/separations/one?id={sb['id']}", token=hr)
check("exit record", one["separation"]["status"] == "RELIEVED" and one["separation"]["exitReason"] == "HIGHER_STUDY" and one["settlement"]["status"] == "PAID" and one["settlement"]["paidRef"] == "UTR123", one["separation"])

# ---- dashboard
db = call("GET", f"/api/hr/people/dashboard?from={(T - timedelta(days=60)).isoformat()}&to={T.isoformat()}", token=hr)
s = db["summary"]
check("dashboard", s["leavers"] >= 1 and s["joiners"] >= 1 and s["attrition"] is not None and any(r["name"] == "Critical care (CI)" for r in db["byDepartment"]) is False
      and any(r["name"] == "Higher study" or r["name"] == "HIGHER_STUDY" for r in db["exitReasons"]) and len(db["trend"]) in (2, 3) and s["openCases"] >= 1, (s, db["byDepartment"]))
call("GET", "/api/hr/people/dashboard", token=uc, expect=403)

print("ALL PASS" if not FAILS else "FAILED: " + ", ".join(FAILS))
if FAILS: sys.exit(1)
