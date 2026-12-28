"""CI only: change 103 salary structures against a fresh database (see db-test.yml)."""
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
T = (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)).date()
NM = date(T.year, T.month, 1)
PM = (NM - timedelta(days=1)).replace(day=1)
PPM = (PM - timedelta(days=1)).replace(day=1)
mk = lambda d: d.strftime("%Y-%m")
R0 = lambda x: int(Dm(str(x)).quantize(Dm("1"), rounding=ROUND_HALF_UP))
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
def emp(code, first, cat="NURSING"):
    sql(f"INSERT hr.Employee (FacilityId, EmpCode, FirstName, LastName, GenderCode, DepartmentId, StaffCategoryCode, DateOfJoining, ProbationStatus, CreatedBy) VALUES ({fac}, '{code}', N'{first}', N'Ci', 'F', {dep}, '{cat}', '2024-01-01', 'CONFIRMED', 'ci')")
    return int(sql(f"SELECT EmployeeId FROM hr.Employee WHERE EmpCode = '{code}'")[0])
A = emp("STR001", "Amrita"); B = emp("STR002", "Bela"); C = emp("STR003", "Chhavi"); D = emp("STR004", "Dinesh", "ADMIN")
json.dump({"A": A, "D": D}, open("/tmp/ci-ids.json", "w"))
for e in (A, B, C, D):
    call("PUT", f"/api/hr/pay/salary/profile?employeeId={e}", {"payMode": "CASH"}, tok, expect=204)

st = call("GET", "/api/hr/pay/setup", token=tok)
cm = {c["code"]: c for c in st["components"]}
check("heads migrated", cm["BASIC"]["calcType"] == "PCT" and cm["BASIC"]["baseCode"] == "GROSS" and cm["HRA"]["baseCode"] == "BASIC" and cm["GRAT"]["kind"] == "EMPR" and cm["CANTEEN"]["calcType"] == "MONTHLY", cm.get("BASIC"))
check("standard structure", [s["code"] for s in st["structures"]] == ["STD"])
sp = call("GET", "/api/hr/pay/split?gross=18000", token=tok)
check("split unchanged", {x["code"]: x["amount"] for x in sp} == {"BASIC": 9000, "HRA": 3600, "CONV": 1600, "MED": 1250, "SPL": 2550}, sp)
std = call("GET", "/api/hr/pay/structures", token=tok)[0]
pv = call("POST", "/api/hr/pay/structures/preview", {"structureId": std["id"], "amount": 18000}, tok)
check("standard preview", pv["gross"] == 18000 and pv["employeePf"] == 1080 and pv["employeeEsi"] == 135 and pv["ctc"] == 18000 + 1080 + 585, pv)

# heads
call("POST", "/api/hr/pay/components", {"name": "Bad", "kind": "EARN", "calcType": "FORMULA", "formula": "MIN(BASIC*10%"}, tok, expect=400)
call("POST", "/api/hr/pay/components", {"name": "Bad", "kind": "EARN", "calcType": "FIXED", "code": "GROSS"}, tok, expect=400)
call("POST", "/api/hr/pay/components", {"name": "Bad", "kind": "EMPR", "calcType": "MONTHLY"}, tok, expect=400)
da = call("POST", "/api/hr/pay/components", {"name": "Dearness allowance", "code": "DA", "kind": "EARN", "calcType": "PCT", "defaultValue": 10, "baseCode": "BASIC", "pfWage": True, "esiWage": True, "sortOrder": 15}, tok)["id"]
call("POST", "/api/hr/pay/components", {"name": "x", "code": "DA", "kind": "EARN", "calcType": "FIXED"}, tok, expect=400)
nt = call("POST", "/api/hr/pay/components", {"name": "Night duty allowance", "code": "NIGHT", "kind": "EARN", "calcType": "FORMULA", "formula": "MIN(BASIC*10%, 2000)", "esiWage": True, "sortOrder": 25}, tok)["id"]
st = call("GET", "/api/hr/pay/setup", token=tok); cm = {c["code"]: c for c in st["components"]}
L = lambda code, calc, value=0, base=None, formula=None: {"componentId": cm[code]["id"], "calcType": calc, "value": value, "baseCode": base, "formula": formula}
nurse = {"code": "NURSE", "name": "Nursing staff", "basis": "GROSS", "lines": [L("BASIC", "PCT", 40, "GROSS"), L("DA", "PCT", 10, "BASIC"), L("HRA", "PCT", 40, "BASIC"), L("NIGHT", "FORMULA", formula="MIN(BASIC*10%, 2000)"),
         L("SPL", "BALANCE"), L("PTAX", "FIXED", 200), L("GRAT", "PCT", 4.81, "BASIC")]}
