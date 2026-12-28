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
K = {k["name"]: k for k in S["categories"]}
pm, dt = K["Patient monitor"], K["Desktop computer"]
base = {"status": "IN_USE", "criticality": "HIGH", "contractType": "NONE"}
a1 = call("POST", "/api/assets", dict(base, categoryId=pm["id"], typeName="Multipara patient monitor"), tok)
a2 = call("POST", "/api/assets", dict(base, categoryId=pm["id"], typeName="Neonatal monitor", name="ignored"), tok)
check("named from category", a1["name"] == "Patient monitor 001" and a2["name"] == "Patient monitor 002", (a1["name"], a2["name"]))
check("type kept", a1.get("typeName") == "Multipara patient monitor", a1)
d1 = call("POST", "/api/assets", dict(base, categoryId=dt["id"], typeName="Desktop computer", parts=[{"name": "Monitor", "qty": 1}, {"name": "Keyboard", "qty": 1}]), tok)
check("own numbering per category", d1["name"] == "Desktop computer 001", d1["name"])
one = call("GET", f"/api/assets/one?id={d1['id']}", token=tok)
check("parts keep their names", sorted(p["name"] for p in one["parts"]) == ["Keyboard", "Monitor"], one["parts"])
S = call("GET", "/api/assets/setup", token=tok)
check("new type joins the list", any(n["name"] == "Neonatal monitor" and n["categoryId"] == pm["id"] for n in S["names"]))
# edit keeps the name; change of category gives a new number
e1 = call("PUT", f"/api/assets?id={a1['id']}", dict(base, categoryId=pm["id"], typeName="Multipara patient monitor", location="ICU 1"), tok)
check("edit keeps the name", e1["name"] == "Patient monitor 001", e1["name"])
e2 = call("PUT", f"/api/assets?id={a2['id']}", dict(base, categoryId=dt["id"], typeName=None), tok)
check("new category, new number", e2["name"] == "Desktop computer 002", e2["name"])
a3 = call("POST", "/api/assets", dict(base, categoryId=pm["id"]), tok)
check("numbers not reused", a3["name"] == "Patient monitor 003", a3["name"])
# a part edited on its own keeps its name
part = one["parts"][0]
pp = call("PUT", f"/api/assets?id={part['id']}", dict(base, categoryId=dt["id"], name="Monitor 22 inch"), tok)
check("part renamed by hand", pp["name"] == "Monitor 22 inch", pp["name"])
call("PUT", f"/api/assets?id={part['id']}", dict(base, categoryId=dt["id"], name=""), tok, expect=400)
# search finds by type
found = call("GET", "/api/assets?q=Multipara", token=tok)
check("search by type", any(x["id"] == a1["id"] for x in found), [x["name"] for x in found])
# category rename carries the names
cat = dict(pm); cat["name"] = "Patient monitors"
call("PUT", f"/api/assets/categories?id={pm['id']}", cat, tok)
check("category rename carries names", call("GET", f"/api/assets/one?id={a1['id']}", token=tok)["name"] == "Patient monitors 001")
print("FAILS" if FAILS else "ALL PASS", FAILS if FAILS else "")
sys.exit(1 if FAILS else 0)
