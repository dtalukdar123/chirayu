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
import secrets, base64, datetime, urllib.request, urllib.error
today = datetime.date.today()
def anon(method, path, body=None, expect=200):
    req = urllib.request.Request(BASE + path, method=method, data=json.dumps(body).encode() if body is not None else None, headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req) as r: code, data = r.status, r.read()
    except urllib.error.HTTPError as e: code, data = e.code, e.read()
    if code != expect: print(f"{method} {path} -> {code} (expected {expect}): {data[:300]}"); FAILS.append(f"{method} {path} {code}")
    try: return json.loads(data)
    except Exception: return data
# roles and users: a HOD, HR, the CEO
sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIHOD', N'CI HOD', 'ci'), ('CICEO', N'CI CEO', 'ci');
INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('hr.hiring.request'), ('hr.hiring.interview')) v(p) WHERE Code = 'CIHOD';
INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('hr.hiring.approve'), ('hr.hiring.interview'), ('hr.hiring.view')) v(p) WHERE Code = 'CICEO';""")
def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.upper(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]
hod, hr, ceo, docu = user("cihod", "CIHOD"), user("cihr", "HR"), user("ciceo", "CICEO"), user("cidoc", "DOCTOR")

# ---- requisition: HOD raises → HR checks → CEO approves
nurse = "STAFF_NURSE"
rq = call("POST", "/api/hr/hiring/requisitions", {"departmentId": dep, "designationCode": nurse, "positions": 1, "reason": "NEW", "employmentTypeCode": "PROB", "staffCategoryCode": "NURSING",
           "qualification": "B.Sc Nursing", "experience": "2 years", "salaryFrom": 300000, "salaryTo": 420000, "justification": "New ward opening"}, hod)
check("requisition raised", rq["status"] == "SUBMITTED" and rq["reqNo"].startswith("MRF/"), rq)
call("POST", "/api/hr/hiring/requisitions", {"departmentId": dep, "designationCode": nurse, "positions": 1, "reason": "REPLACEMENT", "justification": "x"}, hod, expect=400)
call("POST", f"/api/hr/hiring/requisitions/action?id={rq['id']}", {"action": "approve"}, hod, expect=403)
call("POST", f"/api/hr/hiring/requisitions/action?id={rq['id']}", {"action": "approve"}, ceo, expect=403)
r = call("POST", f"/api/hr/hiring/requisitions/action?id={rq['id']}", {"action": "hr-ok", "note": "Budget fine"}, hr)
check("HR checked", r["status"] == "HR_OK" and r["hrBy"] == "cihr")
call("POST", f"/api/hr/hiring/requisitions/action?id={rq['id']}", {"action": "approve"}, hr, expect=403)
r = call("POST", f"/api/hr/hiring/requisitions/action?id={rq['id']}", {"action": "approve"}, ceo)
check("CEO approved", r["status"] == "APPROVED" and r["approvedBy"] == "ciceo")
call("GET", "/api/hr/hiring/requisitions", token=docu, expect=403)
mine = call("GET", "/api/hr/hiring/requisitions?status=OPEN", token=hod)
check("HOD sees own requisitions", [x["id"] for x in mine] == [rq["id"]])

# ---- opening, published on the careers page
op = call("POST", "/api/hr/hiring/openings", {"requisitionId": rq["id"], "title": "Staff Nurse (ICU)", "departmentId": dep, "designationCode": nurse, "positions": 1, "location": "Jaipur",
          "description": "Care of ICU patients.", "requirements": "B.Sc Nursing", "salaryText": "₹3–4.2 lakh a year", "published": True, "status": "OPEN", "employmentTypeCode": "PROB", "staffCategoryCode": "NURSING"}, hr)
check("opening made", op["code"].startswith("JOB") and op["reqNo"] == rq["reqNo"], op)
call("POST", "/api/hr/hiring/openings", {"title": "x", "departmentId": dep, "designationCode": nurse, "positions": 1}, hod, expect=403)
pub = anon("GET", "/api/public/careers")
check("careers page lists it", any(j["code"] == op["code"] and j["title"] == "Staff Nurse (ICU)" for j in pub), pub)

# ---- applications
pdf = "data:application/pdf;base64," + base64.b64encode(b"%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF").decode()
png = "data:image/png;base64," + base64.b64encode(bytes.fromhex(open(".github/ci/photo.hex").read().strip())).decode()
apply = {"openingCode": op["code"], "name": "Priya Meena", "mobile": "9829011111", "email": "priya@example.com", "gender": "F", "dob": "1997-03-12", "city": "Jaipur",
         "qualification": "B.Sc Nursing", "experienceYears": 3, "expectedCtc": 400000, "resumeName": "priya-cv.pdf", "resume": pdf, "consent": True}
a1 = anon("POST", "/api/public/careers/apply", apply)
check("applied online", str(a1.get("appNo", "")).startswith("APP/"), a1)
anon("POST", "/api/public/careers/apply", apply, expect=409)
anon("POST", "/api/public/careers/apply", dict(apply, mobile="9829011112", resume="data:application/pdf;base64," + base64.b64encode(b"not a pdf").decode()), expect=400)
anon("POST", "/api/public/careers/apply", dict(apply, mobile="9829011113", website="http://spam"), expect=400)
anon("POST", "/api/public/careers/apply", dict(apply, mobile="9829011114", consent=False), expect=400)
w = call("POST", "/api/hr/hiring/applications", {"openingId": op["id"], "name": "Rahul Saini", "mobile": "9829022222", "gender": "M", "source": "REFERRAL", "referredBy": "Dr Mathur", "experienceYears": 1}, hr)
check("walk-in added", w["row"]["source"] == "REFERRAL" and w["row"]["stage"] == "APPLIED")
apps = call("GET", f"/api/hr/hiring/applications?openingId={op['id']}", token=hr)
p1 = [x for x in apps if x["appNo"] == a1["appNo"]][0]
check("online application with CV", p1["hasResume"] and p1["source"] == "ONLINE")
call("GET", f"/api/hr/hiring/applications", token=hod, expect=403)

# ---- screening and interviews HOD → HR → CEO
x = call("POST", f"/api/hr/hiring/stage?id={p1['id']}", {"stage": "SHORTLISTED", "rating": 4, "note": "Good ICU experience"}, hr)
check("shortlisted", x["row"]["stage"] == "SHORTLISTED" and x["row"]["rating"] == 4)
at = (today + datetime.timedelta(days=1)).isoformat() + "T11:00"
call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "HR", "at": at, "mode": "IN_PERSON", "interviewerUser": "cihr"}, hr, expect=400)
x = call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "HOD", "at": at, "mode": "IN_PERSON", "place": "Nursing office", "interviewerUser": "cihod"}, hr)
check("HOD round scheduled", x["row"]["stage"] == "INTERVIEW" and x["interviews"][0]["interviewerName"] == "CIHOD")
my = call("GET", "/api/hr/hiring/interviews/mine", token=hod)
check("HOD sees it", len(my) == 1 and my[0]["mayRecord"] and my[0]["candidate"] == "Priya Meena", my)
call("GET", f"/api/hr/hiring/application?id={p1['id']}", token=hod)   # the interviewer may open the candidate
call("POST", f"/api/hr/hiring/interviews/result?id={my[0]['id']}", {"result": "PASS", "remarks": "ok"}, ceo, expect=403)
x = call("POST", f"/api/hr/hiring/interviews/result?id={my[0]['id']}", {"result": "PASS", "scores": {"Knowledge": 4, "Communication": 5}, "remarks": "Knows ICU care well"}, hod)
check("HOD passed", x["interviews"][0]["result"] == "PASS" and x["row"]["stage"] == "INTERVIEW")
call("POST", f"/api/hr/hiring/interviews/result?id={my[0]['id']}", {"result": "FAIL", "remarks": "again"}, hod, expect=403)
call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "CEO", "at": at, "interviewerUser": "ciceo"}, hr, expect=400)
x = call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "HR", "at": at, "interviewerUser": "cihr"}, hr)
ivhr = [i for i in x["interviews"] if i["round"] == "HR"][0]
call("POST", f"/api/hr/hiring/interviews/result?id={ivhr['id']}", {"result": "PASS", "remarks": "Salary agreed at 3.6 lakh"}, hr)
x = call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "CEO", "at": at, "mode": "VIDEO", "interviewerUser": "ciceo"}, hr)
ivc = [i for i in x["interviews"] if i["round"] == "CEO"][0]
x = call("POST", f"/api/hr/hiring/interviews/result?id={ivc['id']}", {"result": "PASS", "remarks": "Approved"}, ceo)
check("selected after the CEO round", x["row"]["stage"] == "SELECTED")
# the other candidate fails at the HOD round
y = call("POST", "/api/hr/hiring/interviews", {"applicationId": w["row"]["id"], "round": "HOD", "at": at, "interviewerName": "Dr Visiting Panel"}, hr)
y = call("POST", f"/api/hr/hiring/interviews/result?id={y['interviews'][0]['id']}", {"result": "FAIL", "remarks": "Not enough experience"}, hr)
check("not selected", y["row"]["stage"] == "REJECTED")

# ---- offer (LOI), the candidate's page, documents, joining
call("POST", f"/api/hr/hiring/offer?id={w['row']['id']}", {"ctc": 300000, "joiningDate": today.isoformat()}, hr, expect=403)
join = (today + datetime.timedelta(days=10)).isoformat()
x = call("POST", f"/api/hr/hiring/offer?id={p1['id']}", {"ctc": 360000, "joiningDate": join, "designationCode": nurse, "departmentId": dep, "note": "Probation of six months."}, hr)
check("LOI issued", x["row"]["stage"] == "OFFERED" and x["loiNo"].startswith("LOI/") and x["offerCtc"] == 360000, x.get("loiNo"))
key = x["portalKey"]
anon("GET", "/api/public/candidate?k=" + "0" * 32, expect=404)
pp = anon("GET", "/api/public/candidate?k=" + key)
check("candidate page shows the offer", pp["stage"] == "OFFERED" and pp["loiNo"] == x["loiNo"] and pp["offerCtc"] == 360000 and any(d["code"] == "PHOTO" for d in pp["docs"]), pp)
pp = anon("POST", "/api/public/candidate/doc?k=" + key, {"docType": "PHOTO", "fileName": "me.png", "file": png})
check("photo sent", [d for d in pp["docs"] if d["code"] == "PHOTO"][0]["status"] == "RECEIVED")
anon("POST", "/api/public/candidate/doc?k=" + key, {"docType": "EDU", "fileName": "x.pdf", "file": "data:application/pdf;base64," + base64.b64encode(b"MZ fake").decode()}, expect=400)
anon("POST", "/api/public/candidate/doc?k=" + key, {"docType": "EDU", "fileName": "edu.pdf", "file": pdf})
new_join = (today + datetime.timedelta(days=7)).isoformat()
pp = anon("POST", "/api/public/candidate/respond?k=" + key, {"accept": True, "joiningDate": new_join, "note": "Thank you"})
check("accepted by the candidate", pp["stage"] == "ACCEPTED" and pp["response"] == "ACCEPTED" and pp["joiningDate"] == new_join, pp)
anon("POST", "/api/public/candidate/respond?k=" + key, {"accept": False}, expect=403)
a = call("GET", f"/api/hr/hiring/application?id={p1['id']}", token=hr)
for d in a["docs"]:
    a = call("POST", f"/api/hr/hiring/docs/check?id={d['id']}", {"status": "VERIFIED"}, hr)
check("documents verified", all(d["status"] == "VERIFIED" for d in a["docs"]) and len(a["docs"]) == 2)
s = call("GET", "/api/hr/hiring/summary", token=hr)
check("summary", s["joiningThisWeek"] == 1 and s["openOpenings"] == 1, s)
t = call("GET", "/api/tasks?keys=hr.joining,hr.reqcheck,hr.new", token=hr)
check("task board counts", t.get("hr.joining") == 1, t)
call("POST", f"/api/hr/hiring/join?id={p1['id']}", {"joinedOn": (today + datetime.timedelta(days=1)).isoformat()}, hr, expect=400)
x = call("POST", f"/api/hr/hiring/join?id={p1['id']}", {"joinedOn": today.isoformat(), "title": "MS"}, hr)
check("joined: employee record made", x["row"]["stage"] == "JOINED" and x["employeeCode"], x.get("employeeCode"))
emp = sql(f"SELECT FirstName + '|' + ISNULL(LastName,'') + '|' + ISNULL(DesignationCode,'') + '|' + ISNULL(EmploymentTypeCode,'') + '|' + CAST(CASE WHEN PhotoData IS NULL THEN 0 ELSE 1 END AS varchar) + '|' + ISNULL(Mobile,'') FROM hr.Employee WHERE EmployeeId = {x['employeeId']}")[0]
check("employee details", emp == "Priya|Meena|STAFF_NURSE|PROB|1|9829011111", emp)
check("requisition filled, opening closed", sql(f"SELECT Status FROM hr.Requisition WHERE RequisitionId = {rq['id']}")[0] == "FILLED" and sql(f"SELECT Status FROM hr.Opening WHERE OpeningId = {op['id']}")[0] == "CLOSED")
check("off the careers page", not any(j["code"] == op["code"] for j in anon("GET", "/api/public/careers")))
check("candidate page after joining", anon("GET", "/api/public/candidate?k=" + key)["stage"] == "JOINED")
check("history kept", len(x["log"]) >= 10, len(x["log"]))
# a second opening for the screens: open, with candidates at several stages
op2 = call("POST", "/api/hr/hiring/openings", {"title": "Pharmacist", "departmentId": dep, "designationCode": "PHARMACIST", "positions": 2, "location": "Jaipur", "published": True, "status": "OPEN", "description": "OP and IP pharmacy."}, hr)
for i, n in enumerate(["Anil Sharma", "Kavita Jain", "Mohit Soni", "Neha Gupta"]):
    anon("POST", "/api/public/careers/apply", dict(apply, openingCode=op2["code"], name=n, mobile=f"98290333{i:02d}", email=f"c{i}@example.com"))
rq2 = call("POST", "/api/hr/hiring/requisitions", {"departmentId": dep, "designationCode": "LAB_TECH", "positions": 2, "reason": "EXPANSION", "justification": "Night shift"}, hod)
json.dump({"app": p1["id"], "key": key, "op2": op2["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
