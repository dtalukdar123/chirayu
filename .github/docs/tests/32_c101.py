"""CI only: change 101 payroll against a fresh database (see db-test.yml)."""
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
import calendar, math
from decimal import Decimal as Dm, ROUND_HALF_UP
from datetime import date, datetime, timedelta, timezone
T = (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)).date()
NM = date(T.year, T.month, 1)
PM = (NM - timedelta(days=1)).replace(day=1)
PPM = (PM - timedelta(days=1)).replace(day=1)
mk = lambda d: d.strftime("%Y-%m")
R0 = lambda x: int(Dm(str(x)).quantize(Dm("1"), rounding=ROUND_HALF_UP))
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
def emp(code, first, rep="NULL"):
    sql(f"INSERT hr.Employee (FacilityId, EmpCode, FirstName, LastName, GenderCode, DepartmentId, DateOfJoining, ReportsToEmployeeId, ProbationStatus, CreatedBy) VALUES ({fac}, '{code}', N'{first}', N'Ci', 'F', {dep}, '2024-01-01', {rep}, 'CONFIRMED', 'ci')")
    return int(sql(f"SELECT EmployeeId FROM hr.Employee WHERE EmpCode = '{code}'")[0])
A = emp("PAY001", "Anita"); B = emp("PAY002", "Bina", A); C = emp("PAY003", "Chetan"); D = emp("PAY004", "Dev")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIPAY', N'CI payroll', 'ci'), ('CIPLAIN', N'CI plain', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT r.RoleId, v.p FROM sec.Role r JOIN (VALUES ('CIPAY', 'hr.payroll.manage'), ('CIPLAIN', 'patient.view')) v(c, p) ON v.c = r.Code;")
pay = user("cipay", "CIPAY"); ua = user("cianita", "CIPLAIN"); ub = user("cibina", "CIPLAIN")
sql(f"UPDATE sec.AppUser SET EmployeeId = {A} WHERE Username = 'cianita'; UPDATE sec.AppUser SET EmployeeId = {B} WHERE Username = 'cibina';")

st = call("GET", "/api/hr/pay/setup", token=pay)
check("setup", st["can"] == {"manage": True, "view": True} and [c["code"] for c in st["components"]] == ["BASIC", "HRA", "CONV", "MED", "SPL"] and st["settings"]["pfCeiling"] == 15000, st["can"])
check("staff sees no salaries", call("GET", "/api/hr/pay/setup", token=ub)["components"] == [] and call("GET", "/api/hr/pay/setup", token=ub)["me"] == B)
call("GET", "/api/hr/pay/salaries", token=ub, expect=403)
comp = {c["code"]: c["id"] for c in st["components"]}
sp = call("GET", "/api/hr/pay/split?gross=18000", token=pay)
check("split", {x["code"]: x["amount"] for x in sp} == {"BASIC": 9000, "HRA": 3600, "CONV": 1600, "MED": 1250, "SPL": 2550}, sp)
eff = PPM.isoformat()
call("POST", f"/api/hr/pay/salary?employeeId={A}", {"effectiveFrom": eff, "monthlyGross": 30000}, ub, expect=403)
call("POST", f"/api/hr/pay/salary?employeeId={A}", {"effectiveFrom": eff, "monthlyGross": 30000, "note": "On joining"}, pay)
call("POST", f"/api/hr/pay/salary?employeeId={B}", {"effectiveFrom": eff, "monthlyGross": 18000, "lines": [{"componentId": x["componentId"], "amount": x["amount"]} for x in sp]}, pay)
call("POST", f"/api/hr/pay/salary?employeeId={C}", {"effectiveFrom": eff, "monthlyGross": 150000, "lines": [{"componentId": comp["BASIC"], "amount": 100000}]}, pay, expect=400)
call("POST", f"/api/hr/pay/salary?employeeId={C}", {"effectiveFrom": eff, "monthlyGross": 150000}, pay)
sa = call("GET", f"/api/hr/pay/salary?employeeId={A}", token=pay)
check("salary saved", sa["history"][0]["gross"] == 30000 and {l["componentId"]: l["amount"] for l in sa["history"][0]["lines"]}[comp["SPL"]] == 6150, sa["history"])
call("PUT", f"/api/hr/pay/salary/profile?employeeId={A}", {"payMode": "BANK", "accountNo": "12345678901", "ifsc": "SBIN01234"}, pay, expect=400)
call("PUT", f"/api/hr/pay/salary/profile?employeeId={A}", {"payMode": "BANK"}, pay, expect=400)
call("PUT", f"/api/hr/pay/salary/profile?employeeId={A}", {"payMode": "BANK", "bankName": "SBI", "accountNo": "12345678901", "ifsc": "sbin0001234", "uan": "100000000001", "pan": "abcde1234f"}, pay, expect=204)
call("PUT", f"/api/hr/pay/salary/profile?employeeId={B}", {"payMode": "CASH", "uan": "100000000002", "esiNo": "1234567890"}, pay, expect=204)
call("PUT", f"/api/hr/pay/salary/profile?employeeId={C}", {"payMode": "BANK", "bankName": "HDFC", "accountNo": "99887766", "ifsc": "HDFC0000123", "pfApplicable": False, "pan": "PQRST6789K"}, pay, expect=204)
ls = {r["id"]: r for r in call("GET", "/api/hr/pay/salaries", token=pay) if r["code"].startswith("PAY")}
check("salary list", ls[A]["gross"] == 30000 and ls[D].get("gross") is None and ls[C]["pf"] is False and ls[A]["hasBank"] == 1, ls)
# attendance for B: two days absent and a half day
for dd, stt in ((3, "ABSENT"), (4, "ABSENT"), (5, "HALF")):
    sql(f"INSERT hr.Attendance (EmployeeId, WorkDate, Status, UpdatedBy) VALUES ({B}, '{PM.replace(day=dd)}', '{stt}', 'ci')")
