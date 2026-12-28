"""CI only: change 094 registration details against a fresh database (see db-test.yml)."""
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
import secrets, base64, datetime
today = datetime.date.today()
doc = int(sql("SELECT TOP 1 DoctorId FROM opd.Doctor ORDER BY DoctorId")[0])
fac = int(sql("SELECT FacilityId FROM pat.Patient WHERE Uhid = '" + uhid + "'")[0])
def user(name, role):
    u = call("POST", "/api/users", {"username": name, "displayName": name.upper(), "linkType": "NONE", "roles": [role], "active": True}, tok)
    t = call("POST", "/api/auth/login", {"username": name, "password": u["temporaryPassword"]})["token"]
    return call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, t)["token"]
P, Q, R = sql("SELECT TOP 3 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
P, Q, R = sql("SELECT TOP 3 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
D = lambda n: (today + datetime.timedelta(days=n)).isoformat()
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
sql(f"INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, CreatedBy) VALUES ({fac}, 'REGCI', N'Registration fee (CI)', 'REG', 100, 'ci'), ({fac}, 'RENCI', N'Registration renewal (CI)', 'REG', 50, 'ci')")
reg = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'REGCI'")[0]); ren = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'RENCI'")[0])
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIREG', N'CI registration desk', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('patient.view'), ('patient.register'), ('patient.edit'), ('bill.create'), ('bill.view')) v(p) WHERE Code = 'CIREG';")
desk = user("cireg", "CIREG")

# ---- registration fee rule
call("PUT", "/api/patients/registration-rule", {"feeServiceId": reg, "validityMonths": 12}, desk, expect=403)
call("PUT", "/api/patients/registration-rule", {"feeServiceId": reg, "validityMonths": 200}, tok, expect=400)
call("PUT", "/api/patients/registration-rule", {"renewalServiceId": ren}, tok, expect=400)
rule = call("PUT", "/api/patients/registration-rule", {"feeServiceId": reg, "renewalServiceId": ren, "validityMonths": 12, "effectiveFrom": D(0)}, tok)
check("rule saved", rule.get("feeServiceName") == "Registration fee (CI)" and rule.get("validityMonths") == 12 and rule.get("effectiveFrom") == D(0), rule)

# ---- register with the new details
base = {"title": None, "firstName": "Kavita", "lastName": "Rao", "gender": "F", "dob": "1990-05-01", "nationality": "IN", "mobile": "9812345670",
        "address": {"line1": "12 MI Road", "city": "Jaipur", "stateCode": "RJ", "countryCode": "IN", "pin": "302001"}, "payer": {"type": "CASH"}, "kin": [], "identifiers": []}
bad = {**base, "permanentAddress": {"line1": "Village Kheri"}, "referrals": [{"type": "DOCTOR_IN"}], "isMlc": True}
r = call("POST", "/api/patients", bad, desk, expect=400)
errs = r.get("errors", {})
check("checks: permanent city, referral doctor, MLC", "permanentAddress.city" in errs and "referrals" in errs and "mlcNumber" in errs, errs)
pa = {**base, "permanentAddress": {"line1": "Village Kheri", "city": "Sikar", "stateCode": "RJ", "countryCode": "IN", "pin": "332001"},
      "referrals": [{"type": "DOCTOR_IN", "doctorId": doc, "phone": "9000000001"}, {"type": "HOSPITAL", "name": "City Clinic", "place": "Sikar"}],
      "reportTo": "DOCTOR", "disabilityCode": "LOCO", "disabilityPercent": 40, "isMlc": True, "mlcNumber": "MLC/12", "mlcPoliceStation": "Ashok Nagar",
      "identifiers": [{"type": "UDID", "number": "RJ0123456789"}]}
A = call("POST", "/api/patients", pa, desk, expect=201)["uhid"]
a = call("GET", "/api/patients/record?uhid=" + A, token=desk)
check("permanent address saved", (a.get("permanentAddress") or {}).get("city") == "Sikar" and a["address"]["city"] == "Jaipur", a.get("permanentAddress"))
refs = a.get("referrals") or []
check("referrals saved, doctor's name filled", len(refs) == 2 and refs[0].get("doctorId") == doc and refs[0].get("name") == "Asha Verma" and refs[1].get("place") == "Sikar", refs)
check("referred by from the first referral", sql(f"SELECT ReferredBy FROM pat.Patient WHERE Uhid = '{A}'")[0] == "Dr Asha Verma")
check("report to, disability, MLC", a.get("reportTo") == "DOCTOR" and a.get("disabilityCode") == "LOCO" and a.get("disabilityPercent") == 40 and a.get("isMlc") and a.get("mlcNumber") == "MLC/12", a)
check("UDID document", any(i["type"] == "UDID" for i in a["identifiers"]), a["identifiers"])

