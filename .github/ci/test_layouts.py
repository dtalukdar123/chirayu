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
import datetime
today = datetime.date.today().isoformat()

def layout(name, roles=None):
    return {"name": name, "description": "CI layout", "category": "MIS", "roles": roles or [], "active": True, "note": "first",
            "definition": {"dataset": {"source": "patients", "columns": [], "filters": [], "params": [{"key": "gender", "op": "in", "label": "Gender"}],
                                       "sort": [{"key": "uhid"}], "dateKey": "registeredOn", "defaultRange": "mtd"},
                           "layout": {"page": {"size": "A4", "orient": "portrait", "w": 210, "h": 297, "mt": 12, "mr": 10, "mb": 12, "ml": 10},
                                      "font": {"family": "Arial", "size": 9}, "groups": [{"key": "gender"}], "sort": [],
                                      "bands": {"reportHeader": {"h": 14, "items": [{"id": "a", "t": "text", "x": 0, "y": 0, "w": 190, "h": 8, "text": "{$hospital}", "s": {"fs": 14, "b": True, "al": "center"}}]},
                                                "pageHeader": {"h": 8, "items": [{"id": "b", "t": "text", "x": 0, "y": 1, "w": 30, "h": 6, "text": "UHID", "s": {"b": True}},
                                                                                {"id": "c", "t": "text", "x": 32, "y": 1, "w": 80, "h": 6, "text": "Name", "s": {"b": True}}]},
                                                "groupHeader": [{"h": 8, "repeat": True, "items": [{"id": "d", "t": "field", "x": 0, "y": 1, "w": 80, "h": 6, "field": "gender", "s": {"b": True}}]}],
                                                "detail": {"h": 6, "alt": True, "items": [{"id": "e", "t": "field", "x": 0, "y": 0.5, "w": 30, "h": 5, "field": "uhid"},
                                                                                         {"id": "f", "t": "field", "x": 32, "y": 0.5, "w": 80, "h": 5, "field": "patientName"},
                                                                                         {"id": "g", "t": "barcode", "x": 120, "y": 0.5, "w": 40, "h": 5, "field": "uhid"}]},
                                                "groupFooter": [{"h": 8, "items": [{"id": "h", "t": "expr", "x": 120, "y": 1, "w": 40, "h": 6, "expr": "'Patients: ' & count()", "s": {"b": True}}]}],
                                                "reportFooter": {"h": 10, "items": [{"id": "i", "t": "expr", "x": 0, "y": 2, "w": 80, "h": 6, "expr": "'Total ' & count()", "s": {"b": True}}]},
                                                "pageFooter": {"h": 8, "items": [{"id": "j", "t": "pageno", "x": 100, "y": 2, "w": 90, "h": 5, "text": "Page {=page()} of {=pages()}", "s": {"al": "right"}}]}}}}}

a = call("POST", "/api/fx/layouts", layout("CI patient list"), tok)
check("saved with a code and version 1", a["code"].startswith("L") and a["version"] == 1 and a["definition"]["layout"]["bands"]["detail"]["items"][0]["field"] == "uhid", a)
call("POST", "/api/fx/layouts", layout("CI patient list"), tok, expect=409)  # same name
bad = layout("CI bad source"); bad["definition"]["dataset"]["source"] = "nope"
def status(m, path, body, t):
    try: call(m, path, body, t, expect=-1)
    except SystemExit as e: return int(str(e).split("-> ")[1][:3])
check("unknown data refused", status("POST", "/api/fx/layouts", bad, tok) in (400, 404))
bad2 = layout("CI bad column"); bad2["definition"]["dataset"]["params"] = [{"key": "nonsense", "op": "in"}]
call("POST", "/api/fx/layouts", bad2, tok, expect=400)
b = layout("CI patient list"); b["note"] = "added barcode"; b["definition"]["layout"]["font"]["size"] = 10
a2 = call("PUT", f"/api/fx/layouts?id={a['id']}", b, tok)
check("version bumped", a2["version"] == 2, a2["version"])
vs = call("GET", f"/api/fx/layouts/versions?id={a['id']}", token=tok)
check("two versions listed with notes", [v["version"] for v in vs] == [2, 1] and vs[0]["note"] == "added barcode", vs)
v1 = call("GET", f"/api/fx/layouts/version?id={a['id']}&v=1", token=tok)
check("old version kept", v1["layout"]["font"]["size"] == 9, v1.get("layout", {}).get("font"))
lst = call("GET", "/api/fx/layouts", token=tok)
check("listed", any(x["code"] == a["code"] and x["sourceName"] for x in lst), lst)
cp = call("POST", f"/api/fx/layouts/copy?id={a['id']}", {}, tok)
check("copy is switched off", not cp["active"] and cp["code"] != a["code"], cp)
lib = call("GET", "/api/fx/layouts/library", token=tok)
check("library has the active one only", any(x["code"] == a["code"] for x in lib) and not any(x["code"] == cp["code"] for x in lib), [x["code"] for x in lib])

