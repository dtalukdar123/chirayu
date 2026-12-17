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
                "shelfLifeDays": 42 if code == "PRBC" else 365, "storage": "cold", "defaultMl": 250 if code == "PRBC" else 200, "serviceCode": s["code"], "active": True, "maxHours": None if code == "PRBC" else 8}, tok)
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


# ---------- lab (change 070)
GRP = {"OP": dict(antiA="0", antiB="0", antiD="4+", aCells="4+", bCells="4+", oCells="0"),
       "AP": dict(antiA="4+", antiB="0", antiD="3+", aCells="0", bCells="4+", oCells="0"),
       "AN": dict(antiA="4+", antiB="0", antiD="0", aCells="0", bCells="4+", oCells="0", weakD="NEG"),
       "BP": dict(antiA="0", antiB="4+", antiD="4+", aCells="4+", bCells="0", oCells="0")}
def group(nid, g, ab="NEG", expect=200, **kw):
    b = dict(GRP[g], antibodyScreen=ab, method="TUBE"); b.update(kw)
    return call("POST", f"/api/bb/donations/group?id={nid}", b, tok, expect=expect)
KIT = {"method": "ELISA", "kitName": "ErbaLisa", "kitLot": "E2611", "kitExpiry": (datetime.date.today() + datetime.timedelta(days=200)).isoformat()}
MK = ["HIV", "HBSAG", "HCV", "SYPHILIS", "MALARIA"]
def tti(nid, res=None, markers=MK, expect=200, **kw):
    res = res or {}
    return call("POST", f"/api/bb/donations/tti?id={nid}", {"tests": [dict(KIT, marker=m, result=res.get(m, "NR"), **kw) for m in markers]}, tok, expect=expect)
def release(nid, expect=200):
    return call("POST", f"/api/bb/donations/release?id={nid}", {}, tok, expect=expect)

call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}]}, tok, expect=400)   # not grouped yet
e = group(n2["id"], "OP", antiA="4+", expect=400)
check("forward A / reverse O → discrepancy", "Discrepancy" in json.dumps(e), e)
group(n2["id"], "AN", weakD=None, expect=400)                                                       # D-negative needs weak D
g2 = group(n2["id"], "OP")
check("grouped O+ from forward and reverse", g2["bloodGroup"] == "OP" and g2["groupedAt"] and g2["antiD"] == "4+", g2)
call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}, {"code": "PC"}]}, tok, expect=400)   # aspirin: no platelets
s2 = call("POST", f"/api/bb/donations/separate?id={n2['id']}", {"parts": [{"code": "PRBC", "location": "Refrigerator 1, shelf 2"}, {"code": "FFP", "location": "Freezer 1"}]}, tok)
check("units made in quarantine with location", all(u["status"] == "QUARANTINE" for u in s2["units"]) and s2["units"][0]["location"] == "Refrigerator 1, shelf 2", s2["units"])
release(n2["id"], expect=409)                                                                       # TTI not done
tti(n2["id"], kitExpiry="2020-01-01", markers=["HIV"], expect=400)                                  # expired kit
t2 = tti(n2["id"])
check("TTI complete, units still in quarantine", t2["testedAt"] and all(u["status"] == "QUARANTINE" for u in t2["units"]) and len(t2["tti"]) == 5, t2)
check("kit in use remembered", any(k["marker"] == "HIV" and k["kitLot"] == "E2611" for k in call("GET", "/api/bb/kits", token=tok)))
tti(n2["id"], markers=["HIV"], expect=409)
t2 = release(n2["id"])
check("released by the medical officer → available", all(u["status"] == "AVAILABLE" and u["releasedAt"] for u in t2["units"]) and t2["releasedAt"], t2["units"])

d8 = donor("Platelet CI", "9800000008")
n8 = collect(exam(start(d8["id"])["id"])["id"])
group(n8["id"], "AP", antiD="0", weakD="POS")
n8 = call("GET", f"/api/bb/donation?id={n8['id']}", token=tok)
check("weak D positive → labelled D positive", n8["bloodGroup"] == "AP", n8)
s8 = call("POST", f"/api/bb/donations/separate?id={n8['id']}", {"parts": [{"code": "PC", "location": "Agitator 1"}]}, tok)
pc = s8["units"][0]
check("platelets expire in 5 days", 4.9 < (datetime.datetime.fromisoformat(pc["expiresAt"][:19]) - datetime.datetime.fromisoformat(pc["collectedAt"][:19])).days + 0.5 < 6, pc)
tti(n8["id"], {"HBSAG": "R"})
n8 = call("GET", f"/api/bb/donation?id={n8['id']}", token=tok)
check("initially reactive HBsAg → not concluded, repeat needed", n8.get("testedAt") is None and n8.get("hbsag") is None, n8)
tti(n8["id"], markers=["HBSAG"])
n8 = call("GET", f"/api/bb/donation?id={n8['id']}", token=tok)
check("one repeat done → still open", n8.get("testedAt") is None, n8)
n8 = tti(n8["id"], markers=["HBSAG"])
check("both repeats non-reactive → final non-reactive", n8["testedAt"] and n8["hbsag"] == "NR" and n8["status"] != "DISCARDED" and len(n8["tti"]) == 7, n8)
n8 = release(n8["id"])
pc = n8["units"][0]

