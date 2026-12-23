"""CI only: change 087 Front Office money against a fresh database (see db-test.yml)."""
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
desk_role = sql("SELECT TOP 1 r.Code FROM sec.Role r JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId AND rp.PermissionCode = 'patient.edit' WHERE r.Code <> 'ADMIN' ORDER BY r.RoleId")[0]
desk = user("cidesk", desk_role)
check("front desk role can record deaths", sql(f"SELECT COUNT(*) FROM sec.RolePermission rp JOIN sec.Role r ON r.RoleId = rp.RoleId WHERE r.Code = '{desk_role}' AND rp.PermissionCode = 'patient.deceased'")[0] == "1")
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIMERGE', N'CI merge', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('patient.merge'), ('patient.view')) v(p) WHERE Code = 'CIMERGE';")
merger = user("cimerge", "CIMERGE")

dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
beds = [int(x) for x in sql("SELECT BedId FROM ipd.Bed WHERE Code LIKE 'CIW-101-%' ORDER BY Code")]
bt = int(sql("SELECT BedTypeId FROM ipd.BedType WHERE Code = 'BTCI'")[0])
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
billing_role = sql("SELECT TOP 1 r.Code FROM sec.Role r JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId AND rp.PermissionCode = 'bill.create' WHERE r.Code <> 'ADMIN' ORDER BY r.RoleId")[0]
cashier = user("cicash", billing_role)
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIMGR', N'CI billing manager', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('bill.view'), ('bill.discount.approve')) v(p) WHERE Code = 'CIMGR';")
mgr = user("cimgr", "CIMGR")
mgr_role = int(sql("SELECT RoleId FROM sec.Role WHERE Code = 'CIMGR'")[0])
P = sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND IsDeceased = 0 ORDER BY PatientId DESC")[0]
pid = int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{P}'")[0])
# two OP bills straight in the database: one with money due, one paid in cash
sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, CreatedBy)
      VALUES ('OPB/CI/1', {fac}, {pid}, 500, 0, 0, 0, 500, 0, 0, 500, 'ci'), ('OPB/CI/2', {fac}, {pid}, 800, 0, 0, 0, 800, 800, 0, 0, 'ci'), ('OPB/CI/3', {fac}, {pid}, 300, 0, 0, 0, 300, 0, 0, 300, 'ci');
    INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, ReceivedBy) SELECT BillId, 'RCT/CI/1', 'CASH', 800, 'ci' FROM bill.Bill WHERE BillNo = 'OPB/CI/2';""")
b1, b2, b3 = [int(sql(f"SELECT BillId FROM bill.Bill WHERE BillNo = 'OPB/CI/{i}'")[0]) for i in (1, 2, 3)]

# ---- advance
call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 0, "mode": "CASH"}, cashier, expect=400)
call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 1000, "mode": "UPI"}, cashier, expect=400)
call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 1000, "mode": "CASH"}, mgr, expect=403)
r1 = call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 5000, "mode": "CASH", "purpose": "PRE_ADMISSION", "remarks": "For surgery"}, cashier)
r2 = call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 2000, "mode": "UPI", "reference": "UPI123"}, cashier)
check("advance received", r1["receiptNo"].startswith("ADV/") and r2["balance"] == 7000, (r1, r2))
call("POST", "/api/fo/advance/apply", {"uhid": P, "billId": b1, "amount": 600}, cashier, expect=400)
ap = call("POST", "/api/fo/advance/apply", {"uhid": P, "billId": b1, "amount": 500}, cashier)
check("bill paid from the advance", sql(f"SELECT CONCAT(CAST(PaidAmount AS int), '|', CAST(DueAmount AS int)) FROM bill.Bill WHERE BillId = {b1}")[0] == "500|0"
      and sql(f"SELECT Mode FROM bill.Payment WHERE BillId = {b1}")[0] == "ADVANCE", ap)
ap3 = call("POST", "/api/fo/advance/apply", {"uhid": P, "billId": b3, "amount": 300}, cashier)
acc = call("GET", f"/api/fo/advance?uhid={P}", token=cashier)
check("account", acc["balance"] == 6200 and len(acc["ledger"]) == 4 and acc["dueBills"] == [], acc["balance"])
r3 = call("POST", "/api/fo/advance/receive", {"uhid": P, "amount": 100, "mode": "CASH"}, cashier)
call("POST", f"/api/fo/advance/cancel?id={r3['id']}", {}, tok, expect=400)
call("POST", f"/api/fo/advance/cancel?id={r3['id']}", {"reason": "Typed twice"}, tok, expect=204)
check("receipt cancelled", call("GET", f"/api/fo/advance?uhid={P}", token=cashier)["balance"] == 6200)
# ---- cancel a bill paid from the advance: the money comes back; a bill paid in cash: a refund to approve
call("PUT", f"/api/billing/bills/cancel?id={b3}", {"reason": "Test not done"}, tok)
check("back to the advance", call("GET", f"/api/fo/advance?uhid={P}", token=cashier)["balance"] in (6500, 4500))
call("PUT", f"/api/billing/bills/cancel?id={b2}", {"reason": "Wrong patient billed"}, tok)
rf = call("GET", "/api/fo/refunds", token=cashier)
billref = [r for r in rf if r["billNo"] == "OPB/CI/2"]
check("refund made for the cash bill", len(billref) == 1 and billref[0]["status"] == "PENDING" and billref[0]["amount"] == 800, rf)

# ---- refund of the advance and the matrix
call("POST", "/api/fo/refunds/rules", {"tiers": [{"upTo": 1000, "roleIds": [mgr_role]}, {"upTo": None, "roleIds": []}]}, tok, expect=400)
call("POST", "/api/fo/refunds/rules", {"tiers": [{"upTo": 1000, "roleIds": [mgr_role]}]}, mgr, expect=403)
call("POST", "/api/fo/refunds/rules", {"tiers": [{"upTo": 1000, "roleIds": [mgr_role]}]}, tok, expect=204)
bal = call("GET", f"/api/fo/advance?uhid={P}", token=cashier)["available"]
call("POST", "/api/fo/refunds/request", {"uhid": P, "source": "ADVANCE", "amount": bal + 1, "reason": "x"}, cashier, expect=400)
call("POST", "/api/fo/refunds/request", {"uhid": P, "source": "ADVANCE", "amount": 500}, cashier, expect=400)
small = call("POST", "/api/fo/refunds/request", {"uhid": P, "source": "ADVANCE", "amount": 700, "reason": "Surgery postponed"}, cashier)
big = call("POST", "/api/fo/refunds/request", {"uhid": P, "source": "ADVANCE", "amount": 1500, "reason": "Surgery postponed"}, cashier)
acc = call("GET", f"/api/fo/advance?uhid={P}", token=cashier)
check("held for refunds", acc["held"] == 2200 and acc["available"] == acc["balance"] - 2200, acc)
t = call("GET", "/api/tasks?keys=fo.refunds", token=mgr)
check("task: refunds for me", t.get("fo.refunds") == 1, t)
mine = call("GET", "/api/fo/refunds?view=mine", token=mgr)
check("mine", [r["id"] for r in mine] == [small["id"]], mine)
call("POST", f"/api/fo/refunds/decide?id={big['id']}", {"action": "approve"}, mgr, expect=403)
call("POST", f"/api/fo/refunds/decide?id={small['id']}", {"action": "approve"}, cashier, expect=403)
call("POST", f"/api/fo/refunds/decide?id={small['id']}", {"action": "reject"}, mgr, expect=400)
call("POST", f"/api/fo/refunds/decide?id={small['id']}", {"action": "approve", "note": "ok"}, mgr, expect=204)
call("POST", f"/api/fo/refunds/decide?id={big['id']}", {"action": "reject", "note": "Talk to the patient first"}, tok, expect=204)
call("POST", f"/api/fo/refunds/pay?id={big['id']}", {"mode": "CASH"}, cashier, expect=400)
before = call("GET", f"/api/fo/advance?uhid={P}", token=cashier)["balance"]
pay = call("POST", f"/api/fo/refunds/pay?id={small['id']}", {"mode": "CASH"}, cashier)
after = call("GET", f"/api/fo/advance?uhid={P}", token=cashier)
check("refund paid from the advance", pay["refundNo"].startswith("RFN/") and after["balance"] == before - 700 and after["held"] == 0, (pay, after["balance"], before))
# the cash bill: approve, keep as advance
call("POST", f"/api/fo/refunds/decide?id={billref[0]['id']}", {"action": "approve"}, tok, expect=204)
kp = call("POST", f"/api/fo/refunds/pay?id={billref[0]['id']}", {"toAdvance": True}, cashier)
check("bill refund kept as advance", call("GET", f"/api/fo/advance?uhid={P}", token=cashier)["balance"] == after["balance"] + 800, kp)
t = call("GET", "/api/tasks?keys=fo.refundpay", token=cashier)
check("nothing left to pay", t.get("fo.refundpay") == 0, t)

# ---- move to the admission
call("POST", "/api/fo/advance/transfer", {"uhid": P, "amount": 100}, cashier, expect=400)
call("POST", "/api/ipd/admissions", {"uhid": P, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": beds[0], "diagnosis": "CI", "deposit": {"mode": "CASH", "amount": 1000}}, tok)
x = call("POST", "/api/fo/advance/transfer", {"uhid": P, "amount": 1000}, cashier)
check("moved to the IP deposit", x["depositNo"].startswith("DEP/") and sql(f"SELECT COUNT(*) FROM ipd.Deposit WHERE ReceiptNo = '{x['depositNo']}' AND Mode = 'ADVANCE'")[0] == "1", x)
day = call("GET", "/api/fo/advance/day", token=cashier)
check("day list", len(day["rows"]) >= 6 and len(day["refunds"]) == 1, (len(day["rows"]), day["refunds"]))

# ---- prices and estimates
setup = call("GET", "/api/fo/prices/setup", token=cashier)
check("price setup", any(b["id"] == bt for b in setup["bedTypes"]) and setup["doctors"], setup["bedTypes"])
sql(f"INSERT bill.ServiceRate (ServiceId, WardClassCode, Price) VALUES ({cbc}, 'GENERAL', 420)")
pl = call("GET", "/api/fo/prices?q=Complete%20blood", token=cashier)
row = [r for r in pl["rows"] if r["id"] == cbc][0]
check("price list by ward class", row["op"] == 350 and row["byClass"].get("GENERAL") == 420, row)
stay = call("GET", f"/api/fo/prices/stay?bedTypeId={bt}&days=3", token=cashier)
check("stay lines", stay and stay[0]["qty"] == 3 and stay[0]["rate"] == 1200, stay)
pf = call("GET", f"/api/fo/prices/for?bedTypeId={bt}&ids={cbc}", token=cashier)
check("priced for the room", pf[0]["price"] == 420, pf)
est = {"kind": "SURGERY", "uhid": P, "title": "Lap cholecystectomy", "doctorId": doc, "bedTypeId": bt, "wardDays": 3, "contingencyPercent": 10,
       "lines": stay + [{"section": "INVESTIGATION", "serviceId": cbc, "name": "CBC", "qty": 2, "rate": 420}, {"section": "PROCEDURE", "name": "Surgeon's fee", "qty": 1, "rate": 25000}]}
call("POST", "/api/fo/estimate", dict(est, lines=[]), cashier, expect=400)
call("POST", "/api/fo/estimate", dict(est, kind="X"), cashier, expect=400)
e = call("POST", "/api/fo/estimate", est, cashier)
check("estimate", e["estimateNo"].startswith("EST/") and e["total"] == round((3600 + 840 + 25000) * 1.1), e)
e2 = call("POST", "/api/fo/estimate", {"kind": "MEDICAL", "patientName": "Walk-in enquiry", "mobile": "9829099999", "title": "Dengue management", "contingencyPercent": 0,
          "lines": [{"section": "OTHER", "name": "Medicines (lump sum)", "qty": 1, "rate": 8000}]}, cashier)
g = call("GET", f"/api/fo/estimate?id={e['id']}", token=cashier)
check("estimate read", g["estimate"]["uhid"] == P and len(g["lines"]) == 3 and g["estimate"]["bedType"] == "CI general bed", g["estimate"])
call("POST", f"/api/fo/estimate?id={e['id']}", dict(est, contingencyPercent=0), cashier)
lst = call("GET", "/api/fo/estimates", token=cashier)
check("estimates list", len(lst) == 2 and [x for x in lst if x["id"] == e["id"]][0]["total"] == 29440, lst)
call("POST", f"/api/fo/estimate/cancel?id={e2['id']}", {"reason": "Not needed"}, cashier, expect=204)
call("POST", f"/api/fo/estimate?id={e2['id']}", est, cashier, expect=400)

json.dump({"p": P, "est": e["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
