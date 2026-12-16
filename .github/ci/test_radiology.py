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


def admit(u, bed, amount):
    a = call("POST", "/api/ipd/admissions", {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": bed,
                                              "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": amount}}, tok)
    return a.get("id") or a.get("admissionId")



import datetime
today = datetime.date.today().isoformat()
xr = int(sql("SELECT ServiceTypeId FROM bill.ServiceType WHERE Code = 'RAD01'")[0])
us = int(sql("SELECT ServiceTypeId FROM bill.ServiceType WHERE Code = 'RAD02'")[0])
cxr = call("POST", "/api/billing/services", {"name": "X-ray chest PA (CI)", "groupCode": "RAD", "serviceTypeId": xr, "price": 400, "active": True}, tok)
usg = call("POST", "/api/billing/services", {"name": "USG whole abdomen (CI)", "groupCode": "RAD", "serviceTypeId": us, "price": 900, "active": True}, tok)

# set-up: tests list, preparation, template
tests = call("GET", "/api/rad/tests", token=tok)
check("tests list has the RAD services with modality", any(t["serviceId"] == usg["id"] and t["modalityName"] == "Ultrasound" for t in tests), tests)
tpls = call("GET", "/api/rad/templates", token=tok)
check("8 normal templates seeded", len(tpls) >= 8, len(tpls))
tu = [t for t in tpls if t["name"].startswith("USG whole abdomen")][0]
call("POST", "/api/rad/templates", {"name": tu["name"], "modalityCode": "RAD02", "findings": "x"}, tok, expect=400)
call("POST", "/api/rad/templates", {"name": "Bad (CI)", "modalityCode": "LAB01"}, tok, expect=400)
nt = call("POST", "/api/rad/templates", {"name": "CI template", "modalityCode": "RAD01", "technique": "PA view", "findings": "Lungs clear.", "impression": "Normal", "active": True}, tok)
nt2 = call("PUT", f"/api/rad/templates?id={nt['id']}", {"name": "CI template", "modalityCode": "RAD01", "findings": "Lungs clear µ ±", "impression": "Normal", "active": True}, tok)
check("template edit keeps symbols", nt2["findings"] == "Lungs clear µ ±", nt2)
st = call("PUT", f"/api/rad/tests?serviceId={usg['id']}", {"templateId": tu["id"], "preparation": "Fasting 6 hours", "needsContrast": False}, tok)
check("test set-up saved", st["templateId"] == tu["id"] and st["preparation"] == "Fasting 6 hours", st)
call("PUT", f"/api/rad/tests?serviceId={cxr['id']}", {"templateId": nt["id"], "needsContrast": True}, tok)

# OP bill → studies
b = call("POST", "/api/billing/bills", {"uhid": uhid, "lines": [{"serviceId": usg["id"]}, {"serviceId": cxr["id"]}], "payments": [{"mode": "CASH", "amount": 1300}]}, tok)
wl = call("GET", f"/api/rad/worklist?date={today}", token=tok)
mine = [s for s in wl if s["billId"] == b["id"]]
check("OP bill → 2 studies ORDERED", len(mine) == 2 and all(s["status"] == "ORDERED" for s in mine), mine)
s1 = [s for s in mine if s["serviceId"] == usg["id"]][0]
check("study shows bill no., modality, preparation, template", s1["billNo"] == b["billNo"] and s1["modalityName"] == "Ultrasound" and s1["preparation"] == "Fasting 6 hours" and s1["templateId"] == tu["id"], s1)
q = call("GET", f"/api/rad/worklist?date={today}&q={uhid}&modality=RAD02", token=tok)
check("search + modality filter", all(s["modalityCode"] == "RAD02" for s in q) and any(s["id"] == s1["id"] for s in q), q)

call("POST", f"/api/rad/done?id={s1['id']}", {}, tok, expect=409)
sc = call("POST", f"/api/rad/schedule?id={s1['id']}", {"scheduledFor": today + "T10:30:00Z"}, tok)
check("scheduled", sc["status"] == "SCHEDULED" and sc["scheduledFor"], sc)
ar = call("POST", f"/api/rad/arrive?id={s1['id']}", None, tok)
check("arrived → accession R+yymmdd+4", ar["status"] == "ARRIVED" and ar["accessionNo"] and ar["accessionNo"].startswith("R") and len(ar["accessionNo"]) == 11, ar)
dn = call("POST", f"/api/rad/done?id={s1['id']}", {"films": 0, "techNote": "CI"}, tok)
check("done", dn["status"] == "DONE", dn)
call("PUT", f"/api/rad/report?id={s1['id']}", {"findings": "Liver normal", "impression": "", "verify": True}, tok, expect=400)
dr = call("PUT", f"/api/rad/report?id={s1['id']}", {"technique": "USG", "findings": "Liver normal", "impression": "", "verify": False}, tok)
check("draft saved (REPORTED)", dr["status"] == "REPORTED" and dr["findings"] == "Liver normal", dr)
pr = call("GET", f"/api/rad/patient?uhid={uhid}", token=tok)
pd = [s for s in pr if s["id"] == s1["id"]][0]
check("doctor does not see a draft", pd.get("findings") is None, pd)
vr = call("PUT", f"/api/rad/report?id={s1['id']}", {"technique": "USG", "findings": "Liver normal", "impression": "No abnormality", "isCritical": False, "verify": True}, tok)
check("verified", vr["status"] == "VERIFIED" and vr["verifiedBy"] and vr["impression"] == "No abnormality", vr)
pr = call("GET", f"/api/rad/patient?uhid={uhid}", token=tok)
check("doctor sees the verified report", [s for s in pr if s["id"] == s1["id"]][0]["impression"] == "No abnormality", pr)
call("PUT", f"/api/rad/report?id={s1['id']}", {"impression": "x", "verify": True}, tok, expect=409)
ad = call("POST", f"/api/rad/addendum?id={s1['id']}", {"text": "Spleen also normal"}, tok)
check("addendum", "Spleen also normal" in (ad.get("addendum") or "") and ad["status"] == "VERIFIED", ad)
ds = call("POST", f"/api/rad/dispatch?id={s1['id']}", {"text": "Patient"}, tok)
check("handed over", ds.get("dispatchedAt") and ds.get("dispatchedTo") == "Patient", ds)
ro = call("POST", f"/api/rad/reopen?id={s1['id']}", {"text": "correction"}, tok)
check("re-opened → REPORTED", ro["status"] == "REPORTED", ro)
call("PUT", f"/api/rad/report?id={s1['id']}", {"technique": "USG", "findings": "Liver normal", "impression": "No abnormality", "verify": True}, tok)

