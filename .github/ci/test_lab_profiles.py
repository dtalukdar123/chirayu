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
def imp(path, rows):
    d = call("POST", path, {"dryRun": True, "rows": rows}, tok)
    r = call("POST", path, {"dryRun": False, "rows": rows}, tok)
    return d, r
# 1 lab tests (services)
d, r = imp("/api/billing/services/import", [
    {"name": "Bilirubin total and direct (CI)", "groupCode": "LAB", "price": "120"},
    {"name": "SGPT (CI)", "groupCode": "LAB", "price": "150"},
    {"name": "Liver profile (CI)", "groupCode": "LAB", "price": "500"}])
check("tests sheet: 3 added", r["added"] == 3 and d["added"] == 3, r)
svc = {s["name"]: s for s in call("GET", "/api/billing/services?group=LAB&all=1", token=tok)}
bil, sgpt, liver = svc["Bilirubin total and direct (CI)"], svc["SGPT (CI)"], svc["Liver profile (CI)"]
# 2 parameters
d, r = imp("/api/lab/parameters/import", [
    {"code": "CITSH", "name": "TSH (CI)", "unit": "µIU/mL", "resultType": "NUMERIC", "decimals": "2", "sex": "A", "low": "0.27", "high": "4.2", "noteHigh": "Raised TSH ↑"},
    {"code": "CIHCG", "name": "Beta hCG (CI)", "unit": "mIU/mL", "resultType": "NUMERIC", "sex": "F", "ageFromYears": "12", "ageToYears": "60", "high": "5", "rangeText": "Non-pregnant < 5"},
    {"code": "CIHCG", "sex": "M", "high": "2", "rangeText": "≤ 2"},
    {"code": "HB", "noteLow": "Anaemia (low Hb)"},
    {"code": "CIBAD", "name": "Bad (CI)", "resultType": "XYZ"}])
check("params check = import", d["added"] == r["added"] == 2 and r["updated"] == 1 and r["failed"] == 1, (d, r))
check("dry run saved nothing first", d["added"] == 2)
p = [x for x in call("GET", "/api/lab/parameters?q=CI&all=1", token=tok) if x["code"] in ("CITSH", "CIHCG")]
P = {x["code"]: x for x in p}
check("unit with µ kept", P["CITSH"]["unit"] == "µIU/mL" and P["CITSH"].get("noteHigh") == "Raised TSH ↑", P["CITSH"])
check("two ranges with ≤ text", len(P["CIHCG"]["ranges"]) == 2 and any(x.get("rangeText") == "≤ 2" for x in P["CIHCG"]["ranges"]), P["CIHCG"]["ranges"])
hb = [x for x in call("GET", "/api/lab/parameters?q=Haemoglobin&all=1", token=tok) if x["code"] == "HB"][0]
check("existing param: only filled columns change", hb.get("noteLow") == "Anaemia (low Hb)" and hb["unit"] == "g/dL" and len(hb["ranges"]) == 2, hb)
# 3 test parameters
d, r = imp("/api/lab/mapping/import", [
    {"testCode": bil["code"], "parameterCode": "TBIL", "order": "1"},
    {"testCode": bil["code"], "parameterCode": "DBIL", "order": "2", "heading": "Fractions"},
    {"testCode": sgpt["code"], "parameterCode": "SGPT"},
    {"testCode": "NOPE1", "parameterCode": "HB"},
    {"testCode": sgpt["code"].lower(), "parameterCode": "CITSH", "required": "N"}])
check("mapping: 2 tests, bad refused", r["added"] == 2 and r["failed"] == 1, r)
tb = call("GET", f"/api/lab/tests/one?serviceId={bil['id']}", token=tok)
check("mapping order and heading", [x["code"] for x in tb["parameters"]] == ["TBIL", "DBIL"] and tb["parameters"][1].get("heading") == "Fractions", tb["parameters"])
sg = call("GET", f"/api/lab/tests/one?serviceId={sgpt['id']}", token=tok)
check("lower-case code grouped", [x["code"] for x in sg["parameters"]] == ["SGPT", "CITSH"], sg["parameters"])
# 4 profile tests
d, r = imp("/api/lab/profile-tests/import", [
    {"profileCode": liver["code"], "testCode": bil["code"], "order": "1"},
    {"profileCode": liver["code"], "testCode": sgpt["code"], "order": "2"}])
