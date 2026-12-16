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


aid = admit(uhid, beds[0], 2000)
check("admitted", bool(aid), aid)

b0 = call("GET", f"/api/nursing/balance?admissionId={aid}", token=tok)
check("balance: advance 2000", b0["advance"] == 2000, b0)
check("balance: bed day charged", b0["charges"] >= 1200, b0)

ph = call("GET", f"/api/nursing/pharmacy?admissionId={aid}", token=tok)
store = ph["defaultStoreId"]
check("pharmacy: ward's default store is the selling pharmacy", store and any(s["id"] == store for s in ph["stores"]), ph)
check("pharmacy: cash patient pays on the account", ph["pharmacyMode"] == "ACCOUNT", ph)

items = call("GET", f"/api/nursing/pharmacy/items?storeId={store}&q=panto", token=tok)
tab = items[0]
check("items: rate is the first batch to expire (MRP 10)", tab["rate"] == 10 and tab["stock"] == 104 and tab["discountPercent"] == 10, tab)
can = call("GET", f"/api/nursing/pharmacy/items?storeId={store}&q=cannula", token=tok)[0]

# a doctor's line (charted) and a supply-only line
r = call("POST", "/api/nursing/med-grid", {"admissionId": aid, "storeId": store, "priority": "URGENT", "remarks": "CI", "lines": [
    {"itemId": tab["id"], "qty": 6, "dose": "1 tab", "routeCode": "ORAL", "frequencyCode": "BD", "days": 3},
    {"itemId": can["id"], "qty": 2}]}, tok)
check("med grid: request made on the account", r["payMode"] == "ACCOUNT" and r["indentNo"].startswith("IND/") and r["chartOrders"] == 1, r)
check("med grid: total = 6x10 less 10% + 2x45", abs(r["total"] - (54 + 90)) < 0.01, r)
meds = call("GET", f"/api/nursing/med-orders?admissionId={aid}", token=tok)
check("med grid: medicine on the chart", any(m["drugName"].startswith("Pantocid") for m in meds), meds)

b1 = call("GET", f"/api/nursing/balance?admissionId={aid}", token=tok)
check("balance: pharmacy charges counted at once", abs((b1["charges"] - b0["charges"]) - 144) < 0.01, (b0, b1))
check("balance: left = advance - patient share", abs(b1["balance"] - (b1["advance"] - b1["patientShare"])) < 0.01, b1)

# discount only for IP billing users, and only within the limit: the admin may
r2 = call("POST", "/api/nursing/med-grid", {"admissionId": aid, "storeId": store, "lines": [{"itemId": can["id"], "qty": 1, "discountPercent": 50}]}, tok)
check("med grid: admin can give a discount", abs(r2["total"] - 22.5) < 0.01, r2)

# services grid
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
pr = call("GET", f"/api/nursing/prices?admissionId={aid}&ids={cbc}", token=tok)
check("prices: CBC 350", pr and pr[0]["rate"] == 350, pr)
call("POST", "/api/nursing/service-grid", {"admissionId": aid, "lines": [{"serviceId": cbc, "qty": 2, "priority": "ROUTINE", "discountPercent": 10}]}, tok)
acc = call("GET", f"/api/ipbill/account?admissionId={aid}", token=tok)
cbcCharge = [c for c in acc["charges"] if c["serviceId"] == cbc and c["status"] == "ACTIVE"]
check("service grid: charged at once with discount (700 less 10% = 630)", cbcCharge and cbcCharge[0]["grossAmount"] == 630 and cbcCharge[0]["discountAmount"] == 70, cbcCharge)
pharm = [c for c in acc["charges"] if c["source"] == "PHARM" and c["status"] == "ACTIVE"]
check("account: three pharmacy charges", len(pharm) == 3, pharm)

