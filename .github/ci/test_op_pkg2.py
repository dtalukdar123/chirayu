"""CI only: change 054 end to end against a fresh database (see db-test.yml)."""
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
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
beds = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]


def admit(u, bed, amount):
    a = call("POST", "/api/ipd/admissions", {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": bed,
                                              "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": amount}}, tok)
    return a.get("id") or a.get("admissionId")



cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
ecg = call("POST", "/api/billing/services", {"name": "ECG (CI)", "groupCode": "MISC", "price": 250, "active": True, "departmentId": dep}, tok)
dep2 = call("POST", "/api/departments", {"name": "Gynaecology (CI)", "code": "CI-GYN", "kind": "CLINICAL", "active": True}, tok, expect=None) if False else None
deps = call("GET", "/api/departments", token=tok)
d1 = dep
docs = call("GET", "/api/opd/doctors", token=tok)
doc1 = [d for d in docs if d["id"] == doc][0]
rules = [{"serviceId": cbc, "qty": 1, "price": 300}, {"serviceId": ecg["id"], "qty": 2, "price": 150}, {"departmentId": d1, "price": 400}]
call("POST", "/api/ipbill/package-master", {"name": "Women check (CI)", "price": 1500, "type": "OP", "rules": rules}, tok, expect=400)   # adds to 1000
call("POST", "/api/ipbill/package-master", {"name": "Women check (CI)", "price": 1000, "type": "OP", "rules": [dict(r, price=None) for r in rules]}, tok, expect=400)
pk = call("POST", "/api/ipbill/package-master", {"name": "Women check (CI)", "price": 1000, "type": "OP", "rules": rules}, tok)
R = pk["rules"]
check("package saved with shares and a consultation", [r.get("price") for r in R] == [300, 150, 400] and R[2].get("departmentId") == d1 and R[2]["serviceName"].startswith("Consultation"), R)
check("service department shown", R[1].get("serviceDepartment") is not None, R[1])
q = call("POST", "/api/billing/quote", {"uhid": uhid, "lines": [{"serviceId": pk["serviceId"], "qty": 1}]}, tok)
inc = q["lines"][0]["included"]
check("quote lists the consultation to choose", any(x["isConsult"] and x["departmentId"] == d1 and not x.get("doctorId") for x in inc), inc)
call("POST", "/api/billing/bills", {"uhid": uhid, "lines": [{"serviceId": pk["serviceId"]}], "payments": [{"mode": "CASH", "amount": 1000}]}, tok, expect=400)
b = call("POST", "/api/billing/bills", {"uhid": uhid, "discountAmount": 100, "discountReason": "CI", "lines": [{"serviceId": pk["serviceId"], "packageDoctors": [{"departmentId": d1, "doctorId": doc}]}],
                                       "payments": [{"mode": "CASH", "amount": 900}]}, tok)
L = b["lines"]
check("bill: package + 3 items", len(L) == 4 and b["netAmount"] == 900, [(x["serviceName"], x["netAmount"]) for x in L])
cons = [x for x in L if x.get("visitId")]
check("token issued for the consultation, at 0", len(cons) == 1 and cons[0]["netAmount"] == 0 and cons[0].get("doctorId") == doc, cons)
shares = sql(f"SELECT CAST(SUM(PackageShare) AS int), COUNT(PackageLineNo) FROM bill.BillLine WHERE BillId = {b['id']}")
check("shares add up to what was charged (after discount)", shares[0].split() == ["900", "3"], shares)
s3 = sql(f"SELECT CAST(PackageShare AS int) FROM bill.BillLine WHERE BillId = {b['id']} AND PackageLineNo IS NOT NULL ORDER BY [LineNo]")
check("shared by item price: 270 / 270 / 360", s3 == ["270", "270", "360"], s3)
vs = sql(f"SELECT BillStatus FROM opd.Visit WHERE VisitId = {cons[0]['visitId']}")[0]
check("visit marked billed", vs == "BILLED", vs)
import datetime
t0 = datetime.date.today().isoformat()
rep = call("POST", "/api/fx/reports/preview", {"definition": {"source": "op_bill_lines", "columns": [{"key": k} for k in ["billNo", "serviceName", "department", "package", "revenue", "net"]]},
           "from": t0, "to": t0}, tok)
cols = [c.get("key") for c in rep.get("columns", [])]
raw = rep.get("rows") or []
raw = [dict(zip(cols, r)) if isinstance(r, list) else r for r in raw]
print("cols", cols, str(raw[:2])[:300])
rows = [r for r in raw if r.get("billNo") == b["billNo"]]
print("report:", rows)
check("report: revenue shared out, totals the bill", round(sum(float(r.get("revenue") or 0) for r in rows)) == 900 and any(r.get("package") for r in rows), rows)
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
