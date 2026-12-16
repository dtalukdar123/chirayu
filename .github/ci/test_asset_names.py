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
S = call("GET", "/api/assets/setup", token=tok)
pm = [k for k in S["categories"] if k["name"] == "Patient monitor"][0]
names = [n for n in S["names"] if n["categoryId"] == pm["id"]]
check("starting names for Patient monitor", any(n["name"] == "Multipara patient monitor" for n in names), names)
check("100+ starting names", len(S["names"]) >= 100, len(S["names"]))
a = call("POST", "/api/assets", {"name": "Multipara patient monitor", "categoryId": pm["id"], "status": "IN_USE", "criticality": "HIGH", "contractType": "NONE"}, tok)
a2 = call("POST", "/api/assets", {"name": "Neonatal monitor", "categoryId": pm["id"], "status": "IN_USE", "criticality": "HIGH", "contractType": "NONE",
           "parts": [{"name": "SpO2 probe", "qty": 1}]}, tok)
S = call("GET", "/api/assets/setup", token=tok)
nn = [n for n in S["names"] if n["categoryId"] == pm["id"] and n["name"] == "Neonatal monitor"]
check("a typed name joins the list", len(nn) == 1 and nn[0]["assets"] == 1, nn)
check("part names stay out", not any(n["name"] == "SpO2 probe" for n in S["names"]))
call("POST", "/api/assets/names", {"categoryId": pm["id"], "name": "Neonatal monitor"}, tok, expect=400)
r = call("PUT", f"/api/assets/names?id={nn[0]['id']}", {"name": "Neonatal multipara monitor", "active": True}, tok)
check("renamed", r["name"] == "Neonatal multipara monitor" and r["assets"] == 1, r)
one = call("GET", f"/api/assets/one?id={a2['id']}", token=tok)
check("asset renamed with it", one["name"] == "Neonatal multipara monitor", one["name"])
check("its part kept its name", one["parts"][0]["name"] == "SpO2 probe", one["parts"])
off = call("PUT", f"/api/assets/names?id={nn[0]['id']}", {"name": "Neonatal multipara monitor", "active": False}, tok)
check("switched off", off["active"] is False)
nw = call("POST", "/api/assets/names", {"categoryId": pm["id"], "name": "Transport monitor"}, tok)
check("added by hand", nw["id"] > 0 and nw["assets"] == 0, nw)
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
