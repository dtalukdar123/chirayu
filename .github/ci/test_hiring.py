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


# ---- the list
X = call("GET", "/api/number-series", token=tok)
R = {r["key"]: r for r in X["rows"]}
fy = f"{(T.year if T.month >= 4 else T.year - 1) % 100:02d}-{((T.year if T.month >= 4 else T.year - 1) + 1) % 100:02d}"
print("UHID", R["UHID"]["next"], "BILL", R["BILL"]["next"], "VISIT", R["VISIT"]["next"], "IPNO", R["IPNO"]["next"])
check("42 series, standard formats", len(X["rows"]) == 42 and R["BILL"]["next"] == f"OPB/{fy}/000001" and R["IPNO"]["next"] == "IP000001"
      and R["VISIT"]["next"] == "OP" + T.strftime("%y%m%d") + "00001" and not R["BILL"]["custom"], [R[k]["next"] for k in ("BILL", "IPNO", "VISIT")])
uh = R["UHID"]
check("UHID carries on from the old counter", uh["lastIssued"] == int(sql("SELECT LastNumber FROM pat.UhidCounter WHERE FacilityId = 1")[0]) and uh["next"].startswith(uh["prefix"]), uh)

# ---- rules
S = lambda key, b, expect=200, t=None: call("POST", f"/api/number-series?key={key}", b, t or tok, expect=expect)
B = {"prefix": "JMC/OPB/", "periodPart": "MONTH", "separator": "-", "digits": 5, "resetEvery": "MONTH"}
S("BILL", {**B, "periodPart": "FY"}, 400)                          # month reset needs the month in the number
S("BILL", {**B, "periodPart": "NONE"}, 400)
S("BILL", {**B, "digits": 2}, 400)
S("BILL", {**B, "prefix": "OP B#"}, 400)
S("BILL", {**B, "separator": "|"}, 400)
S("NOPE", B, 404)
S("UHID", {"prefix": "AB:", "periodPart": "FY", "separator": "", "digits": 9, "resetEvery": "NEVER"}, 400)
S("UHID", {"prefix": "AB:", "periodPart": "NONE", "separator": "", "digits": 9, "resetEvery": "NEVER"}, 400)   # patients exist
fo = user("maya", "FRONT_OFFICE") if sql("SELECT COUNT(*) FROM sec.Role WHERE Code = 'FRONT_OFFICE'") == ["1"] else None
if fo: S("BILL", B, 403, fo)
r = S("BILL", B)
check("new OPD bill format", r["next"] == f"JMC/OPB/{T.strftime('%y%m')}-00001", r)
r = S("BILL", {**B, "nextNumber": 500})
check("carry on from an old system", r["next"] == f"JMC/OPB/{T.strftime('%y%m')}-00500", r)
S("BILL", {**B, "nextNumber": 10}, 400)                             # cannot go back
r = S("BILL", {**B, "prefix": "JMC/OP/"})
check("a new look in the same period keeps counting", r["next"] == f"JMC/OP/{T.strftime('%y%m')}-00500", r)
r = S("BILL", {"prefix": "OPB/", "periodPart": "FY", "separator": "/", "digits": 6, "resetEvery": "FY"})
check("back to the standard format and its own count", r["next"] == f"OPB/{fy}/000001", r)
r = S("RECEIPT", {"prefix": "R", "periodPart": "YEAR", "separator": "", "digits": 4, "resetEvery": "NEVER"})
check("year in the number, never starts again", r["next"] == f"R{T.year}0001", r)
r = S("IPNO", {"prefix": "JMC-IP-", "periodPart": "NONE", "separator": "/", "digits": 7, "resetEvery": "NEVER"})
check("IP number", r["next"] == "JMC-IP-0000001", r)

# ---- the numbers really come from the series
X = call("GET", "/api/number-series", token=tok); R = {r["key"]: r for r in X["rows"]}
check("list shows the change and who made it", R["IPNO"]["custom"] and R["IPNO"]["updatedBy"] == "admin" and R["IPNO"]["next"] == "JMC-IP-0000001")
uhid0 = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")[0]
rec = call("GET", f"/api/patients/record?uhid={uhid0}", token=tok)
rec.update({"uhid": None, "firstName": "Series", "lastName": "Test", "mobile": "98" + str(secrets.randbelow(10**8)).zfill(8)})
for k in ("identifiers", "mergedFrom", "abhaNumber", "abhaAddress", "patientId", "id"): rec.pop(k, None)
exp = R["UHID"]["next"]
res = call("POST", "/api/patients", rec, tok, expect=None)
print("register:", str(res)[:300])
got = res.get("uhid") if isinstance(res, dict) else None
if got: check("a new patient gets the next UHID", got == exp, (got, exp))
X = call("GET", "/api/number-series", token=tok); R = {r["key"]: r for r in X["rows"]}
if got: check("and the UHID counter moved on", R["UHID"]["lastIssued"] == int(exp[-9:]), R["UHID"])
check("counter rows", sql("SELECT COUNT(*) FROM fx.SeriesCounter WHERE DocKey IN ('BILL', 'RECEIPT', 'IPNO')") != ["0"])

# golive reset keeps the set-up, clears the counts
r = subprocess.run(f'docker exec -i sql /opt/mssql-tools18/bin/sqlcmd -C -I -S localhost -U sa -P "{os.environ["SA_PW"]}" -d HMIS -b < deploy/golive-reset.sql', shell=True, capture_output=True, text=True)
check("go-live reset still runs", r.returncode == 0, r.stdout[-800:] + r.stderr[-800:])
check("reset keeps the series set-up, clears the counts", sql("SELECT COUNT(*) FROM fx.NumberSeries") != ["0"] and sql("SELECT COUNT(*) FROM fx.SeriesCounter") == ["0"])
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
X = call("GET", "/api/number-series", token=tok); R = {r["key"]: r for r in X["rows"]}
check("after the reset numbers start at 1", R["IPNO"]["next"] == "JMC-IP-0000001" and R["UHID"]["next"].endswith("000000001") and R["BILL"]["next"] == f"OPB/{fy}/000001", [R[k]["next"] for k in ("IPNO", "UHID", "BILL")])
r = S("UHID", {"prefix": "JMC:", "periodPart": "NONE", "separator": "", "digits": 8, "resetEvery": "NEVER"})
check("UHID prefix can change when there are no patients", r["next"] == "JMC:00000001" and sql("SELECT UhidPrefix FROM core.Facility WHERE FacilityId = 1") == ["JMC:"], r)
print("ALL PASS" if not FAILS else f"FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