call("POST", "/api/hr/pay/structures", {**nurse, "lines": nurse["lines"] + [L("CONV", "BALANCE")]}, tok, expect=400)
call("POST", "/api/hr/pay/structures", {**nurse, "lines": [L("BASIC", "FORMULA", formula="SPL/2"), L("SPL", "BALANCE")]}, tok, expect=400)
call("POST", "/api/hr/pay/structures", {**nurse, "lines": [L("BASIC", "FORMULA", formula="MED*2"), L("SPL", "BALANCE")]}, tok, expect=400)
call("POST", "/api/hr/pay/structures", {**nurse, "lines": nurse["lines"] + [L("CANTEEN", "FIXED", 10)]}, tok, expect=400)
call("POST", "/api/hr/pay/structures", {**nurse, "code": "STD"}, tok, expect=400)
nid = call("POST", "/api/hr/pay/structures", nurse, tok)["id"]
pv = call("POST", "/api/hr/pay/structures/preview", {"structureId": nid, "amount": 30000}, tok)
amt = {l["code"]: l["amount"] for l in pv["lines"]}
check("nurse structure", amt == {"BASIC": 12000, "DA": 1200, "HRA": 4800, "NIGHT": 1200, "SPL": 10800, "PTAX": 200, "GRAT": 577}
      and (pv["gross"], pv["employeePf"], pv["employeeEsi"], pv["employerPf"], pv["employerHeads"], pv["ctc"], pv["net"]) == (30000, 1584, 0, 1584, 577, 32161, 28216), pv)
pv = call("POST", "/api/hr/pay/structures/preview", {"structureId": nid, "amount": 60000}, tok)
check("formula cap", {l["code"]: l["amount"] for l in pv["lines"]}["NIGHT"] == 2000, pv["lines"])
mgr = {"code": "MGR", "name": "Managers (CTC)", "basis": "CTC", "lines": [L("BASIC", "PCT", 50, "GROSS"), L("HRA", "PCT", 40, "BASIC"), L("SPL", "BALANCE"), L("GRAT", "PCT", 4.81, "BASIC")]}
call("POST", "/api/hr/pay/structures", {**mgr, "lines": [L("BASIC", "PCT", 50, "GROSS"), L("HRA", "FIXED", 1000)]}, tok, expect=400)
mid = call("POST", "/api/hr/pay/structures", mgr, tok)["id"]
pv = call("POST", "/api/hr/pay/structures/preview", {"structureId": mid, "amount": 60000}, tok)
am = {l["code"]: l["amount"] for l in pv["lines"]}
check("CTC solved", pv["ctc"] == 60000 and pv["gross"] + pv["employerPf"] + pv["employerHeads"] == 60000 and pv["employerPf"] == 1800 and abs(am["BASIC"] * 2 - pv["gross"]) <= 3, pv)
draft = call("POST", "/api/hr/pay/structures/preview", {"draft": nurse, "amount": 20000}, tok)
check("draft preview", draft["gross"] == 20000 and draft["employeeEsi"] == 150, draft)

