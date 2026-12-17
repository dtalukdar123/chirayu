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


# ---------- donors (change 069)
SIG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
qs = call("GET", "/api/bb/questions", token=tok)
check("questionnaire seeded with Hindi", len(qs) >= 35 and all(q.get("textHi") for q in qs), len(qs))
def donor(name, mob, gender="M", **kw):
    b = {"name": name, "gender": gender, "dob": "1990-05-01", "mobile": mob, "relationType": "SO" if gender == "M" else "DO", "relationName": "Father " + name,
         "address": "12 Main Road", "city": "Jaipur", "stateCode": "RJ", "pincode": "302017", "occupation": None, "donorType": "VOLUNTARY"}
    b.update(kw)
    return call("POST", "/api/bb/donors", b, tok)
def answers(gender, yes=None):
    yes = yes or {}
    return [{"code": q["code"], "yes": q["code"] in yes, "when": yes.get(q["code"])} for q in qs if q["appliesTo"] == "A" or gender == "F"]
CONSENT = {"consentRead": True, "consentTests": True, "consentResults": True, "consentTruthful": True, "consentLanguage": "hi", "signature": SIG}
def start(did, gender="M", yes=None, expect=200, **kw):
    b = dict(CONSENT, donorId=did, answers=answers(gender, yes)); b.update(kw)
    return call("POST", "/api/bb/donations", b, tok, expect=expect)
EXAM = {"weightKg": 70, "heightCm": 172, "hbGdl": 14.2, "hbMethod": "HEMOCUE", "bpSys": 120, "bpDia": 80, "pulse": 76, "tempC": 36.8, "generalOk": True, "armOk": True, "decision": "FIT", "bagType": "TRIPLE", "volumeMl": 350}
def exam(nid, expect=200, **kw):
    b = dict(EXAM); b.update(kw)
    return call("POST", f"/api/bb/donations/exam?id={nid}", b, tok, expect=expect)
now = datetime.datetime.utcnow()
def collect(nid, minutes=8, ml=350, expect=200, **kw):
    b = {"bagMake": "Terumo Penpol", "bagLot": "L2611", "bagExpiry": (datetime.date.today() + datetime.timedelta(days=300)).isoformat(), "anticoagulant": "CPD_SAGM", "segmentNo": "S1",
         "arm": "L", "start": (now - datetime.timedelta(minutes=minutes + 5)).isoformat() + "Z", "end": (now - datetime.timedelta(minutes=5)).isoformat() + "Z", "collectedMl": ml, "result": "COMPLETE"}
    b.update(kw)
    return call("POST", f"/api/bb/donations/collect?id={nid}", b, tok, expect=expect)
def donate(did, gender="M", bag="TRIPLE"):
    n = start(did, gender)
    n = exam(n["id"], bagType=bag)
    return collect(n["id"])

e = call("POST", "/api/bb/donors", {"name": "Half Form", "gender": "M", "dob": "1990-05-01", "mobile": "9800000009"}, tok, expect=400)
check("donor form needs relation, address, city", all(k in json.dumps(e) for k in ("relationName", "address", "city")), e)
call("POST", "/api/bb/donors", {"name": "Too Young", "gender": "M", "dob": "2015-01-01", "mobile": "9800000010", "relationType": "SO", "relationName": "x", "address": "x", "city": "x"}, tok, expect=400)
d1 = donor("Ravi Kumar CI", "9800000001", idType="AADHAAR", idNumber="2345 6789 0123", occupation=None)
check("donor number, ID last 4 only", d1["donorNo"].startswith("D") and d1["idLast4"] == "0123", d1)
check("ID number not kept", sql(f"SELECT COUNT(*) FROM bb.Donor WHERE DonorId = {d1['id']} AND IdLast4 = '0123'")[0] == "1")
call("POST", "/api/bb/donors", {"name": "Ravi Kumar CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000001", "relationType": "SO", "relationName": "x", "address": "x", "city": "x"}, tok, expect=409)

