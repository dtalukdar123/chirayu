"""CI only: change 090 health plans against a fresh database (see db-test.yml)."""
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
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIDESK', N'CI plan desk', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('plan.enrol'), ('bill.create'), ('bill.view'), ('patient.view')) v(p) WHERE Code = 'CIDESK';")
desk = user("cidesk", "CIDESK")
check("plan.manage given to billing masters roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission WHERE PermissionCode = 'plan.manage'")[0]) > 0)

# ---- create plan
ben = [{"kind": "FREE", "serviceId": cbc, "quantity": 1}, {"kind": "DISCOUNT", "groupCode": "LAB", "pct": 10}, {"kind": "DISCOUNT", "pct": 5}, {"kind": "WALLET", "amount": 300}]
plan = {"code": "ci-fam", "name": "CI Family", "fee": 1000, "validityMonths": 12, "maxMembers": 2, "description": "CI", "terms": "Not refundable after use", "benefits": ben}
call("POST", "/api/plans", plan, desk, expect=403)
call("POST", "/api/plans", {**plan, "benefits": [{"kind": "FREE", "quantity": 2}]}, tok, expect=400)
call("POST", "/api/plans", {**plan, "benefits": []}, tok, expect=400)
pid = call("POST", "/api/plans", plan, tok)["id"]
call("POST", "/api/plans", {**plan, "name": "Again"}, tok, expect=400)              # same code
pl = [p for p in call("GET", "/api/plans", token=desk) if p["id"] == pid][0]
check("plan saved", pl["code"] == "CI-FAM" and len(pl["benefits"]) == 4 and pl["benefits"][1]["groupName"], pl)
pid2 = call("POST", "/api/plans", {"code": "CI-SOLO", "name": "CI Solo", "fee": 0, "validityMonths": 6, "maxMembers": 1, "benefits": [{"kind": "DISCOUNT", "pct": 20}]}, tok)["id"]

# ---- enrol
call("POST", "/api/plans/enrol", {"uhid": P, "planId": pid, "members": [{"uhid": Q, "relation": "SPOUSE"}, {"uhid": R, "relation": "SON"}], "mode": "CASH"}, desk, expect=400)   # 3 > 2
call("POST", "/api/plans/enrol", {"uhid": P, "planId": pid, "members": [{"uhid": Q, "relation": "SPOUSE"}], "mode": "UPI"}, desk, expect=400)   # no reference
e1 = call("POST", "/api/plans/enrol", {"uhid": P, "planId": pid, "members": [{"uhid": Q, "relation": "SPOUSE"}], "mode": "CASH"}, desk)
check("enrolled", e1["enrolmentNo"].startswith("HP/") and e1["receiptNo"].startswith("HPF/"), e1)
call("POST", "/api/plans/enrol", {"uhid": Q, "planId": pid, "mode": "CASH"}, desk, expect=400)   # Q is already in this plan
fp = call("GET", f"/api/plans/for-patient?uhid={Q}", token=desk)
check("plan covers the spouse", len(fp["plans"]) == 1 and fp["plans"][0]["relation"] == "SPOUSE" and fp["plans"][0]["enrolment"]["wallet"] == 300, fp)
eid = e1["id"]

# ---- benefits on OP bills
line2 = [{"serviceId": cbc, "qty": 2}]
q = call("POST", "/api/billing/quote", {"uhid": Q, "lines": line2, "planEnrolmentId": eid}, desk)
check("quote: 1 free + 10% on the other", q["discountAmount"] == 385 and q["netAmount"] == 315 and q["planWallet"] == 300 and q["planNo"] == e1["enrolmentNo"], q)
call("POST", "/api/billing/quote", {"uhid": Q, "lines": line2, "planEnrolmentId": eid, "discountAmount": 50}, desk, expect=400)
call("POST", "/api/billing/quote", {"uhid": R, "lines": line2, "planEnrolmentId": eid}, desk, expect=400)   # not a member
b1 = call("POST", "/api/billing/bills", {"uhid": Q, "lines": line2, "planEnrolmentId": eid, "planWalletAmount": 300, "payments": [{"mode": "CASH", "amount": 15}]}, desk)
check("bill with plan and wallet", b1["netAmount"] == 315 and b1["paidAmount"] == 315 and b1["dueAmount"] == 0 and (b1["discountReason"] or "").startswith("Health plan")
      and sorted(p["mode"] for p in b1["payments"]) == ["CASH", "WALLET"], b1)
d = call("GET", f"/api/plans/enrolment?id={eid}", token=desk)
free = [b for b in d["benefits"] if b["kind"] == "FREE"][0]
check("ledger: free used, wallet spent", free["usedQty"] == 1 and free["leftQty"] == 0 and d["enrolment"]["wallet"] == 0 and len(d["usage"]) == 2 and d["enrolment"]["benefitGiven"] == 385, d)
q2 = call("POST", "/api/billing/quote", {"uhid": P, "lines": [{"serviceId": cbc, "qty": 1}], "planEnrolmentId": eid}, desk)
check("free used up: 10% now", q2["discountAmount"] == 35 and q2["planWallet"] == 0, q2)
call("POST", "/api/billing/bills", {"uhid": P, "lines": [{"serviceId": cbc, "qty": 1}], "planEnrolmentId": eid, "planWalletAmount": 10, "payments": [{"mode": "CASH", "amount": 305}]}, desk, expect=400)

