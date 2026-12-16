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
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
panel = [p for p in call("GET", "/api/lab/panels", token=tok) if p["code"] == "CBC"][0]
call("PUT", f"/api/lab/tests?serviceId={cbc}", {"sampleTypeCode": "BLOOD", "containerCode": "EDTA",
     "parameters": [{"parameterId": i["parameterId"], "heading": i.get("heading")} for i in panel["items"]]}, tok)
rules = call("GET", "/api/lab/rules", token=tok)
check("starting rules loaded", len(rules) >= 30, len(rules))
hb = [p for p in call("GET", "/api/lab/parameters?q=HB", token=tok) if p["code"] == "HB"][0]
check("HB has notes", hb.get("noteLow") and hb.get("noteCritLow"), hb)

aid = admit(uhid, beds[0], 2000)
def order_collect(aid):
    call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cbc, "qty": 1}]}, tok)
    lo = [o for o in call("GET", f"/api/lab/collection?date={today}", token=tok) if o["status"] == "ORDERED" and o.get("admissionId") == aid][0]
    s = call("POST", "/api/lab/collect", {"labOrderIds": [lo["id"]]}, tok)[0]
    return lo["id"], s["id"]
lo1, s1 = order_collect(aid)
sh = call("GET", f"/api/lab/sheet?sampleId={s1}", token=tok)
t = sh["tests"][0]
check("sheet has the CBC rules", any(r["name"] == "Microcytic hypochromic anaemia" for r in t.get("rules", [])), [r["name"] for r in t.get("rules", [])])
check("sheet lines carry notes", any(l.get("noteLow") for l in t["lines"]))
pid = {l["code"]: l["parameterId"] for l in t["lines"]}
vals = {"HB": "8.1", "RBC": "4.0", "PCV": "30", "MCV": "70", "MCH": "21", "MCHC": "30", "RDW": "17", "TLC": "7000", "NEUT": "60", "LYMPH": "30", "MONO": "5", "EOS": "4", "BASO": "1", "PLT": "250000"}
r = call("PUT", f"/api/lab/results?labOrderId={lo1}", {"values": [{"parameterId": pid[k], "value": v} for k, v in vals.items()], "comment": None, "verify": False}, tok)
t = r["tests"][0]; L = {l["code"]: l for l in t["lines"]}
check("auto note on low Hb", L["HB"].get("note") == "Low haemoglobin (anaemia)", L["HB"])
check("auto note on high RDW", "Anisocytosis" in (L["RDW"].get("note") or ""), L["RDW"])
check("no note on a normal value", not L["TLC"].get("note"), L["TLC"])
it = t["order"].get("interpretation") or ""
check("auto interpretation: microcytic", "Microcytic hypochromic anaemia" in it, it)
check("not normocytic", "Normocytic" not in it, it)
# lab changes the note and the interpretation
r = call("PUT", f"/api/lab/results?labOrderId={lo1}", {"values": [{"parameterId": pid["HB"], "value": "8.1", "note": "Moderate anaemia"}], "comment": None, "verify": False,
         "interpretation": "Microcytic hypochromic anaemia, likely iron deficiency. Ferritin advised."}, tok)
t = r["tests"][0]; L = {l["code"]: l for l in t["lines"]}
check("own note kept", L["HB"].get("note") == "Moderate anaemia", L["HB"])
check("own interpretation kept", t["order"].get("interpretation", "").startswith("Microcytic hypochromic anaemia, likely"), t["order"])
check("suggestion still offered", "Microcytic" in (t.get("suggestedInterpretation") or ""), t.get("suggestedInterpretation"))
r = call("PUT", f"/api/lab/results?labOrderId={lo1}", {"values": [], "comment": None, "verify": True, "interpretation": "Microcytic hypochromic anaemia, likely iron deficiency. Ferritin advised."}, tok)
pr = call("GET", f"/api/lab/patient-results?uhid={uhid}", token=tok)
mine = [x for x in pr if x["labOrderId"] == lo1][0]
check("doctor sees interpretation", "Ferritin" in (mine.get("interpretation") or ""), mine)
check("doctor sees value note", any(l.get("note") == "Moderate anaemia" for l in mine["lines"]))

# rules master
call("POST", "/api/lab/rules", {"name": "CI bad", "condition": "HB is low", "text": "x"}, tok, expect=400)
call("POST", "/api/lab/rules", {"name": "CI bad2", "condition": "NOPE:L", "text": "x"}, tok, expect=400)
nr = call("POST", "/api/lab/rules", {"name": "CI platelets high", "condition": "plt>=400000 & tlc:n", "text": "Reactive thrombocytosis is common.", "sortOrder": 90}, tok)
check("rule saved, tidy condition", nr["condition"] == "PLT>=400000 & TLC:N", nr)
call("POST", "/api/lab/rules", {"name": "CI platelets high", "condition": "PLT:H", "text": "dup"}, tok, expect=400)
p2 = call("PUT", f"/api/lab/parameters?id={hb['id']}", {"name": hb["name"], "shortName": hb.get("shortName"), "unit": hb.get("unit"), "resultType": "NUMERIC", "decimals": 1,
          "method": hb.get("method"), "active": True, "ranges": hb["ranges"], "noteLow": "Anaemia", "noteHigh": hb.get("noteHigh"), "noteCritLow": hb.get("noteCritLow"), "noteCritHigh": hb.get("noteCritHigh")}, tok)
check("parameter note edited", p2.get("noteLow") == "Anaemia", p2)

aid2 = admit(uhid2, beds[1], 1000)
lo2, s2 = order_collect(aid2)
r = call("PUT", f"/api/lab/results?labOrderId={lo2}", {"values": [{"parameterId": pid["PLT"], "value": "450000"}, {"parameterId": pid["TLC"], "value": "8000"}], "verify": False}, tok)
check("number rule fires", "Reactive thrombocytosis" in (r["tests"][0]["order"].get("interpretation") or ""), r["tests"][0]["order"])
call("PUT", f"/api/lab/results?labOrderId={lo2}", {"values": [{"parameterId": pid["PLT"], "value": None}, {"parameterId": pid["TLC"], "value": None}], "verify": False, "interpretation": ""}, tok)
aid3 = admit(sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE PatientId NOT IN (SELECT PatientId FROM ipd.Admission) ORDER BY PatientId")[0], beds[2], 500)
lo3, s3 = order_collect(aid3)
json.dump({"s1": s1, "lo1": lo1, "s3": s3}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