# questionnaire and consent
call("POST", "/api/bb/donations", dict(CONSENT, donorId=d1["id"], answers=answers("M")[:5]), tok, expect=400)          # not all answered
call("POST", "/api/bb/donations", dict(CONSENT, donorId=d1["id"], answers=answers("M"), signature=None), tok, expect=400)  # not signed
call("POST", "/api/bb/donations", dict(CONSENT, donorId=d1["id"], answers=answers("M"), consentTests=False), tok, expect=400)
old_tattoo = (datetime.date.today() - datetime.timedelta(days=500)).isoformat()
v1 = start(d1["id"], yes={"TATTOO": old_tattoo})
check("tattoo 500 days ago: not deferred", v1["status"] == "SCREENING", v1)
start(d1["id"], expect=409)    # one visit at a time
e = exam(v1["id"], hbGdl=11.8, expect=400)
check("Hb 11.8 cannot be fit", "hbGdl" in json.dumps(e), e)
call("POST", f"/api/bb/donations/collect?id={v1['id']}", {}, tok, expect=409)   # not examined
v1 = exam(v1["id"], hbGdl=11.8, decision="DEFER", deferReason="Low haemoglobin (11.8)", deferDays=90)
check("deferred by the doctor for 90 days", v1["status"] == "DEFERRED" and v1["deferType"] == "TEMP", v1)
dd = call("GET", f"/api/bb/donor?id={d1['id']}", token=tok)["donor"]
check("donor deferred, next eligible in 90 days", str(dd["deferredUntil"])[:10] == (datetime.date.today() + datetime.timedelta(days=90)).isoformat(), dd)
start(d1["id"], expect=409)

d5 = donor("Tattoo CI", "9800000005")
recent = (datetime.date.today() - datetime.timedelta(days=60)).isoformat()
v5 = start(d5["id"], yes={"TATTOO": recent, "ASPIRIN": None})
check("tattoo 60 days ago → deferred to tattoo + 365", v5["status"] == "DEFERRED" and str(v5["deferUntil"])[:10] == (datetime.date.today() + datetime.timedelta(days=305)).isoformat(), v5)
d6 = donor("Perm CI", "9800000006")
v6 = start(d6["id"], yes={"HIV": None})
check("HIV yes → permanent", v6["status"] == "DEFERRED" and v6["deferType"] == "PERM", v6)
d7 = donor("Female CI", "9800000007", "F")
start(d7["id"], "M", expect=400)    # women's questions not answered
v7 = start(d7["id"], "F", yes={"PERIOD": None})
check("period today → deferred today only, can come tomorrow", v7["status"] == "DEFERRED" and str(v7["deferUntil"])[:10] == today, v7)

# camp
camp = call("POST", "/api/bb/camps", {"name": "NSS camp (CI)", "campDate": today, "venue": "JECRC University", "city": "Jaipur", "targetUnits": 50, "organiser": "NSS", "startTime": "09:00", "endTime": "14:00"}, tok)
check("camp planned", camp["campNo"].startswith("C") and camp["status"] == "PLANNED", camp)
call("POST", "/api/bb/camps", {"name": "Bad", "campDate": today, "venue": "x", "startTime": "14:00", "endTime": "09:00"}, tok, expect=400)

