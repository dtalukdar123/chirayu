"""CI only: change 108 CRM referrers, referral tracking, field visits, tasks, targets, payouts (see db-test.yml)."""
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


sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CRM_FIN', N'CRM finance', 'ci');
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('crm.payout'), ('crm.view')) v(p) WHERE Code = 'CRM_FIN';
       INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CRM_MGR', N'CRM manager', 'ci');
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('crm.manage'), ('crm.view'), ('crm.leads')) v(p) WHERE Code = 'CRM_MGR';""")
fe = user("rohit", "FIELD_EXEC")
fe2 = user("sunita", "FIELD_EXEC")
mgr = user("meena", "CRM_MGR")
fin = user("kapil", "CRM_FIN")
fo = user("priya", "FRONT_OFFICE")
st = call("GET", "/api/crm/setup", token=mgr)
uid = {u["username"]: u["id"] for u in st["users"]}
check("field executives are CRM users", "rohit" in uid and "sunita" in uid and "meena" in uid, uid)

# referrers
call("POST", "/api/crm/referrers", {"kind": "DOCTOR", "name": "X", "mobile": "123"}, fe, expect=400)
r1 = call("POST", "/api/crm/referrers", {"kind": "DOCTOR", "name": "Dr Rakesh Sharma", "speciality": "Orthopaedics", "organisation": "Sharma Clinic", "mobile": "9811122233",
                                         "city": "Jaipur", "area": "Sitapura", "category": "A", "ownerUserId": uid["rohit"], "visitEveryDays": 7, "opPct": 20}, fe)["id"]
x = call("GET", f"/api/crm/referrers/one?id={r1}", token=mgr)["referrer"]
check("referrer code, field exec cannot set payout terms", x["code"] == "REF00001" and float(x["opPct"]) == 0 and x["ownerName"] == "Rohit", x)
call("POST", "/api/crm/referrers", {"kind": "DOCTOR", "name": "Dr Rakesh Sharma", "mobile": "9811122233"}, fe, expect=409)
call("POST", f"/api/crm/referrers?id={r1}", {**{k: x[k] for k in ("kind", "name", "speciality", "organisation", "mobile", "city", "area", "category", "ownerUserId", "visitEveryDays")}, "pan": "BAD"}, mgr, expect=400)
call("POST", f"/api/crm/referrers?id={r1}", {**{k: x[k] for k in ("kind", "name", "speciality", "organisation", "mobile", "city", "area", "category", "ownerUserId", "visitEveryDays")},
                                             "opPct": 10, "ipPct": 5, "phPct": 0, "payoutDays": 90, "tdsPct": 10, "pan": "abcde1234f"}, mgr)
x = call("GET", f"/api/crm/referrers/one?id={r1}", token=mgr)["referrer"]
check("manager sets payout terms", float(x["opPct"]) == 10 and float(x["ipPct"]) == 5 and x["pan"] == "ABCDE1234F", x)
r2 = call("POST", "/api/crm/referrers", {"kind": "HOSPITAL", "name": "Lifeline Hospital", "city": "Tonk", "category": "B", "ownerUserId": uid["sunita"]}, mgr)["id"]
pick = call("GET", "/api/crm/referrers/pick?q=sharma", token=fo)
check("front office can pick referrers", [p["id"] for p in pick] == [r1], pick)

# a patient referred by Dr Sharma through the registration screen's save
uhid = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")[0]
pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{uhid}'")[0]
rec = call("GET", f"/api/patients/record?uhid={uhid}", token=tok)
rec["referrals"] = [{"type": "DOCTOR_OUT", "name": "Dr Rakesh Sharma", "referrerId": r1, "place": "Sharma Clinic"}]
rec["modificationReason"] = "Referral noted"
call("PUT", f"/api/patients/record?uhid={uhid}", rec, tok)
row = sql(f"SELECT CONCAT(ReferrerId, '|', Name) FROM pat.PatientReferral WHERE PatientId = {pid}")
check("registration saves the referrer", row == [f"{r1}|Dr Rakesh Sharma"], row)
sql(f"UPDATE pat.PatientReferral SET ReferredAt = DATEADD(day, -10, SYSUTCDATETIME()) WHERE PatientId = {pid}")
at = sql(f"SELECT CONVERT(varchar(30), ReferredAt, 126) FROM pat.PatientReferral WHERE PatientId = {pid}")[0]
rec = call("GET", f"/api/patients/record?uhid={uhid}", token=tok)
check("record returns the referrer", rec["referrals"][0].get("referrerId") == r1, rec["referrals"])
rec["modificationReason"] = "Address check"
call("PUT", f"/api/patients/record?uhid={uhid}", rec, tok)
check("an edit keeps the day of the referral", sql(f"SELECT CONVERT(varchar(30), ReferredAt, 126) FROM pat.PatientReferral WHERE PatientId = {pid}")[0] == at)
# an unlisted referral by name, for another patient
uhid2 = sql(f"SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND Uhid <> '{uhid}' ORDER BY PatientId")[0]
pid2 = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{uhid2}'")[0]
sql(f"INSERT pat.PatientReferral (PatientId, SortOrder, TypeCode, Name, Place, ReferredAt) VALUES ({pid2}, 1, 'HOSPITAL', N'Lifeline hosp', N'Tonk', DATEADD(day, -3, SYSUTCDATETIME()))")

# bills: OP and IP and pharmacy after the referral, one before it, one cancelled
fac = sql("SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC'")[0]
def bill(no, kind, amt, days_ago, status="FINAL", p=pid):
    sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, BillType, BillKind, BillDate, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, Status, CreatedBy)
            VALUES ('{no}', {fac}, {p}, 'CASH', '{kind}', DATEADD(day, -{days_ago}, SYSUTCDATETIME()), {amt}, 0, 0, 0, {amt}, {amt}, 0, 0, '{status}', 'ci')""")
    return sql(f"SELECT BillId FROM bill.Bill WHERE BillNo = '{no}'")[0]
