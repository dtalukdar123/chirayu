"""CI only: change 095 OP pharmacy against a fresh database (see db-test.yml)."""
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
ph = int(sql("SELECT TOP 1 StoreId FROM scm.StockBatch WHERE BatchNo = 'B-EARLY'")[0])
tab = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0001'")[0])
sql("IF NOT EXISTS (SELECT 1 FROM emr.Drug WHERE Code = 'DRGCI1') INSERT emr.Drug (Code, Name, Generic, CreatedBy) VALUES ('DRGCI1', N'Pantocid 40 (CI)', N'Pantoprazole', 'ci')")
drug = int(sql("SELECT DrugId FROM emr.Drug WHERE Code = 'DRGCI1'")[0])
sql(f"UPDATE scm.Item SET DrugId = {drug}, OpDiscountPercent = 10, GstPercent = 12 WHERE ItemId = {tab}")
cat = sql("SELECT TOP 1 CategoryId FROM scm.ItemCategory WHERE ItemType = 'DRUG'")[0]
sql(f"INSERT scm.Item (Code, Name, GenericName, CategoryId, PurchaseUom, PackSize, IssueUom, ScheduleCode, CreatedBy) VALUES ('ITMCI0009', N'Alprax 0.25 mg tablet', N'Alprazolam', {cat}, 'STRIP', 10, 'TAB', 'H1', 'ci')")
h1 = int(sql("SELECT ItemId FROM scm.Item WHERE Code = 'ITMCI0009'")[0])
sql(f"INSERT scm.StockBatch (StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty) VALUES ({ph}, {h1}, 'H-1', DATEADD(month, 12, CAST(GETDATE() AS date)), 5.00, 2.00, 50)")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIPHM', N'CI pharmacist', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('phm.sale'), ('patient.view'), ('bill.view')) v(p) WHERE Code = 'CIPHM';")
phm = user("ciph", "CIPHM")
sql(f"INSERT scm.UserStore (UserId, StoreId) SELECT UserId, {ph} FROM sec.AppUser WHERE Username = 'ciph'")
docu = user("cidoc", "DOCTOR") if int(sql("SELECT COUNT(*) FROM sec.Role WHERE Code = 'DOCTOR'")[0]) else None
if docu is None:
    sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIDR', N'CI doctor', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('emr.write'), ('emr.view')) v(p) WHERE Code = 'CIDR';")
    docu = user("cidoc", "CIDR")
sql(f"UPDATE opd.Doctor SET UserId = (SELECT UserId FROM sec.AppUser WHERE Username = 'cidoc') WHERE DoctorId = {doc}")
check("permission given to pharmacy roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission WHERE PermissionCode = 'phm.sale'")[0]) >= 2)

# ---- a finalised OPD prescription for P
bill = call("POST", "/api/billing/bills", {"uhid": P, "lines": [{"consultDoctorId": doc, "qty": 1}], "payments": [], "allowDue": True, "remarks": "CI"}, tok)
visit = [l["visitId"] for l in bill["lines"] if l.get("visitId")][0]
pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{P}'")[0]
sql(f"INSERT emr.Encounter (VisitId, PatientId, DoctorId, FacilityId, Status, CreatedBy, FinalisedAt, FinalisedBy) VALUES ({visit}, {pid}, {doc}, {fac}, 'FINAL', 'ci', SYSUTCDATETIME(), 'ci')")
enc = int(sql(f"SELECT EncounterId FROM emr.Encounter WHERE VisitId = {visit}")[0])
sql(f"INSERT emr.EncounterMedicine (EncounterId, [LineNo], DrugId, DrugName, Dose, Days, Qty) VALUES ({enc}, 1, {drug}, N'Pantocid 40 (CI)', N'1 tab', 6, 6)")

# ---- stores, items
st = call("GET", "/api/phm/stores", token=phm)
check("pharmacist's pharmacy", [s["id"] for s in st] == [ph], st)
items = call("GET", f"/api/phm/items?storeId={ph}&q=Pantocid", token=phm)
it = next((x for x in items if x["id"] == tab), {})
check("item: first-expiry rate, stock, OP discount", it.get("rate") == 10 and it.get("stock") == 104 and it.get("maxDiscount") == 10 and it.get("gstPercent") == 12, it)

