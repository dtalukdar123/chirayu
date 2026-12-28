"""CI only: change 114 operation theatre (see db-test.yml)."""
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



from datetime import datetime as _dt
sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CI_IPBILL', N'IP billing', 'ci');
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('ipbill.manage'), ('ipbill.view'), ('patient.view')) v(p) WHERE Code = 'CI_IPBILL';
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp JOIN (VALUES ('ipbill.manage', 'ot.view'), ('ipbill.manage', 'ot.bill')) v (src, p) ON v.src = rp.PermissionCode
         WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);""")
sql("""INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CI_ANAES', N'Anaesthetist', 'ci');
       INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('ot.anaes'), ('ot.view'), ('patient.view')) v(p) WHERE Code = 'CI_ANAES';""")
check("ot.anaes given to doctors who write notes", sql("SELECT COUNT(*) FROM sec.RolePermission a WHERE a.PermissionCode = 'ot.anaes'") != ["0"]
      and sql("SELECT COUNT(*) FROM sec.RolePermission e WHERE e.PermissionCode = 'emr.write' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission a WHERE a.RoleId = e.RoleId AND a.PermissionCode = 'ot.anaes')") == ["0"])
nurse = user("rekha", "OT_NURSE")
anaes = user("ravi", "CI_ANAES")
biller = user("anil", "CI_IPBILL")
fo = user("priya", "FRONT_OFFICE")
call("GET", "/api/ot/setup", token=fo, expect=403)
st = call("GET", "/api/ot/setup", token=nurse)
check("OT nurse can schedule, not bill", st["can"]["schedule"] and st["can"]["nurse"] and not st["can"]["bill"], st["can"])
check("biller can bill", call("GET", "/api/ot/setup", token=biller)["can"]["bill"])
check("checklist has three parts", [len(st["checklist"][k]) for k in ("SIGN_IN", "TIME_OUT", "SIGN_OUT")] == [8, 7, 5])

fac = sql("SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC'")[0]
sql(f"""UPDATE bill.Service SET Price = 1200 WHERE FacilityId = {fac} AND Code = 'OT_ROOM';
        INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, CreatedBy) VALUES ({fac}, 'CI_APPX', N'Laparoscopic appendicectomy', 'SURG', 20000, 0, 'ci');""")
appx = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CI_APPX'")[0])
check("OT services seeded", sql(f"SELECT COUNT(*) FROM bill.Service WHERE FacilityId = {fac} AND Code IN ('OT_ROOM', 'OT_ANAES', 'OT_ASSIST') AND GroupCode = 'SURG'") == ["3"])
call("POST", "/api/ot/theatres", {"code": "ot1", "name": "Main OT 1", "kind": "MAJOR"}, fo, expect=403)
th = call("POST", "/api/ot/theatres", {"code": "ot1", "name": "Main OT 1", "kind": "MAJOR"}, nurse)["id"]
call("POST", "/api/ot/theatres", {"code": "OT1", "name": "Again", "kind": "MAJOR"}, nurse, expect=409)
th2 = call("POST", "/api/ot/theatres", {"code": "OT2", "name": "Minor OT", "kind": "MINOR", "sortOrder": 2}, nurse)["id"]
call("POST", "/api/ot/settings", {"anaesthesiaPct": 30, "assistantPct": 20, "minBillMinutes": 60, "billStepMinutes": 30}, nurse, expect=204)

doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
dep = int(sql("SELECT DepartmentId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
sql(f"INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy) VALUES ({fac}, 'CI-ANA', N'Ravi Anand', {dep}, 'ci'), ({fac}, 'CI-AST', N'Meera Shah', {dep}, 'ci')")
ana = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-ANA'")[0]); ast = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-AST'")[0])
pid, uhid = sql("SELECT TOP 1 CONCAT(PatientId, '|', Uhid) FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId")[0].split("|")

# request
call("POST", "/api/ot/surgery", {"uhid": uhid, "surgeonId": doc}, nurse, expect=400)
call("POST", "/api/ot/surgery", {"uhid": uhid, "procedureName": "x", "surgeonId": doc, "plannedDate": iso(today - timedelta(days=1))}, nurse, expect=400)
sid = call("POST", "/api/ot/surgery", {"uhid": uhid, "procedureServiceId": appx, "side": "RIGHT", "urgency": "URGENT", "diagnosis": "Acute appendicitis", "surgeonId": doc,
                                       "assistantId": ast, "anaesthesiaType": "GA", "plannedDate": iso(today), "estimatedMinutes": 90, "consentTaken": False}, nurse)["id"]
x = call("GET", f"/api/ot/surgery?id={sid}", token=nurse)["surgery"]
check("surgery number, name from the service, not admitted", x["no"].startswith("SRG/") and x["procedureName"] == "Laparoscopic appendicectomy" and x["status"] == "REQUESTED" and x.get("admissionId") is None, x)
sid2 = call("POST", "/api/ot/surgery", {"uhid": uhid, "procedureName": "Excision of lipoma", "surgeonId": doc, "plannedDate": iso(today), "estimatedMinutes": 30, "consentTaken": True}, tok)["id"]
lst = call("GET", "/api/ot/list?view=requests", token=nurse)
check("requests list, urgent first", [r["id"] for r in lst["rows"]][:2] == [sid, sid2] and lst["counts"]["requests"] == 2, [r["no"] for r in lst["rows"]])

# schedule: the hospital's local time, an hour from now
start = (T + timedelta(minutes=60)).replace(second=0, microsecond=0)
fmt = lambda d: d.strftime("%Y-%m-%dT%H:%M")
call("POST", f"/api/ot/surgery/schedule?id={sid}", {"theatreId": th, "start": fmt(T - timedelta(hours=3)), "minutes": 90}, nurse, expect=400)
call("POST", f"/api/ot/surgery/schedule?id={sid}", {"theatreId": th, "start": fmt(start), "minutes": 90}, fo, expect=403)
call("POST", f"/api/ot/surgery/schedule?id={sid}", {"theatreId": th, "start": fmt(start), "minutes": 90, "anaesthetistId": ana}, nurse, expect=204)
call("POST", f"/api/ot/surgery/schedule?id={sid2}", {"theatreId": th, "start": fmt(start + timedelta(minutes=30)), "minutes": 30}, nurse, expect=409)   # theatre busy
call("POST", f"/api/ot/surgery/schedule?id={sid2}", {"theatreId": th2, "start": fmt(start + timedelta(minutes=30)), "minutes": 30}, nurse, expect=409)  # surgeon busy
call("POST", f"/api/ot/surgery/schedule?id={sid2}", {"theatreId": th2, "start": fmt(start + timedelta(minutes=120)), "minutes": 30}, nurse, expect=204)
day = call("GET", f"/api/ot/schedule?date={iso(start.date())}", token=nurse)
check("day schedule by theatre", len(day["theatres"]) == 2 and {r["id"] for r in day["rows"]} == {sid, sid2} and not day["waiting"], [r["no"] for r in day["rows"]])
call("POST", f"/api/ot/surgery/act?id={sid2}&act=postpone", {}, nurse, expect=400)
call("POST", f"/api/ot/surgery/act?id={sid2}&act=postpone", {"reason": "Patient had breakfast"}, nurse, expect=204)
check("postponed goes back to waiting", sql(f"SELECT CONCAT(Status, '|', ISNULL(CAST(TheatreId AS varchar), '-')) FROM ot.Surgery WHERE SurgeryId = {sid2}") == ["POSTPONED|-"])

# the theatre: the checklist guards each step
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {}, nurse, expect=409)          # no sign in
YES = lambda ph: {it["key"]: ("YES" if it["type"] == "CONFIRM" else "NO") for it in st["checklist"][ph]}
bad = YES("SIGN_IN"); bad["oximeter"] = "NA"
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=SIGN_IN", {"answers": bad}, nurse, expect=400)
risk = YES("SIGN_IN"); risk["bloodloss"] = "YES"; risk["access"] = "NA"
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=SIGN_IN", {"answers": risk}, nurse, expect=400)
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=TIME_OUT", {"answers": YES("TIME_OUT")}, nurse, expect=409)  # not in theatre
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=SIGN_IN", {"answers": YES("SIGN_IN"), "notes": "Allergy: none"}, nurse, expect=204)
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=SIGN_IN", {"answers": YES("SIGN_IN")}, nurse, expect=409)
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {}, nurse, expect=409)          # no consent
r = call("GET", f"/api/ot/surgery?id={sid}", token=nurse)["surgery"]
call("POST", f"/api/ot/surgery?id={sid}", {"procedureServiceId": appx, "side": "RIGHT", "urgency": "URGENT", "diagnosis": r["diagnosis"], "surgeonId": doc, "assistantId": ast,
     "anaesthetistId": ana, "anaesthesiaType": "GA", "plannedDate": iso(start.date()), "estimatedMinutes": 90, "consentTaken": True}, nurse)
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {}, nurse, expect=409)          # not admitted
adm = sql(f"""INSERT ipd.Admission (IpNo, FacilityId, PatientId, AdmittedAt, AdmissionTypeCode, SourceCode, DepartmentId, DoctorId, PayerType, Status, CreatedBy)
        OUTPUT INSERTED.AdmissionId VALUES ('CIIP77', {fac}, {pid}, DATEADD(hour, -5, SYSUTCDATETIME()), 'EMERGENCY', 'EMERGENCY', {dep}, {doc}, 'CASH', 'ADMITTED', 'ci')""")[0]
t_in = fmt(T - timedelta(minutes=100))
# ---- change 116: no patient in without a valid PAC that says fit
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {"at": t_in}, nurse, expect=409)
lst = call("GET", "/api/ot/list?view=pac", token=anaes)
check("PAC waiting list", sid in [r["id"] for r in lst["rows"]] and lst["counts"]["pac"] >= 1, lst["counts"])
ctx = call("GET", f"/api/ot/pac?surgeryId={sid}", token=anaes)
check("PAC context", ctx["patient"]["uhid"] == uhid and ctx.get("last") is None and ctx["validDays"] == 30 and len(ctx["comorbidities"]) > 10, ctx["patient"])
PAC = {"surgeryId": sid, "anaesthetistId": ana, "comorbidities": ["HTN"], "medications": "Amlodipine 5 mg OD", "allergies": "None known", "weightKg": 68, "heightCm": 170,
       "pulse": 84, "sbp": 132, "dbp": 84, "spo2": 98, "rr": 16, "mallampati": 2, "mouthOpening": "ADEQUATE", "thyromental": "OVER6", "neckMovement": "FULL", "dentition": "NORMAL",
       "investigations": "Hb 13.1, platelets 2.4 lakh, INR 1.0, creatinine 0.9, ECG normal", "asa": 2, "asaE": False, "planType": "GA", "fitness": "FIT",
       "npoSolidsHours": 8, "npoClearHours": 2, "premedication": "Pantoprazole 40 mg at night", "instructions": "Take amlodipine with a sip of water", "consentTaken": True}
call("POST", "/api/ot/pac", PAC, nurse, expect=403)
for k, v in [("mallampati", 5), ("asa", None), ("planType", "XX"), ("fitness", None), ("comorbidities", ["FLU"]), ("dbp", 140), ("mouthOpening", "WIDE")]:
    call("POST", "/api/ot/pac", {**PAC, k: v}, anaes, expect=400)
call("POST", "/api/ot/pac", {**PAC, "fitness": "FIT_RISK"}, anaes, expect=400)      # risk not written
call("POST", "/api/ot/pac", {**PAC, "validUntil": iso(today + timedelta(days=120))}, anaes, expect=400)
d = call("POST", "/api/ot/pac", {**PAC, "fitness": "DEFER", "riskNotes": "Uncontrolled BP; repeat after review by medicine"}, anaes)
check("deferred PAC: no validity", d["no"].startswith("PAC/") and d.get("validUntil") is None, d)
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {"at": t_in}, nurse, expect=409)    # deferred
sql(f"UPDATE ot.Pac SET DoneAt = DATEADD(minute, -30, DoneAt) WHERE PacId = {d['id']}")
p1 = call("POST", "/api/ot/pac", {**PAC, "sbp": 150}, anaes)
check("fit PAC valid 30 days", p1["validUntil"] == iso(today + timedelta(days=30)), p1)
sql(f"UPDATE ot.Pac SET ValidUntil = DATEADD(day, -1, CAST(SYSUTCDATETIME() AS date)) WHERE PacId = {p1['id']}")
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {"at": t_in}, nurse, expect=409)    # out of date
sql(f"UPDATE ot.Pac SET ValidUntil = DATEADD(day, 30, CAST(SYSUTCDATETIME() AS date)) WHERE PacId = {p1['id']}")
ctx = call("GET", f"/api/ot/pac?surgeryId={sid}", token=anaes)
check("PAC list, latest first, and fills the next", [x["id"] for x in ctx["pacs"]] == [p1["id"], d["id"]] and ctx["last"]["sbp"] == 150 and ctx["last"]["comorbidities"] == "HTN", [x["no"] for x in ctx["pacs"]])
one = call("GET", f"/api/ot/pac/one?id={p1['id']}", token=nurse)
check("PAC readable by the OT nurse", one["fitness"] == "FIT" and one["anaesthetistName"] == "Dr Ravi Anand", one["no"])
check("not waiting for PAC now", sid not in [r["id"] for r in call("GET", "/api/ot/list?view=pac", token=anaes)["rows"]])
pu = call("POST", "/api/ot/pac", {**PAC, "surgeryId": None, "uhid": uhid}, anaes)
check("a PAC on its own for the patient", sql(f"SELECT CONCAT(ISNULL(CAST(SurgeryId AS varchar), '-'), '|', Fitness) FROM ot.Pac WHERE PacId = {pu['id']}") == ["-|FIT"])
call("POST", f"/api/ot/surgery/anaes?id={sid}", {"technique": "GA", "airwayDevice": "ETT"}, anaes, expect=409)   # not in the theatre yet
call("POST", f"/api/ot/surgery/time?id={sid}&what=in", {"at": t_in}, nurse, expect=204)
check("in theatre, admission picked up", sql(f"SELECT CONCAT(Status, '|', AdmissionId) FROM ot.Surgery WHERE SurgeryId = {sid}") == [f"IN_OT|{adm}"])
call("POST", f"/api/ot/surgery/time?id={sid}&what=anaes", {"at": fmt(T - timedelta(minutes=95))}, nurse, expect=204)
call("POST", f"/api/ot/surgery/time?id={sid}&what=incision", {}, nurse, expect=409)    # no time out
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=TIME_OUT", {"answers": YES("TIME_OUT")}, nurse, expect=204)
call("POST", f"/api/ot/surgery/time?id={sid}&what=incision", {"at": fmt(T - timedelta(minutes=85))}, nurse, expect=204)
call("POST", f"/api/ot/surgery/time?id={sid}&what=closure", {"at": fmt(T - timedelta(minutes=90))}, nurse, expect=400)  # before incision
call("POST", f"/api/ot/surgery/time?id={sid}&what=closure", {"at": fmt(T - timedelta(minutes=25))}, nurse, expect=204)
call("POST", f"/api/ot/surgery/time?id={sid}&what=out", {}, nurse, expect=409)         # no sign out
call("POST", f"/api/ot/surgery/notes?id={sid}", {"operativeNotes": "Three-port laparoscopy. Inflamed appendix, base healthy. Appendix removed with endoloops.", "findings": "Acutely inflamed appendix, no perforation",
     "implants": None, "bloodLossMl": 50, "postOpOrders": "NPO 6 h, IV antibiotics, analgesia", "assistantId": ast, "anaesthetistId": ana, "anaesthesiaType": "GA",
     "staff": [{"role": "SCRUB", "name": "Sr Anita"}, {"role": "CIRCULATING", "name": "Br Joseph"}]}, nurse, expect=204)

# consumables: a pharmacy with stock
sql(f"""INSERT scm.Store (FacilityId, Code, Name, StoreType, IsSaleCounter, CreatedBy) VALUES ({fac}, 'CIPH', N'Main pharmacy', 'PHARMACY', 1, 'ci');
        INSERT scm.ItemCategory (Code, Name, ItemType, CreatedBy) VALUES ('CICAT', N'CI surgical', 'CONSUMABLE', 'ci');""")
store = sql("SELECT StoreId FROM scm.Store WHERE Code = 'CIPH'")[0]
sql(f"""INSERT scm.Item (Code, Name, CategoryId, PurchaseUom, IssueUom, IsSaleable, CreatedBy) SELECT 'CIITM1', N'Surgical gloves 7.5', CategoryId, 'BOX', 'NOS', 1, 'ci' FROM scm.ItemCategory WHERE Code = 'CICAT';
        INSERT scm.StockBatch (StoreId, ItemId, BatchNo, UnitMrp, UnitCost, Qty, ExpiryDate) SELECT {store}, ItemId, 'B1', 60, 40, 100, DATEADD(year, 1, SYSUTCDATETIME()) FROM scm.Item WHERE Code = 'CIITM1';""")
item = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'CIITM1'")[0])
ph = call("GET", f"/api/ot/surgery/pharmacy?id={sid}", token=nurse)
check("pharmacy for the theatre", ph["admitted"] and any(s["id"] == int(store) for s in ph["setup"]["stores"]), ph)
items = call("GET", f"/api/ot/surgery/items?storeId={store}&q=gloves", token=nurse)
check("item search with rate", items and items[0]["id"] == item and items[0]["rate"] is not None, items[:1])
ind = call("POST", f"/api/ot/surgery/consumables?id={sid}", {"storeId": int(store), "lines": [{"itemId": item, "qty": 4}], "remarks": "gloves"}, nurse)
check("consumables charged to the account", ind["payMode"] == "ACCOUNT" and ind["lines"] == 1 and float(ind["total"]) > 0, ind)
check("indent linked to the surgery", sql(f"SELECT COUNT(*) FROM ot.SurgeryIndent WHERE SurgeryId = {sid}") == ["1"])

# ---- anaesthesia record
TT = lambda m: fmt(T - timedelta(minutes=m))
AN = {"technique": "GA", "airwayDevice": "ETT", "tubeSize": "7.5 cuffed", "position": "Supine", "monitoring": "ECG, NIBP, SpO2, EtCO2", "induction": "Propofol, fentanyl, atracurium; sevoflurane in O2/air",
      "drugs": [{"at": TT(95), "drug": "Fentanyl", "dose": "100 mcg", "route": "IV"}, {"at": TT(94), "drug": "Propofol", "dose": "140 mg", "route": "IV"}, {"at": None, "drug": None, "dose": None}],
      "vitals": [{"at": TT(90), "hr": 88, "sbp": 124, "dbp": 76, "spo2": 99, "etco2": 34}, {"at": TT(60), "hr": 80, "sbp": 118, "dbp": 72, "spo2": 100, "etco2": 35, "temp": 36.4}, {}],
      "crystalloidMl": 1500, "urineMl": 200, "bloodLossMl": 60, "reversal": "Neostigmine + glycopyrrolate", "extubatedAt": TT(20), "condition": "STABLE"}
call("POST", f"/api/ot/surgery/anaes?id={sid}", AN, nurse, expect=403)
call("POST", f"/api/ot/surgery/anaes?id={sid}", {**AN, "airwayDevice": None}, anaes, expect=400)
call("POST", f"/api/ot/surgery/anaes?id={sid}", {**AN, "drugs": [{"at": TT(5), "drug": "Ondansetron"}]}, anaes, expect=400)
call("POST", f"/api/ot/surgery/anaes?id={sid}", {**AN, "vitals": [{"at": TT(5), "hr": 400}]}, anaes, expect=400)
call("POST", f"/api/ot/surgery/anaes?id={sid}", AN, anaes, expect=204)
a = call("GET", f"/api/ot/surgery/anaes?id={sid}", token=nurse)
check("anaesthesia record saved", a["record"]["technique"] == "GA" and len(json.loads(a["record"]["drugs"])) == 2 and len(json.loads(a["record"]["vitals"])) == 2 and a["pac"]["valid"] and not a["locked"], a["record"]["technique"])
check("blood loss on the surgery", sql(f"SELECT BloodLossMl FROM ot.Surgery WHERE SurgeryId = {sid}") == ["60"])
call("POST", f"/api/ot/surgery/recovery/in?id={sid}", {}, nurse, expect=409)     # still in the theatre
call("POST", f"/api/ot/surgery/checklist?id={sid}&phase=SIGN_OUT", {"answers": YES("SIGN_OUT")}, nurse, expect=204)
call("POST", f"/api/ot/surgery/time?id={sid}&what=out", {"at": fmt(T - timedelta(minutes=10))}, nurse, expect=204)
x = call("GET", f"/api/ot/surgery?id={sid}", token=nurse)
check("done with all times and the team", x["surgery"]["status"] == "DONE" and all(x["surgery"].get(k) for k in ("inAt", "anaesStartAt", "incisionAt", "closureAt", "outAt"))
      and len(x["staff"]) == 2 and set(x["checklist"]) == {"SIGN_IN", "TIME_OUT", "SIGN_OUT"} and len(x["indents"]) == 1, x["surgery"]["status"])

# ---- recovery room
rl = call("GET", "/api/ot/list?view=recovery", token=nurse)
check("waiting for recovery", sid in [r["id"] for r in rl["rows"]] and rl["counts"]["recovery"] >= 1, rl["counts"])
call("POST", f"/api/ot/surgery/recovery/obs?id={sid}", {"activity": 2, "respiration": 2, "circulation": 2, "consciousness": 2, "saturation": 2}, nurse, expect=409)  # not in yet
call("POST", f"/api/ot/surgery/recovery/in?id={sid}", {"at": TT(20)}, nurse, expect=400)   # before out of theatre
call("POST", f"/api/ot/surgery/recovery/in?id={sid}", {"at": TT(8)}, nurse, expect=204)
call("POST", f"/api/ot/surgery/recovery/in?id={sid}", {}, nurse, expect=409)
call("POST", f"/api/ot/surgery/recovery/out?id={sid}", {"to": "WARD"}, nurse, expect=409)  # no observation
call("POST", f"/api/ot/surgery/recovery/obs?id={sid}", {"activity": 3, "respiration": 2, "circulation": 2, "consciousness": 2, "saturation": 2}, nurse, expect=400)
o = call("POST", f"/api/ot/surgery/recovery/obs?id={sid}", {"at": TT(7), "hr": 96, "sbp": 110, "dbp": 70, "spo2": 95, "rr": 18, "pain": 6, "activity": 1, "respiration": 2, "circulation": 2, "consciousness": 1, "saturation": 1}, nurse)
check("Aldrete worked out", o["aldrete"] == 7, o)
call("POST", f"/api/ot/surgery/recovery/out?id={sid}", {"to": "WARD"}, nurse, expect=409)  # 7 is not enough
call("POST", f"/api/ot/surgery/recovery/out?id={sid}", {"to": "ICU"}, nurse, expect=400)   # ICU needs a reason
call("POST", f"/api/ot/surgery/recovery/out?id={sid}", {"to": "MARS"}, nurse, expect=400)
o = call("POST", f"/api/ot/surgery/recovery/obs?id={sid}", {"hr": 84, "sbp": 122, "dbp": 76, "spo2": 98, "rr": 14, "pain": 3, "activity": 2, "respiration": 2, "circulation": 2, "consciousness": 2, "saturation": 2, "notes": "Comfortable"}, nurse)
check("Aldrete 10", o["aldrete"] == 10, o)
call("POST", f"/api/ot/surgery/recovery/out?id={sid}", {"to": "WARD", "notes": "Handed over to the ward sister"}, nurse, expect=204)
rc = call("GET", f"/api/ot/surgery/recovery?id={sid}", token=anaes)
check("out of recovery to the ward", rc["recovery"]["dischargeTo"] == "WARD" and len(rc["obs"]) == 2 and rc["baselineSbp"] == 132, rc["recovery"])
call("POST", f"/api/ot/surgery/recovery/obs?id={sid}", {"activity": 2, "respiration": 2, "circulation": 2, "consciousness": 2, "saturation": 2}, nurse, expect=409)
call("POST", f"/api/ot/surgery/anaes?id={sid}", AN, anaes, expect=409)     # closed once out of recovery
check("not in the recovery list now", sid not in [r["id"] for r in call("GET", "/api/ot/list?view=recovery", token=nurse)["rows"]])

# billing: surgeon 20000, assistant 20%, anaesthesia 30%, OT time 90 min at 1200/h = 1800
call("GET", f"/api/ot/surgery/bill?id={sid}", token=nurse, expect=403)
b = call("GET", f"/api/ot/surgery/bill?id={sid}", token=biller)
am = {l["kind"]: float(l["rate"]) for l in b["lines"]}
check("bill proposal", am == {"SURGEON": 20000.0, "ASSISTANT": 4000.0, "ANAES": 6000.0, "OT": 1800.0}, am)
lines = [dict(kind=l["kind"], serviceId=l["serviceId"], doctorId=l.get("doctorId"), rate=l["rate"], remarks=l["remarks"]) for l in b["lines"]]
bad = [dict(l) for l in lines]; bad[0]["rate"] = 15000
call("POST", f"/api/ot/surgery/bill?id={sid}", {"lines": bad}, biller, expect=400)     # the surgeon's fee is the service price
lines[3]["rate"] = 2000
acc = call("POST", f"/api/ot/surgery/bill?id={sid}", {"lines": lines}, biller)
rows = sql(f"SELECT CONCAT(ServiceCode, '|', CAST(GrossAmount AS int), '|', Source, '|', ISNULL(CAST(DoctorId AS varchar), '-')) FROM bill.IpCharge WHERE AdmissionId = {adm} AND Source = 'OT' ORDER BY IpChargeId")
check("charges on the IP bill", rows == [f"CI_APPX|20000|OT|{doc}", f"OT_ASSIST|4000|OT|{ast}", f"OT_ANAES|6000|OT|{ana}", "OT_ROOM|2000|OT|-"], rows)
call("POST", f"/api/ot/surgery/bill?id={sid}", {"lines": lines}, biller, expect=409)
check("not on the to-bill list", sid not in [r["id"] for r in call("GET", "/api/ot/list?view=billing", token=biller)["rows"]])
cid = sql(f"SELECT IpChargeId FROM bill.IpCharge WHERE AdmissionId = {adm} AND ServiceCode = 'OT_ROOM' AND Source = 'OT'")[0]
call("POST", f"/api/ipbill/charges/cancel?id={cid}", {"reason": "Wrong time"}, biller)
b = call("GET", f"/api/ot/surgery/bill?id={sid}", token=biller)
check("a cancelled line can be posted again", len(b["posted"]) == 4 and sum(1 for p in b["posted"] if p["status"] == "ACTIVE") == 3, b["posted"])
call("POST", f"/api/ot/surgery/bill?id={sid}", {"lines": [l for l in lines if l["kind"] == "OT"]}, biller)
check("re-posted", sql(f"SELECT COUNT(*) FROM bill.IpCharge WHERE AdmissionId = {adm} AND Source = 'OT' AND Status = 'ACTIVE'") == ["4"])
uhid2 = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL ORDER BY PatientId DESC")[0]
em = call("POST", "/api/ot/surgery", {"uhid": uhid2, "procedureName": "Exploratory laparotomy", "urgency": "EMERGENCY", "surgeonId": doc, "plannedDate": iso(today), "estimatedMinutes": 120, "consentTaken": True}, nurse)["id"]
check("an emergency is not on the PAC list", em not in [r["id"] for r in call("GET", "/api/ot/list?view=pac", token=anaes)["rows"]])
check("an emergency needs no PAC", call("GET", f"/api/ot/surgery/anaes?id={em}", token=anaes).get("pacBlock") is None)
check("the patient's own PAC covers the postponed surgery too", sid2 not in [r["id"] for r in call("GET", "/api/ot/list?view=pac", token=anaes)["rows"]])
el = call("POST", "/api/ot/surgery", {"uhid": uhid2, "procedureName": "Hernia repair", "surgeonId": doc, "plannedDate": iso(today + timedelta(days=2)), "estimatedMinutes": 60}, nurse)["id"]
check("another patient's elective waits for a PAC", el in [r["id"] for r in call("GET", "/api/ot/list?view=pac", token=anaes)["rows"]])
tasks = call("GET", "/api/tasks?keys=ot.pac,ot.recovery,ot.today", token=anaes)
print("anaes tasks:", json.dumps(tasks)[:300])
check("PAC task for the anaesthetist, not recovery", "ot.pac" in json.dumps(tasks) and "ot.recovery" not in json.dumps(tasks), tasks)
check("recovery task for the OT nurse", "ot.recovery" in json.dumps(call("GET", "/api/tasks?keys=ot.pac,ot.recovery", token=nurse)))
tasks = call("GET", "/api/tasks", token=nurse)
print("tasks:", json.dumps(tasks)[:400])
json.dump({"surgery": sid, "waiting": sid2, "emergency": em, "day": iso(start.date())}, open("/tmp/ci-ids.json", "w"))
print("FAILED: " + ", ".join(FAILS) if FAILS else "ALL PASS")
if FAILS:
    raise SystemExit(1)