# a loan for A, a claim for B approved by A (her reporting officer)
call("POST", "/api/hr/pay/loans", {"employeeId": A, "kind": "LOAN", "amount": 4000, "emi": 5000, "startMonth": mk(PM), "reason": "x"}, pay, expect=400)
ln = call("POST", "/api/hr/pay/loans", {"employeeId": A, "kind": "LOAN", "amount": 4000, "emi": 2000, "startMonth": mk(PM), "givenOn": PPM.isoformat(), "reason": "Family need"}, pay)
check("loan given", ln["loanNo"].startswith("LN/") and ln["months"] == 2, ln)
call("POST", "/api/hr/pay/claims", {"kind": "MEDICAL", "billDate": (T + timedelta(days=2)).isoformat(), "amount": 1500, "description": "x"}, ub, expect=400)
cl = call("POST", "/api/hr/pay/claims", {"kind": "MEDICAL", "billDate": (T - timedelta(days=3)).isoformat(), "billNo": "MED-77", "amount": 1500, "description": "Medicines for fever"}, ub)
call("POST", "/api/hr/pay/claims", {"kind": "MEDICAL", "billDate": (T - timedelta(days=3)).isoformat(), "billNo": "MED-77", "amount": 10, "description": "again"}, ub, expect=409)
check("claim waiting for the reporting officer", [x["id"] for x in call("GET", "/api/hr/pay/claims?scope=approve", token=ua)] == [cl["id"]]
      and call("GET", "/api/tasks?keys=hr.claimme", token=ua).get("hr.claimme") == 1)
call("POST", f"/api/hr/pay/claim/decide?id={cl['id']}", {"approve": True}, ub, expect=403)
call("POST", f"/api/hr/pay/claim/decide?id={cl['id']}", {"approve": True, "amount": 1200}, ua, expect=400)    # less without a note
call("POST", f"/api/hr/pay/claim/decide?id={cl['id']}", {"approve": True, "amount": 1200, "note": "One strip not prescribed"}, ua)
c2 = call("POST", "/api/hr/pay/claims", {"kind": "TRAVEL", "billDate": (T - timedelta(days=1)).isoformat(), "amount": 300, "description": "Auto to the camp"}, ub)
call("POST", f"/api/hr/pay/claim/cancel?id={c2['id']}", token=ua, expect=403)
call("POST", f"/api/hr/pay/claim/cancel?id={c2['id']}", token=ub, expect=204)