# ---- newborn linked to the mother
baby = {**base, "title": None, "firstName": "Baby of Kavita", "lastName": None, "gender": "M", "dob": D(-10), "mobile": "9812345670", "motherUhid": A.lower()}
B = call("POST", "/api/patients", baby, desk, expect=201)["uhid"]
bb = call("GET", "/api/patients/record?uhid=" + B, token=desk)
check("newborn linked to the mother", bb.get("motherUhid") == A and bb.get("motherPatientName") == "Kavita Rao", (bb.get("motherUhid"), bb.get("motherPatientName")))
r = call("POST", "/api/patients", {**baby, "motherUhid": B}, desk, expect=400)
check("mother must be female", "motherUhid" in r.get("errors", {}), r)
r = call("POST", "/api/patients", {**baby, "dob": "2015-01-01"}, desk, expect=400)
check("mother only for a baby under one", "motherUhid" in r.get("errors", {}), r)

# ---- registration fee due, billed, renewal
st = call("GET", "/api/patients/registration-status?uhid=" + A, token=desk)
check("new patient: registration fee due", st.get("due") == "NEW" and st.get("serviceId") == reg, st)
ctx = call("GET", "/api/billing/context?uhid=" + A, token=desk)
check("billing context shows the fee", (ctx.get("registration") or {}).get("due") == "NEW", ctx.get("registration"))
bill = call("POST", "/api/billing/bills", {"uhid": A, "lines": [{"serviceId": reg, "qty": 1}], "payments": [{"mode": "CARD", "amount": 100, "reference": "4321", "cardType": "CREDIT", "bankName": "HDFC Bank", "terminalId": "TID77"}]}, desk)
pm = bill["payments"][0]
check("card type, bank and terminal saved", pm.get("cardType") == "CREDIT" and pm.get("bankName") == "HDFC Bank" and pm.get("terminalId") == "TID77", pm)
st = call("GET", "/api/patients/registration-status?uhid=" + A, token=desk)
exp = (datetime.date(today.year + 1, today.month, today.day) - datetime.timedelta(days=1)).isoformat() if not (today.month == 2 and today.day == 29) else None
check("paid: valid for 12 months", st.get("due") is None and (exp is None or st.get("validTill") == exp), st)
sql(f"UPDATE bill.Bill SET BillDate = DATEADD(month, -13, BillDate) WHERE BillId = {bill['id']}")
st = call("GET", "/api/patients/registration-status?uhid=" + A, token=desk)
check("ran out: renewal due", st.get("due") == "RENEW" and st.get("serviceId") == ren, st)
sql(f"UPDATE pat.Patient SET CreatedAt = DATEADD(month, -2, SYSUTCDATETIME()) WHERE Uhid = '{P}'")
st = call("GET", "/api/patients/registration-status?uhid=" + P, token=desk)
check("registered before the rule: no fee, valid from registration", st.get("due") is None and st.get("validTill"), st)

# ---- company referral letter
sql("INSERT core.Payer (PayerType, PayerTypeCode, Code, Name, LetterRequired, CreatedBy) VALUES ('CORP', 'CORP', 'CICORP', N'CI Corp', 1, 'ci')")
corp = int(sql("SELECT PayerId FROM core.Payer WHERE Code = 'CICORP'")[0])
orgs = call("GET", "/api/billing/payers?all=1", token=tok)
check("organisation: letter needed", any(o["id"] == corp and o.get("letterRequired") for o in orgs))
cp = {**base, "firstName": "Ravi", "lastName": "Jain", "gender": "M", "dob": "1980-02-02", "mobile": "9812345671", "payer": {"type": "CORP", "payerId": corp, "employeeCode": "E77"}}
r = call("POST", "/api/patients", {**base, "mobile": "9812345672", "letter": {"letterNo": "X1", "issueDate": D(0), "validTill": D(30)}}, desk, expect=400)
check("letter only for a company patient", "letter.letterNo" in r.get("errors", {}), r)
r = call("POST", "/api/patients", {**cp, "letter": {"letterNo": "X1", "issueDate": D(0), "validTill": D(-5)}}, desk, expect=400)
check("letter dates checked", "letter.validTill" in r.get("errors", {}), r)
C = call("POST", "/api/patients", cp, desk, expect=201)["uhid"]
q = call("POST", "/api/billing/quote", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}]}, desk)
check("no letter: cash bill", q["billType"] == "CASH" and "referral letter" in (q.get("billTypeNote") or ""), (q["billType"], q.get("billTypeNote")))
c = call("GET", "/api/patients/record?uhid=" + C, token=desk)
c["letter"] = {"letterNo": "loa/1", "issueDate": D(-1), "validTill": D(30), "sumInsured": 100000, "creditLimit": 500, "orgPercent": 80,
               "coversConsult": True, "coversServices": True, "employeeName": "Ravi Jain", "relation": "SPOUSE", "grade": "M2", "designation": "Manager", "policyHolder": "CI Corp Ltd"}