bill("CIOP1", "OP", 1000, 5); bill("CIIP1", "IP", 50000, 3); bill("CIPH1", "PH", 500, 2); bill("CIOLD", "OP", 9999, 20); bill("CICAN", "OP", 7777, 1, "CANCELLED")
bill("CIOP2", "OP", 2000, 1, p=pid2)

# referral tracking
fr = iso(today - timedelta(days=30))
rs = call("GET", f"/api/crm/referrals?from={fr}&to={iso(today)}", token=mgr)
row = [r for r in rs["rows"] if r["id"] == r1]
check("tracking: referred patient and bills in the window", row and row[0]["referred"] == 1 and float(row[0]["op"]) == 1000 and float(row[0]["ip"]) == 50000 and float(row[0]["ph"]) == 500, rs["rows"])
check("tracking: unlinked referrals counted", rs["unlisted"] == 1, rs["unlisted"])
un = call("GET", "/api/crm/referrals/unlisted", token=fe)
check("unlisted list", len(un) == 1 and un[0]["name"] == "Lifeline hosp", un)
call("POST", f"/api/crm/referrals/link?id={un[0]['id']}&referrerId={r2}", {}, fe, expect=204)
rs = call("GET", f"/api/crm/referrals?from={fr}&to={iso(today)}", token=mgr)
check("linked referral counts", any(r["id"] == r2 and float(r["op"]) == 2000 for r in rs["rows"]), rs["rows"])
mine = call("GET", f"/api/crm/referrals?from={fr}&to={iso(today)}&owner=me", token=fe)
check("my referrers only", [r["id"] for r in mine["rows"]] == [r1], mine["rows"])
lst = call("GET", "/api/crm/referrers", token=fe)
check("referrer list with figures", [(r["id"], r["patientsAll"], float(r["revenue90"])) for r in lst if r["id"] == r1] == [(r1, 1, 51500.0)], lst)
one = call("GET", f"/api/crm/referrers/one?id={r1}", token=fe)
check("referrer card patients", len(one["patients"]) == 1 and float(one["patients"][0]["ip"]) == 50000, one["patients"])

# field visits
call("POST", "/api/crm/visits", {"visitDate": iso(today), "referrerId": r1, "purpose": "FOLLOWUP", "status": "DONE"}, fe, expect=400)
call("POST", "/api/crm/visits", {"visitDate": iso(today + timedelta(days=1)), "referrerId": r1, "purpose": "FOLLOWUP", "status": "DONE", "outcome": "x"}, fe, expect=400)
call("POST", "/api/crm/visits", {"visitDate": iso(today), "purpose": "INTRO", "status": "DONE", "outcome": "x"}, fe, expect=400)
call("POST", "/api/crm/visits", {"visitDate": iso(today), "referrerId": r1, "purpose": "FOLLOWUP", "status": "DONE", "outcome": "Will send knee cases", "userId": uid["sunita"]}, fe, expect=403)
v1 = call("POST", "/api/crm/visits", {"visitDate": iso(today), "referrerId": r1, "purpose": "FOLLOWUP", "status": "DONE", "metWith": "Dr Sharma", "outcome": "Will send knee cases",
                                      "nextVisit": iso(today + timedelta(days=7)), "lat": 26.7801, "lng": 75.8312}, fe)["id"]