check("profile import", r["added"] == 1 and d["added"] == 1, r)
bad = call("POST", "/api/lab/profile-tests/import", {"dryRun": True, "rows": [{"profileCode": bil["code"], "testCode": sgpt["code"]}]}, tok)
check("a test with parameters cannot be a profile", bad["failed"] == 1 and "parameters of its own" in bad["rows"][0]["message"], bad)
lv = call("GET", f"/api/lab/tests/one?serviceId={liver['id']}", token=tok)
check("profile has 2 tests", [m["code"] for m in lv["members"]] == [bil["code"], sgpt["code"]], lv)
check("template rows", len(call("GET", "/api/lab/mapping", token=tok)) >= 3 and len(call("GET", "/api/lab/profile-tests", token=tok)) == 2)
# set-up screen rules
call("PUT", f"/api/lab/tests?serviceId={liver['id']}", {"parameters": [{"parameterId": hb["id"]}], "members": [bil["id"]]}, tok, expect=400)
call("PUT", f"/api/lab/tests?serviceId={bil['id']}", {"parameters": [], "members": [liver["id"]]}, tok, expect=400)
x = call("PUT", f"/api/lab/tests?serviceId={liver['id']}", {"parameters": [], "members": [sgpt["id"], bil["id"]]}, tok)
check("reorder profile in set-up", [m["code"] for m in x["members"]] == [sgpt["code"], bil["code"]], x["members"])
call("PUT", f"/api/lab/tests?serviceId={liver['id']}", {"parameters": [], "members": [bil["id"], sgpt["id"]]}, tok)
# ordered on the ward → one lab request per test
aid = admit(uhid, beds[0], 2000)
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": liver["id"], "qty": 1}]}, tok)
col = [o for o in call("GET", f"/api/lab/collection?date={today}", token=tok) if o.get("admissionId") == aid]
check("profile → 2 lab requests", sorted(o["serviceName"] for o in col) == sorted([bil["name"], sgpt["name"]]) and all(o.get("profileName") == liver["name"] for o in col), col)
acc = call("GET", f"/api/ipbill/account?admissionId={aid}", token=tok)
check("billed once as the profile", "Liver profile (CI)" in json.dumps(acc) and "SGPT (CI)" not in json.dumps(acc), "")
s = call("POST", "/api/lab/collect", {"labOrderIds": [o["id"] for o in col]}, tok)
sid = s[0]["id"]
sh = call("GET", f"/api/lab/sheet?sampleId={sid}", token=tok)
T = {t["order"]["serviceName"]: t for t in sh["tests"]}
bt = T[bil["name"]]; pid = {l["code"]: l["parameterId"] for l in bt["lines"]}
r = call("PUT", f"/api/lab/results?labOrderId={bt['order']['id']}", {"values": [{"parameterId": pid["TBIL"], "value": "≥ 2.5"}, {"parameterId": pid["DBIL"], "value": "Haemolysed"}], "verify": False}, tok)
L2 = {l["code"]: l for l in [t for t in r["tests"] if t["order"]["id"] == bt["order"]["id"]][0]["lines"]}
check("≥ 2.5 kept and flagged H", L2["TBIL"]["value"] == "≥ 2.5" and L2["TBIL"].get("flag") == "H", L2["TBIL"])
check("a non-number matches no rule", "unconjugated" not in ([t for t in r["tests"] if t["order"]["id"] == bt["order"]["id"]][0]["order"].get("interpretation") or ""), r["tests"])
check("text in a number result kept, no flag", L2["DBIL"]["value"] == "Haemolysed" and not L2["DBIL"].get("flag"), L2["DBIL"])
st = T[sgpt["name"]]; pid2 = {l["code"]: l["parameterId"] for l in st["lines"]}
r = call("PUT", f"/api/lab/results?labOrderId={st['order']['id']}", {"values": [{"parameterId": pid2["SGPT"], "value": "1,250"}, {"parameterId": pid2["CITSH"], "value": "<0.01"}], "verify": False}, tok)
L3 = {l["code"]: l for l in [t for t in r["tests"] if t["order"]["id"] == st["order"]["id"]][0]["lines"]}
check("1,250 flagged H; <0.01 flagged L", L3["SGPT"].get("flag") == "H" and L3["CITSH"].get("flag") == "L" and L3["CITSH"]["unit"] == "µIU/mL", L3)
json.dump({"sid": sid, "liver": liver["id"], "bil": bil["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