late = donor("Late CI", "9800000014")
vlt = exam(start(late["id"])["id"])
lt = collect(vlt["id"], start=(now - datetime.timedelta(hours=10)).isoformat() + "Z", end=(now - datetime.timedelta(hours=9, minutes=52)).isoformat() + "Z")
group(lt["id"], "OP")
e = call("POST", f"/api/bb/donations/separate?id={lt['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok, expect=400)
check("FFP refused 10 hours after collection", "within 8 hours" in json.dumps(e), e)
call("POST", f"/api/bb/donations/separate?id={lt['id']}", {"parts": [{"code": "PRBC"}]}, tok)

slow = donor("Slow CI", "9800000011")
vs = collect(exam(start(slow["id"])["id"])["id"], minutes=15)
check("bleeding 15 min → no platelets", vs["noPlatelets"], vs)
low = donor("Low CI", "9800000012")
vl = collect(exam(start(low["id"])["id"])["id"], ml=250, result="LOW")
e = group(vl["id"], "AP", aCells="4+", expect=400)
call("POST", f"/api/bb/donations/group?id={vl['id']}", dict(GRP["AP"], aCells="4+", antibodyScreen="NEG", resolveGroup="AP"), tok, expect=400)   # needs a note
rv = call("POST", f"/api/bb/donations/group?id={vl['id']}", dict(GRP["AP"], aCells="4+", antibodyScreen="NEG", resolveGroup="AP", note="Cold agglutinin; repeated at 37 °C"), tok)
check("discrepancy resolved by the medical officer", rv["bloodGroup"] == "AP" and rv["groupResolvedBy"], rv)
call("POST", f"/api/bb/donations/separate?id={vl['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok, expect=400)   # low volume: red cells only
stp = donor("Stopped CI", "9800000013")
vx = collect(exam(start(stp["id"])["id"])["id"], ml=80, result="STOPPED", expect=400)       # needs a note
vx = call("POST", f"/api/bb/donations/collect?id={int(sql(f'SELECT DonationId FROM bb.Donation WHERE DonorId = {stp[chr(105)+chr(100)]}')[0])}",
          {"bagMake": "Terumo", "bagLot": "L1", "bagExpiry": "2030-01-01", "anticoagulant": "CPD_SAGM", "arm": "R", "start": (now - datetime.timedelta(minutes=9)).isoformat() + "Z",
           "end": (now - datetime.timedelta(minutes=5)).isoformat() + "Z", "collectedMl": 80, "result": "STOPPED", "note": "Donor felt faint"}, tok)
check("stopped collection → bag discarded", vx["status"] == "DISCARDED" and "faint" in vx["discardReason"], vx)

d3 = donor("Meena CI", "9800000003", "F")
n3 = donate(d3["id"], "F", "DOUBLE")
group(n3["id"], "AN", ab="POS")
tti(n3["id"])
s3 = call("POST", f"/api/bb/donations/separate?id={n3['id']}", {"parts": [{"code": "PRBC"}, {"code": "FFP"}]}, tok)
s3 = release(n3["id"])
check("antibody screen positive → red cells released, plasma discarded",
      [u["status"] for u in s3["units"] if u["componentCode"] == "PRBC"] == ["AVAILABLE"] and [u["status"] for u in s3["units"] if u["componentCode"] == "FFP"] == ["DISCARDED"], s3["units"])
t2["units"].append(pc)

d4 = donor("Reactive CI", "9800000004", bloodGroup="BP")
n4 = donate(d4["id"])
group(n4["id"], "BP")
call("POST", f"/api/bb/donations/separate?id={n4['id']}", {"parts": [{"code": "PRBC"}]}, tok)
tti(n4["id"], {"HBSAG": "R"})
call("POST", f"/api/bb/donations/notify?id={n4['id']}", {"status": "INFORMED", "method": "CALL"}, tok, expect=409)   # not reactive yet
tti(n4["id"], {"HBSAG": "R"}, markers=["HBSAG"])
t4 = tti(n4["id"], {"HBSAG": "NR"}, markers=["HBSAG"])
check("repeat reactive → bag and units discarded", t4["status"] == "DISCARDED" and "HBsAg" in t4["discardReason"] and all(u["status"] == "DISCARDED" for u in t4["units"]) and t4["notifyStatus"] == "PENDING", t4)
dd = call("GET", f"/api/bb/donor?id={d4['id']}", token=tok)["donor"]
check("reactive donor deferred permanently", str(dd["deferredUntil"]).startswith("9999"), dd)
inf = call("GET", "/api/bb/donations?show=INFORM", token=tok)
check("donor on the list to inform", any(x["id"] == n4["id"] for x in inf), inf)
call("POST", f"/api/bb/donations/notify?id={n4['id']}", {"status": "REFERRED", "method": "CALL"}, tok, expect=400)   # where to
nt = call("POST", f"/api/bb/donations/notify?id={n4['id']}", {"status": "REFERRED", "method": "CALL", "referredTo": "Physician, SMS Hospital"}, tok)
check("donor informed and referred", nt["notifyStatus"] == "REFERRED" and nt["notifiedAt"], nt)

# QC
prbc = [u for u in t2["units"] if u["componentCode"] == "PRBC"][0]
qc = call("POST", f"/api/bb/units/qc?id={prbc['id']}", {"values": [{"parameter": "HCT", "value": 62}, {"parameter": "VOLUME", "value": 400}]}, tok)
check("QC: Hct pass, volume fail", {q["parameter"]: q["pass"] for q in qc} == {"HCT": True, "VOLUME": False}, qc)
call("POST", f"/api/bb/units/qc?id={prbc['id']}", {"values": [{"parameter": "PLT", "value": 5}]}, tok, expect=400)
lu = [u for u in call("GET", f"/api/bb/donation?id={lt['id']}", token=tok)["units"]][0]
call("POST", f"/api/bb/units/qc?id={lu['id']}", {"values": [{"parameter": "HCT", "value": 58}], "usedUp": True}, tok)
check("unit used up for QC is discarded", sql(f"SELECT Status FROM bb.Unit WHERE UnitId = {lu['id']}")[0] == "DISCARDED")
mq = call("GET", f"/api/bb/qc?year={datetime.date.today().year}&month={datetime.date.today().month}", token=tok)
pr = [s for s in mq["summary"] if s["componentCode"] == "PRBC"]
check("monthly QC summary", pr and pr[0]["checkedUnits"] == 2 and pr[0]["passedUnits"] == 1, mq["summary"])
mv = call("POST", f"/api/bb/units/move?id={prbc['id']}", {"text": "Refrigerator 2, shelf 1"}, tok)
check("unit moved", mv["location"] == "Refrigerator 2, shelf 1", mv)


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


# ---------- patients (change 071)
PG = {"AP": dict(antiA="4+", antiB="0", antiD="3+", aCells="0", bCells="4+"), "OP": dict(antiA="0", antiB="0", antiD="4+", aCells="4+", bCells="4+"),
      "BP": dict(antiA="0", antiB="4+", antiD="4+", aCells="4+", bCells="0")}
OKCHK = {"labelled": True, "matchesForm": True, "notHaemolysed": True, "within72h": True}
ISSUE = {"issuedToRole": "Staff nurse, Ward 3", "chkVisual": True, "chkLabel": True, "chkExpiry": True, "chkPatient": True, "chkCold": True}
def receive(rid, expect=200): return call("POST", f"/api/bb/requests/receive?id={rid}", dict(OKCHK, accept=True), tok, expect=expect)
def pgroup(rid, g, ab="NEG", expect=200, **kw):
    b = dict(PG[g], antibodyScreen=ab, confirm=True); b.update(kw)
    return call("POST", f"/api/bb/requests/group?id={rid}", b, tok, expect=expect)
def xm(rid, unit, isr="0", ahg="0", method="TUBE", expect=200):
    return call("POST", f"/api/bb/requests/crossmatch?id={rid}", {"unitId": unit, "method": method, "isResult": isr if method == "TUBE" else None, "ahgResult": ahg}, tok, expect=expect)
def issue(rid, ids, expect=200, **kw):
    b = dict(ISSUE, crossMatchIds=ids, issuedTo="Sister Anita"); b.update(kw)
    return call("POST", f"/api/bb/requests/issue?id={rid}", b, tok, expect=expect)
V = {"tempC": 36.9, "pulse": 82, "bpSys": 122, "bpDia": 78, "rr": 18, "spo2": 98}

# OP bill → request: every step before issue
b = call("POST", "/api/billing/bills", {"uhid": uhid, "lines": [{"serviceId": svc["PRBC"]["id"], "qty": 2}], "payments": [{"mode": "CASH", "amount": 2900}]}, tok)
rq = [r for r in call("GET", "/api/bb/requests", token=tok) if r.get("billId") == b["id"]]
check("OP bill → request for 2 PRBC", len(rq) == 1 and rq[0]["units"] == 2 and rq[0]["componentCode"] == "PRBC" and rq[0]["status"] == "REQUESTED", rq)
r1 = rq[0]
u_op = [u for u in t2["units"] if u["componentCode"] == "PRBC"][0]
u_an = [u for u in s3["units"] if u["componentCode"] == "PRBC"][0]
u_ffp = [u for u in t2["units"] if u["componentCode"] == "FFP"][0]
xm(r1["id"], u_op["id"], expect=409)                                         # no sample yet
pgroup(r1["id"], "AP", expect=409)                                           # sample not accepted
call("POST", f"/api/bb/requests/receive?id={r1['id']}", dict(OKCHK, accept=True, notHaemolysed=False), tok, expect=400)
rj = call("POST", f"/api/bb/requests/receive?id={r1['id']}", {"accept": False, "reason": "Haemolysed"}, tok)
check("sample rejected with reason", rj["sampleStatus"] == "REJECTED" and rj["sampleRejectReason"] == "Haemolysed", rj)
receive(r1["id"])
pgroup(r1["id"], "AP", antiB="2+", expect=400)                               # forward AB, reverse A: discrepancy
pgroup(r1["id"], "AP", ab="POS", expect=400)                                 # positive screen needs the antibody named
g = pgroup(r1["id"], "AP")
check("grouped forward and reverse → A+", g["status"] == "SAMPLE" and g["patientGroup"] == "AP" and g["antiA"] == "4+" and g["bCells"] == "4+", g)
cand = call("GET", f"/api/bb/request/units?id={r1['id']}", token=tok)
ids = [u["id"] for u in cand]
check("candidates: O+, A−, O− PRBC; no FFP", u_op["id"] in ids and u_an["id"] in ids and out["id"] in ids and u_ffp["id"] not in ids, [(u["unitNo"], u["bloodGroup"]) for u in cand])
xm(r1["id"], u_ffp["id"], expect=400)
xm(r1["id"], u_op["id"], isr=None, expect=400)                               # every phase
x1 = xm(r1["id"], u_op["id"])
x1 = xm(r1["id"], out["id"], ahg="1+")
check("AHG 1+ → incompatible, unit stays in stock", any(x["unitId"] == out["id"] and x["status"] == "REJECTED" and x["result"] == "INCOMPATIBLE" for x in x1["crossMatches"])
      and sql(f"SELECT Status FROM bb.Unit WHERE UnitId = {out['id']}")[0] == "AVAILABLE", x1["crossMatches"])
x1 = xm(r1["id"], u_an["id"], method="GEL")
check("2 reserved (tube and gel)", x1["reserved"] == 2, x1["crossMatches"])
xm(r1["id"], out["id"], expect=409)                                          # 2 already
res = [x["id"] for x in x1["crossMatches"] if x["status"] == "RESERVED"]
issue(r1["id"], res, chkCold=False, expect=400)                               # every check
issue(r1["id"], res, issuedToRole=None, expect=400)
iss = issue(r1["id"], res)
check("issued after every check → request ISSUED", iss["status"] == "ISSUED" and iss["issued"] == 2 and all(x["chkVisual"] for x in iss["crossMatches"] if x["id"] in res), iss)
call("PUT", f"/api/billing/bills/cancel?id={b['id']}", {"reason": "CI test"}, tok, expect=409)
xa, xb = res
rt = call("POST", f"/api/bb/crossmatch/return?id={xa}", {"text": "Not needed", "toStock": True}, tok)
check("returned to stock → request open again", rt["status"] == "SAMPLE" and rt["issued"] == 1, rt)
check("unit back available", sql(f"SELECT Status FROM bb.Unit WHERE UnitId = {u_op['id']}")[0] == "AVAILABLE")
call("POST", f"/api/bb/crossmatch/transfused?id={xb}", None, tok)
rx = call("POST", f"/api/bb/crossmatch/reaction?id={xb}", {"symptoms": ["FEVER", "CHILLS"], "vitals": dict(V, tempC=38.6), "onsetMinutes": 40, "stopped": False, "actionTaken": "Paracetamol given; observed"}, tok)
check("reaction reported", len(rx["reactions"]) == 1 and rx["reactions"][0]["symptoms"] == "FEVER,CHILLS", rx)
reac = rx["reactions"][0]
call("POST", f"/api/bb/crossmatch/reaction?id={xb}", {"symptoms": [], "vitals": V, "actionTaken": "x"}, tok, expect=400)
open_r = call("GET", "/api/bb/reactions?show=OPEN", token=tok)
check("reaction open for investigation", any(e["id"] == reac["id"] for e in open_r), open_r)
call("POST", f"/api/bb/reactions/investigate?id={reac['id']}", {"postGroup": "AP", "postDat": "NEG", "close": True}, tok, expect=400)
ci = call("POST", f"/api/bb/reactions/investigate?id={reac['id']}", {"postGroup": "AP", "postDat": "NEG", "repeatXm": "COMPATIBLE", "bagCulture": "STERILE", "reactionType": "FEBRILE",
          "severity": "MILD", "imputability": "PROBABLE", "outcome": "RECOVERED", "hvpiReported": True, "hvpiRef": "HV-2026-118", "hvpiDate": today, "close": True}, tok)
check("investigated, classified and closed", ci["reactions"][0]["closedAt"] and ci["reactions"][0]["reactionType"] == "FEBRILE", ci["reactions"])
pt = call("GET", f"/api/bb/patient?uhid={uhid}", token=tok)
check("patient's transfusions for the doctor", any(r["id"] == r1["id"] and r["crossMatches"] for r in pt), pt)
cl = call("POST", f"/api/bb/requests/close?id={r1['id']}", {"text": "One unit enough"}, tok)
check("closed", cl["status"] == "CLOSED", cl)
# the same patient again: a different group is a possible wrong-blood-in-tube
r3 = call("POST", "/api/bb/requests", {"uhid": uhid, "componentCode": "FFP", "units": 1}, tok)
receive(r3["id"])
e = pgroup(r3["id"], "BP", expect=400)
check("group different from the earlier one → blocked", "wrong blood" in json.dumps(e), e)
pgroup(r3["id"], "AP")
c3 = call("GET", f"/api/bb/request/units?id={r3['id']}", token=tok)
check("A+ patient: O FFP not offered (plasma rule)", all(u["bloodGroup"] in ("AP", "AN", "ABP", "ABN") for u in c3), [(u["unitNo"], u["bloodGroup"]) for u in c3])
call("POST", f"/api/bb/requests/close?id={r3['id']}", {"text": "Not needed"}, tok)

# ---------- in-patient requisition from the ward
aid = admit(uhid2, beds[1], 3000)
REQ = {"admissionId": aid, "diagnosis": "Upper GI bleed", "indicationCode": "BLEEDING", "hbGdl": 6.8, "platelets": 180, "priority": "URGENT", "pregnancies": 0,
       "prevTransfusion": False, "prevReaction": False, "consentTaken": True, "special": "Leucodepleted",
       "lines": [{"componentCode": "PRBC", "units": 1}, {"componentCode": "FFP", "units": 1}]}
e = call("POST", "/api/nursing/blood/requisition", dict(REQ, consentTaken=False), tok, expect=400)
check("requisition needs the transfusion consent", "consentTaken" in json.dumps(e), e)
call("POST", "/api/nursing/blood/requisition", dict(REQ, prevReaction=True), tok, expect=400)
rqn = call("POST", "/api/nursing/blood/requisition", REQ, tok)
check("requisition → number", rqn["requisitionNo"].startswith("RQ") and rqn["components"] == 2, rqn)
wl = call("GET", f"/api/nursing/blood?admissionId={aid}", token=tok)
check("ward sees 2 requests with the requisition", len(wl) == 2 and all(r["requisitionNo"] == rqn["requisitionNo"] and r["diagnosis"] == "Upper GI bleed" and r["priority"] == "URGENT" for r in wl), wl)
check("charged as ward orders", sql(f"SELECT COUNT(*) FROM nur.[Order] WHERE AdmissionId = {aid} AND GroupCode = 'BLOOD'")[0] == "2")
wp = [r for r in wl if r["componentCode"] == "PRBC"][0]; wf = [r for r in wl if r["componentCode"] == "FFP"][0]
call("POST", f"/api/nursing/blood/sample?id={wp['id']}", {"twoIdentifiers": False}, tok, expect=400)
call("POST", f"/api/nursing/blood/sample?id={wp['id']}", {"twoIdentifiers": True}, tok)
check("one sample for the whole requisition", sql(f"SELECT COUNT(*) FROM bb.Request WHERE RequisitionNo = '{rqn['requisitionNo']}' AND SampleStatus = 'COLLECTED'")[0] == "2")
receive(wp["id"])
pgroup(wp["id"], "OP")
check("grouping applies to the whole requisition", sql(f"SELECT COUNT(*) FROM bb.Request WHERE RequisitionNo = '{rqn['requisitionNo']}' AND PatientGroup = 'OP' AND Status = 'SAMPLE'")[0] == "2")
wx = xm(wp["id"], u_op["id"])
wi = issue(wp["id"], [x["id"] for x in wx["crossMatches"] if x["status"] == "RESERVED"])
check("ward PRBC issued → ward order done", wi["status"] == "ISSUED" and sql(f"SELECT Status FROM nur.[Order] WHERE OrderId = {wi['nurOrderId']}")[0] == "DONE", wi)
xid = [x["id"] for x in wi["crossMatches"] if x["status"] == "ISSUED"][0]
call("POST", f"/api/nursing/blood/start?id={xid}", {"vitals": V}, tok, expect=409)                       # bedside check first
call("POST", f"/api/nursing/blood/bedside?id={xid}", {"secondCheckBy": "Sister Rekha", "patientId": True, "unitMatches": True, "groupMatches": True, "expiry": True, "bagIntact": False}, tok, expect=400)
call("POST", f"/api/nursing/blood/bedside?id={xid}", {"secondCheckBy": "admin", "patientId": True, "unitMatches": True, "groupMatches": True, "expiry": True, "bagIntact": True}, tok, expect=400)
call("POST", f"/api/nursing/blood/bedside?id={xid}", {"secondCheckBy": "Sister Rekha", "patientId": True, "unitMatches": True, "groupMatches": True, "expiry": True, "bagIntact": True}, tok)
call("POST", f"/api/nursing/blood/start?id={xid}", {"vitals": {"tempC": 36.9}}, tok, expect=400)
call("POST", f"/api/nursing/blood/start?id={xid}", {"vitals": V}, tok)
call("POST", f"/api/nursing/blood/end?id={xid}", {"volumeGivenMl": 280, "vitals": V, "at": (datetime.datetime.utcnow() + datetime.timedelta(minutes=1)).isoformat() + "Z"}, tok, expect=409)   # 15-minute check first
call("POST", f"/api/nursing/blood/observe?id={xid}", {"phase": "15MIN", "vitals": dict(V, pulse=86)}, tok)
call("POST", f"/api/nursing/blood/observe?id={xid}", {"phase": "HOURLY", "vitals": dict(V, pulse=84)}, tok)
we = call("POST", f"/api/nursing/blood/end?id={xid}", {"volumeGivenMl": 280, "vitals": V, "at": (datetime.datetime.utcnow() + datetime.timedelta(minutes=1)).isoformat() + "Z"}, tok)
wxx = [x for x in we["crossMatches"] if x["id"] == xid][0]
check("transfusion recorded: bedside, vitals before/15 min/hourly/end, volume", wxx["status"] == "TRANSFUSED" and wxx["volumeGivenMl"] == 280 and wxx["bedsideBy2"] == "Sister Rekha"
      and len(json.loads(wxx["vitals"])) == 4, wxx)
check("unit transfused", sql(f"SELECT Status FROM bb.Unit WHERE UnitId = {u_op['id']}")[0] == "TRANSFUSED")
fx = xm(wf["id"], u_ffp["id"], method="GEL")
fi = issue(wf["id"], [x["id"] for x in fx["crossMatches"] if x["status"] == "RESERVED"])
fxid = [x["id"] for x in fi["crossMatches"] if x["status"] == "ISSUED"][0]
call("POST", f"/api/nursing/blood/bedside?id={fxid}", {"secondCheckBy": "Sister Rekha", "patientId": True, "unitMatches": True, "groupMatches": True, "expiry": True, "bagIntact": True}, tok)
call("POST", f"/api/nursing/blood/start?id={fxid}", {"vitals": V}, tok)
wr = call("POST", f"/api/nursing/blood/reaction?id={fxid}", {"symptoms": ["RASH", "ITCHING", "BREATHLESS"], "vitals": dict(V, pulse=118, bpSys=92), "onsetMinutes": 10, "stopped": True,
          "volumeGivenMl": 40, "actionTaken": "Stopped, NS running, Dr informed, hydrocortisone and pheniramine given; bag sent"}, tok)
fxx = [x for x in wr["crossMatches"] if x["id"] == fxid][0]
check("ward reaction: transfusion stopped, reported", fxx["stoppedEarly"] and fxx["status"] == "TRANSFUSED" and len(wr["reactions"]) == 1, fxx)
call("POST", f"/api/bb/reactions/investigate?id={wr['reactions'][0]['id']}", {"postGroup": "OP", "postDat": "NEG", "bagCulture": "PENDING", "note": "Allergic picture"}, tok)
# emergency requisition: universal unit without cross-match, no sample yet
erq = call("POST", "/api/nursing/blood/requisition", dict(REQ, priority="EMERGENCY", lines=[{"componentCode": "PRBC", "units": 1}]), tok)
w = [r for r in call("GET", f"/api/nursing/blood?admissionId={aid}", token=tok) if r["requisitionNo"] == erq["requisitionNo"]][0]
check("emergency request", w["priority"] == "EMERGENCY" and w["status"] == "REQUESTED", w)
call("POST", f"/api/bb/requests/crossmatch?id={w['id']}", {"unitId": u_an["id"], "emergency": True}, tok, expect=409)      # A− not universal (issued already)
ex = call("POST", f"/api/bb/requests/crossmatch?id={w['id']}", {"unitId": out["id"], "emergency": True}, tok)
ei = issue(w["id"], [x["id"] for x in ex["crossMatches"] if x["status"] == "RESERVED"])
check("emergency issued without a sample", ei["status"] == "ISSUED" and ei["crossMatches"][0]["result"] == "EMERGENCY", ei)
crq = call("POST", "/api/nursing/blood/requisition", dict(REQ, lines=[{"componentCode": "FFP", "units": 2}]), tok)
cr = [r for r in call("GET", f"/api/nursing/blood?admissionId={aid}", token=tok) if r["requisitionNo"] == crq["requisitionNo"]][0]
call("POST", f"/api/nursing/orders/cancel?id={cr['nurOrderId']}", {"text": "not needed"}, tok)
check("ward cancel → request cancelled", sql(f"SELECT Status FROM bb.Request WHERE RequestId = {cr['id']}")[0] == "CANCELLED")

u9 = call("POST", f"/api/bb/units/discard?id={pc['id']}", {"text": "Leaking bag"}, tok)
check("unit discarded", u9["status"] == "DISCARDED", u9)
cnt = call("GET", "/api/bb/counts", token=tok)
print("counts", cnt)
hist = sql(f"SELECT COUNT(*) FROM audit.ChangeLog WHERE EntityName = 'BbRequest' AND EntityKey = '{r1['id']}'")[0]
check("history kept", int(hist) >= 10, hist)
fresh = donor("Anita Sharma", "9800000020", "F", occupation=None, organisation="JECRC University")
exm = donor("Rahul Verma", "9800000021")
vex = start(exm["id"], yes={"THYROIDBP": None})


# ---------- support (change 072): equipment and temperature
D = lambda n: (datetime.date.today() + datetime.timedelta(days=n)).isoformat()
call("POST", "/api/bb/equipment", {"code": "X1", "name": "x", "kind": "REFRIGERATOR", "minTemp": 2}, tok, expect=400)          # both limits
call("POST", "/api/bb/equipment", {"code": "X1", "name": "x", "kind": "REFRIGERATOR", "logHours": 4}, tok, expect=400)         # log needs a range
fr = call("POST", "/api/bb/equipment", {"code": "BBR-01", "name": "Blood bank refrigerator 1", "kind": "REFRIGERATOR", "minTemp": 2, "maxTemp": 6, "logHours": 4,
                                        "location": "Component room", "serialNo": "SN123", "calibrationDue": D(-1)}, tok)
check("refrigerator added, reading due, calibration overdue", fr["logDue"] and fr["calibrationOverdue"] and fr["status"] == "ACTIVE", fr)
call("POST", "/api/bb/equipment", {"code": "BBR-01", "name": "dup", "kind": "REFRIGERATOR"}, tok, expect=400)
dfz = call("POST", "/api/bb/equipment", {"code": "DF-01", "name": "Deep freezer 1", "kind": "DEEP_FREEZER", "minTemp": -80, "maxTemp": -30, "logHours": 4}, tok)
cen = call("POST", "/api/bb/equipment", {"code": "CEN-01", "name": "Refrigerated centrifuge", "kind": "CENTRIFUGE"}, tok)
call("POST", f"/api/bb/equipment/temp?id={cen['id']}", {"tempC": 4}, tok, expect=409)                                           # no range set
t1 = call("POST", f"/api/bb/equipment/temp?id={fr['id']}", {"tempC": 4.2}, tok)
check("reading in range clears 'due'", not t1["logDue"] and not t1["lastOut"] and float(t1["lastTemp"]) == 4.2, t1)
e = call("POST", f"/api/bb/equipment/temp?id={fr['id']}", {"tempC": 8.5}, tok, expect=400)
check("out of range needs the action", "action" in json.dumps(e), e)
t2 = call("POST", f"/api/bb/equipment/temp?id={fr['id']}", {"tempC": 8.5, "action": "Door left open; closed, units checked"}, tok)
check("out-of-range reading kept", t2["lastOut"] and t2["outToday"] == 1, t2)
call("POST", f"/api/bb/equipment/temp?id={dfz['id']}", {"tempC": -35}, tok)
call("POST", f"/api/bb/equipment/temp?id={fr['id']}", {"tempC": 4, "readAt": (datetime.datetime.utcnow() + datetime.timedelta(hours=2)).isoformat() + "Z"}, tok, expect=400)
call("POST", f"/api/bb/equipment/temp?id={fr['id']}", {"tempC": 4.8}, tok)
bd = call("POST", f"/api/bb/equipment/event?id={cen['id']}", {"kind": "BREAKDOWN", "note": "Rotor imbalance alarm"}, tok)
check("breakdown → out of order", bd["status"] == "DOWN", bd)
rp = call("POST", f"/api/bb/equipment/event?id={cen['id']}", {"kind": "REPAIR", "note": "Rotor replaced", "doneBy": "Remi service"}, tok)
check("repair → in use", rp["status"] == "ACTIVE", rp)
call("POST", f"/api/bb/equipment/event?id={fr['id']}", {"kind": "CALIBRATION", "note": "x", "nextDue": D(-5)}, tok, expect=400)
cl = call("POST", f"/api/bb/equipment/event?id={fr['id']}", {"kind": "CALIBRATION", "note": "Certificate NABL-123, 3 probes within ±0.5", "doneBy": "Calibra Labs", "nextDue": D(365)}, tok)
check("calibration sets the next due date", str(cl["calibrationDue"])[:10] == D(365) and not cl["calibrationOverdue"], cl)
det = call("GET", f"/api/bb/equipment/one?id={fr['id']}", token=tok)
check("equipment detail: 3 readings, 1 event", len(det["logs"]) == 3 and len(det["events"]) == 1, det)
eqs = call("GET", "/api/bb/equipment", token=tok)
check("3 pieces of equipment", len(eqs) == 3, eqs)

# ---------- bags, kits, reagents
bag = call("POST", "/api/bb/supplies", {"kind": "BAG", "name": "Triple bag 350 mL CPDA-1", "make": "Terumo Penpol", "bagType": "TRIPLE", "reorderLevel": 5}, tok)["supply"]
call("POST", "/api/bb/supplies", {"kind": "KIT", "name": "no marker"}, tok, expect=400)
kit = call("POST", "/api/bb/supplies", {"kind": "KIT", "name": "HIV ELISA 4th gen", "marker": "HIV", "reorderLevel": 2}, tok)["supply"]
rea = call("POST", "/api/bb/supplies", {"kind": "REAGENT", "name": "Anti-A monoclonal", "unitText": "vials", "reorderLevel": 1}, tok)["supply"]
call("POST", f"/api/bb/supplies/receive?id={bag['id']}", {"lotNo": "BL-CI", "expiry": D(-1), "qty": 2}, tok, expect=400)     # expired
s = call("POST", f"/api/bb/supplies/receive?id={bag['id']}", {"lotNo": "BL-CI", "expiry": D(400), "qty": 2, "supplier": "Terumo", "invoiceNo": "INV-1"}, tok)
check("bags received", s["supply"]["usableBalance"] == 2 and s["supply"]["low"], s["supply"])
call("POST", f"/api/bb/supplies/receive?id={bag['id']}", {"lotNo": "BL-CI", "expiry": D(300), "qty": 1}, tok, expect=400)    # same lot, other expiry
s = call("POST", f"/api/bb/supplies/receive?id={kit['id']}", {"lotNo": "K-CI", "expiry": D(200), "qty": 1, "lotQc": "PASSED"}, tok)
s = call("POST", f"/api/bb/supplies/receive?id={rea['id']}", {"lotNo": "R-CI", "expiry": D(200), "qty": 3}, tok)
rlot = s["supply"]["lots"][0]["id"]
call("POST", f"/api/bb/lots/move?id={rlot}", {"kind": "DISCARD", "qty": 1}, tok, expect=400)          # reason needed
call("POST", f"/api/bb/lots/move?id={rlot}", {"kind": "USE", "qty": 5}, tok, expect=409)              # more than in stock
s = call("POST", f"/api/bb/lots/move?id={rlot}", {"kind": "DISCARD", "qty": 1, "note": "Vial broken"}, tok)
s = call("POST", f"/api/bb/lots/move?id={rlot}", {"kind": "ADJUST", "qty": 2, "note": "Count on 1st"}, tok)
check("reagent: 3 − 1 + 2 = 4", s["supply"]["usableBalance"] == 4 and len(s["moves"]) == 3, s)

# a bag of lot BL-CI used at collection, a kit test at TTI
db1 = donor("Stock One CI", "9800000031"); nb1 = exam(start(db1["id"])["id"])
nb1 = collect(nb1["id"], bagLot="BL-CI")
check("collection takes a bag out of stock", sql("SELECT l.Balance FROM bb.SupplyLot l WHERE l.LotNo = 'BL-CI'")[0] == "1", nb1)
db2 = donor("Stock Two CI", "9800000032"); nb2 = collect(exam(start(db2["id"])["id"])["id"], bagLot="BL-CI")
db3 = donor("Stock Three CI", "9800000033"); nb3 = exam(start(db3["id"])["id"])
e = collect(nb3["id"], bagLot="BL-CI", expect=409)
check("no bags left in the lot → refused", "no bags left" in json.dumps(e), e)
sql("UPDATE bb.SupplyLot SET Expiry = DATEADD(day, -1, CAST(GETDATE() AS date)), Balance = 5 WHERE LotNo = 'BL-CI'")
e = collect(nb3["id"], bagLot="BL-CI", expect=409)
check("expired bag lot → refused", "expired" in json.dumps(e), e)
nb3 = collect(nb3["id"], bagLot="OTHER-LOT")          # a lot not kept in the register is allowed
check("lot not in the register: collected", nb3["status"] == "COLLECTED", nb3)
tti(nb1["id"], markers=["HIV"], kitLot="K-CI")
check("TTI run takes a kit test", sql("SELECT Balance FROM bb.SupplyLot WHERE LotNo = 'K-CI'")[0] == "0")
e = tti(nb2["id"], markers=["HIV"], kitLot="K-CI", expect=409)
check("kit lot used up → refused", "K-CI" in json.dumps(e), e)
sl = call("GET", "/api/bb/supplies", token=tok)
check("low stock flagged for bag and kit", [x["low"] for x in sl if x["id"] in (bag["id"], kit["id"])] == [True, True], sl)
sp = call("GET", f"/api/bb/supply?id={bag['id']}", token=tok)
check("bag lot history: received, used ×2", [m["kind"] for m in sp["moves"]].count("USE") == 2 and [m["kind"] for m in sp["moves"]].count("RECEIVE") == 1, sp)

# ---------- donor recall
sql(f"UPDATE bb.Donation SET ScreenedAt = DATEADD(day, -100, ScreenedAt), CollectionStart = DATEADD(day, -100, CollectionStart), CollectionEnd = DATEADD(day, -100, CollectionEnd) WHERE DonationId IN ({nb1['id']}, {nb2['id']})")
due = call("GET", "/api/bb/recall?show=DUE", token=tok)
ids_due = [x["id"] for x in due]
check("donors 100 days after donating are due", db1["id"] in ids_due and db2["id"] in ids_due and db3["id"] not in ids_due, due)
check("permanently deferred donor never listed", d6["id"] not in [x["id"] for x in call("GET", "/api/bb/recall?show=ALL", token=tok)])
call("POST", f"/api/bb/recall/contacts?id={db1['id']}", {"method": "CALL", "outcome": "LATER"}, tok, expect=400)    # call-back date needed
call("POST", f"/api/bb/recall/contacts?id={db1['id']}", {"method": "CALL", "outcome": "LATER", "callbackOn": D(1), "note": "Busy this week"}, tok)
due = [x["id"] for x in call("GET", "/api/bb/recall?show=DUE", token=tok)]
check("call back tomorrow → not due today", db1["id"] not in due and db2["id"] in due, due)
sql(f"UPDATE bb.DonorContact SET CallbackOn = CAST(GETDATE() AS date) WHERE DonorId = {db1['id']}")
cb = [x["id"] for x in call("GET", "/api/bb/recall?show=CALLBACK", token=tok)]
check("call-back date come → in call-backs", db1["id"] in cb, cb)
call("POST", f"/api/bb/recall/contacts?id={db2['id']}", {"method": "CALL", "outcome": "DO_NOT_CALL", "note": "Asked not to be called"}, tok)
check("do not call → off the list", db2["id"] not in [x["id"] for x in call("GET", "/api/bb/recall?show=ALL", token=tok)] and sql(f"SELECT CAST(MayCall AS int) FROM bb.Donor WHERE DonorId = {db2['id']}")[0] == "0")
call("POST", "/api/bb/recall/send", {"donorIds": [], "channel": "SMS"}, tok, expect=400)
sr = call("POST", "/api/bb/recall/send", {"donorIds": [db1["id"], db2["id"]], "channel": "SMS", "need": "O+ blood is needed"}, tok)
check("recall SMS queued to the willing donor only", sr["sent"] == 1 and len(sr["skipped"]) == 1, sr)
ob = sql("SELECT TOP 1 Body FROM fx.MessageOutbox WHERE ToAddress = '+919800000031' ORDER BY MessageId DESC")
check("message text filled in", ob and "Stock One CI" in ob[0] and "O+ blood is needed." in ob[0], ob)
sr = call("POST", "/api/bb/recall/send", {"donorIds": [db1["id"]], "channel": "SMS"}, tok)
check("not sent twice in a day", sr["sent"] == 0, sr)
hc = call("GET", f"/api/bb/recall/contacts?id={db1['id']}", token=tok)
check("contact history: call + SMS", len(hc) == 2 and hc[0]["outcome"] == "SENT", hc)

# ---------- registers and the monthly report
call("GET", "/api/bb/registers?kind=NOPE", token=tok, expect=400)
regs = {}
for k in ["DONOR", "COLLECTION", "TTI", "GROUPING", "COMPONENT", "CROSSMATCH", "ISSUE", "DISCARD", "REACTION", "TEMP", "SUPPLY", "CAMP"]:
    r = call("GET", f"/api/bb/registers?kind={k}&from={D(-120)}&to={today}", token=tok)
    regs[k] = len(r["rows"])
    keys = set().union(*[set(x.keys()) for x in r["rows"]]) if r["rows"] else set()
    miss = [c[0] for c in r["columns"] if r["rows"] and c[0] not in keys]
    check(f"register {k}: every row field has a column", keys <= set(c[0] for c in r["columns"]) and not miss, (keys, miss))
print("registers", regs)
check("registers have entries", all(regs[k] > 0 for k in ["DONOR", "COLLECTION", "TTI", "GROUPING", "COMPONENT", "CROSSMATCH", "ISSUE", "DISCARD", "REACTION", "TEMP", "SUPPLY", "CAMP"]), regs)
check("temperature register: 4 readings", regs["TEMP"] == 4, regs)
mo = call("GET", f"/api/bb/monthly?year={datetime.date.today().year}&month={datetime.date.today().month}", token=tok)
print("monthly", json.dumps(mo)[:1500])
check("monthly: donors, TTI, issues, equipment", mo["donors"]["screened"] > 5 and mo["tti"]["tested"] > 0 and mo["requests"]["requests"] > 0 and mo["equipment"]["outOfRange"] == 1
      and any(x["name"] == "Triple bag 350 mL CPDA-1" for x in mo["supplies"]), mo)
call("GET", "/api/bb/monthly?year=2026&month=13", token=tok, expect=400)
tk = call("GET", "/api/tasks?keys=bb.tempdue,bb.equipment,bb.lowstock,bb.callbacks", token=tok)
print("tasks", tk)
# the SMS after the call-back is the latest contact, so no call-back is pending
check("task counts", tk.get("bb.lowstock", 0) >= 2 and tk.get("bb.callbacks") == 0 and tk.get("bb.tempdue") == 0 and "bb.equipment" in tk, tk)
json.dump({"lab": n8["id"], "reactive": n4["id"], "resolved": vl["id"], "donor": d2["id"], "donation": n2["id"], "visit": n8["id"], "camp": camp["id"], "fresh": fresh["id"], "exam": exm["id"], "d8": d8["id"],
           "req": r1["id"], "ward": wp["id"], "wardFfp": wf["id"], "aid": aid, "reaction": wr["reactions"][0]["id"], "open": n3["id"],
           "fridge": fr["id"], "bag": bag["id"], "nb1": nb1["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
