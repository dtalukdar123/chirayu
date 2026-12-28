"""CI only: change 099 census and revenue dashboards against a fresh database (see db-test.yml)."""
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
from datetime import datetime, timedelta, timezone
IST = timedelta(hours=5, minutes=30)
T = (datetime.now(timezone.utc) + IST).date(); Y = T - timedelta(days=1)
T0 = datetime(T.year, T.month, T.day) - IST          # local midnight starting today, in UTC
at = lambda h: (T0 + timedelta(hours=h)).strftime("%Y-%m-%d %H:%M:%S")
pts = sql("SELECT TOP 6 p.Uhid FROM pat.Patient p JOIN pat.PatientPayer pp ON pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.PayerType = 'CASH' WHERE p.MergedIntoPatientId IS NULL AND p.IsDeceased = 0 ORDER BY p.PatientId DESC")
P, Q, R, S, U, V = pts
pid = lambda u: int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{u}'")[0])
dep = int(sql("SELECT DepartmentId FROM core.Department WHERE Code = 'CI-MED'")[0])
doc = int(sql("SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC'")[0])
# a second ward with one census bed and one bed that does not count; a bed under maintenance in the first ward
sql("""INSERT ipd.BedType (FacilityId, Code, Name, WardClassCode, CountsInCensus, CreatedBy) SELECT FacilityId, 'BTCX', N'CI recovery couch', WardClassCode, 0, 'ci' FROM ipd.BedType WHERE Code = 'BTCI';
       INSERT ipd.Ward (FacilityId, Code, Name, FloorId, CategoryCode, NursingStationId, DefaultBedTypeId, CreatedBy) SELECT FacilityId, 'CIW2', N'CI ward two', FloorId, CategoryCode, NursingStationId, DefaultBedTypeId, 'ci' FROM ipd.Ward WHERE Code = 'CIW';
       INSERT ipd.Room (WardId, RoomNo, CreatedBy) SELECT WardId, '201', 'ci' FROM ipd.Ward WHERE Code = 'CIW2';""")
sql("""INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy) SELECT w.FacilityId, r.RoomId, 'E', 'CIW-201-E', w.DefaultBedTypeId, 'ci' FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId WHERE w.Code = 'CIW2';
       INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy) SELECT w.FacilityId, r.RoomId, 'F', 'CIW-201-F', (SELECT BedTypeId FROM ipd.BedType WHERE Code = 'BTCX'), 'ci' FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId WHERE w.Code = 'CIW2';
       INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, Status, CreatedBy) SELECT FacilityId, RoomId, 'D', 'CIW-101-D', BedTypeId, 'MAINTENANCE', 'ci' FROM ipd.Bed WHERE Code = 'CIW-101-A';""")
bed = lambda code: int(sql(f"SELECT BedId FROM ipd.Bed WHERE Code = '{code}'")[0])
A, B, C, E = bed("CIW-101-A"), bed("CIW-101-B"), bed("CIW-101-C"), bed("CIW-201-E")
def admit(u, b):
    call("POST", "/api/ipd/admissions", {"uhid": u, "admissionTypeCode": "PLANNED", "sourceCode": "OPD", "departmentId": dep, "doctorId": doc, "bedId": b, "diagnosis": "CI test", "deposit": {"mode": "CASH", "amount": 1000}}, tok)
    return int(sql(f"SELECT a.AdmissionId FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE p.Uhid = '{u}' AND a.Status = 'ADMITTED'")[0])
ap, aq, ar = admit(P, A), admit(Q, B), admit(R, C)
# P came yesterday 04:00 and left today 02:00; Q came yesterday 14:00 and moved to ward two today 01:00; R came today
sql(f"""UPDATE ipd.Admission SET AdmittedAt = '{at(-20)}' WHERE AdmissionId = {ap}; UPDATE ipd.AdmissionBed SET FromAt = '{at(-20)}' WHERE AdmissionId = {ap};
        UPDATE ipd.Deposit SET ReceivedAt = '{at(-20)}' WHERE AdmissionId = {ap};
        UPDATE ipd.Admission SET Status = 'DISCHARGED', DischargedAt = '{at(2)}' WHERE AdmissionId = {ap}; UPDATE ipd.AdmissionBed SET ToAt = '{at(2)}' WHERE AdmissionId = {ap};
        UPDATE ipd.Admission SET AdmittedAt = '{at(-10)}' WHERE AdmissionId = {aq}; UPDATE ipd.AdmissionBed SET FromAt = '{at(-10)}', ToAt = '{at(1)}' WHERE AdmissionId = {aq};
        INSERT ipd.AdmissionBed (AdmissionId, BedId, FromAt, Reason, CreatedBy) VALUES ({aq}, {E}, '{at(1)}', 'TRANSFER', 'ci');""")
