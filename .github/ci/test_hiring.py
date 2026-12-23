"""CI only: change 086 patient records against a fresh database (see db-test.yml)."""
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

# three patients: K (kept), D (duplicate of K), F (family member)
ids = sql("SELECT TOP 3 Uhid FROM pat.Patient WHERE MergedIntoPatientId IS NULL AND IsDeceased = 0 ORDER BY PatientId DESC")
K, D, F = ids
kid, did = [int(sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{u}'")[0]) for u in (K, D)]
sql(f"""UPDATE d SET FirstName = k.FirstName, MiddleName = k.MiddleName, LastName = k.LastName, DateOfBirth = k.DateOfBirth, Mobile = k.Mobile, GenderCode = k.GenderCode, AbhaNumber = NULL
      FROM pat.Patient d CROSS JOIN pat.Patient k WHERE d.Uhid = '{D}' AND k.Uhid = '{K}';
    UPDATE pat.Patient SET AbhaNumber = NULL WHERE Uhid = '{K}';
    UPDATE pat.Patient SET AbhaNumber = '91234567890123' WHERE Uhid = '{D}';
    UPDATE pat.Patient SET GenderCode = 'M', DateOfBirth = '1960-01-01' WHERE Uhid = '{F}';
    UPDATE pat.Patient SET DateOfBirth = '1990-05-05' WHERE PatientId IN ({kid}, {did});
    DELETE emr.PatientClinical WHERE PatientId IN ({kid}, {did});
    INSERT emr.PatientClinical (PatientId, Allergies, UpdatedBy) VALUES ({kid}, N'NKDA', 'ci'), ({did}, N'Penicillin', 'ci');
    INSERT opd.Appointment (FacilityId, DoctorId, PatientId, ApptDate, StartTime, EndTime, VisitType, Source, CreatedBy)
      VALUES ({fac}, {doc}, {did}, DATEADD(day, 3, CAST(GETDATE() AS date)), '23:00', '23:10', 'NEW', 'DESK', 'ci'),
             ({fac}, {doc}, {did}, DATEADD(day, 4, CAST(GETDATE() AS date)), '23:00', '23:10', 'NEW', 'DESK', 'ci');
    INSERT pat.PatientDocument (PatientId, DocTypeCode, DocumentName, FileName, ContentType, SizeBytes, Content, Sha256, UploadedBy)
      VALUES ({did}, 'IDPROOF', N'Aadhaar', 'a.pdf', 'application/pdf', 4, 0x25504446, HASHBYTES('SHA2_256', 0x25504446), 'ci');""")

# ---- possible duplicates, permissions, compare
call("GET", "/api/patients/records/duplicates", token=desk, expect=403)
dl = call("GET", "/api/patients/records/duplicates", token=merger)
pair = [p for p in dl["pairs"] if {p["a"]["uhid"], p["b"]["uhid"]} == {K, D}]
check("the pair shows as a possible duplicate", len(pair) == 1 and "date of birth" in pair[0]["why"], dl["pairs"][:3])
t = call("GET", "/api/tasks?keys=fo.dups", token=tok)
check("task: possible duplicates", (t.get("fo.dups") or 0) >= 1, t)
cmp = call("GET", f"/api/patients/records/merge/compare?kept={K}&dup={D}", token=merger)
areas = {a["area"]: a for a in cmp["areas"]}
check("compare", not cmp["blockers"] and areas.get("Appointments", {}).get("dup") == 2 and areas.get("Documents", {}).get("dup") == 1 and cmp["abhaMoves"], cmp)
call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": D}, merger, expect=400)
call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": K, "reason": "x"}, merger, expect=400)
call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": D, "reason": "x"}, desk, expect=403)

# ---- merge
m = call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": D, "reason": "Registered twice at the counter"}, merger)
check("merged", m["moved"] >= 3 and m["left"] == 1 and m["abhaMoved"], m)
check("rows moved", sql(f"SELECT COUNT(*) FROM opd.Appointment WHERE PatientId = {kid} AND CreatedBy = 'ci'")[0] == "2"
      and sql(f"SELECT COUNT(*) FROM pat.PatientDocument WHERE PatientId = {kid}")[0] == "1"
      and sql(f"SELECT Allergies FROM emr.PatientClinical WHERE PatientId = {kid}")[0] == "NKDA"
      and sql(f"SELECT Allergies FROM emr.PatientClinical WHERE PatientId = {did}")[0] == "Penicillin")
check("ABHA moved, alias set", sql(f"SELECT CONCAT(AbhaNumber, '|', (SELECT MergedIntoPatientId FROM pat.Patient WHERE Uhid = '{D}')) FROM pat.Patient WHERE Uhid = '{K}'")[0] == f"91234567890123|{kid}")
s = call("GET", f"/api/patients/search?q={D}", token=desk)
check("the old UHID finds the kept record", [x["uhid"] for x in s["items"]] == [K] and D in (s["items"][0].get("aliases") or ""), s)
r = call("GET", f"/api/patients/record?uhid={D}", token=desk)
check("record by the old UHID", r["uhid"] == K and D in r["mergedFrom"], r.get("uhid"))
dl = call("GET", "/api/patients/records/duplicates", token=merger)
check("pair gone from duplicates", not [p for p in dl["pairs"] if {p["a"]["uhid"], p["b"]["uhid"]} & {D}])
call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": D, "reason": "again"}, merger, expect=400)
call("POST", f"/api/patients/records/merge/undo?id={m['mergeId']}", {"reason": "x"}, merger, expect=403)
docs = call("GET", f"/api/patients/records/documents?uhid={K}", token=desk)
check("documents of the kept record", len(docs["documents"]) == 1)

# ---- undo (administrator)
call("POST", f"/api/patients/records/merge/undo?id={m['mergeId']}", {}, tok, expect=400)
u = call("POST", f"/api/patients/records/merge/undo?id={m['mergeId']}", {"reason": "Different people after all"}, tok)
check("undone", u["back"] >= 3 and u["stuck"] == 0, u)
back = [sql(f"SELECT COUNT(*) FROM opd.Appointment WHERE PatientId = {did} AND CreatedBy = 'ci'")[0], sql(f"SELECT COUNT(*) FROM pat.PatientDocument WHERE PatientId = {did}")[0],
        sql(f"SELECT CONCAT(ISNULL(AbhaNumber, '-'), '|', ISNULL(CAST(MergedIntoPatientId AS varchar), '-')) FROM pat.Patient WHERE Uhid = '{D}'")[0], sql(f"SELECT ISNULL(AbhaNumber, '-') FROM pat.Patient WHERE Uhid = '{K}'")[0]]
check("rows back", [x.strip() for x in back] == ["2", "1", "91234567890123|-", "-"], back)
h = call("GET", "/api/patients/records/merges", token=merger)
check("history", h[0]["status"] == "UNDONE" and h[0]["undoReason"] == "Different people after all", h[:1])
call("POST", "/api/patients/records/duplicates/not", {"a": K, "b": D}, merger, expect=204)
dl = call("GET", "/api/patients/records/duplicates", token=merger)
check("set aside", not [p for p in dl["pairs"] if {p["a"]["uhid"], p["b"]["uhid"]} == {K, D}] and dl["dismissed"] == 1)
# merge again for the screens, then the death and family tests on K
m2 = call("POST", "/api/patients/records/merge", {"keptUhid": K, "dupUhid": D, "reason": "Same person - confirmed with Aadhaar"}, merger)

# ---- family
fam = call("GET", f"/api/patients/records/family?uhid={K}", token=desk)
check("no family yet", fam["members"] == [] and fam["aliases"] == [D])
call("POST", "/api/patients/records/family/link", {"uhid": K, "relatedUhid": F, "relation": "SON"}, desk, expect=400)   # F is older
call("POST", "/api/patients/records/family/link", {"uhid": K, "relatedUhid": F, "relation": "MOTHER"}, desk, expect=400)   # F is male
call("POST", "/api/patients/records/family/link", {"uhid": K, "relatedUhid": K, "relation": "FATHER"}, desk, expect=400)
lk = call("POST", "/api/patients/records/family/link", {"uhid": D, "relatedUhid": F, "relation": "FATHER"}, desk)   # through the alias
check("linked", lk["reverse"] in ("Son", "Daughter", "Child"), lk)
call("POST", "/api/patients/records/family/link", {"uhid": K, "relatedUhid": F, "relation": "FATHER"}, desk, expect=400)
fk = call("GET", f"/api/patients/records/family?uhid={K}", token=desk)
ff = call("GET", f"/api/patients/records/family?uhid={F}", token=desk)
check("both sides", fk["members"][0]["relation"] == "FATHER" and fk["members"][0]["member"]["uhid"] == F and ff["members"][0]["member"]["uhid"] == K, (fk["members"], ff["members"]))
call("POST", f"/api/patients/records/family/unlink?key={lk['pairKey']}", {}, desk, expect=204)
check("unlinked", call("GET", f"/api/patients/records/family?uhid={F}", token=desk)["members"] == [])
call("POST", "/api/patients/records/family/link", {"uhid": K, "relatedUhid": F, "relation": "FATHER"}, desk)

# ---- death
info = call("GET", f"/api/patients/records/death?uhid={K}", token=desk)
check("future appointments counted", info["futureAppointments"] == 2, info)
now = (datetime.datetime.utcnow() + datetime.timedelta(minutes=330)).replace(microsecond=0)
call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": (now + datetime.timedelta(days=1)).isoformat(), "place": "OUTSIDE"}, desk, expect=400)
call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": now.isoformat()}, desk, expect=400)
call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": now.isoformat(), "place": "OUTSIDE"}, merger, expect=403)
dd = call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": (now - datetime.timedelta(hours=2)).isoformat(), "place": "BROUGHT_DEAD", "cause": "Cardiac arrest",
           "certifiedBy": "Dr Mehta", "certificateNo": "DC-17", "informantName": "Ravi", "informantRelation": "SON", "informantPhone": "9829012345"}, desk)
