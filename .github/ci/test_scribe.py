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
import datetime, threading, http.server
today = datetime.date.today().isoformat()


# ---------- a mock AI service (Anthropic message API) on :5099, set in the workflow as Ai__BaseUrl
SEEN = []
REPLY = {"vitals": {"tempF": "101.2", "pulse": 92, "bpSystolic": 130, "bpDiastolic": 85, "respRate": 18, "spO2": 97, "weightKg": 68, "heightCm": 999},
         "complaints": "Fever x 3 days; dry cough x 2 days", "history": "No known drug allergy. Diabetic on metformin.", "examination": "Throat congested. Chest clear.",
         "impression": "Acute upper respiratory tract infection", "advice": "Plenty of fluids. Steam inhalation. Come back if breathless.", "clinicalNotes": "",
         "diagnoses": [{"name": "Acute upper respiratory infection", "icd10": "J06.9"}, {"name": "Type 2 diabetes", "icd10": "bad-code"}],
         "medicines": [{"name": "Paracetamol 650", "dose": "1 tab", "frequency": "TDS", "route": "Oral", "days": 3, "instruction": "After food"},
                       {"name": "Cetirizine", "dose": "1 tab", "frequency": "HS", "days": "5 days", "instruction": ""}],
         "investigations": ["CBC", "Dengue NS1", "CBC"], "followUpDays": 5, "secret": "dropped",
         "transcript": [{"speaker": "DOCTOR", "text": "What is the problem?"}, {"speaker": "PATIENT", "text": "Fever for three days."}, {"speaker": "X", "text": "hm"}],
         "warnings": ["Patient is diabetic: check sugar"]}
MODE = {"fail": False}


class Mock(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length", 0)); body = json.loads(self.rfile.read(n))
        SEEN.append({"path": self.path, "key": self.headers.get("x-api-key"), "ver": self.headers.get("anthropic-version"), "body": body})
        if MODE["fail"]:
            out = json.dumps({"type": "error", "error": {"type": "overloaded_error", "message": "Overloaded"}}).encode(); self.send_response(529)
        else:
            out = json.dumps({"id": "msg_1", "type": "message", "content": [{"type": "text", "text": "Here is the note:\n" + json.dumps(REPLY) + "\nDone."}],
                              "usage": {"input_tokens": 1200, "output_tokens": 600}}).encode(); self.send_response(200)
        self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(out))); self.end_headers(); self.wfile.write(out)

    def log_message(self, *a): pass


srv = http.server.ThreadingHTTPServer(("127.0.0.1", 5099), Mock)
threading.Thread(target=srv.serve_forever, daemon=True).start()

# ---------- an OPD visit
try:
    v = call("POST", "/api/opd/visits", {"uhid": uhid, "doctorId": doc}, tok)
    vid = v["id"]
except SystemExit as ex:
    print("visit by API failed, inserting:", ex)
    pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{uhid}'")[0]
    vid = int(sql(f"""INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, CreatedBy)
        OUTPUT INSERTED.VisitId SELECT 'OPCI0001', d.FacilityId, {pid}, d.DoctorId, d.DepartmentId, CAST(GETDATE() AS date), 1, 'NEW', 0, 'WAITING', 'ci' FROM opd.Doctor d WHERE d.DoctorId = {doc}""")[0])
enc = call("GET", f"/api/emr/encounter?visitId={vid}", token=tok)
check("visit open in the EMR", enc["visitId"] == vid, enc.get("visitId"))

st = call("GET", "/api/emr/scribe/status", token=tok)
check("scribe uses Claude (mock)", st["provider"] == "ANTHROPIC" and st["model"] == "claude-sonnet-5-5", st)
CONV = "Doctor: kya taklif hai? Patient: teen din se bukhar hai, khansi do din se. Doctor: temperature 101.2, BP 130 by 85, pulse 92. Paracetamol 650 teen baar khana ke baad, 3 din. CBC aur dengue test karwa lo. 5 din baad dikhana."
e = call("POST", f"/api/emr/scribe?visitId={vid}", {"transcript": CONV, "language": "hi-IN"}, tok, expect=400)
check("no consent → refused", "consent" in json.dumps(e), e)
call("POST", f"/api/emr/scribe?visitId={vid}", {"transcript": "short", "consent": True}, tok, expect=400)
call("POST", "/api/emr/scribe?visitId=999999999", {"transcript": CONV, "consent": True}, tok, expect=404)
r = call("POST", f"/api/emr/scribe?visitId={vid}", {"transcript": CONV, "language": "hi-IN", "consent": True, "consentNote": "consent by patient"}, tok)
s = r["suggestions"]
check("vitals in range kept (height 999 dropped, '101.2' read)", float(s["vitals"]["tempF"]) == 101.2 and s["vitals"]["bpSystolic"] == 130 and "heightCm" not in s["vitals"], s["vitals"])
check("note text", s["complaints"].startswith("Fever") and "Throat" in s["examination"], s)
check("ICD codes checked", s["diagnoses"][0]["icd10"] == "J06.9" and s["diagnoses"][1]["icd10"] == "", s["diagnoses"])
check("medicines: days read from text", s["medicines"][1]["days"] == 5 and s["medicines"][0]["frequency"] == "TDS", s["medicines"])
check("tests de-duplicated, follow-up, unknown field dropped", s["investigations"] == ["CBC", "Dengue NS1"] and s["followUpDays"] == 5 and "secret" not in s, s)
check("speaker names cleaned", [t["speaker"] for t in s["transcript"]] == ["DOCTOR", "PATIENT", "OTHER"], s["transcript"])
q = SEEN[-1]
sent = json.dumps(q["body"])
pname = sql(f"SELECT FirstName FROM pat.Patient WHERE Uhid = '{uhid}'")[0]
check("request: key header, version, model, system prompt", q["path"] == "/v1/messages" and q["key"] == "test-key" and q["ver"] == "2023-06-01"
      and q["body"]["model"] == "claude-sonnet-5-5" and "clinical scribe" in q["body"]["system"], q)
check("no name or UHID sent to the AI", uhid not in sent and pname not in sent and "years" in sent and "bukhar" in sent, sent[:400])
MODE["fail"] = True
e = call("POST", f"/api/emr/scribe?visitId={vid}", {"transcript": CONV, "consent": True}, tok, expect=409)
check("AI service error explained", "Overloaded" in json.dumps(e), e)
MODE["fail"] = False
call("POST", f"/api/emr/scribe?visitId={vid}", {"transcript": CONV, "consent": True}, tok)
ss = call("GET", f"/api/emr/scribe?visitId={vid}", token=tok)
check("3 sessions kept with consent, one with the error", len(ss) == 3 and ss[0]["consentBy"] == "admin" and sum(1 for x in ss if x.get("error")) == 1
      and ss[-1]["consentNote"] == "consent by patient" and ss[-1]["language"] == "hi-IN", ss)
check("tokens recorded", sql(f"SELECT SUM(InputTokens) FROM emr.ScribeSession WHERE VisitId = {vid}")[0] == "2400")

json.dump({"visit": vid}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
