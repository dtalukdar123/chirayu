"""CI only: change 108 CRM referrers, referral tracking, field visits, tasks, targets, payouts (see db-test.yml)."""
import sys, json, os, subprocess, secrets, urllib.request, urllib.error
from datetime import datetime, timedelta, timezone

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
    if expect is not None and code != expect:
        raise SystemExit(f"{method} {path} -> {code} (expected {expect}): {data[:700]!r}")
    return j


def check(name, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  " + str(detail)))
    if not ok:
        FAILS.append(name)


T = datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)
today = T.date()
iso = lambda d: d.isoformat()
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]


def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.title(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]


dep = int(sql("SELECT TOP 1 DepartmentId FROM core.Department WHERE IsActive = 1 ORDER BY DepartmentId")[0])
st = sql("SELECT TOP 1 Code FROM core.LookupValue WHERE TypeCode = 'STATE' AND IsActive = 1")[0]
rel = sql("SELECT TOP 1 Code FROM core.LookupValue WHERE TypeCode = 'RELATION' AND IsActive = 1")[0]
bl = sql("SELECT TOP 1 Code FROM core.LookupValue WHERE TypeCode = 'BLOOD' AND IsActive = 1")[0]
E = {"title": None, "firstName": "Shrikant", "lastName": "Swami", "gender": None, "mobile": "9660212121", "departmentId": dep, "staffCategoryCode": "MEDICAL", "active": True,
     "details": True, "fatherName": "Ram Swami", "bloodCode": bl, "qualification": "MBBS, MD", "addrLine": "12 Sitapura", "addrCity": "Jaipur", "addrStateCode": st, "addrPin": "302022",
     "permSame": False, "permLine": "5 Old Town", "permCity": "Kota", "permStateCode": st, "permPin": "324001", "emergName": "Sita Swami", "emergRelationCode": rel, "emergPhone": "9876543210"}
for k, v in [("addrPin", "12345"), ("emergPhone", "123"), ("permPin", "0123"), ("addrStateCode", "XX"), ("personalEmail", "bad@")]:
    call("POST", "/api/employees", {**E, k: v}, tok, expect=400)
e = call("POST", "/api/employees", E, tok)
check("employee with address and emergency contact", e["addrPin"] == "302022" and e["permCity"] == "Kota" and e["emergName"] == "Sita Swami" and e["permSame"] is False and e["fatherName"] == "Ram Swami", e)
e2 = call("PUT", f"/api/employees?id={e['id']}", {**E, "permSame": True, "details": True}, tok)
check("same permanent address clears the other one", e2["permSame"] is True and e2.get("permLine") is None and e2["addrCity"] == "Jaipur", e2)
# joining from HRMS (no details) keeps what is saved
call("PUT", f"/api/employees?id={e['id']}", {k: E[k] for k in ("firstName", "lastName", "mobile", "departmentId", "staffCategoryCode", "active")}, tok)
check("a save without details keeps them", call("GET", f"/api/employees/one?id={e['id']}", token=tok)["emergPhone"] == "9876543210")
d = call("POST", f"/api/employees/make-doctor?id={e['id']}", {}, tok)
row = sql(f"SELECT CONCAT(FullName, '|', Mobile, '|', DepartmentId, '|', EmployeeId, '|', IsActive) FROM opd.Doctor WHERE DoctorId = {d['doctorId']}")
check("doctor profile made from the employee", d["code"].startswith("DR") and row == [f"Shrikant Swami|9660212121|{dep}|{e['id']}|1"], (d, row))
call("POST", f"/api/employees/make-doctor?id={e['id']}", {}, tok, expect=409)
one = call("GET", f"/api/employees/one?id={e['id']}", token=tok)
check("employee shows its doctor profile", one["doctorId"] == d["doctorId"] and one["doctorCode"] == d["code"])
call("PUT", f"/api/employees?id={e['id']}", {**E, "middleName": "Kumar", "mobile": "9660200000"}, tok)
check("doctor follows the employee's name and mobile", sql(f"SELECT CONCAT(FullName, '|', Mobile) FROM opd.Doctor WHERE DoctorId = {d['doctorId']}") == ["Shrikant Kumar Swami|9660200000"])
call("PUT", f"/api/employees?id={e['id']}", {**E, "active": False}, tok)
check("doctor switched off when the employee leaves", sql(f"SELECT IsActive FROM opd.Doctor WHERE DoctorId = {d['doctorId']}") == ["0"])
fo = user("maya", "FRONT_OFFICE")
call("POST", f"/api/employees/make-doctor?id={e['id']}", {}, fo, expect=403)
e3 = call("POST", "/api/employees", {**E, "firstName": "Madan", "lastName": "Dular", "mobile": "9660211111", "staffCategoryCode": "MEDICAL"}, tok)
json.dump({"emp": e3["id"]}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