# OPD visits: two new and a cancelled one today, a follow-up yesterday
vis = [(S, T, "NEW", "COMPLETED"), (U, T, "NEW", "WAITING"), (V, T, "NEW", "CANCELLED"), (S, Y, "FOLLOWUP", "COMPLETED")]
for i, (u, d, vt, st) in enumerate(vis):
    sql(f"INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, BillStatus, CreatedBy) VALUES ('OPCI{i}', {fac}, {pid(u)}, {doc}, {dep}, '{d}', {i + 1}, '{vt}', 0, '{st}', 'FREE', 'ci')")

sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CICENS', N'CI census only', 'ci'); INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, 'rpt.census' FROM sec.Role WHERE Code = 'CICENS';")
cens = user("cicens", "CICENS")
check("census to admitting roles", int(sql("SELECT COUNT(*) FROM sec.RolePermission rp WHERE rp.PermissionCode = 'ipd.admit' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'rpt.census')")[0]) == 0)
call("GET", "/api/mis/revenue", token=cens, expect=403)
call("GET", f"/api/mis/census?from={T}&to={Y}", token=cens, expect=400)
call("GET", f"/api/mis/census?from={T - timedelta(days=400)}&to={T}", token=cens, expect=400)

c = call("GET", f"/api/mis/census?from={Y}&to={T}", token=cens)
s = c["summary"]
check("census beds", (s["beds"], s["outOfService"], s["inNow"]) == (4, 1, 2), s)
check("day by day", [(d["census"], d["admissions"], d["discharges"]) for d in c["trend"]] == [(2, 2, 0), (2, 1, 1)] and c["trend"][0]["day"] == str(Y), c["trend"])
check("occupancy and stay", s["bedDays"] == 4 and s["occupancy"] == 50.0 and s["alos"] == 0.9 and s["admissions"] == 3 and s["discharges"] == 1 and s["midnight"] == 2 and s["turnover"] == 0.25, s)
w = {x["ward"]: x for x in c["wards"]}
w1, w2 = w["CI ward"], w["CI ward two"]
check("ward one moves", (w1["beds"], w1["outOfService"], w1["opening"], w1["admitted"], w1["transferIn"], w1["transferOut"], w1["discharged"], w1["closing"]) == (3, 1, 2, 1, 0, 1, 1, 1), w1)
check("ward two moves", (w2["beds"], w2["opening"], w2["admitted"], w2["transferIn"], w2["transferOut"], w2["discharged"], w2["closing"], w2["occupancy"]) == (1, 0, 0, 1, 0, 0, 1, 100.0), w2)
check("departments and payers", c["departments"][0]["admissions"] == 3 and c["departments"][0]["inNow"] == 2 and c["departments"][0]["discharges"] == 1
      and c["payers"] == [{"payer": "CASH", "admissions": 3}], (c["departments"], c["payers"]))
od = c["opdDepartments"][0]
check("OPD", s["opd"] == 3 and (od["visits"], od["newVisits"], od["followUp"], od["seen"]) == (3, 2, 1, 2) and c["opdDoctors"][0]["visits"] == 3 and [d["opd"] for d in c["trend"]] == [1, 2], (od, c["trend"]))
one = call("GET", f"/api/mis/census?from={T}&to={T}", token=tok)
check("one day", one["days"] == 1 and one["summary"]["bedDays"] == 2 and one["summary"]["occupancy"] == 50.0 and one["summary"]["admissions"] == 1, one["summary"])

