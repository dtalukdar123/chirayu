"""CI only: change 107 CRM leads, follow-ups, campaigns, reminders against a fresh database (see db-test.yml)."""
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
        raise SystemExit(f"{method} {path} -> {code} (expected {expect}): {data[:600]!r}")
    return j


def check(name, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  " + str(detail)))
    if not ok:
        FAILS.append(name)


T = (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30))
today = T.date()
iso = lambda d: d.isoformat()
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]


def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.title(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]


fo = user("priya", "FRONT_OFFICE")      # has opd.book, so crm.view + crm.leads by change 107
st = call("GET", "/api/crm/setup", token=tok)
check("setup lists", len(st["sources"]) >= 8 and len(st["lost"]) >= 6 and any(d["name"] == "Dr Asha Verma" for d in st["doctors"]) and st["canManage"], st)
st_fo = call("GET", "/api/crm/setup", token=fo)
check("front office can work leads, not manage", st_fo["canWork"] and not st_fo["canManage"])
doc = [d for d in st["doctors"] if d["name"] == "Dr Asha Verma"][0]
dep = doc["departmentId"]
priya = [u for u in st["users"] if u["username"] == "priya"]
check("priya listed as a CRM user", len(priya) == 1, st["users"])

# campaign
call("POST", "/api/crm/campaigns", {"name": "Diabetes camp", "kind": "CAMP", "startDate": iso(today)}, fo, expect=403)
call("POST", "/api/crm/campaigns", {"name": "x", "kind": "NOPE", "startDate": iso(today)}, tok, expect=400)
call("POST", "/api/crm/campaigns", {"name": "x", "kind": "CAMP", "startDate": iso(today), "endDate": iso(today - timedelta(days=1))}, tok, expect=400)
camp = call("POST", "/api/crm/campaigns", {"name": "Free diabetes camp", "kind": "CAMP", "startDate": iso(today - timedelta(days=3)), "endDate": iso(today), "budget": 20000, "targetLeads": 50, "place": "Sitapura"}, tok)["id"]

# leads: validation, numbering, first follow-up
call("POST", "/api/crm/leads", {"name": "A", "mobile": "12345", "sourceCode": "CALL"}, fo, expect=400)
call("POST", "/api/crm/leads", {"name": "Ramesh Gupta", "mobile": "9812345678", "sourceCode": "NOPE"}, fo, expect=400)
l1 = call("POST", "/api/crm/leads", {"name": "Ramesh Gupta", "mobile": "+91 98123-45678", "sourceCode": "CALL", "departmentId": dep, "interest": "Knee pain, cost of consultation", "priority": "HOT"}, fo)["id"]
one = call("GET", f"/api/crm/leads/one?id={l1}", token=fo)
L = one["lead"]
check("lead number and mobile cleaned", L["leadNo"].startswith("LD/") and L["leadNo"].endswith("000001") and L["mobile"] == "9812345678", L)
check("owner is the one who added it", L["ownerName"] == "Priya" and L["stage"] == "NEW", L)
check("first follow-up today", len(one["followUps"]) == 1 and one["followUps"][0]["status"] == "OPEN" and str(L["nextFollowUp"])[:10] == iso(today), one["followUps"])
dup = call("POST", "/api/crm/leads", {"name": "Ramesh G", "mobile": "9812345678", "sourceCode": "WALK_IN"}, fo, expect=409)
check("duplicate open lead warned", "LD/" in dup["title"], dup)
l1b = call("POST", "/api/crm/leads", {"name": "Ramesh G", "mobile": "9812345678", "sourceCode": "WALK_IN", "force": True}, fo)["id"]
adminId = [u for u in st["users"] if u["username"] == "admin"][0]["id"]
call("POST", "/api/crm/leads", {"name": "Kamla Devi", "mobile": "9887766554", "sourceCode": "CAMP", "campaignId": camp, "ownerUserId": adminId}, fo, expect=403)
l2 = call("POST", "/api/crm/leads", {"name": "Kamla Devi", "mobile": "9887766554", "sourceCode": "CAMP", "campaignId": camp, "interest": "Sugar check-up", "ownerUserId": priya[0]["id"], "followUpDate": iso(today + timedelta(days=1))}, tok)["id"]
l3 = call("POST", "/api/crm/leads", {"name": "Suresh Jain", "mobile": "9776655443", "sourceCode": "CAMP", "campaignId": camp, "interest": "Diabetes review"}, tok)["id"]
call("POST", f"/api/crm/leads?id={l1b}", {"name": "Ramesh G", "mobile": "9812345678", "sourceCode": "WALK_IN", "priority": "COLD"}, fo)