# the pharmacy issues: 4 from the early batch + 1 from the late one, closes the 6th; cannulas in full
lst = call("GET", f"/api/pharmacy/indents?storeId={store}", token=tok)
check("pharmacy list: two open requests, urgent first", len(lst) == 2 and lst[0]["priority"] == "URGENT", lst)
ind = call("GET", f"/api/pharmacy/indent?id={r['indentId']}", token=tok)
lt = [l for l in ind["lines"] if l["itemName"].startswith("Pantocid")][0]
lc = [l for l in ind["lines"] if l["itemName"].startswith("IV cannula")][0]
check("indent: batches first expiry first", [b["batchNo"] for b in lt["batches"]] == ["B-EARLY", "B-LATE"], lt["batches"])
ind = call("POST", f"/api/pharmacy/indent/issue?id={r['indentId']}", {"lines": [{"lineId": lt["id"], "qty": 5, "closeRest": True}, {"lineId": lc["id"], "qty": 2, "closeRest": False}]}, tok)
lt = [l for l in ind["lines"] if l["id"] == lt["id"]][0]
check("issue: request issued", ind["status"] == "ISSUED", ind["status"])
check("issue: line cut to 5, amount 4x10 + 1x12 less 10% = 46.80", lt["qty"] == 5 and lt["issuedQty"] == 5 and abs(lt["amount"] - 46.8) < 0.01, lt)
stock = sql(f"SELECT BatchNo + ':' + CAST(CAST(Qty AS int) AS varchar) FROM scm.StockBatch WHERE ItemId = {tab['id']} ORDER BY BatchNo")
check("issue: stock left B-EARLY 0, B-LATE 99", stock == ["B-EARLY:0", "B-LATE:99"], stock)
ch = sql(f"SELECT CAST(Qty AS varchar) + '|' + CAST(GrossAmount AS varchar) + '|' + CAST(DiscountAmount AS varchar) FROM bill.IpCharge WHERE IpChargeId = (SELECT IpChargeId FROM ipd.PharmacyIndentLine WHERE LineId = {lt['id']})")
check("issue: account charge follows (5 | 46.80 | 5.20)", ch == ["5|46.80|5.20"], ch)
led = sql(f"SELECT COUNT(*) FROM scm.StockTxn WHERE RefType = 'IPISSUE' AND RefId = {r['indentId']} AND TxnType = 'SALE'")
check("issue: stock ledger lines", led == ["3"], led)

# the ward takes off the discounted cannula request; its charge goes off
ind2 = call("GET", f"/api/pharmacy/indent?id={r2['indentId']}", token=tok)
call("POST", f"/api/nursing/indents/cancel-line?id={ind2['lines'][0]['id']}", {"text": "not needed"}, tok)
st = sql(f"SELECT ch.Status FROM bill.IpCharge ch JOIN ipd.PharmacyIndentLine l ON l.IpChargeId = ch.IpChargeId WHERE l.LineId = {ind2['lines'][0]['id']}")
check("ward cancel: charge taken off", st == ["CANCELLED"], st)

# final bill is refused while something is waiting at the pharmacy
r3 = call("POST", "/api/nursing/med-grid", {"admissionId": aid, "storeId": store, "lines": [{"itemId": tab["id"], "qty": 2}]}, tok)
fail = call("POST", f"/api/ipbill/final?admissionId={aid}", {"allowDue": True, "remarks": "CI", "payments": []}, tok, expect=409)
check("final bill: blocked while pharmacy lines wait", "pharmacy" in fail.get("title", ""), fail)
i3 = call("GET", f"/api/pharmacy/indent?id={r3['indentId']}", token=tok)
call("POST", f"/api/pharmacy/indent/cancel-line?id={i3['lines'][0]['id']}", {"reason": "out of stock"}, tok)