# contrast required for the X-ray set as contrast
s2 = [s for s in mine if s["serviceId"] == cxr["id"]][0]
call("POST", f"/api/rad/arrive?id={s2['id']}", None, tok)
call("POST", f"/api/rad/done?id={s2['id']}", {"films": 1}, tok, expect=400)
call("POST", f"/api/rad/done?id={s2['id']}", {"films": 1, "contrastGiven": "None"}, tok)

# bill cancel cancels ORDERED studies only
b2 = call("POST", "/api/billing/bills", {"uhid": uhid2, "lines": [{"serviceId": cxr["id"]}], "payments": [{"mode": "CASH", "amount": 400}]}, tok)
sid = int(sql(f"SELECT StudyId FROM rad.Study WHERE BillId = {b2['id']}")[0])
call("PUT", f"/api/billing/bills/cancel?id={b2['id']}", {"reason": "CI test"}, tok)
check("bill cancelled → study cancelled", sql(f"SELECT Status FROM rad.Study WHERE StudyId = {sid}")[0] == "CANCELLED")

# ward order
aid = admit(uhid, beds[0], 3000)
ipno = sql(f"SELECT IpNo FROM ipd.Admission WHERE AdmissionId = {aid}")[0]
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cxr["id"], "qty": 1, "priority": "STAT", "remarks": "Fever, cough"}]}, tok)
nur = int(sql(f"SELECT OrderId FROM nur.[Order] WHERE AdmissionId = {aid} AND ServiceId = {cxr['id']}")[0])
wl = call("GET", f"/api/rad/worklist?date={today}&q={ipno}", token=tok)
w = [s for s in wl if s.get("ipNo") == ipno]
check("ward X-ray in the worklist, urgent, with bed", len(w) == 1 and w[0]["priority"] == "URGENT" and "CIW" in (w[0].get("wardBed") or ""), w)
call("POST", f"/api/rad/arrive?id={w[0]['id']}", None, tok)
call("POST", f"/api/nursing/orders/cancel?id={nur}", {"text": "CI"}, tok, expect=409)
call("POST", f"/api/rad/done?id={w[0]['id']}", {"contrastGiven": "None"}, tok)
call("PUT", f"/api/rad/report?id={w[0]['id']}", {"findings": "Patchy opacity right lower zone", "impression": "Right lower lobe pneumonia", "isCritical": True, "verify": True}, tok)
check("verified → ward order DONE", sql(f"SELECT Status FROM nur.[Order] WHERE OrderId = {nur}")[0] == "DONE")
cnt = call("GET", "/api/rad/counts", token=tok)
print("counts", cnt)
tb = call("GET", "/api/tasks?keys=rad.todo,rad.report,rad.verify,rad.critical,rad.verified", token=tok, expect=None) if False else None
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cxr["id"], "qty": 2}]}, tok)
nur2 = int(sql(f"SELECT MAX(OrderId) FROM nur.[Order] WHERE AdmissionId = {aid}")[0])
check("qty 2 → 2 studies", sql(f"SELECT COUNT(*) FROM rad.Study WHERE NurOrderId = {nur2}")[0] == "2")
call("POST", f"/api/nursing/orders/cancel?id={nur2}", {"text": "not needed"}, tok)
check("ward cancel → studies cancelled", sql(f"SELECT COUNT(*) FROM rad.Study WHERE NurOrderId = {nur2} AND Status = 'CANCELLED'")[0] == "2")
hist = sql(f"SELECT COUNT(*) FROM audit.ChangeLog WHERE EntityName = 'RadStudy' AND EntityKey = '{s1['id']}'")[0]
check("history kept", int(hist) >= 6, hist)
json.dump({"sid": s1["id"], "wid": w[0]["id"], "draft": s2["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