# ---- cancel the bill: benefits and wallet back, only the cash is refunded
call("PUT", f"/api/billing/bills/cancel?id={b1['id']}", {"reason": "Wrong test"}, tok)
d = call("GET", f"/api/plans/enrolment?id={eid}", token=desk)
free = [b for b in d["benefits"] if b["kind"] == "FREE"][0]
check("cancelled bill gives back", free["leftQty"] == 1 and d["enrolment"]["wallet"] == 300 and all(u["status"] == "REVERSED" for u in d["usage"]), d)
rf = [r for r in call("GET", "/api/fo/refunds", token=tok) if r["billNo"] == b1["billNo"]]
check("refund only for the cash part", len(rf) == 1 and rf[0]["amount"] == 15, rf)

# ---- pay a due bill from the wallet
b2 = call("POST", "/api/billing/bills", {"uhid": P, "lines": [{"serviceId": cbc, "qty": 1}], "payments": [], "allowDue": True, "remarks": "Pay later"}, desk)
call("POST", "/api/plans/wallet/pay", {"enrolmentId": eid, "uhid": P, "billId": b2["id"], "amount": 400}, desk, expect=400)
wp = call("POST", "/api/plans/wallet/pay", {"enrolmentId": eid, "uhid": P, "billId": b2["id"], "amount": 200}, desk)
check("paid from the wallet", wp["walletLeft"] == 100 and sql(f"SELECT DueAmount FROM bill.Bill WHERE BillId = {b2['id']}")[0] == "150.00", wp)
w = call("GET", f"/api/plans/wallet?uhid={P}", token=desk)
check("patient wallet view", len(w["plans"]) == 1 and any(l["pot"] == "PLAN" and l["kind"] == "USE" for l in w["ledger"]) and len(w["dueBills"]) == 1, w)

# ---- renew, cancel the renewal with a fee refund
call("POST", "/api/plans/enrol", {"uhid": Q, "planId": pid, "renewOf": eid, "mode": "CASH"}, desk, expect=400)   # renew for the main member
rn = call("POST", "/api/plans/enrol", {"uhid": P, "planId": pid, "renewOf": eid, "members": [{"uhid": Q, "relation": "SPOUSE"}], "mode": "CARD", "reference": "4421"}, desk)
check("renewal starts after the term", rn["startDate"] > e1["endDate"], rn)
call("POST", "/api/plans/enrol", {"uhid": P, "planId": pid, "renewOf": eid, "mode": "CASH"}, desk, expect=400)   # renewed already
call("POST", f"/api/plans/cancel?id={rn['id']}", {"reason": "x", "refundAmount": 0}, desk, expect=400)
call("POST", f"/api/plans/cancel?id={rn['id']}", {"reason": "Changed mind", "refundAmount": 2000}, desk, expect=400)
call("POST", f"/api/plans/cancel?id={rn['id']}", {"reason": "Changed mind", "refundAmount": 500}, desk, expect=204)
rf = [r for r in call("GET", "/api/fo/refunds", token=tok) if r["source"] == "PLAN"]
check("plan fee refund to approve", len(rf) == 1 and rf[0]["amount"] == 500 and rf[0]["status"] == "PENDING", rf)
call("POST", "/api/billing/quote", {"uhid": P, "lines": line2, "planEnrolmentId": rn["id"]}, desk, expect=400)   # cancelled

# ---- a second plan for R, the lists
e3 = call("POST", "/api/plans/enrol", {"uhid": R, "planId": pid2}, desk)
check("free plan needs no fee", e3.get("receiptNo") is None, e3)
ls = call("GET", "/api/plans/enrolments?state=ACTIVE", token=desk)
check("ledger list", len(ls["items"]) == 2 and ls["counts"]["active"] == 2 and ls["counts"]["members"] == 3, ls)
ls = call("GET", "/api/plans/enrolments?state=CANCELLED", token=desk)
check("cancelled list", len(ls["items"]) == 1 and ls["items"][0]["id"] == rn["id"], ls["items"])
sm = call("GET", "/api/plans/summary", token=desk)
fam = [r for r in sm["rows"] if r["planId"] == pid][0]
check("summary", fam["enrolled"] == 2 and fam["fees"] == 2000 and fam["walletUsed"] == 200, sm)
t = call("GET", "/api/tasks?keys=hp.active,hp.expiring", token=desk)
check("tasks", t.get("hp.active") == 3 and t.get("hp.expiring") == 0, t)
call("POST", "/api/plans", {**plan, "benefits": [{"kind": "DISCOUNT", "pct": 5}]}, tok, expect=400)   # used benefits stay
q3 = call("POST", "/api/billing/quote", {"uhid": R, "lines": line2, "planEnrolmentId": e3["id"]}, desk)
check("solo plan 20%", q3["discountAmount"] == 140, q3)

json.dump({"p": P, "q": Q, "eid": eid}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
