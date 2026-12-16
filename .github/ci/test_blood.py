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
svc = {}
for code, name, price in [("PRBC", "PRBC per unit (CI)", 1450), ("FFP", "FFP per unit (CI)", 400)]:
    s = call("POST", "/api/billing/services", {"name": name, "groupCode": "BLOOD", "price": price, "active": True}, tok)
    svc[code] = s
    comp = call("PUT", f"/api/bb/components?code={code}", {"name": {"PRBC": "Packed red blood cells (PRBC)", "FFP": "Fresh frozen plasma (FFP)"}[code],
                "shelfLifeDays": 42 if code == "PRBC" else 365, "storage": "cold", "defaultMl": 250 if code == "PRBC" else 200, "serviceCode": s["code"], "active": True}, tok)
    check(f"{code} linked to its bill service", comp["serviceCode"] == s["code"] and comp["serviceName"] == name, comp)
call("PUT", "/api/bb/components?code=PRBC", {"name": "x", "shelfLifeDays": 42, "serviceCode": "NOPE"}, tok, expect=400)
comps = call("GET", "/api/bb/components", token=tok)
check("5 components", len(comps) == 5, comps)

# ---------- donors
def donor(name, mob, gender="M"):
    return call("POST", "/api/bb/donors", {"name": name, "gender": gender, "dob": "1990-05-01", "mobile": mob}, tok)
call("POST", "/api/bb/donors", {"name": "Too Young", "gender": "M", "dob": "2015-01-01"}, tok, expect=400)
d1 = donor("Ravi Kumar CI", "9800000001")
check("donor number", d1["donorNo"].startswith("D") and len(d1["donorNo"]) == 10, d1)
call("POST", "/api/bb/donors", {"name": "Ravi Kumar CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000001"}, tok, expect=409)
fit = {"weightKg": 70, "hbGdl": 14.2, "bpSys": 120, "bpDia": 80, "pulse": 76, "tempC": 36.8, "bagType": "TRIPLE", "volumeMl": 350, "accepted": True}
e = call("POST", "/api/bb/donations", dict(fit, donorId=d1["id"], hbGdl=11.5), tok, expect=400)
check("low Hb refused", "hbGdl" in json.dumps(e), e)
call("POST", "/api/bb/donations", dict(fit, donorId=d1["id"], weightKg=50, volumeMl=450), tok, expect=400)
df = call("POST", "/api/bb/donations", {"donorId": d1["id"], "accepted": False, "deferReason": "Low haemoglobin", "deferDays": 90}, tok)
check("deferred", df["status"] == "DEFERRED" and df.get("bagNo") is None, df)
call("POST", "/api/bb/donations", dict(fit, donorId=d1["id"]), tok, expect=409)

d2 = donor("Suresh CI", "9800000002")
n2 = call("POST", "/api/bb/donations", dict(fit, donorId=d2["id"]), tok)
check("fit → bag number", n2["status"] == "COLLECTED" and n2["bagNo"].startswith("B") and len(n2["bagNo"]) == 11, n2)
call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}]}, tok, expect=400)   # not grouped yet
call("PUT", f"/api/bb/donors?id={d2['id']}", {"name": "Suresh CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000002", "bloodGroup": "OP"}, tok)
call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}, {"code": "PC"}, {"code": "CRYO"}]}, tok, expect=400)  # triple: max 3
s2 = call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}, {"code": "PC"}]}, tok)
check("3 units in quarantine before testing", len(s2["units"]) == 3 and all(u["status"] == "QUARANTINE" for u in s2["units"]), s2["units"])
pc = [u for u in s2["units"] if u["componentCode"] == "PC"][0]
check("platelets expire in 5 days", 4.9 < (datetime.datetime.fromisoformat(pc["expiresAt"][:19]) - datetime.datetime.fromisoformat(pc["collectedAt"][:19])).days + 0.5 < 6, pc)
t2 = call("POST", f"/api/bb/donations/test?id={n2['id']}", {"bloodGroup": "OP", "hiv": "NR", "hbsag": "NR", "hcv": "NR", "syphilis": "NR", "malaria": "NR", "antibodyScreen": "NEG"}, tok)
check("tested non-reactive → units available", all(u["status"] == "AVAILABLE" for u in t2["units"]) and t2["status"] == "SEPARATED", t2["units"])
call("POST", f"/api/bb/donations/test?id={n2['id']}", {"bloodGroup": "OP", "hiv": "NR", "hbsag": "NR", "hcv": "NR", "syphilis": "NR", "malaria": "NR"}, tok, expect=409)

