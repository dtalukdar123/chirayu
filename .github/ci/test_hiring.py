"""CI only: change 091 discharge summary against a fresh database (see db-test.yml)."""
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
import secrets, base64, datetime
today = datetime.date.today()
doc = int(sql("SELECT TOP 1 DoctorId FROM opd.Doctor ORDER BY DoctorId")[0])
fac = int(sql("SELECT FacilityId FROM pat.Patient WHERE Uhid = '" + uhid + "'")[0])
def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.upper(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]
P, Q, R = sql("SELECT TOP 3 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
beds = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]
freq = sql("SELECT TOP 1 Code FROM emr.Frequency ORDER BY Code")[0]
dtok = user("cidoc", "DOCTOR")
sql(f"UPDATE opd.Doctor SET UserId = (SELECT UserId FROM sec.AppUser WHERE Username = 'cidoc') WHERE DoctorId = {doc}")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIBILL', N'CI biller', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, 'bill.view' FROM sec.Role WHERE Code = 'CIBILL';")
btok = user("cibill", "CIBILL")

# ---- the doctor's emergency list
er = call("POST", "/api/er/visits", {"uhid": P, "arrivalMode": "WALK_IN", "chiefComplaint": "Chest pain since morning"}, tok)
erid = er["id"]
b = call("GET", "/api/er/doctor-board", token=dtok)
check("doctor sees the emergency board", any(r["id"] == erid and not r.get("doctorId") for r in b), b)
call("GET", "/api/er/doctor-board", token=btok, expect=403)
call("POST", f"/api/er/take?id={erid}", {}, tok, expect=400)          # admin is not linked to a doctor
tk = call("POST", f"/api/er/take?id={erid}", {}, dtok)
check("doctor takes the patient", tk["doctorId"] == doc, tk)
call("POST", f"/api/er/take?id={erid}", {}, dtok)                      # again: no change
t = call("GET", "/api/tasks?keys=doc.er", token=dtok)
check("task: my patients in emergency", t.get("doc.er") == 1, t)

# ---- admission, discharge summary
call("POST", "/api/ipd/admissions", {"uhid": Q, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": beds[0], "diagnosis": "Community acquired pneumonia", "deposit": {"mode": "CASH", "amount": 1000}}, tok)
aid = int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{Q}' AND a.Status = 'ADMITTED'")[0])
sql(f"""INSERT nur.Vitals (AdmissionId, TakenAt, Pulse, BpSystolic, BpDiastolic, TempF, SpO2, By_) VALUES ({aid}, SYSUTCDATETIME(), 82, 118, 76, 98.4, 97, 'ci')""")
g = call("GET", f"/api/discharge?admissionId={aid}", token=dtok)
check("nothing saved yet, suggestions offered", g.get("summary") is None and g["suggested"]["diagnoses"][0]["description"] == "Community acquired pneumonia"
      and "BP 118/76" in (g["suggested"].get("vitalsAtDischarge") or "") and g["admission"]["ipNo"], g)
body = {"dischargeType": "NORMAL", "chiefComplaints": "Fever and cough for 5 days", "diagnoses": g["suggested"]["diagnoses"]}
call("PUT", f"/api/discharge?admissionId={aid}", body, btok, expect=403)
s = call("PUT", f"/api/discharge?admissionId={aid}", body, dtok)
check("draft saved", s["status"] == "DRAFT" and s["version"] == 0, s)
call("POST", f"/api/discharge/finalise?admissionId={aid}", body, dtok, expect=400)                      # no course in hospital
full = {**body, "courseInHospital": "Treated with IV antibiotics. Afebrile from day 3.", "conditionAtDischarge": "Stable", "vitalsAtDischarge": "BP 118/76",
        "diagnoses": [{"icdCode": None, "description": "Community acquired pneumonia", "kind": "PRIMARY"}, {"description": "Type 2 diabetes", "kind": "COMORBID"}],
        "medicines": [{"drugName": "Amoxicillin-clavulanate 625", "dose": "1 tab", "frequencyCode": freq, "days": 5, "remarks": "After food"}],
        "advice": "Soft diet", "whenToReturn": "Fever or breathlessness", "followUpDate": "2027-01-05", "followUpDoctorId": doc}
call("POST", f"/api/discharge/finalise?admissionId={aid}", {**full, "medicines": [{"drugName": "X", "frequencyCode": "NOPE"}]}, dtok, expect=400)
call("POST", f"/api/discharge/finalise?admissionId={aid}", {**full, "dischargeType": "DEATH"}, dtok, expect=400)   # cause and time of death
f1 = call("POST", f"/api/discharge/finalise?admissionId={aid}", full, dtok)
check("finalised v1", f1["status"] == "FINAL" and f1["version"] == 1 and len(f1["diagnoses"]) == 2 and f1["medicines"][0]["days"] == 5, f1)
call("PUT", f"/api/discharge?admissionId={aid}", {**full, "advice": "Normal diet"}, dtok, expect=400)          # final: needs a reason
f2 = call("PUT", f"/api/discharge?admissionId={aid}", {**full, "advice": "Normal diet", "reason": "Diet advice corrected"}, dtok)
check("correction makes v2", f2["status"] == "FINAL" and f2["version"] == 2 and f2["advice"] == "Normal diet", f2)
v1 = call("GET", f"/api/discharge/version?admissionId={aid}&v=1", token=dtok)
check("v1 kept as it was", v1["advice"] == "Soft diet", v1)
g = call("GET", f"/api/discharge?admissionId={aid}", token=dtok)
check("versions listed", [v["version"] for v in g["versions"]] == [2, 1] and g["versions"][0]["reason"] == "Diet advice corrected", g["versions"])
st = call("GET", f"/api/discharge/status?admissionId={aid}", token=btok)
check("status for billing", st["status"] == "FINAL" and st["version"] == 2, st)
ls = call("GET", "/api/discharge/list?state=FINAL", token=dtok)
check("list: final", any(x["id"] == aid for x in ls["items"]) and ls["counts"]["final"] >= 1, ls)
ls = call("GET", "/api/discharge/list?state=PENDING", token=dtok)
check("list: pending excludes it", not any(x["id"] == aid for x in ls["items"]), ls)
t = call("GET", "/api/tasks?keys=doc.dsum,doc.inpatients", token=dtok)
check("tasks", t.get("doc.dsum") == 0 and t.get("doc.inpatients", 0) >= 1, t)

# a second admission left as a draft, for the screens
call("POST", "/api/ipd/admissions", {"uhid": R, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": beds[1], "diagnosis": "Acute gastroenteritis", "deposit": {"mode": "CASH", "amount": 500}}, tok)
aid2 = int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{R}' AND a.Status = 'ADMITTED'")[0])

json.dump({"aid": aid, "aid2": aid2, "erid": erid}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