# list and filters
x = call("GET", "/api/crm/leads?open=true", token=fo)
check("open list", {r["id"] for r in x["leads"]} >= {l1, l1b, l2, l3}, [r["id"] for r in x["leads"]])
check("due today counts mine and unassigned", x["dueToday"] == 2, x["dueToday"])   # l1, l1b (priya's, due today); l3 is admin's
mine = call("GET", "/api/crm/leads?owner=me", token=fo)
check("my leads", {r["id"] for r in mine["leads"]} == {l1, l1b, l2}, [r["id"] for r in mine["leads"]])
check("search by mobile", [r["id"] for r in call("GET", "/api/crm/leads?q=988776", token=fo)["leads"]] == [l2])
check("filter by campaign", {r["id"] for r in call("GET", f"/api/crm/leads?campaignId={camp}", token=fo)["leads"]} == {l2, l3})

# a contact: NEW -> CONTACTED by itself, the due follow-up done, the next one planned
call("POST", f"/api/crm/leads/activity?id={l1}", {"kind": "CALL"}, fo, expect=400)
call("POST", f"/api/crm/leads/activity?id={l1}", {"kind": "CALL", "outcome": "x", "followUpDate": iso(today - timedelta(days=1))}, fo, expect=400)
call("POST", f"/api/crm/leads/activity?id={l1}", {"kind": "CALL", "outcome": "Asked fees; will come this week", "followUpDate": iso(today + timedelta(days=2)), "followUpNote": "Confirm the day"}, fo)
one = call("GET", f"/api/crm/leads/one?id={l1}", token=fo)
fus = one["followUps"]
check("contacted by itself", one["lead"]["stage"] == "CONTACTED", one["lead"]["stage"])
check("follow-up done, next planned", sorted(f["status"] for f in fus) == ["DONE", "OPEN"] and str(one["lead"]["nextFollowUp"])[:10] == iso(today + timedelta(days=2)), fus)
check("timeline", [a["kind"] for a in one["activities"]][:3] == ["STAGE", "CALL", "CREATE"], [a["kind"] for a in one["activities"]])
call("POST", f"/api/crm/leads/activity?id={l1}", {"kind": "WHATSAPP", "outcome": "Sent the address", "stageTo": "INTERESTED"}, fo)
check("interested", call("GET", f"/api/crm/leads/one?id={l1}", token=fo)["lead"]["stage"] == "INTERESTED")
call("POST", f"/api/crm/leads/activity?id={l1}", {"kind": "CALL", "outcome": "x", "stageTo": "BOOKED"}, fo, expect=400)

# assign: front office may only take a lead nobody has
call("POST", f"/api/crm/leads/assign?id={l3}", {"ownerUserId": priya[0]["id"]}, fo, expect=403)   # l3 belongs to admin (added by admin)
sql(f"UPDATE crm.Lead SET OwnerUserId = NULL WHERE LeadId = {l3}")
call("POST", f"/api/crm/leads/assign?id={l3}", {"ownerUserId": priya[0]["id"]}, fo, expect=204)
check("took the lead", call("GET", f"/api/crm/leads/one?id={l3}", token=fo)["lead"]["ownerName"] == "Priya")

# lost, then reopened
call("POST", f"/api/crm/leads/activity?id={l1b}", {"kind": "NOTE", "stageTo": "LOST"}, fo, expect=400)
call("POST", f"/api/crm/leads/activity?id={l1b}", {"kind": "NOTE", "stageTo": "LOST", "lostCode": "WRONG", "lostNote": "Same person as the other lead"}, fo)
o = call("GET", f"/api/crm/leads/one?id={l1b}", token=fo)
check("lost, follow-ups cancelled", o["lead"]["stage"] == "LOST" and o["lead"]["lostName"] and all(f["status"] == "CANCELLED" for f in o["followUps"]) and o["lead"]["nextFollowUp"] is None, o)
call("POST", f"/api/crm/leads/book?id={l1b}", {"doctorId": doc["id"], "date": iso(today), "startTime": "10:00"}, fo, expect=409)
call("POST", f"/api/crm/leads/reopen?id={l1b}", {}, fo, expect=204)
o = call("GET", f"/api/crm/leads/one?id={l1b}", token=fo)
check("reopened", o["lead"]["stage"] == "CONTACTED" and o["lead"]["lostCode"] is None and str(o["lead"]["nextFollowUp"])[:10] == iso(today), o["lead"])
call("POST", f"/api/crm/leads/activity?id={l1b}", {"kind": "NOTE", "stageTo": "LOST", "lostCode": "WRONG"}, fo)

