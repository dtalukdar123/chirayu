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
import datetime
today = datetime.date.today().isoformat()

u = call("POST", "/api/users", {"username": "loguser", "displayName": "Log User", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)
pw = u["temporaryPassword"]
call("POST", "/api/auth/login", {"username": "loguser", "password": pw + "x"}, expect=401)
call("POST", "/api/auth/login", {"username": "nobody-x", "password": "abcdefgh1"}, expect=401)
s = call("POST", "/api/auth/login", {"username": "loguser", "password": pw})
lt = s["token"]
import secrets
npw = "Ci" + secrets.token_urlsafe(10) + "9!"
s2 = call("POST", "/api/auth/change-password", {"currentPassword": pw, "newPassword": npw}, lt)
lt = s2["token"]
call("POST", "/api/auth/logout", {}, lt, expect=204)
call("POST", "/api/auth/logout", {"idle": True}, lt, expect=204)
call("PUT", f"/api/users?id={u['user']['id']}", {"username": "loguser", "displayName": "Log User Two", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)

ev = call("GET", f"/api/users/log/events?user=loguser&from={today}&to={today}", token=tok)
kinds = [(x["event"], x["succeeded"], x.get("reason")) for x in reversed(ev)]
print("events", kinds)
check("events recorded", kinds[:3] == [("SIGN_IN", False, "wrong password"), ("SIGN_IN", True, None), ("PASSWORD", True, None)] and sorted(kinds[3:]) == [("SIGN_OUT", True, None), ("TIMED_OUT", True, None)], kinds)
check("unit, IP and browser recorded", ev[-2].get("facility") and ev[-2].get("clientIp") and ev[-2].get("userAgent"), ev[-2])
fl = call("GET", f"/api/users/log/events?failed=true&from={today}&to={today}", token=tok)
check("failed only, unknown names too", all(not x["succeeded"] for x in fl) and any(x["username"] == "nobody-x" and x["reason"] == "unknown user" for x in fl), fl[:3])
ch = call("GET", f"/api/users/log/changes?user=admin&from={today}&to={today}", token=tok)
check("changes by admin include the user edit", any("loguser" in (x.get("newValues") or "") or x["key"] == str(u["user"]["id"]) for x in ch), [ (x["entity"], x["key"]) for x in ch[:5]])
sm = call("GET", f"/api/users/log/summary?from={today}&to={today}", token=tok)
lu = [x for x in sm if x["username"] == "loguser"][0]
check("summary", lu["signIns"] == 1 and lu["failed"] == 1 and lu["lastSignIn"] and lu.get("lastIp"), lu)
check("unknown user listed", any(x["username"] == "nobody-x" and x.get("active") is None for x in sm))
call("GET", f"/api/users/log/summary?from={today}&to=2020-01-01", token=tok, expect=400)
call("GET", "/api/users/log/events", token=lt, expect=403)
json.dump({}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