d2 = donor("Suresh CI", "9800000002")
v2 = start(d2["id"], yes={"ASPIRIN": None}, campId=camp["id"])
check("aspirin → donation allowed, no platelets", v2["status"] == "SCREENING" and v2["noPlatelets"], v2)
q = call("GET", "/api/bb/donations?show=QUEUE", token=tok)
check("today's queue shows the donor waiting for the doctor", any(x["id"] == v2["id"] and x["status"] == "SCREENING" for x in q), q)
v2 = exam(v2["id"])
check("fit → bag number", v2["status"] == "FIT" and v2["bagNo"].startswith("B") and len(v2["bagNo"]) == 11, v2)
collect(v2["id"], bagLot=None, expect=400)
collect(v2["id"], ml=250, expect=400)                            # complete but under volume
n2 = collect(v2["id"])
check("collected with bag details", n2["status"] == "COLLECTED" and n2["bagLot"] == "L2611" and n2["collectedMl"] == 350, n2)
n2 = call("POST", f"/api/bb/donations/aftercare?id={n2['id']}", {"observedMinutes": 15, "refreshment": True, "certificateGiven": True, "reactionType": "VASOVAGAL", "reactionSeverity": "MILD", "reactionAt": "AFTER", "reactionCare": "Legs raised, fluids"}, tok)
check("after-care with donor reaction", n2["reactionType"] == "VASOVAGAL" and n2["aftercareAt"], n2)
sg = call("GET", f"/api/bb/donation/signature?id={n2['id']}", token=tok)
check("consent signature kept", sg["signature"] == SIG, sg)
camps = call("GET", "/api/bb/camps?show=UPCOMING", token=tok)
check("camp counts the donation", any(c["id"] == camp["id"] and c["collected"] == 1 and c["registered"] == 1 for c in camps), camps)
start(d2["id"], expect=409)        # gap of 90 days
dd2 = call("GET", f"/api/bb/donor?id={d2['id']}", token=tok)["donor"]
check("next eligible in 90 days", str(dd2["nextEligible"])[:10] == (datetime.date.today() + datetime.timedelta(days=90)).isoformat() and dd2["donations"] == 1, dd2)

