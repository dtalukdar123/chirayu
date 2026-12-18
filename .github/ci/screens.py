"""CI only: screenshots of the change-054 screens against the running API (see db-test.yml)."""
import json, os, urllib.request
from playwright.sync_api import sync_playwright

BASE = "http://localhost:5080"
os.makedirs("/tmp/shots", exist_ok=True)
ids = json.load(open("/tmp/ci-ids.json"))
import threading, http.server
SEEN = []
REPLY = {"vitals": {"tempF": "101.2", "pulse": 92, "bpSystolic": 130, "bpDiastolic": 85, "respRate": 18, "spO2": 97, "weightKg": 68, "heightCm": 999},
         "complaints": "Fever x 3 days; dry cough x 2 days", "history": "No known drug allergy. Diabetic on metformin.", "examination": "Throat congested. Chest clear.",
         "impression": "Acute upper respiratory tract infection", "advice": "Plenty of fluids. Steam inhalation. Come back if breathless.", "clinicalNotes": "",
         "diagnoses": [{"name": "Acute upper respiratory infection", "icd10": "J06.9"}, {"name": "Type 2 diabetes", "icd10": "bad-code"}],
         "medicines": [{"name": "Paracetamol 650", "dose": "1 tab", "frequency": "TDS", "route": "Oral", "days": 3, "instruction": "After food"},
                       {"name": "Cetirizine", "dose": "1 tab", "frequency": "HS", "days": "5 days", "instruction": ""}],
         "investigations": ["CBC", "Dengue NS1", "CBC"], "followUpDays": 5, "secret": "dropped",
         "transcript": [{"speaker": "DOCTOR", "text": "What is the problem?"}, {"speaker": "PATIENT", "text": "Fever for three days."}, {"speaker": "X", "text": "hm"}],
         "warnings": ["Patient is diabetic: check sugar"]}
MODE = {"fail": False}


class Mock(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length", 0)); body = json.loads(self.rfile.read(n))
        SEEN.append({"path": self.path, "key": self.headers.get("x-api-key"), "ver": self.headers.get("anthropic-version"), "body": body})
        if MODE["fail"]:
            out = json.dumps({"type": "error", "error": {"type": "overloaded_error", "message": "Overloaded"}}).encode(); self.send_response(529)
        else:
            out = json.dumps({"id": "msg_1", "type": "message", "content": [{"type": "text", "text": "Here is the note:\n" + json.dumps(REPLY) + "\nDone."}],
                              "usage": {"input_tokens": 1200, "output_tokens": 600}}).encode(); self.send_response(200)
        self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(out))); self.end_headers(); self.wfile.write(out)

    def log_message(self, *a): pass


srv = http.server.ThreadingHTTPServer(("127.0.0.1", 5099), Mock)
threading.Thread(target=srv.serve_forever, daemon=True).start()


req = urllib.request.Request(BASE + "/api/auth/login", method="POST", headers={"Content-Type": "application/json"},
                             data=json.dumps({"username": "admin", "password": os.environ["ADMIN_PW"]}).encode())
session = json.loads(urllib.request.urlopen(req).read())
errors = []


def shot(page, name):
    import base64
    path = f"/tmp/shots/{name}.jpg"
    page.screenshot(path=path, full_page=False, type="jpeg", quality=55)
    print("shot", name, flush=True)
    data = base64.b64encode(open(path, "rb").read()).decode()
    for i in range(0, len(data), 1500):
        print(f"B64|{name}|{i // 1500}|{data[i:i + 1500]}", flush=True)


with sync_playwright() as p:
    b = p.chromium.launch()
    pg = b.new_page(viewport={"width": 1440, "height": 900})
    pg.on("pageerror", lambda e: errors.append(str(e)))
    pg.goto(BASE + "/login.html")
    pg.evaluate("s => sessionStorage.setItem('hmis.session', JSON.stringify(s))", session)

    def step(name, fn):
        try:
            fn()
        except Exception as e:  # keep going: the other screens still help
            errors.append(f"{name}: {e}")
            try: shot(pg, name + "-error")
            except Exception: pass

    def go(path, name, wait=2500):
        pg.goto(f"{BASE}/{path}")
        pg.wait_for_timeout(wait)
        shot(pg, name)

    def pages():
        go(f"doctor/consult.html?visitId={ids['visit']}", "01-consult-mics", 3500)
        pg.click("#btn-scribe"); pg.wait_for_timeout(500); shot(pg, "02-scribe-panel")
        pg.check("#sc-ok")
        pg.fill("#sc-text", "Doctor: kya taklif hai? Patient: teen din se bukhar hai, khansi do din se. Doctor: temperature 101.2, BP 130 by 85, pulse 92. Paracetamol 650 teen baar khana ke baad, 3 din. CBC aur dengue test. 5 din baad dikhana.")
        pg.click("#sc-go"); pg.wait_for_timeout(2500); shot(pg, "03-suggestions")
        pg.click("dialog[open] .sc-tr summary"); pg.wait_for_timeout(300); shot(pg, "04-suggestions-transcript")
        pg.click("dialog[open] button.btn-primary"); pg.wait_for_timeout(3500)
        pg.click("#sc-x"); pg.wait_for_timeout(300); shot(pg, "05-note-filled")
        pg.evaluate("document.querySelector('.cs-main').scrollTo(0, 600)"); pg.wait_for_timeout(300); shot(pg, "06-note-orders")

    step("pages", pages)
    b.close()

print("page errors:", errors if errors else "none")
