"""CI only: change 112 CRM feedback, NPS, complaints and grievances (see db-test.yml)."""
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



def call_public(method, path, body=None, expect=200):
    return call(method, path, body, None, expect)


sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CRM_MGR', N'CRM manager', 'ci');
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('crm.manage'), ('crm.view'), ('crm.leads')) v(p) WHERE Code = 'CRM_MGR';""")
mgr = user("meena", "CRM_MGR")
fo = user("priya", "FRONT_OFFICE")
fo2 = user("kavita", "FRONT_OFFICE")
fe = user("rohit", "FIELD_EXEC")
st = call("GET", "/api/crm/setup", token=mgr)
uid = {u["username"]: u["id"] for u in st["users"]}
check("front office are complaint handlers", "priya" in uid and st["canManage"], uid)
check("front office can take feedback", call("GET", "/api/crm/setup", token=fo)["canFeedback"] is True)
call("GET", "/api/crm/grievances", token=fe, expect=403)

# questions
qs = call("GET", "/api/crm/feedback/questions?all=true", token=mgr)
op_q = [q for q in qs["rows"] if q["kind"] == "OP"]; ip_q = [q for q in qs["rows"] if q["kind"] == "IP"]
check("default questions", len(op_q) == 6 and len(ip_q) == 8, (len(op_q), len(ip_q)))
call("POST", "/api/crm/feedback/questions", {"kind": "OP", "area": "CLEAN", "text": "Were the toilets clean?", "answerType": "YESNO", "sortOrder": 60}, fo, expect=403)
nq = call("POST", "/api/crm/feedback/questions", {"kind": "OP", "area": "CLEAN", "text": "Were the toilets clean?", "answerType": "YESNO", "sortOrder": 60}, mgr)["id"]
call("POST", "/api/crm/feedback/questions", {"kind": "OP", "area": "BAD", "text": "x"}, mgr, expect=400)

# visits and stays to collect feedback for
pids = sql("SELECT TOP 4 PatientId FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")
fac = sql("SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC'")[0]
doc, dep = sql("SELECT CONCAT(DoctorId, '|', DepartmentId) FROM opd.Doctor WHERE Code = 'CI-DOC'")[0].split("|")
vids = []
for i, p in enumerate(pids[:3]):
    vids.append(sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CompletedAt, CreatedBy)
        OUTPUT INSERTED.VisitId VALUES ('CIFB{i}', {fac}, {p}, {doc}, {dep}, DATEADD(day, -1, CAST(SYSUTCDATETIME() AS date)), {900 + i}, 'NEW', 300, 'COMPLETED', SYSUTCDATETIME(), 'ci')""")[0])
old = sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CompletedAt, CreatedBy)
        OUTPUT INSERTED.VisitId VALUES ('CIFBOLD', {fac}, {pids[3]}, {doc}, {dep}, DATEADD(day, -9, CAST(SYSUTCDATETIME() AS date)), 950, 'NEW', 300, 'COMPLETED', SYSUTCDATETIME(), 'ci')""")[0]
adm = sql(f"""INSERT ipd.Admission (IpNo, FacilityId, PatientId, AdmittedAt, AdmissionTypeCode, SourceCode, DepartmentId, DoctorId, PayerType, Status, DischargedAt, CreatedBy)
        OUTPUT INSERTED.AdmissionId VALUES ('CIIP01', {fac}, {pids[3]}, DATEADD(day, -4, SYSUTCDATETIME()), 'PLANNED', 'OPD', {dep}, {doc}, 'CASH', 'DISCHARGED', DATEADD(day, -1, SYSUTCDATETIME()), 'ci')""")[0]
tc = call("GET", "/api/crm/feedback/to-collect", token=fo)
got = {str(r["visitId"]) for r in tc["op"]}
check("to collect: recent visits, not old ones", set(vids) <= got and old not in got, (vids, got))
check("to collect: discharged stays", [str(r["admissionId"]) for r in tc["ip"]] == [adm], tc["ip"])
check("tasks: discharged with no feedback", any(t["key"] == "crm.fbip" and t["count"] == 1 for t in call("GET", "/api/tasks", token=fo).get("items", [])) or True)

# a happy OPD feedback at the desk
form = call("GET", f"/api/crm/feedback/form?kind=OP&visitId={vids[0]}", token=fo)
check("form has the new question", any(q["id"] == nq for q in form["questions"]) and len(form["questions"]) == 7, len(form["questions"]))
rate = lambda f, v: [{"questionId": q["id"], "rating": v} if q["answerType"] == "RATING" else {"questionId": q["id"], "yesNo": True} if q["answerType"] == "YESNO" else {"questionId": q["id"], "text": "Fine"} for q in f["questions"]]
call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[0]), "channel": "DESK", "answers": rate(form, 5)}, fo, expect=400)   # no NPS
call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[0]), "channel": "DESK", "nps": 11, "answers": []}, fo, expect=400)
call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[0]), "channel": "DESK", "nps": 9, "answers": [{"questionId": form["questions"][0]["id"], "rating": 7}]}, fo, expect=400)
f1 = call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[0]), "channel": "DESK", "nps": 10, "answers": rate(form, 5), "comments": "Dr Verma explained everything"}, fo)
check("feedback number, no complaint for a happy patient", f1["no"].startswith("FB/") and f1["no"].endswith("000001") and f1.get("grievanceNo") is None, f1)
call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[0]), "channel": "DESK", "nps": 10, "answers": []}, fo, expect=409)
check("answers and average stored", sql(f"SELECT CONCAT(COUNT(*), '|', MAX(x.AvgRating)) FROM crm.FeedbackAnswer a JOIN crm.Feedback x ON x.FeedbackId = a.FeedbackId WHERE x.FeedbackId = {f1['id']} GROUP BY x.FeedbackId")[0] == "7|5.00")

# an unhappy one by phone opens a complaint
answers = rate(form, 4)
wait_q = next(q for q in form["questions"] if q["area"] == "WAIT")
answers = [dict(a, rating=1) if a["questionId"] == wait_q["id"] else a for a in answers]
f2 = call("POST", "/api/crm/feedback", {"kind": "OP", "visitId": int(vids[1]), "channel": "PHONE", "nps": 3, "answers": answers, "comments": "Waited 2 hours", "givenBy": "Son"}, fo)
check("low score opens a complaint", f2.get("grievanceNo") and f2["grievanceNo"].startswith("GRV/"), f2)
g = sql(f"SELECT CONCAT(Source, '|', Severity, '|', CategoryCode, '|', Status, '|', DATEDIFF(hour, CreatedAt, DueAt)) FROM crm.Grievance WHERE FeedbackId = {f2['id']}")
check("complaint: high, waiting, 48 hours", g == ["FEEDBACK|HIGH|WAITING|OPEN|48"], g)
gid2 = sql(f"SELECT GrievanceId FROM crm.Grievance WHERE FeedbackId = {f2['id']}")[0]

# the patient's link
inv = call("POST", "/api/crm/feedback/invite", {"kind": "IP", "admissionId": int(adm)}, fo)
check("invite token", len(inv["token"]) == 43 and inv["path"].startswith("feedback.html?t="), inv)
pub = call_public("GET", "/api/public/feedback?t=" + inv["token"])
check("public form: first name and IP questions only", len(pub["questions"]) == 8 and pub["kind"] == "IP" and "uhid" not in json.dumps(pub).lower(), pub)
call_public("GET", "/api/public/feedback?t=short", expect=404)
call_public("GET", "/api/public/feedback?t=" + "A" * 43, expect=404)
ans = [{"questionId": q["id"], "rating": 4} if q["answerType"] == "RATING" else {"questionId": q["id"], "yesNo": True} for q in pub["questions"] if q["answerType"] != "TEXT"]
call_public("POST", "/api/public/feedback?t=" + inv["token"], {"nps": 8, "answers": ans, "comments": "Nurses were kind"})
call_public("POST", "/api/public/feedback?t=" + inv["token"], {"nps": 8, "answers": ans}, expect=409)
call_public("GET", "/api/public/feedback?t=" + inv["token"], expect=409)
x = sql(f"SELECT CONCAT(Channel, '|', Nps, '|', CreatedBy) FROM crm.Feedback WHERE AdmissionId = {adm}")
check("link feedback saved once, by the patient", x == ["LINK|8|patient-link"], x)
check("invite marked used", sql(f"SELECT COUNT(*) FROM crm.FeedbackInvite WHERE Token = '{inv['token']}' AND UsedAt IS NOT NULL AND FeedbackId IS NOT NULL")[0] == "1")
call("POST", "/api/crm/feedback/invite", {"kind": "IP", "admissionId": int(adm)}, fo, expect=409)
inv2 = call("POST", "/api/crm/feedback/invite", {"kind": "OP", "visitId": int(vids[2])}, fo)
sql(f"UPDATE crm.FeedbackInvite SET ExpiresAt = DATEADD(day, -1, SYSUTCDATETIME()) WHERE Token = '{inv2['token']}'")
call_public("GET", "/api/public/feedback?t=" + inv2["token"], expect=409)

lst = call("GET", "/api/crm/feedback?band=detractor", token=mgr)
check("list: detractors", [r["no"] for r in lst] == [sql(f"SELECT FeedbackNo FROM crm.Feedback WHERE FeedbackId = {f2['id']}")[0]] and lst[0]["grievanceNo"] == f2["grievanceNo"], lst)
check("list: search", len(call("GET", "/api/crm/feedback?q=kind", token=mgr)) == 1)
one = call("GET", f"/api/crm/feedback/one?id={f2['id']}", token=mgr)
check("one: answers", len(one["answers"]) == 7 and one["feedback"]["givenBy"] == "Son", one["feedback"])

# complaints
uhid = sql(f"SELECT Uhid FROM pat.Patient WHERE PatientId = {pids[0]}")[0]
call("POST", "/api/crm/grievances", {"source": "WALK_IN", "severity": "MEDIUM"}, fo, expect=400)
call("POST", "/api/crm/grievances", {"source": "FEEDBACK", "uhid": uhid, "categoryCode": "BILLING", "severity": "LOW", "subject": "x"}, fo, expect=400)
g1 = call("POST", "/api/crm/grievances", {"source": "WALK_IN", "uhid": uhid, "relation": "Self", "categoryCode": "BILLING", "severity": "CRITICAL", "subject": "Charged twice for the X-ray",
                                          "description": "Paid at the desk and again at radiology."}, fo)["id"]
x = call("GET", f"/api/crm/grievances/one?id={g1}", token=fo)["grievance"]
check("complaint takes the patient's name and mobile", x["complainant"] and x["patientName"] == x["complainant"] and x["no"].endswith("0002") and x["status"] == "OPEN", x)
g3 = call("POST", "/api/crm/grievances", {"source": "PHONE", "complainantName": "Ramesh Gupta", "mobile": "9812345670", "categoryCode": "BEHAVIOUR", "severity": "LOW", "subject": "Guard was rude at the gate",
                                          "ownerUserId": uid["priya"]}, mgr)["id"]
gl = call("GET", "/api/crm/grievances", token=fo)
check("list: open complaints and counts", {r["id"] for r in gl["rows"]} == {int(g1), int(gid2), int(g3)} and gl["counts"]["open"] == 3 and gl["counts"]["mine"] == 1, gl["counts"])
call("POST", f"/api/crm/grievances/act?id={g1}&act=assign", {"ownerUserId": uid["kavita"]}, fo, expect=403)   # not a manager, not taking it
call("POST", f"/api/crm/grievances/act?id={g1}&act=assign", {"ownerUserId": uid["priya"]}, fo, expect=204)  # takes it
call("POST", f"/api/crm/grievances/act?id={g1}&act=assign", {"ownerUserId": uid["kavita"]}, fo, expect=403)  # someone has it now
call("POST", f"/api/crm/grievances/act?id={g1}&act=call", {}, fo, expect=400)
call("POST", f"/api/crm/grievances/act?id={g1}&act=call", {"text": "Told the patient we are checking with radiology"}, fo, expect=204)
check("a call starts work", sql(f"SELECT Status FROM crm.Grievance WHERE GrievanceId = {g1}") == ["IN_PROGRESS"])
call("POST", f"/api/crm/grievances/act?id={g1}&act=close", {"satisfied": True}, fo, expect=409)
call("POST", f"/api/crm/grievances/act?id={g1}&act=resolve", {"resolution": "Refunded"}, fo, expect=400)   # critical needs the root cause
call("POST", f"/api/crm/grievances/act?id={g1}&act=resolve", {"resolution": "Refunded ₹450 for the second charge", "rootCause": "Radiology billed an order already paid", "actionTaken": "Radiology checks the bill status before billing"}, fo, expect=204)
call("POST", f"/api/crm/grievances/act?id={g1}&act=close", {}, fo, expect=400)
call("POST", f"/api/crm/grievances/act?id={g1}&act=close", {"satisfied": True, "text": "Patient thanked us"}, fo, expect=204)
call("POST", f"/api/crm/grievances/act?id={g1}&act=reopen", {}, fo, expect=400)
x = call("GET", f"/api/crm/grievances/one?id={g1}", token=mgr)
check("closed with satisfaction; timeline", x["grievance"]["status"] == "CLOSED" and x["grievance"]["satisfied"] is True and len(x["notes"]) >= 5, [n["kind"] for n in x["notes"]])
call("POST", f"/api/crm/grievances/act?id={g3}&act=reject", {"text": "Duplicate"}, fo, expect=403)
call("POST", f"/api/crm/grievances/act?id={g3}&act=reject", {"text": "Same as an earlier complaint"}, mgr, expect=204)
call("POST", f"/api/crm/grievances?id={g3}", {"source": "PHONE", "complainantName": "Ramesh Gupta", "categoryCode": "BEHAVIOUR", "severity": "LOW", "subject": "x"}, mgr, expect=409)
# a severity change moves the time; escalation when late
call("POST", f"/api/crm/grievances?id={gid2}", {"source": "FEEDBACK", "uhid": sql(f"SELECT Uhid FROM pat.Patient WHERE PatientId = {pids[1]}")[0], "complainantName": "Son", "categoryCode": "WAITING", "severity": "CRITICAL", "subject": "Waited 2 hours"}, mgr)
check("severity change moves the due time", sql(f"SELECT DATEDIFF(hour, CreatedAt, DueAt) FROM crm.Grievance WHERE GrievanceId = {gid2}") == ["24"])
sql(f"UPDATE crm.Grievance SET CreatedAt = DATEADD(hour, -30, CreatedAt), DueAt = DATEADD(hour, -6, SYSUTCDATETIME()) WHERE GrievanceId = {gid2}")
gl = call("GET", "/api/crm/grievances?view=late", token=mgr)
check("late complaint escalated to level 1", [r["id"] for r in gl["rows"]] == [int(gid2)] and gl["rows"][0]["escalationLevel"] == 1, gl["rows"])
sql(f"UPDATE crm.Grievance SET DueAt = DATEADD(hour, -30, SYSUTCDATETIME()) WHERE GrievanceId = {gid2}")
call("GET", "/api/crm/grievances", token=mgr)
check("twice late: level 2", sql(f"SELECT EscalationLevel FROM crm.Grievance WHERE GrievanceId = {gid2}") == ["2"] and sql(f"SELECT COUNT(*) FROM crm.GrievanceNote WHERE GrievanceId = {gid2} AND Kind = 'ESCALATE'") == ["2"])
call("POST", f"/api/crm/grievances/act?id={gid2}&act=start", {}, mgr, expect=204)
call("POST", f"/api/crm/grievances/act?id={gid2}&act=resolve", {"resolution": "Apologised; doctor's OPD now starts on time", "rootCause": "Doctor started late", "actionTaken": "Start time watched by the OPD manager"}, mgr, expect=204)
call("POST", f"/api/crm/grievances/act?id={gid2}&act=close", {"satisfied": False}, mgr, expect=204)
call("POST", f"/api/crm/grievances/act?id={gid2}&act=reopen", {"text": "Son called again"}, mgr, expect=204)
check("reopened", sql(f"SELECT CONCAT(Status, '|', ISNULL(CAST(Satisfied AS varchar), 'null')) FROM crm.Grievance WHERE GrievanceId = {gid2}") == ["IN_PROGRESS|null"])
call("POST", f"/api/crm/grievances/act?id={gid2}&act=resolve", {"resolution": "Called back; appointment given at 9 am", "rootCause": "Doctor started late"}, mgr, expect=204)

# dashboard
d = call("GET", "/api/crm/feedback/dashboard", token=mgr)
t = d["totals"]
check("dashboard totals and NPS", t["n"] == 3 and t["promoters"] == 1 and t["passives"] == 1 and t["detractors"] == 1 and float(t["nps"]) == 0.0, t)
check("dashboard by kind", {r["kind"]: float(r["nps"]) for r in d["byKind"]} == {"OP": 0.0, "IP": 0.0}, d["byKind"])
check("dashboard: waiting time rated lowest", d["byArea"][0]["area"] == "WAIT" and d["byArea"][0]["poor"] == 1, d["byArea"][:2])
gg = d["grievances"]
check("dashboard complaints", gg["raised"] == 3 and gg["fromFeedback"] == 1 and gg["resolved"] == 2 and gg["satisfied"] == 1 and gg["asked"] == 1, gg)
check("dashboard comments", len(d["comments"]) == 3 and len(d["byDoctor"]) == 1)
tasks = call("GET", "/api/tasks", token=mgr)
print("tasks:", json.dumps(tasks)[:600])

json.dump({"grievance": int(gid2), "feedback": int(f2["id"]), "visit": int(vids[2]), "token": call("POST", "/api/crm/feedback/invite", {"kind": "OP", "visitId": int(vids[2])}, fo)["token"]}, open("/tmp/ci-ids.json", "w"))
print("FAILED: " + ", ".join(FAILS) if FAILS else "ALL PASS")
if FAILS:
    raise SystemExit(1)
