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


doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
sql(f"UPDATE opd.Doctor SET NewVisitFee = 500, FollowUpFee = 300, EmergencyFee = 800, DaycareFee = 1200 WHERE DoctorId = {doc}")
uhid = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId DESC")[0]
uhid2 = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")[0]
vt = lambda cat: call("GET", f"/api/opd/visit-type?uhid={uhid}&doctorId={doc}&category={cat}", token=tok)
check("fee by category", float(vt("OPD")["fee"]) == 500 and float(vt("ER")["fee"]) == 800 and float(vt("DAYCARE")["fee"]) == 1200 and vt("ER")["visitType"] == "EMERGENCY", [vt(c)["fee"] for c in ("OPD", "ER", "DAYCARE")])
call("GET", f"/api/opd/visit-type?uhid={uhid}&doctorId={doc}&category=XYZ", token=tok, expect=400)
d = T.strftime("%y%m%d")
o = call("POST", "/api/opd/visits", {"uhid": uhid, "doctorId": doc}, tok)
c1 = call("POST", "/api/opd/visits", {"uhid": uhid, "doctorId": doc, "category": "DAYCARE"}, tok)
e = call("POST", "/api/opd/visits", {"uhid": uhid, "doctorId": doc, "category": "ER"}, tok)
print(o["visitNo"], c1["visitNo"], e["visitNo"])
check("OPD visit", o["visitCategory"] == "OPD" and o["visitNo"].startswith("OP" + d) and float(o["fee"]) == 500, o["visitNo"])
check("day care visit, same doctor same day", c1["visitCategory"] == "DAYCARE" and c1["visitNo"] == f"DC{d}00001" and float(c1["fee"]) == 1200, c1["visitNo"])
check("emergency visit", e["visitCategory"] == "ER" and e["visitNo"] == f"EV{d}00001" and float(e["fee"]) == 800 and e["visitType"] == "EMERGENCY", e["visitNo"])
call("POST", "/api/opd/visits", {"uhid": uhid, "doctorId": doc, "category": "DAYCARE"}, tok, expect=409)
c2 = call("POST", "/api/opd/visits", {"uhid": uhid2, "doctorId": doc, "category": "DC"}, tok)
check("day care numbers run on", c2["visitNo"] == f"DC{d}00002", c2["visitNo"])
L = lambda q="": call("GET", "/api/opd/visits" + q, token=tok)
check("queue filter by category", len(L("?category=DAYCARE")) == 2 and len(L("?category=ER")) == 1 and all(v["visitCategory"] == "OPD" for v in L("?category=OPD")), [len(L("?category=" + c)) for c in ("OPD", "ER", "DAYCARE")])
S = {r["key"]: r for r in call("GET", "/api/number-series", token=tok)["rows"]}
check("three visit number series", S["ERVISIT"]["lastIssued"] == 1 and S["DCVISIT"]["lastIssued"] == 2 and S["ERVISIT"]["next"] == f"EV{d}00002", (S["ERVISIT"], S["DCVISIT"]))
# OP bill: a new consultation as day care
uhid3 = sql("SELECT Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId OFFSET 5 ROWS FETCH NEXT 1 ROWS ONLY")[0]
q = call("POST", "/api/billing/quote", {"uhid": uhid3, "lines": [{"consultDoctorId": doc, "qty": 1, "consultCategory": "DAYCARE"}]}, tok)
ln = q["lines"][0]
check("bill prices a day-care consultation", float(ln["basePrice"]) == 1200 and "day care" in ln["serviceName"], ln["serviceName"])
# doctor master keeps the fees
dd = call("GET", f"/api/opd/doctors/one?id={doc}", token=tok)
check("doctor shows the emergency and day care fees", float(dd["emergencyFee"]) == 800 and float(dd["daycareFee"]) == 1200, dd)
ov = sql(f"SELECT CONCAT(VisitCategory, '|', VisitType) FROM opd.Visit WHERE VisitId = {e['id']}")
check("stored", ov == ["ER|EMERGENCY"], ov)
print("ALL PASS" if not FAILS else f"FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