call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}]}, tok, expect=400)   # not grouped yet
call("PUT", f"/api/bb/donors?id={d2['id']}", {"name": "Suresh CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000002", "bloodGroup": "OP", "relationType": "SO", "relationName": "Father Suresh CI", "address": "12 Main Road", "city": "Jaipur"}, tok)
call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}, {"code": "PC"}]}, tok, expect=400)   # aspirin: no platelets
s2 = call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok)
d8 = donor("Platelet CI", "9800000008")
v8 = exam(start(d8["id"])["id"])
call("PUT", f"/api/bb/donors?id={d8['id']}", {"name": "Platelet CI", "gender": "M", "dob": "1990-05-01", "mobile": "9800000008", "bloodGroup": "OP", "relationType": "SO", "relationName": "Father", "address": "x", "city": "Jaipur"}, tok)
n8 = collect(v8["id"])
s8 = call("POST", f"/api/bb/donations/separate?id={n8['id']}", {"parts": [{"code": "PC"}]}, tok)
check("3 units (2 + platelets) in quarantine before testing", all(u["status"] == "QUARANTINE" for u in s2["units"] + s8["units"]), s2["units"])
pc = s8["units"][0]
check("platelets expire in 5 days", 4.9 < (datetime.datetime.fromisoformat(pc["expiresAt"][:19]) - datetime.datetime.fromisoformat(pc["collectedAt"][:19])).days + 0.5 < 6, pc)
NR = {"hiv": "NR", "hbsag": "NR", "hcv": "NR", "syphilis": "NR", "malaria": "NR", "antibodyScreen": "NEG"}
t2 = call("POST", f"/api/bb/donations/test?id={n2['id']}", dict(NR, bloodGroup="OP"), tok)
call("POST", f"/api/bb/donations/test?id={n8['id']}", dict(NR, bloodGroup="OP"), tok)
check("tested non-reactive → units available", all(u["status"] == "AVAILABLE" for u in t2["units"]) and t2["status"] == "SEPARATED", t2["units"])
t2["units"].append(pc)
slow = donor("Slow CI", "9800000011")
vs = collect(exam(start(slow["id"])["id"])["id"], minutes=15)
check("bleeding 15 min → no platelets", vs["noPlatelets"], vs)
low = donor("Low CI", "9800000012")
vl = collect(exam(start(low["id"])["id"])["id"], ml=250, result="LOW")
call("POST", f"/api/bb/donations/test?id={vl['id']}", dict(NR, bloodGroup="AP"), tok)
call("POST", f"/api/bb/donations/separate?id={vl['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok, expect=400)   # low volume: red cells only
stp = donor("Stopped CI", "9800000013")
vx = collect(exam(start(stp["id"])["id"])["id"], ml=80, result="STOPPED", expect=400)       # needs a note
vx = call("POST", f"/api/bb/donations/collect?id={int(sql(f'SELECT DonationId FROM bb.Donation WHERE DonorId = {stp[chr(105)+chr(100)]}')[0])}",
          {"bagMake": "Terumo", "bagLot": "L1", "bagExpiry": "2030-01-01", "anticoagulant": "CPD_SAGM", "arm": "R", "start": (now - datetime.timedelta(minutes=9)).isoformat() + "Z",
           "end": (now - datetime.timedelta(minutes=5)).isoformat() + "Z", "collectedMl": 80, "result": "STOPPED", "note": "Donor felt faint"}, tok)
check("stopped collection → bag discarded", vx["status"] == "DISCARDED" and "faint" in vx["discardReason"], vx)

d3 = donor("Meena CI", "9800000003", "F")
n3 = donate(d3["id"], "F", "DOUBLE")
call("POST", f"/api/bb/donations/test?id={n3['id']}", dict(NR, bloodGroup="AN"), tok)
s3 = call("POST", f"/api/bb/donations/separate?id={n3['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok)
check("tested first → units available at once", all(u["status"] == "AVAILABLE" and u["bloodGroup"] == "AN" for u in s3["units"]), s3["units"])

d4 = donor("Reactive CI", "9800000004", bloodGroup="BP")
n4 = donate(d4["id"])
call("POST", f"/api/bb/donations/separate?id={n4['id']}", {"parts": [{"code": "PRBC"}]}, tok)
t4 = call("POST", f"/api/bb/donations/test?id={n4['id']}", dict(NR, bloodGroup="BP", hbsag="R"), tok)
check("reactive → bag and units discarded", t4["status"] == "DISCARDED" and "HBsAg" in t4["discardReason"] and all(u["status"] == "DISCARDED" for u in t4["units"]), t4)
dd = call("GET", f"/api/bb/donor?id={d4['id']}", token=tok)["donor"]
check("reactive donor deferred permanently", str(dd["deferredUntil"]).startswith("9999"), dd)

nq = call("POST", "/api/bb/questions?code=COVIDPOS", {"category": "ILLNESS", "text": "COVID-19 in the last 14 days?", "deferType": "TEMP", "deferDays": 14, "askWhen": True, "sortOrder": 285}, tok)
check("question added", nq["code"] == "COVIDPOS", nq)
call("POST", "/api/bb/questions?code=COVIDPOS", {"text": "x"}, tok, expect=400)
uq = call("PUT", "/api/bb/questions?code=TATTOO", {"category": "PROCEDURE", "text": "Tattoo or piercing in the last 12 months?", "deferType": "TEMP", "deferDays": 365, "askWhen": True, "sortOrder": 340, "active": True}, tok)
check("question changed", uq["text"].startswith("Tattoo or piercing"), uq)
qs = call("GET", "/api/bb/questions", token=tok)

stock = call("GET", "/api/bb/stock", token=tok)
op = [x for x in stock if x["bloodGroup"] == "OP" and x["componentCode"] == "PRBC"]
check("stock: O+ PRBC 2 available", op and op[0]["available"] == 1, stock)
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
fresh = donor("Anita Sharma", "9800000020", "F", occupation=None, organisation="JECRC University")
exm = donor("Rahul Verma", "9800000021")
vex = start(exm["id"], yes={"THYROIDBP": None})
json.dump({"donor": d2["id"], "donation": n2["id"], "visit": v8["id"], "camp": camp["id"], "fresh": fresh["id"], "exam": exm["id"], "d8": d8["id"], "req": r1["id"], "ward": w["id"], "open": n3["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