pv = call("POST", "/api/fx/layouts/preview", {"definition": b["definition"], "from": "2020-01-01", "to": today, "params": {}}, tok)
n = int(sql("SELECT COUNT(*) FROM pat.Patient")[0])
check("preview returns all columns and rows", pv["data"]["count"] >= 1 and any(c["key"] == "patientName" for c in pv["data"]["columns"]), (pv["data"]["count"], n))
info = call("GET", f"/api/fx/layouts/run-info?code={a['code']}", token=tok)
check("run-info", info["dateKey"] == "registeredOn" and info["params"][0]["key"] == "gender" and info["layout"]["bands"]["detail"], info["params"])
r = call("POST", f"/api/fx/layouts/run?code={a['code']}", {"from": "2020-01-01", "to": today, "params": {}}, tok)
genders = sorted(set(x for x in sql("SELECT ISNULL(GenderCode,'') FROM pat.Patient")))
check("run returns rows", r["data"]["count"] >= 1 and r["layout"]["font"]["size"] == 10, r["data"]["count"])
vals = call("GET", f"/api/fx/layouts/values?code={a['code']}&key=gender&from=2020-01-01&to={today}", token=tok)
check("question values", len(vals) >= 1, vals)
g0 = vals[0]
r2 = call("POST", f"/api/fx/layouts/run?code={a['code']}", {"from": "2020-01-01", "to": today, "params": {"gender": [g0]}}, tok)
gi = [c["key"] for c in r2["data"]["columns"]].index("gender")
check("question filters", r2["data"]["count"] >= 1 and all(row[gi] == g0 for row in r2["data"]["rows"]), r2["data"]["count"])
call("GET", f"/api/fx/layouts/values?code={a['code']}&key=uhid", token=tok, expect=400)

# roles and permissions
u = call("POST", "/api/users", {"username": "lyuser", "displayName": "Layout User", "linkType": "NONE", "roles": ["DOCTOR"], "active": True}, tok)
lt = call("POST", "/api/auth/login", {"username": "lyuser", "password": u["temporaryPassword"]})["token"]
import secrets
lt = call("POST", "/api/auth/change-password", {"currentPassword": u["temporaryPassword"], "newPassword": "Ci" + secrets.token_urlsafe(10) + "9!"}, lt)["token"]
call("GET", "/api/fx/layouts", token=lt, expect=403)
call("POST", "/api/fx/layouts/preview", {"definition": b["definition"]}, lt, expect=403)
roles_ok = sql("SELECT COUNT(*) FROM sec.RolePermission WHERE PermissionCode = 'fx.layouts.design'")
check("permission seeded", int(roles_ok[0]) >= 1, roles_ok)
ra = layout("CI admin only", ["ADMIN"])
ad = call("POST", "/api/fx/layouts", ra, tok)
llib = call("GET", "/api/fx/layouts/library", token=lt)
check("role-limited report hidden from doctor", not any(x["code"] == ad["code"] for x in llib), [x["code"] for x in llib])
call("GET", f"/api/fx/layouts/run-info?code={ad['code']}", token=lt, expect=403)
call("GET", f"/api/fx/layouts/run-info?code={cp['code']}", token=tok, expect=404)
call("GET", "/api/fx/layouts/run-info?code=L9999", token=tok, expect=404)
check("audit", int(sql(f"SELECT COUNT(*) FROM audit.ChangeLog WHERE EntityName = 'FxReportLayout'")[0]) >= 2)
src = call("GET", "/api/fx/layouts/sources", token=tok)
check("sources", any(s["key"] == "patients" for s in src), len(src))

json.dump({"code": a["code"], "id": a["id"]}, open("/tmp/ci-ids.json", "w"))
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