# ---- payroll for last month
call("POST", "/api/hr/pay/run", {"month": mk(NM + timedelta(days=40))}, pay, expect=400)
call("POST", "/api/hr/pay/run", {"month": mk(PM)}, ub, expect=403)
run = call("POST", "/api/hr/pay/run", {"month": mk(PM), "useAttendance": True}, pay)
check("payroll made", run["employees"] == 3, run)
call("POST", "/api/hr/pay/run", {"month": mk(PM)}, pay, expect=409)
rid = run["id"]
r = call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=pay)
sl = {s["employeeId"]: s for s in r["slips"]}
check("without salary counted", r["withoutSalary"] >= 1 and D not in sl, r["withoutSalary"])
a = sl[A]
check("A: PF, loan, no ESI, no TDS", (a["earnings"], a["pf"], a["esi"], a["tds"], a["loan"], a["net"], a["employerPf"]) == (30000, 1800, 0, 0, 2000, 26200, 1800) and "No attendance" in (a["remarks"] or ""), a)
dim = calendar.monthrange(PM.year, PM.month)[1]
paid = Dm(dim) - Dm("2.5"); f = paid / Dm(dim)
parts = {"BASIC": 9000, "HRA": 3600, "CONV": 1600, "MED": 1250, "SPL": 2550}
earned = {k: R0(Dm(v) * f) for k, v in parts.items()}
eg = sum(earned.values())
pfb = min(earned["BASIC"], 15000); pfee = R0(Dm(pfb) * Dm("0.12"))
esiee = math.ceil(Dm(eg) * Dm("0.0075")); esier = math.ceil(Dm(eg) * Dm("0.0325"))
b = sl[B]
check("B: unpaid days, PF, ESI, claim", (float(b["paidDays"]), float(b["lopDays"]), b["earnings"], b["pf"], b["esi"], b["reimb"], b["net"], b["employerEsi"])
      == (float(paid), 2.5, eg + 1200, pfee, esiee, 1200, eg + 1200 - pfee - esiee, esier), (b, eg, pfee, esiee))
check("C: estimated TDS, no PF", (sl[C]["earnings"], sl[C]["tds"], sl[C]["pf"]) == (150000, 12567, 0), sl[C])
call("POST", f"/api/hr/pay/run/adjust?id={rid}", {"employeeId": C, "kind": "EARN", "amount": 5000}, pay, expect=400)
adj = call("POST", f"/api/hr/pay/run/adjust?id={rid}", {"employeeId": C, "kind": "EARN", "name": "Arrears for an earlier month", "amount": 5000}, pay)
x = call("GET", f"/api/hr/pay/slip?id={adj['slipId']}", token=pay)
check("arrears added", x["slip"]["earnings"] == 155000 and x["slip"]["net"] == 155000 - 12567 and len(x["adjustments"]) == 1 and x["slip"]["account"] == "xxxx7766", x["slip"])
call("POST", f"/api/hr/pay/run/recompute?id={rid}", token=pay)
check("arrears kept when worked out again", call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=pay)["slips"][[s["employeeId"] for s in call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=pay)["slips"]].index(C)]["earnings"] == 155000)
sl = {s["employeeId"]: s for s in call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=pay)["slips"]}
bslip = sl[B]["id"]
call("GET", f"/api/hr/pay/slip?id={bslip}", token=ub, expect=403)                      # not before the lock
check("task: payroll not locked", call("GET", "/api/tasks?keys=hr.payrun", token=pay).get("hr.payrun") == 1)
call("POST", f"/api/hr/pay/run/lock?id={rid}", token=pay, expect=204)
check("claim paid on lock", sql(f"SELECT CONCAT(Status, '|', PaidRunId) FROM hr.Reimbursement WHERE ClaimId = {cl['id']}")[0] == f"PAID|{rid}")
call("POST", f"/api/hr/pay/run/adjust?id={rid}", {"employeeId": C, "kind": "DED", "name": "x", "amount": 1}, pay, expect=409)
call("POST", f"/api/hr/pay/salary?employeeId={A}", {"effectiveFrom": PM.isoformat(), "monthlyGross": 32000}, pay, expect=409)
mine = call("GET", "/api/hr/pay/my-slips", token=ub)
check("my payslips after the lock", [s["month"] for s in mine] == [mk(PM)] and call("GET", f"/api/hr/pay/slip?id={bslip}", token=ub)["slip"]["name"] == "Bina Ci", mine)
call("GET", f"/api/hr/pay/slip?id={sl[A]['id']}", token=ub, expect=403)
call("POST", f"/api/hr/pay/run/unlock?id={rid}", {}, pay, expect=400)
call("POST", f"/api/hr/pay/run/unlock?id={rid}", {"reason": "Wrong arrears"}, pay, expect=204)
check("unlock gives the claim back", sql(f"SELECT Status FROM hr.Reimbursement WHERE ClaimId = {cl['id']}")[0] == "APPROVED")
call("POST", f"/api/hr/pay/run/lock?id={rid}", token=pay, expect=204)
stt = call("GET", f"/api/hr/pay/statements?runId={rid}", token=pay)
check("statements", [x["code"] for x in stt["bank"]] == ["PAY001", "PAY003"] and [x["code"] for x in stt["other"]] == ["PAY002"]
      and sorted(x["uan"] for x in stt["pf"]) == ["100000000001", "100000000002"] and next(x for x in stt["pf"] if x["code"] == "PAY001")["epsShare"] == 1250
      and [x["esiNo"] for x in stt["esi"]] == ["1234567890"] and [(x["pan"], x["tds"]) for x in stt["tds"]] == [("PQRST6789K", 12567)], stt)
