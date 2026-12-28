"""Docs only: runs the saved change tests one after another on one database, so the screens have data to show.
A test that stops part way still leaves its data; nothing here fails the job."""
import glob, os, re, subprocess, sys, time

ROLES = "CIADJ CIAP1 CIBILL CICENS CICEO CIDESK CIDR CIHEAD CIHOD CIHR CIIT CILT CIMERGE CIMGR CIPAY CIPHLEB CIPHM CIPLAIN CIPO CIREG CIREV CISK CISK2 CISTAFF CITSH CIHCG CIINS CICORP CIPH".split()
USER_RE = r"""user\(\s*["']([a-z0-9_]+)["']"""
QUOTE, QUOTE_END = r"""(["'])""", r"""\1"""
tests = sorted(glob.glob(".github/docs/tests/*.py"))
os.makedirs("/tmp/docs-tests", exist_ok=True)
for idx, path in enumerate(tests):
    src = open(path, encoding="utf-8").read()
    k = (idx * 2) % 30
    sfx = f"d{idx:02d}"
    # each test takes other patients
    src = re.sub(r'sql\("SELECT TOP 1 p\.Uhid (.*?) ORDER BY p\.PatientId"\)\[0\]', lambda m: f'sql("SELECT p.Uhid {m.group(1)} ORDER BY p.PatientId OFFSET {k} ROWS FETCH NEXT 1 ROWS ONLY")[0]', src)
    src = src.replace("ORDER BY PatientId OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY", f"ORDER BY PatientId OFFSET {k + 1} ROWS FETCH NEXT 1 ROWS ONLY")
    src = re.sub(r'sql\("SELECT TOP 3 p\.Uhid (.*?) ORDER BY p\.PatientId DESC"\)', lambda m: f'sql("SELECT p.Uhid {m.group(1)} ORDER BY p.PatientId DESC OFFSET {k} ROWS FETCH NEXT 3 ROWS ONLY")', src)
    # its own user names, role codes, employee codes and beds
    for u in sorted(set(re.findall(USER_RE, src)), key=len, reverse=True):
        src = re.sub(QUOTE + re.escape(u) + QUOTE_END, lambda m: m.group(1) + u + sfx + m.group(1), src)
    for r in ROLES:
        src = re.sub(QUOTE + r + QUOTE_END, lambda m: m.group(1) + r + sfx.upper() + m.group(1), src)
    for e in ("CIE001", "CIE002", "CIE003", "CIE004", "CIE005"):
        src = src.replace("'" + e + "'", "'" + e + sfx.upper() + "'").replace('"' + e + '"', '"' + e + sfx.upper() + '"')
    src = src.replace("CIW-101-", f"CIW-{101 + idx}-")
    # a duplicate row from an earlier test is not a stop
    src = src.replace('    if out.returncode:\n        raise SystemExit(', '    if out.returncode and not re.search("duplicate|UNIQUE KEY|PRIMARY KEY", out.stdout + out.stderr, re.I):\n        raise SystemExit(')
    src = src.replace("\nimport ", "\nimport re\nimport ", 1)
    run = f"/tmp/docs-tests/{os.path.basename(path)}"
    open(run, "w", encoding="utf-8").write(src)
    t = time.time()
    r = subprocess.run([sys.executable, run], capture_output=True, text=True, timeout=900)
    out = (r.stdout + r.stderr).strip().splitlines()
    passed = sum(1 for l in out if l.startswith("PASS "))
    print(f"== {os.path.basename(path)}: exit {r.returncode}, {passed} checks passed, {time.time() - t:.0f}s :: {out[-1][:300] if out else ''}", flush=True)
