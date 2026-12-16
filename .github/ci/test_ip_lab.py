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
aid = admit(uhid, beds[0], 2000)
check("admitted", bool(aid), aid)
ipno = sql(f"SELECT IpNo FROM ipd.Admission WHERE AdmissionId = {aid}")[0]
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cbc, "qty": 1, "priority": "STAT"}]}, tok)
nur = int(sql(f"SELECT OrderId FROM nur.[Order] WHERE AdmissionId = {aid} AND ServiceId = {cbc}")[0])

col = call("GET", f"/api/lab/collection?date={today}&q={ipno}", token=tok)
mine = [o for o in col if o.get("ipNo") == ipno]
check("ward CBC is in Sample collection", len(mine) == 1 and mine[0]["status"] == "ORDERED", col)
check("shows IP no. and bed", mine and mine[0].get("billNo") == "IP " + ipno and "CIW" in (mine[0].get("wardBed") or ""), mine)
check("STAT is urgent in the lab", mine and mine[0]["priority"] == "URGENT", mine)
allc = call("GET", f"/api/lab/collection?date={today}", token=tok)
check("in the full list too", any(o.get("ipNo") == ipno for o in allc), len(allc))
acc = call("GET", f"/api/ipbill/account?admissionId={aid}", token=tok)
check("still charged to the IP account", "Complete blood count" in json.dumps(acc), "")

smp = call("POST", "/api/lab/collect", {"labOrderIds": [mine[0]["id"]]}, tok)
check("sample collected", smp and smp[0].get("sampleNo"), smp)
wl = call("GET", f"/api/lab/worklist?date={today}", token=tok)
check("in the lab worklist", any(o.get("ipNo") == ipno for o in wl), len(wl))
call("POST", f"/api/nursing/orders/cancel?id={nur}", {"text": "CI"}, tok, expect=409)
check("ward cannot cancel once collected", sql(f"SELECT Status FROM nur.[Order] WHERE OrderId = {nur}")[0] == "ORDERED")
call("PUT", f"/api/lab/results?labOrderId={mine[0]['id']}", {"values": [], "comment": "CI normal", "verify": True}, tok)
check("verified → ward order done", sql(f"SELECT Status FROM nur.[Order] WHERE OrderId = {nur}")[0] == "DONE")

# order, then cancel on the ward → gone from the lab
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cbc, "qty": 2}]}, tok)
nur2 = int(sql(f"SELECT MAX(OrderId) FROM nur.[Order] WHERE AdmissionId = {aid}")[0])
check("qty 2 → 2 lab requests", sql(f"SELECT COUNT(*) FROM lab.LabOrder WHERE NurOrderId = {nur2}")[0] == "2")
call("POST", f"/api/nursing/orders/cancel?id={nur2}", {"text": "not needed"}, tok)
check("cancelled on ward → cancelled in lab", sql(f"SELECT COUNT(*) FROM lab.LabOrder WHERE NurOrderId = {nur2} AND Status = 'CANCELLED'")[0] == "2")
col2 = call("GET", f"/api/lab/collection?date={today}&q={ipno}", token=tok)
check("nothing left to collect", not [o for o in col2 if o["status"] == "ORDERED"], col2)

# OP lab still works (bill join is now LEFT)
opc = call("GET", f"/api/lab/collection?date={today}", token=tok)
check("collection list loads", isinstance(opc, list))
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cbc, "qty": 1}]}, tok)
json.dump({"aid": aid, "ipno": ipno}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