check("death recorded", dd["cancelledAppointments"] == 2 and sql(f"SELECT IsDeceased FROM pat.Patient WHERE Uhid = '{K}'")[0] == "1", dd)
call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": now.isoformat(), "place": "OUTSIDE"}, desk, expect=400)
reg = call("GET", "/api/patients/records/deaths", token=desk)
check("register", reg[0]["uhid"] == K and reg[0]["certificateNo"] == "DC-17", reg[:1])
call("POST", f"/api/patients/records/death/reverse?id={dd['id']}", {"reason": "wrong patient"}, desk, expect=403)
call("POST", f"/api/patients/records/death/reverse?id={dd['id']}", {"reason": "Wrong patient picked"}, tok, expect=204)
check("reversed", sql(f"SELECT IsDeceased FROM pat.Patient WHERE Uhid = '{K}'")[0] == "0" and call("GET", "/api/patients/records/deaths", token=desk) == [])
dd = call("POST", "/api/patients/records/death", {"uhid": K, "diedAt": (now - datetime.timedelta(hours=1)).isoformat(), "place": "IN_HOSPITAL", "cause": "Sepsis", "certifiedBy": "Dr Mehta"}, desk)
s = call("GET", f"/api/patients/search?q={K}", token=desk)
check("search shows deceased", s["items"][0]["isDeceased"])

# ---- documents register and removal with a reason
dr = call("GET", "/api/patients/records/documents/register?from=2000-01-01", token=desk)
check("document register", any(x["uhid"] == D for x in dr) or any(x["uhid"] == K for x in dr), dr[:2])
doc_id = docs["documents"][0]["id"]
req = urllib.request.Request(BASE + f"/api/patients/documents?id={doc_id}&reason=Wrong%20patient", method="DELETE", headers={"Authorization": "Bearer " + desk})
urllib.request.urlopen(req).read()
d2 = call("GET", f"/api/patients/records/documents?uhid={K}", token=desk)
check("removed with reason", d2["documents"][0]["isDeleted"] and d2["documents"][0]["deleteReason"] == "Wrong patient", d2["documents"])

json.dump({"k": K, "d": D, "f": F}, open("/tmp/ci-ids.json", "w"))
print("FAILS", FAILS) if FAILS else print("ALL PASS")
sys.exit(1 if FAILS else 0)
