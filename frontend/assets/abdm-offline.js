/*
 * Offline test mode: /api/abdm/* answered in the browser, like the server's ABDM simulator (Abdm/AbhaGateway.cs).
 *   Every OTP is 123456. Aadhaar ending in 0: the person already has an ABHA.
 *   Login by mobile ending in an even digit: two ABHAs on that mobile. Aadhaar-linked mobile = 98290 + last 5 Aadhaar digits.
 */
(function () {
  const H = window.HMIS;
  if (!H || !H.offline) return;
  const OTP = '123456', SUFFIX = 'sbx';
  const S = {};                         // sid -> session
  const MEN = ['Ramesh', 'Suresh', 'Vikram', 'Arjun', 'Mahesh', 'Rohit', 'Deepak', 'Kailash'];
  const WOMEN = ['Sunita', 'Pooja', 'Kavita', 'Meena', 'Priya', 'Neha', 'Rekha', 'Anita'];
  const LAST = ['Sharma', 'Meena', 'Gupta', 'Jain', 'Choudhary', 'Saini', 'Agarwal', 'Rathore'];
  const digits = (s) => String(s || '').replace(/\D/g, '');
  const hash = (s) => [...s].reduce((a, c) => (a * 31 + c.charCodeAt(0)) | 0, 17) & 0x7fffffff;
  const sid = () => Math.random().toString(16).slice(2) + Date.now().toString(16);

  function person(seed, withAbha) {
    const h = hash(seed), female = h % 2 === 1, first = (female ? WOMEN : MEN)[h % 8], last = LAST[Math.floor(h / 8) % 8];
    const dob = `${1960 + (h % 45)}-${String(1 + (h % 12)).padStart(2, '0')}-${String(1 + (h % 28)).padStart(2, '0')}`;
    const p = { firstName: first, lastName: last, name: `${first} ${last}`, gender: female ? 'F' : 'M', dob, yearOfBirth: Number(dob.slice(0, 4)),
      mobile: '98290' + seed.slice(-5), address: `${10 + (h % 300)}, Malviya Nagar`, pin: '302017', district: 'Jaipur', state: 'Rajasthan', status: 'ACTIVE', kycVerified: true,
      abhaNumber: withAbha ? '91' + String(h % 1e12).padStart(12, '0') : null };
    if (withAbha) { p.abhaAddress = `${first.toLowerCase()}.${last.toLowerCase()}${h % 100}@${SUFFIX}`; p.abhaAddresses = [p.abhaAddress]; }
    return p;
  }
  function existing(n) {
    const hit = H.offline.patients().find((x) => digits(x.abhaNumber) === n);
    return hit ? { existingUhid: hit.uhid, existingName: `${hit.firstName} ${hit.lastName || ''}`.trim() } : {};
  }
  const step = (s, next, message, extra) => Object.assign({ sid: s.id, next, message, simulator: true, profile: next === 'DONE' ? s.p : undefined },
    s.p && s.p.abhaNumber ? existing(s.p.abhaNumber) : {}, extra || {});

  H.offline.handlers.push(async ({ method, parts, q, body, fail, who }) => {
    if (parts[1] !== 'abdm') return H.offline.PASS;
    const b = body || {}, a = parts.slice(2).join('/');
    const get = () => { const s = S[b.sid || q.get('sid')]; if (!s) fail(400, 'This ABHA step has expired (20 minutes). Start again.'); return s; };
    const otp = () => { if (!/^\d{6}$/.test(b.otp || '')) fail(400, 'Enter the 6-digit OTP', 'otp'); if (b.otp !== OTP) fail(400, 'Invalid OTP. (Simulator: use 123456)', 'otp'); };
    if (method === 'GET' && a === 'status') return { mode: 'Simulator', simulator: true, configured: true, addressSuffix: SUFFIX, testOtp: OTP };
    if (a === 'test-share') return { enabled: false };   // the phone test page needs the server

    if (a === 'enrol/start') {
      if (b.consent !== true) fail(400, "The patient's consent is needed to create an ABHA with Aadhaar", 'consent');
      const v = digits(b.value); if (v.length !== 12 || /^[01]/.test(v)) fail(400, 'Aadhaar number has 12 digits and does not start with 0 or 1', 'value');
      const s = { id: sid(), flow: 'enrol', aadhaar: v }; S[s.id] = s;
      return step(s, 'ENTER_OTP', `OTP sent to Aadhaar registered mobile number ending with ******${v.slice(-4)}. (Simulator: OTP is 123456)`);
    }
    if (a === 'enrol/verify') {
      const s = get(); otp();
      const m = digits(b.mobile); if (m.length !== 10 || m[0] < '6') fail(400, 'Enter the 10-digit mobile number to use for the ABHA', 'mobile');
      const old = s.aadhaar.endsWith('0'); s.p = person(s.aadhaar, true); s.isNew = !old;
      if (!old) { s.p.abhaAddress = null; s.p.abhaAddresses = []; }
      s.mobile = m;
      if (s.p.mobile !== m) { s.p.mobile = null; return step(s, 'VERIFY_MOBILE', (old ? 'This Aadhaar already has an ABHA. ' : 'ABHA created. ') + `OTP sent to mobile number ending with ******${m.slice(-4)}. (Simulator: OTP is 123456)`, { isNew: s.isNew }); }
      return after(s, old ? 'This Aadhaar already has an ABHA' : 'Account created successfully');
    }
    if (a === 'enrol/mobile') {
      const s = get(); const m = digits(b.mobile); if (m.length !== 10 || m[0] < '6') fail(400, 'Enter a 10-digit mobile number', 'mobile');
      s.mobile = m; return step(s, 'VERIFY_MOBILE', `OTP sent to mobile number ending with ******${m.slice(-4)}. (Simulator: OTP is 123456)`);
    }
    if (a === 'enrol/mobile-verify') { const s = get(); otp(); s.p.mobile = s.mobile; return after(s, 'Mobile number is now successfully linked to your Account'); }
    if (a === 'enrol/address') {
      const s = get(); let x = String(b.address || '').trim().toLowerCase().split('@')[0];
      if (!/^[a-z0-9][a-z0-9._]{2,30}[a-z0-9]$/.test(x) || /\.\.|__/.test(x)) fail(400, 'ABHA address: 4 to 32 letters or digits, may contain one dot or underscore, not at the start or end', 'address');
      if (x.startsWith('taken')) fail(400, 'This ABHA address is already taken. Choose another.', 'address');
      s.p.abhaAddress = `${x}@${SUFFIX}`; s.p.abhaAddresses = [s.p.abhaAddress];
      return step(s, 'DONE', 'ABHA address created');
    }
    if (a === 'login/start') {
      const m = String(b.method || 'mobile'), v = digits(b.value);
      if (m === 'mobile' && (v.length !== 10 || v[0] < '6')) fail(400, 'Enter the 10-digit mobile number', 'value');
      if (m === 'abha-number' && v.length !== 14) fail(400, 'ABHA number has 14 digits', 'value');
      if (m === 'aadhaar') { if (b.consent !== true) fail(400, "The patient's consent is needed to use Aadhaar", 'consent'); if (v.length !== 12 || /^[01]/.test(v)) fail(400, 'Aadhaar number has 12 digits and does not start with 0 or 1', 'value'); }
      if (m === 'abha-number' && v.endsWith('9')) fail(400, 'ABHA number not found', 'value');
      const s = { id: sid(), flow: 'login', method: m, value: v }; S[s.id] = s;
      return step(s, 'ENTER_OTP', `OTP sent to ${m === 'aadhaar' ? 'Aadhaar registered mobile' : 'mobile number linked to this ABHA'} ending with ******${v.slice(-4)}. (Simulator: OTP is 123456)`);
    }
    if (a === 'login/verify') {
      const s = get(); otp();
      if (s.method !== 'mobile') { s.p = person(s.value, true); if (s.method === 'abha-number') s.p.abhaNumber = s.value; return step(s, 'DONE', 'ABHA verified'); }
      s.accounts = [person(s.value + '1', true)]; if (Number(s.value.slice(-1)) % 2 === 0) s.accounts.push(person(s.value + '2', true));
      s.accounts.forEach((x) => { x.mobile = s.value; });
      if (s.accounts.length === 1) { s.p = s.accounts[0]; return step(s, 'DONE', 'ABHA verified'); }
      return step(s, 'CHOOSE_ACCOUNT', `${s.accounts.length} ABHAs use this mobile number. Choose the patient's.`, { accounts: s.accounts });
    }
    if (a === 'login/account') {
      const s = get(); const hit = (s.accounts || []).find((x) => x.abhaNumber === digits(b.abhaNumber)); if (!hit) fail(400, 'Choose one of the ABHAs listed');
      s.p = hit; return step(s, 'DONE', 'ABHA verified');
    }
    if (method === 'GET' && a === 'card') {
      const s = get(), p = s.p;
      return { dataUrl: 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="640" height="380"><rect width="640" height="380" rx="22" fill="#fff" stroke="#1d4f91" stroke-width="3"/><rect width="640" height="70" rx="22" fill="#1d4f91"/><text x="24" y="44" font-family="Arial" font-size="24" fill="#fff" font-weight="bold">Ayushman Bharat Health Account</text><text x="24" y="146" font-family="Arial" font-size="22" font-weight="bold">${H.esc(p.name)}</text><text x="24" y="216" font-family="Arial" font-size="22">${H.fmtAbha(p.abhaNumber)}</text><text x="24" y="286" font-family="Arial" font-size="20">${H.esc(p.abhaAddress || '')}</text></svg>`) };
    }
    if (a === 'link') {
      const s = get(); const list = H.offline.patients(); const i = list.findIndex((x) => x.uhid === b.uhid && digits(x.abhaNumber) === s.p.abhaNumber);
      if (i < 0) fail(400, 'That patient does not have this ABHA number. Save the registration with it first.');
      Object.assign(list[i], { abhaVerifiedAt: new Date().toISOString(), abhaVerifiedBy: who, abhaAddress: s.p.abhaAddress || list[i].abhaAddress });
      H.offline.savePatients(list);
      return { uhid: b.uhid, abhaNumber: s.p.abhaNumber, verifiedAt: list[i].abhaVerifiedAt };
    }
    function after(s, message) {
      if (!s.isNew && s.p.abhaAddress) return step(s, 'DONE', message);
      const f = s.p.firstName.toLowerCase(), l = s.p.lastName.toLowerCase();
      return step(s, 'CHOOSE_ADDRESS', message, { suggestions: [`${f}.${l}`, `${f}${l}${s.p.dob.slice(2, 4)}`, `${f}_${l}`, `${l}.${f}${s.p.dob.slice(0, 4)}`] });
    }
    // ---------------- Scan and Share and ABDM set-up (change 045), like Abdm/AbdmBridge.cs in the simulator ----------------
    const KEY = 'hmis.mock.abdm';
    const db = H.store.get(KEY, null) || { counters: [], shares: [], messages: [], seq: { c: 0, s: 0, m: 0 } };
    const save = () => H.store.set(KEY, db);
    const day = () => new Date(Date.now() + 330 * 60000).toISOString().slice(0, 10);
    const log = (direction, path, bodyObj, error) => { db.messages.unshift({ id: ++db.seq.m, at: new Date().toISOString(), direction, mode: 'Simulator', method: 'POST', path, requestId: sid(),
      responseTo: null, httpStatus: direction === 'IN' ? 202 : null, ok: true, verified: null, body: bodyObj ? JSON.stringify(bodyObj) : null, error: error || null }); db.messages = db.messages.slice(0, 300); };
    const dto = (x) => {
      const pts = H.offline.patients(), p = x.uhid ? pts.find((y) => y.uhid === x.uhid) : null, m = !x.uhid && x.abhaNumber ? pts.find((y) => digits(y.abhaNumber) === x.abhaNumber) : null;
      const c = db.counters.find((k) => k.code === x.counterCode);
      return Object.assign({}, x, { counterName: c ? c.name : null, patientName: p ? `${p.firstName} ${p.lastName || ''}`.trim() : null, matchUhid: m ? m.uhid : null, matchName: m ? `${m.firstName} ${m.lastName || ''}`.trim() : null });
    };
    const one = (id) => { const x = db.shares.find((y) => y.id === Number(id)); if (!x) fail(404, 'Not found'); return x; };
    if (a === 'shares' && method === 'GET') { const d = q.get('date') || day(); return db.shares.filter((x) => x.tokenDate === d).sort((x, y) => y.tokenNo - x.tokenNo).map(dto); }
    if (a === 'shares/one') return dto(one(q.get('id')));
    if (a === 'shares/link') {
      const x = one(q.get('id')), list = H.offline.patients(), i = list.findIndex((y) => y.uhid === b.uhid); if (i < 0) fail(404, 'Patient not found', 'uhid');
      Object.assign(x, { uhid: b.uhid, status: 'REGISTERED', handledAt: new Date().toISOString(), handledBy: who });
      if (x.abhaNumber && digits(list[i].abhaNumber) === x.abhaNumber && !list[i].abhaVerifiedAt) { Object.assign(list[i], { abhaVerifiedAt: new Date().toISOString(), abhaVerifiedBy: who }); H.offline.savePatients(list); }
      save(); return dto(x);
    }
    if (a === 'shares/status') {
      const x = one(q.get('id')), st = String(b.status || '').toUpperCase(); if (!['DONE', 'DISMISSED', 'WAITING'].includes(st)) fail(400, 'Unknown status');
      Object.assign(x, { status: st, handledAt: new Date().toISOString(), handledBy: who }); save(); return dto(x);
    }
    if (a === 'admin/setup') return { mode: 'Simulator', simulator: true, clientId: null, hasSecret: false, hipId: null, hipName: null, bridgeUrl: null, cmId: 'sbx', gatewayBaseUrl: 'https://dev.abdm.gov.in/api/hiecm',
      verifyCallbacks: true, lastInbound: null, lastAccepted: null };
    if (a === 'admin/counters' && method === 'GET') return db.counters.map((c) => Object.assign({}, c, { sharesToday: db.shares.filter((x) => x.counterCode === c.code && x.tokenDate === day()).length }));
    if (a === 'admin/counters') {
      const code = String(b.code || '').trim().toUpperCase(), name = String(b.name || '').trim();
      if (!/^[A-Z0-9_-]{2,20}$/.test(code)) fail(400, 'Code: 2 to 20 letters, digits, - or _', 'code'); if (name.length < 2) fail(400, 'Name the counter, e.g. OPD registration 1', 'name');
      if (db.counters.some((c) => c.code === code && c.id !== b.id)) fail(409, `Code ${code} is already used`, 'code');
      if (b.id) Object.assign(db.counters.find((c) => c.id === b.id), { code, name, isActive: b.isActive !== false }); else db.counters.push({ id: ++db.seq.c, code, name, isActive: b.isActive !== false });
      save(); return H.offline.route('GET', '/api/abdm/admin/counters');
    }
    if (a === 'admin/messages') { const dir = q.get('dir'), t = (q.get('q') || '').toLowerCase(); return db.messages.filter((m) => (!dir || m.direction === dir) && (!t || m.path.toLowerCase().includes(t) || m.requestId === t)); }
    if (a === 'admin/test-session' || a === 'admin/register-bridge' || a === 'admin/register-hip') { log('OUT', a, null, 'Simulator: not sent to ABDM'); save(); return { ok: true, message: 'Simulator: logged, not sent to ABDM.' }; }
    if (a === 'admin/simulate-share') {
      const name = String(b.name || 'Test Patient').trim(), addr = b.abhaAddress || name.toLowerCase().replace(/\s+/g, '.') + '@' + SUFFIX, d = day();
      const shareBody = { intent: 'PROFILE_SHARE', metaData: { context: b.counter }, profile: { patient: { abhaNumber: b.abhaNumber, abhaAddress: addr, name, gender: b.gender, yearOfBirth: String(b.yearOfBirth || 1980), phoneNumber: '******' + String(b.mobile || '').slice(-4) } } };
      log('IN', '/api/v3/hip/patient/share (played from the set-up screen)', shareBody, 'Test, not from ABDM');
      let x = db.shares.find((y) => y.abhaAddress === addr && y.tokenDate === d && y.status !== 'DISMISSED' && Date.now() - Date.parse(y.receivedAt) < 30 * 60000);
      if (!x) {
        x = { id: ++db.seq.s, tokenDate: d, tokenNo: db.shares.filter((y) => y.tokenDate === d).reduce((m, y) => Math.max(m, y.tokenNo), 0) + 1, counterCode: b.counter || null,
          abhaNumber: digits(b.abhaNumber).length === 14 ? digits(b.abhaNumber) : null, abhaAddress: addr, name, gender: b.gender || 'M', dateOfBirth: `${b.yearOfBirth || 1980}-06-15`, yearOfBirth: b.yearOfBirth || 1980,
          mobile: digits(b.mobile).slice(-10) || null, address: '12, Malviya Nagar', district: 'Jaipur', state: 'Rajasthan', pin: '302017', status: 'WAITING', receivedAt: new Date().toISOString(), ackStatus: 'SIMULATED', uhid: null };
        db.shares.push(x);
      }
      log('OUT', 'https://dev.abdm.gov.in/api/hiecm/patient-share/v3/on-share', { acknowledgement: { abhaAddress: addr, status: 'SUCCESS', profile: { context: b.counter, tokenNumber: String(x.tokenNo), expiry: '1800' } } }, 'Simulator: not sent to ABDM');
      save(); return dto(x);
    }
    return fail(404, 'Not available in offline test mode: ' + method + ' /api/abdm/' + a);
  });
})();
