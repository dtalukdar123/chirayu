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
fac = sql("SELECT FacilityId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0]


# ---------- doctors: CI-DOC and CI-DOC2 in General Medicine, CI-DOC3 in Surgery
sql(f"""IF NOT EXISTS (SELECT 1 FROM core.Department WHERE Code = 'CI-SUR') INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy) VALUES ({fac}, 'CI-SUR', N'General Surgery (CI)', 'CLINICAL', 'ci');
IF NOT EXISTS (SELECT 1 FROM opd.Doctor WHERE Code = 'CI-DOC2') INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy) VALUES ({fac}, 'CI-DOC2', N'Ravi Gupta', {dep}, 'ci');
IF NOT EXISTS (SELECT 1 FROM opd.Doctor WHERE Code = 'CI-DOC3') INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy) SELECT {fac}, 'CI-DOC3', N'Meena Joshi', DepartmentId, 'ci' FROM core.Department WHERE Code = 'CI-SUR';""")
doc2 = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC2'")[0]); doc3 = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC3'")[0])
sur = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-SUR'")[0])
def visit(u, d):
    try: return call("POST", "/api/opd/visits", {"uhid": u, "doctorId": d}, tok)["id"]
    except SystemExit as ex:
        print("visit by API failed:", ex)
        pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{u}'")[0]
        return int(sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CreatedBy)
            OUTPUT INSERTED.VisitId SELECT 'OPCI{d}', d.FacilityId, {pid}, d.DoctorId, d.DepartmentId, CAST(GETDATE() AS date), 1, 'NEW', 0, 'WAITING', 'ci' FROM opd.Doctor d WHERE d.DoctorId = {d}""")[0])
v1, v2, v3 = visit(uhid, doc), visit(uhid2, doc2), visit(uhid, doc3)

SESS = {}
def user(name, link, doctor=None):
    u = call("POST", "/api/users", {"username": name, "displayName": name.title(), "linkType": link, "doctorId": doctor, "roles": ["DOCTOR"], "active": True}, tok)
    sql(f"UPDATE sec.AppUser SET MustChangePassword = 0 WHERE Username = '{name}'")
    ses = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})
    SESS[name] = ses
    return u["user"]["id"], ses["token"]
uid_d, td = user("drverma", "DOCTOR", doc)
uid_n, tn = user("mrdesk", "NONE")
def sees(t): return sorted(x["id"] for x in call("GET", f"/api/emr/doctors?date={today}", token=t)["doctors"])
def wl(t, d, expect=200): return call("GET", f"/api/emr/worklist?date={today}&doctorId={d}", token=t, expect=expect)
def enc(t, v, expect=200): return call("GET", f"/api/emr/encounter?visitId={v}", token=t, expect=expect)
def setacc(uid, **b): return call("PUT", f"/api/emr/access?userId={uid}", b, tok)

# admin: every doctor
ad = call("GET", f"/api/emr/doctors?date={today}", token=tok)
check("admin sees all doctors, with today's numbers", ad["all"] and {doc, doc2, doc3} <= {x["id"] for x in ad["doctors"]}
      and [x for x in ad["doctors"] if x["id"] == doc2][0]["total"] >= 1, ad)
# a doctor by default: own patients only
me = call("GET", f"/api/emr/doctors?date={today}", token=td)
check("doctor by default: only own", sees(td) == [doc] and me["me"]["id"] == doc and not me["all"], me)
check("own worklist", any(x["visitId"] == v1 for x in call("GET", f"/api/emr/worklist?date={today}", token=td)["visits"]))
e = wl(td, doc2, 409); check("another doctor's worklist refused", "may not" in json.dumps(e), e)
enc(td, v1); e = enc(td, v2, 409); check("another doctor's note refused", "Ravi Gupta" in json.dumps(e), e)
call("PUT", f"/api/emr/encounter?visitId={v2}", {"complaints": "x"}, td, expect=409)
call("POST", f"/api/emr/scribe?visitId={v2}", {"transcript": "x" * 40, "consent": True}, td, expect=409)
# head of department
setacc(uid_d, ownDepartment=True)
check("head of department: own department", sees(td) == sorted([doc, doc2]), sees(td))
wl(td, doc2); enc(td, v2); wl(td, doc3, 409); enc(td, v3, 409)
# plus another department
setacc(uid_d, ownDepartment=True, departmentIds=[sur])
check("plus Surgery", sees(td) == sorted([doc, doc2, doc3]), sees(td)); enc(td, v3)
# chosen doctors only
setacc(uid_d, doctorIds=[doc3])
check("chosen doctor", sees(td) == sorted([doc, doc3]), sees(td)); wl(td, doc2, 409)
# all
setacc(uid_d, allDoctors=True)
check("all doctors", call("GET", f"/api/emr/doctors?date={today}", token=td)["all"] and len(sees(td)) >= 3)
# back to default
acc = setacc(uid_d, useDefault=True)
check("default again", sees(td) == [doc] and not [u for u in acc["users"] if u["userId"] == uid_d][0]["configured"], acc["users"][:2])
# a login that is not a doctor: all by default, then only Surgery
check("not a doctor: all by default", call("GET", f"/api/emr/doctors?date={today}", token=tn)["all"])
call("GET", f"/api/emr/worklist?date={today}", token=tn)
setacc(uid_n, departmentIds=[sur])
check("not a doctor limited to Surgery", sees(tn) == [doc3], sees(tn)); wl(tn, doc, 409); enc(tn, v3)
call("PUT", f"/api/emr/access?userId={uid_n}", {"departmentIds": [999999]}, tok, expect=400)
call("GET", "/api/emr/access", token=td, expect=403)
acc = call("GET", "/api/emr/access", token=tok)
r = [u for u in acc["users"] if u["userId"] == uid_n][0]
check("settings list", r["configured"] and r["departmentIds"] == [sur] and any(u["userId"] == uid_d and u["doctorId"] == doc for u in acc["users"]), r)
setacc(uid_d, ownDepartment=True, doctorIds=[doc3])
json.dump({"drverma": SESS["drverma"], "v2": v2}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