# ---- prescription review and query
lst = call("GET", f"/api/phm/rx-list?date={D(0)}", token=phm)
check("prescription listed to review", any(r["encounterId"] == enc and r["status"] == "NEW" for r in lst), lst)
rx = call("GET", f"/api/phm/rx?encounterId={enc}&storeId={ph}", token=phm)
check("medicine matched to the item", rx["medicines"][0].get("itemId") == tab and rx["medicines"][0].get("stock") == 104, rx["medicines"])
call("POST", f"/api/phm/rx/act?encounterId={enc}", {"action": "QUERY"}, phm, expect=400)
call("POST", f"/api/phm/rx/act?encounterId={enc}", {"action": "QUERY", "text": "6 days of pantoprazole: before food?"}, phm)
sale = {"storeId": ph, "uhid": P, "encounterId": enc, "lines": [{"itemId": tab, "qty": 6, "discountPercent": 5}]}
call("POST", "/api/phm/sale", {**sale, "payments": [{"mode": "CASH", "amount": 61}]}, phm, expect=409)
qs = call("GET", "/api/phm/rx-queries", token=docu)
check("doctor sees the query", any(x["encounterId"] == enc and x["status"] == "QUERY" for x in qs), qs)
call("POST", f"/api/phm/rx/reply?encounterId={enc}", {"reply": ""}, docu, expect=400)
call("POST", f"/api/phm/rx/reply?encounterId={enc}", {"reply": "Yes, before breakfast"}, docu, expect=204)
check("answered", call("GET", f"/api/phm/rx?encounterId={enc}", token=phm)["head"]["status"] == "ANSWERED")

# ---- quote, discount, schedule H1
q = call("POST", "/api/phm/sale", {**sale, "quote": True}, phm)
check("first expiry, split over batches", [(l["batchNo"], l["qty"], l["rate"]) for l in q["lines"]] == [("B-EARLY", 4, 10), ("B-LATE", 2, 12)], q["lines"])
check("totals: discount, round-off, GST included", q["gross"] == 64 and q["net"] == 61 and abs(q["roundOff"] - 0.2) < 0.001 and q["patientAmount"] == 61 and q["gstIncluded"] > 6, q)
call("POST", "/api/phm/sale", {**sale, "quote": True, "lines": [{"itemId": tab, "qty": 1, "discountPercent": 20}]}, phm, expect=400)
call("POST", "/api/phm/sale", {"storeId": ph, "uhid": Q, "quote": True, "lines": [{"itemId": h1, "qty": 2}]}, phm, expect=400)
qh = call("POST", "/api/phm/sale", {"storeId": ph, "uhid": Q, "quote": True, "lines": [{"itemId": h1, "qty": 2}], "prescriberName": "Dr Outside", "prescriberRegNo": "RMC-123"}, phm)
check("H1 with prescriber", qh["net"] == 10, qh)
call("POST", "/api/phm/sale", {**sale, "uhid": Q, "quote": True}, phm, expect=400)

# ---- sell
call("POST", "/api/phm/sale", {**sale, "payments": [{"mode": "CASH", "amount": 60}]}, phm, expect=400)
s = call("POST", "/api/phm/sale", {**sale, "payments": [{"mode": "CARD", "amount": 61, "reference": "8899", "cardType": "DEBIT", "bankName": "SBI", "terminalId": "T1"}]}, phm)
h = s["head"]
check("pharmacy bill saved", h["billNo"].startswith("PHB/") and h["netAmount"] == 61 and h["paidAmount"] == 61 and len(s["lines"]) == 2 and s["payments"][0]["cardType"] == "DEBIT", h)
stock = sql(f"SELECT BatchNo + ':' + CAST(CAST(Qty AS int) AS varchar) FROM scm.StockBatch WHERE ItemId = {tab} AND StoreId = {ph} ORDER BY BatchNo")
check("stock taken by first expiry", stock == ["B-EARLY:0", "B-LATE:98"], stock)
check("prescription dispensed", call("GET", f"/api/phm/rx?encounterId={enc}", token=phm)["head"]["status"] == "DISPENSED")
check("stock ledger", int(sql(f"SELECT COUNT(*) FROM scm.StockTxn WHERE RefType = 'OPSALE' AND RefId = {h['id']}")[0]) == 2)
s2 = call("POST", "/api/phm/sale", {"storeId": ph, "uhid": Q, "lines": [{"itemId": h1, "qty": 2}], "prescriberName": "Dr Outside", "prescriberRegNo": "RMC-123", "payments": [{"mode": "CASH", "amount": 10}]}, phm)
reg = call("GET", f"/api/phm/h1-register?storeId={ph}", token=phm)
check("H1 register", any(r["billNo"] == s2["head"]["billNo"] and r["prescriber"] == "Dr Outside" and r["regNo"] == "RMC-123" for r in reg), reg)
sales = call("GET", f"/api/phm/sales?storeId={ph}", token=phm)
check("sales list", {x["billNo"] for x in sales} >= {h["billNo"], s2["head"]["billNo"]}, [x["billNo"] for x in sales])
call("PUT", f"/api/billing/bills/cancel?id={h['id']}", {"reason": "Wrong test"}, tok, expect=409)

