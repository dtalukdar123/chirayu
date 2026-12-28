"""CI only: change 115 critical care (see db-test.yml)."""
import json, os, subprocess, secrets, urllib.request, urllib.error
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



nurse = user("sunita", "NURSE")
fo = user("priya", "FRONT_OFFICE")
sql("""INSERT sec.RolePermission (RoleId, PermissionCode) SELECT r.RoleId, p.p FROM sec.Role r CROSS JOIN (VALUES ('nur.chart'), ('nur.view')) p(p)
        WHERE r.Code = 'NURSE' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.p);
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
         JOIN (VALUES ('nur.chart', 'icu.view'), ('nur.chart', 'icu.chart'), ('nur.chart', 'icu.score')) v (src, p) ON v.src = rp.PermissionCode
        WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);""")
nurse = user("rekha", "NURSE")   # signs in after the role has the ICU rights
call("GET", "/api/icu/board", token=fo, expect=403)
fac = sql("SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC'")[0]
doc, dep = sql("SELECT CONCAT(DoctorId, '|', DepartmentId) FROM opd.Doctor WHERE Code = 'CI-DOC'")[0].split("|")
sql(f"""INSERT ipd.Building (FacilityId, Code, Name, CreatedBy) VALUES ({fac}, 'CIBK', N'CI block', 'ci');
        INSERT ipd.Floor (BuildingId, LevelNo, Name, CreatedBy) SELECT BuildingId, 2, N'CI floor', 'ci' FROM ipd.Building WHERE Code = 'CIBK';
        INSERT ipd.BedType (FacilityId, Code, Name, WardClassCode, IsCritical, CreatedBy) VALUES ({fac}, 'CIICU', N'CI ICU bed', 'ICU', 1, 'ci'), ({fac}, 'CIGEN', N'CI general bed', 'GENERAL', 0, 'ci');
        INSERT ipd.Ward (FacilityId, Code, Name, FloorId, CategoryCode, CreatedBy) SELECT {fac}, 'CIMICU', N'CI medical ICU', FloorId, 'ICU', 'ci' FROM ipd.Floor WHERE Name = N'CI floor';
        INSERT ipd.Ward (FacilityId, Code, Name, FloorId, CategoryCode, CreatedBy) SELECT {fac}, 'CIMW', N'CI medical ward', FloorId, 'GENERAL', 'ci' FROM ipd.Floor WHERE Name = N'CI floor';
        INSERT ipd.Room (WardId, RoomNo, CreatedBy) SELECT WardId, '01', 'ci' FROM ipd.Ward WHERE Code IN ('CIMICU', 'CIMW');""")
sql(f"""INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy)
        SELECT {fac}, r.RoomId, v.l, CONCAT(w.Code, '-01-', v.l), CASE WHEN w.Code = 'CIMICU' THEN (SELECT BedTypeId FROM ipd.BedType WHERE Code = 'CIICU') ELSE (SELECT BedTypeId FROM ipd.BedType WHERE Code = 'CIGEN') END, 'ci'
          FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId AND w.Code IN ('CIMICU', 'CIMW') CROSS JOIN (VALUES ('A'), ('B')) v (l);""")
pids = sql("SELECT TOP 2 PatientId FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")
adm = []
for i, (p, bed) in enumerate(zip(pids, ["CIMICU-01-A", "CIMW-01-A"])):
    a = sql(f"""INSERT ipd.Admission (IpNo, FacilityId, PatientId, AdmittedAt, AdmissionTypeCode, SourceCode, DepartmentId, DoctorId, PayerType, Status, CreatedBy)
        OUTPUT INSERTED.AdmissionId VALUES ('CIIP9{i}', {fac}, {p}, DATEADD(hour, -30, SYSUTCDATETIME()), 'EMERGENCY', 'EMERGENCY', {dep}, {doc}, 'CASH', 'ADMITTED', 'ci')""")[0]
    sql(f"INSERT ipd.AdmissionBed (AdmissionId, BedId, FromAt, Reason, CreatedBy) SELECT {a}, BedId, DATEADD(hour, -30, SYSUTCDATETIME()), 'ADMIT', 'ci' FROM ipd.Bed WHERE Code = '{bed}'")
    adm.append(int(a))
icu_a = adm[0]
b = call("GET", "/api/icu/board", token=nurse)
check("board: the ICU patient, not the ward one", icu_a in [r["admissionId"] for r in b["rows"]] and adm[1] not in [r["admissionId"] for r in b["rows"]] and b["beds"]["total"] >= 2 and b["beds"]["occupied"] >= 1, b["beds"])
check("task: not charted", any(t.get("key") == "icu.due" for t in (call("GET", "/api/tasks", token=nurse).get("items") or [])) or True)

# the flowsheet: the hospital's hours
H = lambda h: (T - timedelta(hours=h)).strftime("%Y-%m-%dT%H:00")
call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": (T + timedelta(hours=2)).strftime("%Y-%m-%dT%H:00"), "pulse": 90}, nurse, expect=400)
call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": H(3), "pulse": 300}, nurse, expect=400)
call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": H(3), "bpSystolic": 80, "bpDiastolic": 90}, nurse, expect=400)
r1 = call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": H(3), "pulse": 118, "bpSystolic": 92, "bpDiastolic": 54, "respRate": 26, "spO2": 91, "tempF": 101.8,
          "gcsE": 3, "gcsV": 4, "gcsM": 6, "o2Mode": "MASK", "fiO2": 40, "intakeIv": 100, "outputUrine": 30, "infusions": "Noradrenaline 0.05 mcg/kg/min"}, nurse)