# a payer type set to pay medicines at the pharmacy (cash bill)
sql("UPDATE core.PayerType SET PharmacyMode = 'CASH' WHERE Code = 'CASH'")
aid2 = admit(uhid2, beds[1], 1000)
r4 = call("POST", "/api/nursing/med-grid", {"admissionId": aid2, "storeId": store, "lines": [{"itemId": tab["id"], "qty": 3, "dose": "1 tab", "routeCode": "ORAL", "frequencyCode": "OD"}]}, tok)
check("cash mode: request is cash", r4["payMode"] == "CASH", r4)
n = sql(f"SELECT COUNT(*) FROM bill.IpCharge WHERE AdmissionId = {aid2} AND Source = 'PHARM'")
check("cash mode: nothing on the IP account", n == ["0"], n)
b2 = call("GET", f"/api/nursing/balance?admissionId={aid2}", token=tok)
check("cash mode: balance shows pending cash (3x12 less 10% = 32.40)", abs(b2["pendingCash"] - 32.4) < 0.01 and b2["pharmacyMode"] == "CASH", b2)
i4 = call("GET", f"/api/pharmacy/indent?id={r4['indentId']}", token=tok)
bad = call("POST", f"/api/pharmacy/indent/issue?id={r4['indentId']}", {"lines": [{"lineId": i4["lines"][0]["id"], "qty": 3, "closeRest": False}], "payments": [{"mode": "CASH", "amount": 10}]}, tok, expect=400)
check("cash issue: wrong amount refused", "Collect" in bad.get("title", ""), bad)
stock_after_bad = sql(f"SELECT CAST(CAST(Qty AS int) AS varchar) FROM scm.StockBatch WHERE ItemId = {tab['id']} AND BatchNo = 'B-LATE'")
check("cash issue: refused issue moved no stock", stock_after_bad == ["99"], stock_after_bad)
i4 = call("POST", f"/api/pharmacy/indent/issue?id={r4['indentId']}", {"lines": [{"lineId": i4["lines"][0]["id"], "qty": 3, "closeRest": False}], "payments": [{"mode": "CASH", "amount": 32}]}, tok)
check("cash issue: pharmacy bill made", len(i4["bills"]) == 1 and i4["bills"][0]["billNo"].startswith("PHB/") and i4["bills"][0]["netAmount"] == 32, i4["bills"])
bill = call("GET", f"/api/pharmacy/bill?id={i4['bills'][0]['id']}", token=tok)
check("pharmacy bill: readable for printing", bill["billNo"].startswith("PHB/") and len(bill["lines"]) == 1, bill)
cx = call("PUT", f"/api/billing/bills/cancel?id={bill['id']}", {"reason": "try"}, tok, expect=409)
check("OP billing cannot cancel a pharmacy bill", "pharmacy" in cx.get("title", ""), cx)

# payer type saved by an older screen keeps its pharmacy mode
pt = [x for x in call("GET", "/api/billing/payer-types?all=1", token=tok) if x["code"] == "CASH"][0]
check("payer types: pharmacyMode returned", pt["pharmacyMode"] == "CASH", pt)
body = {k: v for k, v in pt.items() if k not in ("pharmacyMode",)}
call("PUT", "/api/billing/payer-types?code=CASH", body, tok)
check("payer types: kept when not sent", sql("SELECT PharmacyMode FROM core.PayerType WHERE Code = 'CASH'") == ["CASH"])
sql("UPDATE core.PayerType SET PharmacyMode = 'ACCOUNT' WHERE Code = 'CASH'")

# final bill of the first patient, with the pharmacy lines on it
fb = call("POST", f"/api/ipbill/final?admissionId={aid}", {"allowDue": True, "remarks": "CI due", "payments": []}, tok)
lines = sql(f"SELECT ServiceName + '|' + CAST(GrossAmount AS varchar) + '|' + ISNULL(Remarks, '') FROM bill.BillLine WHERE BillId = {fb['bill']['id']} AND ServiceCode = 'PHARMACY' ORDER BY [LineNo]")
check("final bill: pharmacy lines with their discount noted", len(lines) == 2 and any("Less 10%" in l for l in lines), lines)
check("final bill: net adds up", fb["bill"]["netAmount"] > 0, fb["bill"])

# leave a patient with an open request for the screens step
aid3 = admit(sql("SELECT TOP 1 Uhid FROM pat.Patient WHERE PatientId NOT IN (SELECT PatientId FROM ipd.Admission) ORDER BY PatientId")[0], beds[2], 500)
call("POST", "/api/nursing/med-grid", {"admissionId": aid3, "storeId": store, "priority": "STAT", "lines": [
    {"itemId": tab["id"], "qty": 4, "dose": "1 tab", "routeCode": "ORAL", "frequencyCode": "BD", "days": 2}, {"itemId": can["id"], "qty": 1}]}, tok)
with open("/tmp/ci-ids.json", "w") as f:
    json.dump({"aid": aid3, "aid2": aid2, "store": store}, f)

print(f"\n{len(FAILS)} failed" if FAILS else "\nall passed")
sys.exit(1 if FAILS else 0)