call("POST", "/api/crm/visits", {"visitDate": iso(today), "placeName": "New Life Clinic, Pratap Nagar", "purpose": "INTRO", "status": "DONE", "outcome": "Met the owner"}, fe)
call("POST", "/api/crm/visits", {"visitDate": iso(today - timedelta(days=1)), "referrerId": r2, "purpose": "FOLLOWUP", "status": "PLANNED"}, fe2, expect=400)
sql(f"INSERT crm.FieldVisit (FacilityId, UserId, VisitDate, ReferrerId, Purpose, Status, CreatedBy) VALUES ({fac}, {uid['sunita']}, DATEADD(day, -1, CAST(GETDATE() AS date)), {r2}, 'FOLLOWUP', 'PLANNED', 'ci')")
vs = call("GET", "/api/crm/visits", token=fe)
check("my day", len(vs["rows"]) == 2 and all(r["status"] == "DONE" for r in vs["rows"]) and vs["rows"][0]["lat"] is not None, vs["rows"])
check("next visit planned by itself", int(sql(f"SELECT COUNT(*) FROM crm.FieldVisit WHERE ReferrerId = {r1} AND Status = 'PLANNED' AND VisitDate = '{iso(today + timedelta(days=7))}'")[0]) == 1)
check("Dr Sharma not due (visited today)", all(d["id"] != r1 for d in vs["due"]), vs["due"])
vs2 = call("GET", f"/api/crm/visits?from={iso(today - timedelta(days=1))}&to={iso(today)}", token=fe2)
check("yesterday's plan is missed", [r["status"] for r in vs2["rows"]] == ["MISSED"], vs2["rows"])
v_other = call("GET", f"/api/crm/visits?user={uid['rohit']}", token=fe2)
check("a field exec sees only their own", v_other["userId"] == uid["sunita"], v_other["userId"])
allv = call("GET", "/api/crm/visits?user=all", token=mgr)
check("manager sees everyone", len(allv["rows"]) == 2 and any(p["name"] == "Rohit" and p["done"] == 2 for p in allv["people"]), allv["people"])
call("POST", f"/api/crm/visits?id={v1}", {"visitDate": iso(today), "referrerId": r1, "purpose": "FOLLOWUP", "status": "DONE", "outcome": "edit"}, fe2, expect=403)

# tasks (MDL)
call("POST", "/api/crm/tasks", {"title": "", "dueDate": iso(today)}, fe, expect=400)
t1 = call("POST", "/api/crm/tasks", {"title": "Deliver camp posters", "dueDate": iso(today), "priority": "HIGH", "assigneeIds": [uid["rohit"], uid["sunita"]], "referrerId": r1}, mgr)["id"]
t2 = call("POST", "/api/crm/tasks", {"title": "Call back Lifeline", "dueDate": iso(today + timedelta(days=3))}, fe)["id"]
tk = call("GET", "/api/crm/tasks", token=fe)["tasks"]
check("my tasks", sorted(t["id"] for t in tk) == sorted([t1, t2]) and [t for t in tk if t["id"] == t1][0]["referrerName"] == "Dr Rakesh Sharma", tk)
call("POST", f"/api/crm/tasks/done?id={t1}", {"note": "Gave 20 posters"}, fe, expect=204)
call("POST", f"/api/crm/tasks/done?id={t1}", {}, fe, expect=403)
check("still open until all are done", call("GET", "/api/crm/tasks?scope=byme", token=mgr)["tasks"][0]["status"] == "OPEN")
call("POST", f"/api/crm/tasks/close?id={t1}", {}, fe, expect=403)
call("POST", f"/api/crm/tasks/done?id={t1}", {}, fe2, expect=204)
closed = call("GET", "/api/crm/tasks?scope=byme&status=CLOSED", token=mgr)["tasks"]
check("done when everyone has done their part", len(closed) == 1 and closed[0]["status"] == "DONE", closed)
call("POST", f"/api/crm/tasks/cancel?id={t2}", {}, fe, expect=204)