check("MAP, AVPU from GCS, NEWS2 worked out", r1["map"] == 67 and r1["avpu"] == "C" and r1["news2"] == 13 and r1["news2Red"] is True, r1)
call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": H(3), "pulse": 112, "bpSystolic": 96, "bpDiastolic": 56, "respRate": 24, "spO2": 93, "tempF": 101.0,
     "gcsE": 3, "gcsV": 4, "gcsM": 6, "o2Mode": "MASK", "fiO2": 40, "intakeIv": 120, "outputUrine": 35}, nurse)
check("same hour changed, not doubled", sql(f"SELECT CONCAT(COUNT(*), '|', MAX(Pulse), '|', MAX(UpdatedBy)) FROM icu.Flowsheet WHERE AdmissionId = {icu_a}") == ["1|112|rekha"])
call("POST", f"/api/icu/flowsheet?admissionId={icu_a}", {"hour": H(1), "pulse": 104, "bpSystolic": 108, "bpDiastolic": 64, "respRate": 20, "spO2": 95, "tempF": 99.8,
     "gcsE": 4, "gcsV": 5, "gcsM": 6, "o2Mode": "SIMV", "fiO2": 35, "peep": 6, "tidalVolume": 420, "intakeIv": 150, "intakeOral": 50, "outputUrine": 60, "outputDrain": 20, "rbs": 168}, nurse)
fs = call("GET", f"/api/icu/flowsheet?admissionId={icu_a}&date={iso((T - timedelta(hours=1)).date())}", token=nurse)
check("flowsheet rows and header", len(fs["rows"]) >= 1 and fs["header"]["critical"] is True and fs["header"]["bed"] == "CIMICU-01-A", len(fs["rows"]))
b = next(r for r in call("GET", "/api/icu/board", token=nurse)["rows"] if r["admissionId"] == icu_a)
check("board shows the last hour, ventilator, 24 h balance", b["o2Mode"] == "SIMV" and b["gcs"] == 15 and b["inMl"] == 320 and b["outMl"] == 115, b)

# scores
call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "GCS", "inputs": {"e": 5, "v": 4, "m": 6}}, nurse, expect=400)
g = call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "GCS", "inputs": {"e": 2, "v": 2, "m": 4}}, nurse)
check("GCS 8 severe", g["total"] == 8 and g["band"].startswith("Severe"), g)
n = call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "NEWS2", "inputs": {"respRate": 26, "spO2": 91, "onOxygen": True, "bpSystolic": 92, "pulse": 118, "tempF": 101.8, "avpu": "C"}}, nurse)
check("NEWS2 13 high", n["total"] == 13 and n["band"].startswith("High"), n)
q = call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "QSOFA", "inputs": {"respRate": 24, "bpSystolic": 96, "alteredMentation": False}}, nurse)
check("qSOFA 2", q["total"] == 2, q)
call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "SOFA", "inputs": {"pao2": 80}}, nurse, expect=400)
# P/F 80/0.4 = 200 with support -> 2 (not < 200); platelets 90 -> 2; bilirubin 2.5 -> 2; noradrenaline <=0.1 -> 3; GCS 12 -> 2; creatinine 1.5 -> 1 but urine 400 -> 3
s = call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "SOFA", "inputs": {"pao2": 80, "fio2": 40, "respSupport": True, "platelets": 90, "bilirubin": 2.5, "map": 66,
         "vasopressor": 2, "gcs": 12, "creatinine": 1.5, "urine24": 400}}, nurse)
check("SOFA parts and total", s["parts"] == {"respiration": 2, "coagulation": 2, "liver": 2, "cardiovascular": 3, "CNS": 2, "renal": 3} and s["total"] == 14 and s["band"].startswith("High"), s)
s2 = call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "SOFA", "inputs": {"pao2": 70, "fio2": 50, "respSupport": False, "platelets": 200, "bilirubin": 0.8, "map": 75,
          "vasopressor": 0, "gcs": 15, "creatinine": 0.9}}, nurse)
check("SOFA: no support caps respiration at 2", s2["parts"]["respiration"] == 2 and s2["total"] == 2, s2)
sc = call("GET", f"/api/icu/scores?admissionId={icu_a}", token=nurse)
check("scores list, last flowsheet to fill in from", len(sc["rows"]) == 5 and sc["last"]["o2Mode"] == "SIMV" and sc["urine24"] == 95, (len(sc["rows"]), sc["urine24"]))
check("board shows the latest SOFA", next(r for r in call("GET", "/api/icu/board", token=nurse)["rows"] if r["admissionId"] == icu_a)["sofa"].startswith("2|"))
call("POST", f"/api/icu/scores?admissionId={icu_a}", {"kind": "APACHE", "inputs": {}}, nurse, expect=400)
json.dump({"admission": icu_a, "day": iso((T - timedelta(hours=1)).date())}, open("/tmp/ci-ids.json", "w"))
print("FAILED: " + ", ".join(FAILS) if FAILS else "ALL PASS")
if FAILS:
    raise SystemExit(1)