call("POST", f"/api/hr/pay/run/paid?id={rid}", {"paidOn": T.isoformat(), "reference": "BATCH-1"}, pay, expect=204)
call("POST", f"/api/hr/pay/run/unlock?id={rid}", {"reason": "x"}, pay, expect=409)

# ---- this month: the last instalment closes the loan
run2 = call("POST", "/api/hr/pay/run", {"month": mk(NM), "useAttendance": False}, pay)
r2 = {s["employeeId"]: s for s in call("GET", f"/api/hr/pay/run?month={mk(NM)}", token=pay)["slips"]}
check("second instalment and no claim twice", r2[A]["loan"] == 2000 and r2[B]["reimb"] == 0 and float(r2[B]["lopDays"]) == 0, (r2[A], r2[B]))
call("POST", f"/api/hr/pay/run/lock?id={run2['id']}", token=pay, expect=204)
lo = call("GET", f"/api/hr/pay/loan?id={ln['id']}", token=pay)
check("loan closed", lo["loan"]["status"] == "CLOSED" and lo["loan"]["recovered"] == 4000 and len(lo["recoveries"]) == 2, lo)
adv = call("POST", "/api/hr/pay/loans", {"employeeId": C, "kind": "ADVANCE", "amount": 1000, "emi": 1000, "startMonth": mk(NM + timedelta(days=40)), "reason": "Festival"}, pay)
call("POST", f"/api/hr/pay/loan/close?id={adv['id']}", {}, pay, expect=400)
call("POST", f"/api/hr/pay/loan/close?id={adv['id']}", {"note": "Not needed"}, pay, expect=204)
check("advance cancelled", sql(f"SELECT Status FROM hr.Loan WHERE LoanId = {adv['id']}")[0] == "CANCELLED")
runs = call("GET", "/api/hr/pay/runs", token=pay)
check("months listed", [(x["month"], x["status"]) for x in runs] == [(mk(NM), "LOCKED"), (mk(PM), "PAID")], runs)
check("task: salary to pay", call("GET", "/api/tasks?keys=hr.paytopay", token=pay).get("hr.paytopay") == 1)
call("POST", "/api/hr/pay/claims", {"kind": "CONVEYANCE", "billDate": T.isoformat(), "amount": 250, "description": "Home visit auto fare"}, ub)

sql(f"UPDATE sec.AppUser SET EmployeeId = {C} WHERE Username = 'admin'")
json.dump({"PM": mk(PM), "NM": mk(NM), "A": A}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
