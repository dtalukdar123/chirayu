"""CI only: change 089 lab and pharmacy queues against a fresh database (see db-test.yml)."""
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
desk_role = sql("SELECT TOP 1 r.Code FROM sec.Role r JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId AND rp.PermissionCode = 'patient.register' WHERE r.Code <> 'ADMIN' ORDER BY r.RoleId")[0]
fd = user("cifd", desk_role)
sql("INSERT sec.Role (Code, Name, CreatedBy) VALUES ('CIPHLEB', N'CI phlebotomist', 'ci'), ('CIPHM', N'CI pharmacist', 'ci');"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, p FROM sec.Role CROSS JOIN (VALUES ('lab.view'), ('lab.collect')) v(p) WHERE Code = 'CIPHLEB';"
    " INSERT sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, 'phm.counter' FROM sec.Role WHERE Code = 'CIPHM';")
phleb = user("ciphleb", "CIPHLEB"); phm = user("ciphm", "CIPHM")
P, Q = sql("SELECT TOP 2 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND IsDeceased = 0 ORDER BY PatientId DESC")
pid = int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{P}'")[0])
cbc = int(sql("SELECT ServiceId FROM bill.Service WHERE Code = 'CICBC'")[0])
sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, CreatedBy)
      VALUES ('OPB/CI/L1', {fac}, {pid}, 700, 0, 0, 0, 700, 700, 0, 0, 'ci');
    INSERT lab.LabOrder (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName)
      SELECT {fac}, {pid}, BillId, n, {cbc}, N'Complete blood count' FROM bill.Bill CROSS JOIN (VALUES (1), (2)) v(n) WHERE BillNo = 'OPB/CI/L1';""")
orders = [int(x) for x in sql(f"SELECT LabOrderId FROM lab.LabOrder WHERE PatientId = {pid} ORDER BY LabOrderId")]

# ---- lab queue
call("POST", "/api/fo/token", {"purpose": "LAB"}, phleb, expect=400)                     # needs the patient
call("POST", "/api/fo/token", {"purpose": "LAB", "uhid": P}, phm, expect=403)            # not a collector
l1 = call("POST", "/api/fo/token", {"purpose": "LAB", "uhid": P}, phleb)
call("POST", "/api/fo/token", {"purpose": "LAB", "uhid": P}, phleb, expect=400)          # one open token each
l2 = call("POST", "/api/fo/token", {"purpose": "LAB", "uhid": Q}, phleb)
check("lab tokens", (l1["token"], l2["token"]) == ("L001", "L002") and l1["queue"] == "LAB", (l1, l2))
r1 = call("POST", "/api/fo/token", {"purpose": "NEW"}, fd)
check("queues are separate", r1["token"] == "R001" and r1["ahead"] == 0, r1)
call("POST", "/api/fo/token/call", {"queue": "LAB", "counter": "Room 1"}, fd, expect=403)
c = call("POST", "/api/fo/token/call", {"queue": "LAB", "counter": "Room 1"}, phleb)
check("lab call", c["token"] == "L001" and c["counter"] == "Room 1", c)
disp = call("GET", "/api/fo/tokens/display?queue=LAB", token=fd)
dreg = call("GET", "/api/fo/tokens/display", token=fd)
check("lab display", disp["called"][0]["token"] == "L001" and disp["waiting"][0]["count"] == 1 and dreg["called"] == [] and dreg["waiting"][0]["count"] == 1, (disp, dreg))
lq = call("GET", "/api/fo/tokens?queue=LAB", token=phleb)
check("lab queue list", lq["queue"] == "LAB" and lq["canDesk"] and [r["token"] for r in lq["rows"]] == ["L001", "L002"] and lq["purposes"][0]["code"] == "LAB", lq["purposes"])
call("POST", "/api/lab/collect", {"labOrderIds": orders[:1]}, phleb)
check("token open while a test is left", sql(f"SELECT Status FROM opd.RegToken WHERE TokenId = {l1['id']}")[0] == "CALLED")
call("POST", "/api/lab/collect", {"labOrderIds": orders[1:]}, phleb)
check("token closed when all collected", sql(f"SELECT CONCAT(Status, '|', DoneBy) FROM opd.RegToken WHERE TokenId = {l1['id']}")[0] == "DONE|ciphleb")
t = call("GET", "/api/tasks?keys=lab.queue", token=phleb)
check("task: lab tokens waiting", t.get("lab.queue") == 1, t)

# ---- pharmacy pickup
call("POST", "/api/fo/token", {"purpose": "PHARM", "name": "Walk in"}, phleb, expect=403)
p1 = call("POST", "/api/fo/token", {"purpose": "PHARM", "uhid": P}, phm)
p2 = call("POST", "/api/fo/token", {"purpose": "PHARM", "name": "Kamla Devi", "mobile": "9829011122", "priority": True, "priorityNote": "Senior citizen"}, phm)
check("pharmacy tokens", (p1["token"], p2["token"]) == ("P001", "P002"), (p1, p2))
call("POST", "/api/fo/token/call", {"counter": "2", "tokenId": p2["id"]}, fd, expect=403)
call("POST", "/api/fo/token/call", {"counter": "2", "tokenId": p2["id"]}, phm)
call("POST", "/api/fo/token/done?id=" + str(p2["id"]), {"status": "DONE"}, phm, expect=204)
call("POST", "/api/fo/token/done?id=" + str(p1["id"]), {"status": "CANCELLED"}, phm, expect=204)
pq = call("GET", "/api/fo/tokens?queue=PHARM", token=phm)
check("pharmacy queue", [r["status"] for r in pq["rows"]] == ["CANCELLED", "DONE"] and pq["stats"]["served"] == 1 and pq["rows"][0]["uhid"] == P, pq["rows"])
p3 = call("POST", "/api/fo/token", {"purpose": "PHARM"}, phm)
t = call("GET", "/api/tasks?keys=phm.queue", token=phm)
check("task: being prepared", t.get("phm.queue") == 1, t)
call("POST", "/api/fo/token/call", {"queue": "PHARM", "counter": "2"}, phm)
pd = call("GET", "/api/fo/tokens/display?queue=PHARM", token=phm)
check("pharmacy display", pd["called"][0]["token"] == "P003", pd)
call("GET", "/api/fo/tokens?queue=XYZ", token=phm, expect=400)

qid = int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{Q}'")[0])
sql(f"""INSERT bill.Bill (BillNo, FacilityId, PatientId, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, PaidAmount, CreditAmount, DueAmount, CreatedBy)
      VALUES ('OPB/CI/L2', {fac}, {qid}, 350, 0, 0, 0, 350, 350, 0, 0, 'ci');
    INSERT lab.LabOrder (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName) SELECT {fac}, {qid}, BillId, 1, {cbc}, N'Complete blood count' FROM bill.Bill WHERE BillNo = 'OPB/CI/L2';""")
json.dump({"p": P}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