# book an appointment for a lead that is already a patient, then the patient comes: converted by itself
uhid = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")[0]
mob = sql(f"SELECT Mobile FROM pat.Patient WHERE Uhid = '{uhid}'")[0]
l4 = call("POST", "/api/crm/leads", {"name": "Existing patient", "mobile": mob, "sourceCode": "WHATSAPP", "uhid": uhid, "departmentId": dep}, fo)["id"]
o = call("GET", f"/api/crm/leads/one?id={l4}", token=fo)
check("patient match by mobile", o["lead"]["uhid"] == uhid and any(m["uhid"] == uhid for m in o["matches"]), o["matches"])
slots = call("GET", f"/api/crm/slots?doctorId={doc['id']}&date={iso(today)}", token=fo)
free = [s for s in slots["slots"] if s["status"] == "free"]
check("free slots today", len(free) > 0, len(slots["slots"]))
appt = call("POST", f"/api/crm/leads/book?id={l4}", {"doctorId": doc["id"], "date": iso(today), "startTime": free[-1]["time"]}, fo)
o = call("GET", f"/api/crm/leads/one?id={l4}", token=fo)
check("booked", o["lead"]["stage"] == "BOOKED" and o["appointment"]["id"] == appt["id"] and o["appointment"]["status"] == "BOOKED" and o["lead"]["nextFollowUp"] is None, o["lead"])
call("POST", f"/api/crm/leads/book?id={l4}", {"doctorId": doc["id"], "date": iso(today), "startTime": free[-2]["time"]}, fo, expect=409)
call("POST", "/api/opd/visits", {"appointmentId": appt["id"]}, tok)
o = call("GET", f"/api/crm/leads/one?id={l4}", token=fo)
check("converted when the patient came", o["lead"]["stage"] == "CONVERTED" and o["lead"]["convertedAt"], o["lead"])

# book a lead who is not yet a patient (provisional appointment), then convert by hand
appt2 = call("POST", f"/api/crm/leads/book?id={l2}", {"doctorId": doc["id"], "date": iso(today + timedelta(days=1)), "startTime": "10:00"}, tok)
pa = sql(f"SELECT ISNULL(ProvisionalName, '-') + '|' + ISNULL(ProvisionalMobile, '-') + '|' + Source FROM opd.Appointment WHERE AppointmentId = {appt2['id']}")[0]
check("provisional appointment under the lead's name", pa == "Kamla Devi|9887766554|PHONE", pa)
call("POST", f"/api/crm/leads/convert?id={l2}", {"uhid": "JMCHRC:999999999"}, tok, expect=404)
uhid2 = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId DESC")[0]
call("POST", f"/api/crm/leads/convert?id={l2}", {"uhid": uhid2}, tok, expect=204)
check("converted by hand", call("GET", f"/api/crm/leads/one?id={l2}", token=tok)["lead"]["uhid"] == uhid2)
call("POST", f"/api/crm/leads/convert?id={l2}", {"uhid": uhid2}, tok, expect=409)

# follow-ups list and done with a next call
fu = call("GET", "/api/crm/followups?kind=lead&scope=mine&when=today", token=fo)["rows"]
check("my lead follow-ups due", {r["leadId"] for r in fu} == {l3}, [(r["leadId"], r["dueDate"]) for r in fu])
call("POST", f"/api/crm/followups/done?id={fu[0]['id']}", {}, fo, expect=400)
call("POST", f"/api/crm/followups/done?id={fu[0]['id']}", {"outcome": "Busy, call tomorrow", "nextDate": iso(today + timedelta(days=1))}, fo, expect=204)
o = call("GET", f"/api/crm/leads/one?id={l3}", token=fo)
check("done moves the lead on and plans the next", o["lead"]["stage"] == "CONTACTED" and str(o["lead"]["nextFollowUp"])[:10] == iso(today + timedelta(days=1)), o["lead"])
call("POST", f"/api/crm/followups/done?id={fu[0]['id']}", {"outcome": "again"}, fo, expect=409)