# targets
call("POST", "/api/crm/targets", {"month": iso(today.replace(day=1)), "rows": [{"userId": uid["rohit"], "visits": 40, "referrals": 10, "revenue": 500000}]}, fe, expect=403)
call("POST", "/api/crm/targets", {"month": iso(today.replace(day=1)), "rows": [{"userId": uid["rohit"], "visits": 40, "referrals": 10, "revenue": 500000}]}, mgr, expect=204)
tg = call("GET", f"/api/crm/targets?month={iso(today.replace(day=1))}", token=mgr)
ro = [r for r in tg["rows"] if r["userId"] == uid["rohit"]][0]
check("target and achievement", ro["visitsTarget"] == 40 and ro["visits"] == 2 and ro["referralsTarget"] == 10 and float(ro["revenue"]) == 51500, ro)
mine = call("GET", "/api/crm/targets", token=fe)
check("a field exec sees their own target", [r["userId"] for r in mine["rows"]] == [uid["rohit"]] and not mine["canSet"], mine)

# payouts
pv = call("POST", "/api/crm/payouts/preview", {"referrerId": r1, "from": fr, "to": iso(today)}, fin)
check("payout preview", len(pv["lines"]) == 2 and float(pv["gross"]) == 2600 and float(pv["tds"]) == 260 and float(pv["net"]) == 2340, pv)   # OP 10% of 1000 + IP 5% of 50000; pharmacy 0%
call("POST", "/api/crm/payouts", {"referrerId": r1, "from": fr, "to": iso(today)}, fin, expect=403)
call("POST", "/api/crm/payouts", {"referrerId": r1, "from": fr, "to": iso(today + timedelta(days=1))}, mgr, expect=400)
po = call("POST", "/api/crm/payouts", {"referrerId": r1, "from": fr, "to": iso(today)}, mgr)
check("statement numbered", po["no"].startswith("PO/") and po["no"].endswith("0001"), po)
call("POST", "/api/crm/payouts", {"referrerId": r1, "from": fr, "to": iso(today)}, mgr, expect=409)
call("POST", f"/api/crm/payouts/pay?id={po['id']}", {"mode": "NEFT", "reference": "UTR1"}, fin, expect=409)
call("POST", f"/api/crm/payouts/approve?id={po['id']}", {}, mgr, expect=403)
call("POST", f"/api/crm/payouts/approve?id={po['id']}", {}, fin, expect=204)
call("POST", f"/api/crm/payouts/pay?id={po['id']}", {"mode": "NEFT"}, fin, expect=400)
call("POST", f"/api/crm/payouts/pay?id={po['id']}", {"mode": "NEFT", "reference": "UTR123456"}, fin, expect=204)
p1 = call("GET", f"/api/crm/payouts/one?id={po['id']}", token=fin)
check("paid statement", p1["payout"]["status"] == "PAID" and p1["payout"]["payRef"] == "UTR123456" and len(p1["lines"]) == 2, p1["payout"])
call("POST", f"/api/crm/payouts/cancel?id={po['id']}", {"reason": "x"}, fin, expect=409)
# a cancelled statement frees its bills
sql(f"UPDATE crm.Referrer SET PhPct = 2 WHERE ReferrerId = {r1}")
po2 = call("POST", "/api/crm/payouts", {"referrerId": r1, "from": fr, "to": iso(today)}, mgr)
check("only the bill not yet paid", float(call("GET", f"/api/crm/payouts/one?id={po2['id']}", token=fin)["payout"]["gross"]) == 10, po2)
call("POST", f"/api/crm/payouts/cancel?id={po2['id']}", {}, mgr, expect=400)
call("POST", f"/api/crm/payouts/cancel?id={po2['id']}", {"reason": "Wrong terms"}, mgr, expect=204)
pv = call("POST", "/api/crm/payouts/preview", {"referrerId": r1, "from": fr, "to": iso(today)}, fin)
check("cancelled statement's bill is free again", len(pv["lines"]) == 1 and pv["lines"][0]["billKind"] == "PH", pv["lines"])
check("payout list", [p["status"] for p in call("GET", "/api/crm/payouts", token=fin)] == ["CANCELLED", "PAID"])
call("GET", "/api/crm/payouts", token=fe, expect=403)

# leads can name a referrer
l1 = call("POST", "/api/crm/leads", {"name": "Mohan Lal", "mobile": "9900990099", "sourceCode": "REFERRAL", "referrerId": r1}, fe)["id"]
check("lead with referrer", call("GET", f"/api/crm/leads/one?id={l1}", token=fe)["lead"]["referrerName"] == "Dr Rakesh Sharma")
check("referrer card shows the lead", any(l["id"] == l1 for l in call("GET", f"/api/crm/referrers/one?id={r1}", token=fe)["leads"]))

tk = call("GET", "/api/tasks", token=fe)
print("tasks:", json.dumps(tk)[:300])
json.dump({"referrer": r1, "payout": po["id"]}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else "FAILED: " + ", ".join(FAILS))
if FAILS:
    raise SystemExit(1)
