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
import secrets

def lay(name, doc, use, table=None, roles=None):
    return {"name": name, "category": "PATIENT", "roles": roles or [], "active": True, "printUse": use,
            "definition": {"dataset": {"source": "doc:" + doc}, "layout": {"page": {"size": "Card"}, "docTable": table, "groups": [], "sort": [],
                "bands": {"reportHeader": {"h": 30, "items": [{"id": "p", "t": "image", "x": 0, "y": 0, "w": 18, "h": 22, "field": "photo", "fit": "cover"},
                                                               {"id": "n", "t": "field", "x": 20, "y": 0, "w": 60, "h": 5, "field": "name", "s": {"b": True}},
                                                               {"id": "b", "t": "barcode", "x": 20, "y": 8, "w": 50, "h": 9, "field": "uhid"},
                                                               {"id": "u", "t": "field", "x": 20, "y": 18, "w": 60, "h": 4, "field": "uhid"}]},
                          "pageHeader": {"h": 0, "items": []}, "groupHeader": [], "detail": {"h": 0, "items": []}, "groupFooter": [],
                          "reportFooter": {"h": 0, "items": []}, "pageFooter": {"h": 0, "items": []}}}}}

a = call("POST", "/api/fx/layouts", lay("CI card", "PATIENT_CARD", "DEFAULT"), tok)
check("print design saved", a["printDoc"] == "PATIENT_CARD" and a["printUse"] == "DEFAULT" and a["definition"]["dataset"]["source"] == "doc:PATIENT_CARD", a)
b = call("POST", "/api/fx/layouts", lay("CI card two", "PATIENT_CARD", "DEFAULT"), tok)
one = call("GET", f"/api/fx/layouts/one?id={a['id']}", token=tok)
check("older default became a choice", one["printUse"] == "CHOICE" and b["printUse"] == "DEFAULT", one["printUse"])
s = call("POST", "/api/fx/layouts", lay("CI sticker", "PATIENT_STICKER", "DEFAULT"), tok)
call("POST", "/api/fx/layouts", lay("CI bad doc", "NOPE", "DEFAULT"), tok, expect=400)
call("POST", "/api/fx/layouts", lay("CI bad use", "OP_BILL", "ALWAYS"), tok, expect=400)
n = call("POST", "/api/fx/layouts", lay("CI not yet", "WRISTBAND", None), tok)
check("not on the button yet", n.get("printUse") is None)
pr = call("GET", "/api/fx/layouts/prints?doc=PATIENT_CARD", token=tok)
check("prints: default first, then the choice", [x["code"] for x in pr] == [b["code"], a["code"]] and pr[0]["printUse"] == "DEFAULT" and pr[0]["layout"]["page"]["size"] == "Card", [(x["code"], x["printUse"]) for x in pr])
check("not-yet design not on the button", call("GET", "/api/fx/layouts/prints?doc=WRISTBAND", token=tok) == [])
call("GET", "/api/fx/layouts/prints?doc=NOPE", token=tok, expect=400)
lib = call("GET", "/api/fx/layouts/library", token=tok)
check("print designs not in the report library", not any(x["code"] in (a["code"], b["code"]) for x in lib))
call("GET", f"/api/fx/layouts/run-info?code={a['code']}", token=tok, expect=400)
call("POST", "/api/fx/layouts/preview", {"definition": lay("x", "PATIENT_CARD", None)["definition"]}, tok, expect=400)
cp = call("POST", f"/api/fx/layouts/copy?id={b['id']}", {}, tok)
check("copy keeps its print button, as a choice, switched off", cp["printDoc"] == "PATIENT_CARD" and cp["printUse"] == "CHOICE" and not cp["active"], cp)
# roles: a role-limited design is not offered to other roles
r = call("POST", "/api/fx/layouts", lay("CI bill admin", "OP_BILL", "DEFAULT", "lines", ["ADMIN"]), tok)
u = call("POST", "/api/users", {"username": "pruser", "displayName": "Print User", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)
lt = call("POST", "/api/auth/login", {"username": "pruser", "password": u["temporaryPassword"]})["token"]
lt = call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, lt)["token"]
check("role-limited print design hidden", call("GET", "/api/fx/layouts/prints?doc=OP_BILL", token=lt) == [] and len(call("GET", "/api/fx/layouts/prints?doc=OP_BILL", token=tok)) == 1)
check("anyone signed in gets the card designs", len(call("GET", "/api/fx/layouts/prints?doc=PATIENT_CARD", token=lt)) == 2)
# a sample photo on a patient, for the screenshots
pid = sql(f"SELECT PatientId FROM pat.Patient WHERE Uhid = '{uhid}'")[0]
png = "89504E470D0A1A0A0000000D49484452000000180000001E0802000000B94C49B20000002949444154789C63D0A8D84215C4306AD0A841A3068D1A346A10CD0D7A76621555D0A841A3060D2A8300FCC9B03D2B891BAE0000000049454E44AE426082"
sql(f"DELETE pat.PatientPhoto WHERE PatientId = {pid}; INSERT pat.PatientPhoto (PatientId, ContentType, ImageData, CapturedBy) VALUES ({pid}, 'image/png', 0x{png}, 'ci')")
json.dump({"uhid": uhid, "card": b["id"], "bill": r["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
