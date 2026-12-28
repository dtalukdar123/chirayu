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



import datetime
today = datetime.date.today().isoformat()
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
misc = call("POST", "/api/billing/services", {"name": "ECG (CI)", "groupCode": "MISC", "price": 250, "active": True}, tok)
# an OP package
call("POST", "/api/ipbill/package-master", {"name": "Health check (CI)", "price": 800, "type": "OP", "rules": [{"groupCode": "BED"}]}, tok, expect=400)
pk = call("POST", "/api/ipbill/package-master", {"name": "Health check (CI)", "price": 800, "type": "OP", "notes": "Fasting 10 hours",
          "rules": [{"serviceId": cbc, "qty": 1}, {"serviceId": misc["id"], "qty": 2}]}, tok)
check("OP package saved", pk["type"] == "OP" and pk["code"].startswith("OPK") and [r["qty"] for r in pk["rules"]] == [1, 2], pk)
ops = call("GET", "/api/ipbill/package-master?type=OP", token=tok)
ips = call("GET", "/api/ipbill/package-master", token=tok)
check("lists kept apart", any(p["id"] == pk["id"] for p in ops) and not any(p["id"] == pk["id"] for p in ips))
e2 = call("POST", f"/api/ipbill/package-master?id={pk['id']}", {"name": "Health check (CI)", "price": 900, "type": "IP", "rules": [{"serviceId": cbc, "qty": 1}, {"serviceId": misc["id"], "qty": 2}]}, tok)
check("edit keeps it OP", e2["type"] == "OP" and e2["price"] == 900, e2)
# OP bill
q = call("POST", "/api/billing/quote", {"uhid": uhid, "lines": [{"serviceId": pk["serviceId"], "qty": 1}]}, tok)
ln = q["lines"][0]
check("quote: one line at the package price", len(q["lines"]) == 1 and ln["netAmount"] == 900 and q["netAmount"] == 900, q)
check("quote shows what it includes", [(x["serviceName"], x["qty"]) for x in ln["included"]] == [("Complete blood count (CI)", 1), ("ECG (CI)", 2)], ln.get("included"))
b = call("POST", "/api/billing/bills", {"uhid": uhid, "lines": [{"serviceId": pk["serviceId"], "qty": 1}, {"serviceId": cbc, "qty": 1}], "payments": [{"mode": "CASH", "amount": 1250}]}, tok)
names = [(l["serviceName"], l["netAmount"], l.get("remarks")) for l in b["lines"]]
check("bill: package, its services at 0, then the next line", len(b["lines"]) == 4 and b["lines"][1]["netAmount"] == 0 and "In package" in (b["lines"][1].get("remarks") or "") and b["netAmount"] == 1250, names)
lab = sql(f"SELECT COUNT(*) FROM lab.LabOrder WHERE BillId = {b['id']}")[0]
check("lab gets the package CBC and the separate CBC", lab == "2", lab)
# IP side refuses it
aid = admit(uhid2, beds[0], 1000)
call("POST", f"/api/ipbill/charges?admissionId={aid}", {"serviceId": pk["serviceId"], "qty": 1}, tok, expect=400)
call("POST", f"/api/ipbill/packages?admissionId={aid}", {"packageId": pk["id"]}, tok, expect=400)
cn = call("POST", f"/api/billing/bills/cancel?id={b['id']}", {"text": "CI"}, tok, expect=None) if False else None
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