# ---- revenue
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
def bill(no, u, net, disc=0, paid=0, credit=0, due=0, when=None, status="FINAL", ptype=None, btype="CASH"):
    sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, CreatedBy, Status, BillDate, PayerTypeCode, BillType)
            VALUES ('{no}', {fac}, {pid(u)}, {net + disc}, {disc}, 0, 0, {net}, {paid}, {credit}, {due}, 'ci', '{status}', '{when or datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S")}', {f"'{ptype}'" if ptype else 'NULL'}, '{btype}');
            INSERT bill.BillLine (BillId, [LineNo], ServiceId, ServiceCode, ServiceName, DoctorId, Qty, UnitPrice, BasePrice, GrossAmount, DiscountAmount, TaxPercent, TaxAmount, NetAmount)
            SELECT BillId, 1, {cbc}, 'CICBC', N'Complete blood count', {doc}, 1, {net + disc}, {net + disc}, {net + disc}, {disc}, 0, 0, {net} FROM bill.Bill WHERE BillNo = '{no}';""")
    return int(sql(f"SELECT BillId FROM bill.Bill WHERE BillNo = '{no}'")[0])
def pay(b, no, mode, amt, when=None, by="cicash"):
    sql(f"INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, ReceivedBy, Status{', ReceivedAt' if when else ''}) VALUES ({b}, '{no}', '{mode}', {amt}, '{by}', 'ACTIVE'{f", '{when}'" if when else ''})")
b1 = bill("OPB/CI/R1", S, 900, disc=100, paid=900); pay(b1, "RC1", "CASH", 500); pay(b1, "RC2", "UPI", 400)
b2 = bill("OPB/CI/R2", U, 350, credit=350, ptype="CORP", btype="CREDIT")
b3 = bill("OPB/CI/R3", V, 700, paid=200, due=500); pay(b3, "RC3", "ADVANCE", 200)
b4 = bill("OPB/CI/R4", S, 400, paid=400, when=at(-5)); pay(b4, "RC4", "CARD", 400, when=at(-5))
bill("OPB/CI/R5", U, 250, status="CANCELLED")
sql(f"""INSERT bill.Refund (FacilityId, PatientId, Source, BillId, Amount, Reason, Status, RequestedBy, RefundNo, PaidMode, PaidAt, PaidBy)
        VALUES ({fac}, {pid(S)}, 'BILL', {b1}, 100, N'Test not done', 'PAID', 'ci', 'RFN/CI/1', 'CASH', SYSUTCDATETIME(), 'cicash');
        INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, Mode, Purpose, DoneBy) VALUES ({fac}, {pid(V)}, 'RECEIPT', 300, 'ADV/CI/1', 'UPI', 'GENERAL', 'cicash');""")
call("GET", "/api/mis/revenue", token=cens, expect=403)
r = call("GET", f"/api/mis/revenue?from={T}&to={T}", token=tok)
s = r["summary"]
check("billed", (s["billed"], s["bills"], s["discount"], s["credit"], s["due"], s["cancelledBills"], s["cancelledAmount"]) == (1950, 3, 100, 350, 500, 1, 250), s)
check("received", (s["received"], s["refunded"], s["net"]) == (3200, 100, 3100), s)
check("period before", (s["before"]["billed"], s["before"]["received"], s["before"]["from"]) == (400, 1400, str(Y)), s["before"])
check("by mode", {m["mode"]: m["received"] for m in r["modes"]} == {"CASH": 2500, "UPI": 700}, r["modes"])
check("by source", {m["source"]: m["received"] for m in r["sources"]} == {"BILL": 900, "DEPOSIT": 2000, "ADVANCE": 300}, r["sources"])
check("by kind", [(k["kind"], k["bills"], k["net"]) for k in r["kinds"]] == [("OP", 3, 1950)], r["kinds"])
check("by group, department, doctor", r["groups"][0]["code"] == "LAB" and r["groups"][0]["net"] == 1950 and r["departments"] == [{"department": "General Medicine (CI)", "net": 1950, "bills": 3}]
      and r["doctors"][0]["net"] == 1950, (r["groups"], r["departments"], r["doctors"]))
check("by payer", {p["payer"]: p["net"] for p in r["payers"]} == {"CASH": 1600, "CORP": 350}, r["payers"])
ca = {x["username"]: x for x in r["cashiers"]}
check("by cashier", (ca["cicash"]["received"], ca["cicash"]["refunded"], ca["cicash"]["net"], ca["admin"]["received"]) == (1200, 100, 1100, 2000), r["cashiers"])
check("refunds", r["refunds"] == [{"source": "REFUND", "mode": "CASH", "paid": 100, "refunds": 1}], r["refunds"])
r2 = call("GET", f"/api/mis/revenue?from={Y}&to={T}", token=tok)
check("two days", [(d["op"], d["received"]) for d in r2["trend"]] == [(400, 1400), (1950, 3200)] and r2["summary"]["billed"] == 2350, r2["trend"])

json.dump({"Y": str(Y), "T": str(T)}, open("/tmp/ci-ids.json", "w"))
print("ALL PASS" if not FAILS else f"{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