c["modificationReason"] = "Letter received"
call("PUT", "/api/patients/record?uhid=" + C, c, desk)
c = call("GET", "/api/patients/record?uhid=" + C, token=desk)
lt = c.get("letter") or {}
check("letter saved", lt.get("letterNo") == "LOA/1" and lt.get("creditLimit") == 500 and lt.get("designation") == "Manager" and lt.get("creditUsed") == 0, lt)
q = call("POST", "/api/billing/quote", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}]}, desk)
check("letter: company pays 80%", q["billType"] == "CREDIT" and q["creditAmount"] == 280 and q["patientAmount"] == 70 and q.get("letterNo") == "LOA/1", q)
b1 = call("POST", "/api/billing/bills", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}], "payments": [{"mode": "CASH", "amount": 70}]}, desk)
check("credit bill keeps the letter", b1["creditAmount"] == 280 and sql(f"SELECT LetterId FROM bill.Bill WHERE BillId = {b1['id']}")[0] == str(lt["id"]))
q = call("POST", "/api/billing/quote", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}]}, desk)
check("credit left on the letter", q["creditAmount"] == 220 and q["patientAmount"] == 130 and "220.00" in (q.get("billTypeNote") or ""), (q["creditAmount"], q.get("billTypeNote")))
ctx = call("GET", "/api/billing/context?uhid=" + C, token=desk)
check("context shows the letter", ctx.get("letterNo") == "LOA/1" and ctx.get("letterCreditLeft") == 220, ctx.get("letterNo"))
sql(f"UPDATE pat.PatientLetter SET CoversServices = 0 WHERE LetterId = {lt['id']}")
q = call("POST", "/api/billing/quote", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}]}, desk)
check("services not covered: the patient pays", q["billType"] == "CREDIT" and q["creditAmount"] == 0 and q["patientAmount"] == 350 and "does not cover" in (q.get("billTypeNote") or ""), (q["creditAmount"], q.get("billTypeNote")))
sql(f"UPDATE pat.PatientLetter SET CoversServices = 1, ValidTill = DATEADD(day, -1, CAST(GETDATE() AS date)) WHERE LetterId = {lt['id']}")
q = call("POST", "/api/billing/quote", {"uhid": C, "lines": [{"serviceId": cbc, "qty": 1}]}, desk)
check("letter ran out: cash bill", q["billType"] == "CASH" and "ran out" in (q.get("billTypeNote") or ""), q.get("billTypeNote"))
ls = call("GET", "/api/patients/letters?uhid=" + C, token=desk)
check("letters list", len(ls) == 1 and ls[0]["creditUsed"] == 280, ls)
call("POST", f"/api/patients/letters/cancel?id={lt['id']}", {"reason": ""}, desk, expect=400)
call("POST", f"/api/patients/letters/cancel?id={lt['id']}", {"reason": "Wrong letter"}, desk, expect=204)
check("letter cancelled", call("GET", "/api/patients/letters?uhid=" + C, token=desk)[0]["status"] == "CANCELLED")
sql(f"UPDATE pat.PatientLetter SET Status = 'ACTIVE', ValidTill = DATEADD(day, 30, CAST(GETDATE() AS date)) WHERE LetterId = {lt['id']}")

# ---- old free-text "referred by" still shows as a referral
sql(f"UPDATE pat.Patient SET ReferredBy = N'Dr Old Style' WHERE Uhid = '{Q}'")
qq = call("GET", "/api/patients/record?uhid=" + Q, token=desk)
check("old referred-by kept", qq.get("referredBy") == "Dr Old Style" and qq.get("referrals") == [], (qq.get("referredBy"), qq.get("referrals")))

json.dump({"A": A, "B": B, "C": C, "P": P}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
