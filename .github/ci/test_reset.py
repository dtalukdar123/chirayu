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
import csv, secrets, time, datetime


def admit(u, bed, amount):
    a = call("POST", "/api/ipd/admissions", {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": bed,
                                              "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": amount}}, tok)
def count(t): return int(sql(f"SELECT COUNT(*) FROM {t}")[0])
# some transactions first: two admissions with deposits, and an OP bill with a payment
a1 = admit(uhid, beds[0], 5000); a2 = admit(uhid2, beds[1], 2000)
sid = int(sql("SELECT TOP 1 ServiceId FROM bill.Service WHERE IsActive = 1 AND Price > 0 ORDER BY ServiceId")[0])
price = float(sql(f"SELECT Price FROM bill.Service WHERE ServiceId = {sid}")[0])
uhid3 = sql("SELECT Uhid FROM pat.Patient ORDER BY PatientId OFFSET 5 ROWS FETCH NEXT 1 ROWS ONLY")[0]
call("POST", "/api/billing/bills", {"uhid": uhid3, "lines": [{"serviceId": sid, "qty": 1}], "payments": [{"mode": "CASH", "amount": price}]}, tok)
u = call("POST", "/api/users", {"username": "rstuser", "displayName": "Reset User", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)
masters = {t: count(t) for t in ["bill.Service", "core.Department", "opd.Doctor", "ipd.Bed", "lab.TestParameter", "sec.AppUser", "scm.Item", "core.LookupValue", "fx.ReportLayout"]}
before = {t: count(t) for t in ["pat.Patient", "bill.Bill", "bill.Payment", "ipd.Admission", "ipd.Deposit"]}
check("transactions to clear", before["bill.Bill"] >= 1 and before["ipd.Admission"] == 2 and before["ipd.Deposit"] >= 2, before)
print("before", before, masters)
plan = call("GET", "/api/admin/data-reset/plan", token=tok)
names = [x["table"] for x in plan["clear"]]
print("plan", len(names), plan["totalRows"], [x["table"] for x in plan["empty"]], plan["warnings"])
check("plan clears the patient and transaction tables", all(t in names for t in ["pat.Patient", "bill.Bill", "opd.Visit", "emr.Encounter", "lab.Result"]), names)
check("plan keeps masters", not any(t.split(".")[0] in ("core", "sec", "geo", "hr") or t in ("bill.Service", "opd.Doctor", "ipd.Bed", "scm.Item", "pat.UhidCounter") for t in names), names)
call("POST", "/api/admin/data-reset", {"confirm": "yes"}, tok, expect=400)
check("wrong confirmation changes nothing", count("pat.Patient") == before["pat.Patient"])
# not for other users
lt = call("POST", "/api/auth/login", {"username": "rstuser", "password": u["temporaryPassword"]})["token"]
lt = call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, lt)["token"]
call("GET", "/api/admin/data-reset/plan", token=lt, expect=403)
call("POST", "/api/admin/data-reset", {"confirm": plan["confirm"]}, lt, expect=403)
t0 = time.time()
r = call("POST", "/api/admin/data-reset", {"confirm": plan["confirm"]}, tok)
print("reset", r, round(time.time() - t0, 1), "s")
after = {t: count(t) for t in before}
check("patients and transactions cleared", all(v == 0 for v in after.values()), after)
check("masters kept", {t: count(t) for t in masters} == masters)
bk = r["backup"]
check("backup copy kept", int(sql(f"SELECT COUNT(*) FROM [{bk}].[pat_Patient]")[0]) == before["pat.Patient"] and int(sql(f"SELECT COUNT(*) FROM [{bk}].[bill_Bill]")[0]) == before["bill.Bill"])
check("UHID numbering starts again", sql("SELECT LastNumber FROM pat.UhidCounter")[0] == "0")
check("constraints trusted", sql("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1")[0] == "0")
check("audit entry", count("audit.ChangeLog WHERE EntityName = 'DataReset'") == 1)
# a second plan is empty
p2 = call("GET", "/api/admin/data-reset/plan", token=tok)
check("nothing left", p2["totalRows"] == 0, p2["totalRows"])
# import the 5,000 with their December dates
rows = list(csv.DictReader(open(".github/ci/patients5000.csv", encoding="utf-8-sig")))
t0 = time.time(); added = 0; bad = []
for i in range(0, len(rows), 200):
    x = call("POST", f"/api/patients/import?firstRow={i + 2}", {"dryRun": False, "rows": rows[i:i + 200]}, tok)
    added += x["added"]; bad += [y for y in x["rows"] if y["result"] != "added"]
print("import", added, round(time.time() - t0, 1), "s", bad[:5])
check("5,000 registered", added == len(rows) and not bad, bad[:5])
first = sql("SELECT TOP 1 Uhid + '|' + CONVERT(varchar(16), DATEADD(minute, 330, CreatedAt), 120) FROM pat.Patient ORDER BY PatientId")[0]
print("first", first)
check("UHID 1 is the first registration, at its December time", first.endswith("|2026-12-01 " + rows[0]["registeredAt"][11:]) and first.split("|")[0].endswith("1"), first)
days = dict(l.split("|") for l in sql("SELECT CONVERT(varchar(10), DATEADD(minute, 330, CreatedAt), 120) + '|' + CAST(COUNT(*) AS varchar) FROM pat.Patient GROUP BY CONVERT(varchar(10), DATEADD(minute, 330, CreatedAt), 120)"))
print("days", days)
check("no Sunday registrations", not any(datetime.date.fromisoformat(d).weekday() == 6 for d in days) and min(days) == "2026-12-01")
reg = call("GET", "/api/patients/search?from=2026-12-07&to=2026-12-07&browse=1&limit=5", token=tok)
check("search by registration date", (reg.get("total") or len(reg.get("items", []))) > 0, str(reg)[:200])
# the HMIS goes on normally after the import: a new registration gets the next UHID
nxt = call("POST", "/api/patients", {"title": "MR", "firstName": "After", "lastName": "Reset", "gender": "M", "dob": "1990-01-01", "nationality": "IN", "mobile": "9876501234",
           "address": {"line1": "1 Test Road", "city": "Jaipur", "stateCode": "RJ", "pin": "302001", "countryCode": "IN"}, "payer": {"type": "CASH"}}, tok, expect=201)
bd = call("GET", "/api/ipd/beds?all=1", token=tok) if False else None
check("beds free again", count("ipd.Admission") == 0 and count("ipd.AdmissionBed") == 0)
check("next UHID follows", nxt["uhid"].endswith("5001"), nxt["uhid"])
json.dump({}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
