/*
 * Emergency (change 041): shared parts of the emergency screens, and offline test mode.
 *   HMIS.er.registerDialog()          register a patient: one already registered, a new one (least details) or an unknown patient
 *   HMIS.er.openVisit(id, onChange)   the patient's emergency record with every action: triage, bay, doctor, note, MLC, observation, disposition
 *   HMIS.er.LEVEL / ARRIVAL / MLC / DISP, waitText(), targetMinutes()
 * Load after hmis.js and opd.js (patient picker). The offline part follows Emergency/ErService.cs.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || H.er) return;
  const { $, $$, esc, api, ui, store } = H;

  const LEVEL = { RED: ['Red', 'Immediate: life or limb at risk'], YELLOW: ['Yellow', 'Urgent: see within 30 minutes'], GREEN: ['Green', 'Can wait: see within 2 hours'], BLACK: ['Black', 'Dead or not expected to survive'] };
  const LEVEL_COLOR = { RED: '#D92D20', YELLOW: '#D9A400', GREEN: '#14894E', BLACK: '#2B2F33' };
  const ARRIVAL = { WALK_IN: 'Walked in', AMBULANCE: 'Ambulance', REFERRED: 'Referred', POLICE: 'Brought by police', OTHER: 'Other' };
  const MLC = { RTA: 'Road accident', ASSAULT: 'Assault', POISONING: 'Poisoning', BURNS: 'Burns', FALL: 'Fall from height', HANGING: 'Hanging', DROWNING: 'Drowning', ANIMAL_BITE: 'Animal or snake bite', OTHER: 'Other' };
  const DISP = { ADMIT: 'Admit (convert to IP)', OT: 'Shift to OT (emergency surgery)', DISCHARGE: 'Discharge', REFER: 'Refer to another hospital', LAMA: 'Left against medical advice (LAMA)', ABSCONDED: 'Absconded', DEATH: 'Died in the emergency', BROUGHT_DEAD: 'Brought dead' };
  const DISP_DONE = { ADMIT: 'Sent for admission', OT: 'Shifted to OT', DISCHARGE: 'Discharged', REFER: 'Referred out', LAMA: 'LAMA', ABSCONDED: 'Absconded', DEATH: 'Died', BROUGHT_DEAD: 'Brought dead' };
  const STATUS = { WAITING: 'Not triaged', TRIAGED: 'Waiting for doctor', IN_TREATMENT: 'With doctor', OBSERVATION: 'Under observation', DISPOSED: 'Left', CANCELLED: 'Cancelled' };
  const OPEN = ['WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION'];
  /** Minutes within which a doctor should see the patient, by triage. */
  const targetMinutes = (level) => ({ RED: 0, YELLOW: 30, GREEN: 120 })[level] ?? 15;
  const mins = (iso) => Math.max(0, Math.round((Date.now() - new Date(iso)) / 60000));
  const waitText = (m) => m < 60 ? m + ' min' : m < 1440 ? Math.floor(m / 60) + ' h ' + (m % 60) + ' min' : Math.floor(m / 1440) + ' d ' + Math.floor((m % 1440) / 60) + ' h';
  const levelTag = (l) => l ? `<span class="er-lvl" style="--lc:${LEVEL_COLOR[l]}">${esc(LEVEL[l][0])}</span>` : '<span class="er-lvl none">Not triaged</span>';
  const ageSex = (r) => { const a = r.dob ? H.ageFrom(r.dob) : null; return [r.gender ? H.lookupName('GENDER', r.gender) : '', a ? a.text : ''].filter(Boolean).join(', '); };
  const vitalsText = (v) => [v.pulse != null && `P ${v.pulse}`, v.bpSystolic != null && `BP ${v.bpSystolic}/${v.bpDiastolic}`, v.respRate != null && `RR ${v.respRate}`,
    v.spO2 != null && `SpO₂ ${v.spO2}%`, v.tempF != null && `T ${v.tempF}°F`, v.gcs != null && `GCS ${v.gcs}`, v.painScore != null && `Pain ${v.painScore}/10`, v.rbs != null && `RBS ${v.rbs}`].filter(Boolean).join(' · ');
  const fy = () => { const d = new Date(); const s = d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1; return `${String(s % 100).padStart(2, '0')}-${String((s + 1) % 100).padStart(2, '0')}`; };

  /* ================================================================ offline test mode */
  if (H.config.offline) {
    const { offline } = H;
    const KEY = 'hmis.mock.er';
    const pad = (n, w) => String(n).padStart(w, '0');
    const now = () => new Date().toISOString();
    const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
    function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
    const opdDb = () => store.get('hmis.mock.opd', null) || { departments: [], doctors: [], visits: [], counters: {}, seq: {} };
    const emrDb = () => store.get('hmis.mock.emr', null) || { encounters: [], orders: [] };
    const adtDb = () => store.get('hmis.mock.adt', null) || { admissions: [], beds: [], deposits: [], advice: [], seq: {} };
    function load() {
      let db = store.get(KEY, null);
      if (db) return db;
      db = { bays: [], visits: [], events: [], seq: {} };
      [['R1', 'Resuscitation 1', 'RED'], ['R2', 'Resuscitation 2', 'RED'], ['R3', 'Resuscitation 3', 'RED'], ['Y1', 'Acute 1', 'YELLOW'], ['Y2', 'Acute 2', 'YELLOW'], ['Y3', 'Acute 3', 'YELLOW'],
        ['Y4', 'Acute 4', 'YELLOW'], ['Y5', 'Acute 5', 'YELLOW'], ['Y6', 'Acute 6', 'YELLOW'], ['G1', 'Minor 1', 'GREEN'], ['G2', 'Minor 2', 'GREEN'], ['G3', 'Minor 3', 'GREEN'], ['G4', 'Minor 4', 'GREEN']]
        .forEach(([code, name, zone], i) => db.bays.push({ id: i + 1, code, name, zone, sortOrder: (i + 1) * 10, active: true }));
      db.seq.bay = db.bays.length;
      return db;
    }
    const save = (db) => store.set(KEY, db);
    const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
    const patients = () => H.offline.patients();
    const event = (db, id, kind, text, by) => db.events.push({ id: next(db, 'ev'), erVisitId: id, at: now(), kind, text: String(text).slice(0, 1000), by });
    const docOf = (id) => opdDb().doctors.find((d) => d.id === Number(id));
    function row(db, v) {
      const p = patients().find((x) => x.uhid === v.uhid) || {}, b = db.bays.find((x) => x.id === v.bayId), d = docOf(v.doctorId);
      const e = v.visitId ? (emrDb().encounters || []).find((x) => x.visitId === v.visitId) : null;
      const adv = v.adviceId ? (adtDb().advice || []).find((x) => x.id === v.adviceId) : null;
      const adm = adv && adv.admissionId ? (adtDb().admissions || []).find((x) => x.id === adv.admissionId) : null;
      return Object.assign({}, v, { patientName: [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' '), gender: p.gender, dob: p.dob, mobile: p.mobile && p.mobile !== '0000000000' ? p.mobile : null,
        bayCode: b ? b.code : null, bayName: b ? b.name : null, bayZone: b ? b.zone : null, doctorName: d ? d.name : null, policeInformed: !!v.policeInformedAt,
        noteStatus: e ? e.status : null, impression: e ? e.impression || null : null, ordersPending: e ? (emrDb().orders || []).filter((o) => o.encounterId === e.id && o.status === 'ORDERED').length : 0,
        adviceStatus: adv ? adv.status : null, ipNo: adm ? adm.ipNo : null, allergies: null, otSurgeonName: v.otSurgeonId ? (docOf(v.otSurgeonId) || {}).name || null : null,
        visitNo: v.visitId ? ((opdDb().visits || []).find((x) => x.id === v.visitId) || {}).visitNo || null : null,
        visitBillStatus: v.visitId ? ((opdDb().visits || []).find((x) => x.id === v.visitId) || {}).billStatus || null : null,
        events: db.events.filter((x) => x.erVisitId === v.id).map((x) => ({ at: x.at, kind: x.kind, text: x.text, by: x.by, byName: x.by })) });
    }
    function checkTriage(t) {
      if (!t) return;
      if (t.level && !LEVEL[t.level]) err(400, 'Choose red, yellow, green or black', 'triage.level');
      if (t.gcs != null && (t.gcs < 3 || t.gcs > 15)) err(400, 'GCS is 3 to 15', 'triage.gcs');
      if (t.spO2 != null && t.spO2 > 100) err(400, 'SpO2 is up to 100', 'triage.spO2');
      if ((t.bpSystolic == null) !== (t.bpDiastolic == null)) err(400, 'Enter both BP numbers', 'triage.bpSystolic');
    }
    const vit = (t) => { const s = vitalsText(t); return s ? ' · ' + s : ''; };
    function putInBay(db, v, bayId, by) {
      const b = db.bays.find((x) => x.id === Number(bayId)); if (!b) err(400, 'Choose a bay of this emergency', 'bayId');
      if (!b.active) err(400, `${b.code} is not in use`, 'bayId');
      const other = db.visits.find((x) => x.bayId === b.id && x.id !== v.id && OPEN.includes(x.status));
      if (other) err(409, `${b.code} has another patient (${other.erNo}). Choose a free bay.`);
      v.bayId = b.id; event(db, v.id, 'BAY', `Bay ${b.code} (${b.name})`, by);
    }
    function assignDoctor(db, v, doctorId, by) {
      if (v.doctorId === Number(doctorId)) return;
      const od = opdDb(), d = od.doctors.find((x) => x.id === Number(doctorId) && x.active !== false); if (!d) err(400, 'This doctor is not in the list', 'id');
      const t = H.today();
      const ck = (k, sc) => { const key = `${t}|${k}|${sc}`; od.counters[key] = (od.counters[key] || 0) + 1; return od.counters[key]; };
      if (v.visitId) {
        if ((emrDb().encounters || []).some((e) => e.visitId === v.visitId)) err(409, 'The doctor has started the note. The doctor who wrote it stays; another doctor can see the patient on referral.');
        const ov = od.visits.find((x) => x.id === v.visitId); Object.assign(ov, { doctorId: d.id, departmentId: d.departmentId, tokenNo: ck('TOKEN', d.id), fee: ov.billStatus === 'UNBILLED' ? d.newVisitFee : ov.fee });
      } else {
        od.seq.visit = (od.seq.visit || 0) + 1;
        const seq = ck('VISIT', 0);
        const ov = { id: od.seq.visit, visitNo: 'OP' + t.slice(2).replace(/-/g, '') + pad(seq, 5), visitDate: t, tokenNo: ck('TOKEN', d.id), uhid: v.uhid, doctorId: d.id, departmentId: d.departmentId,
          visitType: 'EMERGENCY', fee: d.newVisitFee, status: 'IN_CONSULT', billStatus: 'UNBILLED', appointmentId: null, arrivedAt: now(), calledAt: null, startedAt: now(), completedAt: null, cancelReason: null, createdBy: by };
        od.visits.push(ov); v.visitId = ov.id;
      }
      store.set('hmis.mock.opd', od);
      event(db, v.id, 'DOCTOR', (v.doctorId ? 'Handed over to Dr ' : 'Seen by Dr ') + d.name, by);
      v.doctorId = d.id; v.seenAt = v.seenAt || now();
      if (['WAITING', 'TRIAGED'].includes(v.status)) v.status = 'IN_TREATMENT';
    }

    offline.handlers.push(async ({ method, parts, q, body, who }) => {
      if (parts[1] !== 'er') return offline.PASS;
      if (!store.get('hmis.mock.opd', null)) await offline.route('GET', '/api/opd/doctors').catch(() => null);
      const db = load(); body = body || {};
      const done = (r) => { save(db); return r; };
      const p2 = parts[2] || '';
      const id = Number(q.get('id'));
      const visit = () => { const v = db.visits.find((x) => x.id === id); if (!v) err(404, 'Emergency visit not found'); return v; };
      const openVisit = () => { const v = visit(); if (!OPEN.includes(v.status)) err(409, `${v.erNo} has left the emergency (${v.status.toLowerCase()})`); return v; };
      const bays = () => db.bays.map((b) => { const o = db.visits.find((v) => v.bayId === b.id && OPEN.includes(v.status)); const p = o ? patients().find((x) => x.uhid === o.uhid) : null;
        return Object.assign({}, b, { occupiedBy: o ? o.id : null, occupiedByErNo: o ? o.erNo : null, occupiedByName: p ? [p.firstName, p.lastName].filter(Boolean).join(' ') : null }); }).sort((a, b) => a.sortOrder - b.sortOrder);

      if (p2 === 'setup') {
        const od = opdDb();
        return { bays: bays(), doctors: od.doctors.filter((d) => d.active !== false).map((d) => { const dep = od.departments.find((x) => x.id === d.departmentId) || {};
            return { id: d.id, name: d.name, departmentName: dep.name || null, isEmergency: /emergenc|casualty|trauma/i.test(dep.name || ''), fee: d.newVisitFee }; }).sort((a, b) => (b.isEmergency - a.isEmergency) || a.name.localeCompare(b.name)),
          departments: od.departments.filter((d) => d.active !== false && (d.kind || 'CLINICAL') === 'CLINICAL').map((d) => ({ id: d.id, name: d.name })),
          levels: Object.keys(LEVEL), arrivals: Object.keys(ARRIVAL), mlcTypes: Object.keys(MLC), dispositions: Object.keys(DISP) };
      }
      if (p2 === 'board') return db.visits.filter((v) => OPEN.includes(v.status)).map((v) => row(db, v))
        .sort((a, b) => ({ RED: 0, YELLOW: 1, GREEN: 2, BLACK: 4 }[a.triageLevel] ?? 3) - ({ RED: 0, YELLOW: 1, GREEN: 2, BLACK: 4 }[b.triageLevel] ?? 3) || a.arrivedAt.localeCompare(b.arrivedAt));
      if (p2 === 'summary') {
        const open = db.visits.filter((v) => OPEN.includes(v.status)), td = H.today(), today = db.visits.filter((v) => v.arrivedAt.slice(0, 10) === td && v.status !== 'CANCELLED');
        return { inside: open.length, notTriaged: open.filter((v) => v.status === 'WAITING').length, notSeen: open.filter((v) => v.status === 'TRIAGED').length, red: open.filter((v) => v.triageLevel === 'RED').length,
          observation: open.filter((v) => v.status === 'OBSERVATION').length, today: today.length, mlcToday: today.filter((v) => v.isMlc).length };
      }
      if (p2 === 'register') {
        const to = q.get('to') || H.today(), from = q.get('from') || to, t = (clean(q.get('q'), 60) || '').toLowerCase(), mlc = q.get('mlc') === '1', disp = q.get('disposition');
        return db.visits.filter((v) => { const d = v.arrivedAt.slice(0, 10); return d >= from && d <= to && (!mlc || v.isMlc) && (!disp || v.disposition === disp); }).map((v) => row(db, v))
          .filter((r) => !t || [r.erNo, r.mlcNo, r.uhid, r.patientName, r.chiefComplaint].some((x) => x && String(x).toLowerCase().includes(t))).sort((a, b) => b.arrivedAt.localeCompare(a.arrivedAt));
      }
      if (p2 === 'one') return row(db, visit());
      if (p2 === 'visits' && method === 'POST') {
        const arrival = (body.arrivalMode || 'WALK_IN').toUpperCase(); if (!ARRIVAL[arrival]) err(400, 'Choose how the patient came', 'arrivalMode');
        const complaint = clean(body.chiefComplaint, 300); if (!complaint) err(400, 'Write what the problem is', 'chiefComplaint');
        if (arrival === 'REFERRED' && !clean(body.referredFrom, 150)) err(400, 'Write which hospital or doctor referred the patient', 'referredFrom');
        checkTriage(body.triage);
        const n = next(db, 'er'), erNo = `ER/${fy()}/${pad(n, 6)}`;
        let uhid = clean(body.uhid, 20);
        if (uhid) {
          uhid = uhid.toUpperCase();
          if (!patients().some((p) => p.uhid === uhid)) err(400, `No patient with UHID ${uhid}`, 'uhid');
          const open = db.visits.find((v) => v.uhid === uhid && OPEN.includes(v.status)); if (open) err(409, `The patient is already in the emergency (${open.erNo})`);
        } else {
          const g = (body.gender || '').toUpperCase(); if (!['M', 'F', 'O', 'T'].includes(g) && !H.lookupName('GENDER', g)) err(400, 'Choose the gender', 'gender');
          const td = new Date(); let dob;
          if (body.dob) dob = body.dob; else if (body.ageYears != null) dob = `${td.getFullYear() - Number(body.ageYears)}-07-01`; else if (body.unknown) dob = `${td.getFullYear() - 35}-07-01`; else err(400, 'Enter the age or the date of birth', 'ageYears');
          const first = body.unknown ? 'Unknown' : clean(body.firstName, 60); if (!first) err(400, 'Enter the name', 'firstName');
          const last = body.unknown ? `${g === 'F' ? 'Female' : g === 'M' ? 'Male' : 'Patient'} ${n}` : clean(body.lastName, 60);
          const mobile = clean(body.mobile, 15) || (body.unknown ? '0000000000' : clean(body.broughtByPhone, 15)); if (!mobile) err(400, "Enter a mobile number (the patient's or the attendant's)", 'mobile');
          uhid = offline.nextUhid();
          const list = patients();
          list.push({ uhid, patientId: list.length + 1, firstName: first, lastName: last, gender: g, dob, dobEstimated: !body.dob, nationality: 'IN', mobile, registeredAt: now(), registeredBy: who, facilityId: 1,
            payer: { type: 'CASH' }, remarks: body.unknown ? `Unknown patient brought to the emergency (${erNo}).` : `Registered in the emergency (${erNo}).`, kin: body.broughtBy ? [{ name: body.broughtBy, phone: body.broughtByPhone || null, isEmergency: true }] : [] });
          H.offline.savePatients(list);
        }
        const t = body.triage || {}, m = body.mlc || {};
        if (m.isMlc && !MLC[(m.mlcType || '').toUpperCase()]) err(400, 'Choose the kind of medico-legal case', 'mlc.mlcType');
        const v = { id: n, erNo, uhid, arrivedAt: now(), arrivalMode: arrival, referredFrom: clean(body.referredFrom, 150), broughtBy: clean(body.broughtBy, 100), broughtByPhone: clean(body.broughtByPhone, 15),
          broughtByRelation: clean(body.broughtByRelation, 50), isUnknown: !!body.unknown && !clean(body.uhid, 20), identifyingMarks: clean(body.identifyingMarks, 300), chiefComplaint: complaint,
          isMlc: !!m.isMlc, mlcNo: m.isMlc ? `MLC/${fy()}/${pad(next(db, 'mlc'), 6)}` : null, mlcType: m.isMlc ? m.mlcType.toUpperCase() : null, policeStation: m.isMlc ? clean(m.policeStation, 100) : null,
          policeInformedAt: m.isMlc ? m.policeInformedAt || null : null, policeOfficer: m.isMlc ? clean(m.policeOfficer, 100) : null, mlcNotes: m.isMlc ? clean(m.notes, 500) : null,
          triageLevel: t.level || null, triagedAt: t.level ? now() : null, triagedBy: t.level ? who : null, pulse: t.pulse ?? null, bpSystolic: t.bpSystolic ?? null, bpDiastolic: t.bpDiastolic ?? null,
          respRate: t.respRate ?? null, spO2: t.spO2 ?? null, tempF: t.tempF ?? null, gcs: t.gcs ?? null, painScore: t.painScore ?? null, rbs: t.rbs ?? null, bayId: null, doctorId: null, visitId: null,
          status: t.level ? 'TRIAGED' : 'WAITING', seenAt: null, disposition: null, disposedAt: null, disposedBy: null, dispositionNote: null, referredTo: null, deathAt: null, causeOfDeath: null, adviceId: null, cancelReason: null, createdBy: who };
        db.visits.push(v);
        event(db, v.id, 'ARRIVED', `Arrived (${ARRIVAL[arrival].toLowerCase()}): ${complaint}${v.isUnknown ? ' · unknown patient' : ''}`, who);
        if (v.isMlc) event(db, v.id, 'MLC', `Medico-legal case ${v.mlcNo} (${v.mlcType})`, who);
        if (v.triageLevel) event(db, v.id, 'TRIAGE', 'Triage ' + v.triageLevel + vit(t), who);
        if (t.bayId) putInBay(db, v, t.bayId, who);
        if (body.doctorId) assignDoctor(db, v, body.doctorId, who);
        return done(row(db, v));
      }
      if (p2 === 'triage') {
        const v = openVisit(), t = body; checkTriage(t); if (!t.level) err(400, 'Choose red, yellow, green or black', 'triage.level');
        const was = v.triageLevel;
        Object.assign(v, { triageLevel: t.level, triagedAt: now(), triagedBy: who, pulse: t.pulse ?? null, bpSystolic: t.bpSystolic ?? null, bpDiastolic: t.bpDiastolic ?? null, respRate: t.respRate ?? null,
          spO2: t.spO2 ?? null, tempF: t.tempF ?? null, gcs: t.gcs ?? null, painScore: t.painScore ?? null, rbs: t.rbs ?? null, status: v.status === 'WAITING' ? 'TRIAGED' : v.status });
        event(db, v.id, 'TRIAGE', (!was ? 'Triage ' : was === t.level ? 'Vitals again: ' : `Re-triage ${was} → `) + t.level + vit(t), who);
        if (t.bayId && t.bayId !== v.bayId) putInBay(db, v, t.bayId, who);
        return done(row(db, v));
      }
      if (p2 === 'bay') { const v = openVisit(); if (body.id) putInBay(db, v, body.id, who); else { v.bayId = null; event(db, v.id, 'BAY', 'Out of the bay (waiting area)', who); } return done(row(db, v)); }
      if (p2 === 'doctor') { const v = openVisit(); if (!body.id) err(400, 'Choose the doctor', 'id'); assignDoctor(db, v, body.id, who); return done(row(db, v)); }
      if (p2 === 'mlc') {
        const v = visit(); const m = body;
        if (!m.isMlc) { if (v.isMlc) err(409, `${v.mlcNo} is a medico-legal case. A medico-legal case is not undone; add a note if it was marked by mistake.`); return row(db, v); }
        if (!MLC[(m.mlcType || '').toUpperCase()]) err(400, 'Choose the kind of medico-legal case', 'mlc.mlcType');
        const first = !v.isMlc;
        Object.assign(v, { isMlc: true, mlcNo: v.mlcNo || `MLC/${fy()}/${pad(next(db, 'mlc'), 6)}`, mlcType: m.mlcType.toUpperCase(), policeStation: clean(m.policeStation, 100), policeInformedAt: m.policeInformedAt || null,
          policeOfficer: clean(m.policeOfficer, 100), mlcNotes: clean(m.notes, 500) });
        event(db, v.id, 'MLC', first ? `Marked medico-legal case ${v.mlcNo} (${v.mlcType})` : 'Medico-legal details changed' + (v.policeInformedAt ? `; police informed (${v.policeStation || 'station not written'})` : ''), who);
        return done(row(db, v));
      }
      if (p2 === 'note') { const v = visit(); const t = clean(body.text, 1000); if (!t) err(400, 'Write the note', 'text'); event(db, v.id, 'NOTE', t, who); return done(row(db, v)); }
      if (p2 === 'observe') {
        const v = openVisit(), on = q.get('on') !== '0';
        if (on && !v.doctorId) err(409, 'A doctor has to see the patient before observation');
        v.status = on ? 'OBSERVATION' : (v.doctorId ? 'IN_TREATMENT' : v.triageLevel ? 'TRIAGED' : 'WAITING');
        event(db, v.id, 'NOTE', on ? 'Kept under observation' : 'Observation ended', who); return done(row(db, v));
      }
      if (p2 === 'dispose') {
        const v = openVisit(), d = (body.disposition || '').toUpperCase(); if (!DISP[d]) err(400, 'Choose how the patient leaves the emergency', 'disposition');
        const note = clean(body.note, 500), ref = clean(body.referredTo, 150), cause = clean(body.causeOfDeath, 300);
        if (d === 'REFER' && !ref) err(400, 'Write the hospital the patient is referred to', 'referredTo');
        if (d === 'REFER' && !note) err(400, 'Write why the patient is referred', 'note');
        if (d === 'LAMA' && !note) err(400, 'Write what the patient or relatives were told, and that they chose to leave', 'note');
        if (d === 'ABSCONDED' && !note) err(400, 'Write when the patient was last seen', 'note');
        if ((d === 'DEATH' || d === 'BROUGHT_DEAD') && !body.deathAt) err(400, 'Enter the time of death', 'deathAt');
        if ((d === 'DEATH' || d === 'BROUGHT_DEAD') && !cause) err(400, d === 'DEATH' ? 'Write the cause of death' : 'Write the findings', 'causeOfDeath');
        if ((d === 'ADMIT' || d === 'OT') && !body.departmentId) err(400, d === 'OT' ? 'Choose the surgical department' : 'Choose the department to admit under', 'departmentId');
        if (d === 'OT' && !clean(body.procedure, 300)) err(400, 'Write the operation planned', 'procedure');
        if (d === 'OT' && !body.surgeonId) err(400, 'Choose the surgeon', 'surgeonId');
        const surgeon = d === 'OT' ? docOf(body.surgeonId) : null; if (d === 'OT' && !surgeon) err(400, 'Choose the surgeon from the list', 'surgeonId');
        if (!['ABSCONDED', 'LAMA'].includes(d) && !v.doctorId) err(409, d === 'BROUGHT_DEAD' ? 'A doctor has to declare the patient brought dead: assign the doctor first' : 'A doctor has to see the patient first');
        if (d === 'ADMIT' || d === 'OT') {
          const otNote = d === 'OT' ? `Emergency surgery: ${clean(body.procedure, 300)} (Dr ${surgeon.name}). Shifted to OT from ${v.erNo}` : null;
          const a = adtDb(); a.advice = a.advice || []; a.seq = a.seq || {};
          let adv = a.advice.find((x) => x.uhid === v.uhid && x.status === 'OPEN');
          if (!adv) {
            a.seq.advice = (a.seq.advice || 0) + 1;
            adv = { id: a.seq.advice, patientId: 0, uhid: v.uhid, visitId: v.visitId, doctorId: d === 'OT' ? surgeon.id : Number(body.admitDoctorId) || v.doctorId, departmentId: Number(body.departmentId), urgency: body.urgent === false ? 'ROUTINE' : 'URGENT',
              wardClassCode: body.wardClassCode || null, diagnosis: clean(body.diagnosis, 300), expectedDays: null, notes: (otNote || `From the emergency, ${v.erNo}`) + (note ? '. ' + note : ''), status: 'OPEN', admissionId: null, createdAt: now(), createdBy: who };
            a.advice.push(adv);
          } else if (otNote) { adv.urgency = 'URGENT'; adv.notes = (otNote + (adv.notes ? '. ' + adv.notes : '')).slice(0, 300); }
          store.set('hmis.mock.adt', a);
          if (d === 'OT') { v.otProcedure = clean(body.procedure, 300); v.otSurgeonId = surgeon.id; }
          v.adviceId = adv.id;
        }
        Object.assign(v, { status: 'DISPOSED', disposition: d, disposedAt: now(), disposedBy: who, dispositionNote: note, referredTo: ref,
          deathAt: ['DEATH', 'BROUGHT_DEAD'].includes(d) ? body.deathAt : null, causeOfDeath: ['DEATH', 'BROUGHT_DEAD'].includes(d) ? cause : null });
        if (v.visitId) { const od = opdDb(); const ov = od.visits.find((x) => x.id === v.visitId); if (ov && ['WAITING', 'CALLED', 'IN_CONSULT'].includes(ov.status)) { ov.status = 'COMPLETED'; ov.completedAt = now(); store.set('hmis.mock.opd', od); } }
        const label = { ADMIT: 'Admission advised; sent to the admission desk', OT: d === 'OT' ? `Shifted to the operation theatre: ${v.otProcedure} (Dr ${surgeon.name}); admission advised` : '', DISCHARGE: 'Discharged from the emergency', REFER: 'Referred to ' + ref, LAMA: 'Left against medical advice', ABSCONDED: 'Absconded', DEATH: 'Died', BROUGHT_DEAD: 'Brought dead' }[d];
        event(db, v.id, 'DISPOSED', label + (note && d !== 'ADMIT' && d !== 'OT' ? '. ' + note : ''), who);
        return done(row(db, v));
      }
      if (p2 === 'cancel') {
        const v = openVisit(), why = clean(body.text, 200); if (!why) err(400, 'Say why the registration is cancelled', 'text');
        if (v.visitId) {
          const od = opdDb(), ov = od.visits.find((x) => x.id === v.visitId);
          if (ov && ov.billStatus === 'BILLED') err(409, 'The emergency visit has been billed. Cancel the bill first.');
          if ((emrDb().encounters || []).some((e) => e.visitId === v.visitId)) err(409, 'The doctor has written a note. Give the patient a disposition instead of cancelling.');
          if (ov) { ov.status = 'CANCELLED'; ov.cancelReason = 'Emergency registration cancelled: ' + why; store.set('hmis.mock.opd', od); }
        }
        Object.assign(v, { status: 'CANCELLED', cancelReason: why, bayId: null }); event(db, v.id, 'CANCELLED', 'Registration cancelled: ' + why, who);
        return done(row(db, v));
      }
      if (p2 === 'by-visit') { const v = db.visits.find((x) => x.visitId === Number(q.get('visitId'))); return { id: v ? v.id : null }; }
      if (p2 === 'casesheet') {
        db.sheets = db.sheets || {};
        const v = visit();
        const load_ = async () => {
          const sh = db.sheets[v.id];
          const enc = v.visitId ? await offline.route('GET', '/api/emr/encounter?visitId=' + v.visitId).catch(() => null) : null;
          return { visit: row(db, v), data: sh ? sh.data : null, version: sh ? sh.version : null, updatedAt: sh ? sh.at : null, updatedBy: sh ? sh.by : null, encounter: enc };
        };
        if (method === 'GET') return load_();
        if (parts[3] === 'amend') { await offline.route('POST', '/api/emr/encounter/amend?visitId=' + v.visitId, { reason: body.text }); event(db, v.id, 'NOTE', 'Case sheet re-opened for a correction: ' + (body.text || ''), who); save(db); return load_(); }
        if (!v.visitId) err(409, 'Assign the doctor first: the case sheet is written by the doctor who has the patient');
        if (v.status === 'CANCELLED') err(409, `${v.erNo} was cancelled`);
        const sh = db.sheets[v.id];
        if (sh && sh.version !== body.version) err(409, 'Someone saved this case sheet just now. Reload it, then make your change again.');
        if (body.encounter) await offline.route(body.finish ? 'POST' : 'PUT', (body.finish ? '/api/emr/encounter/finish' : '/api/emr/encounter') + '?visitId=' + v.visitId, body.encounter);
        db.sheets[v.id] = { data: body.data, version: (sh ? sh.version : 0) + 1, at: now(), by: who };
        if (body.finish) event(db, v.id, 'NOTE', 'Case sheet signed by the doctor', who);
        save(db);
        return load_();
      }
      if (p2 === 'bays') {
        const code = (clean(body.code, 10) || '').toUpperCase(), name = clean(body.name, 60), zone = (body.zone || '').toUpperCase();
        if (!/^[A-Z0-9-]{1,10}$/.test(code)) err(400, '1 to 10 capital letters, digits or dashes', 'code');
        if (!name) err(400, 'Enter the name', 'name');
        if (!['RED', 'YELLOW', 'GREEN'].includes(zone)) err(400, 'Choose the zone', 'zone');
        const bid = method === 'PUT' ? Number(q.get('id')) : null;
        if (db.bays.some((b) => b.code === code && b.id !== bid)) err(400, `${code} is already used`, 'code');
        let b = bid ? db.bays.find((x) => x.id === bid) : null;
        if (bid && !b) err(404, 'Bay not found');
        if (b && body.active === false && db.visits.some((v) => v.bayId === b.id && OPEN.includes(v.status))) err(409, 'A patient is in this bay. Move the patient first.');
        if (!b) { b = { id: next(db, 'bay') }; db.bays.push(b); }
        Object.assign(b, { code, name, zone, sortOrder: Number(body.sortOrder) || 0, active: body.active !== false });
        return done(bays());
      }
      return offline.PASS;
    });
  }

  /* ================================================================ shared UI */

  let setupCache = null;
  const setup = (fresh) => (setupCache = (!fresh && setupCache) || api.get('/api/er/setup').catch((e) => { setupCache = null; throw e; }));
  const F = (w, id, label, input, extra) => `<div class="field w${w}"><label for="${id}">${label}</label>${input}${extra || ''}</div>`;
  const grid = (html) => `<div class="fields" style="display:grid;grid-template-columns:repeat(12,1fr);gap:10px 14px">${html}</div>`;
  const levelPicker = (name, value) => `<div class="er-levels" role="radiogroup">${Object.entries(LEVEL).map(([k, [l, hint]]) =>
    `<label class="er-lvl-opt" style="--lc:${LEVEL_COLOR[k]}" title="${esc(hint)}"><input type="radio" name="${name}" value="${k}" ${value === k ? 'checked' : ''}><span><b>${esc(l)}</b><small>${esc(hint)}</small></span></label>`).join('')}</div>`;
  const vitalsFields = (pre, v) => {
    v = v || {};
    const n = (k, label, attrs, w = 3) => F(w, `${pre}-${k}`, label, `<input id="${pre}-${k}" type="number" ${attrs} value="${v[k] ?? ''}">`);
    return n('pulse', 'Pulse /min', 'min="0" max="300"') + `<div class="field w3"><label for="${pre}-bpSystolic">BP mmHg</label><div style="display:flex;gap:4px;align-items:center">
        <input id="${pre}-bpSystolic" type="number" min="0" max="300" placeholder="sys" value="${v.bpSystolic ?? ''}">/<input id="${pre}-bpDiastolic" type="number" min="0" max="200" placeholder="dia" value="${v.bpDiastolic ?? ''}"></div></div>`
      + n('respRate', 'Resp. rate /min', 'min="0" max="90"') + n('spO2', 'SpO₂ %', 'min="0" max="100"') + n('tempF', 'Temp °F', 'min="80" max="115" step="0.1"')
      + n('gcs', 'GCS (3–15)', 'min="3" max="15"') + n('painScore', 'Pain (0–10)', 'min="0" max="10"') + n('rbs', 'RBS mg/dl', 'min="10" max="1500"');
  };
  const readVitals = (body, pre) => {
    const g = (k) => { const el = $(`#${pre}-${k}`, body); return el && el.value !== '' ? Number(el.value) : null; };
    return { pulse: g('pulse'), bpSystolic: g('bpSystolic'), bpDiastolic: g('bpDiastolic'), respRate: g('respRate'), spO2: g('spO2'), tempF: g('tempF'), gcs: g('gcs'), painScore: g('painScore'), rbs: g('rbs') };
  };
  const bayOptions = (s, current) => '<option value="">No bay (waiting area)</option>' + ['RED', 'YELLOW', 'GREEN'].map((z) => `<optgroup label="${esc(LEVEL[z][0])} zone">${s.bays.filter((b) => b.active && b.zone === z)
    .map((b) => `<option value="${b.id}" ${b.id === current ? 'selected' : ''} ${b.occupiedBy && b.id !== current ? 'disabled' : ''}>${esc(b.code)} · ${esc(b.name)}${b.occupiedBy && b.id !== current ? ' (taken)' : ''}</option>`).join('')}</optgroup>`).join('');
  const doctorOptions = (s, current) => '<option value="">Choose the doctor</option>' + [true, false].map((em) => {
    const ds = s.doctors.filter((d) => d.isEmergency === em); if (!ds.length) return '';
    return `<optgroup label="${em ? 'Emergency' : 'Other departments'}">${ds.map((d) => `<option value="${d.id}" ${d.id === current ? 'selected' : ''}>Dr ${esc(d.name)}${d.departmentName && !em ? ' · ' + esc(d.departmentName) : ''}</option>`).join('')}</optgroup>`;
  }).join('');
  const markErrors = (body, e) => {
    $$('.field.invalid', body).forEach((f) => f.classList.remove('invalid'));
    Object.keys(e.errors || {}).forEach((k) => { const el = $('#' + CSS.escape(k.replace(/^triage\./, 'r-').replace(/^mlc\./, 'm-')), body) || $('#r-' + k, body) || $('#d-' + k, body); if (el) el.closest('.field').classList.add('invalid'); });
  };

  /** Register a patient in the emergency. Resolves with the new emergency visit, or null. */
  async function registerDialog() {
    let s; try { s = await setup(true); } catch (e) { ui.toast(e.message, 'error'); return null; }
    const body = document.createElement('div');
    body.className = 'er-form';
    body.innerHTML = `<div class="seg er-who" style="margin-bottom:12px"><label><input type="radio" name="r-who" value="known" checked><span>Registered patient</span></label>
        <label><input type="radio" name="r-who" value="new"><span>New patient (quick)</span></label><label><input type="radio" name="r-who" value="unknown"><span>Unknown patient</span></label></div>
      <div id="r-known"><div id="r-picker"></div></div>
      <div id="r-new" hidden>${grid(F(4, 'r-firstName', 'Name<span class="req">*</span>', '<input id="r-firstName" type="text" maxlength="60" autocomplete="off">', '<span class="err">Enter the name</span>')
        + F(3, 'r-lastName', 'Surname', '<input id="r-lastName" type="text" maxlength="60" autocomplete="off">')
        + F(2, 'r-ageYears', 'Age (years)<span class="req">*</span>', '<input id="r-ageYears" type="number" min="0" max="120">', '<span class="err">Enter the age</span>')
        + F(3, 'r-mobile', 'Mobile', '<input id="r-mobile" type="tel" maxlength="10" inputmode="numeric" placeholder="Patient or attendant">', '<span class="err">Enter a mobile number</span>'))}</div>
      <div id="r-unknown" hidden>${grid(F(12, 'r-identifyingMarks', 'Identifying marks, clothes, belongings', '<input id="r-identifyingMarks" type="text" maxlength="300" placeholder="e.g. Male about 30 years, scar on left forearm, blue shirt">'))}</div>
      <div id="r-gender-wrap" hidden style="margin-top:10px">${grid(`<div class="field w12"><span class="label">Gender<span class="req">*</span></span><div class="seg" id="r-gender"><label><input type="radio" name="r-g" value="M"><span>Male</span></label>
        <label><input type="radio" name="r-g" value="F"><span>Female</span></label><label><input type="radio" name="r-g" value="O"><span>Other</span></label></div><span class="err">Choose the gender</span></div>`)}</div>
      <h3 class="er-h">Arrival</h3>
      ${grid(`<div class="field w12"><span class="label">Came by</span><div class="seg" id="r-arrival">${Object.entries(ARRIVAL).map(([k, l]) => `<label><input type="radio" name="r-arr" value="${k}" ${k === 'WALK_IN' ? 'checked' : ''}><span>${esc(l)}</span></label>`).join('')}</div></div>`
        + F(12, 'r-chiefComplaint', 'Complaint<span class="req">*</span>', '<input id="r-chiefComplaint" type="text" maxlength="300" placeholder="e.g. Chest pain for 1 hour; road accident, head injury">', '<span class="err">Write what the problem is</span>')
        + `<div class="field w12" id="r-ref-wrap" hidden><label for="r-referredFrom">Referred from<span class="req">*</span></label><input id="r-referredFrom" type="text" maxlength="150"><span class="err">Write which hospital or doctor referred the patient</span></div>`
        + F(4, 'r-broughtBy', 'Brought by', '<input id="r-broughtBy" type="text" maxlength="100" placeholder="Name">') + F(4, 'r-broughtByRelation', 'Relation', '<input id="r-broughtByRelation" type="text" maxlength="50" placeholder="Father, wife, passer-by, 108 crew …">')
        + F(4, 'r-broughtByPhone', 'Their phone', '<input id="r-broughtByPhone" type="tel" maxlength="15" inputmode="numeric">', '<span class="err">Digits only</span>'))}
      <h3 class="er-h">Medico-legal case <label class="check" style="font-weight:400;margin-left:8px"><input type="checkbox" id="m-on"> This is an MLC</label></h3>
      <div id="m-wrap" hidden>${grid(F(4, 'm-mlcType', 'Kind<span class="req">*</span>', `<select id="m-mlcType"><option value="">Choose</option>${Object.entries(MLC).map(([k, l]) => `<option value="${k}">${esc(l)}</option>`).join('')}</select>`, '<span class="err">Choose the kind</span>')
        + F(4, 'm-policeStation', 'Police station', '<input id="m-policeStation" type="text" maxlength="100">') + F(4, 'm-policeInformedAt', 'Police informed at', '<input id="m-policeInformedAt" type="datetime-local">'))}</div>
      <h3 class="er-h">Triage now <span class="help" style="font-weight:400">(optional: the nurse can do it from the board)</span></h3>
      ${levelPicker('r-level', null)}
      <details class="er-more"><summary>Vitals, bay and doctor</summary>${grid(vitalsFields('r', {}) + F(6, 'r-bay', 'Bay', `<select id="r-bay">${bayOptions(s, null)}</select>`) + F(6, 'r-doctor', 'Doctor', `<select id="r-doctor">${doctorOptions(s, null)}</select>`))}</details>`;
    const picker = H.opd.patientPicker($('#r-picker', body), { label: 'UHID, mobile or name' });
    const who = () => $('input[name="r-who"]:checked', body).value;
    const onWho = () => { const w = who(); $('#r-known', body).hidden = w !== 'known'; $('#r-new', body).hidden = w !== 'new'; $('#r-unknown', body).hidden = w !== 'unknown'; $('#r-gender-wrap', body).hidden = w === 'known';
      if (w === 'unknown') { $('#m-on', body).checked = true; $('#m-wrap', body).hidden = false; } };
    $$('input[name="r-who"]', body).forEach((x) => x.addEventListener('change', onWho));
    $('#r-arrival', body).addEventListener('change', () => { const a = $('input[name="r-arr"]:checked', body).value; $('#r-ref-wrap', body).hidden = a !== 'REFERRED'; if (a === 'POLICE') { $('#m-on', body).checked = true; $('#m-wrap', body).hidden = false; } });
    $('#m-on', body).addEventListener('change', () => { $('#m-wrap', body).hidden = !$('#m-on', body).checked; });
    $$('input[name="r-level"]', body).forEach((x) => x.addEventListener('change', () => {
      const z = x.value === 'BLACK' ? 'RED' : x.value, sel = $('#r-bay', body);
      if (!sel.value) { const free = s.bays.find((b) => b.active && b.zone === z && !b.occupiedBy); if (free) sel.value = free.id; }
    }));
    const d = ui.dialog({ title: 'Emergency: register a patient', body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Register', value: 'save', primary: true }] });
    let made = null, saving = false;
    d.beforeClose = (btn) => {
      if (btn !== 'save') return true;
      if (saving) return false;   // a second click while the first is being saved
      const w = who(), val = (id) => { const el = $('#' + id, body); return el ? el.value.trim() : ''; };
      const mark = (id, ok) => { const el = $('#' + id, body); if (el) el.closest('.field').classList.toggle('invalid', !ok); return ok; };
      const g = ($('input[name="r-g"]:checked', body) || {}).value;
      const checks = [mark('r-chiefComplaint', !!val('r-chiefComplaint'))];
      if (w === 'known' && !picker.value) { ui.toast('Find the patient, or choose New or Unknown patient', 'error'); return false; }
      if (w !== 'known') checks.push(mark('r-gender', !!g));
      if (w === 'new') checks.push(mark('r-firstName', !!val('r-firstName')), mark('r-ageYears', val('r-ageYears') !== ''), mark('r-mobile', !!(val('r-mobile') || val('r-broughtByPhone'))));
      const arr = $('input[name="r-arr"]:checked', body).value;
      if (arr === 'REFERRED') checks.push(mark('r-referredFrom', !!val('r-referredFrom')));
      const mlcOn = $('#m-on', body).checked;
      if (mlcOn) checks.push(mark('m-mlcType', !!val('m-mlcType')));
      if (!checks.every(Boolean)) return false;
      const level = ($('input[name="r-level"]:checked', body) || {}).value || null;
      const t = Object.assign({ level, bayId: Number(val('r-bay')) || null }, readVitals(body, 'r'));
      const at = val('m-policeInformedAt');
      const payload = { uhid: w === 'known' ? picker.value.uhid : null, unknown: w === 'unknown', firstName: val('r-firstName') || null, lastName: val('r-lastName') || null, gender: g || null,
        ageYears: val('r-ageYears') === '' ? null : Number(val('r-ageYears')), mobile: val('r-mobile') || null, identifyingMarks: val('r-identifyingMarks') || null,
        arrivalMode: arr, referredFrom: val('r-referredFrom') || null, broughtBy: val('r-broughtBy') || null, broughtByRelation: val('r-broughtByRelation') || null, broughtByPhone: val('r-broughtByPhone') || null,
        chiefComplaint: val('r-chiefComplaint'), mlc: mlcOn ? { isMlc: true, mlcType: val('m-mlcType'), policeStation: val('m-policeStation') || null, policeInformedAt: at ? new Date(at).toISOString() : null } : null,
        triage: t, doctorId: Number(val('r-doctor')) || null };
      saving = true;
      return api.post('/api/er/visits', payload).then((v) => { made = v; ui.toast(`${v.erNo} registered · UHID ${v.uhid}`); return true; })
        .catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; }).finally(() => { saving = false; });
    };
    await d.result;
    return made;
  }

  /* ---------------- the patient's emergency record */
  async function openVisit(id, onChange) {
    let v, s;
    try { [v, s] = await Promise.all([api.get('/api/er/one?id=' + id), setup()]); } catch (e) { ui.toast(e.message, 'error'); return; }
    const body = document.createElement('div');
    body.className = 'er-rec';
    const d = ui.dialog({ title: v.erNo, body, wide: true });
    const clinical = H.auth.can('er.clinical'), desk = H.auth.can('er.desk');
    const open = () => OPEN.includes(v.status);
    const draw = () => {
      $('.modal-head h2', d).textContent = `${v.erNo} · ${v.patientName}`;
      const waited = mins(v.arrivedAt), to = v.seenAt ? Math.round((new Date(v.seenAt) - new Date(v.arrivedAt)) / 60000) : null;
      const acts = [];
      if (open() && clinical) acts.push(['triage', v.triageLevel ? 'Vitals / re-triage' : 'Triage', !v.triageLevel], ['bay', 'Bay'], ['doctor', v.doctorId ? 'Hand over' : 'Assign doctor', v.triageLevel && !v.doctorId]);
      if (v.visitId && (H.auth.can('emr.write') || H.auth.can('emr.view'))) acts.push(['notelink', v.noteStatus ? 'Case sheet' : 'Write case sheet', v.doctorId && !v.noteStatus]);
      if (v.adviceStatus === 'OPEN' && H.auth.can('ipd.admit')) acts.push(['admitnow', v.disposition === 'OT' ? 'Admit now (for OT)' : 'Admit now', true]);
      if (clinical) acts.push(['mlc', v.isMlc ? 'MLC details' : 'Mark MLC']);
      if (open() && clinical && v.doctorId) acts.push(['observe', v.status === 'OBSERVATION' ? 'End observation' : 'Keep under observation']);
      if (open() && clinical) acts.push(['dispose', 'Disposition', !!v.noteStatus]);
      acts.push(['addnote', 'Add a note'], ['print', 'Print']);
      if (v.isMlc) acts.push(['printmlc', 'Police intimation']);
      if (open() && desk) acts.push(['cancel', 'Cancel registration']);
      body.innerHTML = `<div class="er-rec-head" style="--lc:${v.triageLevel ? LEVEL_COLOR[v.triageLevel] : 'var(--line-strong)'}">
          <div class="er-rec-id">${levelTag(v.triageLevel)} <span class="tag">${esc(STATUS[v.status])}</span>${v.isMlc ? ` <span class="tag danger">MLC ${esc(v.mlcNo)}</span>` : ''}${v.isUnknown ? ' <span class="tag warn">Unknown patient</span>' : ''}
            ${v.disposition ? ` <span class="tag info">${esc(DISP_DONE[v.disposition])}</span>` : ''}${v.ipNo ? ` <span class="tag ok">Admitted ${esc(v.ipNo)}</span>` : v.adviceStatus === 'OPEN' ? ' <span class="tag warn">At the admission desk</span>' : ''}
            <div class="er-rec-pt"><b>${esc(v.patientName)}</b> · ${esc(ageSex(v))} · <a href="${H.root()}front-office/patient-registration.html?uhid=${encodeURIComponent(v.uhid)}" title="Open the registration to complete the details">${esc(v.uhid)}</a>${v.mobile ? ' · ' + esc(v.mobile) : ''}</div>
            ${v.allergies ? `<div class="er-allergy">⚠ Allergies: ${esc(v.allergies)}</div>` : ''}</div>
          <div class="er-rec-time"><b>${esc(waitText(open() ? waited : Math.round((new Date(v.disposedAt || v.arrivedAt) - new Date(v.arrivedAt)) / 60000)))}</b><small>${open() ? 'in the emergency' : 'stay'}</small>${to != null ? `<small>Doctor after ${esc(waitText(to))}</small>` : ''}</div>
        </div>
        <div class="er-acts">${acts.map(([k, l, hot]) => `<button type="button" class="btn btn-sm ${hot ? 'btn-primary' : ''}" data-a="${k}">${esc(l)}</button>`).join('')}</div>
        <div class="er-rec-grid">
          <div>
            <dl class="er-kv">
              <dt>Complaint</dt><dd>${esc(v.chiefComplaint)}</dd>
              <dt>Arrived</dt><dd>${esc(H.fmtDateTime(v.arrivedAt))} · ${esc(ARRIVAL[v.arrivalMode])}${v.referredFrom ? ' from ' + esc(v.referredFrom) : ''}</dd>
              ${v.broughtBy || v.broughtByPhone ? `<dt>Brought by</dt><dd>${esc([v.broughtBy, v.broughtByRelation].filter(Boolean).join(', '))}${v.broughtByPhone ? ' · ' + esc(v.broughtByPhone) : ''}</dd>` : ''}
              ${v.identifyingMarks ? `<dt>Identifying marks</dt><dd>${esc(v.identifyingMarks)}</dd>` : ''}
              <dt>Vitals</dt><dd>${esc(vitalsText(v) || '—')}${v.triagedAt ? `<small> · ${esc(H.fmtDateTime(v.triagedAt))}</small>` : ''}</dd>
              <dt>Bay</dt><dd>${v.bayCode ? esc(v.bayCode + ' · ' + v.bayName) : '—'}</dd>
              <dt>Doctor</dt><dd>${v.doctorName ? 'Dr ' + esc(v.doctorName) : '<span class="late">Not seen yet</span>'}${v.noteStatus ? ` · note ${v.noteStatus === 'FINAL' ? 'finished' : 'started'}` : ''}${v.ordersPending ? ` · <b>${v.ordersPending}</b> order${v.ordersPending === 1 ? '' : 's'} to bill` : ''}</dd>
              ${v.impression || v.diagnoses ? `<dt>Diagnosis</dt><dd>${esc(v.diagnoses || v.impression)}</dd>` : ''}
              ${v.isMlc ? `<dt>Medico-legal</dt><dd>${esc(v.mlcNo)} · ${esc(MLC[v.mlcType] || v.mlcType)}${v.policeStation ? ' · ' + esc(v.policeStation) : ''}${v.policeInformedAt ? ' · police informed ' + esc(H.fmtDateTime(v.policeInformedAt)) : ' · <span class="late">police not informed yet</span>'}</dd>` : ''}
              ${v.otProcedure ? `<dt>Operation</dt><dd>${esc(v.otProcedure)}${v.otSurgeonName ? ' · Dr ' + esc(v.otSurgeonName) : ''}</dd>` : ''}
              ${v.disposition ? `<dt>Left</dt><dd>${esc(DISP_DONE[v.disposition])} · ${esc(H.fmtDateTime(v.disposedAt))}${v.referredTo ? ' · to ' + esc(v.referredTo) : ''}${v.dispositionNote ? '<br>' + esc(v.dispositionNote) : ''}${v.deathAt ? '<br>Time of death ' + esc(H.fmtDateTime(v.deathAt)) + ' · ' + esc(v.causeOfDeath || '') : ''}</dd>` : ''}
              ${v.cancelReason ? `<dt>Cancelled</dt><dd>${esc(v.cancelReason)}</dd>` : ''}
              ${v.visitNo ? `<dt>Billing</dt><dd>Visit ${esc(v.visitNo)} · ${v.visitBillStatus === 'BILLED' ? 'fee billed' : `<a href="${H.root()}front-office/op-bill.html?uhid=${encodeURIComponent(v.uhid)}">bill at OP Bill</a>`}</dd>` : ''}
            </dl>
          </div>
          <div><h4 style="margin:0 0 8px">Timeline</h4><ol class="timeline">${v.events.slice().reverse().map((e) => `<li><span class="ev-dot">●</span><div><div class="ev-text">${esc(e.text)}</div><small>${esc(e.byName || e.by)} · ${esc(H.fmtDateTime(e.at))}</small></div></li>`).join('')}</ol></div>
        </div>`;
    };
    const after = (nv) => { v = nv; draw(); if (onChange) onChange(v); };
    draw();
    body.addEventListener('click', async (e) => {
      const b = e.target.closest('[data-a]'); if (!b) return;
      const a = b.dataset.a;
      try {
        if (a === 'triage') { const nv = await triageDialog(v, s); if (nv) after(nv); }
        else if (a === 'bay') { const nv = await pickDialog('Bay · ' + v.erNo, 'Bay', bayOptions(await setup(true), v.bayId), (val) => api.post('/api/er/bay?id=' + v.id, { id: Number(val) || null })); if (nv) after(nv); }
        else if (a === 'doctor') { const nv = await pickDialog((v.doctorId ? 'Hand over · ' : 'Assign doctor · ') + v.erNo, 'Doctor', doctorOptions(s, v.doctorId), (val) => val ? api.post('/api/er/doctor?id=' + v.id, { id: Number(val) }) : Promise.reject(new Error('Choose the doctor'))); if (nv) after(nv); }
        else if (a === 'notelink') { location.href = `${H.root()}er/note.html?id=${v.id}`; }
        else if (a === 'admitnow') { location.href = `${H.root()}ipd/admit.html?m=adt&uhid=${encodeURIComponent(v.uhid)}&adviceId=${v.adviceId}`; }
        else if (a === 'mlc') { const nv = await mlcDialog(v); if (nv) after(nv); }
        else if (a === 'observe') { after(await api.post(`/api/er/observe?id=${v.id}&on=${v.status === 'OBSERVATION' ? 0 : 1}`, {})); }
        else if (a === 'dispose') { const nv = await disposeDialog(v, s); if (nv) after(nv); }
        else if (a === 'addnote') { const t = await H.opd.askReason('Note · ' + v.erNo, 'Note (what was done, seen or said)', 'Add note'); if (t) after(await api.post('/api/er/note?id=' + v.id, { text: t })); }
        else if (a === 'cancel') { const t = await H.opd.askReason('Cancel registration · ' + v.erNo, 'Why (registered twice, wrong patient …)', 'Cancel registration'); if (t) after(await api.post('/api/er/cancel?id=' + v.id, { text: t })); }
        else if (a === 'print') printRecord(v);
        else if (a === 'printmlc') printMlc(v);
      } catch (x) { ui.toast(x.message, 'error'); }
    });
    await d.result;
  }

  async function pickDialog(title, label, optionsHtml, save) {
    const body = document.createElement('div');
    body.innerHTML = grid(F(12, 'pk-sel', label, `<select id="pk-sel">${optionsHtml}</select>`));
    const d = ui.dialog({ title, body, buttons: [{ label: 'Back', value: 'cancel' }, { label: 'Save', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => b !== 'save' ? true : save($('#pk-sel', body).value).then((r) => { out = r; ui.toast('Saved'); return true; }).catch((e) => { ui.toast(e.message, 'error'); return false; });
    await d.result;
    return out;
  }

  async function triageDialog(v, s) {
    s = await setup(true);
    const body = document.createElement('div');
    body.innerHTML = `${levelPicker('t-level', v.triageLevel)}${grid(vitalsFields('t', v) + F(6, 't-bay', 'Bay', `<select id="t-bay">${bayOptions(s, v.bayId)}</select>`))}`;
    $$('input[name="t-level"]', body).forEach((x) => x.addEventListener('change', () => {
      const z = x.value === 'BLACK' ? 'RED' : x.value, sel = $('#t-bay', body);
      if (!sel.value) { const free = s.bays.find((b) => b.active && b.zone === z && !b.occupiedBy); if (free) sel.value = free.id; }
    }));
    const d = ui.dialog({ title: (v.triageLevel ? 'Vitals and triage · ' : 'Triage · ') + v.erNo, body, wide: true, buttons: [{ label: 'Back', value: 'cancel' }, { label: 'Save', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const level = ($('input[name="t-level"]:checked', body) || {}).value;
      if (!level) { ui.toast('Choose red, yellow, green or black', 'error'); return false; }
      return api.post('/api/er/triage?id=' + v.id, Object.assign({ level, bayId: Number($('#t-bay', body).value) || null }, readVitals(body, 't')))
        .then((r) => { out = r; ui.toast('Triage saved'); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    await d.result;
    return out;
  }

  async function mlcDialog(v) {
    const body = document.createElement('div');
    const local = (iso) => { if (!iso) return ''; const x = new Date(iso); return new Date(x.getTime() - x.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
    body.innerHTML = (v.isMlc ? `<p style="margin:0 0 10px"><b>${esc(v.mlcNo)}</b>. A medico-legal case is not undone.</p>` : '<p style="margin:0 0 10px">An MLC number is given when you save.</p>')
      + grid(F(6, 'm-mlcType', 'Kind<span class="req">*</span>', `<select id="m-mlcType"><option value="">Choose</option>${Object.entries(MLC).map(([k, l]) => `<option value="${k}" ${k === v.mlcType ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`, '<span class="err">Choose the kind</span>')
        + F(6, 'm-policeStation', 'Police station', `<input id="m-policeStation" type="text" maxlength="100" value="${esc(v.policeStation || '')}">`)
        + F(6, 'm-policeInformedAt', 'Police informed at', `<input id="m-policeInformedAt" type="datetime-local" value="${local(v.policeInformedAt)}">`)
        + F(6, 'm-policeOfficer', 'Officer (name, number)', `<input id="m-policeOfficer" type="text" maxlength="100" value="${esc(v.policeOfficer || '')}">`)
        + F(12, 'm-notes', 'Notes (injuries seen, history as told)', `<textarea id="m-notes" rows="3" maxlength="500">${esc(v.mlcNotes || '')}</textarea>`));
    const d = ui.dialog({ title: (v.isMlc ? 'Medico-legal details · ' : 'Mark medico-legal case · ') + v.erNo, body, buttons: [{ label: 'Back', value: 'cancel' }, { label: v.isMlc ? 'Save' : 'Mark MLC', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const type = $('#m-mlcType', body).value; $('#m-mlcType', body).closest('.field').classList.toggle('invalid', !type); if (!type) return false;
      const at = $('#m-policeInformedAt', body).value;
      return api.post('/api/er/mlc?id=' + v.id, { isMlc: true, mlcType: type, policeStation: $('#m-policeStation', body).value.trim() || null, policeInformedAt: at ? new Date(at).toISOString() : null,
        policeOfficer: $('#m-policeOfficer', body).value.trim() || null, notes: $('#m-notes', body).value.trim() || null })
        .then((r) => { out = r; ui.toast(r.mlcNo + ' saved'); return true; }).catch((e) => { ui.toast(e.message, 'error'); return false; });
    };
    await d.result;
    return out;
  }

  async function disposeDialog(v, s) {
    const body = document.createElement('div');
    const nowLocal = () => { const x = new Date(); return new Date(x.getTime() - x.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
    body.innerHTML = `<div class="er-disp">${Object.entries(DISP).map(([k, l]) => `<label class="er-disp-opt"><input type="radio" name="d-disp" value="${k}"><span>${esc(l)}</span></label>`).join('')}</div>
      <div id="d-ot" hidden>${grid(F(12, 'd-procedure', 'Operation planned<span class="req">*</span>', '<input id="d-procedure" type="text" maxlength="300" placeholder="e.g. Exploratory laparotomy; craniotomy and evacuation of EDH">', '<span class="err">Write the operation</span>')
        + F(6, 'd-surgeonId', 'Surgeon<span class="req">*</span>', `<select id="d-surgeonId">${doctorOptions(s, null).replace('Choose the doctor', 'Choose the surgeon')}</select>`, '<span class="err">Choose the surgeon</span>'))}</div>
      <div id="d-admit" hidden>${grid(F(6, 'd-departmentId', '<span id="d-dep-label">Admit under department</span><span class="req">*</span>', `<select id="d-departmentId"><option value="">Choose</option>${s.departments.map((x) => `<option value="${x.id}">${esc(x.name)}</option>`).join('')}</select>`, '<span class="err">Choose the department</span>')
        + F(6, 'd-admitDoctorId', '<span id="d-cons-label">Consultant</span>', `<select id="d-admitDoctorId">${doctorOptions(s, v.doctorId).replace('Choose the doctor', 'The emergency doctor')}</select>`)
        + F(6, 'd-wardClassCode', 'Needs', '<select id="d-wardClassCode"><option value="">A ward bed</option><option value="ICU">ICU</option><option value="HDU">HDU</option></select>')
        + F(6, 'd-urgent', 'Urgency', '<select id="d-urgent"><option value="1">Urgent</option><option value="0">Routine</option></select>')
        + F(12, 'd-diagnosis', 'Diagnosis', `<input id="d-diagnosis" type="text" maxlength="300" value="${esc(v.diagnoses || v.impression || '')}">`))}
        <p class="help" style="margin:6px 0 0" id="d-admit-help">The admission desk gets an urgent admission advice and allots the bed. If the doctor already advised admission from the note, that advice is used.</p></div>
      <div id="d-refer" hidden>${grid(F(12, 'd-referredTo', 'Referred to (hospital)<span class="req">*</span>', '<input id="d-referredTo" type="text" maxlength="150">', '<span class="err">Write the hospital</span>'))}</div>
      <div id="d-death" hidden>${grid(F(6, 'd-deathAt', 'Time of death<span class="req">*</span>', `<input id="d-deathAt" type="datetime-local" value="${nowLocal()}">`, '<span class="err">Enter the time</span>')
        + F(12, 'd-causeOfDeath', '<span id="d-cause-label">Cause of death</span><span class="req">*</span>', '<input id="d-causeOfDeath" type="text" maxlength="300">', '<span class="err">Write it</span>'))}</div>
      ${grid(F(12, 'd-note', '<span id="d-note-label">Note</span>', '<textarea id="d-note" rows="3" maxlength="500"></textarea>', '<span class="err">Write it</span>'))}
      ${v.ordersPending ? `<p class="help" style="color:var(--warn)">${v.ordersPending} order${v.ordersPending === 1 ? ' is' : 's are'} not billed yet. Bill them at OP Bill.</p>` : ''}`;
    const NOTE = { DISCHARGE: 'Advice given (optional)', REFER: 'Why referred, condition at transfer', LAMA: 'What was explained, who signed, why they chose to leave', ABSCONDED: 'When the patient was last seen, what was done',
      DEATH: 'Resuscitation done (optional)', BROUGHT_DEAD: 'Who brought the body, police informed (optional)', ADMIT: 'Note for the admission desk (optional)' };
    const NEED = ['REFER', 'LAMA', 'ABSCONDED'];
    $$('input[name="d-disp"]', body).forEach((x) => x.addEventListener('change', () => {
      const k = x.value;
      $('#d-admit', body).hidden = k !== 'ADMIT' && k !== 'OT'; $('#d-ot', body).hidden = k !== 'OT'; $('#d-refer', body).hidden = k !== 'REFER';
      $('#d-admitDoctorId', body).closest('.field').hidden = k === 'OT';
      $('#d-dep-label', body).textContent = k === 'OT' ? 'Surgical department' : 'Admit under department';
      $('#d-admit-help', body).textContent = k === 'OT' ? 'The patient goes to the operation theatre now. The admission desk gets an urgent admission advice under the surgeon, so the bed is ready after the operation.'
        : 'The admission desk gets an urgent admission advice and allots the bed. If the doctor already advised admission from the note, that advice is used.'; $('#d-death', body).hidden = !['DEATH', 'BROUGHT_DEAD'].includes(k);
      $('#d-cause-label', body).textContent = k === 'DEATH' ? 'Cause of death' : 'Findings (no pulse, no breathing, pupils fixed …)';
      $('#d-note-label', body).innerHTML = esc(NOTE[k]) + (NEED.includes(k) ? '<span class="req">*</span>' : '');
    }));
    const d = ui.dialog({ title: 'Disposition · ' + v.erNo, body, wide: true, buttons: [{ label: 'Back', value: 'cancel' }, { label: 'Save disposition', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const k = ($('input[name="d-disp"]:checked', body) || {}).value;
      if (!k) { ui.toast('Choose how the patient leaves the emergency', 'error'); return false; }
      const val = (id) => $('#' + id, body).value.trim();
      const mark = (id, ok) => { $('#' + id, body).closest('.field').classList.toggle('invalid', !ok); return ok; };
      const ok = [(k !== 'ADMIT' && k !== 'OT') || mark('d-departmentId', !!val('d-departmentId')), k !== 'OT' || mark('d-procedure', !!val('d-procedure')), k !== 'OT' || mark('d-surgeonId', !!val('d-surgeonId')), k !== 'REFER' || mark('d-referredTo', !!val('d-referredTo')),
        !['DEATH', 'BROUGHT_DEAD'].includes(k) || (mark('d-deathAt', !!val('d-deathAt')) && mark('d-causeOfDeath', !!val('d-causeOfDeath'))), !NEED.includes(k) || mark('d-note', !!val('d-note'))].every(Boolean);
      if (!ok) return false;
      const go = () => api.post('/api/er/dispose?id=' + v.id, { disposition: k, note: val('d-note') || null, referredTo: val('d-referredTo') || null,
        deathAt: val('d-deathAt') && ['DEATH', 'BROUGHT_DEAD'].includes(k) ? new Date(val('d-deathAt')).toISOString() : null, causeOfDeath: val('d-causeOfDeath') || null,
        departmentId: Number(val('d-departmentId')) || null, admitDoctorId: Number(val('d-admitDoctorId')) || null, wardClassCode: val('d-wardClassCode') || null, diagnosis: val('d-diagnosis') || null,
        urgent: k === 'OT' || val('d-urgent') !== '0', procedure: k === 'OT' ? val('d-procedure') : null, surgeonId: k === 'OT' ? Number(val('d-surgeonId')) || null : null }).then((r) => { out = r; ui.toast(`${r.erNo}: ${DISP_DONE[k]}`); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
      if (['DEATH', 'BROUGHT_DEAD'].includes(k)) return ui.confirm('Record the death?', `${v.patientName} (${v.erNo}) will be recorded as ${DISP_DONE[k].toLowerCase()}. This cannot be undone here.`, 'Record', true).then((y) => y ? go() : false);
      return go();
    };
    await d.result;
    return out;
  }

  /* ---------------- prints */
  function printHtml(title, inner) {
    const w = window.open('', '_blank', 'width=900,height=1000');
    if (!w) { ui.toast('Allow pop-ups to print', 'error'); return; }
    const org = (H.brand && H.brand.displayName && H.brand.displayName()) || H.config.hospitalName || '';
    w.document.write(`<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
      body{font-family:Arial,sans-serif;font-size:12px;margin:18mm 16mm;color:#000} h1{font-size:16px;margin:0} h2{font-size:14px;margin:14px 0 6px;border-bottom:1px solid #000;padding-bottom:3px}
      table{width:100%;border-collapse:collapse} td{padding:4px 6px;vertical-align:top;border:1px solid #999} td.k{width:32%;background:#f3f3f3;font-weight:bold}
      .hd{display:flex;justify-content:space-between;align-items:flex-end;border-bottom:2px solid #000;padding-bottom:6px} .sig{margin-top:40px;display:flex;justify-content:space-between}
      .sig div{border-top:1px solid #000;padding-top:4px;width:40%;text-align:center} @page{size:A4;margin:0}</style></head><body>
      <div class="hd"><div><h1>${esc(org)}</h1><div>Emergency department</div></div><div style="text-align:right"><b>${esc(title)}</b><br>Printed ${esc(H.fmtDateTime(new Date().toISOString()))}</div></div>${inner}
      <script>window.onload=function(){window.print();}<\/script></body></html>`);
    w.document.close();
  }
  const tr = (k, v) => v ? `<tr><td class="k">${esc(k)}</td><td>${v}</td></tr>` : '';
  function printRecord(v) {
    printHtml('Emergency record ' + v.erNo, `<h2>Patient</h2><table>${tr('Emergency no.', esc(v.erNo))}${tr('UHID', esc(v.uhid))}${tr('Name', esc(v.patientName))}${tr('Age / gender', esc(ageSex(v)))}
      ${tr('Identifying marks', esc(v.identifyingMarks || ''))}${tr('Arrived', esc(H.fmtDateTime(v.arrivedAt) + ' · ' + ARRIVAL[v.arrivalMode] + (v.referredFrom ? ' from ' + v.referredFrom : '')))}
      ${tr('Brought by', esc([v.broughtBy, v.broughtByRelation, v.broughtByPhone].filter(Boolean).join(', ')))}${tr('Medico-legal case', v.isMlc ? esc(v.mlcNo + ' · ' + (MLC[v.mlcType] || '')) : '')}</table>
      <h2>Triage</h2><table>${tr('Triage', v.triageLevel ? esc(LEVEL[v.triageLevel][0]) + ' · ' + esc(H.fmtDateTime(v.triagedAt)) : 'Not triaged')}${tr('Vitals', esc(vitalsText(v)))}${tr('Complaint', esc(v.chiefComplaint))}</table>
      <h2>Treatment</h2><table>${tr('Doctor', v.doctorName ? 'Dr ' + esc(v.doctorName) : '')}${tr('Diagnosis', esc(v.diagnoses || v.impression || ''))}${tr('Bay', esc(v.bayCode || ''))}</table>
      <h2>Timeline</h2><table>${v.events.map((e) => `<tr><td class="k" style="width:22%">${esc(H.fmtDateTime(e.at))}</td><td>${esc(e.text)} <i>(${esc(e.byName || e.by)})</i></td></tr>`).join('')}</table>
      ${v.disposition ? `<h2>Disposition</h2><table>${tr('Left as', esc(DISP_DONE[v.disposition]))}${tr('At', esc(H.fmtDateTime(v.disposedAt)))}${tr('Referred to', esc(v.referredTo || ''))}${tr('Note', esc(v.dispositionNote || ''))}
        ${tr('Time of death', v.deathAt ? esc(H.fmtDateTime(v.deathAt)) : '')}${tr('Cause / findings', esc(v.causeOfDeath || ''))}</table>` : ''}
      <div class="sig"><div>Emergency doctor</div><div>Patient / attendant</div></div>`);
  }
  function printMlc(v) {
    printHtml('Intimation to police · ' + v.mlcNo, `<p style="margin-top:14px">To,<br>The Station House Officer,<br>${esc(v.policeStation || '______________________')} Police Station</p>
      <p>Sir / Madam,</p><p>This is to inform you that the patient described below was brought to the emergency department of this hospital and is being treated as a
      medico-legal case. Kindly take the necessary action.</p>
      <table>${tr('MLC no.', esc(v.mlcNo))}${tr('Emergency no. / UHID', esc(v.erNo + ' / ' + v.uhid))}${tr('Name', esc(v.patientName))}${tr('Age / gender', esc(ageSex(v)))}
        ${tr('Identifying marks', esc(v.identifyingMarks || ''))}${tr('Brought on', esc(H.fmtDateTime(v.arrivedAt)))}${tr('Brought by', esc([v.broughtBy, v.broughtByRelation, v.broughtByPhone].filter(Boolean).join(', ') || ''))}
        ${tr('Nature of case', esc(MLC[v.mlcType] || ''))}${tr('Complaint / history as told', esc(v.chiefComplaint))}${tr('Notes', esc(v.mlcNotes || ''))}
        ${tr('Condition', v.disposition ? esc(DISP_DONE[v.disposition]) : esc(STATUS[v.status]))}</table>
      <div class="sig"><div>Emergency medical officer<br>(name, signature, registration no.)</div><div>Received by (police)<br>(name, number, date and time)</div></div>`);
  }

  H.er = { disposeDialog: (v) => setup().then((s) => disposeDialog(v, s)), LEVEL, LEVEL_COLOR, ARRIVAL, MLC, DISP, DISP_DONE, STATUS, OPEN, targetMinutes, mins, waitText, levelTag, ageSex, vitalsText, setup, registerDialog, openVisit };
})();