# ---- return
late = [l for l in s["lines"] if l["batchNo"] == "B-LATE"][0]
call("POST", f"/api/phm/sale/return?id={h['id']}", {"lines": [{"saleLineId": late["id"], "qty": 3}], "reason": "Not needed"}, phm, expect=400)
call("POST", f"/api/phm/sale/return?id={h['id']}", {"lines": [{"saleLineId": late["id"], "qty": 1}], "reason": ""}, phm, expect=400)
r = call("POST", f"/api/phm/sale/return?id={h['id']}", {"lines": [{"saleLineId": late["id"], "qty": 1}], "reason": "Course changed"}, phm)
check("return: value and refund", abs(r["amount"] - 11.4) < 0.001 and r["refundAmount"] == 11 and r["returnNo"].startswith("PSR/"), r)
check("stock back to the batch", sql(f"SELECT CAST(Qty AS int) FROM scm.StockBatch WHERE ItemId = {tab} AND StoreId = {ph} AND BatchNo = 'B-LATE'")[0] == "99")
check("refund waits for approval", sql(f"SELECT Status FROM bill.Refund WHERE RefundId = {r['refundId']}")[0] == "PENDING")

# ---- company credit with a letter that covers pharmacy
sql("INSERT core.Payer (PayerType, PayerTypeCode, Code, Name, LetterRequired, CreatedBy) VALUES ('CORP', 'CORP', 'CIPH', N'CI Pharma Corp', 1, 'ci')")
corp = int(sql("SELECT PayerId FROM core.Payer WHERE Code = 'CIPH'")[0])
pat = {"firstName": "Anil", "lastName": "Shah", "gender": "M", "dob": "1975-03-03", "nationality": "IN", "mobile": "9811112222",
       "address": {"line1": "1 Station Rd", "city": "Jaipur", "stateCode": "RJ", "countryCode": "IN"}, "payer": {"type": "CORP", "payerId": corp}, "kin": [], "identifiers": [],
       "letter": {"letterNo": "PH-1", "issueDate": D(0), "validTill": D(30), "orgPercent": 90, "creditLimit": 1000, "coversConsult": True, "coversServices": True, "coversPharmacy": True}}
C = call("POST", "/api/patients", pat, tok, expect=201)["uhid"]
qc = call("POST", "/api/phm/sale", {"storeId": ph, "uhid": C, "quote": True, "lines": [{"itemId": tab, "qty": 10}]}, phm)
check("letter covers pharmacy: credit bill", qc["billType"] == "CREDIT" and qc["net"] == 120 and qc["creditAmount"] == 108 and qc["patientAmount"] == 12 and qc["letterNo"] == "PH-1", qc)
sc = call("POST", "/api/phm/sale", {"storeId": ph, "uhid": C, "lines": [{"itemId": tab, "qty": 10}], "payments": [{"mode": "CASH", "amount": 12}]}, phm)
check("credit sale saved", sc["head"]["billType"] == "CREDIT" and sc["head"]["creditAmount"] == 108 and sc["head"]["letterNo"] == "PH-1", sc["head"])
sql("UPDATE pat.PatientLetter SET CoversPharmacy = 0 WHERE LetterNo = 'PH-1'")
qc = call("POST", "/api/phm/sale", {"storeId": ph, "uhid": C, "quote": True, "lines": [{"itemId": tab, "qty": 1}]}, phm)
check("letter not covering pharmacy: cash", qc["billType"] == "CASH" and "does not cover pharmacy" in (qc.get("note") or ""), qc)

# ---- not assigned to the pharmacy
sql("DELETE scm.UserStore WHERE UserId = (SELECT UserId FROM sec.AppUser WHERE Username = 'ciph')")
call("GET", f"/api/phm/items?storeId={ph}&q=Pantocid", token=phm, expect=409)
sql(f"INSERT scm.UserStore (UserId, StoreId) SELECT UserId, {ph} FROM sec.AppUser WHERE Username = 'ciph'")
call("GET", f"/api/phm/sales?storeId={ph}", token=docu, expect=403)

json.dump({"enc": enc, "bill": h["id"], "P": P, "C": C, "ph": ph}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