# ---- pick and assign
pk = call("GET", f"/api/hr/pay/pick?departmentId={dep}&category=NURSING", token=tok)
check("pick by filter", sorted(r["id"] for r in pk if r["code"].startswith("STR")) == sorted([A, B, C]))
r = call("POST", "/api/hr/pay/assign", {"structureId": nid, "effectiveFrom": PPM.isoformat(), "amountMode": "KEEP", "rows": [{"employeeId": A}]}, tok)
check("keep needs a salary", r["errors"] == 1 and "No salary" in r["rows"][0]["error"], r)
r = call("POST", "/api/hr/pay/assign", {"structureId": nid, "effectiveFrom": PPM.isoformat(), "amountMode": "SAME", "amount": 30000, "rows": [{"employeeId": A}, {"employeeId": B}]}, tok)
check("assign preview", r["saved"] == 0 and r["ready"] == 2 and r["rows"][0]["ctc"] == 32161, r)
r = call("POST", "/api/hr/pay/assign", {"structureId": nid, "effectiveFrom": PPM.isoformat(), "amountMode": "SAME", "amount": 30000, "rows": [{"employeeId": A}, {"employeeId": B}], "note": "Structures", "save": True}, tok)
check("assigned", r["saved"] == 2)
r = call("POST", "/api/hr/pay/assign", {"structureId": nid, "effectiveFrom": PPM.isoformat(), "amountMode": "KEEP", "rows": [{"employeeId": B}]}, tok)
check("keep uses present amount", r["rows"][0]["amount"] == 30000 and r["rows"][0].get("error") is None, r)
one = call("GET", f"/api/hr/pay/salary?employeeId={A}", token=tok)["history"][0]
check("salary saved from structure", one["structureId"] == nid and one["basisAmount"] == 30000 and one["ctc"] == 32161 and one["gross"] == 30000 and len(one["lines"]) == 7, one)
up = call("POST", "/api/hr/pay/assign/upload", {"rows": [{"empCode": "STR003", "structure": "nurse", "amount": 18000, "effectiveFrom": PPM.isoformat()}, {"empCode": "NOPE", "structure": "MGR", "amount": 1, "effectiveFrom": PPM.isoformat()}], "save": True}, tok)
check("upload with a bad row saves nothing", up["saved"] == 0 and up["errors"] == 1 and len(up["bad"]) == 1, up)
up = call("POST", "/api/hr/pay/assign/upload", {"rows": [{"empCode": "str003", "structure": "Nursing staff", "amount": 18000, "effectiveFrom": PPM.isoformat()}, {"empCode": "STR004", "structure": "MGR", "amount": 60000, "effectiveFrom": PPM.isoformat()}], "save": True}, tok)
check("upload", up["saved"] == 2, up)
call("POST", f"/api/hr/pay/salary?employeeId={D}", {"effectiveFrom": PPM.isoformat(), "structureId": mid, "amount": 0}, tok, expect=400)
check("structure counts", {s["code"]: s["employees"] for s in call("GET", "/api/hr/pay/structures", token=tok)}.get("NURSE") == 3)

# ---- payroll: two months paid, then a revision from the first
run1 = call("POST", "/api/hr/pay/run", {"month": mk(PPM), "useAttendance": False}, tok)
r1 = call("GET", f"/api/hr/pay/run?month={mk(PPM)}", token=tok)
sa = next(s for s in r1["slips"] if s["employeeId"] == A)
sl = call("GET", f"/api/hr/pay/slip?id={sa['id']}", token=tok)
lk = {(l["source"], l["code"]): l["amount"] for l in sl["lines"]}
check("slip from structure", sa["earnings"] == 30000 and lk[("COMP", "PTAX")] == 200 and lk[("PF", "PF")] == 1584 and any(l["kind"] == "ER" and l["code"] == "GRAT" and l["amount"] == 577 for l in sl["lines"]), sl["lines"])
call("POST", f"/api/hr/pay/run/lock?id={run1['id']}", token=tok, expect=204)
run2 = call("POST", "/api/hr/pay/run", {"month": mk(PM), "useAttendance": False}, tok)
mo = call("GET", f"/api/hr/pay/run/monthly?id={run2['id']}", token=tok)
canteen = next(h["id"] for h in mo["heads"] if h["code"] == "CANTEEN")
call("PUT", f"/api/hr/pay/run/monthly?id={run2['id']}", {"entries": [{"employeeId": A, "componentId": cm["BASIC"]["id"], "amount": 5}]}, tok, expect=400)
call("PUT", f"/api/hr/pay/run/monthly?id={run2['id']}", {"entries": [{"employeeId": A, "componentId": canteen, "amount": 650}]}, tok)
r2 = call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=tok)
sa2 = next(s for s in r2["slips"] if s["employeeId"] == A)
check("monthly head deducted", sa2["deductions"] == 1584 + 200 + 650, sa2)
call("POST", f"/api/hr/pay/run/recompute?id={run2['id']}", token=tok)
sa2 = next(s for s in call("GET", f"/api/hr/pay/run?month={mk(PM)}", token=tok)["slips"] if s["employeeId"] == A)
check("monthly head kept on recompute", sa2["deductions"] == 1584 + 200 + 650 and len(call("GET", f"/api/hr/pay/run/monthly?id={run2['id']}", token=tok)["entries"]) == 1)
call("POST", f"/api/hr/pay/run/lock?id={run2['id']}", token=tok, expect=204)
call("PUT", f"/api/hr/pay/run/monthly?id={run2['id']}", {"entries": [{"employeeId": A, "componentId": canteen, "amount": 1}]}, tok, expect=409)

