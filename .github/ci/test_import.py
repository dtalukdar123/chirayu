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
import csv, secrets, time
rows = list(csv.DictReader(open(".github/ci/patients.csv", encoding="utf-8-sig")))
cols = call("GET", "/api/patients/import/columns", token=tok)
check("template columns", cols[0] == "title" and "district" in cols and "payerType" in cols)
before = int(sql("SELECT COUNT(*) FROM pat.Patient")[0])
# check the whole sheet (dry run) in parts of 200
t0 = time.time(); bad = []; ok = 0
for i in range(0, len(rows), 200):
    r = call("POST", f"/api/patients/import?firstRow={i + 2}", {"dryRun": True, "rows": rows[i:i + 200]}, tok)
    ok += r["added"]; bad += [x for x in r["rows"] if x["result"] == "refused"]
print("check", ok, len(bad), round(time.time() - t0, 1), "s", bad[:5])
check("whole sheet passes the registration checks", ok == len(rows) and not bad, bad[:5])
check("nothing saved by the check", int(sql("SELECT COUNT(*) FROM pat.Patient")[0]) == before)
t0 = time.time(); added = 0; uhids = []
for i in range(0, len(rows), 200):
    r = call("POST", f"/api/patients/import?firstRow={i + 2}", {"dryRun": False, "rows": rows[i:i + 200]}, tok)
    added += r["added"]; uhids += [x["code"] for x in r["rows"] if x["result"] == "added"]
print("import", added, round(time.time() - t0, 1), "s")
check("all registered with UHIDs", added == len(rows) and len(set(uhids)) == len(rows) and int(sql("SELECT COUNT(*) FROM pat.Patient")[0]) == before + len(rows))
again = call("POST", "/api/patients/import?firstRow=2", {"dryRun": False, "rows": rows[:50]}, tok)
check("same rows again are skipped", again["added"] == 0 and all(x["result"] == "skipped" for x in again["rows"]), again["rows"][:2])
# what was saved: one patient in full
p = call("GET", "/api/patients/record?uhid=" + uhids[1], token=tok)
src = rows[1]
check("saved like the sheet", p["firstName"] == src["firstName"] and p["address"]["district"] == src["district"] and p["address"]["pin"] == src["pin"]
      and p["gender"] == src["gender"] and p["kin"][0]["relation"] == src["kinRelation"] and p["payer"]["type"] == src["payerType"] and not p["commSms"], p)
g = dict(x.split("|") for x in sql("SELECT GenderCode + '|' + CAST(COUNT(*) AS varchar) FROM pat.Patient WHERE Remarks = 'Synthetic test patient' GROUP BY GenderCode"))
print("genders", g)
check("genders", int(g.get("M", 0)) > 500 and int(g.get("F", 0)) > 500)
# names for lists, mistakes reported
bad_rows = [dict(rows[0], firstName="Testname", mobile="9000000001", gender="Female", religion="Hindu", bloodGroup="B+", title="Mrs"),
            dict(rows[0], firstName="", mobile="12345"), dict(rows[0], firstName="Odd", mobile="9000000002", gender="Q", dob="31-31-2020")]
r = call("POST", "/api/patients/import?firstRow=2", {"dryRun": True, "rows": bad_rows}, tok)
res = [(x["result"], x.get("message") or "") for x in r["rows"]]
print(res)
check("names accepted for lists", res[0][0] == "will add", res[0])
check("mistakes reported", res[1][0] == "refused" and "firstName" in res[1][1] and "mobile" in res[1][1] and res[2][0] == "refused" and "gender" in res[2][1] and "dob" in res[2][1], res)
# administrators only
u = call("POST", "/api/users", {"username": "impuser", "displayName": "Import User", "linkType": "NONE", "roles": ["FRONT_DESK"] if sql("SELECT COUNT(*) FROM sec.Role WHERE Code='FRONT_DESK'")[0] != "0" else ["DOCTOR"], "active": True}, tok)
lt = call("POST", "/api/auth/login", {"username": "impuser", "password": u["temporaryPassword"]})["token"]
lt = call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, lt)["token"]
call("POST", "/api/patients/import", {"dryRun": True, "rows": rows[:1]}, lt, expect=403)
call("GET", "/api/patients/import/columns", token=lt, expect=403)
json.dump({}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
