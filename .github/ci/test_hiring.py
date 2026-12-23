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
sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIREV', N'CI reviewer', 'ci');
INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, 'hr.hiring.review' FROM sec.Role WHERE Code = 'CIREV';""")
rev = user("cirev", "CIREV")
def raw(path, token):
    req = urllib.request.Request(BASE + path, headers={"Authorization": "Bearer " + token})
    try:
        with urllib.request.urlopen(req) as r: return r.status, r.headers.get("Content-Type", "")
    except urllib.error.HTTPError as ex: return ex.code, ""

# ---- MRF (change 082): the form, the approval matrix, approve / return / resubmit
nurse = "STAFF_NURSE"
form = {"requestType": "NEW", "departmentId": dep, "designationCode": nurse, "positionTitle": "Staff Nurse (ICU)", "location": "JMCHRC, Jaipur", "positions": 1,
        "neededBy": (today + datetime.timedelta(days=30)).isoformat(), "positionLevel": "JUNIOR", "isMedical": False, "employmentTypeCode": "PROB", "staffCategoryCode": "NURSING",
        "ageGroup": "22 - 35", "experience": "2 years", "experienceType": "ICU", "qualification": "B.Sc Nursing", "salaryFrom": 300000, "salaryTo": 420000,
        "orgStructure": "Reports to the ICU in-charge", "jobDescription": "Patient care in the ICU.", "justification": "New ward opening"}
call("POST", "/api/hr/hiring/requisitions", dict(form, jobDescription=None), hod, expect=400)
call("POST", "/api/hr/hiring/requisitions", dict(form, requestType="REPLACEMENT"), hod, expect=400)
call("POST", "/api/hr/hiring/requisitions", dict(form, positionLevel=None), hod, expect=400)
rq = call("POST", "/api/hr/hiring/requisitions", form, hod)
check("requisition saved", rq["status"] == "SAVED" and rq["reqNo"].startswith("MRF/") and rq["canSend"] and rq["canEdit"] and not rq.get("chain"), rq)
rq = call("POST", f"/api/hr/hiring/requisitions?id={rq['id']}", dict(form, ageGroup="22 - 36"), hod)
check("saved requisition changed", rq["ageGroup"] == "22 - 36" and rq["raisedByName"] == "CIHOD")
call("POST", f"/api/hr/hiring/requisitions?id={rq['id']}", form, ceo, expect=403)
# no approvers yet: it cannot be sent
call("POST", f"/api/hr/hiring/requisitions/submit?id={rq['id']}", form, hod, expect=400)
call("POST", "/api/hr/hiring/mrf-matrix/approver", {"authorityCode": "HOD", "username": "cihod", "departmentId": dep}, hod, expect=403)
for a in [("HOD", "cihod", dep), ("HEADHR", "cihr", None), ("CEO", "ciceo", None), ("ROMCOM", "ciceo", None), ("MEDADMIN", "ciceo", None)]:
    mx = call("POST", "/api/hr/hiring/mrf-matrix/approver", {"authorityCode": a[0], "username": a[1], "departmentId": a[2]}, hr)
call("POST", "/api/hr/hiring/mrf-matrix/approver", {"authorityCode": "HOD", "username": "cihod", "departmentId": dep}, hr, expect=400)
check("approvers set", len(mx["approvers"]) == 5 and len(mx["rules"]) == 5, len(mx["approvers"]))
call("POST", "/api/hr/hiring/mrf-matrix/rule", {"name": "Bad", "steps": "HOD, NOBODY"}, hr, expect=400)
mx = call("POST", "/api/hr/hiring/mrf-matrix/rule", {"name": "High CTC", "requestType": "NEW_ADD", "ctcFrom": 1000000, "steps": "hod > headhr + romcom > ceo", "sortOrder": 5}, hr)
check("rule with a CTC band", any(r["name"] == "High CTC" and r["steps"] == "HOD, HEADHR+ROMCOM, CEO" for r in mx["rules"]))
pv = call("POST", "/api/hr/hiring/requisitions/route", {"requestType": "NEW", "isMedical": False, "positionLevel": "JUNIOR", "departmentId": dep, "salaryTo": 1200000}, hod)
check("route by salary band", pv["rule"] == "High CTC" and [(i["step"], i["code"]) for i in pv["items"]] == [(1, "HOD"), (2, "HEADHR"), (2, "ROMCOM"), (3, "CEO")], pv)
pv = call("POST", "/api/hr/hiring/requisitions/route", {"requestType": "REPLACEMENT", "isMedical": True, "positionLevel": "JUNIOR", "departmentId": dep}, hod)
check("route: medical replacement", [i["code"] for i in pv["items"]] == ["HOD", "MEDADMIN", "HEADHR", "CEO"] and pv["items"][0]["approvers"] == ["CIHOD"], pv)
rq = call("POST", f"/api/hr/hiring/requisitions/submit?id={rq['id']}", form, hod)
check("sent for approval", rq["status"] == "PENDING" and [c["code"] for c in rq["chain"]] == ["HOD", "HEADHR", "CEO"] and rq["chain"][0]["status"] == "PENDING"
      and rq["ruleName"].startswith("New / additional") and not rq["canEdit"], rq.get("chain"))
call("POST", f"/api/hr/hiring/requisitions?id={rq['id']}", form, hod, expect=403)
call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "approve"}, ceo, expect=403)
call("GET", "/api/hr/hiring/requisitions?scope=mine", token=docu, expect=403)
w = call("GET", "/api/hr/hiring/requisitions?scope=approvals", token=hod)
check("waiting for the HOD", [x["id"] for x in w] == [rq["id"]] and w[0]["waitingFor"] == "HOD (as per the department)", w)
r = call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "approve", "remarks": "Needed"}, hod)
check("HOD approved: next step HR", r["status"] == "PENDING" and r["currentStep"] == 2 and r["chain"][0]["actedBy"] == "cihod" and r["chain"][1]["status"] == "PENDING")
call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "return"}, hr, expect=400)
r = call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "return", "remarks": "Add the CTC basis"}, hr)
check("returned for correction", r["status"] == "RETURNED" and r["chain"][2]["status"] == "CANCELLED")
t = call("GET", "/api/tasks?keys=hr.myreq", token=hod)
check("task: returned to me", t.get("hr.myreq") == 1, t)
call("POST", f"/api/hr/hiring/requisitions?id={rq['id']}", form, hod, expect=403)
r = call("POST", f"/api/hr/hiring/requisitions/submit?id={rq['id']}", dict(form, justification="New ward opening; CTC as per the nursing grade"), hod)
check("resubmitted: round 2", r["status"] == "PENDING" and r["cycle"] == 2 and len(r["history"]) == 3 and len(r["chain"]) == 3, (r.get("cycle"), len(r.get("history") or [])))
for who in [hod, hr]:
    r = call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "approve"}, who)
t = call("GET", "/api/tasks?keys=hr.reqapprove", token=ceo)
check("task: waiting for the CEO", t.get("hr.reqapprove") == 1, t)
r = call("POST", f"/api/hr/hiring/requisitions/act?id={rq['id']}", {"action": "approve", "remarks": "OK"}, ceo)
check("CEO approved", r["status"] == "APPROVED" and r["decidedAt"] and all(c["status"] == "APPROVED" for c in r["chain"]), r.get("status"))
call("POST", f"/api/hr/hiring/requisitions/withdraw?id={rq['id']}", {}, hod, expect=403)
acted = call("GET", "/api/hr/hiring/requisitions?scope=acted", token=hr)
check("HR's list of acted", [x["id"] for x in acted] == [rq["id"]])
reg = call("GET", "/api/hr/hiring/requisitions?scope=all", token=hr)
check("register", [x["reqNo"] for x in reg] == [rq["reqNo"]])
call("GET", "/api/hr/hiring/requisitions?scope=all", token=hod, expect=403)
mine = call("GET", "/api/hr/hiring/requisitions?scope=mine&status=OPEN", token=hod)
check("HOD sees own requisitions", [x["id"] for x in mine] == [rq["id"]])
t = call("GET", "/api/tasks?keys=hr.reqcheck", token=hr)
check("task: opening to make", t.get("hr.reqcheck") == 1, t)
# a replacement, from the employee list, rejected by HR
emps = call("GET", "/api/hr/hiring/requisitions/employees?q=", token=hod)
check("employees to pick", isinstance(emps, list))
rep = dict(form, requestType="REPLACEMENT", isMedical=True, exitName="Old Nurse", exitEmpCode="E-99", exitReason="Resigned", exitLastDay=today.isoformat(), exitCtc="₹28,000 a month",
           orgStructure=None, jobDescription=None, justification=None)
rx = call("POST", "/api/hr/hiring/requisitions/submit", rep, hod)
check("replacement: medical route", [c["code"] for c in rx["chain"]] == ["HOD", "MEDADMIN", "HEADHR", "CEO"] and rx["replacesName"] == "Old Nurse")
call("POST", f"/api/hr/hiring/requisitions/act?id={rx['id']}", {"action": "approve"}, tok)
r = call("POST", f"/api/hr/hiring/requisitions/act?id={rx['id']}", {"action": "reject", "remarks": "Post merged"}, ceo)
check("admin acted, then rejected", r["status"] == "REJECTED" and r["chain"][0]["actedBy"] == "admin" and r["chain"][1]["status"] == "REJECTED", r.get("chain"))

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

# ---- candidate review (change 083): the full file, scopes, review, bulk status, post correction
full = dict(apply, name="Anita Sharma", mobile="9829033333", email="anita@example.com", category="OBC", curAddress="12 Malviya Nagar", curDistrict="Jaipur", curState="Rajasthan",
            curPincode="302017", permAddress="Village Kanota", permDistrict="Jaipur", permState="Rajasthan", permPincode="303012", currentlyWorking=True, registrationNo="RNC-12345",
            hprId="71-1234-5678-9012", totalPublications=2,
            qualifications=[{"level": "Graduation", "qualification": "B.Sc Nursing", "institution": "RUHS", "passingYear": "2018", "marks": "72%"}, {"level": "12th", "qualification": "Science", "passingYear": "2014"}],
            experience=[{"employer": "SMS Hospital", "designation": "Staff Nurse", "fromMonth": "2019-01", "isCurrent": True}, {"employer": "Fortis", "designation": "Trainee", "fromMonth": "2018-06", "toMonth": "2018-12"}],
            references=[{"name": "Dr A Gupta", "designation": "HOD", "organization": "SMS", "contact": "9829044444", "email": "a@x.com"}],
            publications=[{"title": "ICU care study", "journal": "IJN", "year": "2022", "authorship": "First author", "indexedIn": "PubMed"}],
            photoName="me.png", photo=png)
anon("POST", "/api/public/careers/apply", dict(full, mobile="9829033334", curPincode="30201"), expect=400)
anon("POST", "/api/public/careers/apply", dict(full, mobile="9829033335", experience=[{"employer": "X", "fromMonth": "2020-05", "toMonth": "2019-01"}]), expect=400)
anon("POST", "/api/public/careers/apply", dict(full, mobile="9829033336", photo=pdf), expect=400)
a3 = anon("POST", "/api/public/careers/apply", full)
p3 = [x for x in call("GET", f"/api/hr/hiring/applications?openingId={op['id']}", token=hr) if x["appNo"] == a3["appNo"]][0]
call("GET", "/api/hr/hiring/review/tree", token=docu, expect=403)
t0 = call("GET", "/api/hr/hiring/review/tree", token=rev)
check("reviewer without a scope sees nothing", t0["rows"] == [] and not t0["allScope"], t0)
call("GET", f"/api/hr/hiring/review/file?id={p3['id']}", token=rev, expect=403)
check("CV hidden out of scope", raw(f"/api/hr/hiring/resume?id={p3['id']}&view=true", rev)[0] == 403)
call("POST", "/api/hr/hiring/review/scopes", {"username": "cirev", "staffCategoryCode": "NURSING"}, rev, expect=403)
sc = call("POST", "/api/hr/hiring/review/scopes", {"username": "cirev", "staffCategoryCode": "NURSING", "departmentId": dep}, hr)
check("scope saved", len(sc) == 1 and sc[0].get("department"), sc)
t1 = call("GET", "/api/hr/hiring/review/tree", token=rev)
row = [r for r in t1["rows"] if r["openingId"] == op["id"]]
check("tree counts", len(row) == 1 and row[0]["total"] == 3 and row[0]["pending"] == 3 and row[0]["positionType"] != "Not specified", t1)
th = call("GET", "/api/hr/hiring/review/tree", token=hr)
check("HR sees every candidate", th["allScope"] and sum(r["total"] for r in th["rows"]) == 3, th)
lst = call("GET", f"/api/hr/hiring/review/list?openingId={op['id']}", token=rev)
check("review list", len(lst) == 3 and all(r.get("positionType") for r in lst), lst)
f = call("GET", f"/api/hr/hiring/review/file?id={p3['id']}", token=rev)
check("the candidate's file", f["file"]["category"] == "OBC" and f["file"]["permPincode"] == "303012" and len(f["qualifications"]) == 2 and f["experience"][0]["isCurrent"]
      and f["references"][0]["contact"] == "9829044444" and f["publications"][0]["authorship"] == "First author" and any(d["docType"] == "PHOTO" for d in f["app"]["docs"])
      and f["canSetStatus"] and f["canMove"], f.get("file"))
st, ct = raw(f"/api/hr/hiring/resume?id={p3['id']}&view=true", rev)
check("CV in scope", st == 200 and "pdf" in ct, (st, ct))
x = call("POST", f"/api/hr/hiring/review/save?id={p3['id']}", {"stage": "SHORTLISTED", "subDepartment": "Critical care", "comments": "Good ICU experience"}, rev)
check("review saved", x["changed"] and x["file"]["app"]["row"]["stage"] == "SHORTLISTED" and x["file"]["reviews"][0]["action"] == "Review created"
      and "Review status" in x["file"]["reviews"][0]["changedFields"] and x["file"]["app"]["row"]["reviewedByName"] == "CIREV", x["file"]["reviews"])
x = call("POST", f"/api/hr/hiring/review/save?id={p3['id']}", {"stage": "SHORTLISTED", "subDepartment": "Critical care", "comments": "Good ICU experience"}, rev)
check("no change, no history", not x["changed"] and len(x["file"]["reviews"]) == 1)
call("POST", f"/api/hr/hiring/review/save?id={p3['id']}", {"stage": "SELECTED"}, rev, expect=400)
sc = call("POST", f"/api/hr/hiring/review/scopes?id={sc[0]['id']}", {"username": "cirev", "staffCategoryCode": "NURSING", "departmentId": dep, "subDepartment": "Critical care"}, hr)
lst = call("GET", f"/api/hr/hiring/review/list?openingId={op['id']}", token=rev)
check("sub-department scope", [r["id"] for r in lst] == [p3["id"]] and lst[0]["subDepartment"] == "Critical care", lst)
call("POST", "/api/hr/hiring/review/bulk", {"ids": [p3["id"], p1["id"]], "stage": "ON_HOLD"}, rev, expect=403)
sc = call("POST", f"/api/hr/hiring/review/scopes?id={sc[0]['id']}", {"username": "cirev", "staffCategoryCode": "NURSING", "departmentId": dep}, hr)
b = call("POST", "/api/hr/hiring/review/bulk", {"ids": [p3["id"], w["row"]["id"]], "stage": "SHORTLISTED"}, rev)
check("bulk status", b["updated"] == 1 and b["skipped"] == 1, b)
t = call("GET", "/api/tasks?keys=hr.review", token=rev)
check("task: waiting for my review", t.get("hr.review") == 1, t)
opw = call("POST", "/api/hr/hiring/openings", {"title": "Staff Nurse (Ward)", "departmentId": dep, "designationCode": nurse, "positions": 2, "location": "Jaipur", "published": False,
           "status": "OPEN", "employmentTypeCode": "PROB", "staffCategoryCode": "NURSING"}, hr)
tg = call("GET", "/api/hr/hiring/review/targets", token=rev)
check("posts to correct to", any(t["id"] == opw["id"] for t in tg), tg)
call("POST", f"/api/hr/hiring/review/move?id={p3['id']}", {"openingId": opw["id"]}, rev, expect=400)
x = call("POST", f"/api/hr/hiring/review/move?id={p3['id']}", {"openingId": opw["id"], "reason": "Prefers ward duty"}, rev)
check("post corrected", x["app"]["row"]["openingId"] == opw["id"] and x["corrections"][0]["note"] == "Prefers ward duty" and x["app"]["row"].get("subDepartment") is None, x.get("corrections"))
call("POST", f"/api/hr/hiring/review/move?id={p3['id']}", {"openingId": opw["id"], "reason": "again"}, rev, expect=400)

# ---- CBT (change 084): exam, question bank, blueprint, mapping, the interview gate, the exam itself, results, psychometric review, exam day
call("POST", "/api/hr/cbt/exams", {"code": "x", "name": "Bad", "durationMinutes": 30, "passingPct": 50}, hr, expect=400)
call("POST", "/api/hr/cbt/exams", {"code": "NURSE-L2", "name": "Staff nurse, level 2", "durationMinutes": 30, "passingPct": 50}, rev, expect=403)
exl = call("POST", "/api/hr/cbt/exams", {"code": "nurse-l2", "name": "Staff nurse, level 2", "durationMinutes": 30, "passingPct": 50, "maxAttempts": 1, "negativeMarking": True,
                                         "negativeFactor": 1, "part2Minutes": 10, "instructions": "Bring a pen."}, hr)
ex = [x for x in exl if x["code"] == "NURSE-L2"][0]
call("POST", "/api/hr/cbt/exams", {"code": "NURSE-L2", "name": "Copy", "durationMinutes": 30, "passingPct": 50}, hr, expect=400)
def row(exam, cat, text, a="A1", b="B1", c="C1", d="D1", cor="A", qtype="MCQ", scale="", facet="", domain="", qid=""):
    return {"questionId": qid, "examId": exam, "category": cat, "difficulty": "Easy", "questionType": qtype, "questionText": text, "optionA": a, "optionB": b, "optionC": c, "optionD": d,
            "correctOption": cor, "marks": "1", "questionImageUrl": "", "scaleId": scale, "facet": facet, "domain": domain, "active": "Yes"}
bad = [row("NURSE-L2", "Nursing", "Q bad", cor="E"), row("NOPE", "Nursing", "Q bad 2")]
call("POST", "/api/hr/cbt/questions/import", {"rows": bad}, hr, expect=400)
check("a bad file saves nothing", sql("SELECT COUNT(*) FROM hr.CbtQuestion")[0] == "0")
rows = [row("NURSE-L2", "Nursing", f"Nursing question {i}", cor="ABCD"[i % 4], qid=f"N{i}") for i in range(6)]
rows += [row("COMMON", "General", f"General question {i}", cor="ABCD"[i % 4], qid=f"G{i}") for i in range(4)]
rows += [row("NURSE-L2", "Wellbeing", "I bounce back quickly.", "", "", "", "", "", "SCALE", "RES5", "", ""),
         row("NURSE-L2", "Wellbeing", "I worry about many things.", "", "", "", "", "", "SCALE", "PID4", "Anxiousness", "Negative Affect"),
         row("NURSE-L2", "Wellbeing", "I keep to myself.", "", "", "", "", "", "SCALE", "PID4", "Withdrawal", "Detachment")]
im = call("POST", "/api/hr/cbt/questions/import", {"rows": rows}, hr)
check("questions imported", im["added"] == 13 and im["updated"] == 0, im)
im = call("POST", "/api/hr/cbt/questions/import", {"rows": [dict(rows[0], questionText="Nursing question 0 (corrected)")]}, hr)
check("re-import updates by Question ID", im["updated"] == 1 and im["added"] == 0, im)
call("POST", f"/api/hr/cbt/exam/blueprint?id={ex['id']}", {"sections": [{"category": "Nursing", "source": "exam", "count": 9}]}, hr, expect=400)
bp = call("POST", f"/api/hr/cbt/exam/blueprint?id={ex['id']}", {"sections": [{"category": "Nursing", "source": "exam", "count": 4}, {"category": "General", "source": "common", "count": 2},
        {"category": "Wellbeing", "source": "exam", "all": True, "part": 2, "scored": False}]}, hr)
check("blueprint", bp["total"] == 9 and len(bp["sections"]) == 3, bp)
pv = call("GET", f"/api/hr/cbt/preview?examId={ex['id']}", token=hr)
check("preview paper", pv["total"] == 9 and all("correct" in q for q in pv["questions"] if q["type"] == "MCQ"), pv.get("total"))
call("POST", "/api/hr/cbt/mappings", {"examId": ex["id"]}, rev, expect=403)
mp = call("POST", "/api/hr/cbt/mappings", {"staffCategoryCode": "NURSING", "departmentId": dep, "designationCode": nurse, "minExperience": 2, "examId": ex["id"], "cbtRequired": True}, hr)
check("mapping saved", len(mp) == 1 and mp[0]["examName"] == "Staff nurse, level 2")
call("POST", "/api/hr/cbt/mappings", {"staffCategoryCode": "NURSING", "departmentId": dep, "designationCode": nurse, "minExperience": 2, "examId": ex["id"]}, hr, expect=400)
s1 = call("GET", f"/api/hr/cbt/status?applicationId={p1['id']}", token=hr)
check("CBT required for Priya (3 years)", s1["required"] and s1["status"] == "Pending" and not s1["canInterview"], s1)
s2 = call("GET", f"/api/hr/cbt/status?applicationId={w['row']['id']}", token=rev)
check("not required for Rahul (1 year)", not s2["required"] and s2["status"] == "Not required", s2)
call("POST", "/api/hr/hiring/interviews", {"applicationId": p1["id"], "round": "HOD", "at": (today + datetime.timedelta(days=1)).isoformat() + "T11:00", "interviewerUser": "cihod"}, hr, expect=400)
iv = call("POST", "/api/hr/cbt/invite", {"applicationId": p1["id"], "hours": 24}, hr)
tk = iv["token"]
anon("GET", "/api/public/exam?t=" + "x" * 40, expect=404)
info = anon("GET", "/api/public/exam?t=" + tk)
check("exam instructions", info["status"] == "ISSUED" and info["exam"]["questionCount"] == 9 and info["exam"]["hasPart2"] and info["candidate"] == "Priya Meena", info)
st = anon("POST", "/api/public/exam/start?t=" + tk)
qs = st["exam"]["questions"]
check("the paper has no answers", len(qs) == 9 and not any("correct" in q or "isCorrect" in q for q in qs) and sum(1 for q in qs if q["part"] == 2) == 3, qs[:2])
st2 = anon("POST", "/api/public/exam/start?t=" + tk)
check("start again resumes", st2["attemptId"] == st["attemptId"] and [q["id"] for q in st2["exam"]["questions"]] == [q["id"] for q in qs])
key = dict((int(r.split("|")[0]), r.split("|")[1]) for r in sql("SELECT CONCAT(QuestionId, '|', ISNULL(CorrectOption, '')) FROM hr.CbtQuestion"))
ans = {str(q["id"]): key[q["id"]] for q in qs if q["part"] == 1}
sv = anon("POST", "/api/public/exam/save?t=" + tk, {"attemptId": st["attemptId"], "answers": dict(ans, **{"999999": "A", "bad": "Z"}), "focusLost": 2})
check("autosave", sv["count"] == 6, sv)
p2 = anon("POST", "/api/public/exam/part2?t=" + tk, {"attemptId": st["attemptId"], "answers": ans})
check("Part 2 adds its time once", p2["stage"] == 2 and p2["addedMinutes"] == 10, p2)
p2b = anon("POST", "/api/public/exam/part2?t=" + tk, {"attemptId": st["attemptId"], "answers": ans})
check("not twice", p2b["addedMinutes"] == 0)
for q in qs:
    if q["part"] == 2: ans[str(q["id"])] = q["options"][-1]["key"]
sb = anon("POST", "/api/public/exam/submit?t=" + tk, {"attemptId": st["attemptId"], "answers": ans, "focusLost": 3})
check("submitted", sb["submitted"] and not sb.get("late"), sb)
sb = anon("POST", "/api/public/exam/submit?t=" + tk, {"attemptId": st["attemptId"], "answers": ans})
check("a second submit is harmless", sb["submitted"])
anon("POST", "/api/public/exam/start?t=" + tk, expect=403)
s1 = call("GET", f"/api/hr/cbt/status?applicationId={p1['id']}", token=hr)
check("cleared", s1["status"] == "Cleared" and s1["canInterview"] and s1["attempts"][0]["result"] == "CLEARED" and s1["attempts"][0]["percentage"] == 100, s1)
res = call("GET", f"/api/hr/cbt/results?examId={ex['id']}", token=hr)
c1 = res["candidates"][0]
check("results", len(res["candidates"]) == 1 and c1["rank"] == 1 and c1["focusLost"] == 3 and {s["category"] for s in c1["sections"]} == {"Nursing", "General"} and len(res["questions"]) == 6, c1)
sh = call("GET", f"/api/hr/cbt/sheet?attemptId={st['attemptId']}", token=hr)
check("answer sheet", len(sh["questions"]) == 9 and all(q.get("isCorrect") for q in sh["questions"] if q["type"] == "MCQ"), sh["attempt"])
call("GET", "/api/hr/cbt/psych", token=hr, expect=403)
pb = call("GET", "/api/hr/cbt/psych", token=tok)
check("psychometric board", len(pb["rows"]) == 1 and pb["rows"][0]["band"] and pb["rows"][0]["status"] == "Pending", pb["rows"])
po = call("GET", f"/api/hr/cbt/psych/one?attemptId={st['attemptId']}", token=tok)
check("profile", po["profile"]["resilience"] == 100 and po["profile"]["concern"] == 100 and len(po["items"]) == 3, po["profile"])
call("POST", "/api/hr/cbt/psych/review", {"attemptIds": [st["attemptId"]], "outcome": "Discuss in interview"}, tok, expect=400)
call("POST", "/api/hr/cbt/psych/review", {"attemptIds": [st["attemptId"]], "outcome": "Discuss in interview", "remarks": "Ask about stress at work"}, tok)
po = call("POST", f"/api/hr/cbt/psych/reopen?id={st['attemptId']}", {"reason": "Second opinion"}, tok)
check("review and re-open", po["attempt"]["psyStatus"] == "REOPENED" and len(po["history"]) == 2, po["attempt"])
# exam day: the open link, check-in, sessions, calls, an abandoned attempt, the monitor, reset, login locks
anon("POST", "/api/public/exam/checkin", {"appNo": a3["appNo"]}, expect=403)
o = anon("GET", "/api/public/exam/open?exam=NURSE-L2")
check("link off", not o["open"], o)
call("POST", f"/api/hr/cbt/exam/link?id={ex['id']}", {"on": True}, hr)
o = anon("GET", "/api/public/exam/open?exam=NURSE-L2")
check("link on", o["open"] and o["examName"] == "Staff nurse, level 2", o)
call("POST", "/api/hr/cbt/sessions", {"name": "Early", "examDate": today.isoformat(), "startTime": "00:00", "endTime": "00:01"}, hr)
o = anon("GET", "/api/public/exam/open?exam=NURSE-L2")
check("sessions over for today", not o["open"] and "ended" in o["reason"], o)
lk = call("GET", "/api/hr/cbt/links", token=hr)
call("POST", f"/api/hr/cbt/sessions/delete?id={lk['sessions'][0]['id']}", {}, hr)
call("POST", "/api/hr/cbt/sessions", {"name": "Bad", "examDate": today.isoformat(), "startTime": "11:00", "endTime": "10:00"}, hr, expect=400)
cb = call("GET", "/api/hr/cbt/calls", token=hr)
check("to call: Anita", [x["id"] for x in cb["toCall"]] == [p3["id"]] and cb["toCall"][0]["exam"] == "Staff nurse, level 2", cb["toCall"])
call("POST", "/api/hr/cbt/calls", {"applicationIds": [p3["id"]], "examDate": (today - datetime.timedelta(days=1)).isoformat()}, hr, expect=400)
r = call("POST", "/api/hr/cbt/calls", {"applicationIds": [p3["id"]], "examDate": today.isoformat(), "reportingTime": "9:30", "venue": "Lab 2"}, hr)
r2 = call("POST", "/api/hr/cbt/calls", {"applicationIds": [p3["id"]], "examDate": today.isoformat(), "reportingTime": "09:45", "venue": "Lab 3"}, hr)
check("called, then moved", r["called"] == 1 and r2["moved"] == 1 and r2["called"] == 0, (r, r2))
anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": "APP/2099-00/9999"}, expect=404)
pr = anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": a3["appNo"].lower()})
check("check-in shows the candidate", pr["preview"] and pr["candidate"] == "Anita Sharma" and pr["mobile"] == "98XXXXX333" and not pr["resume"], pr)
ci = anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": a3["appNo"], "confirm": True})
cb = call("GET", f"/api/hr/cbt/calls?day={today.isoformat()}", token=hr)
check("arrived on check-in", ci["token"] and cb["calls"][0]["status"] == "ARRIVED", cb["calls"])
sa = anon("POST", "/api/public/exam/start?t=" + ci["token"])
sql(f"UPDATE hr.CbtAttempt SET StartedAt = DATEADD(minute, -40, StartedAt) WHERE AttemptId = {sa['attemptId']}")
mon = call("GET", "/api/hr/cbt/monitor", token=hr)
ma = [x for x in mon["rows"] if x["attemptId"] == sa["attemptId"]][0]
check("abandoned attempt graded", ma["status"] == "COMPLETED" and ma["result"] == "NOT_CLEARED" and "Auto-submitted" in (ma.get("remarks") or ""), ma)
call("POST", f"/api/hr/cbt/attempts/reset?id={sa['attemptId']}", {}, hr, expect=400)
call("POST", f"/api/hr/cbt/attempts/reopen?id={sa['attemptId']}", {"reason": "Power cut"}, hr)
pr = anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": a3["appNo"]})
check("re-opened Part 2 resumes", pr["resume"], pr)
call("POST", f"/api/hr/cbt/attempts/reset?id={sa['attemptId']}", {"reason": "Fresh paper"}, hr)
s3 = call("GET", f"/api/hr/cbt/status?applicationId={p3['id']}", token=hr)
check("after a reset: pending again", s3["status"] == "Pending" and s3["attempts"][0]["status"] == "VOIDED", s3)
for i in range(24): anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": f"WRONG{i}"}, expect=404)
anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": a3["appNo"]}, expect=403)
lk = call("GET", "/api/hr/cbt/locks", token=hr)
check("location paused", any(l["locked"] for l in lk["locations"]) and len(lk["log"]) >= 25, lk["locations"])
call("POST", "/api/hr/cbt/locks/unlock", {"all": True}, hr)
anon("POST", "/api/public/exam/checkin", {"exam": "NURSE-L2", "appNo": a3["appNo"]})
t = call("GET", "/api/tasks?keys=hr.psych", token=tok)
check("task: profiles to review", t.get("hr.psych") == 1, t)
rv = call("GET", f"/api/hr/cbt/status?applicationId={p3['id']}", token=rev)
check("reviewer sees the CBT status", rv["required"])
cbt_link = call("POST", "/api/hr/cbt/invite", {"applicationId": w["row"]["id"], "examId": ex["id"]}, hr)["token"]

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
check("summary", s["joiningThisWeek"] == 1 and s["openOpenings"] == 2, s)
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
rq2 = call("POST", "/api/hr/hiring/requisitions/submit", dict(form, requestType="ADDITIONAL", designationCode="LAB_TECH", positionTitle=None, positions=2, justification="Night shift"), hod)
rq3 = call("POST", "/api/hr/hiring/requisitions", dict(form, designationCode="PHARMACIST", positionTitle="Pharmacist (OP)"), hod)
json.dump({"app": p1["id"], "key": key, "op2": op2["id"], "rq": rq["id"], "rq2": rq2["id"], "app3": p3["id"], "exam": ex["id"], "cbt": cbt_link, "attempt": st["attemptId"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
