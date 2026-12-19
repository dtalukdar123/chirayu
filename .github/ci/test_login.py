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


u = call("POST", "/api/users", {"username": "offuser", "displayName": "Off User", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)
pw = u["temporaryPassword"]
sql("UPDATE sec.AppUser SET MustChangePassword = 0 WHERE Username = 'offuser'")
call("POST", "/api/auth/login", {"username": "offuser", "password": pw})
sql("UPDATE sec.AppUser SET IsActive = 0 WHERE Username = 'offuser'")
e = call("POST", "/api/auth/login", {"username": "offuser", "password": pw}, expect=403)
check("inactive, right password: told it is switched off", "switched off" in json.dumps(e), e)
e = call("POST", "/api/auth/login", {"username": "offuser", "password": pw + "x"}, expect=401)
check("inactive, wrong password: generic", "switched off" not in json.dumps(e), e)
e = call("POST", "/api/auth/login", {"username": "nobody-here", "password": "whatever123"}, expect=401)
check("unknown user: generic", "wrong" in json.dumps(e), e)
call("POST", "/api/auth/login", {"username": "admin", "password": "x"}, expect=401)
r = sql("SELECT TOP 3 Reason FROM sec.LoginAudit WHERE Username = 'offuser' ORDER BY 1 DESC")
print("audit", r)
json.dump({}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