# patient reminders: by hand, and from an OPD consultation's follow-up date
call("POST", "/api/crm/followups", {"uhid": uhid, "kind": "CHECKUP", "dueDate": iso(today + timedelta(days=3))}, fo, expect=400)
call("POST", "/api/crm/followups", {"uhid": uhid, "kind": "CHECKUP", "dueDate": iso(today - timedelta(days=1)), "note": "Annual check-up"}, fo, expect=400)
rid = call("POST", "/api/crm/followups", {"uhid": uhid, "kind": "VACCINATION", "dueDate": iso(today + timedelta(days=3)), "note": "Hepatitis B second dose", "doctorId": doc["id"]}, fo)["id"]
pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{uhid2}'")[0]
fac = sql("SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC'")[0]
d2 = iso(today - timedelta(days=2))
sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CreatedBy)
        VALUES ('OPCI0001', {fac}, {pid}, {doc['id']}, {dep}, '{d2}', 901, 'NEW', 0, 'COMPLETED', 'ci');
        INSERT emr.Encounter (VisitId, PatientId, DoctorId, FacilityId, Status, FollowUpDays, FollowUpDate, FollowUpNote, CreatedBy)
        VALUES (SCOPE_IDENTITY(), {pid}, {doc['id']}, {fac}, 'FINAL', 7, '{iso(today + timedelta(days=5))}', N'Review with sugar report', 'ci')""")
rem = call("GET", "/api/crm/followups?kind=patient&when=all", token=fo)["rows"]
opd = [r for r in rem if r["source"] == "OPD"]
check("reminder from the OPD follow-up date", len(opd) == 1 and str(opd[0]["dueDate"])[:10] == iso(today + timedelta(days=4)) and opd[0]["uhid"] == uhid2
      and opd[0]["note"] == "Review with sugar report" and "Asha" in (opd[0]["doctorName"] or ""), opd)
check("hand reminder listed", any(r["id"] == rid and r["kind"] == "VACCINATION" for r in rem), rem)
call("GET", "/api/crm/followups?kind=patient&when=all", token=fo)
check("made once", int(sql("SELECT COUNT(*) FROM crm.FollowUp WHERE Source = 'OPD'")[0]) == 1)
sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CreatedBy)
        VALUES ('OPCI0002', {fac}, {pid}, {doc['id']}, {dep}, '{iso(today)}', 902, 'FOLLOWUP', 0, 'WAITING', 'ci')""")
done = call("GET", "/api/crm/followups?kind=patient&status=DONE", token=fo)["rows"]
check("closed when the patient came back", any(r["source"] == "OPD" and r["status"] == "DONE" and r["outcome"].startswith("Came back") for r in done), done)
call("POST", f"/api/crm/followups/cancel?id={rid}", {"outcome": "Taken elsewhere"}, fo, expect=204)

# campaigns and dashboard
cs = call("GET", "/api/crm/campaigns", token=fo)
c0 = [c for c in cs if c["id"] == camp][0]
check("campaign counts", c0["leads"] == 2 and c0["converted"] == 1 and c0["open"] == 1 and c0["no"].startswith("CMP/"), c0)
db = call("GET", "/api/crm/dashboard", token=fo)
t = db["totals"]
check("dashboard totals", t["leads"] == 5 and t["converted"] == 2 and t["lost"] == 1 and t["hoursToFirstContact"] is not None, t)
check("dashboard by source", {r["code"]: r["leads"] for r in db["bySource"]} == {"CALL": 1, "WALK_IN": 1, "CAMP": 2, "WHATSAPP": 1}, db["bySource"])
check("dashboard lost reasons", db["byLost"] and db["byLost"][0]["n"] == 1, db["byLost"])

# task board and rights
tk = call("GET", "/api/tasks", token=fo)
print("tasks:", json.dumps(tk)[:400])
if sql("SELECT COUNT(*) FROM sec.Role WHERE Code = 'NURSE'")[0] != "0":
    call("GET", "/api/crm/leads", token=user("neha", "NURSE"), expect=403)

json.dump({"lead": l1}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else "FAILED: " + ", ".join(FAILS))
if FAILS:
    raise SystemExit(1)