call("POST", "/api/hr/pay/revise", {"employeeIds": [A], "effectiveFrom": PPM.isoformat()}, tok, expect=400)
rv = call("POST", "/api/hr/pay/revise", {"employeeIds": [A, B], "pct": 10, "effectiveFrom": PPM.isoformat()}, tok)
check("revision preview", rv["saved"] == 0 and {x["employeeId"]: x["amount"] for x in rv["rows"]} == {A: 33000, B: 33000}, rv)
rv = call("POST", "/api/hr/pay/revise", {"employeeIds": [A], "pct": 10, "effectiveFrom": PPM.isoformat(), "save": True}, tok)
check("revised", rv["saved"] == 1 and call("GET", f"/api/hr/pay/salary?employeeId={A}", token=tok)["history"][0]["gross"] == 33000)
run3 = call("POST", "/api/hr/pay/run", {"month": mk(NM), "useAttendance": False}, tok)
def arrears():
    r3 = call("GET", f"/api/hr/pay/run?month={mk(NM)}", token=tok)
    s3 = next(s for s in r3["slips"] if s["employeeId"] == A)
    return s3, [l for l in call("GET", f"/api/hr/pay/slip?id={s3['id']}", token=tok)["lines"] if l["source"] == "ARREAR"]
s3, ar = arrears()
check("arrears for two months", len(ar) == 10 and sum(l["amount"] for l in ar) == 6000 and s3["earnings"] == 33000 + 6000 and {l["code"] for l in ar} == {"BASIC", "DA", "HRA", "NIGHT", "SPL"}, (s3, ar))
sb = next(s for s in call("GET", f"/api/hr/pay/run?month={mk(NM)}", token=tok)["slips"] if s["employeeId"] == B)
check("no arrears without a revision", sb["earnings"] == 30000, sb)
call("POST", f"/api/hr/pay/run/recompute?id={run3['id']}", token=tok)
s3, ar = arrears()
check("arrears not doubled", sum(l["amount"] for l in ar) == 6000)
call("POST", f"/api/hr/pay/run/lock?id={run3['id']}", token=tok, expect=204)
# a second revision from the same date pays only the new difference
call("POST", f"/api/hr/pay/run/unlock?id={run3['id']}", {"reason": "ci"}, tok, expect=204)
call("POST", f"/api/hr/pay/run/recompute?id={run3['id']}", token=tok)
s3, ar = arrears()
check("unlock and recompute keeps arrears", sum(l["amount"] for l in ar) == 6000)
sd = next(s for s in call("GET", f"/api/hr/pay/run?month={mk(NM)}", token=tok)["slips"] if s["employeeId"] == D)
dl = call("GET", f"/api/hr/pay/slip?id={sd['id']}", token=tok)["lines"]
check("CTC employee slip", sd["earnings"] + sum(l["amount"] for l in dl if l["kind"] == "ER" and l["code"] in ("EPS", "EPF_ER", "GRAT")) == 60000, (sd, dl))

print("ALL PASS" if not FAILS else "FAILED: " + ", ".join(FAILS))
if FAILS: sys.exit(1)
