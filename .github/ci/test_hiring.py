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
    if code != expect:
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


# ---- test entries of several kinds
nurse = user("rekha", "NURSE") if sql("SELECT COUNT(*) FROM sec.Role WHERE Code = 'NURSE'") == ["1"] else user("rekha", "FRONT_OFFICE")
sql("""INSERT bill.Counter (FacilityId, Kind, Period, LastNumber) SELECT 1, 'BILL', '26-27', 57 WHERE NOT EXISTS (SELECT 1 FROM bill.Counter WHERE Kind = 'BILL');
       INSERT fx.Counter (Kind, Period, LastNumber) SELECT 'FORM', '-', 7 WHERE NOT EXISTS (SELECT 1 FROM fx.Counter WHERE Kind = 'FORM');""")
Q = lambda t: int(sql(f"SELECT COUNT(*) FROM {t}")[0])
before = {t: Q(t) for t in ["pat.Patient", "opd.Doctor", "ipd.Bed", "ipd.BedType", "sec.AppUser", "core.Department", "bill.Service", "core.LookupValue", "sec.Role", "sec.RolePermission", "fx.Module", "core.Facility"]}
print("before:", before)
check("there are test entries to clear", before["pat.Patient"] > 0 and before["opd.Doctor"] > 0 and before["sec.AppUser"] > 1)

# ---- the reset
r = subprocess.run(f'docker exec -i sql /opt/mssql-tools18/bin/sqlcmd -C -I -S localhost -U sa -P "{os.environ["SA_PW"]}" -d HMIS -b < deploy/golive-reset.sql',
                   shell=True, capture_output=True, text=True)
print(r.stdout[-6000:], r.stderr[-3000:])
check("the reset ran", r.returncode == 0 and "Go-live reset done" in r.stdout, r.returncode)
after = {t: Q(t) for t in before}
print("after:", after)
check("patients, doctors, beds cleared", after["pat.Patient"] == 0 and after["opd.Doctor"] == 0 and after["ipd.Bed"] == 0, after)
check("masters kept", all(after[t] == before[t] for t in ["core.Department", "bill.Service", "core.LookupValue", "sec.Role", "sec.RolePermission", "fx.Module", "core.Facility", "ipd.BedType"]), after)
check("only administrators remain", sql("SELECT STRING_AGG(Username, ',') FROM sec.AppUser") == ["admin"])
check("every foreign key is checked again", sql("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1") == ["0"])
check("triggers back on", sql("SELECT COUNT(*) FROM sys.triggers WHERE is_disabled = 1 AND parent_class = 1") == ["0"])
check("transaction counters gone, set-up counters kept", sql("SELECT COUNT(*) FROM bill.Counter WHERE Kind = 'BILL'") == ["0"] and sql("SELECT COUNT(*) FROM fx.Counter WHERE Kind = 'FORM'") == ["1"])
u = sql("DECLARE @u varchar(20); EXEC pat.usp_NextUhid 1, @u OUTPUT; SELECT @u")[0]
check("UHID starts again at 1", u.endswith("000000001"), u)
sql("DELETE FROM pat.UhidCounter")
empty = sql("""SELECT STRING_AGG(s.name + '.' + t.name, ', ') FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
               JOIN sys.identity_columns ic ON ic.object_id = t.object_id
              WHERE ic.last_value IS NOT NULL AND CAST(ic.last_value AS bigint) > 0 AND s.name IN ('pat', 'opd') AND t.name IN ('Patient', 'Visit')""")
check("row numbers of cleared tables start again", empty in ([""], ["NULL"], []), empty)

# ---- the application still works
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
check("admin signs in", bool(tok))
call("GET", "/api/tasks?keys=ot.today", token=tok)
call("POST", "/api/auth/login", {"username": "rekha", "password": "Pw!12345678"}, expect=401)
print("ALL PASS" if not FAILS else f"FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
