/*
 * Offline test mode for the admission desk (no server). Same rules as Ipd/IpdAdmissions.cs.
 * Load after ipd-offline.js (wards, rooms, beds, bed types), opd-offline.js (doctors, departments) and emr-offline.js (allergies).
 * Data: localStorage 'hmis.mock.adt'. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.adt';
  const pad = (n, w) => String(n).padStart(w, '0');
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const upper = (v, max) => { const t = clean(v, max); return t && t.toUpperCase(); };
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const lookups = () => window.HMIS_LOOKUPS.lookups;
  const lookupOk = (type, code) => (lookups()[type] || []).some((x) => x.code === code && x.active !== false);
  const lookupName = (type, code) => ((lookups()[type] || []).find((x) => x.code === code) || {}).name || null;
  const classRank = (code) => { const i = (lookups().WARD_CLASS || []).findIndex((x) => x.code === code); return i < 0 ? 0 : (i + 1) * 10; };
  const ROOM_CLASS_MAX = 50, MODES = ['CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT'];
  const ipd = () => store.get('hmis.mock.ipd', null);
  const opd = () => store.get('hmis.mock.opd', null) || { doctors: [], departments: [] };
  const emr = () => store.get('hmis.mock.emr', null) || { clinical: {} };
  const name = (p) => [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  const offset = () => 330 * 60000;
  const localDay = (iso) => new Date(new Date(iso).getTime() + offset()).toISOString().slice(0, 10);
  const fy = () => { const n = new Date(Date.now() + offset()); const s = n.getUTCMonth() >= 3 ? n.getUTCFullYear() : n.getUTCFullYear() - 1; return `${pad(s % 100, 2)}-${pad((s + 1) % 100, 2)}`; };

  function load() { return store.get(KEY, null) || { admissions: [], beds: [], deposits: [], advice: [], seq: {} }; }
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);

  /* ---------------- beds, from the in-patient masters */
  function allBeds() {
    const m = ipd(); if (!m) return [];
    return m.beds.map((b) => {
      const r = m.rooms.find((x) => x.id === b.roomId) || {}, w = m.wards.find((x) => x.id === r.wardId) || {}, t = m.bedTypes.find((x) => x.id === b.bedTypeId) || {};
      const f = m.floors.find((x) => x.id === w.floorId) || {};
      return { bedId: b.id, code: b.code, label: b.label, wardId: w.id, wardCode: w.code, wardName: w.name, floorName: f.name || null, roomNo: r.isOpenBay ? null : r.roomNo,
        isOpenBay: !!r.isOpenBay, isIsolation: !!r.isIsolation, genderPolicy: w.genderPolicy || 'ANY', ageGroup: w.ageGroup || 'ALL', bedTypeId: t.id, bedTypeName: t.name,
        wardClassCode: t.wardClassCode || null, wardClassName: lookupName('WARD_CLASS', t.wardClassCode), classRank: classRank(t.wardClassCode), minimumAdvance: Number(t.minimumAdvance || 0),
        isCritical: !!t.isCritical, isTransit: !!t.isTransit, _ok: b.status === 'ACTIVE' && r.active !== false && w.active !== false, _sort: [w.sortOrder || 0, w.name || '', r.sortOrder || 0, b.sortOrder || 0] };
    });
  }
  const occupied = (db) => new Set(db.beds.filter((x) => !x.toAt).map((x) => x.bedId));
  function freeBeds(db) {
    const taken = occupied(db);
    return allBeds().filter((b) => b._ok && !taken.has(b.bedId))
      .sort((a, b) => a._sort[0] - b._sort[0] || a._sort[1].localeCompare(b._sort[1]) || a._sort[2] - b._sort[2] || a._sort[3] - b._sort[3])
      .map(({ _ok, _sort, ...x }) => x);
  }

  /* ---------------- the patient as the desk sees them */
  function patient(uhid) { return offline.patients().find((p) => p.uhid === uhid && !p.mergedInto) || null; }
  function admitPatient(db, p) {
    const pay = p.payer || { type: 'CASH' }, kin = (p.kin || []).slice().sort((a, b) => (b.emergency ? 1 : 0) - (a.emergency ? 1 : 0))[0];
    const open = db.admissions.find((a) => a.uhid === p.uhid && a.status === 'ADMITTED');
    return { patientId: p.id || 0, uhid: p.uhid, name: name(p), genderCode: p.gender || null, dateOfBirth: p.dob || null, isDobEstimated: !!p.dobEstimated, mobile: p.mobile || null,
      isVip: !!p.isVip, isDeceased: !!p.isDeceased, allergies: (emr().clinical[p.uhid] || {}).allergies || null,
      payerType: pay.type || 'CASH', payerId: pay.payerId || null, payerName: pay.payerName || null, schemeCode: pay.schemeCode || null, schemeName: lookupName('GOV_SCHEME', pay.schemeCode),
      policyNumber: pay.policyNumber || null, memberId: pay.memberId || null, validTill: pay.validTill || null,
      kinName: kin ? kin.name : null, kinRelation: kin ? kin.relation : null, kinPhone: kin ? kin.phone : null,
      openAdmissionId: open ? open.id : null, openIpNo: open ? open.ipNo : null };
  }

  /* ---------------- views */
  const depTotal = (db, id) => db.deposits.filter((d) => d.admissionId === id && d.status === 'OK').reduce((s, d) => s + d.amount, 0);
  function bedOf(db, a) {
    const rows = db.beds.filter((x) => x.admissionId === a.id).sort((x, y) => (x.toAt ? 1 : 0) - (y.toAt ? 1 : 0) || y.fromAt.localeCompare(x.fromAt));
    return rows[0] ? allBeds().find((b) => b.bedId === rows[0].bedId) || null : null;
  }
  function doctor(id) { return opd().doctors.find((d) => d.id === id) || null; }
  function dept(id) { return opd().departments.find((d) => d.id === id) || null; }
  function admissionDto(db, a) {
    const p = patient(a.uhid) || {}, b = bedOf(db, a), d = doctor(a.doctorId), dp = dept(a.departmentId);
    const addr = p.address || {};
    return Object.assign({}, a, {
      name: name(p), genderCode: p.gender || null, dateOfBirth: p.dob || null, isDobEstimated: !!p.dobEstimated, mobile: p.mobile || null, bloodGroupCode: p.bloodGroup || null,
      address: [addr.line1, addr.line2, addr.locality, addr.city].filter(Boolean).join(', ') || null, allergies: (emr().clinical[a.uhid] || {}).allergies || null, isVip: !!p.isVip,
      admissionTypeName: lookupName('ADMISSION_TYPE', a.admissionTypeCode), sourceName: lookupName('ADMISSION_SOURCE', a.sourceCode),
      doctorName: d ? d.name : null, departmentName: dp ? dp.name : null, schemeName: lookupName('GOV_SCHEME', a.schemeCode), entitledClassName: lookupName('WARD_CLASS', a.entitledClassCode),
      bedId: b ? b.bedId : null, bedCode: b ? b.code : null, wardName: b ? b.wardName : null, roomNo: b ? b.roomNo : null, bedTypeName: b ? b.bedTypeName : null,
      bedClassCode: b ? b.wardClassCode : null, bedClassName: b ? b.wardClassName : null, minimumAdvance: b ? b.minimumAdvance : 0,
      depositTotal: depTotal(db, a.id), deposits: db.deposits.filter((x) => x.admissionId === a.id) });
  }
  function adviceDto(db, x) {
    const p = patient(x.uhid) || {}, d = doctor(x.doctorId), dp = dept(x.departmentId), a = x.admissionId ? db.admissions.find((y) => y.id === x.admissionId) : null;
    return Object.assign({}, x, { name: name(p), genderCode: p.gender || null, dateOfBirth: p.dob || null, mobile: p.mobile || null, doctorName: d ? d.name : null,
      departmentName: dp ? dp.name : null, wardClassName: lookupName('WARD_CLASS', x.wardClassCode), ipNo: a ? a.ipNo : null });
  }
  function checkDeposit(d, optional) {
    if (!d || ((d.amount == null || Number(d.amount) === 0) && optional)) { if (optional) return null; err(400, 'Enter the deposit amount', 'amount'); }
    const mode = String(d.mode || 'CASH').trim().toUpperCase();
    if (!MODES.includes(mode)) err(400, 'Choose how the deposit is paid', 'mode');
    const amt = Number(d.amount);
    if (!(amt > 0) || amt > 9999999) err(400, 'Deposit: more than 0 and up to 99,99,999', 'amount');
    if (Math.round(amt * 100) !== amt * 100) err(400, 'Deposit: rupees and paise only', 'amount');
    const ref = clean(d.reference, 60);
    if (mode !== 'CASH' && !ref) err(400, `Enter the ${({ CARD: 'card slip', UPI: 'UPI transaction', CHEQUE: 'cheque' })[mode] || 'NEFT/UTR'} number`, 'reference');
    return { mode, amount: amt, reference: ref };
  }
  function addDeposit(db, admissionId, d, who) {
    const f = fy(); db.seq['dep' + f] = (db.seq['dep' + f] || 0) + 1;
    const x = { id: next(db, 'deposit'), admissionId, receiptNo: `DEP/${f}/${pad(db.seq['dep' + f], 6)}`, mode: d.mode, amount: d.amount, reference: d.reference,
      receivedAt: new Date().toISOString(), receivedBy: who, status: 'OK', cancelReason: null };
    db.deposits.push(x); offline.audit('ipd.Deposit', x.receiptNo, 'C', null, d, who);
    return x;
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'ipd') return offline.PASS;
    const p2 = parts[2], p3 = parts[3];
    if (!['free-beds', 'admit-patient', 'admissions', 'deposits', 'occupancy', 'advice'].includes(p2)) return offline.PASS;
    if (!ipd()) await offline.route('GET', '/api/ipd/summary').catch(() => null);
    if (!store.get('hmis.mock.opd', null)) await offline.route('GET', '/api/departments').catch(() => null);
    const db = load(); body = body || {};
    const done = (r) => { if (!store.set(KEY, db)) err(507, 'This browser has no room left in offline test mode.'); return r; };
    const id = q.get('id') ? Number(q.get('id')) : null;

    if (p2 === 'free-beds' && method === 'GET') {
      const g = upper(q.get('gender'), 1), wardId = Number(q.get('wardId')) || null, cls = upper(q.get('wardClass'), 20);
      return freeBeds(db).filter((b) => (!wardId || b.wardId === wardId) && (!cls || b.wardClassCode === cls)
        && (!g || b.genderPolicy === 'ANY' || (b.genderPolicy === 'MALE' && g === 'M') || (b.genderPolicy === 'FEMALE' && g === 'F')));
    }
    if (p2 === 'admit-patient' && method === 'GET') {
      const u = upper(q.get('uhid'), 20); if (!u) err(400, 'Enter the UHID', 'uhid');
      const p = patient(u); if (!p) err(404, `No patient with UHID ${u}`);
      return { patient: admitPatient(db, p), advice: db.advice.filter((x) => x.uhid === u && x.status === 'OPEN').map((x) => adviceDto(db, x)) };
    }
    if (p2 === 'occupancy' && method === 'GET') {
      return db.beds.filter((x) => !x.toAt).map((x) => {
        const a = db.admissions.find((y) => y.id === x.admissionId && y.status === 'ADMITTED'); if (!a) return null;
        const v = admissionDto(db, a);
        return { bedId: x.bedId, admissionId: a.id, ipNo: a.ipNo, uhid: a.uhid, name: v.name, genderCode: v.genderCode, dateOfBirth: v.dateOfBirth, admittedAt: a.admittedAt,
          doctorName: v.doctorName, departmentName: v.departmentName, diagnosis: a.diagnosis, payerType: a.payerType, payerName: a.payerName, schemeCode: a.schemeCode,
          isMlc: a.isMlc, isVip: v.isVip, allergies: v.allergies, depositTotal: v.depositTotal, minimumAdvance: v.minimumAdvance, expectedDays: a.expectedDays };
      }).filter(Boolean);
    }

    if (p2 === 'admissions' && method === 'GET' && !p3) {
      let st = upper(q.get('status'), 12); const from = q.get('from'), to = q.get('to'), term = (clean(q.get('q'), 60) || '').toUpperCase();
      if (!st) st = from || to ? 'ALL' : 'ADMITTED';
      return db.admissions.filter((a) => (st === 'ALL' || a.status === st) && (!from || localDay(a.admittedAt) >= from) && (!to || localDay(a.admittedAt) <= to))
        .map((a) => admissionDto(db, a))
        .filter((a) => !term || a.ipNo.startsWith(term) || a.uhid.startsWith(term) || (a.mobile || '').startsWith(term) || a.name.toUpperCase().includes(term))
        .sort((a, b) => b.admittedAt.localeCompare(a.admittedAt)).slice(0, 500);
    }
    if (p2 === 'admissions' && p3 === 'one' && method === 'GET') {
      const ip = upper(q.get('ipNo'), 20);
      const a = db.admissions.find((x) => (id && x.id === id) || (ip && x.ipNo === ip)); if (!a) err(404, 'Admission not found');
      return admissionDto(db, a);
    }
    if (p2 === 'admissions' && !p3 && method === 'POST') {
      const uhid = upper(body.uhid, 20); if (!uhid) err(400, 'Choose the patient', 'uhid');
      const bedId = Number(body.bedId) || null; if (!bedId) err(400, 'Choose a bed', 'bedId');
      const doctorId = Number(body.doctorId) || null; if (!doctorId) err(400, 'Choose the admitting consultant', 'doctorId');
      const type = upper(body.admissionTypeCode, 20) || 'PLANNED', source = upper(body.sourceCode, 20) || (body.adviceId ? 'OPD' : 'DIRECT');
      const attMobile = clean(body.attendantMobile, 15);
      if (attMobile && !/^[6-9]\d{9}$/.test(attMobile)) err(400, "Attendant's mobile: 10 digits", 'attendantMobile');
      if (body.expectedDays != null && (body.expectedDays < 0 || body.expectedDays > 365)) err(400, 'Expected stay: 0 to 365 days', 'expectedDays');
      const isMlc = body.isMlc === true, mlcNo = clean(body.mlcNo, 40);
      if (isMlc && !mlcNo) err(400, 'Enter the MLC number (or untick medico-legal case)', 'mlcNo');
      const dep = checkDeposit(body.deposit, true);
      if (!lookupOk('ADMISSION_TYPE', type)) err(400, 'Choose the admission type', 'admissionTypeCode');
      if (!lookupOk('ADMISSION_SOURCE', source)) err(400, 'Choose where the admission comes from', 'sourceCode');
      const relation = upper(body.attendantRelation, 20);
      if (relation && !lookupOk('RELATION', relation)) err(400, "Choose the attendant's relation", 'attendantRelation');
      const pt = patient(uhid); if (!pt) err(400, `No patient with UHID ${uhid}`, 'uhid');
      const p = admitPatient(db, pt);
      if (p.isDeceased) err(400, 'This patient is recorded as deceased', 'uhid');
      if (p.openIpNo) err(409, `${p.name} is already admitted (${p.openIpNo}). Transfer the bed instead.`);
      const doc = doctor(doctorId); if (!doc || doc.active === false) err(400, 'Choose an active consultant of this unit', 'doctorId');
      const deptId = Number(body.departmentId) || doc.departmentId;
      let adv = null;
      if (body.adviceId) {
        adv = db.advice.find((x) => x.id === Number(body.adviceId));
        if (!adv || adv.uhid !== uhid) err(400, 'That admission advice is not for this patient', 'adviceId');
        if (adv.status !== 'OPEN') err(409, 'That admission advice has already been dealt with');
      }
      const bed = freeBeds(db).find((b) => b.bedId === bedId); if (!bed) err(409, 'That bed is no longer free. Choose another.');
      if ((bed.genderPolicy === 'MALE' && p.genderCode === 'F') || (bed.genderPolicy === 'FEMALE' && p.genderCode === 'M')) err(400, `${bed.wardName} is a ${bed.genderPolicy.toLowerCase()} ward`, 'bedId');
      let entitled = null, upgrade = false;
      if (p.payerType !== 'CASH') {
        entitled = upper(body.entitledClassCode, 20);
        if (!entitled && p.payerType === 'GOV') err(400, `Choose the ward class ${p.schemeName || p.schemeCode} covers`, 'entitledClassCode');
        if (entitled) {
          if (!lookupOk('WARD_CLASS', entitled)) err(400, 'Choose a ward class', 'entitledClassCode');
          const rank = classRank(entitled);
          upgrade = bed.classRank <= ROOM_CLASS_MAX && rank <= ROOM_CLASS_MAX && bed.classRank > rank;
          if (upgrade && body.upgradeConsent !== true) err(400, `The bed is ${bed.wardClassName}, above the covered class. Take the patient's written consent to pay the difference, then tick it.`, 'upgradeConsent');
        }
      }
      db.seq.ipno = (db.seq.ipno || 0) + 1;
      const now = new Date().toISOString();
      const a = { id: next(db, 'admission'), ipNo: 'IP' + pad(db.seq.ipno, 6), patientId: p.patientId, uhid, admittedAt: now, admissionTypeCode: type, sourceCode: source,
        visitId: Number(body.visitId) || (adv && adv.visitId) || null, adviceId: adv ? adv.id : null, departmentId: deptId, doctorId, diagnosis: clean(body.diagnosis, 300),
        payerType: p.payerType, payerId: p.payerId, payerName: p.payerName, schemeCode: p.schemeCode, policyNumber: p.policyNumber, memberId: p.memberId,
        entitledClassCode: entitled, upgradeConsent: upgrade && body.upgradeConsent === true, isMlc, mlcNo: isMlc ? mlcNo : null,
        attendantName: clean(body.attendantName, 100), attendantRelation: relation, attendantMobile: attMobile, expectedDays: body.expectedDays ?? null, remarks: clean(body.remarks, 300),
        status: 'ADMITTED', cancelReason: null, dischargedAt: null, createdBy: who };
      db.admissions.push(a);
      db.beds.push({ id: next(db, 'ab'), admissionId: a.id, bedId, fromAt: now, toAt: null, reason: 'ADMIT', createdBy: who });
      if (adv) { adv.status = 'ADMITTED'; adv.admissionId = a.id; }
      if (dep) addDeposit(db, a.id, dep, who);
      offline.audit('ipd.Admission', a.ipNo, 'C', null, { uhid, bed: bed.code, type, source, doctorId, payerType: p.payerType, entitled, upgrade, deposit: dep && dep.amount }, who);
      return done(admissionDto(db, a));
    }
    if (p2 === 'admissions' && p3 === 'transfer' && method === 'POST') {
      const bedId = Number(body.bedId) || null; if (!bedId) err(400, 'Choose the new bed', 'bedId');
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the patient is moved (doctor\'s advice, patient\'s request, upgrade ...)', 'reason');
      const a = db.admissions.find((x) => x.id === id); if (!a) err(404, 'Admission not found');
      if (a.status !== 'ADMITTED') err(409, 'Only a patient who is admitted now can be moved');
      const ipb = store.get('hmis.mock.ipbill', null);
      if (ipb && ipb.bills.some((b) => b.admissionId === a.id && b.status === 'FINAL')) err(409, 'The final bill is made. Cancel it before moving the patient.');
      const cur = db.beds.find((x) => x.admissionId === a.id && !x.toAt);
      if (cur && cur.bedId === bedId) err(400, 'The patient is already in that bed', 'bedId');
      const bed = freeBeds(db).find((b) => b.bedId === bedId); if (!bed) err(409, 'That bed is no longer free. Choose another.');
      if (bed.isTransit) err(400, `${bed.bedTypeName} is only for the first hours after arrival; move the patient to a ward bed`, 'bedId');
      const p = patient(a.uhid) || {};
      if ((bed.genderPolicy === 'MALE' && p.gender === 'F') || (bed.genderPolicy === 'FEMALE' && p.gender === 'M')) err(400, `${bed.wardName} is a ${bed.genderPolicy.toLowerCase()} ward`, 'bedId');
      if (a.payerType !== 'CASH' && a.entitledClassCode) {
        const rank = classRank(a.entitledClassCode), up = bed.classRank <= ROOM_CLASS_MAX && rank <= ROOM_CLASS_MAX && bed.classRank > rank;
        if (up && !a.upgradeConsent && body.upgradeConsent !== true) err(400, `The bed is ${bed.wardClassName}, above the covered class. Take the patient's written consent to pay the difference, then tick it.`, 'upgradeConsent');
        if (up && body.upgradeConsent === true) a.upgradeConsent = true;
      }
      const now = new Date().toISOString();
      if (cur) cur.toAt = now;
      db.beds.push({ id: next(db, 'ab'), admissionId: a.id, bedId, fromAt: now, toAt: null, reason: 'TRANSFER', createdBy: who });
      offline.audit('ipd.Admission', a.ipNo, 'U', { bed: cur ? cur.bedId : null }, { bed: bed.code, why }, who);
      return done(admissionDto(db, a));
    }
    if (p2 === 'admissions' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the admission is cancelled', 'reason');
      const a = db.admissions.find((x) => x.id === id); if (!a) err(404, 'Admission not found');
      if (a.status !== 'ADMITTED') err(409, 'Only a current admission can be cancelled');
      if (Date.now() - new Date(a.admittedAt).getTime() > 24 * 3600e3) err(409, 'An admission can be cancelled only within 24 hours. After that, discharge the patient.');
      if (db.deposits.some((d) => d.admissionId === id && d.status === 'OK')) err(409, 'Cancel (hand back) the deposits first');
      a.status = 'CANCELLED'; a.cancelReason = why;
      db.beds.filter((x) => x.admissionId === id && !x.toAt).forEach((x) => { x.toAt = new Date().toISOString(); });
      if (a.adviceId) { const adv = db.advice.find((x) => x.id === a.adviceId); if (adv) { adv.status = 'OPEN'; adv.admissionId = null; } }
      offline.audit('ipd.Admission', a.ipNo, 'U', { status: 'ADMITTED' }, { why }, who);
      return done(admissionDto(db, a));
    }

    if (p2 === 'deposits' && !p3 && method === 'POST') {
      const d = checkDeposit(body, false);
      const a = db.admissions.find((x) => x.id === Number(q.get('admissionId'))); if (!a) err(404, 'Admission not found');
      if (a.status !== 'ADMITTED') err(409, 'Deposits are taken only while the patient is admitted');
      return done(addDeposit(db, a.id, d, who));
    }
    if (p2 === 'deposits' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the deposit is cancelled', 'reason');
      const d = db.deposits.find((x) => x.id === id); if (!d) err(404, 'Deposit not found');
      if (d.status !== 'OK') err(409, 'This deposit is already cancelled');
      if (localDay(d.receivedAt) !== localDay(new Date().toISOString())) err(409, 'Only a deposit taken today can be cancelled. Refund it in the final bill.');
      d.status = 'CANCELLED'; d.cancelReason = why;
      offline.audit('ipd.Deposit', d.receiptNo, 'U', { amount: d.amount, mode: d.mode }, { why }, who);
      return done(d);
    }

    if (p2 === 'advice' && !p3 && method === 'GET') {
      const st = upper(q.get('status'), 10) || 'OPEN', days = Math.min(365, Math.max(1, Number(q.get('days')) || 30)), visitId = Number(q.get('visitId')) || null;
      const since = Date.now() - days * 864e5;
      return db.advice.filter((x) => (st === 'ALL' || x.status === st) && (!visitId || x.visitId === visitId) && new Date(x.createdAt).getTime() >= since)
        .sort((a, b) => (a.urgency === 'URGENT' ? 0 : 1) - (b.urgency === 'URGENT' ? 0 : 1) || b.createdAt.localeCompare(a.createdAt)).map((x) => adviceDto(db, x));
    }
    if (p2 === 'advice' && !p3 && method === 'POST') {
      const uhid = upper(body.uhid, 20); if (!uhid) err(400, 'Choose the patient', 'uhid');
      const doctorId = Number(body.doctorId) || null; if (!doctorId) err(400, 'Choose the consultant', 'doctorId');
      const urgency = upper(body.urgency, 10) || 'ROUTINE'; if (!['ROUTINE', 'URGENT'].includes(urgency)) err(400, 'Urgency: routine or urgent', 'urgency');
      if (body.expectedDays != null && (body.expectedDays < 0 || body.expectedDays > 365)) err(400, 'Expected stay: 0 to 365 days', 'expectedDays');
      const cls = upper(body.wardClassCode, 20); if (cls && !lookupOk('WARD_CLASS', cls)) err(400, 'Choose a ward class', 'wardClassCode');
      if (!patient(uhid)) err(400, `No patient with UHID ${uhid}`, 'uhid');
      const doc = doctor(doctorId); if (!doc) err(400, 'Choose a consultant of this unit', 'doctorId');
      if (db.advice.some((x) => x.uhid === uhid && x.status === 'OPEN')) err(409, 'Admission is already advised for this patient. The admission desk has it.');
      if (db.admissions.some((x) => x.uhid === uhid && x.status === 'ADMITTED')) err(409, 'This patient is already admitted');
      const x = { id: next(db, 'advice'), patientId: 0, uhid, visitId: Number(body.visitId) || null, doctorId, departmentId: Number(body.departmentId) || doc.departmentId, urgency,
        wardClassCode: cls, diagnosis: clean(body.diagnosis, 300), expectedDays: body.expectedDays ?? null, notes: clean(body.notes, 300), status: 'OPEN', admissionId: null,
        cancelReason: null, createdAt: new Date().toISOString(), createdBy: who };
      db.advice.push(x); offline.audit('emr.AdmissionAdvice', String(x.id), 'C', null, { uhid, doctorId, urgency, cls }, who);
      return done(adviceDto(db, x));
    }
    if (p2 === 'advice' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the advice is cancelled (patient declined, referred …)', 'reason');
      const x = db.advice.find((y) => y.id === id && y.status === 'OPEN'); if (!x) err(409, 'Only open advice can be cancelled');
      x.status = 'CANCELLED'; x.cancelReason = why; offline.audit('emr.AdmissionAdvice', String(x.id), 'U', null, { why }, who);
      return done(adviceDto(db, x));
    }
    return err(404, 'Not available in offline test mode: ' + method + ' /api/ipd/' + parts.slice(2).join('/'));
  });
})();