d3 = donor("Meena CI", "9800000003", "F")
n3 = call("POST", "/api/bb/donations", dict(fit, donorId=d3["id"], bagType="DOUBLE"), tok)
call("POST", f"/api/bb/donations/test?id={n3['id']}", {"bloodGroup": "AN", "hiv": "NR", "hbsag": "NR", "hcv": "NR", "syphilis": "NR", "malaria": "NR"}, tok)
s3 = call("POST", f"/api/bb/donations/separate?id={n3['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok)
check("tested first → units available at once", all(u["status"] == "AVAILABLE" and u["bloodGroup"] == "AN" for u in s3["units"]), s3["units"])

d4 = donor("Reactive CI", "9800000004")
n4 = call("POST", "/api/bb/donations", dict(fit, donorId=d4["id"]), tok)
call("POST", f"/api/bb/donations/separate?id={n4['id']}", {"parts": [{"code": "PRBC"}]}, tok, expect=400)
call("PUT", f"/api/bb/donors?id={d4['id']}", {"name": "Reactive CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000004", "bloodGroup": "BP"}, tok)
call("POST", f"/api/bb/donations/separate?id={n4['id']}", {"parts": [{"code": "PRBC"}]}, tok)
t4 = call("POST", f"/api/bb/donations/test?id={n4['id']}", {"bloodGroup": "BP", "hiv": "NR", "hbsag": "R", "hcv": "NR", "syphilis": "NR", "malaria": "NR"}, tok)
check("reactive → bag and units discarded", t4["status"] == "DISCARDED" and "HBsAg" in t4["discardReason"] and all(u["status"] == "DISCARDED" for u in t4["units"]), t4)
dd = call("GET", f"/api/bb/donor?id={d4['id']}", token=tok)["donor"]
check("reactive donor deferred permanently", str(dd["deferredUntil"]).startswith("9999"), dd)

stock = call("GET", "/api/bb/stock", token=tok)
op = [x for x in stock if x["bloodGroup"] == "OP" and x["componentCode"] == "PRBC"]
check("stock: O+ PRBC 1 available", op and op[0]["available"] == 1, stock)
out = call("POST", "/api/bb/units/outside", {"unitNo": "EXT-778", "componentCode": "PRBC", "bloodGroup": "ON", "volumeMl": 280, "collectedAt": today + "T00:00:00",
            "expiresAt": (datetime.date.today() + datetime.timedelta(days=20)).isoformat() + "T00:00:00", "sourceNote": "City blood centre (CI)"}, tok)
check("outside unit in stock", out["status"] == "AVAILABLE" and out["source"] == "OUTSIDE", out)
call("POST", "/api/bb/units/outside", {"unitNo": "EXT-778", "componentCode": "PRBC", "bloodGroup": "ON", "collectedAt": today, "expiresAt": "2030-01-01", "sourceNote": "x"}, tok, expect=400)

# ---------- OP bill → request, group, cross-match, issue
b = call("POST", "/api/billing/bills", {"uhid": uhid, "lines": [{"serviceId": svc["PRBC"]["id"], "qty": 2}], "payments": [{"mode": "CASH", "amount": 2900}]}, tok)
rq = [r for r in call("GET", "/api/bb/requests", token=tok) if r.get("billId") == b["id"]]
check("OP bill → request for 2 PRBC", len(rq) == 1 and rq[0]["units"] == 2 and rq[0]["componentCode"] == "PRBC" and rq[0]["status"] == "REQUESTED", rq)
r1 = rq[0]
u_op = [u for u in t2["units"] if u["componentCode"] == "PRBC"][0]
u_an = [u for u in s3["units"] if u["componentCode"] == "PRBC"][0]
u_ffp = [u for u in t2["units"] if u["componentCode"] == "FFP"][0]
call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": u_op["id"], "result": "COMPATIBLE"}, tok, expect=409)   # not grouped
reg = r1.get("registeredGroup")
g = call("POST", f"/api/bb/requests/sample?id={r1['id']}", {"bloodGroup": "AP", "antibodyScreen": "NEG", "confirm": True}, tok)
check("sample grouped", g["status"] == "SAMPLE" and g["patientGroup"] == "AP", g)
cand = call("GET", f"/api/bb/request/units?id={r1['id']}", token=tok)
ids = [u["id"] for u in cand]
check("candidates: O+, A−, O− PRBC; no FFP", u_op["id"] in ids and u_an["id"] in ids and out["id"] in ids and u_ffp["id"] not in ids, [(u["unitNo"], u["bloodGroup"]) for u in cand])
call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": u_ffp["id"], "result": "COMPATIBLE"}, tok, expect=400)
x1 = call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": u_op["id"], "result": "COMPATIBLE", "method": "AHG"}, tok)
x1 = call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": out["id"], "result": "INCOMPATIBLE", "method": "AHG"}, tok)
x1 = call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": u_an["id"], "result": "COMPATIBLE", "method": "GEL"}, tok)
check("2 reserved, 1 incompatible recorded", x1["reserved"] == 2 and any(x["status"] == "REJECTED" for x in x1["crossMatches"]), x1["crossMatches"])
call("POST", f"/api/bb/requests/crossmatch?id={r1['id']}", {"unitId": out["id"], "result": "COMPATIBLE"}, tok, expect=409)   # 2 already
res = [x["id"] for x in x1["crossMatches"] if x["status"] == "RESERVED"]
call("POST", f"/api/bb/requests/issue?id={r1['id']}", {"crossMatchIds": res}, tok, expect=400)
iss = call("POST", f"/api/bb/requests/issue?id={r1['id']}", {"crossMatchIds": res, "issuedTo": "Sister Anita, ward 3"}, tok)
check("issued → request ISSUED", iss["status"] == "ISSUED" and iss["issued"] == 2, iss)
call("PUT", f"/api/billing/bills/cancel?id={b['id']}", {"reason": "CI test"}, tok, expect=409)
xa, xb = res
rt = call("POST", f"/api/bb/crossmatch/return?id={xa}", {"text": "Not needed", "toStock": True}, tok)
check("returned to stock → request open again", rt["status"] == "SAMPLE" and rt["issued"] == 1, rt)
check("unit back available", sql(f"SELECT Status FROM bb.Unit WHERE UnitId = {u_op['id']}")[0] == "AVAILABLE")
call("POST", f"/api/bb/crossmatch/transfused?id={xb}", None, tok)
rx = call("POST", f"/api/bb/crossmatch/reaction?id={xb}", {"type": "FEBRILE", "severity": "MILD", "note": "Temp 38.4, chills; stopped, paracetamol"}, tok)
check("reaction recorded", any(x.get("reactionType") == "FEBRILE" for x in rx["crossMatches"]), rx)
call("POST", f"/api/bb/crossmatch/reaction?id={xb}", {"type": "FEBRILE", "severity": "MILD", "note": "again"}, tok, expect=409)
pt = call("GET", f"/api/bb/patient?uhid={uhid}", token=tok)
check("patient's transfusions for the doctor", any(r["id"] == r1["id"] and r["crossMatches"] for r in pt), pt)
cl = call("POST", f"/api/bb/requests/close?id={r1['id']}", {"text": "One unit enough"}, tok)
check("closed", cl["status"] == "CLOSED", cl)

# ---------- ward order, emergency, without cross-match
aid = admit(uhid2, beds[1], 3000)
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": svc["PRBC"]["id"], "qty": 1, "priority": "STAT", "remarks": "Massive bleed"}]}, tok)
nur = int(sql(f"SELECT OrderId FROM nur.[Order] WHERE AdmissionId = {aid} AND ServiceId = {svc['PRBC']['id']}")[0])
w = [r for r in call("GET", "/api/bb/requests", token=tok) if r.get("admissionId") == aid]
check("ward STAT → emergency request with bed", len(w) == 1 and w[0]["priority"] == "EMERGENCY" and "CIW" in (w[0].get("wardBed") or "") and w[0]["indication"] == "Massive bleed", w)
w = w[0]
call("POST", f"/api/bb/requests/crossmatch?id={w['id']}", {"unitId": u_an["id"], "result": "EMERGENCY"}, tok, expect=409)   # A− not universal (it is issued anyway)
call("POST", f"/api/bb/requests/crossmatch?id={w['id']}", {"unitId": u_op["id"], "result": "EMERGENCY"}, tok)
we = call("POST", f"/api/bb/requests/issue?id={w['id']}", {"crossMatchIds": [x["id"] for x in call("GET", f"/api/bb/request?id={w['id']}", token=tok)["crossMatches"]], "issuedTo": "Casualty"}, tok)
check("emergency issued", we["status"] == "ISSUED", we)
check("ward order done when blood issued", sql(f"SELECT Status FROM nur.[Order] WHERE OrderId = {nur}")[0] == "DONE")
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": svc["FFP"]["id"], "qty": 2}]}, tok)
nur2 = int(sql(f"SELECT MAX(OrderId) FROM nur.[Order] WHERE AdmissionId = {aid}")[0])
w2 = int(sql(f"SELECT RequestId FROM bb.Request WHERE NurOrderId = {nur2}")[0])
g2 = call("POST", f"/api/bb/requests/sample?id={w2}", {"bloodGroup": "BP", "confirm": True}, tok)
c2 = call("GET", f"/api/bb/request/units?id={w2}", token=tok)
check("B+ patient: O FFP not offered (plasma rule)", all(u["bloodGroup"] in ("BP", "BN", "ABP", "ABN") for u in c2), [(u["unitNo"], u["bloodGroup"]) for u in c2])
call("POST", f"/api/bb/requests/crossmatch?id={w2}", {"unitId": u_ffp["id"], "result": "COMPATIBLE"}, tok, expect=400)
call("POST", f"/api/nursing/orders/cancel?id={nur2}", {"text": "not needed"}, tok)
check("ward cancel → request cancelled", sql(f"SELECT Status FROM bb.Request WHERE RequestId = {w2}")[0] == "CANCELLED")

u9 = call("POST", f"/api/bb/units/discard?id={u_ffp['id']}", {"text": "Leaking bag"}, tok)
check("unit discarded", u9["status"] == "DISCARDED", u9)
cnt = call("GET", "/api/bb/counts", token=tok)
print("counts", cnt)
hist = sql(f"SELECT COUNT(*) FROM audit.ChangeLog WHERE EntityName = 'BbRequest' AND EntityKey = '{r1['id']}'")[0]
check("history kept", int(hist) >= 8, hist)
json.dump({"donor": d2["id"], "donation": n2["id"], "req": r1["id"], "ward": w["id"], "open": n3["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
